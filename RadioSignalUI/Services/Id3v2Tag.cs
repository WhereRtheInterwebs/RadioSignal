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
