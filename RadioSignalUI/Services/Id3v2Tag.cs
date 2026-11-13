using System.Buffers.Binary;
using System.Text;

namespace RadioSignalUI.Services;

/// <summary>
/// Writes ID3v2.3 tags, the metadata block at the start of an MP3 file. A recording starts with a tag padded to a
/// fixed size, so that when it ends the final metadata can be written over the placeholder without moving the
/// audio; only a tag that outgrows the padding needs the file rewritten.
/// </summary>
public static class Id3v2Tag
{
    public const int HeaderSize = 10;

    /// <summary>The metadata of one tag: text frames by their four-letter ID (TIT2, TPE1, …), a comment, and named values.</summary>
    public sealed class Content
    {
        public List<(string Id, string Value)> Text { get; } = new();
        public string? Comment { get; set; }
        public List<(string Description, string Value)> UserText { get; } = new();
    }

    /// <summary>
    /// The tag for <paramref name="content"/>, zero-padded to <paramref name="totalSize"/> bytes (header included).
    /// When the frames need more than that, the tag is exactly as long as they need: compare its length.
    /// </summary>
    public static byte[] Build(Content content, int totalSize)
    {
        using var frames = new MemoryStream();
        foreach (var (id, value) in content.Text)
        {
            if (!string.IsNullOrEmpty(value))
                WriteFrame(frames, id, Text(value));
        }
        if (!string.IsNullOrEmpty(content.Comment))
        {
            // Encoding, language, an empty description, then the text
            var body = new MemoryStream();
            body.WriteByte(1);
            body.Write("eng"u8);
            body.Write(new byte[] { 0xFF, 0xFE, 0, 0 });
            body.Write(Utf16(content.Comment));
            WriteFrame(frames, "COMM", body.ToArray());
        }
        foreach (var (description, value) in content.UserText)
        {
            if (string.IsNullOrEmpty(value))
                continue;
            var body = new MemoryStream();
            body.WriteByte(1);
            body.Write(Utf16(description));
            body.Write(new byte[] { 0, 0 });
            body.Write(Utf16(value));
            WriteFrame(frames, "TXXX", body.ToArray());
        }

        int size = Math.Max(totalSize, HeaderSize + (int)frames.Length);
        var tag = new byte[size];
        "ID3"u8.CopyTo(tag);
        tag[3] = 3; // version 2.3.0, no flags
        WriteSyncSafe(tag.AsSpan(6), size - HeaderSize);
        frames.GetBuffer().AsSpan(0, (int)frames.Length).CopyTo(tag.AsSpan(HeaderSize));
        return tag;
    }

    /// <summary>
    /// The whole length of the ID3v2 tag at the start of <paramref name="header"/> (at least <see cref="HeaderSize"/>
    /// bytes of a file), or 0 when the file does not start with one.
    /// </summary>
    public static int SizeOf(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return 0;
        return HeaderSize + ((header[6] & 0x7F) << 21 | (header[7] & 0x7F) << 14 | (header[8] & 0x7F) << 7 | (header[9] & 0x7F));
    }

