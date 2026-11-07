using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// Vector256 (AVX2) inner loops for the hot DSP paths. Every kernel works on interleaved I/Q floats
    /// (a <see cref="ComplexF"/> span reinterpreted as float pairs), so even lanes are I and odd lanes are Q.
    /// Each kernel falls back to a scalar loop for the tail and when Vector256 is not hardware accelerated.
    /// Float sums are reassociated across lanes, so results can differ from a scalar loop in the last bits.
    /// </summary>
    internal static class SimdKernels
    {
        private static readonly Vector256<float> EvenLanes = Vector256.Create(1f, 0f, 1f, 0f, 1f, 0f, 1f, 0f);
        private static readonly Vector256<float> OddLanes = Vector256.Create(0f, 1f, 0f, 1f, 0f, 1f, 0f, 1f);
        private static readonly Vector256<float> PlusMinus = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);

        /// <summary>Σ (I² + Q²) over <paramref name="samples"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float SumMagnitudeSquared(ReadOnlySpan<ComplexF> samples)
        {
            var f = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float p = ref MemoryMarshal.GetReference(f);
            int n = f.Length;
            int i = 0;
            float sum = 0f;
            if (Vector256.IsHardwareAccelerated && n >= 8)
            {
                var acc = Vector256<float>.Zero;
                for (; i <= n - 8; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref p, (nuint)i);
                    acc += v * v;
                }
                sum = Vector256.Sum(acc);
            }
            for (; i < n; i++)
            {
                float v = Unsafe.Add(ref p, i);
                sum += v * v;
            }
            return sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowTapsTooShort() =>
            throw new ArgumentException("The tap span must be at least as long as the interleaved sample span.");

        /// <summary>
        /// Real-tap FIR dot product: Σ s[k]·h[k] for complex s and real h. <paramref name="tapsPairs"/> holds each tap
        /// twice (h0, h0, h1, h1, ...) so it lines up with the interleaved samples.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF DotRealTaps(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> tapsPairs)
        {
            var s = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float ps = ref MemoryMarshal.GetReference(s);
            int n = s.Length;
            // The loops below read the taps with unchecked offsets up to n, so a short tap span would read past it
            if (tapsPairs.Length < n)
                ThrowTapsTooShort();
            ref float ph = ref MemoryMarshal.GetReference(tapsPairs);
            int i = 0;
            float accR = 0f, accI = 0f;
            if (Vector256.IsHardwareAccelerated && n >= 8)
            {
                var acc0 = Vector256<float>.Zero;
                var acc1 = Vector256<float>.Zero;
                for (; i <= n - 16; i += 16)
                {
                    acc0 += Vector256.LoadUnsafe(ref ps, (nuint)i) * Vector256.LoadUnsafe(ref ph, (nuint)i);
                    acc1 += Vector256.LoadUnsafe(ref ps, (nuint)(i + 8)) * Vector256.LoadUnsafe(ref ph, (nuint)(i + 8));
                }
                for (; i <= n - 8; i += 8)
                {
                    acc0 += Vector256.LoadUnsafe(ref ps, (nuint)i) * Vector256.LoadUnsafe(ref ph, (nuint)i);
                }
                var acc = acc0 + acc1;
                accR = Vector256.Dot(acc, EvenLanes);
                accI = Vector256.Dot(acc, OddLanes);
            }
            for (; i < n; i += 2)
            {
                float h = Unsafe.Add(ref ph, i);
                accR += Unsafe.Add(ref ps, i) * h;
                accI += Unsafe.Add(ref ps, i + 1) * h;
            }
            return new ComplexF(accR, accI);
        }

        /// <summary>
        /// Complex-tap FIR dot product: Σ s[k]·h[k] for complex s and h. <paramref name="taps"/> is (hR, hI, ...) and
        /// <paramref name="tapsSwapped"/> is (hI, hR, ...), which avoids lane shuffles in the loop:
        /// s·h gives (sR·hR, sI·hI) → real part = even − odd; s·swap(h) gives (sR·hI, sI·hR) → imag part = sum.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF DotComplexTaps(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> taps, ReadOnlySpan<float> tapsSwapped)
        {
            var s = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float ps = ref MemoryMarshal.GetReference(s);
            int n = s.Length;
            if (taps.Length < n || tapsSwapped.Length < n)
                ThrowTapsTooShort();
            ref float ph = ref MemoryMarshal.GetReference(taps);
            ref float phs = ref MemoryMarshal.GetReference(tapsSwapped);
            int i = 0;
            float accR = 0f, accI = 0f;
            if (Vector256.IsHardwareAccelerated && n >= 8)
            {
                var re = Vector256<float>.Zero;
                var im = Vector256<float>.Zero;
                for (; i <= n - 8; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref ps, (nuint)i);
                    re += v * Vector256.LoadUnsafe(ref ph, (nuint)i);
                    im += v * Vector256.LoadUnsafe(ref phs, (nuint)i);
                }
                accR = Vector256.Dot(re, PlusMinus);
                accI = Vector256.Sum(im);
            }
            for (; i < n; i += 2)
            {
                float sR = Unsafe.Add(ref ps, i), sI = Unsafe.Add(ref ps, i + 1);
                float hR = Unsafe.Add(ref ph, i), hI = Unsafe.Add(ref ph, i + 1);
                accR += sR * hR - sI * hI;
                accI += sR * hI + sI * hR;
            }
            return new ComplexF(accR, accI);
        }
    }
}
