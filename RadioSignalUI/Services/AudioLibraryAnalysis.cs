using System.Buffers.Binary;
using System.Collections.Concurrent;
using RadioSignal.Dsp;

namespace RadioSignalUI.Services;

/// <summary>What the Audio Library player asks of a recording beyond its bytes: peaks, a spectrogram, a WAV.</summary>
public static class AudioLibraryAnalysis
{
    public const int SpectrogramRows = 128;
    public const double SpectrogramTopHz = 16_000;
    private const int FftSize = 1024;
    private const double FloorDb = -85, CeilingDb = -10;

    private static readonly ConcurrentDictionary<string, Lazy<Task>> Building = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The path of a recording's peaks file, decoding the MP3 to make one when it has none. Null when it cannot
    /// have one (the MP3 is not laid out in equal frames, or could not be decoded).
    /// </summary>
    public static async Task<string?> EnsurePeaksAsync(string audioPath, RecordingSidecar sidecar)
    {
        string peaks = RecordingPeaks.PathFor(audioPath);
        if (File.Exists(peaks))
            return peaks;
        if (Mp3Layout.For(sidecar) is not { } layout)
            return null;
        var job = Building.GetOrAdd(peaks, _ => new Lazy<Task>(() => Task.Run(() => RecordingPeaks.Generate(audioPath, layout))));
        try
        {
            await job.Value;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AudioLibrary] Could not build the waveform of {Path.GetFileName(audioPath)}: {ex.Message}");
            return null;
        }
        finally
        {
            Building.TryRemove(peaks, out _);
        }
        return File.Exists(peaks) ? peaks : null;
    }

    /// <summary>
    /// A spectrogram tile: <paramref name="columns"/> columns from <paramref name="startSeconds"/>,
    /// <paramref name="columnsPerSecond"/> a second, each <see cref="SpectrogramRows"/> levels (0 to 255) from 0 Hz up
    /// to <see cref="SpectrogramTopHz"/>. Returned as uint16 columns, uint16 rows, then the levels column by column.
    /// Columns past the end of the audio are left at 0.
    /// </summary>
    public static byte[] Spectrogram(string audioPath, Mp3Layout layout, double startSeconds, int columns, double columnsPerSecond, CancellationToken token)
    {
        columns = Math.Clamp(columns, 1, 2000);
        var result = new byte[4 + columns * SpectrogramRows];
        BinaryPrimitives.WriteUInt16LittleEndian(result, (ushort)columns);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), SpectrogramRows);

        int rate = layout.SampleRateHz;
        int hop = Math.Max(1, (int)Math.Round(rate / columnsPerSecond));
        // A few FFTs spread over each column, their powers averaged; short columns zero-pad one
        int ffts = Math.Clamp(hop / FftSize, 1, 4);
        long startSample = (long)Math.Round(startSeconds * rate);
        long firstFrame = startSample / layout.SamplesPerFrame;
        long endFrame = (startSample + (long)columns * hop) / layout.SamplesPerFrame + 1;
        long skip = startSample - firstFrame * layout.SamplesPerFrame;

        var fft = new FloatFft(FftSize);
        var window = new float[FftSize];
        for (int i = 0; i < FftSize; i++)
            window[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (FftSize - 1));
        var input = new ComplexF[FftSize];
        var output = new ComplexF[FftSize];
        var power = new double[FftSize / 2];
        int topBin = (int)Math.Min(FftSize / 2, Math.Round(SpectrogramTopHz / rate * FftSize));
        // A full-scale sine through the Hann window comes out at N/4
        double norm = 1.0 / (FftSize / 4.0 * (FftSize / 4.0));

        var column = new float[Math.Max(hop, FftSize)];
        int filled = 0, c = 0;

        void Emit()
        {
            Array.Clear(power);
            int step = ffts > 1 ? (hop - FftSize) / (ffts - 1) : 0;
            for (int k = 0; k < ffts; k++)
            {
                int at = k * step;
                for (int i = 0; i < FftSize; i++)
                    input[i] = new ComplexF(at + i < filled ? column[at + i] * window[i] : 0f, 0f);
                fft.Forward(input, output);
                for (int b = 0; b < topBin; b++)
                    power[b] += output[b].MagnitudeSquared;
            }
            int offset = 4 + c * SpectrogramRows;
            for (int r = 0; r < SpectrogramRows; r++)
            {
                int b0 = r * topBin / SpectrogramRows, b1 = Math.Max(b0 + 1, (r + 1) * topBin / SpectrogramRows);
                double p = 0;
                for (int b = b0; b < b1 && b < topBin; b++)
                    p = Math.Max(p, power[b]);
                double db = 10 * Math.Log10(p / ffts * norm + 1e-20);
                result[offset + r] = (byte)Math.Clamp((db - FloorDb) / (CeilingDb - FloorDb) * 255, 0, 255);
            }
            c++;
            filled = 0;
        }

        foreach (var block in Mp3Decoding.Blocks(audioPath, layout, firstFrame, endFrame, token))
        {
            for (int i = 0; i < block.Count && c < columns; i++)
            {
                if (skip > 0) { skip--; continue; }
                column[filled++] = (block.Left[i] + block.Right[i]) * 0.5f;
                if (filled == hop)
                    Emit();
            }
            if (c >= columns)
                break;
        }
        if (filled > hop / 2 && c < columns)
            Emit();
        return result;
    }

    /// <summary>A 44-byte header for 16-bit PCM WAV data of <paramref name="dataBytes"/> bytes.</summary>
    public static byte[] WavHeader(int sampleRate, int channels, long dataBytes)
    {
        var h = new byte[44];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (uint)Math.Min(uint.MaxValue, 36 + dataBytes));
        "WAVE"u8.CopyTo(h.AsSpan(8));
        "fmt "u8.CopyTo(h.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(28), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(32), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), (uint)Math.Min(uint.MaxValue, dataBytes));
        return h;
    }
}