    /// <summary>
    /// Puts <paramref name="content"/> into the tag of the MP3 at <paramref name="path"/>. Written over the existing
    /// tag when it fits; otherwise the file is copied to a new one with a larger tag (plus spare padding) and
    /// replaced. Returns the size of the tag the file now has.
    /// </summary>
    public static int Apply(string path, Content content)
    {
        int existing;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            int read = file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false);
            existing = SizeOf(header.Slice(0, read));
            var tag = Build(content, existing);
            if (tag.Length == existing)
            {
                file.Position = 0;
                file.Write(tag);
                return existing;
            }
        }

        // Does not fit: the audio is copied behind a new, larger tag
        var larger = Build(content, 0);
        larger = Build(content, larger.Length + 2048);
        string temp = path + ".retag";
        using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            target.Write(larger);
            source.Position = existing;
            source.CopyTo(target);
        }
        File.Move(temp, path, overwrite: true);
        return larger.Length;
    }

    /// <summary>One frame of a tag as read back: its ID, a description (TXXX, COMM) and its text.</summary>
    public readonly record struct Frame(string Id, string? Description, string Value);

    /// <summary>The text frames of the ID3v2.3/2.4 tag at the start of the file (none when it has no tag).</summary>
    public static List<Frame> Read(string path)
    {
        var frames = new List<Frame>();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[HeaderSize];
        if (file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
            return frames;
        int size = SizeOf(header);
        if (size == 0 || header[3] is not (3 or 4))
            return frames;
        var tag = new byte[Math.Min(size - HeaderSize, 1 << 20)];
        int length = file.ReadAtLeast(tag, tag.Length, throwOnEndOfStream: false);
        bool v4 = header[3] == 4;
        for (int at = 0; at + 10 <= length;)
        {
            if (tag[at] == 0)
                break; // padding
            string id = Encoding.ASCII.GetString(tag, at, 4);
            int frameSize = v4
                ? (tag[at + 4] & 0x7F) << 21 | (tag[at + 5] & 0x7F) << 14 | (tag[at + 6] & 0x7F) << 7 | (tag[at + 7] & 0x7F)
                : BinaryPrimitives.ReadInt32BigEndian(tag.AsSpan(at + 4));
            at += 10;
            if (frameSize <= 0 || at + frameSize > length)
                break;
            var body = tag.AsSpan(at, frameSize);
            at += frameSize;
            if (id == "TXXX")
            {
                var (description, value) = SplitText(body[0], body[1..]);
                frames.Add(new Frame(id, description, value));
            }
            else if (id == "COMM" && body.Length > 4)
            {
                var (description, value) = SplitText(body[0], body[4..]);
                frames.Add(new Frame(id, description.Length > 0 ? description : null, value));
            }
            else if (id[0] == 'T')
            {
                frames.Add(new Frame(id, null, Decode(body[0], body[1..]).TrimEnd('\0')));
            }
        }
        return frames;
    }

    /// <summary>A description and a value, separated by the encoding's terminator.</summary>
    private static (string Description, string Value) SplitText(byte encoding, ReadOnlySpan<byte> body)
    {
        bool wide = encoding is 1 or 2;
        int split = -1;
        for (int i = 0; i + (wide ? 1 : 0) < body.Length; i += wide ? 2 : 1)
        {
            if (body[i] == 0 && (!wide || body[i + 1] == 0)) { split = i; break; }
        }
        if (split < 0)
            return ("", Decode(encoding, body).TrimEnd('\0'));
        return (Decode(encoding, body[..split]), Decode(encoding, body[(split + (wide ? 2 : 1))..]).TrimEnd('\0'));
    }

    private static string Decode(byte encoding, ReadOnlySpan<byte> bytes) => encoding switch
    {
        1 => bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF ? Encoding.BigEndianUnicode.GetString(bytes[2..])
            : bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE ? Encoding.Unicode.GetString(bytes[2..])
            : Encoding.Unicode.GetString(bytes),
        2 => Encoding.BigEndianUnicode.GetString(bytes),
        3 => Encoding.UTF8.GetString(bytes),
        _ => Encoding.Latin1.GetString(bytes),
    };

    private static byte[] Text(string value)
    {
        var utf16 = Utf16(value);
        var body = new byte[1 + utf16.Length];
        body[0] = 1; // UTF-16 with a byte order mark
        utf16.CopyTo(body, 1);
        return body;
    }

    private static byte[] Utf16(string value)
    {
        var bytes = new byte[2 + Encoding.Unicode.GetByteCount(value)];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        Encoding.Unicode.GetBytes(value, bytes.AsSpan(2));
        return bytes;
    }

    private static void WriteFrame(Stream frames, string id, byte[] body)
    {
        Span<byte> header = stackalloc byte[10];
        Encoding.ASCII.GetBytes(id, header);
        BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), body.Length); // plain in v2.3, not sync-safe
        frames.Write(header);
        frames.Write(body);
    }

    /// <summary>Four bytes of seven bits each, so the size never looks like an MPEG frame sync.</summary>
    private static void WriteSyncSafe(Span<byte> target, int value)
    {
        target[0] = (byte)((value >> 21) & 0x7F);
        target[1] = (byte)((value >> 14) & 0x7F);
        target[2] = (byte)((value >> 7) & 0x7F);
        target[3] = (byte)(value & 0x7F);
    }
}
