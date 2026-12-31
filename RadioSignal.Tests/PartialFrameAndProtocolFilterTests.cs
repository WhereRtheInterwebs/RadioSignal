using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadioSignal.Models;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Frames cut out of a longer message must not decode as a shorter protocol, and the Packet Analyzer's protocol picker
/// and draft preview must decode with that one protocol only.
/// </summary>
public class PartialFrameAndProtocolFilterTests
{
    private const string Message32 = "00000000111011100101001001111010"; // 0x00EE527A, a real 250/750 µs remote

    // [OFF, ON, OFF, ON...]: a sync gap, then each frame's bits (1:3 PWM), a stop pulse and a sync gap
    private static List<int> PwmTimings(string bits, int repeats = 3, int te = 250, int syncUs = 7860)
    {
        var t = new List<int> { syncUs };
        for (int r = 0; r < repeats; r++)
        {
            foreach (char c in bits)
            {
                t.Add(c == '1' ? te * 3 : te);
                t.Add(c == '1' ? te : te * 3);
            }
            t.Add(te);
            t.Add(syncUs);
        }
        return t;
    }

    private static List<DecodedPacket> Decode(List<int> timings) =>
        new ProtocolDecoderEngine { RegisteredProtocolsOnly = true }
            .Analyze(ProtocolRepository.ConvertTimingsToPulseSymbols(timings.ToArray())).DecodedPackets;

    private static PacketAnalyzerService LoadedService(string bits)
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_Filter_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(new PacketHistoryManager(), repo);
        svc.LoadPacketIntoTopSlicer(new DecodedPacket { ProtocolName = "Test", ReplayTimingsUs = PwmTimings(bits).ToArray() });
        return svc;
    }

    [Fact]
    public void LongerMessage_IsNotReadAsA24BitProtocol()
    {
        var packets = Decode(PwmTimings(Message32));

        Assert.DoesNotContain(packets, p => p.BitCount == 24);
        Assert.All(packets, p => Assert.Equal(Message32, p.Binary));
    }

    [Fact]
    public void LongerMessageWithADroppedPulse_IsNotReadFromTheGap()
    {
        var timings = PwmTimings(Message32, repeats: 1);
        // Losing the 2nd bit's short pulse merges the LOWs around it into one ~1.75 ms "gap", 30 bits before the end
        timings[2] += timings[3] + timings[4];
        timings.RemoveRange(3, 2);

        Assert.DoesNotContain(Decode(timings), p => p.BitCount == 24);
    }

    [Fact]
    public void RepeatsSeparatedByAWidePreamble_AllDecode()
    {
        // As a LaCrosse TX141 sends it: 4 wide sync pulses before each repeat, an alternating 41st bit after it, a gap only after the last
        const string bits = "1000111000000010000011110011111001101100"; // 0x8E020F3E6C
        var timings = new List<int> { 20000 };
        for (int r = 0; r < 4; r++)
        {
            for (int s = 0; s < 4; s++) timings.AddRange(new[] { 685, 775 });
            foreach (char c in bits) timings.AddRange(c == '1' ? new[] { 440, 292 } : new[] { 210, 523 });
            timings.AddRange(r % 2 == 1 ? new[] { 440, 350 } : new[] { 210, 590 });
        }
        timings[^1] = 46800;

        var packets = Decode(timings);
        Assert.Equal(4, Assert.Single(packets, p => p.Binary == bits).RepeatCount);
        Assert.DoesNotContain(packets, p => p.Binary != bits);

        // Its own protocol wins over Dooya Blind, the other 40-bit one
        var packet = packets.Single();
        Assert.StartsWith("LaCrosse TX141", packet.ProtocolName);
        var dissected = PacketDissectorEngine.Dissect(packet, ProtocolDecoderEngine.FindSignature(packet.ProtocolName)!);
        Assert.True(dissected.HasChecksum && dissected.ChecksumValid);
        Assert.Equal(2.7, dissected.Fields.Single(f => f.Name == "Temperature").NumericValue, 3);
        Assert.Equal(62, dissected.Fields.Single(f => f.Name == "Humidity").NumericValue);
        Assert.Equal("OK", dissected.Fields.Single(f => f.Name == "Battery").FormattedValue);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Whole24BitFrame_StillDecodes(int repeats)
    {
        const string bits = "101001011111000000011101";
        var packet = Assert.Single(Decode(PwmTimings(bits, repeats)), p => p.Binary == bits);
        Assert.Equal(repeats, packet.RepeatCount);
    }

    [Fact]
    public void ProtocolFilter_DecodesWithThatProtocolOnly_AndClears()
    {
        const string bits = "101001011111000000011101";
        var svc = LoadedService(bits);
        string automatic = svc.ActiveTopPacket!.ProtocolName;

        var matches = svc.GetMatchingProtocols();
        Assert.True(matches.Count > 1);
        string other = matches.First(m => m.Packet.Binary == bits && !automatic.StartsWith(m.Protocol)).Protocol;

        svc.SetProtocolFilter(other);
        Assert.All(svc.TopFrame!.Analysis.DecodedPackets, p => Assert.StartsWith(other, p.ProtocolName));
        Assert.StartsWith(other, svc.ActiveTopPacket!.ProtocolName);

        svc.SetProtocolFilter(null);
        Assert.Equal(automatic, svc.ActiveTopPacket!.ProtocolName);
    }

    [Fact]
    public void ProtocolFilter_ThatDoesNotMatch_DecodesNothing()
    {
        var svc = LoadedService(Message32);
        svc.SetProtocolFilter("AcuRite 606TX");

        Assert.Empty(svc.TopFrame!.Analysis.DecodedPackets);
        Assert.False(svc.ActiveTopPacket!.IsKnownSignature);
        Assert.Equal("Unmatched (Capture)", svc.ActiveTopPacket.ProtocolName);
    }

    [Fact]
    public void DraftPreview_DecodesOnlyTheDraft_ThenReturnsToTheFilter()
    {
        var svc = LoadedService(Message32);
        svc.SetProtocolFilter("Nexa / HomeEasy");
        var draft = new ProtocolSignature
        {
            Name = "My 32-bit remote",
            TeShortUs = 250,
            TeLongUs = 750,
            SyncMinUs = 7000,
            SyncMaxUs = 9000,
            ValidBitLengths = new[] { 32 },
            LongHighIsOne = true,
            ToleranceRatio = 0.25
        };

        svc.ApplyDraftPreview(draft);
        var packet = Assert.Single(svc.TopFrame!.Analysis.DecodedPackets);
        Assert.StartsWith(draft.Name, packet.ProtocolName);
        Assert.Equal(Message32, packet.Binary);

        svc.ApplyDraftPreview(draft with { ValidBitLengths = new[] { 24 } });
        Assert.Empty(svc.TopFrame!.Analysis.DecodedPackets);
        Assert.Equal(Message32, svc.ActiveTopPacket!.Binary); // still there to work on the draft's fields

        svc.ClearDraftPreview();
        Assert.StartsWith("Nexa / HomeEasy", Assert.Single(svc.TopFrame!.Analysis.DecodedPackets).ProtocolName);
    }

    [Fact]
    public void Studio_KeepsThePreviewedDraft_WhenItDoesNotMatch()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_Filter_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("EV1527", repo, force: true);
        state.TogglePreview(true);

        state.SyncWithDissector(new DecodedPacket { ProtocolName = "Unmatched (Capture)", Binary = "1010", BitCount = 4 }, repo);

        Assert.Equal("EV1527", state.Name);
    }
}
