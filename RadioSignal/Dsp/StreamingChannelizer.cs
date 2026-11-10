using System;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Continuous-stream version of <see cref="DecimatingFirFilter"/>: shifts a channel at
    /// <c>frequencyOffsetHz</c> to DC, low-pass filters it to <c>channelBandwidthHz</c> and keeps every
    /// <c>decimation</c>-th sample, carrying filter history and mixer phase from one <see cref="Process"/> call
    /// to the next. Feeding a stream in chunks of any size gives the same output as filtering it in one piece:
    /// no zero-padded edges or phase jumps at chunk boundaries.
    /// <para>
    /// The filtering itself is <see cref="DecimatingFirFilter"/>'s own loop (same taps, same kernels, same
    /// parallelism); this class only keeps the history buffer and the stream position. Output n is centred on
    /// input sample n × decimation, the same alignment as <see cref="DecimatingFirFilter"/> (the stream starts as
    /// if preceded by zeros). An output is produced once the input reaches half a filter length past its centre,
    /// so the outputs trail the input by about <see cref="TapCount"/> / 2 samples.
    /// </para>
    /// <para>
    /// Every call is a parallel fork/join, so feed it blocks sized by time rather than by USB transfer
    /// (~50 ms of signal is a good size). Not thread-safe: one producer feeds one instance.
    /// </para>
    /// </summary>
    public sealed class StreamingChannelizer
    {
        private readonly DecimatingFirFilter _engine = new();
        private readonly int _requestedTaps;
        private readonly int _half;
        private double _omega;      // mixer phase step per input sample (rad)

        private ComplexF[] _work;   // history + newly appended input, contiguous
        private int _workCount;     // valid samples in _work
        private long _workStart;    // stream index of _work[0] (negative at the start: the zero prefix)
        private long _nextOutput;   // stream index of the next output (its centre is _nextOutput × Decimation)
        private ComplexF[] _scratch = Array.Empty<ComplexF>(); // the engine writes arrays; copied to the caller's span

        public StreamingChannelizer(double inputSampleRateHz, double channelBandwidthHz, int decimation,
                                    double frequencyOffsetHz = 0.0, int numTaps = 0)
        {
            if (!(inputSampleRateHz > 0))
                throw new ArgumentOutOfRangeException(nameof(inputSampleRateHz));
            if (!(channelBandwidthHz > 0))
                throw new ArgumentOutOfRangeException(nameof(channelBandwidthHz));
            ArgumentOutOfRangeException.ThrowIfLessThan(decimation, 1);

            InputSampleRateHz = inputSampleRateHz;
            ChannelBandwidthHz = channelBandwidthHz;
            Decimation = decimation;
            _requestedTaps = numTaps;
            SetFrequencyOffset(frequencyOffsetHz);
            _half = TapCount / 2;

            _work = new ComplexF[Math.Max(4096, 2 * TapCount)];
            Reset();
        }

        public double InputSampleRateHz { get; }

        public double ChannelBandwidthHz { get; }

        public int Decimation { get; }

        public double OutputSampleRateHz => InputSampleRateHz / Decimation;

        public double FrequencyOffsetHz { get; private set; }

        /// <summary>The low-pass prototype (odd length, unity DC gain).</summary>
        public float[] Taps => _engine.ConfiguredTaps;

        public int TapCount => Taps.Length;

        /// <summary>Outputs produced since construction or <see cref="Reset"/>.</summary>
        public long OutputCount => _nextOutput;

        /// <summary>
        /// Retunes the mixer (offset from the capture's centre frequency) without dropping filter history. Outputs
        /// stay continuous in time; the filter simply looks at the new channel from the next output on.
        /// </summary>
        public void SetFrequencyOffset(double frequencyOffsetHz)
        {
            if (!double.IsFinite(frequencyOffsetHz))
                throw new ArgumentOutOfRangeException(nameof(frequencyOffsetHz));
            FrequencyOffsetHz = frequencyOffsetHz;
            _omega = -2.0 * Math.PI * frequencyOffsetHz / InputSampleRateHz;
            _engine.Configure(InputSampleRateHz, ChannelBandwidthHz, Decimation, frequencyOffsetHz, _requestedTaps);
        }

        /// <summary>Forgets all history: the next input is stream sample 0 again.</summary>
        public void Reset()
        {
            // The first output is centred on sample 0, so the half filter length before it is zeros
            Array.Clear(_work, 0, _half);
            _workCount = _half;
            _workStart = -_half;
            _nextOutput = 0;
        }

        /// <summary>
        /// Most outputs <see cref="Process"/> can produce from <paramref name="inputCount"/> more samples. A
        /// destination this long never truncates a call.
        /// </summary>
        public int MaxOutputCount(int inputCount) => (int)Math.Min(int.MaxValue, (inputCount + _workCount) / (long)Decimation + 1);

        /// <summary>
        /// Appends <paramref name="input"/> to the stream and writes every output that is now complete to
        /// <paramref name="output"/>. Returns how many were written. If <paramref name="output"/> is too short the
        /// rest stay pending and come out on the next call (size it with <see cref="MaxOutputCount"/> to avoid that).
        /// </summary>
        /// <remarks>
        /// On Android prefer <see cref="Process(ComplexF[], int, int, ComplexF[])"/>: Mono copies spans at ~1.1 GB/s
        /// (measured on a Pixel 9) but arrays at native memmove speed (~20 GB/s), and this overload copies the input
        /// and the output as spans: ~150 ms of every second at 20 MSPS, on one thread, while the workers wait.
        /// </remarks>
        public int Process(ReadOnlySpan<ComplexF> input, Span<ComplexF> output)
        {
            EnsureWorkCapacity(input.Length);
            input.CopyTo(_work.AsSpan(_workCount));
            _workCount += input.Length;

            int count = ReadyCount(output.Length);
            if (count == 0)
            {
                Compact();
                return 0;
            }
            if (_scratch.Length < count)
                _scratch = new ComplexF[Math.Max(count, 2 * _scratch.Length)];
            Filter(_scratch, count);
            _scratch.AsSpan(0, count).CopyTo(output);
            return count;
        }

        /// <summary>
        /// Array form of <see cref="Process(ReadOnlySpan{ComplexF}, Span{ComplexF})"/>: appends
        /// <c>input[offset .. offset + count)</c> and writes the ready outputs to the start of <paramref name="output"/>.
        /// Copies with <see cref="Array.Copy(Array, int, Array, int, int)"/> and filters straight into
        /// <paramref name="output"/>, which on Android is far faster than the span form.
        /// </summary>
        public int Process(ComplexF[] input, int offset, int count, ComplexF[] output)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(output);
            if ((uint)offset > (uint)input.Length || (uint)count > (uint)(input.Length - offset))
                throw new ArgumentOutOfRangeException(nameof(count));

            EnsureWorkCapacity(count);
            Array.Copy(input, offset, _work, _workCount, count);
            _workCount += count;

            int ready = ReadyCount(output.Length);
            if (ready == 0)
            {
                Compact();
                return 0;
            }
            Filter(output, ready);
            return ready;
        }

        /// <summary>How many outputs are complete (output n needs input up to n·M + half), capped at the destination.</summary>
        private int ReadyCount(int destinationLength)
        {
            long lastCentre = _workStart + _workCount - 1 - _half;
            long firstCentre = _nextOutput * Decimation;
            if (lastCentre < firstCentre || destinationLength <= 0)
                return 0;
            return (int)Math.Min(destinationLength, (lastCentre - firstCentre) / Decimation + 1);
        }

        /// <summary>Filters the next <paramref name="count"/> outputs into <c>destination[0 .. count)</c> and advances.</summary>
        private void Filter(ComplexF[] destination, int count)
        {
            long firstCentre = _nextOutput * Decimation;
            // The engine rotates by phaseOrigin + ω·(index in _work); _work[0] is stream sample _workStart. The origin
            // is reduced in double precision, so the rotation does not drift however long the stream runs.
            double phaseOrigin = Math.IEEERemainder(_omega * _workStart, 2.0 * Math.PI);
            _engine.FilterCentres(_work, _workCount, (int)(firstCentre - _workStart), Decimation, count, destination,
                                  InputSampleRateHz, FrequencyOffsetHz, phaseOrigin);
            _nextOutput += count;
            Compact();
        }

        private void EnsureWorkCapacity(int extra)
        {
            int needed = _workCount + extra;
            if (needed <= _work.Length)
                return;
            var bigger = new ComplexF[Math.Max(needed, _work.Length * 2)];
            Array.Copy(_work, bigger, _workCount);
            _work = bigger;
        }

        /// <summary>Drops samples no future output needs (everything before the next output's first tap).</summary>
        private void Compact()
        {
            long keepFrom = _nextOutput * Decimation - _half - _workStart;
            if (keepFrom <= 0)
                return;
            int drop = (int)Math.Min(keepFrom, _workCount);
            int keep = _workCount - drop;
            if (keep > 0)
                Array.Copy(_work, drop, _work, 0, keep);
            _workCount = keep;
            _workStart += drop;
        }
    }
}
