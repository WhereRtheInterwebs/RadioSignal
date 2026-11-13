using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RadioSignal.Dsp;

namespace RadioSignalUI.Services;

/// <summary>
/// A recording's <c>.rds</c> file: every RDS group received while it ran, raw, at its place in the audio. Whatever
/// the decoder makes of RDS today, or fails to, the groups themselves are kept, so a recording can be decoded again
/// later. After a 16-byte header ("RSRD", version) come records of 12 bytes: a uint32 whose low 28 bits are the
/// milliseconds of audio before the group and whose top 4 say which blocks passed their checkword (A to D), then
/// the four blocks as uint16. About 11 groups a second: half a megabyte an hour.
/// </summary>
public static class RecordingRds
{
    public const int HeaderBytes = 16;
    public const int RecordBytes = 12;
    private const uint TimeMask = (1u << 28) - 1;

    public static string PathFor(string audioPath) => Path.ChangeExtension(audioPath, ".rds");

    public static long Count(long fileLength) => Math.Max(0, (fileLength - HeaderBytes) / RecordBytes);

    private static byte[] Header()
    {
        var header = new byte[HeaderBytes];
        "RSRD"u8.CopyTo(header);
        header[4] = 1;
        return header;
    }

    public static void Encode(Span<byte> into, double seconds, RdsGroup group)
    {
        uint ms = (uint)Math.Clamp(Math.Round(seconds * 1000), 0, TimeMask);
        BinaryPrimitives.WriteUInt32LittleEndian(into, ms | (uint)(group.Valid & 0xF) << 28);
        BinaryPrimitives.WriteUInt16LittleEndian(into[4..], group.A);
        BinaryPrimitives.WriteUInt16LittleEndian(into[6..], group.B);
        BinaryPrimitives.WriteUInt16LittleEndian(into[8..], group.C);
        BinaryPrimitives.WriteUInt16LittleEndian(into[10..], group.D);
    }

    public static (double Seconds, RdsGroup Group) Decode(ReadOnlySpan<byte> record)
    {
        uint head = BinaryPrimitives.ReadUInt32LittleEndian(record);
        var group = new RdsGroup(BinaryPrimitives.ReadUInt16LittleEndian(record[4..]), BinaryPrimitives.ReadUInt16LittleEndian(record[6..]),
            BinaryPrimitives.ReadUInt16LittleEndian(record[8..]), BinaryPrimitives.ReadUInt16LittleEndian(record[10..]), (byte)(head >> 28));
        return ((head & TimeMask) / 1000.0, group);
    }

    /// <summary>Writes groups as they are received. Not thread-safe.</summary>
    public sealed class Writer : IDisposable
    {
        private readonly FileStream _file;
        private readonly byte[] _record = new byte[RecordBytes];

        public Writer(string path, FileMode mode = FileMode.CreateNew)
        {
            _file = new FileStream(path, mode, FileAccess.Write, FileShare.Read, 4096);
            _file.Write(Header());
        }

        public void Write(double seconds, ReadOnlySpan<RdsGroup> groups)
        {
            foreach (var group in groups)
            {
                Encode(_record, seconds, group);
                _file.Write(_record);
            }
        }

        public void Flush() => _file.Flush();

        public void Dispose()
        {
            _file.Flush();
            _file.Dispose();
        }
    }

    /// <summary>Every group in a file (one still being written is read as far as it has got).</summary>
    public static IEnumerable<(double Seconds, RdsGroup Group)> Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var header = new byte[HeaderBytes];
        if (file.ReadAtLeast(header, HeaderBytes, throwOnEndOfStream: false) < HeaderBytes || !header.AsSpan(0, 4).SequenceEqual("RSRD"u8))
            yield break;
        var record = new byte[RecordBytes];
        while (file.ReadAtLeast(record, RecordBytes, throwOnEndOfStream: false) == RecordBytes)
            yield return Decode(record);
    }

    /// <summary>Copies the groups from <paramref name="startSeconds"/> up to <paramref name="endSeconds"/> into a new file, times made relative to the start.</summary>
    public static void Slice(string sourcePath, string targetPath, double startSeconds, double endSeconds)
    {
        using var writer = new Writer(targetPath);
        Span<RdsGroup> one = stackalloc RdsGroup[1];
        foreach (var (t, group) in Read(sourcePath))
        {
            if (t < startSeconds || t >= endSeconds)
                continue;
            one[0] = group;
            writer.Write(t - startSeconds, one);
        }
    }

    /// <summary>What a file holds: how many groups, how many of each type, and how many blocks failed their checkword.</summary>
    public sealed record Summary(long Groups, long BadBlocks, IReadOnlyList<(string Type, long Count)> Types, double FirstSeconds, double LastSeconds);

    public static Summary Summarize(string path)
    {
        long groups = 0, bad = 0;
        var counts = new long[32];
        double first = 0, last = 0;
        foreach (var (t, group) in Read(path))
        {
            if (groups == 0) first = t;
            last = t;
            groups++;
            for (int b = 0; b < 4; b++)
                if (!group.IsValid(b)) bad++;
            if (group.TypeCode >= 0)
                counts[group.TypeCode]++;
        }
        var types = Enumerable.Range(0, 32).Where(i => counts[i] > 0)
            .Select(i => (RdsDecoder.GroupTypeName(i), counts[i])).OrderByDescending(p => p.Item2).ToList();
        return new Summary(groups, bad, types, first, last);
    }

    /// <summary>
    /// The groups as text, one a line: time into the audio, group type, the four blocks in hex ("----" for one that
    /// failed its checkword), then, given <paramref name="utcAt"/>, the system time (UTC) the group was received.
    /// For reading by eye, or by other RDS tools.
    /// </summary>
    public static IEnumerable<string> Lines(string path, Func<double, DateTime>? utcAt = null)
    {
        yield return utcAt == null
            ? "# time_s\ttype\tA\tB\tC\tD   (RDS groups of an Audio Library recording; ---- = block failed its checkword)"
            : "# time_s\ttype\tA\tB\tC\tD\tsystem_utc   (RDS groups of an Audio Library recording; ---- = block failed its checkword)";
        foreach (var (t, g) in Read(path))
        {
            string Block(int i, ushort v) => g.IsValid(i) ? v.ToString("X4") : "----";
            string type = g.TypeCode >= 0 ? RdsDecoder.GroupTypeName(g.TypeCode) : "?";
            string line = string.Create(CultureInfo.InvariantCulture,
                $"{t:0.000}\t{type}\t{Block(0, g.A)}\t{Block(1, g.B)}\t{Block(2, g.C)}\t{Block(3, g.D)}");
            yield return utcAt == null ? line
                : line + "\t" + utcAt(t).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }
    }
}
