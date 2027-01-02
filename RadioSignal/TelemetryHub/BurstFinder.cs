using System;
using System.Collections.Generic;
using RadioSignal.Dsp;

namespace RadioSignal.TelemetryHub
{
    /// <summary>
    /// A stretch of signal on one channel, with the noise around it. A long one comes in pieces that overlap, so that no
    /// packet is cut in every piece it is in.
    /// </summary>
    public sealed class SignalBurst
    {
        public required int Channel { get; init; }

        /// <summary>Channel sample number of <see cref="Samples"/>[0].</summary>
        public required long FirstSample { get; init; }

        public required ComplexF[] Samples { get; init; }

        public required double SampleRateHz { get; init; }

        /// <summary>The strongest 100 µs, as mean I²+Q² in 8-bit units.</summary>
        public required double PeakPower { get; init; }

        public required double NoisePower { get; init; }

        /// <summary>The mean from where this piece's signal began, silences included.</summary>
        public double MeanPower { get; init; }

        /// <summary>False for a piece after which the signal went on.</summary>
        public required bool IsLast { get; init; }

        /// <summary>It is a piece of something that never stops. Not merely sent while the noise is high: that may be a packet.</summary>
        public bool WhileBusy { get; init; }

        public double StartSeconds => FirstSample / SampleRateHz;

        public double EndSeconds => (FirstSample + Samples.Length) / SampleRateHz;

        public double SnrDb => 10 * Math.Log10(Math.Max(1e-9, PeakPower) / Math.Max(1e-9, NoisePower));
    }

    /// <summary>
    /// Cuts one channel's samples into bursts: it tracks the noise floor, opens a burst where the power rises above it
    /// and closes it after a silence longer than any gap inside a transmission. The whole burst then goes to the decoder,
    /// so a packet is never lost on the edge of a fixed frame. Not thread-safe.
    /// </summary>
    public sealed class BurstFinder
    {
        /// <summary>Noise kept before a burst, which the slicer needs to set its threshold.</summary>
        public const double LeadSeconds = 0.020;

        /// <summary>A first piece this soon, so that a held button is reported while it is held.</summary>
        public const double FirstPieceSeconds = 0.4;

        public const double PieceSeconds = 1.5;

        /// <summary>How much of a piece the next one repeats: more than the longest packet.</summary>
        public const double OverlapSeconds = 0.5;

        /// <summary>A signal that lasts longer is not a transmission of packets.</summary>
        public const double BusySeconds = 5;

        /// <summary>A shorter one can't hold a packet.</summary>
        public const double ShortestSeconds = 0.002;

        /// <summary>
        /// How much of it must be above the noise. After a click, noise alone now and then reaches the level that keeps a
        /// burst open, which makes it look long enough.
        /// </summary>
        public const double LeastSignalSeconds = 0.001;

        private const double BlockSeconds = 100e-6;
        private const int BlocksPerGroup = 500;       // 50 ms
        private const int GroupsRemembered = 400;     // 20 s
        private const int GroupsBeforeBaseline = 20; // 1 s, of which 0.3 s may be silent
        private const double OpenRatio = 3.16;        // +5 dB: noise alone does this about twice a day
        private const double KeepRatio = 2.0;         // +3 dB

        private readonly int _channel;
        private readonly double _rate, _quantization;
        private readonly int _block;
        private readonly long _lead, _hang, _firstPiece, _piece, _overlap, _busy;

        private ComplexF[] _buffer = new ComplexF[8192];
        private int _count;
        private long _bufferStart;
        private long _scanned;

        private readonly float[] _group = new float[BlocksPerGroup];
        private int _groupCount;
        private readonly List<float> _groups = new();
        private int _oldestGroup;
        private float[] _sort = Array.Empty<float>();
        private double _baseline;

        private bool _open;
        private long _burstStart, _pieceStart, _lastSignal;
        private bool _anyPiece;
        private double _peak;
        private double _powerSum;
        private long _powerBlocks, _signalBlocks;

