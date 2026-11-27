using System;
using System.Numerics;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Finds and decodes UAT ADS-B frames (978 MHz) in raw 8-bit interleaved IQ. UAT is continuous-phase binary FSK:
    /// 1.041667 Mbit/s, ±312.5 kHz deviation (modulation index 0.6). A 1 advances the phase by 0.6π over its bit,
    /// and a 0 sets it back by the same.
    /// <para>
    /// The steps:
    /// <list type="number">
    /// <item>The phase change between samples is taken (an FM discriminator) and summed over each bit
    /// (integrate-and-dump), so the bit decision sees the whole bit's energy.</item>
    /// <item>There must be a whole number of samples per bit: 2 at 2.083 MSPS (RTL-SDR), 4 at 4.167 MSPS
    /// (HackRF). One 36-bit shift register per timing phase looks for the sync word, allowing up to
    /// <see cref="MaxSyncErrors"/> bit errors. The inverted word is accepted too, in case the radio's spectrum is
    /// mirrored.</item>
    /// <item>On a sync, the slicing threshold comes from the sync bits themselves. That cancels any frequency
    /// offset, which shifts every phase change by the same amount.</item>
    /// <item>The 384 bits after the sync are sliced and handed to <see cref="UatFrame.TryCorrect"/>, whose
    /// Reed–Solomon codes repair up to 6 or 7 bad bytes.</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class UatDemodulator
    {
        public const double BitRate = 1_041_666.6667;
        private const int SyncBits = 36;
        private const ulong SyncMask = (1UL << SyncBits) - 1;
        private const double FullScale = 128;

        /// <summary>The sample rate a radio should run at for <paramref name="samplesPerBit"/> samples per bit.</summary>
        public static double RateFor(int samplesPerBit) => BitRate * samplesPerBit;

        private readonly double _rateHz;
        private readonly int _sps;
        private readonly int _window;    // samples needed after a sync position
        private float[] _s = new float[0];    // phase change summed over the bit ending at each sample
        private float[] _phi = new float[0];  // phase change into each sample
        private float[] _mag = new float[0];
        private int _carry;
        private long _bufferStart;
        private int _scanFrom;
        private float _lastI, _lastQ;
        private readonly ulong[] _registers;
        private readonly byte[] _bits = new byte[UatFrame.LongFrameBits / 8];

        /// <param name="sampleRateHz">A whole multiple (2–8) of the bit rate, e.g. <see cref="RateFor"/>(4).</param>
        public UatDemodulator(double sampleRateHz)
        {
            double sps = sampleRateHz / BitRate;
            _sps = (int)Math.Round(sps);
            if (_sps < 2 || _sps > 8 || Math.Abs(sps - _sps) > 0.01)
                throw new ArgumentOutOfRangeException(nameof(sampleRateHz), $"UAT needs 2–8 whole samples per bit ({RateFor(2) / 1e6:F4}, {RateFor(4) / 1e6:F4} MSPS…)");
            _rateHz = sampleRateHz;
            _registers = new ulong[_sps];
            _window = (UatFrame.LongFrameBits + 2) * _sps;
        }

        /// <summary>Allowed bit errors in the 36-bit sync word.</summary>
        public int MaxSyncErrors { get; set; } = 4;

        /// <summary>Counts since the last reset. <see cref="ModeSDemodulatorStats.Preambles"/> counts sync words.</summary>
        public ModeSDemodulatorStats Stats { get; } = new();

        /// <summary>Seconds on the stream clock at the first sample.</summary>
        public double StartTimeSeconds { get; set; }

        /// <summary>Samples per bit.</summary>
        public int SamplesPerBit => _sps;

        /// <summary>Takes interleaved signed 8-bit I/Q; calls <paramref name="onMessage"/> for each frame that checks. Returns how many.</summary>
        public int Process(ReadOnlySpan<byte> iq, Action<ModeSMessage> onMessage)
        {
            int n = iq.Length / 2;
            if (n == 0) return 0;
            int total = _carry + n;
            if (_s.Length < total)
            {
                int size = Math.Max(total, _s.Length * 2);
                Array.Resize(ref _s, size);
                Array.Resize(ref _phi, size);
                Array.Resize(ref _mag, size);
            }

            long clipped = 0;
            double magSum = 0;
            float li = _lastI, lq = _lastQ;
            for (int k = 0, j = _carry; k < n; k++, j++)
            {
                byte bi = iq[2 * k], bq = iq[2 * k + 1];
                if (bi is 0x7F or 0x80 || bq is 0x7F or 0x80) clipped++;
                float i = (sbyte)bi, q = (sbyte)bq;
                // arg(x[n] · conj(x[n−1]))
                float re = i * li + q * lq, im = q * li - i * lq;
                _phi[j] = MathF.Atan2(im, re);
                float m = MathF.Sqrt(i * i + q * q);
                _mag[j] = m;
                magSum += m;
                li = i; lq = q;
            }
            _lastI = li; _lastQ = lq;
            for (int j = _carry; j < total; j++)
            {
                float sum = 0;
                for (int t = 0; t < _sps && j - t >= 0; t++) sum += _phi[j - t];
                _s[j] = sum;
            }
            Stats.Samples += n;
            Stats.ClippedSamples += clipped;
            double mean = magSum / n;
            Stats.NoiseFloorDb = double.IsNegativeInfinity(Stats.NoiseFloorDb)
                ? 20 * Math.Log10(Math.Max(mean, 0.05) / FullScale)
                : Stats.NoiseFloorDb * 0.8 + 0.2 * 20 * Math.Log10(Math.Max(mean, 0.05) / FullScale);

            int found = Scan(total, onMessage);

            int keepFrom = Math.Min(_scanFrom, total);
            // Keep enough before the next position for the bit sums (sps − 1 back) as well
            keepFrom = Math.Max(0, keepFrom - SyncBits * _sps);
            int keep = total - keepFrom;
            Array.Copy(_s, keepFrom, _s, 0, keep);
            Array.Copy(_phi, keepFrom, _phi, 0, keep);
            Array.Copy(_mag, keepFrom, _mag, 0, keep);
            _carry = keep;
            _scanFrom -= keepFrom;
            _bufferStart += keepFrom;
            return found;
        }

        private int Scan(int total, Action<ModeSMessage> onMessage)
        {
            int found = 0;
            int last = total - _window;
            int i = Math.Max(_scanFrom, 0);
            for (; i <= last; i++)
            {
                int phase = (int)((_bufferStart + i) % _sps);
                ulong reg = ((_registers[phase] << 1) | (_s[i] > 0 ? 1UL : 0UL)) & SyncMask;
                _registers[phase] = reg;
                int errs = BitOperations.PopCount(reg ^ UatFrame.SyncWord);
                bool inverted = false;
                if (errs > MaxSyncErrors)
                {
                    errs = BitOperations.PopCount(~reg & SyncMask ^ UatFrame.SyncWord);
                    if (errs > MaxSyncErrors) continue;
                    inverted = true;
                }
                if (i < (SyncBits - 1) * _sps) continue;
                Stats.Preambles++;

                // Threshold from the sync bits: midway between the mean 1 and the mean 0
                double ones = 0, zeros = 0;
                int nOnes = 0, nZeros = 0;
                for (int k = 0; k < SyncBits; k++)
                {
                    float v = _s[i - (SyncBits - 1 - k) * _sps];
                    if (inverted) v = -v;
                    bool one = ((UatFrame.SyncWord >> (SyncBits - 1 - k)) & 1) != 0;
                    if (one) { ones += v; nOnes++; } else { zeros += v; nZeros++; }
                }
                float center = (float)((ones / nOnes + zeros / nZeros) / 2);

                Array.Clear(_bits);
                double sig = 0;
                for (int k = 0; k < UatFrame.LongFrameBits; k++)
                {
                    int at = i + (k + 1) * _sps;
                    float v = _s[at];
                    if (inverted) v = -v;
                    if (v > center) _bits[k >> 3] |= (byte)(0x80 >> (k & 7));
                    sig += _mag[at];
                }

                var corrected = UatFrame.TryCorrect(_bits);
                if (corrected is not { } c) continue;
                var msg = UatFrame.Parse(c.Payload, c.Errors);
                int frameBits = (c.Payload.Length == UatFrame.BasicBytes ? UatFrame.BasicBytes + UatFrame.BasicParity : UatFrame.LongBytes + UatFrame.LongParity) * 8;
                double start = _bufferStart + i - (SyncBits - 1) * _sps;
                msg.SampleTime = start;
                msg.TimeSeconds = StartTimeSeconds + start / _rateHz;
                msg.SignalDb = (float)(20 * Math.Log10(Math.Max(sig / UatFrame.LongFrameBits, 1e-3) / FullScale));
                Stats.Messages++;
                Stats._signalSumDb += msg.SignalDb;
                if (c.Errors > 0) Stats.Corrected++;
                found++;
                onMessage(msg);

                // Past the frame: the registers start over
                i += frameBits * _sps;
                Array.Clear(_registers);
            }
            _scanFrom = i;
            return found;
        }
    }
}
