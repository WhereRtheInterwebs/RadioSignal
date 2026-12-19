using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// SIMD inner loops for the hot DSP paths. Every kernel works on interleaved I/Q floats (a <see cref="ComplexF"/>
    /// span reinterpreted as float pairs), so even lanes are I and odd lanes are Q.
    /// Each public kernel picks the widest accelerated path: Vector256 (AVX2 on x64), else Vector128 (SSE on x64,
    /// NEON on ARM64 such as Android phones, whose vectors are 128 bits wide), else a scalar loop. The
    /// <c>IsHardwareAccelerated</c> checks are JIT-time constants, so the dispatch costs nothing in the loops that call
    /// these. The width-specific variants are internal so tests can check each path on any machine that supports it.
    /// <para>
    /// The Vector128 loops keep as few loop-carried accumulators as possible and sum several products in
    /// temporaries within each iteration. Mono (the .NET runtime on Android) keeps values in registers only within
    /// a basic block, so every accumulator carried around a loop is stored to and reloaded from the stack on each
    /// iteration (seen in the AOT disassembly on a Pixel 9). The usual desktop idiom, several independent
    /// accumulators, multiplies those spills. One or two accumulators per 16 floats keeps them rare, and RyuJIT
    /// still gets independent work within each iteration.
    /// </para>
    /// Float sums are reassociated across lanes, so results can differ from a scalar loop in the last bits.
    /// </summary>
    /// <summary>Which SIMD width a kernel runs on, for code and tests that pick one explicitly.</summary>
    internal enum SimdPath
    {
        Scalar,
        Vector128,
        Vector256
    }

    internal static class SimdKernels
    {
        private static readonly Vector256<float> EvenLanes256 = Vector256.Create(1f, 0f, 1f, 0f, 1f, 0f, 1f, 0f);
        private static readonly Vector256<float> OddLanes256 = Vector256.Create(0f, 1f, 0f, 1f, 0f, 1f, 0f, 1f);
        private static readonly Vector256<float> PlusMinus256 = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);
        private static readonly Vector128<float> EvenLanes128 = Vector128.Create(1f, 0f, 1f, 0f);
        private static readonly Vector128<float> OddLanes128 = Vector128.Create(0f, 1f, 0f, 1f);
        private static readonly Vector128<float> PlusMinus128 = Vector128.Create(1f, -1f, 1f, -1f);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowTapsTooShort() =>
            throw new ArgumentException("The tap span must be at least as long as the interleaved sample span.");

        // ---------------------------------------------------------------------------------------------------------
        // Σ (I² + Q²)
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>Σ (I² + Q²) over <paramref name="samples"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float SumMagnitudeSquared(ReadOnlySpan<ComplexF> samples)
        {
            if (Vector256.IsHardwareAccelerated) return SumMagnitudeSquared256(samples);
            if (Vector128.IsHardwareAccelerated) return SumMagnitudeSquared128(samples);
            return SumMagnitudeSquaredScalar(MemoryMarshal.Cast<ComplexF, float>(samples), 0, 0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float SumMagnitudeSquared256(ReadOnlySpan<ComplexF> samples)
        {
            var f = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float p = ref MemoryMarshal.GetReference(f);
            int n = f.Length;
            int i = 0;
            float sum = 0f;
            if (n >= 8)
            {
                var acc = Vector256<float>.Zero;
                for (; i <= n - 8; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref p, (nuint)i);
                    acc += v * v;
                }
                sum = Vector256.Sum(acc);
            }
            return SumMagnitudeSquaredScalar(f, i, sum);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static float SumMagnitudeSquared128(ReadOnlySpan<ComplexF> samples)
        {
            var f = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float p = ref MemoryMarshal.GetReference(f);
            int n = f.Length;
            int i = 0;
            float sum = 0f;
            if (n >= 4)
            {
                // One loop-carried accumulator, several products summed in temporaries first (see the class notes)
                var acc = Vector128<float>.Zero;
                for (; i <= n - 16; i += 16)
                {
                    var v0 = Vector128.LoadUnsafe(ref p, (nuint)i);
                    var v1 = Vector128.LoadUnsafe(ref p, (nuint)(i + 4));
                    var v2 = Vector128.LoadUnsafe(ref p, (nuint)(i + 8));
                    var v3 = Vector128.LoadUnsafe(ref p, (nuint)(i + 12));
                    acc += (v0 * v0 + v1 * v1) + (v2 * v2 + v3 * v3);
                }
                for (; i <= n - 4; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref p, (nuint)i);
                    acc += v * v;
                }
                sum = Vector128.Sum(acc);
            }
            return SumMagnitudeSquaredScalar(f, i, sum);
        }

        /// <summary>The scalar loop, from float index <paramref name="start"/> on, added to <paramref name="sum"/>.</summary>
        internal static float SumMagnitudeSquaredScalar(ReadOnlySpan<float> f, int start, float sum)
        {
            ref float p = ref MemoryMarshal.GetReference(f);
            for (int i = start; i < f.Length; i++)
            {
                float v = Unsafe.Add(ref p, i);
                sum += v * v;
            }
            return sum;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Real-tap FIR dot product
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Real-tap FIR dot product: Σ s[k]·h[k] for complex s and real h. <paramref name="tapsPairs"/> holds each tap
        /// twice (h0, h0, h1, h1, ...) so it lines up with the interleaved samples.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF DotRealTaps(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> tapsPairs)
        {
            if (Vector256.IsHardwareAccelerated) return DotRealTaps256(samples, tapsPairs);
            if (Vector128.IsHardwareAccelerated) return DotRealTaps128(samples, tapsPairs);
            return DotRealTapsScalar(samples, tapsPairs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ComplexF DotRealTaps256(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> tapsPairs)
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
            if (n >= 8)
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
                accR = Vector256.Dot(acc, EvenLanes256);
                accI = Vector256.Dot(acc, OddLanes256);
            }
            return DotRealTapsTail(ref ps, ref ph, i, n, accR, accI);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ComplexF DotRealTaps128(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> tapsPairs)
        {
            var s = MemoryMarshal.Cast<ComplexF, float>(samples);
            ref float ps = ref MemoryMarshal.GetReference(s);
            int n = s.Length;
            if (tapsPairs.Length < n)
                ThrowTapsTooShort();
            ref float ph = ref MemoryMarshal.GetReference(tapsPairs);
            int i = 0;
            float accR = 0f, accI = 0f;
            if (n >= 4)
            {
                // 16 floats (8 complex taps) per pass into one loop-carried accumulator (see the class notes)
                var acc = Vector128<float>.Zero;
                for (; i <= n - 16; i += 16)
                {
                    var p0 = Vector128.LoadUnsafe(ref ps, (nuint)i) * Vector128.LoadUnsafe(ref ph, (nuint)i);
                    var p1 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 4)) * Vector128.LoadUnsafe(ref ph, (nuint)(i + 4));
                    var p2 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 8)) * Vector128.LoadUnsafe(ref ph, (nuint)(i + 8));
                    var p3 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 12)) * Vector128.LoadUnsafe(ref ph, (nuint)(i + 12));
                    acc += (p0 + p1) + (p2 + p3);
                }
                for (; i <= n - 4; i += 4)
                {
                    acc += Vector128.LoadUnsafe(ref ps, (nuint)i) * Vector128.LoadUnsafe(ref ph, (nuint)i);
                }
                accR = Vector128.Dot(acc, EvenLanes128);
                accI = Vector128.Dot(acc, OddLanes128);
            }
            return DotRealTapsTail(ref ps, ref ph, i, n, accR, accI);
        }

        internal static ComplexF DotRealTapsScalar(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> tapsPairs)
        {
            var s = MemoryMarshal.Cast<ComplexF, float>(samples);
            if (tapsPairs.Length < s.Length)
                ThrowTapsTooShort();
            return DotRealTapsTail(ref MemoryMarshal.GetReference(s), ref MemoryMarshal.GetReference(tapsPairs), 0, s.Length, 0f, 0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ComplexF DotRealTapsTail(ref float ps, ref float ph, int i, int n, float accR, float accI)
        {
            for (; i < n; i += 2)
            {
                float h = Unsafe.Add(ref ph, i);
                accR += Unsafe.Add(ref ps, i) * h;
                accI += Unsafe.Add(ref ps, i + 1) * h;
            }
            return new ComplexF(accR, accI);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Complex-tap FIR dot product
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Complex-tap FIR dot product: Σ s[k]·h[k] for complex s and h. <paramref name="taps"/> is (hR, hI, ...) and
        /// <paramref name="tapsSwapped"/> is (hI, hR, ...), which avoids lane shuffles in the loop:
        /// s·h gives (sR·hR, sI·hI) → real part = even − odd; s·swap(h) gives (sR·hI, sI·hR) → imag part = sum.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF DotComplexTaps(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> taps, ReadOnlySpan<float> tapsSwapped)
        {
            if (Vector256.IsHardwareAccelerated) return DotComplexTaps256(samples, taps, tapsSwapped);
            if (Vector128.IsHardwareAccelerated) return DotComplexTaps128(samples, taps, tapsSwapped);
            return DotComplexTapsScalar(samples, taps, tapsSwapped);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ComplexF DotComplexTaps256(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> taps, ReadOnlySpan<float> tapsSwapped)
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
            if (n >= 8)
            {
                var re = Vector256<float>.Zero;
                var im = Vector256<float>.Zero;
                for (; i <= n - 8; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref ps, (nuint)i);
                    re += v * Vector256.LoadUnsafe(ref ph, (nuint)i);
                    im += v * Vector256.LoadUnsafe(ref phs, (nuint)i);
                }
                accR = Vector256.Dot(re, PlusMinus256);
                accI = Vector256.Sum(im);
            }
            return DotComplexTapsTail(ref ps, ref ph, i, n, accR, accI);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ComplexF DotComplexTaps128(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> taps, ReadOnlySpan<float> tapsSwapped)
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
            if (n >= 4)
            {
                // 16 floats (8 complex taps) per pass into two loop-carried accumulators (see the class notes)
                var re = Vector128<float>.Zero;
                var im = Vector128<float>.Zero;
                for (; i <= n - 16; i += 16)
                {
                    var v0 = Vector128.LoadUnsafe(ref ps, (nuint)i);
                    var v1 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 4));
                    var v2 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 8));
                    var v3 = Vector128.LoadUnsafe(ref ps, (nuint)(i + 12));
                    re += (v0 * Vector128.LoadUnsafe(ref ph, (nuint)i) + v1 * Vector128.LoadUnsafe(ref ph, (nuint)(i + 4)))
                        + (v2 * Vector128.LoadUnsafe(ref ph, (nuint)(i + 8)) + v3 * Vector128.LoadUnsafe(ref ph, (nuint)(i + 12)));
                    im += (v0 * Vector128.LoadUnsafe(ref phs, (nuint)i) + v1 * Vector128.LoadUnsafe(ref phs, (nuint)(i + 4)))
                        + (v2 * Vector128.LoadUnsafe(ref phs, (nuint)(i + 8)) + v3 * Vector128.LoadUnsafe(ref phs, (nuint)(i + 12)));
                }
                for (; i <= n - 4; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref ps, (nuint)i);
                    re += v * Vector128.LoadUnsafe(ref ph, (nuint)i);
                    im += v * Vector128.LoadUnsafe(ref phs, (nuint)i);
                }
                accR = Vector128.Dot(re, PlusMinus128);
                accI = Vector128.Sum(im);
            }
            return DotComplexTapsTail(ref ps, ref ph, i, n, accR, accI);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ComplexF DotComplexTapsScalar(ReadOnlySpan<ComplexF> samples, ReadOnlySpan<float> taps, ReadOnlySpan<float> tapsSwapped)
        {
            var s = MemoryMarshal.Cast<ComplexF, float>(samples);
            if (taps.Length < s.Length || tapsSwapped.Length < s.Length)
                ThrowTapsTooShort();
            return DotComplexTapsTail(ref MemoryMarshal.GetReference(s), ref MemoryMarshal.GetReference(taps), 0, s.Length, 0f, 0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ComplexF DotComplexTapsTail(ref float ps, ref float ph, int i, int n, float accR, float accI)
        {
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
