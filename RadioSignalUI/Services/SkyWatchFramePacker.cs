using System.Buffers.Binary;
using RadioSignal.Adsb;

namespace RadioSignalUI.Services;

/// <summary>
/// Packs <see cref="AdsbSnapshot"/>s into the binary frames <c>skyWatch.frame</c> reads. Each frame carries only
/// what changed since the page's last frame: the aircraft that changed, the keys that went away, and the trail
/// points added since then. A busy sky of a hundred aircraft at four frames a second therefore costs a few KB/s.
/// Aircraft that did not change are aged by the browser on its own clock. Keep one packer per page.
/// <para>
/// All values are little-endian. A frame is a header followed by two lists.
/// </para>
/// <list type="bullet">
/// <item>Header: u8 version (1), u8 flags (bit 0 reference estimated, bit 1 full state, bit 2 simulated traffic), f64 reference latitude,
/// f64 reference longitude (NaN when there is none).</item>
/// <item>Removed: u16 count, then a u32 key each.</item>
/// <item>Changed: u16 count, then one record each, laid out as follows.</item>
/// </list>
/// <para>
/// A record holds u32 key, u16 flags (see <see cref="Flags"/>), f32 lat, f32 lon, f32 position age s, f32 seen-ago
/// s, i32 altitude ft (int.MinValue none), i16 vertical rate (ft/min, short.MinValue none), u16 ground speed × 10
/// (0xFFFF none), u16 track × 100 (0xFFFF none), u16 squawk (0xFFFF none), i8 signal dBFS (−128 none), 2 bytes
/// category, 8 bytes callsign (ASCII, space padded), u32 messages, f32 estimated range NM for an aircraft without a
/// position (NaN none), u16 new trail points, then per point f32 lat,
/// f32 lon, i16 altitude in hundreds of ft (short.MinValue none).
/// </para>
/// </summary>
public sealed class SkyWatchFramePacker
{
    public const byte Version = 1;
    private const int RecordBytes = 4 + 2 + 4 * 4 + 4 + 2 + 2 + 2 + 2 + 1 + 2 + 8 + 4 + 4 + 2;
    private const int PointBytes = 4 + 4 + 2;

    /// <summary>Record flags.</summary>
    [Flags]
    public enum Flags : ushort
    {
        HasPosition = 1,
        OnGround = 2,
        Emergency = 4,
        Alert = 8,
        HasAdsb = 16,
        NonIcao = 32,
        Rebroadcast = 64,
        AltitudeIsGnss = 128,
        TrackIsHeading = 256,
        HeardOn1090 = 512,
        HeardOnUat = 1024,
        Military = 2048,
    }

    private readonly Dictionary<uint, (long Version, double LastTrailTime)> _sent = new();

    /// <summary>Forgets what was sent, so the next frame carries everything (after the page reloads its map).</summary>
    public void Reset() => _sent.Clear();

