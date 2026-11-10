using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// High-performance 32-bit single-precision complex number (8 bytes vs 16 bytes for System.Numerics.Complex).
    /// Halves memory bandwidth and prevents Large Object Heap (LOH) thrashing at high SDR sample rates.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct ComplexF : IEquatable<ComplexF>
    {
        public readonly float Real;
        public readonly float Imag;

        public static readonly ComplexF Zero = new(0f, 0f);
        public static readonly ComplexF One = new(1f, 0f);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComplexF(float real, float imag)
        {
            Real = real;
            Imag = imag;
        }

        public float MagnitudeSquared
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Real * Real + Imag * Imag;
        }

        public float Magnitude
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => MathF.Sqrt(Real * Real + Imag * Imag);
        }

        public float Phase
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => MathF.Atan2(Imag, Real);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF FromPolar(float magnitude, float phaseRadians)
        {
            var (sin, cos) = MathF.SinCos(phaseRadians);
            return new ComplexF(magnitude * cos, magnitude * sin);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF Exp(float phaseRadians)
        {
            var (sin, cos) = MathF.SinCos(phaseRadians);
            return new ComplexF(cos, sin);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ComplexF Conjugate() => new(Real, -Imag);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Complex ToDoubleComplex() => new(Real, Imag);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF operator +(ComplexF a, ComplexF b) =>
            new(a.Real + b.Real, a.Imag + b.Imag);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF operator -(ComplexF a, ComplexF b) =>
            new(a.Real - b.Real, a.Imag - b.Imag);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF operator *(ComplexF a, ComplexF b) =>
            new(a.Real * b.Real - a.Imag * b.Imag, a.Real * b.Imag + a.Imag * b.Real);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF operator *(ComplexF a, float scalar) =>
            new(a.Real * scalar, a.Imag * scalar);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ComplexF operator *(float scalar, ComplexF a) =>
            new(a.Real * scalar, a.Imag * scalar);

        /// <summary>
        /// Converts raw HackRF signed 8-bit interleaved I/Q bytes into a ComplexF span with DC offset removal.
        /// Pre-computes a 256-entry lookup table for fast byte-to-float conversion.
        /// </summary>
        private static readonly float[] SByteToFloatLut = CreateLut();

        private static float[] CreateLut()
        {
            var lut = new float[256];
            for (int i = 0; i < 256; i++)
            {
                sbyte sb = unchecked((sbyte)i);
                lut[i] = sb; // Keep scale in [-128, 127] for consistent dB reference
            }
            return lut;
        }

        /// <summary>
        /// The hardware ADC DC offset that <see cref="ConvertFromHackRfBytes(ReadOnlySpan{byte}, Span{ComplexF}, bool)"/> removes: the median I and median Q
        /// (whole sbyte values) over up to ~1024 subsampled points. (0, 0) for fewer than 64 samples.
        /// </summary>
        public static (float I, float Q) EstimateHackRfDcOffset(ReadOnlySpan<byte> rawIqBytes)
        {
            int sampleCount = rawIqBytes.Length / 2;
            if (sampleCount < 64) return (0f, 0f);

            var lut = SByteToFloatLut;
            float dcI = 0f;
            float dcQ = 0f;

            // Estimate quiescent ADC DC offset using a fast 256-bin histogram median over 1024 subsampled points.
            // Because OOK bursts are OFF >60% of the time, the median measures the true OFF-state hardware zero level!
            Span<int> histI = stackalloc int[256];
            Span<int> histQ = stackalloc int[256];
            int step = Math.Max(1, sampleCount / 1024);
            int count = 0;

            for (int i = 0; i < sampleCount; i += step)
            {
                histI[rawIqBytes[2 * i]]++;
                histQ[rawIqBytes[2 * i + 1]]++;
                count++;
            }

            int half = count / 2;
            int accI = 0, accQ = 0;
            for (int b = 0; b < 256; b++)
            {
                // Map unsigned byte index in order of signed sbyte [-128..127]: indices 128..255 then 0..127
                int idx = (b + 128) & 0xFF;
                accI += histI[idx];
                if (accI >= half) { dcI = lut[idx]; break; }
            }
            for (int b = 0; b < 256; b++)
            {
                int idx = (b + 128) & 0xFF;
                accQ += histQ[idx];
                if (accQ >= half) { dcQ = lut[idx]; break; }
            }

            return (dcI, dcQ);
        }

        /// <summary>
        /// Converts interleaved signed 8-bit I/Q bytes into ComplexF samples and removes hardware ADC DC offset
        /// using the median (quiescent baseline) rather than the mean so on-frequency OOK bursts are never inverted into the OFF gaps!
        /// </summary>
        public static int ConvertFromHackRfBytes(ReadOnlySpan<byte> rawIqBytes, Span<ComplexF> destination, bool removeDc = true) =>
            ConvertFromHackRfBytes(rawIqBytes, destination, removeDc,
                Vector256.IsHardwareAccelerated ? SimdPath.Vector256 :
                Vector128.IsHardwareAccelerated ? SimdPath.Vector128 : SimdPath.Scalar);

        /// <summary>
        /// <see cref="ConvertFromHackRfBytes(ReadOnlySpan{byte}, Span{ComplexF}, bool)"/> on a chosen SIMD path, so tests
        /// can check each one. Asking for a path the CPU does not accelerate falls back to the next narrower one.
        /// </summary>
        internal static int ConvertFromHackRfBytes(ReadOnlySpan<byte> rawIqBytes, Span<ComplexF> destination, bool removeDc, SimdPath path)
        {
            int sampleCount = Math.Min(rawIqBytes.Length / 2, destination.Length);
            if (sampleCount == 0) return 0;

            var lut = SByteToFloatLut;

            var (dcI, dcQ) = removeDc ? EstimateHackRfDcOffset(rawIqBytes.Slice(0, sampleCount * 2)) : (0f, 0f);

            if (path == SimdPath.Vector256 && !Vector256.IsHardwareAccelerated) path = SimdPath.Vector128;
            if (path == SimdPath.Vector128 && !Vector128.IsHardwareAccelerated) path = SimdPath.Scalar;

            int n = 0;
            if (path == SimdPath.Vector256 && sampleCount >= 16)
            {
                // 32 bytes (16 IQ pairs) per step: sign-extend sbyte -> int -> float and subtract the interleaved
                // (dcI, dcQ) offset. Exact: every sbyte is representable in float, so results match the LUT path bit-for-bit.
                var dc = Vector256.Create(dcI, dcQ, dcI, dcQ, dcI, dcQ, dcI, dcQ);
                ref sbyte src = ref Unsafe.As<byte, sbyte>(ref MemoryMarshal.GetReference(rawIqBytes));
                ref float dst = ref Unsafe.As<ComplexF, float>(ref MemoryMarshal.GetReference(destination));
                int vecSamples = sampleCount & ~15;
                for (; n < vecSamples; n += 16)
                {
                    var bytes = Vector256.LoadUnsafe(ref src, (nuint)(2 * n));
                    var (s0, s1) = Vector256.Widen(bytes);
                    var (i0, i1) = Vector256.Widen(s0);
                    var (i2, i3) = Vector256.Widen(s1);
                    nuint o = (nuint)(2 * n);
                    (Vector256.ConvertToSingle(i0) - dc).StoreUnsafe(ref dst, o);
                    (Vector256.ConvertToSingle(i1) - dc).StoreUnsafe(ref dst, o + 8);
                    (Vector256.ConvertToSingle(i2) - dc).StoreUnsafe(ref dst, o + 16);
                    (Vector256.ConvertToSingle(i3) - dc).StoreUnsafe(ref dst, o + 24);
                }
            }
            else if (path == SimdPath.Vector128 && sampleCount >= 8)
            {
                // 16 bytes (8 IQ pairs) per step, same exact widening as above on 128-bit vectors (SSE / ARM NEON)
                var dc = Vector128.Create(dcI, dcQ, dcI, dcQ);
                ref sbyte src = ref Unsafe.As<byte, sbyte>(ref MemoryMarshal.GetReference(rawIqBytes));
                ref float dst = ref Unsafe.As<ComplexF, float>(ref MemoryMarshal.GetReference(destination));
                int vecSamples = sampleCount & ~7;
                for (; n < vecSamples; n += 8)
                {
                    var bytes = Vector128.LoadUnsafe(ref src, (nuint)(2 * n));
                    var (s0, s1) = Vector128.Widen(bytes);
                    var (i0, i1) = Vector128.Widen(s0);
                    var (i2, i3) = Vector128.Widen(s1);
                    nuint o = (nuint)(2 * n);
                    (Vector128.ConvertToSingle(i0) - dc).StoreUnsafe(ref dst, o);
                    (Vector128.ConvertToSingle(i1) - dc).StoreUnsafe(ref dst, o + 4);
                    (Vector128.ConvertToSingle(i2) - dc).StoreUnsafe(ref dst, o + 8);
                    (Vector128.ConvertToSingle(i3) - dc).StoreUnsafe(ref dst, o + 12);
                }
            }

            for (; n < sampleCount; n++)
            {
                float r = lut[rawIqBytes[2 * n]] - dcI;
                float q = lut[rawIqBytes[2 * n + 1]] - dcQ;
                destination[n] = new ComplexF(r, q);
            }

            return sampleCount;
        }

        /// <summary>
        /// Converts ComplexF samples back into HackRF interleaved signed 8-bit I/Q bytes.
        /// </summary>
        public static void ConvertToHackRfBytes(ReadOnlySpan<ComplexF> samples, Span<byte> destination)
        {
            int count = Math.Min(samples.Length, destination.Length / 2);
            for (int i = 0; i < count; i++)
            {
                int r = (int)MathF.Round(Math.Clamp(samples[i].Real, -127f, 127f));
                int q = (int)MathF.Round(Math.Clamp(samples[i].Imag, -127f, 127f));
                destination[2 * i] = unchecked((byte)(sbyte)r);
                destination[2 * i + 1] = unchecked((byte)(sbyte)q);
            }
        }

        public bool Equals(ComplexF other) => Real.Equals(other.Real) && Imag.Equals(other.Imag);
        public override bool Equals(object? obj) => obj is ComplexF other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Real, Imag);
        public override string ToString() => $"({Real:F2}, {Imag:F2}i)";
    }
}
