using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Streaming polyphase resampler for real samples: changes the rate by <c>Up / Down</c> (312.5 kHz to 48 kHz is
    /// 96 / 625) and low-pass filters in the same pass, computing only the outputs that are kept. History carries
    /// from one <see cref="Process"/> call to the next, so chunking the stream changes nothing.
    /// <para>
    /// The coefficients live in an immutable <see cref="Design"/> that any number of resamplers can share (one table
    /// for every FM station). Not thread-safe: one producer feeds one instance.
    /// </para>
    /// </summary>
    public sealed class RationalResampler
    {
        /// <summary>The filter of a resampler, split into one coefficient set per output phase.</summary>
        public sealed class Design
        {
            internal Design(int up, int down, int tapsPerPhase, float[] phases)
            {
                Up = up;
                Down = down;
                TapsPerPhase = tapsPerPhase;
                Phases = phases;
            }

            public int Up { get; }

            public int Down { get; }

            /// <summary>Input samples each output is computed from.</summary>
            public int TapsPerPhase { get; }

            /// <summary>Phase p's coefficients at [p × TapsPerPhase ..), oldest input first.</summary>
            internal float[] Phases { get; }
        }

        /// <summary>
        /// Splits a low-pass prototype designed at <c>input rate × up</c> (unity DC gain) into phases. The prototype's
        /// cutoff must be below half of the lower of the two rates.
        /// </summary>
        public static Design CreateDesign(int up, int down, ReadOnlySpan<float> prototype)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(up, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(down, 1);
            if (prototype.IsEmpty)
                throw new ArgumentException("The prototype filter is empty.", nameof(prototype));

            int tapsPerPhase = (prototype.Length + up - 1) / up;
            var phases = new float[up * tapsPerPhase];
            for (int p = 0; p < up; p++)
            {
                for (int i = 0; i < tapsPerPhase; i++)
                {
                    int tap = p + i * up;
                    // Tap i weights the input i samples back; stored reversed, so a phase is a plain dot product
                    // over a run of inputs. × up restores the gain lost by zero-stuffing.
                    phases[p * tapsPerPhase + (tapsPerPhase - 1 - i)] = tap < prototype.Length ? prototype[tap] * up : 0f;
                }
            }
            return new Design(up, down, tapsPerPhase, phases);
        }

        /// <summary>
        /// A design that is flat up to <paramref name="passHz"/> and at least <paramref name="attenuationDb"/> down
        /// from <paramref name="stopHz"/> on (a Kaiser-windowed sinc, sized by Kaiser's formula).
        /// </summary>
        public static Design CreateLowpass(double inputSampleRateHz, int up, int down, double passHz, double stopHz, double attenuationDb = 60.0)
        {
            if (!(inputSampleRateHz > 0))
                throw new ArgumentOutOfRangeException(nameof(inputSampleRateHz));
            if (!(passHz > 0) || !(stopHz > passHz))
                throw new ArgumentOutOfRangeException(nameof(stopHz), "The stopband must start above the passband.");
            if (!(attenuationDb > 21))
                throw new ArgumentOutOfRangeException(nameof(attenuationDb));
            ArgumentOutOfRangeException.ThrowIfLessThan(up, 1);

            double beta = attenuationDb > 50 ? 0.1102 * (attenuationDb - 8.7)
                        : 0.5842 * Math.Pow(attenuationDb - 21, 0.4) + 0.07886 * (attenuationDb - 21);
            int tapsPerPhase = Math.Max(4, (int)Math.Ceiling((attenuationDb - 7.95) / (14.36 * (stopHz - passHz) / inputSampleRateHz)));
            int length = tapsPerPhase * up;

            // Designed at the zero-stuffed rate (input rate × up), cutoff in the middle of the transition band
            double cutoff = (passHz + stopHz) / 2 / (inputSampleRateHz * up); // cycles per sample
            double mid = (length - 1) / 2.0;
            double window0 = BesselI0(beta);
            var prototype = new float[length];
            var taps = new double[length];
            double sum = 0;
            for (int i = 0; i < length; i++)
            {
                double k = i - mid;
                double sinc = Math.Abs(k) < 1e-9 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * k) / (Math.PI * k);
                double r = k / mid;
                taps[i] = sinc * BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / window0;
                sum += taps[i];
            }
            for (int i = 0; i < length; i++)
                prototype[i] = (float)(taps[i] / sum);
            return CreateDesign(up, down, prototype);
        }

        /// <summary>Modified Bessel function of the first kind, order zero (power series).</summary>
        private static double BesselI0(double x)
        {
            double sum = 1, term = 1, half = x / 2;
            for (int k = 1; k < 64; k++)
            {
                term *= half / k * (half / k);
                sum += term;
                if (term < sum * 1e-16)
                    break;
            }
            return sum;
        }

        private readonly Design _design;
        private float[] _buffer;
        private int _count;   // valid samples in _buffer
        private int _next;    // index in _buffer of the newest input the next output uses
        private int _phase;

        public RationalResampler(Design design)
        {
            _design = design ?? throw new ArgumentNullException(nameof(design));
            _buffer = new float[Math.Max(4096, 4 * design.TapsPerPhase)];
            Reset();
        }

        public Design Filter => _design;

        /// <summary>Forgets all history: the stream starts again, as if preceded by zeros.</summary>
        public void Reset()
        {
            int history = _design.TapsPerPhase - 1;
            Array.Clear(_buffer, 0, history);
            _count = history;
            _next = history;
            _phase = 0;
        }

        /// <summary>
        /// Starts this resampler in step with <paramref name="other"/> (same <see cref="Design"/>): from now on both
        /// produce the same number of outputs, at the same instants, for the same number of inputs. This one's
        /// history is silence.
        /// </summary>
        public void AlignWith(RationalResampler other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (!ReferenceEquals(other._design, _design))
                throw new ArgumentException("Both resamplers must share one design.", nameof(other));
            if (_buffer.Length < other._count)
                _buffer = new float[other._buffer.Length];
            Array.Clear(_buffer, 0, other._count);
            _count = other._count;
            _next = other._next;
            _phase = other._phase;
        }

        /// <summary>Most outputs <see cref="Process"/> can produce from <paramref name="inputCount"/> more samples.</summary>
        public int MaxOutputCount(int inputCount) =>
            (int)Math.Min(int.MaxValue, ((long)inputCount + _count) * _design.Up / _design.Down + 2);

        /// <summary>
        /// Appends <paramref name="input"/> and writes every output that is now complete. Returns how many were
        /// written; if <paramref name="output"/> is too short the rest come out on the next call.
        /// </summary>
        public int Process(ReadOnlySpan<float> input, Span<float> output)
        {
            if (_count + input.Length > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_count + input.Length, _buffer.Length * 2));
            input.CopyTo(_buffer.AsSpan(_count));
            _count += input.Length;

            int taps = _design.TapsPerPhase, up = _design.Up, down = _design.Down;
            ref float samples = ref MemoryMarshal.GetArrayDataReference(_buffer);
            ref float phases = ref MemoryMarshal.GetArrayDataReference(_design.Phases);
            int produced = 0;
            while (_next < _count && produced < output.Length)
            {
                output[produced++] = Dot(ref Unsafe.Add(ref samples, _next - taps + 1), ref Unsafe.Add(ref phases, _phase * taps), taps);
                _phase += down;
                _next += _phase / up;
                _phase %= up;
            }

            // Drop what no later output reaches back to
            int drop = Math.Min(_next - (taps - 1), _count);
            if (drop > 0)
            {
                Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
                _count -= drop;
                _next -= drop;
            }
            return produced;
        }

        private static float Dot(ref float a, ref float b, int count)
        {
            int i = 0;
            float sum = 0f;
            if (Vector.IsHardwareAccelerated && count >= Vector<float>.Count)
            {
                var acc = Vector<float>.Zero;
                for (; i <= count - Vector<float>.Count; i += Vector<float>.Count)
                    acc += Vector.LoadUnsafe(ref a, (nuint)i) * Vector.LoadUnsafe(ref b, (nuint)i);
                sum = Vector.Sum(acc);
            }
            for (; i < count; i++)
                sum += Unsafe.Add(ref a, i) * Unsafe.Add(ref b, i);
            return sum;
        }
    }
}
