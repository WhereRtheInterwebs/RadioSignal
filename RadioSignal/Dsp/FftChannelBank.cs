using System;
using System.Collections.Generic;
using System.Threading;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Splits one wideband stream into many narrow channels at once (every FM station in a 20 MHz capture, say) for
    /// roughly the cost of one channel: a fast-convolution filter bank. The stream is cut into overlapping blocks of
    /// <see cref="FftSize"/> samples, each block is transformed once, and every channel takes only its own few bins,
    /// weights them with its filter shape and inverse-transforms them with a small FFT. So the forward transform is
    /// shared (it also feeds the spectrum display, see <see cref="SpectrumReady"/>) and a channel's cost follows its
    /// own bandwidth, not the input rate. <see cref="StreamingChannelizer"/> filters one channel straight from the
    /// input instead, which costs the full input rate per channel.
    /// <para>
    /// Output n of a channel is centred on input sample n × <see cref="Channel.Decimation"/> (the stream starts as if
    /// preceded by zeros), the filter has no phase delay, and the mixer phase is continuous from block to block, so
    /// feeding the stream in chunks of any size gives the same output. Outputs trail the input by up to
    /// <see cref="FftSize"/> samples.
    /// </para>
    /// <para>
    /// The filtering is exact only as far as each channel's impulse response fits in the part of a block that
    /// neighbouring blocks cover: a wider transition band (more <see cref="Channel.Bins"/> for the bandwidth) or more
    /// <see cref="Overlap"/> lowers the leakage from other channels.
    /// </para>
    /// Not thread-safe: one producer calls <see cref="Process"/>, and channels are added or removed between calls.
    /// </summary>
    public sealed class FftChannelBank
    {
        /// <summary>Receives each block's spectrum (unshifted: bin 0 is the centre frequency) while <see cref="Process"/> runs.</summary>
        public delegate void SpectrumHandler(ReadOnlySpan<ComplexF> spectrum, long blockIndex);

        private readonly FloatFft _fft;
        private readonly Dictionary<int, FloatFft> _inverseFfts = new();
        private readonly List<Channel> _channels = new();
        private readonly ComplexF[] _spectrum;
        private readonly int _prefix;   // zeros before stream sample 0, so the first kept output is centred on it
        private ComplexF[] _work;       // unprocessed input, contiguous
        private int _workCount;
        private long _block;            // index of the next block; it starts at stream sample _block × Hop − _prefix

        /// <param name="inputSampleRateHz">Sample rate of the wideband stream.</param>
        /// <param name="fftSize">Block length, a power of two. Bins are <paramref name="inputSampleRateHz"/> / <paramref name="fftSize"/> apart.</param>
        /// <param name="overlap">2 for blocks overlapping by half, 4 for three quarters (twice the transforms, less leakage).</param>
        public FftChannelBank(double inputSampleRateHz, int fftSize = 4096, int overlap = 2)
        {
            if (!(inputSampleRateHz > 0))
                throw new ArgumentOutOfRangeException(nameof(inputSampleRateHz));
            if (overlap != 2 && overlap != 4)
                throw new ArgumentOutOfRangeException(nameof(overlap), "The overlap must be 2 or 4.");
            if (fftSize < 64)
                throw new ArgumentOutOfRangeException(nameof(fftSize));

            _fft = new FloatFft(fftSize);
            InputSampleRateHz = inputSampleRateHz;
            Overlap = overlap;
            Hop = fftSize / overlap;
            _prefix = (fftSize - Hop) / 2;
            _spectrum = new ComplexF[fftSize];
            _work = new ComplexF[4 * fftSize];
            Reset();
        }

        public double InputSampleRateHz { get; }

        public int FftSize => _fft.Size;

        public int Overlap { get; }

        /// <summary>Input samples between the starts of consecutive blocks.</summary>
        public int Hop { get; }

        public double BinHz => InputSampleRateHz / FftSize;

        /// <summary>Blocks transformed since construction or <see cref="Reset"/>.</summary>
        public long BlockCount => _block;

        public IReadOnlyList<Channel> Channels => _channels;

        /// <summary>
        /// Called with every block's spectrum, before the channels take their bins. Null when nobody listens. With
        /// <see cref="Parallelism"/> above 1 it is called from several threads at once, blocks in no particular order.
        /// </summary>
        public SpectrumHandler? SpectrumReady { get; set; }

        /// <summary>
        /// How many pieces each <see cref="Process"/> call's blocks are split into, transformed on the thread pool at
        /// once: 1 (the default) does everything on the calling thread. Several pieces of many blocks each keep the
        /// cores busy without handing them work too small to be worth it (one 4096-point transform is ~21 µs on a
        /// Pixel 9). The output is the same either way.
        /// </summary>
        public int Parallelism { get; set; } = 1;

        /// <summary>Time spent in forward transforms and in the channels' extraction, summed over threads (Stopwatch ticks).</summary>
        public long ForwardTicks => Interlocked.Read(ref _forwardTicks);

        public long ExtractTicks => Interlocked.Read(ref _extractTicks);

        private long _forwardTicks, _extractTicks;

        /// <summary>Per-piece scratch for the parallel path: a spectrum and each inverse size's buffers.</summary>
        private sealed class Scratch
        {
            public readonly ComplexF[] Spectrum;
            public readonly Dictionary<int, (ComplexF[] In, ComplexF[] Out)> Inverse = new();
            public Scratch(int fftSize) => Spectrum = new ComplexF[fftSize];
            public (ComplexF[] In, ComplexF[] Out) For(int bins)
            {
                if (!Inverse.TryGetValue(bins, out var buffers))
                    Inverse[bins] = buffers = (new ComplexF[bins], new ComplexF[bins]);
                return buffers;
            }
        }

        private Scratch[] _scratch = Array.Empty<Scratch>();

        /// <summary>
        /// Adds a channel centred <paramref name="offsetHz"/> from the stream's centre frequency, flat over
        /// <paramref name="bandwidthHz"/> and rolling off to nothing at the edge of its output rate.
        /// </summary>
        /// <param name="bins">
        /// FFT bins the channel takes (a power of two); its output rate is <paramref name="bins"/> × <see cref="BinHz"/>.
        /// 0 picks the fewest that leave a transition band of at least a quarter of the bandwidth on each side.
        /// </param>
        public Channel AddChannel(double offsetHz, double bandwidthHz, int bins = 0)
        {
            if (!double.IsFinite(offsetHz) || Math.Abs(offsetHz) > InputSampleRateHz / 2)
                throw new ArgumentOutOfRangeException(nameof(offsetHz));
            if (!(bandwidthHz > 0))
                throw new ArgumentOutOfRangeException(nameof(bandwidthHz));

            int minBins = 2 * Overlap; // the kept part of each block must be a whole, even number of outputs
            if (bins == 0)
                bins = DefaultBins(InputSampleRateHz, FftSize, Overlap, bandwidthHz);
            if (bins < minBins || bins > FftSize || (bins & (bins - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(bins), $"Bins must be a power of two from {minBins} to {FftSize}.");
            if (bandwidthHz / 2 >= (bins / 2 - 0.5) * BinHz)
                throw new ArgumentOutOfRangeException(nameof(bandwidthHz), "The bandwidth does not fit in the channel's bins.");

            if (!_inverseFfts.TryGetValue(bins, out var inverse))
                _inverseFfts[bins] = inverse = new FloatFft(bins);
            var channel = new Channel(this, inverse, offsetHz, bandwidthHz);
            _channels.Add(channel);
            return channel;
        }

        /// <summary>
        /// The bins <see cref="AddChannel"/> picks for <paramref name="bandwidthHz"/> when given none: the fewest (a
        /// power of two) that leave a transition band of at least a quarter of the bandwidth on each side. Lets a
        /// receiver of channels split elsewhere (a probe's <see cref="BandPacker"/>) know their rate in advance.
        /// </summary>
        public static int DefaultBins(double inputSampleRateHz, int fftSize, int overlap, double bandwidthHz)
        {
            double binHz = inputSampleRateHz / fftSize;
            int bins = 2 * overlap;
            while (bins < fftSize && bins * binHz < bandwidthHz * 1.5)
                bins <<= 1;
            return bins;
        }

        public bool RemoveChannel(Channel channel) => _channels.Remove(channel);

        /// <summary>Forgets all history: the next input is stream sample 0 again. Channels stay.</summary>
        public void Reset()
        {
            Array.Clear(_work, 0, _prefix);
            _workCount = _prefix;
            _block = 0;
            foreach (var channel in _channels)
                channel.ClearOutput();
        }

        /// <summary>
        /// Appends <paramref name="input"/> to the stream and transforms every block that is now complete. Afterwards
        /// each channel's <see cref="Channel.Output"/> holds the samples this call produced (replacing the previous
        /// call's).
        /// </summary>
        public void Process(ReadOnlySpan<ComplexF> input)
        {
            foreach (var channel in _channels)
                channel.ClearOutput();

            if (_workCount + input.Length > _work.Length)
            {
                var bigger = new ComplexF[Math.Max(_workCount + input.Length, _work.Length * 2)];
                Array.Copy(_work, bigger, _workCount);
                _work = bigger;
            }
            input.CopyTo(_work.AsSpan(_workCount));
            _workCount += input.Length;

            int n = FftSize;
            int pos = 0;
            var handler = SpectrumReady;
            int blocks = _workCount >= n ? (_workCount - n) / Hop + 1 : 0;
            int pieces = Math.Min(Parallelism, blocks / 8);
            if (pieces > 1)
            {
                // Spread over the cores in a few large pieces: spreading single transforms or single channels measured
                // slower on a Pixel 9 (25 channels at 20 MSPS: ~300 ms per second of signal on one core, ~390 ms
                // spread out), because each piece of work was too small to be worth handing over
                ProcessParallel(blocks, pieces, handler);
                pos = blocks * Hop;
            }
            else
            {
                while (_workCount - pos >= n)
                {
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    _fft.Forward(_work.AsSpan(pos, n), _spectrum);
                    handler?.Invoke(_spectrum, _block);
                    long transformed = System.Diagnostics.Stopwatch.GetTimestamp();
                    long blockStart = _block * Hop - _prefix;
                    for (int c = 0; c < _channels.Count; c++)
                        _channels[c].Extract(_spectrum, _block, blockStart);
                    _forwardTicks += transformed - started;
                    _extractTicks += System.Diagnostics.Stopwatch.GetTimestamp() - transformed;
                    _block++;
                    pos += Hop;
                }
            }

            if (pos > 0)
            {
                Array.Copy(_work, pos, _work, 0, _workCount - pos);
                _workCount -= pos;
            }
        }

        /// <summary>
        /// The next <paramref name="blocks"/> blocks in <paramref name="pieces"/> pieces on the thread pool. Every block's
        /// outputs have their place in each channel's output known in advance, so the pieces write side by side.
        /// </summary>
        private void ProcessParallel(int blocks, int pieces, SpectrumHandler? handler)
        {
            if (_scratch.Length < pieces)
            {
                var more = new Scratch[pieces];
                for (int i = 0; i < pieces; i++)
                    more[i] = i < _scratch.Length ? _scratch[i] : new Scratch(FftSize);
                _scratch = more;
            }
            var channels = _channels.ToArray();
            foreach (var channel in channels)
                channel.Reserve(blocks);

            long firstBlock = _block;
            var work = _work;
            int n = FftSize;
            System.Threading.Tasks.Parallel.For(0, pieces, piece =>
            {
                var scratch = _scratch[piece];
                long forward = 0, extract = 0;
                for (int b = blocks * piece / pieces, end = blocks * (piece + 1) / pieces; b < end; b++)
                {
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    long block = firstBlock + b;
                    _fft.Forward(work.AsSpan(b * Hop, n), scratch.Spectrum);
                    handler?.Invoke(scratch.Spectrum, block);
                    long transformed = System.Diagnostics.Stopwatch.GetTimestamp();
                    long blockStart = block * Hop - _prefix;
                    foreach (var channel in channels)
                    {
                        var (input, output) = scratch.For(channel.Bins);
                        channel.ExtractInto(scratch.Spectrum, block, blockStart, b, input, output);
                    }
                    forward += transformed - started;
                    extract += System.Diagnostics.Stopwatch.GetTimestamp() - transformed;
                }
                Interlocked.Add(ref _forwardTicks, forward);
                Interlocked.Add(ref _extractTicks, extract);
            });
            _block += blocks;
        }

        /// <summary>
        /// Adds one block's power spectrum to <paramref name="power"/> (<see cref="FftSize"/> bins from −rate/2 to
        /// +rate/2), Hann-windowed so a strong signal does not smear across the display. The window is applied to the
        /// spectrum itself (three bins per output), so it costs no second transform. A full-scale tone adds its
        /// amplitude squared.
        /// </summary>
        public void AccumulatePower(ReadOnlySpan<ComplexF> spectrum, Span<float> power)
        {
            int n = FftSize;
            if (spectrum.Length != n || power.Length != n)
                throw new ArgumentException($"Both spans must hold exactly {n} bins.");

            int mask = n - 1;
            int half = n / 2;
            float scale = 1f / ((float)n * n); // the Hann window's gain of 1/2 is folded into the 2·X[k] − X[k±1] below
            for (int i = 0; i < n; i++)
            {
                int k = (i + half) & mask;
                var x = spectrum[k];
                var lo = spectrum[(k - 1) & mask];
                var hi = spectrum[(k + 1) & mask];
                float re = 2f * x.Real - lo.Real - hi.Real;
                float im = 2f * x.Imag - lo.Imag - hi.Imag;
                power[i] += (re * re + im * im) * scale * 0.25f;
            }
        }

        /// <summary>One channel of an <see cref="FftChannelBank"/>.</summary>
        public sealed class Channel
        {
            private readonly FftChannelBank _bank;
            private readonly FloatFft _inverse;
            private readonly int _centreBin;        // nearest bin to the channel centre (negative below the centre frequency)
            private readonly double _fraction;      // what is left of the offset, in bins (−0.5..0.5); mixed out per output
            private readonly int[] _sourceBin;      // FFT bin feeding each inverse-FFT input
            private readonly float[] _weight;       // filter shape per inverse-FFT input, with the 1/FftSize scale
            private readonly ComplexF[] _in;
            private readonly ComplexF[] _out;
            private readonly int _keep;             // outputs kept per block: the middle of the inverse transform
            private readonly double _stepCos, _stepSin;
            private ComplexF[] _output = new ComplexF[1024];
            private int _outputCount;

            internal Channel(FftChannelBank bank, FloatFft inverse, double offsetHz, double bandwidthHz)
            {
                _bank = bank;
                _inverse = inverse;
                OffsetHz = offsetHz;
                BandwidthHz = bandwidthHz;

                int bins = inverse.Size;
                int n = bank.FftSize;
                double binHz = bank.BinHz;
                double offsetBins = offsetHz / binHz;
                _centreBin = (int)Math.Round(offsetBins);
                _fraction = offsetBins - _centreBin;

                double passHz = bandwidthHz / 2;
                double stopHz = (bins / 2 - 0.5) * binHz;
                _sourceBin = new int[bins];
                _weight = new float[bins];
                for (int q = 0; q < bins; q++)
                {
                    int j = q < bins / 2 ? q : q - bins; // bins relative to the centre bin
                    _sourceBin[q] = ((_centreBin + j) % n + n) % n;
                    double f = Math.Abs((j - _fraction) * binHz);
                    double shape = f <= passHz ? 1.0
                                 : f >= stopHz ? 0.0
                                 : 0.5 * (1.0 + Math.Cos(Math.PI * (f - passHz) / (stopHz - passHz)));
                    _weight[q] = (float)(shape / n);
                }

                _in = new ComplexF[bins];
                _out = new ComplexF[bins];
                _keep = bins / bank.Overlap;
                // The fraction of a bin left after the bin shift turns by −2π·fraction/bins per output
                (_stepSin, _stepCos) = Math.SinCos(-2.0 * Math.PI * _fraction / bins);
            }

            /// <summary>Channel centre, relative to the stream's centre frequency.</summary>
            public double OffsetHz { get; }

            /// <summary>Width of the flat passband.</summary>
            public double BandwidthHz { get; }

            /// <summary>FFT bins the channel takes.</summary>
            public int Bins => _inverse.Size;

            /// <summary>Input samples per output sample.</summary>
            public int Decimation => _bank.FftSize / Bins;

            public double OutputSampleRateHz => _bank.InputSampleRateHz / Decimation;

            /// <summary>The samples the last <see cref="FftChannelBank.Process"/> call produced. Valid until the next call.</summary>
            public ReadOnlySpan<ComplexF> Output => _output.AsSpan(0, _outputCount);

            internal void ClearOutput() => _outputCount = 0;

            /// <summary>Takes this channel's bins from one block's spectrum and appends the block's outputs.</summary>
            internal void Extract(ReadOnlySpan<ComplexF> spectrum, long block, long blockStart)
            {
                if (_outputCount + _keep > _output.Length)
                    Array.Resize(ref _output, Math.Max(_outputCount + _keep, _output.Length * 2));
                Write(spectrum, block, blockStart, _output.AsSpan(_outputCount, _keep), _in, _out);
                _outputCount += _keep;
            }

            /// <summary>Makes room for <paramref name="blocks"/> blocks' outputs, written by <see cref="ExtractInto"/> in any order.</summary>
            internal void Reserve(int blocks)
            {
                int count = _outputCount + blocks * _keep;
                if (count > _output.Length)
                    Array.Resize(ref _output, Math.Max(count, _output.Length * 2));
                _reserveBase = _outputCount;
                _outputCount = count;
            }

            private int _reserveBase;

            /// <summary>
            /// The parallel path: block number <paramref name="index"/> of those <see cref="Reserve"/>d, written in its
            /// place, with the caller's own scratch buffers (one set per thread).
            /// </summary>
            internal void ExtractInto(ReadOnlySpan<ComplexF> spectrum, long block, long blockStart, int index, ComplexF[] input, ComplexF[] output) =>
                Write(spectrum, block, blockStart, _output.AsSpan(_reserveBase + index * _keep, _keep), input, output);

            private void Write(ReadOnlySpan<ComplexF> spectrum, long block, long blockStart, Span<ComplexF> into, ComplexF[] input, ComplexF[] output)
            {
                int bins = input.Length;
                for (int q = 0; q < bins; q++)
                    input[q] = spectrum[_sourceBin[q]] * _weight[q];
                _inverse.Inverse(input, output);

                // Moving the centre bin to DC mixed with a phase that restarts at every block. Against the stream's
                // own clock the mixer is e^{−j2π·offset·t/rate}, so this block still needs
                // −2π·(centreBin·blockStart + fraction·t)/FftSize, with t the stream sample of each output. Both
                // terms are reduced to a fraction of a turn first, so the phase stays exact however long the stream runs.
                int n = _bank.FftSize;
                long binTurns = ((_centreBin * (blockStart % n)) % n + n) % n;
                double fractionTurns = _fraction * block / _bank.Overlap; // fraction · (block · Hop) / FftSize
                fractionTurns -= Math.Floor(fractionTurns);
                var (sin, cos) = Math.SinCos(-2.0 * Math.PI * ((double)binTurns / n + fractionTurns));

                int first = (bins - _keep) / 2;
                for (int i = 0; i < _keep; i++)
                {
                    var y = output[first + i];
                    into[i] = new ComplexF(
                        (float)(y.Real * cos - y.Imag * sin),
                        (float)(y.Real * sin + y.Imag * cos));
                    double nextCos = cos * _stepCos - sin * _stepSin;
                    sin = sin * _stepCos + cos * _stepSin;
                    cos = nextCos;
                }
            }
        }
    }
}
