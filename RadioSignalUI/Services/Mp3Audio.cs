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


/// <summary>Decodes stretches of a recording's MP3 to PCM, with NLayer, a managed decoder that works wherever .NET does.</summary>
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
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        endFrame = Math.Min(endFrame, layout.FramesIn(file.Length));
        if (firstFrame >= endFrame)
            yield break;
        // Two frames of warm-up: a frame whose bits begin in the one before it cannot be decoded cold, and NLayer
        // drops such a frame at the start of its input without a sound, so one more is read to make up for it
        long warmUp = Math.Min(firstFrame, 2);
        long first = firstFrame - warmUp;
        long skip = Math.Max(0, warmUp - (first > 0 && BorrowsFromPrevious(file, layout.OffsetOf(first)) ? 1 : 0)) * layout.SamplesPerFrame;
        long remaining = (endFrame - first) * layout.SamplesPerFrame; // samples per channel still to produce

        // The decoder sees only the frames wanted (it starts at a frame boundary, so it syncs at once)
        using var window = new WindowStream(file, layout.OffsetOf(first), (endFrame - first) * layout.FrameBytes);
        using var mpeg = new NLayer.MpegFile(window);
        int channels = Math.Max(1, mpeg.Channels);
        var pcm = new float[layout.SamplesPerFrame * channels];
        var left = new float[layout.SamplesPerFrame];
        var right = new float[layout.SamplesPerFrame];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int got = mpeg.ReadSamples(pcm, 0, pcm.Length);
            int samples = got / channels;
            if (samples == 0)
                break;
            remaining -= samples;
            // The warm-up frame's sound is thrown away by count
            int drop = (int)Math.Min(skip, samples);
            skip -= drop;
            samples -= drop;
            for (int i = 0; i < samples; i++)
            {
                float l = pcm[channels * (i + drop)];
                left[i] = l;
                right[i] = channels > 1 ? pcm[channels * (i + drop) + 1] : l;
            }
            if (samples > 0)
                yield return new Block(left, right, samples);
        }
    }

    /// <summary>Whether the frame at <paramref name="offset"/> starts with bits kept in the frame before it (main_data_begin is not 0).</summary>
    private static bool BorrowsFromPrevious(FileStream file, long offset)
    {
        Span<byte> head = stackalloc byte[7];
        file.Position = offset;
        if (file.Read(head) < 7)
            return false;
        int side = (head[1] & 1) == 0 ? 6 : 4; // a CRC, when present, comes before the side information
        return (head[side] | (head[side + 1] >> 7)) != 0;
    }

    /// <summary>A read-only view of part of a seekable stream, positioned from its own start.</summary>
    private sealed class WindowStream(Stream inner, long start, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            long left = length - _position;
            if (left <= 0) return 0;
            inner.Position = start + _position;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, left));
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) =>
            _position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
