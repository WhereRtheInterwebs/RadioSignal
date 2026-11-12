using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Single-precision complex FFT for power-of-two sizes, fast enough to run on every sample of a 20 MSPS stream
    /// (MathNet's transform works on double-precision <see cref="System.Numerics.Complex"/> and is several times
    /// slower). Radix-2, with the bit-reversal folded into the copy from source to destination and SIMD butterflies
    /// on the interleaved I/Q floats (Vector256, else Vector128, else scalar, as in <see cref="SimdKernels"/>).
    /// <para>
    /// Neither direction scales: <see cref="Forward"/> of a unit tone at bin k gives <see cref="Size"/> at bin k, and
    /// <see cref="Inverse"/> of <see cref="Forward"/> gives the input × <see cref="Size"/>. An instance is immutable
    /// after construction, so any number of threads can transform with it at once.
    /// </para>
    /// </summary>
    public sealed class FloatFft
    {
        private readonly int[] _reverse;
        // Twiddles of the stage with half-length h start at float 2·(h − 1): per twiddle w = wr + j·wi,
        // _twDup holds (wr, wr) and the sign tables hold (−wi, +wi), so b·w = b·dup + swap(b)·sign.
        private readonly float[] _twDup;
        private readonly float[] _twForward;
        private readonly float[] _twInverse;

        public FloatFft(int size)
        {
            if (size < 4 || (size & (size - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(size), "The FFT size must be a power of two, at least 4.");
            Size = size;

            int bits = System.Numerics.BitOperations.Log2((uint)size);
            _reverse = new int[size];
            for (int i = 0; i < size; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++)
                    r |= ((i >> b) & 1) << (bits - 1 - b);
                _reverse[i] = r;
            }

            _twDup = new float[2 * (size - 1)];
            _twForward = new float[2 * (size - 1)];
            _twInverse = new float[2 * (size - 1)];
            for (int half = 1; half < size; half <<= 1)
            {
                int at = 2 * (half - 1);
                for (int j = 0; j < half; j++)
                {
                    var (sin, cos) = Math.SinCos(Math.PI * j / half);
                    _twDup[at + 2 * j] = (float)cos;
                    _twDup[at + 2 * j + 1] = (float)cos;
                    // Forward: w = cos − j·sin, so (−wi, +wi) = (sin, −sin)
                    _twForward[at + 2 * j] = (float)sin;
                    _twForward[at + 2 * j + 1] = (float)-sin;
                    _twInverse[at + 2 * j] = (float)-sin;
                    _twInverse[at + 2 * j + 1] = (float)sin;
                }
            }
        }

        public int Size { get; }

        private static SimdPath BestPath =>
            Vector256.IsHardwareAccelerated ? SimdPath.Vector256 :
            Vector128.IsHardwareAccelerated ? SimdPath.Vector128 : SimdPath.Scalar;

        /// <summary>
        /// X[k] = Σ x[n]·e^{−j2πkn/N}, unscaled. Both spans must be <see cref="Size"/> long and must not overlap.
        /// </summary>
        public void Forward(ReadOnlySpan<ComplexF> source, Span<ComplexF> destination) =>
            Transform(source, destination, inverse: false, BestPath);

        /// <summary>
        /// x[n] = Σ X[k]·e^{+j2πkn/N}, unscaled (divide by <see cref="Size"/> to undo <see cref="Forward"/>). Both spans
        /// must be <see cref="Size"/> long and must not overlap.
        /// </summary>
        public void Inverse(ReadOnlySpan<ComplexF> source, Span<ComplexF> destination) =>
            Transform(source, destination, inverse: true, BestPath);

        internal void Transform(ReadOnlySpan<ComplexF> source, Span<ComplexF> destination, bool inverse, SimdPath path)
        {
            int n = Size;
            if (source.Length != n || destination.Length != n)
                throw new ArgumentException($"Both spans must hold exactly {n} samples.");
            if (source.Overlaps(destination))
                throw new ArgumentException("The source and destination must not overlap.");

            // Bit-reversed copy: the transform then runs in place on the destination
            ref ComplexF src = ref MemoryMarshal.GetReference(source);
            ref ComplexF dst = ref MemoryMarshal.GetReference(destination);
            ref int rev = ref MemoryMarshal.GetArrayDataReference(_reverse);
            for (int i = 0; i < n; i++)
                Unsafe.Add(ref dst, Unsafe.Add(ref rev, i)) = Unsafe.Add(ref src, i);

            ref float x = ref Unsafe.As<ComplexF, float>(ref dst);
            ref float dup = ref MemoryMarshal.GetArrayDataReference(_twDup);
            ref float sign = ref MemoryMarshal.GetArrayDataReference(inverse ? _twInverse : _twForward);

            for (int half = 1; half < n; half <<= 1)
            {
                ref float stageDup = ref Unsafe.Add(ref dup, 2 * (half - 1));
                ref float stageSign = ref Unsafe.Add(ref sign, 2 * (half - 1));
                if (half >= 4 && path == SimdPath.Vector256)
                    Stage256(ref x, n, half, ref stageDup, ref stageSign);
                else if (half >= 2 && path != SimdPath.Scalar)
                    Stage128(ref x, n, half, ref stageDup, ref stageSign);
                else if (half == 1 && path != SimdPath.Scalar)
                    FirstStage128(ref x, n);
                else
                    StageScalar(ref x, n, half, ref stageDup, ref stageSign);
            }
        }

        /// <summary>The first stage (pairs of neighbours, twiddle 1): (a, b) → (a + b, a − b).</summary>
        private static void FirstStage128(ref float x, int n)
        {
            var signs = Vector128.Create(1f, 1f, -1f, -1f);
            for (int i = 0; i < 2 * n; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref x, (nuint)i);                      // ar ai br bi
                var swapped = Vector128.Shuffle(v, Vector128.Create(2, 3, 0, 1));   // br bi ar ai
                (v * signs + swapped).StoreUnsafe(ref x, (nuint)i);                 // a + b, a − b
            }
        }

        private static void Stage256(ref float x, int n, int half, ref float dup, ref float sign)
        {
            int halfFloats = 2 * half;
            for (int i = 0; i < 2 * n; i += 2 * halfFloats)
            {
                for (int j = 0; j < halfFloats; j += 8)
                {
                    var a = Vector256.LoadUnsafe(ref x, (nuint)(i + j));
                    var b = Vector256.LoadUnsafe(ref x, (nuint)(i + j + halfFloats));
                    var t = b * Vector256.LoadUnsafe(ref dup, (nuint)j)
                          + Vector256.Shuffle(b, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6)) * Vector256.LoadUnsafe(ref sign, (nuint)j);
                    (a + t).StoreUnsafe(ref x, (nuint)(i + j));
                    (a - t).StoreUnsafe(ref x, (nuint)(i + j + halfFloats));
                }
            }
        }

        private static void Stage128(ref float x, int n, int half, ref float dup, ref float sign)
        {
            int halfFloats = 2 * half;
            for (int i = 0; i < 2 * n; i += 2 * halfFloats)
            {
                for (int j = 0; j < halfFloats; j += 4)
                {
                    var a = Vector128.LoadUnsafe(ref x, (nuint)(i + j));
                    var b = Vector128.LoadUnsafe(ref x, (nuint)(i + j + halfFloats));
                    var t = b * Vector128.LoadUnsafe(ref dup, (nuint)j)
                          + Vector128.Shuffle(b, Vector128.Create(1, 0, 3, 2)) * Vector128.LoadUnsafe(ref sign, (nuint)j);
                    (a + t).StoreUnsafe(ref x, (nuint)(i + j));
                    (a - t).StoreUnsafe(ref x, (nuint)(i + j + halfFloats));
                }
            }
        }

        private static void StageScalar(ref float x, int n, int half, ref float dup, ref float sign)
        {
            int halfFloats = 2 * half;
            for (int i = 0; i < 2 * n; i += 2 * halfFloats)
            {
                for (int j = 0; j < halfFloats; j += 2)
                {
                    float wr = Unsafe.Add(ref dup, j);
                    float wi = Unsafe.Add(ref sign, j + 1);
                    ref float ar = ref Unsafe.Add(ref x, i + j);
                    ref float ai = ref Unsafe.Add(ref x, i + j + 1);
                    ref float br = ref Unsafe.Add(ref x, i + j + halfFloats);
                    ref float bi = ref Unsafe.Add(ref x, i + j + halfFloats + 1);
                    float tr = br * wr - bi * wi;
                    float ti = br * wi + bi * wr;
                    br = ar - tr;
                    bi = ai - ti;
                    ar += tr;
                    ai += ti;
                }
            }
        }
    }
}
