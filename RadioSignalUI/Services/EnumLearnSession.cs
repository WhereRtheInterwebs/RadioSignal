using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>Why a captured packet was not taken as a button press while learning.</summary>
public enum LearnRejectReason { OtherProtocol, BitLength, Checksum, FieldMissing, OtherRemote }

/// <summary>One accepted button press: the enum field's code and the packet it came from.</summary>
public sealed record LearnedPress(ulong Code, DecodedPacket Packet);

/// <summary>
/// "Learn a remote": watches the Oscilloscope's packet history and turns each button press into the raw code of one
/// enum field, so Protocol Studio can add it to the field's mapping for naming.
/// <para>
/// A press is new packet activity (a new history entry, or a known one whose repeat count grew) that decodes as the
/// protocol, has a valid length and checksum, and, with <see cref="LockToRemote"/>, carries the same values in every
/// other field as the first press (so a neighbour's remote or sensor is ignored). The history merges identical frames,
/// and a remote repeats each frame while the button is held, so activity on the same code within
/// <see cref="PressGap"/> of its last activity counts as the same press.
/// </para>
/// </summary>
public sealed class EnumLearnSession
{
    public static readonly TimeSpan PressGap = TimeSpan.FromSeconds(1.2);

    private readonly Dictionary<Guid, int> _seenRepeats = new();
    private readonly Dictionary<ulong, DateTime> _lastActivity = new();

    public EnumLearnSession(string fieldName, IEnumerable<DecodedPacket> existingHistory)
    {
        FieldName = fieldName;
        // Anything already in the history is not a press made while learning
        foreach (var p in existingHistory)
            _seenRepeats[p.Id] = p.RepeatCount;
    }

    /// <summary>The enum field being learned.</summary>
    public string FieldName { get; set; }

    /// <summary>Only accept packets whose other fields match the first press (same address / device ID).</summary>
    public bool LockToRemote { get; set; } = true;

    /// <summary>Raw bits of every non-checksum field except the learned one, taken from the first accepted press.</summary>
    public IReadOnlyDictionary<string, string>? LockedFields { get; private set; }

    /// <summary>The most recent accepted packet: a sample payload for creating a device.</summary>
    public DecodedPacket? LastAcceptedPacket { get; private set; }

    public int PressCount { get; private set; }
    public Dictionary<LearnRejectReason, int> Rejected { get; } = new();

    /// <summary>Forgets the locked remote so the next press locks again.</summary>
    public void ResetLock() => LockedFields = null;

    /// <summary>
    /// Looks at a history snapshot (newest first, as <see cref="PacketHistoryManager.GetSnapshot"/> returns it)
    /// and returns the presses since the last call, oldest first.
    /// </summary>
    public List<LearnedPress> Process(IReadOnlyList<DecodedPacket> snapshot, ProtocolSignature signature, DateTime now)
    {
        var presses = new List<LearnedPress>();
        for (int i = snapshot.Count - 1; i >= 0; i--)
        {
            var pkt = snapshot[i];
            bool known = _seenRepeats.TryGetValue(pkt.Id, out int seen);
            if (known && pkt.RepeatCount <= seen) continue; // no new frames
            _seenRepeats[pkt.Id] = pkt.RepeatCount;

            var press = Evaluate(pkt, signature, now, out var reject);
            if (reject != null)
            {
                Rejected[reject.Value] = Rejected.GetValueOrDefault(reject.Value) + 1;
                continue;
            }
            if (press != null)
                presses.Add(press);
        }
        return presses;
    }

    private LearnedPress? Evaluate(DecodedPacket pkt, ProtocolSignature sig, DateTime now, out LearnRejectReason? reject)
    {
        reject = null;
        if (!ProtocolStudioState.AreProtocolsMatching(pkt.ProtocolName, sig.Name))
        {
            reject = LearnRejectReason.OtherProtocol;
            return null;
        }
        if (sig.ValidBitLengths is { Length: > 0 } lengths && !lengths.Contains(pkt.Binary.Length))
        {
            reject = LearnRejectReason.BitLength;
            return null;
        }

        var dissection = PacketDissectorEngine.Dissect(pkt, sig);
        if (dissection.HasChecksum && !dissection.ChecksumValid)
        {
            reject = LearnRejectReason.Checksum;
            return null;
        }

        var field = dissection.Fields.FirstOrDefault(f => string.Equals(f.Name, FieldName, StringComparison.OrdinalIgnoreCase));
        if (field == null || field.RawBitString.Length == 0)
        {
            reject = LearnRejectReason.FieldMissing;
            return null;
        }

        var others = dissection.Fields
            .Where(f => !f.IsChecksumField && f.Definition.FieldType != PacketFieldType.Checksum
                        && !string.Equals(f.Name, FieldName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().RawBitString, StringComparer.OrdinalIgnoreCase);

        if (LockToRemote && LockedFields != null &&
            LockedFields.Any(kv => !others.TryGetValue(kv.Key, out var bits) || bits != kv.Value))
        {
            reject = LearnRejectReason.OtherRemote;
            return null;
        }
        LockedFields ??= others;

        ulong code = field.RawUnsignedValue;
        bool samePress = _lastActivity.TryGetValue(code, out var last) && now - last < PressGap;
        _lastActivity[code] = now;
        LastAcceptedPacket = pkt;
        if (samePress) return null;

        PressCount++;
        return new LearnedPress(code, pkt);
    }
}

/// <summary>Builds a Telecommand <see cref="RemoteDevice"/> from a protocol and one captured packet of the remote.</summary>
public static class ProtocolDeviceBuilder
{
    /// <summary>
    /// A device whose shared fields are the sample packet's field values, so every button starts as that remote
    /// (address, device ID) and overrides only <paramref name="buttonField"/>. RF settings come from the capture.
    /// </summary>
    public static RemoteDevice Build(string name, string presetId, string? fieldLayout, ProtocolSignature layoutSignature,
                                     DecodedPacket sample, string? buttonField)
    {
        var dissection = PacketDissectorEngine.Dissect(sample, layoutSignature);
        var shared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in dissection.Fields)
        {
            if (f.IsChecksumField || f.Definition.FieldType == PacketFieldType.Checksum) continue;
            if (!string.IsNullOrWhiteSpace(f.EditableValue))
                shared[f.Name] = f.EditableValue;
        }

        return new RemoteDevice
        {
            Name = name,
            PresetId = presetId,
            FieldLayout = fieldLayout,
            BaseCodeHex = SignalGeneratorHelper.BinaryToHex(sample.Binary),
            BitLength = sample.Binary.Length,
            SharedFields = shared,
            ButtonField = buttonField ?? DeviceSignalResolver.GuessButtonField(layoutSignature.Fields ?? Array.Empty<PacketFieldDefinition>()),
            FrequencyMHz = sample.CaptureCenterFrequencyMHz > 0 ? Math.Round(sample.CaptureCenterFrequencyMHz, 4) : 433.92,
            IsFsk = sample.IsFrequencyModulated,
            FskDeviationKHz = sample.MeasuredFskDeviationKHz > 0 ? sample.MeasuredFskDeviationKHz : 30.0
        };
    }
}