        /// <param name="quantizationPower">The noise that 8-bit samples add to this channel by themselves: nothing below it is a signal.</param>
        /// <param name="longestGapSeconds">The longest silence inside a transmission (the longest sync gap of the protocols listened for).</param>
        public BurstFinder(int channel, double sampleRateHz, double longestGapSeconds, double quantizationPower = 0)
        {
            _quantization = quantizationPower;
            _channel = channel;
            _rate = sampleRateHz;
            _block = Math.Max(4, (int)Math.Round(sampleRateHz * BlockSeconds));
            _lead = (long)(LeadSeconds * sampleRateHz);
            _hang = (long)(Math.Clamp(longestGapSeconds * 1.3, 0.030, 0.080) * sampleRateHz);
            _firstPiece = (long)(FirstPieceSeconds * sampleRateHz);
            _piece = (long)(PieceSeconds * sampleRateHz);
            _overlap = (long)(OverlapSeconds * sampleRateHz);
            _busy = (long)(BusySeconds * sampleRateHz);
        }

        /// <summary>Mean noise power, in 8-bit units squared; 0 until the first 50 ms are in.</summary>
        public double NoisePower { get; private set; }

        /// <summary>The gain is so low that the radio's own noise doesn't show in its samples: weak signals don't either.</summary>
        public bool IsDeaf { get; private set; }

        /// <summary>Something is sending here all the time, so packets may go unheard.</summary>
        public bool IsBusy => NeverEnds || (_baseline > 0 && NoisePower > _baseline * 4);

        private bool NeverEnds => _open && _scanned - _burstStart > _busy;

        /// <summary>
        /// The time (in this channel's seconds) up to which every burst has been handed out: the start of the piece
        /// that is still open, or now.
        /// </summary>
        public double SettledSeconds => (_open ? _pieceStart : _scanned) / _rate;

        public double ScannedSeconds => _scanned / _rate;

        /// <summary>When the open burst began, or null.</summary>
        public double? OpenSinceSeconds => _open ? _burstStart / _rate : null;

        /// <summary>The piece that is still open, as a burst would tell it; null when none is.</summary>
        public (double StartSeconds, double PeakPower, double MeanPower)? Open =>
            _open ? (_pieceStart / _rate, _peak, MeanPower) : null;

        private double MeanPower => _powerBlocks > 0 ? _powerSum / _powerBlocks : _peak;

        /// <summary>Takes the channel's next samples and adds the bursts that are complete now to <paramref name="found"/>.</summary>
        public void Process(ReadOnlySpan<ComplexF> samples, List<SignalBurst> found)
        {
            if (_count + samples.Length > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_count + samples.Length, _buffer.Length * 2));
            samples.CopyTo(_buffer.AsSpan(_count));
            _count += samples.Length;

            while (_scanned + _block <= _bufferStart + _count)
            {
                double power = SimdKernels.SumMagnitudeSquared(_buffer.AsSpan((int)(_scanned - _bufferStart), _block)) / _block;
                _scanned += _block;
                TrackNoise((float)power);
                if (NoisePower > 0)
                    Step(power, found);
            }

            long keepFrom = _open ? _pieceStart : _scanned - _lead - _block;
            int drop = (int)Math.Clamp(keepFrom - _bufferStart, 0, _count);
            // Moving the samples costs as much as they are long: do it once a good part can go
            if (drop > 0 && (drop >= _count / 2 || _count > _buffer.Length - _block))
            {
                Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
                _count -= drop;
                _bufferStart += drop;
            }
        }

        /// <summary>
        /// Learns the noise floor anew, after the radio's gain was changed: against the old one, all that follows a
        /// higher gain would seem busy for minutes.
        /// </summary>
        public void ForgetNoise()
        {
            _groups.Clear();
            _groupCount = _oldestGroup = 0;
            _baseline = 0;
            NoisePower = 0;
        }

