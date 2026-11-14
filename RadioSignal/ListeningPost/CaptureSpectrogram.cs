using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// A whole capture at a glance: its power over time (columns) and frequency (rows), coarse enough to build in a
    /// moment from a file of any length. Each column looks at a few short stretches spread through its share of the
    /// file, so a transmission of a second or more shows wherever it falls.
    /// </summary>
    public sealed class CaptureSpectrogram
    {
        /// <param name="columns">Time columns, oldest first.</param>
        /// <param name="bins">Frequency rows per column, lowest frequency first.</param>
        /// <param name="levels">columns × bins levels, column by column: 0 at the noise floor, 255 at the strongest.</param>
        public CaptureSpectrogram(int columns, int bins, byte[] levels)
        {
            Columns = columns;
            Bins = bins;
            Levels = levels;
        }

        public int Columns { get; }
        public int Bins { get; }
        public byte[] Levels { get; }

        /// <summary>Stretches looked at per column, and transforms in each.</summary>
        private const int StretchesPerColumn = 4, FramesPerStretch = 6;

        /// <summary>
        /// Reads <paramref name="path"/> (interleaved signed 8-bit I/Q) into <paramref name="columns"/> columns of
        /// <paramref name="bins"/> rows (a power of two). Runs on the thread pool; <paramref name="progress"/> gets the
        /// share done.
        /// </summary>
        public static Task<CaptureSpectrogram> BuildAsync(string path, int columns = 1000, int bins = 512,
            IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.Run(() => Build(path, columns, bins, progress, cancellationToken), cancellationToken);

        public static CaptureSpectrogram Build(string path, int columns = 1000, int bins = 512,
            IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (bins < 4 || (bins & (bins - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(bins), "The row count must be a power of two.");
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long samples = RandomAccess.GetLength(handle) / 2;
            int stretch = bins * FramesPerStretch;
            if (samples < bins)
                return new CaptureSpectrogram(0, bins, Array.Empty<byte>());
            // A short file gets fewer columns rather than columns that repeat the same samples
            columns = (int)Math.Clamp(samples / bins, 1, columns);

            var fft = new FloatFft(bins);
            var window = new float[bins];
            for (int i = 0; i < bins; i++)
                window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / bins);
            var db = new float[columns * bins];
            int done = 0;

            Parallel.For(0, columns, new ParallelOptions { CancellationToken = cancellationToken }, () => new Scratch(bins, stretch), (c, _, scratch) =>
            {
                long from = samples * c / columns, to = Math.Max(from + bins, samples * (c + 1) / columns);
                Array.Clear(scratch.Power);
                int frames = 0;
                for (int s = 0; s < StretchesPerColumn; s++)
                {
                    long start = from + (to - from) * s / StretchesPerColumn;
                    int length = (int)Math.Min(stretch, Math.Min(to, samples) - start);
                    length -= length % bins;
                    if (length < bins)
                        continue;
                    int read = RandomAccess.Read(handle, scratch.Bytes.AsSpan(0, length * 2), start * 2);
                    int n = read / 2 / bins * bins;
                    if (n == 0)
                        continue;
                    ComplexF.ConvertFromHackRfBytes(scratch.Bytes.AsSpan(0, n * 2), scratch.Samples.AsSpan(0, n), removeDc: true);
                    for (int f = 0; f + bins <= n; f += bins)
                    {
                        for (int i = 0; i < bins; i++)
                        {
                            var x = scratch.Samples[f + i];
                            scratch.Windowed[i] = new ComplexF(x.Real * window[i], x.Imag * window[i]);
                        }
                        fft.Forward(scratch.Windowed, scratch.Spectrum);
                        for (int i = 0; i < bins; i++)
                            scratch.Power[i] += scratch.Spectrum[i].MagnitudeSquared;
                        frames++;
                    }
                }
                // Transform order (0 Hz up, then the negative half) to frequency order, lowest first
                int half = bins / 2;
                for (int i = 0; i < bins; i++)
                {
                    float p = frames > 0 ? scratch.Power[(i + half) % bins] / frames : 0f;
                    db[c * bins + i] = 10f * MathF.Log10(p + 1e-6f);
                }
                int count = Interlocked.Increment(ref done);
                if (progress != null && count % 50 == 0)
                    progress.Report(count / (double)columns);
                return scratch;
            }, _ => { });

            return new CaptureSpectrogram(columns, bins, Scale(db));
        }

        /// <summary>To bytes: the median (the noise floor, as most of a band is empty) at 0 and the 99.9th percentile at 255.</summary>
        private static byte[] Scale(float[] db)
        {
            var levels = new byte[db.Length];
            if (db.Length == 0)
                return levels;
            var sorted = (float[])db.Clone();
            Array.Sort(sorted);
            float floor = sorted[sorted.Length / 2];
            float top = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.999))];
            float range = MathF.Max(6f, top - floor);
            for (int i = 0; i < db.Length; i++)
                levels[i] = (byte)Math.Clamp((db[i] - floor) / range * 255f, 0f, 255f);
            return levels;
        }

        private sealed class Scratch
        {
            public Scratch(int bins, int stretch)
            {
                Bytes = new byte[stretch * 2];
                Samples = new ComplexF[stretch];
                Windowed = new ComplexF[bins];
                Spectrum = new ComplexF[bins];
                Power = new float[bins];
            }

            public readonly byte[] Bytes;
            public readonly ComplexF[] Samples;
            public readonly ComplexF[] Windowed;
            public readonly ComplexF[] Spectrum;
            public readonly float[] Power;
        }
    }
}
