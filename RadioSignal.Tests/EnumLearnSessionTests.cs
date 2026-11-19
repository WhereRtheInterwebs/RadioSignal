using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Learn a remote: button presses from the packet history become enum codes; enum table helpers.</summary>
public class EnumLearnSessionTests
{
    private const string Proto = "LearnTest";

    private static readonly ProtocolSignature Sig = new()
    {
        Name = Proto,
        Category = "Test",
        FramingStyle = PhysicalFramingStyle.Pwm,
        TeShortUs = 320,
        TeLongUs = 960,
        SyncMinUs = 9000,
        SyncMaxUs = 12000,
        ValidBitLengths = new[] { 12 },
        Fields = new PacketFieldDefinition[]
        {
            new() { Name = "Address", BitOffset = 0, BitLength = 6, FieldType = PacketFieldType.UnsignedInt },
            new() { Name = "Button", BitOffset = 6, BitLength = 6, FieldType = PacketFieldType.Enum }
        }
    };

    private static DecodedPacket Packet(int address, int button, string proto = Proto, int repeats = 1) => new()
    {
        ProtocolName = proto,
        IsKnownSignature = true,
        Binary = Convert.ToString(address, 2).PadLeft(6, '0') + Convert.ToString(button, 2).PadLeft(6, '0'),
        BitCount = 12,
        RepeatCount = repeats
    };

    /// <summary>The history list, newest first, the way PacketHistoryManager keeps it.</summary>
    private sealed class FakeHistory
    {
        public readonly List<DecodedPacket> Packets = new();
        public void Add(DecodedPacket p) => Packets.Insert(0, p);
        public void Repeat(DecodedPacket p)
        {
            p.RepeatCount++;
            Packets.Remove(p);
            Packets.Insert(0, p);
        }
    }

    [Fact]
    public void ExistingHistory_IsNotAPress()
    {
        var h = new FakeHistory();
        h.Add(Packet(5, 1));
        var session = new EnumLearnSession("Button", h.Packets);
        Assert.Empty(session.Process(h.Packets, Sig, DateTime.Now));
    }

    [Fact]
    public void NewPacket_IsAPress_AndRepeatsWithinGapAreTheSamePress()
    {
        var h = new FakeHistory();
        var session = new EnumLearnSession("Button", h.Packets);
        var t = DateTime.Now;

        var power = Packet(5, 0x1A);
        h.Add(power);
        var presses = session.Process(h.Packets, Sig, t);
        Assert.Equal(new ulong[] { 0x1A }, presses.Select(p => p.Code));

        // Held button: more frames of the same code right away
        h.Repeat(power);
        Assert.Empty(session.Process(h.Packets, Sig, t.AddMilliseconds(300)));

        // Pressed again later: a new press on a code already known
        h.Repeat(power);
        Assert.Single(session.Process(h.Packets, Sig, t.AddSeconds(3)));
        Assert.Equal(2, session.PressCount);
    }

    [Fact]
    public void LockToRemote_IgnoresOtherAddresses_UntilUnlocked()
    {
        var h = new FakeHistory();
        var session = new EnumLearnSession("Button", h.Packets);
        var t = DateTime.Now;

        h.Add(Packet(5, 1));
        Assert.Single(session.Process(h.Packets, Sig, t));
        Assert.Equal("000101", session.LockedFields!["Address"]);

        h.Add(Packet(9, 2)); // neighbour's remote
        Assert.Empty(session.Process(h.Packets, Sig, t.AddSeconds(2)));
        Assert.Equal(1, session.Rejected[LearnRejectReason.OtherRemote]);

        session.LockToRemote = false;
        h.Add(Packet(9, 3));
        Assert.Single(session.Process(h.Packets, Sig, t.AddSeconds(4)));
    }

    [Fact]
    public void OtherProtocolsAndLengths_AreRejected()
    {
        var h = new FakeHistory();
        var session = new EnumLearnSession("Button", h.Packets);
        h.Add(Packet(5, 1, proto: "Weather Sensor"));
        h.Add(new DecodedPacket { ProtocolName = Proto, Binary = "1010", BitCount = 4 });
        Assert.Empty(session.Process(h.Packets, Sig, DateTime.Now));
        Assert.Equal(1, session.Rejected[LearnRejectReason.OtherProtocol]);
        Assert.Equal(1, session.Rejected[LearnRejectReason.BitLength]);
    }

    [Fact]
    public void EnumEntries_RoundTripAndCompareAcrossSpellings()
    {
        var entries = ProtocolStudioState.ParseEnumEntries("0x1A=Power, 27=Mute, 0b11100=");
        Assert.Equal(3, entries.Count);
        Assert.Equal(new ProtocolStudioState.EnumEntry("0b11100", ""), entries[2]);

        entries[2] = entries[2] with { Label = "Vol up, fast" };
        string text = ProtocolStudioState.FormatEnumEntries(entries);
        Assert.Equal("0x1A=Power, 27=Mute, 0b11100=Vol up fast", text);

        Assert.True(ProtocolStudioState.EnumKeysEqual("0x1B", "27"));
        Assert.Equal("0x1A", ProtocolStudioState.FormatEnumHexKey(26, 6));
        Assert.Equal("0x01A", ProtocolStudioState.FormatEnumHexKey(26, 12));
    }

    [Fact]
    public void ProtocolDeviceBuilder_TakesSharedFieldsFromTheSample()
    {
        var device = ProtocolDeviceBuilder.Build("Fan", "LearnTest", null, Sig, Packet(5, 0x1A), "Button");
        Assert.Equal("5", device.SharedFields["Address"]);
        Assert.Equal("Button", device.ButtonField);
        Assert.Equal(12, device.BitLength);
    }
}
