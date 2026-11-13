using RadioSignal.Dsp;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// RDS beyond the name and text: traffic flags, music/speech, decoder information and alternative frequencies
/// (group 0A), the country code (1A), open data applications and RT+ (3A and the group it names), clock time (4A),
/// the programme type name (10A), the long name (15A), scrolling-name frames, and the raw groups kept for a
/// recording. Each is sent bit for bit as a transmitter would.
/// </summary>
public class RdsGroupTypeTests
{
    private const int MultiplexRate = 312_500;
    private const ushort Pi = 0x54A8 + 3 * 676 + 4 * 26 + 5; // WDEF
    private const int Pty = 14 << 5;                         // Jazz

    private static void Push(RdsDecoder decoder, bool[] bits)
    {
        foreach (bool bit in bits)
            decoder.PushBit(bit);
    }

    /// <summary>A decoder locked onto a station (name and text sent twice), ready for more groups.</summary>
    private static RdsDecoder Locked(string text = "Now: Miles Davis - So What")
    {
        var decoder = new RdsDecoder(MultiplexRate);
        Push(decoder, RdsEncoder.StationBits(Pi, 14, "JAZZ 911", text));
        Push(decoder, RdsEncoder.StationBits(Pi, 14, "JAZZ 911", text));
        Assert.True(decoder.Synced);
        return decoder;
    }

    private static void Group(RdsDecoder decoder, int type, bool versionB, int b, int c, int d) =>
        Push(decoder, RdsEncoder.GroupBits(Pi, (type << 12) | (versionB ? 1 << 11 : 0) | Pty | b, c, d));

    [Fact]
    public void Group0_GivesTrafficFlags_MusicSpeech_DecoderInfo_AndAlternativeFrequencies()
    {
        var decoder = Locked();
        // TP on, TA on, speech; DI: stereo (d0, sent with segment 3) and dynamic PTY (d3, with segment 0)
        int[] di = { 1, 0, 0, 1 };
        int[] afC = { (224 + 3) << 8 | 1, 135 << 8 | 205, 205 << 8 | 205, 205 << 8 | 205 }; // 3 AFs: 87.6, 101.0 MHz
        for (int segment = 0; segment < 4; segment++)
            Group(decoder, 0, false, 1 << 10 | 1 << 4 | 0 << 3 | di[segment] << 2 | segment, afC[segment], 'J' << 8 | 'Z');

        Assert.True(decoder.TrafficProgram);
        Assert.True(decoder.TrafficAnnouncement);
        Assert.False(decoder.Music);
        Assert.Equal(0b1001, decoder.DecoderInfo);
        Assert.Equal(new[] { 87.6, 101.0 }, decoder.AlternativeFrequencies);
    }

    [Fact]
    public void Group1A_GivesTheCountryCode_OnceSeenTwice()
    {
        var decoder = Locked();
        // Block C: linkage 0, variant 0, paging 0, ECC A0
        Group(decoder, 1, false, 0, 0x00A0, 0);
        Assert.Null(decoder.ExtendedCountryCode);
        Group(decoder, 1, false, 0, 0x00A0, 0);
        Assert.Equal(0xA0, decoder.ExtendedCountryCode); // United States
    }

    [Fact]
    public void Group4A_GivesClockTime_AndLocalOffset()
    {
        var decoder = Locked();
        var when = new DateTime(2026, 11, 13, 6, 40, 0, DateTimeKind.Utc);
        int mjd = (int)(when.Date - new DateTime(1858, 11, 17)).TotalDays;
        int b = (mjd >> 15) & 3;
        int c = ((mjd & 0x7FFF) << 1) | (when.Hour >> 4);
        int d = (when.Hour & 0xF) << 12 | when.Minute << 6 | 1 << 5 | 12; // −6:00, in half hours
        Group(decoder, 4, false, b, c, d);

        Assert.Equal(when, decoder.ClockTime);
        Assert.Equal(TimeSpan.FromHours(-6), decoder.ClockOffset);
        Assert.Equal(1, decoder.ClockCount);
    }

    [Fact]
    public void Group10A_GivesTheProgrammeTypeName_OnceBothHalvesArrive()
    {
        var decoder = Locked();
        Group(decoder, 10, false, 0, 'S' << 8 | 'M', 'O' << 8 | 'O');
        Assert.Equal("", decoder.ProgramTypeLabel);
        Group(decoder, 10, false, 1, 'T' << 8 | 'H', ' ' << 8 | ' ');
        Assert.Equal("SMOOTH", decoder.ProgramTypeLabel);
    }

    [Fact]
    public void Group15A_GivesTheLongName_InUtf8()
    {
        var decoder = Locked();
        byte[] name = System.Text.Encoding.UTF8.GetBytes("Jazz Café 91.1\r");
        var padded = new byte[16];
        name.CopyTo(padded, 0);
        for (int segment = 0; segment < 4; segment++)
        {
            int at = 4 * segment;
            Group(decoder, 15, false, segment, padded[at] << 8 | padded[at + 1], padded[at + 2] << 8 | padded[at + 3]);
        }
        Assert.Equal("Jazz Café 91.1", decoder.LongName);
    }