    /// <summary>The next frame, or null when nothing changed.</summary>
    public byte[]? Pack(AdsbSnapshot snap)
    {
        bool full = _sent.Count == 0;
        var present = new HashSet<uint>(snap.Aircraft.Count);
        var changed = new List<(AircraftView A, int FirstPoint)>();
        int points = 0;
        foreach (var a in snap.Aircraft)
        {
            present.Add(a.Key);
            _sent.TryGetValue(a.Key, out var was);
            bool known = _sent.ContainsKey(a.Key);
            if (known && was.Version == a.Version) continue;
            int first = 0;
            if (known)
            {
                while (first < a.Trail.Length && a.Trail[first].TimeSeconds <= was.LastTrailTime) first++;
            }
            changed.Add((a, first));
            points += a.Trail.Length - first;
        }
        var removed = _sent.Keys.Where(k => !present.Contains(k)).ToList();
        if (changed.Count == 0 && removed.Count == 0 && !full) return null;

        var buf = new byte[1 + 1 + 16 + 2 + removed.Count * 4 + 2 + changed.Count * RecordBytes + points * PointBytes];
        var s = buf.AsSpan();
        int o = 0;
        s[o++] = Version;
        s[o++] = (byte)((snap.ReferenceIsEstimated ? 1 : 0) | (full ? 2 : 0) | (snap.Simulated ? 4 : 0));
        WriteF64(s, ref o, snap.ReferenceLat ?? double.NaN);
        WriteF64(s, ref o, snap.ReferenceLon ?? double.NaN);

        WriteU16(s, ref o, removed.Count);
        foreach (uint k in removed)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], k);
            o += 4;
            _sent.Remove(k);
        }

        WriteU16(s, ref o, changed.Count);
        foreach (var (a, first) in changed)
        {
            var flags = (a.Lat != null ? Flags.HasPosition : 0)
                | (a.OnGround == true ? Flags.OnGround : 0)
                | (a.IsEmergency ? Flags.Emergency : 0)
                | (a.Alert ? Flags.Alert : 0)
                | (a.HasAdsb ? Flags.HasAdsb : 0)
                | (a.AddressType == AdsbAddressType.NonIcao ? Flags.NonIcao : 0)
                | (a.AddressType is AdsbAddressType.TisB or AdsbAddressType.AdsR ? Flags.Rebroadcast : 0)
                | (a.AltitudeFt == null && a.GnssAltitudeFt != null ? Flags.AltitudeIsGnss : 0)
                | (a.TrackDeg == null && a.HeadingDeg != null ? Flags.TrackIsHeading : 0)
                | ((a.Links & AdsbLinks.Es1090) != 0 ? Flags.HeardOn1090 : 0)
                | ((a.Links & AdsbLinks.Uat978) != 0 ? Flags.HeardOnUat : 0)
                | (a.MilitaryBlock != null ? Flags.Military : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], a.Key); o += 4;
            WriteU16(s, ref o, (int)flags);
            WriteF32(s, ref o, (float)(a.Lat ?? 0));
            WriteF32(s, ref o, (float)(a.Lon ?? 0));
            WriteF32(s, ref o, (float)(a.PositionAgeSeconds ?? double.NaN));
            WriteF32(s, ref o, (float)a.SeenAgoSeconds);
            BinaryPrimitives.WriteInt32LittleEndian(s[o..], a.AltitudeFt ?? a.GnssAltitudeFt ?? int.MinValue); o += 4;
            BinaryPrimitives.WriteInt16LittleEndian(s[o..], a.VerticalRateFpm is { } vr ? (short)Math.Clamp(vr, -32767, 32767) : short.MinValue); o += 2;
            WriteU16(s, ref o, a.GroundSpeedKt is { } gs ? (int)Math.Clamp(Math.Round(gs * 10), 0, 0xFFFE) : 0xFFFF);
            WriteU16(s, ref o, (a.TrackDeg ?? a.HeadingDeg) is { } trk ? (int)Math.Round(trk * 100) % 36000 : 0xFFFF);
            WriteU16(s, ref o, a.Squawk ?? 0xFFFF);
            s[o++] = (byte)(sbyte)(double.IsFinite(a.SignalDb) ? Math.Clamp((int)Math.Round(a.SignalDb), -127, 127) : -128);
            WriteAscii(s.Slice(o, 2), a.Category); o += 2;
            WriteAscii(s.Slice(o, 8), a.Callsign); o += 8;
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], (uint)Math.Min(a.Messages, uint.MaxValue)); o += 4;
            WriteF32(s, ref o, (float)(a.EstimatedRangeNm ?? double.NaN));
            WriteU16(s, ref o, a.Trail.Length - first);
            for (int k = first; k < a.Trail.Length; k++)
            {
                var p = a.Trail[k];
                WriteF32(s, ref o, (float)p.Lat);
                WriteF32(s, ref o, (float)p.Lon);
                BinaryPrimitives.WriteInt16LittleEndian(s[o..], p.AltitudeFt is { } alt ? (short)Math.Clamp(alt / 100, -32767, 32767) : short.MinValue);
                o += 2;
            }
            _sent[a.Key] = (a.Version, a.Trail.Length > 0 ? a.Trail[^1].TimeSeconds : double.NegativeInfinity);
        }
        return buf;
    }

    private static void WriteU16(Span<byte> s, ref int o, int v)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(s[o..], (ushort)v);
        o += 2;
    }

    private static void WriteF32(Span<byte> s, ref int o, float v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(s[o..], v);
        o += 4;
    }

    private static void WriteF64(Span<byte> s, ref int o, double v)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(s[o..], v);
        o += 8;
    }

    private static void WriteAscii(Span<byte> dest, string? text)
    {
        dest.Fill((byte)' ');
        if (text == null) return;
        for (int k = 0; k < dest.Length && k < text.Length; k++)
            dest[k] = text[k] is >= ' ' and <= '~' ? (byte)text[k] : (byte)'?';
    }
}
