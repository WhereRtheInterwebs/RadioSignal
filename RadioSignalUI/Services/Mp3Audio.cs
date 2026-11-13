using NAudio.Wave;

namespace RadioSignalUI.Services;

/// <summary>
/// Where the frames of a recording's MP3 are. Recordings are constant bit rate with no padding (128 kbps at
/// 48 kHz is exactly 384 bytes a frame), so frame <c>n</c> starts at <c>TagBytes + n × FrameBytes</c> and every
/// time maps to a byte offset without reading the file: what makes seeking, following a growing file and cutting
/// cheap at any length.
/// </summary>
public readonly record struct Mp3Layout(int TagBytes, int FrameBytes, int SamplesPerFrame, int SampleRateHz)
{
    /// <summary>Length of one frame in seconds (24 ms at 48 kHz).</summary>
    public double FrameSeconds => (double)SamplesPerFrame / SampleRateHz;

    /// <summary>Whole frames in a file of <paramref name="fileLength"/> bytes; a frame still being written is not counted.</summary>
    public long FramesIn(long fileLength) => Math.Max(0, (fileLength - TagBytes) / FrameBytes);

    public long OffsetOf(long frame) => TagBytes + frame * FrameBytes;

    /// <summary>The frame that holds <paramref name="seconds"/>.</summary>
    public long FrameAt(double seconds) => (long)Math.Floor(Math.Max(0, seconds) / FrameSeconds + 1e-9);

    /// <summary>
    /// The layout of a recording, or null when it is not a constant-bit-rate MPEG-1 Layer III stream whose
    /// frames are all the same size (then nothing can be found by arithmetic).
    /// </summary>
    public static Mp3Layout? For(RecordingSidecar sidecar)
    {
        int rate = sidecar.Audio.SampleRateHz, kbps = sidecar.Audio.BitrateKbps;
        if (rate is not (32_000 or 44_100 or 48_000) || kbps <= 0 || 144_000 * kbps % rate != 0)
            return null;
        return new Mp3Layout(sidecar.TagBytes, 144_000 * kbps / rate, 1152, rate);
    }
}

/// <summary>Decodes stretches of a recording's MP3 to PCM, with the Windows MP3 decoder.</summary>
public static class Mp3Decoding
{
    /// <summary>
    /// Decodes frames <paramref name="firstFrame"/> up to (not including) <paramref name="endFrame"/> and hands the
    /// audio to <paramref name="sink"/> as left and right blocks, ±1.0 full scale. The frame before the first is
    /// decoded and thrown away: an MP3 frame may borrow bits from the ones before it. Returns the frames decoded.
    /// </summary>
    public static long Decode(string path, Mp3Layout layout, long firstFrame, long endFrame,
        Action<ReadOnlySpan<float>, ReadOnlySpan<float>> sink, CancellationToken token = default)
    {
        long decoded = 0;
        foreach (var block in Blocks(path, layout, firstFrame, endFrame, token))
        {
            sink(block.Left.AsSpan(0, block.Count), block.Right.AsSpan(0, block.Count));
            decoded++;
        }
        return decoded;
    }

    /// <summary>One decoded frame: <see cref="Count"/> samples of each channel. The arrays are reused for the next frame.</summary>
    public readonly record struct Block(float[] Left, float[] Right, int Count);

    /// <summary>As <see cref="Decode"/>, a frame at a time, for callers that write each one out asynchronously.</summary>
    public static IEnumerable<Block> Blocks(string path, Mp3Layout layout, long firstFrame, long endFrame, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        endFrame = Math.Min(endFrame, layout.FramesIn(stream.Length));
        if (firstFrame >= endFrame)
            yield break;
        long warmUp = firstFrame > 0 ? 1 : 0;
        long skip = warmUp * layout.SamplesPerFrame;
        stream.Position = layout.OffsetOf(firstFrame - warmUp);

        IMp3FrameDecompressor? decoder = null;
        var pcm = new byte[1152 * 4 * 4];
        var left = new float[1152 * 2];
        var right = new float[1152 * 2];
        try
        {
            for (long f = firstFrame - warmUp; f < endFrame; f++)
            {
                token.ThrowIfCancellationRequested();
                Mp3Frame? frame;
                try { frame = Mp3Frame.LoadFromStream(stream); }
                catch (EndOfStreamException) { break; }
                if (frame == null)
                    break;
                decoder ??= new AcmMp3FrameDecompressor(new Mp3WaveFormat(frame.SampleRate,
                    frame.ChannelMode == ChannelMode.Mono ? 1 : 2, frame.FrameLength, frame.BitRate));
                int bytes = decoder.DecompressFrame(frame, pcm, 0);
                int channels = decoder.OutputFormat.Channels;
                int samples = bytes / (2 * channels);
                // The warm-up frame's sound is thrown away by count: the decoder may hand it out a call later
                int drop = (int)Math.Min(skip, samples);
                skip -= drop;
                if (drop > 0)
                {
                    samples -= drop;
                    Buffer.BlockCopy(pcm, drop * 2 * channels, pcm, 0, samples * 2 * channels);
                }
                if (samples > left.Length)
                {
                    left = new float[samples];
                    right = new float[samples];
                }
                for (int i = 0; i < samples; i++)
                {
                    float l = BitConverter.ToInt16(pcm, 2 * channels * i) / 32768f;
                    left[i] = l;
                    right[i] = channels > 1 ? BitConverter.ToInt16(pcm, 2 * channels * i + 2) / 32768f : l;
                }
                if (samples > 0)
                    yield return new Block(left, right, samples);
            }
        }
        finally
        {
            decoder?.Dispose();
        }
    }
}