    /// <summary>An RT+ group (sent in 11A here): item toggle and running bits, and two tags.</summary>
    private static void RtPlus(RdsDecoder decoder, int toggle, int type1, int start1, int length1, int type2, int start2, int length2)
    {
        int b = toggle << 4 | 1 << 3 | (type1 >> 3);
        int c = (type1 & 7) << 13 | start1 << 7 | (length1 - 1) << 1 | (type2 >> 5);
        int d = (type2 & 0x1F) << 11 | start2 << 5 | (length2 - 1);
        Group(decoder, 11, false, b, c, d);
    }

    [Fact]
    public void RtPlus_MarksArtistAndTitle_InTheRadioText()
    {
        var decoder = Locked("Now: Miles Davis - So What");
        // 3A: RT+ (AID 4BD7) is carried in group 11A
        Group(decoder, 3, false, 11 << 1, 0, 0x4BD7);
        Assert.Equal("11A", decoder.OpenDataApplications[0x4BD7]);

        RtPlus(decoder, 0, 4, 5, 11, 1, 19, 7); // Artist "Miles Davis", Title "So What"
        Assert.Equal(new[] { ("Title", "So What"), ("Artist", "Miles Davis") },
            decoder.RadioTextPlus.Select(p => (p.Key, p.Value)).ToArray());
        Assert.True(decoder.RadioTextPlusRunning);
        int item = decoder.RadioTextPlusItem;

        // A new item: the old tags go at once; the new ones are read once the new text has come in whole
        Push(decoder, RdsEncoder.StationBits(Pi, 14, "JAZZ 911", "Now: Bill Evans - Peace Piece"));
        RtPlus(decoder, 1, 4, 5, 10, 1, 18, 11);
        Assert.Equal(item + 1, decoder.RadioTextPlusItem);
        Assert.Empty(decoder.RadioTextPlus);
        // (Replaced in place with the same first four characters, the new text takes one more pass to confirm)
        Push(decoder, RdsEncoder.StationBits(Pi, 14, "JAZZ 911", "Now: Bill Evans - Peace Piece"));
        Push(decoder, RdsEncoder.StationBits(Pi, 14, "JAZZ 911", "Now: Bill Evans - Peace Piece"));
        Assert.Equal("Now: Bill Evans - Peace Piece", decoder.StableRadioText);
        Assert.Empty(decoder.RadioTextPlus); // tags sent before the text was whole are not trusted for it
        RtPlus(decoder, 1, 4, 5, 10, 1, 18, 11);
        Assert.Equal(new[] { ("Title", "Peace Piece"), ("Artist", "Bill Evans") },
            decoder.RadioTextPlus.Select(p => (p.Key, p.Value)).ToArray());
    }

    [Fact]
    public void ScrollingName_IsKeptAsFrames()
    {
        var decoder = new RdsDecoder(MultiplexRate);
        string[] pieces = { "NOW PLAY", "ING THE ", "WOODY SH", "OW ON 10", "5.7 FM  ", "NOW PLAY", "ING THE ", "WOODY SH" };
        var frames = new List<string>();
        foreach (string piece in pieces)
        {
            foreach (bool bit in RdsEncoder.StationBits(Pi, 5, piece, "text"))
            {
                decoder.PushBit(bit);
                if (decoder.NameFrame.Length > 0 && (frames.Count == 0 || frames[^1] != decoder.NameFrame))
                    frames.Add(decoder.NameFrame);
            }
        }
        Assert.True(decoder.NameScrolls);
        Assert.Contains("WOODY SH", frames);
        Assert.Contains("OW ON 10", frames);
        Assert.Equal(frames.Count, decoder.NameFrameCount);
        // Never a frame caught halfway from one piece to the next
        Assert.All(frames, f => Assert.Contains(f, pieces));
    }

    [Fact]
    public void RawGroups_AreKept_ForAReaderToCatchUpWith()
    {
        var decoder = Locked();
        long before = decoder.RawGroupCount;
        Group(decoder, 10, false, 0, 'S' << 8 | 'M', 'O' << 8 | 'O');
        Group(decoder, 4, false, 0, 0x1234, 0x5678);
        Assert.Equal(before + 2, decoder.RawGroupCount);

        var into = new RdsGroup[8];
        int n = decoder.CopyRawGroups(before, into);
        Assert.Equal(2, n);
        Assert.Equal(Pi, into[0].A);
        Assert.Equal("10A", RdsDecoder.GroupTypeName(into[0].TypeCode));
        Assert.Equal(0x1234, into[1].C);
        Assert.Equal(0xF, into[1].Valid & 0xF);
        Assert.True(decoder.GroupTypeCounts[20] >= 1); // 10A

        // A reader far behind gets only the newest 256
        for (int i = 0; i < 300; i++)
            Group(decoder, 4, false, 0, i, 0);
        var all = new RdsGroup[400];
        Assert.Equal(256, decoder.CopyRawGroups(0, all));
        Assert.Equal(299, all[255].C);
    }
}
