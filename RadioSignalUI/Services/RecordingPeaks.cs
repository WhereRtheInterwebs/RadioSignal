using System.Buffers.Binary;

namespace RadioSignalUI.Services;

/// <summary>
/// A recording's <c>.peaks</c> file: its waveform, small enough to draw any length of recording at once. After a
/// 16-byte header ("RSPK", version, channels, columns a second, sample rate) come columns of four signed bytes
/// (left min, left max, right min, right max, ±127 full scale), 100 a second: 1.4 MB an hour. The recorder writes
/// it as it goes, so a recording still running has one too; older recordings get one decoded from their MP3.
/// </summary>
public static class RecordingPeaks
{
    public const int ColumnsPerSecond = 100;
    public const int HeaderBytes = 16;
    public const int BytesPerColumn = 4;

    public static string PathFor(string audioPath) => Path.ChangeExtension(audioPath, ".peaks");

    /// <summary>Whole columns in a peaks file of <paramref name="fileLength"/> bytes.</summary>
    public static long Columns(long fileLength) => Math.Max(0, (fileLength - HeaderBytes) / BytesPerColumn);

    public static byte[] Header(int sampleRateHz)
    {
        var header = new byte[HeaderBytes];
        "RSPK"u8.CopyTo(header);
        header[4] = 1;
        header[5] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), ColumnsPerSecond);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), sampleRateHz);
        return header;
    }

    /// <summary>Writes peaks as audio goes by. Not thread-safe.</summary>
    public sealed class Writer : IDisposable
    {
        private readonly FileStream _file;
        private readonly int _samplesPerColumn;
        private readonly byte[] _out = new byte[BytesPerColumn * 64];
        private int _outCount;
        private int _count;
        private float _lMin, _lMax, _rMin, _rMax;

        public Writer(string path, int sampleRateHz, FileMode mode = FileMode.CreateNew)
        {
            _samplesPerColumn = sampleRateHz / ColumnsPerSecond;
            _file = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
            _file.Write(Header(sampleRateHz));
        }

        public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
        {
            for (int i = 0; i < left.Length; i++)
            {
                float l = left[i], r = right[i];
                if (_count == 0)
                {
                    _lMin = _lMax = l;
                    _rMin = _rMax = r;
                }
                else
                {
                    if (l < _lMin) _lMin = l; else if (l > _lMax) _lMax = l;
                    if (r < _rMin) _rMin = r; else if (r > _rMax) _rMax = r;
                }
                if (++_count == _samplesPerColumn)
                    EmitColumn();
            }
        }

        private void EmitColumn()
        {
            _out[_outCount++] = (byte)Quantize(_lMin);
            _out[_outCount++] = (byte)Quantize(_lMax);
            _out[_outCount++] = (byte)Quantize(_rMin);
            _out[_outCount++] = (byte)Quantize(_rMax);
            _count = 0;
            if (_outCount == _out.Length)
            {
                _file.Write(_out, 0, _outCount);
                _outCount = 0;
            }
        }

        /// <summary>Hands what is complete to the operating system, so a reader sees it.</summary>
        public void Flush()
        {
            if (_outCount > 0)
            {
                _file.Write(_out, 0, _outCount);
                _outCount = 0;
            }
            _file.Flush();
        }

        public void Dispose()
        {
            if (_count > 0)
                EmitColumn();
            Flush();
            _file.Dispose();
        }
    }

    private static sbyte Quantize(float v) => (sbyte)Math.Clamp(MathF.Round(v * 127f), -127f, 127f);

    /// <summary>Builds the peaks file of a recording that has none by decoding its MP3 (written aside, then moved into place).</summary>
    public static void Generate(string audioPath, Mp3Layout layout, CancellationToken token = default)
    {
        string target = PathFor(audioPath);
        string temp = target + ".building";
        try
        {
            using (var writer = new Writer(temp, layout.SampleRateHz, FileMode.Create))
                Mp3Decoding.Decode(audioPath, layout, 0, long.MaxValue, writer.Write, token);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>Copies columns <paramref name="from"/> up to <paramref name="to"/> of one peaks file into a new one.</summary>
    public static void Slice(string sourcePath, string targetPath, long from, long to)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[HeaderBytes];
        source.ReadExactly(header);
        to = Math.Min(to, Columns(source.Length));
        using var target = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        target.Write(header);
        if (to <= from)
            return;
        source.Position = HeaderBytes + from * BytesPerColumn;
        CopyBytes(source, target, (to - from) * BytesPerColumn);
    }

    internal static void CopyBytes(Stream source, Stream target, long count)
    {
        var buffer = new byte[1 << 16];
        while (count > 0)
        {
            int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0)
                break;
            target.Write(buffer, 0, read);
            count -= read;
        }
    }
}
