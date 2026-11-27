using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>Settings for <see cref="ModeSDemodulator"/>.</summary>
    public sealed class ModeSDemodulatorOptions
    {
        /// <summary>
        /// How far the preamble's pulses must stand above the noise floor, in dB. Lower settings find weaker
        /// aircraft, but more noise reaches the CRC check.
        /// </summary>
        public double MinSnrDb { get; set; } = 6;

        /// <summary>How much brighter the preamble's pulses must be than its quiet stretches (a magnitude ratio).</summary>
        public double PreambleContrast { get; set; } = 1.3;

        /// <summary>
        /// How closely the samples must match the preamble's shape. The limit is the RMS misfit as a fraction of the
        /// pulse height, so lower settings are stricter.
        /// </summary>
        public double FitTolerance { get; set; } = 0.6;

        /// <summary>Bit errors corrected in DF17/18 (0, 1 or 2). DF11 is corrected by one bit at most.</summary>
        public int MaxCorrectedBits { get; set; } = 2;
    }

    /// <summary>Running counts from a <see cref="ModeSDemodulator"/>. The gain finder and the reception panel read them.</summary>
    public sealed class ModeSDemodulatorStats
    {
        /// <summary>Complex samples taken in.</summary>
        public long Samples { get; internal set; }

        /// <summary>Samples with I or Q at the 8-bit limit: the gain is too high when this climbs.</summary>
        public long ClippedSamples { get; internal set; }

        /// <summary>Positions whose preamble passed, so the bits after them were tried.</summary>
        public long Preambles { get; internal set; }

        /// <summary>Messages that passed parity.</summary>
        public long Messages { get; internal set; }

        /// <summary>Of those, ones that needed bits corrected.</summary>
        public long Corrected { get; internal set; }

        /// <summary>Messages by downlink format.</summary>
        public long[] ByDf { get; } = new long[32];

        /// <summary>Noise floor (mean magnitude where no message is), dB relative to full scale.</summary>
        public double NoiseFloorDb { get; internal set; } = double.NegativeInfinity;

        /// <summary>Mean signal of decoded messages since the last reset, dBFS.</summary>
        public double MeanSignalDb => Messages > 0 ? _signalSumDb / Messages : double.NegativeInfinity;

        internal double _signalSumDb;

        /// <summary>Fraction of samples clipped.</summary>
        public double ClippedFraction => Samples > 0 ? (double)ClippedSamples / Samples : 0;

        /// <summary>Adds a batch a remote decoder sent (a probe): its counts and messages, as if decoded here.</summary>
        public void Accumulate(AdsbBatch b)
        {
            Samples += b.Samples;
            ClippedSamples += b.Clipped;
            Preambles += b.Syncs;
            Messages += b.Messages.Count;
            foreach (var m in b.Messages)
            {
                if (m.CorrectedBits > 0) Corrected++;
                _signalSumDb += m.SignalDb;
                if (m.Df is >= 0 and < 32) ByDf[m.Df]++;
            }
            if (double.IsFinite(b.NoiseFloorDb)) NoiseFloorDb = b.NoiseFloorDb;
        }

        /// <summary>Zeroes the counts; the noise floor carries on.</summary>
        public void Reset()
        {
            Samples = ClippedSamples = Preambles = Messages = Corrected = 0;
            _signalSumDb = 0;
            Array.Clear(ByDf);
        }
    }

    /// <summary>
    /// Finds and decodes Mode S messages in raw 8-bit interleaved IQ at any rate from 2 MSPS up. A message is an
    /// 8 µs preamble (pulses at 0, 1, 3.5 and 4.5 µs) followed by 56 or 112 bits. Each bit is 1 µs, in two
    /// 0.5 µs halves, and the half that holds the pulse tells the bit (pulse position modulation).
    /// <para>
    /// Candidate start times are stepped at 0.25 µs or finer, between samples if need be. Each candidate is screened
    /// cheaply first: the magnitude is integrated into a prefix sum, so the energy in any window costs two lookups.
    /// A candidate that passes gets a least-squares fit of the preamble's exact shape at that phase. The neighbouring
    /// phases that also fit are decoded best first, until one passes parity.
    /// </para>
    /// <para>
    /// The bits are not sliced by comparing half-bit energies. That fails at 2–2.4 MSPS, where a half-bit is about
    /// one sample and pulses bleed into their neighbours. Instead each bit is the pulse position whose predicted
    /// samples fit best, given the bit before it and either value of the bit after it. That is why one code path
    /// reads 2.4, 4, 8 and 10 MSPS equally well. 2 MSPS works too, but a message half a sample off the grid loses
    /// its mid-bit information, so a few percent are missed.
    /// </para>
    /// <para>
    /// Each <see cref="Process"/> call keeps the last message-length of samples, so a message split across two reads
    /// is decoded whole.
    /// </para>
    /// </summary>
    public sealed class ModeSDemodulator
    {
        private const double PreambleUs = 8;
        private const double LongMessageUs = PreambleUs + 112;
        private const double FullScale = 128;

        /// <summary>|I + jQ| for every 8-bit pair, indexed by (I byte &lt;&lt; 8) | Q byte.</summary>
        private static readonly float[] MagnitudeTable = BuildMagnitudeTable();

        private readonly double _rateHz;
        private readonly double _sps;     // samples per microsecond
        private readonly double _stepSamples;
        private readonly int _windowSamples;
        private readonly ModeSDemodulatorOptions _options;

        private float[] _mag = new float[0];
        private double[] _prefix = new double[0];
        private int _carry;               // samples kept from the last call
        private double _scanFrom;         // where scanning resumes, relative to _mag[0]
        private long _bufferStart;        // absolute sample index of _mag[0]
        private double _noise = -1;       // mean noise magnitude
        private readonly List<float> _blockMeans = new();
        private readonly byte[] _bits = new byte[14];

        /// <param name="sampleRateHz">The IQ sample rate; 2 MHz or more.</param>
        /// <param name="options">Thresholds; defaults if null.</param>
        public ModeSDemodulator(double sampleRateHz, ModeSDemodulatorOptions? options = null)
        {
            if (sampleRateHz < 1.9e6) throw new ArgumentOutOfRangeException(nameof(sampleRateHz), "Mode S needs at least 2 MSPS");
            _rateHz = sampleRateHz;
            _sps = sampleRateHz / 1e6;
            _stepSamples = Math.Min(0.25, Math.Max(1 / _sps, 0.125)) * _sps;
            _windowSamples = (int)Math.Ceiling((LongMessageUs + 1) * _sps) + 2;
            _options = options ?? new ModeSDemodulatorOptions();
        }

        /// <summary>The sample rate this demodulator reads.</summary>
        public double SampleRateHz => _rateHz;

        /// <summary>Thresholds, adjustable while running.</summary>
        public ModeSDemodulatorOptions Options => _options;

        /// <summary>Counts since the last <see cref="ModeSDemodulatorStats.Reset"/>.</summary>
        public ModeSDemodulatorStats Stats { get; } = new();

        /// <summary>Addresses being tracked: lets address/parity replies (DF4/5/20/21) through. The tracker supplies it.</summary>
        public Func<uint, bool>? IsKnownAddress { get; set; }

        /// <summary>Seconds on the stream clock at sample 0 (the time of the first sample passed in).</summary>
        public double StartTimeSeconds { get; set; }

        private static float[] BuildMagnitudeTable()
        {
            var t = new float[65536];
            for (int i = 0; i < 256; i++)
                for (int q = 0; q < 256; q++)
                {
                    int si = (sbyte)i, sq = (sbyte)q;
                    t[(i << 8) | q] = MathF.Sqrt(si * si + sq * sq);
                }
            return t;
        }

        /// <summary>Forgets buffered samples and the noise estimate (after retuning, or changing gain).</summary>
        public void Reset()
        {
            _carry = 0;
            _scanFrom = 0;
            _noise = -1;
            _dcI = _dcQ = double.NaN;
        }

        /// <summary>
        /// Takes interleaved signed 8-bit I/Q and calls <paramref name="onMessage"/> for each message that passes
        /// parity. Returns how many there were.
        /// </summary>
        public int Process(ReadOnlySpan<byte> iq, Action<ModeSMessage> onMessage)
        {
            int n = iq.Length / 2;
            if (n == 0) return 0;
            int total = _carry + n;
            if (_mag.Length < total)
            {
                var bigger = new float[Math.Max(total, _mag.Length * 2)];
                Array.Copy(_mag, bigger, _carry);
                var biggerPrefix = new double[bigger.Length + 1];
                Array.Copy(_prefix, biggerPrefix, Math.Min(_prefix.Length, _carry + 1));
                _mag = bigger;
                _prefix = biggerPrefix;
            }

            var mag = _mag;
            var table = MagnitudeTable;
            UpdateDcMaps(iq, n);
            var mapI = _mapI;
            var mapQ = _mapQ;
            long clipped = 0;
            for (int k = 0, j = _carry; k < n; k++, j++)
            {
                byte i = iq[2 * k], q = iq[2 * k + 1];
                mag[j] = table[(mapI[i] << 8) | mapQ[q]];
                if (i is 0x7F or 0x80 || q is 0x7F or 0x80) clipped++;
            }
            Stats.Samples += n;
            Stats.ClippedSamples += clipped;
            UpdateNoise(mag.AsSpan(_carry, n));

            // The carried samples' prefix is still valid: it was rebased to 0 when they were moved down (see below)
            var prefix = _prefix;
            if (_carry == 0) prefix[0] = 0;
            for (int j = _carry; j < total; j++) prefix[j + 1] = prefix[j] + mag[j];

            int found = Scan(total, onMessage);

            // Keep everything from the next candidate on
            int keepFrom = Math.Min((int)Math.Floor(_scanFrom), total);
            int keep = total - keepFrom;
            if (keep > 0)
            {
                Array.Copy(mag, keepFrom, mag, 0, keep);
                double baseSum = prefix[keepFrom];
                for (int j = 0; j <= keep; j++) prefix[j] = prefix[keepFrom + j] - baseSum;
            }
            else prefix[0] = 0;
            _carry = keep;
            _scanFrom -= keepFrom;
            _bufferStart += keepFrom;
            return found;
        }

        private readonly byte[] _mapI = IdentityMap(), _mapQ = IdentityMap();
        private double _dcI = double.NaN, _dcQ = double.NaN;
        private int _dcAppliedI, _dcAppliedQ;

        private static byte[] IdentityMap()
        {
            var m = new byte[256];
            for (int k = 0; k < 256; k++) m[k] = (byte)k;
            return m;
        }

        /// <summary>
        /// The radio's DC offset (a HackRF has a few counts of it) adds a constant vector to every sample, which lifts
        /// the noise floor and bends pulse magnitudes. The mean I and Q are tracked and subtracted, in whole counts,
        /// through a 256-entry remap per component. That costs nothing per sample beyond the magnitude lookup itself.
        /// </summary>
        private void UpdateDcMaps(ReadOnlySpan<byte> iq, int n)
        {
            long sumI = 0, sumQ = 0;
            for (int k = 0; k < n; k++)
            {
                sumI += (sbyte)iq[2 * k];
                sumQ += (sbyte)iq[2 * k + 1];
            }
            double mi = (double)sumI / n, mq = (double)sumQ / n;
            _dcI = double.IsNaN(_dcI) ? mi : _dcI * 0.9 + mi * 0.1;
            _dcQ = double.IsNaN(_dcQ) ? mq : _dcQ * 0.9 + mq * 0.1;
            int di = (int)Math.Round(_dcI), dq = (int)Math.Round(_dcQ);
            if (di != _dcAppliedI) { FillMap(_mapI, di); _dcAppliedI = di; }
            if (dq != _dcAppliedQ) { FillMap(_mapQ, dq); _dcAppliedQ = dq; }
        }

        private static void FillMap(byte[] map, int offset)
        {
            for (int k = 0; k < 256; k++)
                map[k] = (byte)(sbyte)Math.Clamp((sbyte)k - offset, -128, 127);
        }

        /// <summary>The DC offset being removed, in 8-bit counts (I, Q).</summary>
        public (double I, double Q) DcOffset => (double.IsNaN(_dcI) ? 0 : _dcI, double.IsNaN(_dcQ) ? 0 : _dcQ);

        /// <summary>
        /// Noise floor: the 10th percentile of 16 µs block means. Even busy air leaves most such blocks empty, so this
        /// lands on the noise between messages. It is smoothed between calls.
        /// </summary>
        private void UpdateNoise(ReadOnlySpan<float> mag)
        {
            // 16 µs blocks: short enough that busy air still leaves whole blocks between messages
            int block = Math.Max(32, (int)(16 * _sps));
            _blockMeans.Clear();
            for (int s = 0; s + block <= mag.Length; s += block)
            {
                float sum = 0;
                for (int k = 0; k < block; k++) sum += mag[s + k];
                _blockMeans.Add(sum / block);
            }
            if (_blockMeans.Count == 0) return;
            _blockMeans.Sort();
            double est = Math.Max(_blockMeans[_blockMeans.Count / 10], 0.05);
            _noise = _noise < 0 ? est : _noise * 0.8 + est * 0.2;
            Stats.NoiseFloorDb = 20 * Math.Log10(_noise / FullScale);
        }

        private int Scan(int total, Action<ModeSMessage> onMessage)
        {
            double s = _sps;
            double noise = Math.Max(_noise, 0.05);
            double ratio = Math.Pow(10, _options.MinSnrDb / 20);
            double minHigh = noise * ratio;
            double minLift = noise * (ratio - 1);
            double lastStart = total - _windowSamples;
            double phaseSpan = 0.5 * s;
            int found = 0;
            double t = _scanFrom;

            for (; t <= lastStart; t += _stepSamples)
            {
                if (!Candidate(t, minHigh, minLift, out double b0, out double d, out double rms)) continue;

                // The same preamble passes at neighbouring phases: try them best fit first
                _phases.Clear();
                _phases.Add((t, d / (rms + 1e-6), b0, d));
                double lastPhase = t;
                for (double u = t + _stepSamples; u <= t + phaseSpan && u <= lastStart; u += _stepSamples)
                {
                    lastPhase = u;
                    if (Candidate(u, minHigh, minLift, out double b1, out double d1, out double r1))
                        _phases.Add((u, d1 / (r1 + 1e-6), b1, d1));
                }
                if (_phases.Count > 1) _phases.Sort((x, y) => y.Score.CompareTo(x.Score));
                Stats.Preambles++;

                ModeSMessage? msg = null;
                double at = t, lift = d, floor = b0;
                foreach (var p in _phases)
                {
                    int len = SliceBits(p.T, p.Floor, p.Lift, _bits);
                    if (len == 0) continue;
                    msg = ModeSDecoder.TryDecode(_bits.AsSpan(0, len), _options.MaxCorrectedBits, IsKnownAddress);
                    if (msg is not null) { at = p.T; lift = p.Lift; floor = p.Floor; break; }
                }
                if (msg is null) { t = lastPhase; continue; }

                double sampleTime = _bufferStart + at;
                msg.SampleTime = sampleTime;
                msg.TimeSeconds = StartTimeSeconds + sampleTime / _rateHz;
                msg.SignalDb = (float)(20 * Math.Log10(Math.Max(floor + lift, 1e-3) / FullScale));
                Stats.Messages++;
                Stats.ByDf[msg.Df]++;
                Stats._signalSumDb += msg.SignalDb;
                if (msg.CorrectedBits > 0) Stats.Corrected++;
                found++;
                onMessage(msg);

                // Skip past the message (the loop's step lands just after it)
                t = at + (PreambleUs + msg.Bytes.Length * 8) * s - _stepSamples;
            }
            _scanFrom = t;
            return found;
        }

        private readonly List<(double T, double Score, double Floor, double Lift)> _phases = new();
        /// <summary>
        /// Does a preamble start at <paramref name="t"/>? First a cheap correlation: the four pulse windows' mean minus
        /// the mean of the two long quiet stretches. Those stretches are taken 0.25 µs clear of any pulse, so the smear
        /// of a pulse caught between samples does not count against it. Then a least-squares fit of the exact
        /// preamble shape at this phase gives the noise floor <paramref name="floor"/> and the pulse height above it
        /// <paramref name="lift"/>. The shape must explain the samples to within
        /// <see cref="ModeSDemodulatorOptions.FitTolerance"/>.
        /// </summary>
        private bool Candidate(double t, double minHigh, double minLift, out double floor, out double lift, out double rms)
        {
            floor = lift = rms = 0;
            // Cheapest first: most positions fail on the first pulse, most of the rest on the second
            double gate = minHigh * 0.5;
            double p0 = Mean(t, 0, 0.5);
            if (p0 < gate) return false;
            double p1 = Mean(t, 1.0, 1.5);
            if (p1 < gate) return false;
            double p2 = Mean(t, 3.5, 4.0);
            if (p2 < gate) return false;
            double p3 = Mean(t, 4.5, 5.0);
            if (p3 < gate) return false;
            double pulses = (p0 + p1 + p2 + p3) * 0.25;
            double quiet = (Mean(t, 1.75, 3.25) * 1.5 + Mean(t, 5.25, 7.75) * 2.5) / 4;
            if (pulses - quiet < minLift * 0.5 || pulses < quiet * _options.PreambleContrast) return false;
            // Every pulse has to be there, not just a bright average (noise rarely lights all four)
            double each = quiet + (pulses - quiet) * 0.35;
            if (p0 < each || p1 < each || p2 < each || p3 < each) return false;

            double s = _sps, h = 0.5 * s;
            int k0 = (int)t, k1 = (int)Math.Ceiling(t + PreambleUs * s);
            double n = 0, st = 0, stt = 0, sm = 0, stm = 0, smm = 0;
            double a0 = t, a1 = t + s, a2 = t + 3.5 * s, a3 = t + 4.5 * s;
            var mag = _mag;
            for (int k = k0; k < k1; k++)
            {
                double tk = Overlap(k, a0, a0 + h) + Overlap(k, a1, a1 + h) + Overlap(k, a2, a2 + h) + Overlap(k, a3, a3 + h);
                double m = mag[k];
                n++; st += tk; stt += tk * tk; sm += m; stm += tk * m; smm += m * m;
            }
            double den = n * stt - st * st;
            if (den <= 1e-9) return false;
            lift = (n * stm - st * sm) / den;
            floor = (sm - lift * st) / n;
            if (lift < minLift) return false;
            double sse = smm - 2 * floor * sm - 2 * lift * stm + n * floor * floor + 2 * floor * lift * st + lift * lift * stt;
            rms = Math.Sqrt(Math.Max(sse, 0) / n);
            return rms <= lift * _options.FitTolerance;
        }

        /// <summary>How much of sample <paramref name="k"/> (covering [k, k + 1)) lies in [a, b).</summary>
        private static double Overlap(int k, double a, double b)
        {
            double o = Math.Min(b, k + 1) - Math.Max(a, k);
            return o > 0 ? o : 0;
        }

        /// <summary>Mean magnitude between two times (µs) after a candidate start <paramref name="t"/> (samples).</summary>
        private double Mean(double t, double fromUs, double toUs)
        {
            double a = t + fromUs * _sps, b = t + toUs * _sps;
            return (Cumulative(b) - Cumulative(a)) / (b - a);
        }

        /// <summary>The magnitude integrated up to a fractional sample position: each sample covers [k, k + 1).</summary>
        private double Cumulative(double x)
        {
            int k = (int)x;
            return _prefix[k] + (x - k) * _mag[k];
        }

        /// <summary>
        /// Slices the bits after the preamble at <paramref name="t"/> into <paramref name="dest"/>. Returns the message
        /// length in bytes (0 if the DF is one not decoded).
        /// <para>
        /// Each bit is decided by which of its two pulse positions predicts the samples better. The prediction is
        /// <paramref name="floor"/> plus <paramref name="lift"/> times how much of each sample a pulse covers. The
        /// previous bit's pulse is known (it was just decided), and the next bit's is tried both ways. So a sample
        /// shared with a neighbouring bit is explained rather than miscounted. That matters at 2–2.4 MSPS, where a
        /// half-bit is only one or so samples and nearly every sample straddles two.
        /// </para>
        /// </summary>
        private int SliceBits(double t, double floor, double lift, byte[] dest)
        {
            double s = _sps, h = 0.5 * s;
            double start = t + PreambleUs * s;
            var mag = _mag;
            double prevPulse = double.NaN;
            int count = 112;
            for (int i = 0; i < count; i++)
            {
                if (i == 5)
                {
                    int len = ModeSDecoder.MessageBytes(dest[0] >> 3);
                    if (len == 0) return 0;
                    count = len * 8;
                }

                double bitA = start + i * s, bitB = bitA + s;
                int k0 = (int)bitA, k1 = (int)Math.Ceiling(bitB);
                bool hasNext = i + 1 < count;
                double best = double.MaxValue;
                int bestBit = 0;
                for (int bi = 0; bi < 2; bi++)
                {
                    double pulse = bi == 1 ? bitA : bitA + h;
                    double bestNext = double.MaxValue;
                    for (int bn = 0; bn < (hasNext ? 2 : 1); bn++)
                    {
                        double next = bn == 1 ? bitB : bitB + h;
                        double sse = 0;
                        for (int k = k0; k < k1; k++)
                        {
                            double tk = Overlap(k, pulse, pulse + h);
                            if (!double.IsNaN(prevPulse)) tk += Overlap(k, prevPulse, prevPulse + h);
                            if (hasNext) tk += Overlap(k, next, next + h);
                            double e = mag[k] - (floor + lift * tk);
                            sse += e * e;
                        }
                        if (sse < bestNext) bestNext = sse;
                    }
                    if (bestNext < best) { best = bestNext; bestBit = bi; }
                }

                byte mask = (byte)(0x80 >> (i & 7));
                if (bestBit == 1) dest[i >> 3] |= mask; else dest[i >> 3] &= (byte)~mask;
                prevPulse = bestBit == 1 ? bitA : bitA + h;
            }
            return count / 8;
        }
    }
}