        private void Step(double power, List<SignalBurst> found)
        {
            if (!_open)
            {
                if (power < NoisePower * OpenRatio)
                    return;
                _open = true;
                _anyPiece = false;
                _peak = _powerSum = power;
                _powerBlocks = _signalBlocks = 1;
                _burstStart = _scanned - _block;
                _lastSignal = _scanned;
                _pieceStart = Math.Max(_bufferStart, _burstStart - _lead);
                return;
            }

            if (power >= NoisePower * KeepRatio)
            {
                _lastSignal = _scanned;
                _signalBlocks++;
            }
            _peak = Math.Max(_peak, power);
            _powerSum += power;
            _powerBlocks++;

            if (_scanned - _lastSignal >= _hang)
            {
                if (_anyPiece || (_lastSignal - _burstStart >= ShortestSeconds * _rate && _signalBlocks * _block >= LeastSignalSeconds * _rate))
                    Emit(found, last: true);
                _open = false;
            }
            else if (_scanned - _pieceStart >= (_anyPiece ? _piece : _firstPiece))
            {
                Emit(found, last: false);
                _anyPiece = true;
                _pieceStart = Math.Max(_pieceStart, _scanned - _overlap);
                MeasureOverlap();
            }
        }

        /// <summary>The next piece's peak and mean begin with what it repeats, not with all that came before it.</summary>
        private void MeasureOverlap()
        {
            _peak = _powerSum = _powerBlocks = 0;
            for (long at = _pieceStart; at + _block <= _scanned; at += _block)
            {
                double power = SimdKernels.SumMagnitudeSquared(_buffer.AsSpan((int)(at - _bufferStart), _block)) / _block;
                _peak = Math.Max(_peak, power);
                _powerSum += power;
                _powerBlocks++;
            }
        }

        private void Emit(List<SignalBurst> found, bool last)
        {
            found.Add(new SignalBurst
            {
                Channel = _channel,
                FirstSample = _pieceStart,
                Samples = _buffer.AsSpan((int)(_pieceStart - _bufferStart), (int)(_scanned - _pieceStart)).ToArray(),
                SampleRateHz = _rate,
                PeakPower = _peak,
                NoisePower = NoisePower,
                MeanPower = MeanPower,
                IsLast = last,
                WhileBusy = NeverEnds,
            });
        }

        /// <summary>
        /// The noise floor is a low percentile of the last 20 s, so transmissions don't raise it but a change of gain
        /// or of the surroundings does, after a while.
        /// </summary>
        private void TrackNoise(float power)
        {
            _group[_groupCount++] = power;
            if (_groupCount < BlocksPerGroup)
                return;
            _groupCount = 0;
            Array.Sort(_group);
            // The lower quartile of 100 µs averages of noise is about 0.85 of their mean
            float quiet = _group[BlocksPerGroup / 4] / 0.85f;
            if (_groups.Count < GroupsRemembered)
                _groups.Add(quiet);
            else
            {
                _groups[_oldestGroup] = quiet;
                _oldestGroup = (_oldestGroup + 1) % GroupsRemembered;
            }
            if (_sort.Length != _groups.Count)
                _sort = new float[_groups.Count];
            _groups.CopyTo(_sort);
            Array.Sort(_sort);
            double noise = _sort[_sort.Length * 3 / 10];
            IsDeaf = noise < _quantization * 2;
            NoisePower = Math.Max(1e-9, Math.Max(_quantization, noise));
            // The quietest it has been, forgotten at 1 dB a minute. Not from the start: next to a radio's first
            // moments, which may be silent, all that follows would seem busy
            if (_groups.Count >= GroupsBeforeBaseline)
                _baseline = _baseline == 0 ? NoisePower : Math.Min(_baseline * 1.000192, NoisePower);
        }
    }
}
