using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// UAT (978 MHz, DO-282B) ADS-B frames. An aircraft sends one message a second, in one of two sizes, each
    /// protected by Reed–Solomon parity:
    /// <list type="bullet">
    /// <item>Basic: 18 bytes of payload and 12 of parity, RS(30,18), correcting 6 bytes.</item>
    /// <item>Long: 34 bytes of payload and 14 of parity, RS(48,34), correcting 7 bytes.</item>
    /// </list>
    /// The payload starts with a header: a type code (0 means basic), an address qualifier and the 24-bit address.
    /// Then comes the state vector, which gives latitude and longitude outright (no CPR), altitude, and velocity or
    /// ground movement. Types 1 and 3 add mode status: the callsign in base-40, the emitter category and the
    /// emergency state.
    /// </summary>
    public static class UatFrame
    {
        public const int BasicBytes = 18, BasicParity = 12, LongBytes = 34, LongParity = 14;
        public const int LongFrameBits = (LongBytes + LongParity) * 8;

        /// <summary>The 36-bit sync word before every ADS-B frame (the ground uplink uses its complement).</summary>
        public const ulong SyncWord = 0xEACDDA4E2UL;

        private const string Base40 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ  ..";

        private static readonly ReedSolomon BasicCode = new(BasicParity);
        private static readonly ReedSolomon LongCode = new(LongParity);

        /// <summary>
        /// Corrects and extracts the payload from the 48 bytes after a sync word: first as a long frame, then as a
        /// basic one (which only fills the first 30). Null when neither checks.
        /// </summary>
        public static (byte[] Payload, int Errors)? TryCorrect(ReadOnlySpan<byte> frame)
        {
            if (frame.Length < LongBytes + LongParity) return null;
            Span<byte> buf = stackalloc byte[LongBytes + LongParity];
            frame[..buf.Length].CopyTo(buf);
            int errs = LongCode.Decode(buf);
            if (errs >= 0 && (buf[0] >> 3) != 0)
                return (buf[..LongBytes].ToArray(), errs);

            frame[..buf.Length].CopyTo(buf);
            var basic = buf[..(BasicBytes + BasicParity)];
            errs = BasicCode.Decode(basic);
            if (errs >= 0 && (basic[0] >> 3) == 0)
                return (basic[..BasicBytes].ToArray(), errs);
            return null;
        }

        /// <summary>Data then parity, ready to send: a basic frame when the type code is 0, a long one otherwise.</summary>
        public static byte[] Seal(byte[] payload)
        {
            bool basic = (payload[0] >> 3) == 0;
            int data = basic ? BasicBytes : LongBytes, parity = basic ? BasicParity : LongParity;
            var frame = new byte[data + parity];
            payload.AsSpan(0, data).CopyTo(frame);
            (basic ? BasicCode : LongCode).Encode(frame.AsSpan(0, data), frame.AsSpan(data));
            return frame;
        }

        /// <summary>Decodes a corrected payload into a message for the tracker.</summary>
        public static ModeSMessage Parse(byte[] p, int errors)
        {
            int type = p[0] >> 3, qualifier = p[0] & 7;
            uint address = (uint)(p[1] << 16 | p[2] << 8 | p[3]);
            var m = new ModeSMessage
            {
                Bytes = p,
                Df = -1,
                Link = AdsbLinks.Uat978,
                Address = address,
                CorrectedBits = errors,
                TypeCode = type,
            };
            m.AddressType = qualifier switch
            {
                0 => AdsbAddressType.Icao,
                2 or 3 => AdsbAddressType.TisB,
                6 => AdsbAddressType.AdsR,
                1 or 4 or 5 => AdsbAddressType.NonIcao,
                _ => AdsbAddressType.Unknown,
            };
            if (type <= 10) ParseStateVector(m, p);
            if (type is 1 or 3 && p.Length >= LongBytes) ParseModeStatus(m, p);
            return m;
        }

        private static void ParseStateVector(ModeSMessage m, byte[] f)
        {
            int nic = f[11] & 15;
            int rawLat = f[4] << 15 | f[5] << 7 | f[6] >> 1;
            int rawLon = (f[6] & 1) << 23 | f[7] << 15 | f[8] << 7 | f[9] >> 1;
            if (nic != 0 || rawLat != 0 || rawLon != 0)
            {
                double lat = rawLat * 360.0 / 16777216.0, lon = rawLon * 360.0 / 16777216.0;
                if (lat > 90) lat -= 180;
                if (lon > 180) lon -= 360;
                m.Position = (lat, lon);
            }

            int rawAlt = f[10] << 4 | (f[11] & 0xF0) >> 4;
            if (rawAlt != 0)
            {
                m.AltitudeFt = (rawAlt - 1) * 25 - 1000;
                m.AltitudeIsGnss = (f[9] & 1) != 0;
            }

            int airGround = (f[12] >> 6) & 3;
            int rawA = (f[12] & 0x1F) << 6 | (f[13] & 0xFC) >> 2;
            int rawB = (f[13] & 3) << 9 | f[14] << 1 | (f[15] & 0x80) >> 7;
            if (airGround is 0 or 1)
            {
                m.OnGround = false;
                int scale = airGround == 1 ? 4 : 1;
                double? ns = (rawA & 0x3FF) != 0 ? ((rawA & 0x3FF) - 1) * scale * ((rawA & 0x400) != 0 ? -1 : 1) : null;
                double? ew = (rawB & 0x3FF) != 0 ? ((rawB & 0x3FF) - 1) * scale * ((rawB & 0x400) != 0 ? -1 : 1) : null;
                if (ns is { } n && ew is { } e)
                {
                    m.GroundSpeedKt = Math.Sqrt(n * n + e * e);
                    double trk = Math.Atan2(e, n) * 180 / Math.PI;
                    m.TrackDeg = trk < 0 ? trk + 360 : trk;
                }
                int rawV = (f[15] & 0x7F) << 4 | (f[16] & 0xF0) >> 4;
                if ((rawV & 0x1FF) != 0)
                    m.VerticalRateFpm = ((rawV & 0x1FF) - 1) * 64 * ((rawV & 0x200) != 0 ? -1 : 1);
            }
            else if (airGround == 2)
            {
                m.OnGround = true;
                if ((rawA & 0x3FF) != 0) m.GroundSpeedKt = (rawA & 0x3FF) - 1;
                int trackType = (rawB & 0x600) >> 9;
                double angle = (rawB & 0x1FF) * 360.0 / 512;
                if (trackType == 1) m.TrackDeg = angle;
                else if (trackType is 2 or 3) m.HeadingDeg = angle;
            }
        }

        private static void ParseModeStatus(ModeSMessage m, byte[] f)
        {
            int v1 = f[17] << 8 | f[18], v2 = f[19] << 8 | f[20], v3 = f[21] << 8 | f[22];
            int category = (v1 / 1600) % 40;
            Span<char> cs = stackalloc char[8];
            cs[0] = Base40[(v1 / 40) % 40]; cs[1] = Base40[v1 % 40];
            cs[2] = Base40[(v2 / 1600) % 40]; cs[3] = Base40[(v2 / 40) % 40]; cs[4] = Base40[v2 % 40];
            cs[5] = Base40[(v3 / 1600) % 40]; cs[6] = Base40[(v3 / 40) % 40]; cs[7] = Base40[v3 % 40];
            string text = new string(cs).TrimEnd();
            bool isCallsign = (f[26] & 0x02) != 0;
            if (isCallsign)
            {
                if (text.Length > 0) m.Callsign = text;
            }
            else if (text.Length == 4 && int.TryParse(text, out int squawk))
            {
                // The field carries the squawk (as four digits) when the aircraft has no flight ID
                m.Squawk = squawk;
            }
            if (category > 0) m.Category = $"{(char)('A' + category / 8)}{category % 8}";
            int emergency = (f[23] >> 5) & 7;
            m.Emergency = emergency;
            if (emergency != 0) m.Alert = true;
            m.AdsbVersion = (f[23] >> 2) & 7;
        }

        /// <summary>
        /// A UAT ADS-B payload as an aircraft would send it (the simulator and tests). Type 0 (basic) carries the
        /// state vector; type 1 (long) adds mode status with the callsign and emitter category.
        /// </summary>
        public static byte[] Encode(uint address, double lat, double lon, int altitudeFt, double groundSpeedKt, double trackDeg,
            int verticalRateFpm, bool onGround = false, string? callsign = null, string category = "A1", int emergency = 0, int qualifier = 0)
        {
            bool longForm = callsign != null;
            var p = new byte[longForm ? LongBytes : BasicBytes];
            p[0] = (byte)((longForm ? 1 : 0) << 3 | (qualifier & 7));
            p[1] = (byte)(address >> 16); p[2] = (byte)(address >> 8); p[3] = (byte)address;

            int rawLat = (int)Math.Round((lat < 0 ? lat + 180 : lat) / 360.0 * 16777216.0) & 0x7FFFFF;
            int rawLon = (int)Math.Round((lon < 0 ? lon + 360 : lon) / 360.0 * 16777216.0) & 0xFFFFFF;
            p[4] = (byte)(rawLat >> 15);
            p[5] = (byte)(rawLat >> 7);
            p[6] = (byte)((rawLat & 0x7F) << 1 | (rawLon >> 23 & 1));
            p[7] = (byte)(rawLon >> 15);
            p[8] = (byte)(rawLon >> 7);
            p[9] = (byte)((rawLon & 0x7F) << 1); // barometric
            int rawAlt = Math.Clamp((int)Math.Round((altitudeFt + 1000) / 25.0) + 1, 1, 0xFFF);
            p[10] = (byte)(rawAlt >> 4);
            p[11] = (byte)((rawAlt & 0xF) << 4 | 8); // NIC 8

            int rawA, rawB, rawV = 0, airGround;
            if (onGround)
            {
                airGround = 2;
                rawA = Math.Min((int)Math.Round(groundSpeedKt) + 1, 0x3FF);
                rawB = 1 << 9 | ((int)Math.Round(trackDeg * 512 / 360) & 0x1FF);
            }
            else
            {
                airGround = 0;
                double rad = trackDeg * Math.PI / 180;
                double ns = groundSpeedKt * Math.Cos(rad), ew = groundSpeedKt * Math.Sin(rad);
                rawA = (ns < 0 ? 0x400 : 0) | Math.Min((int)Math.Round(Math.Abs(ns)) + 1, 0x3FF);
                rawB = (ew < 0 ? 0x400 : 0) | Math.Min((int)Math.Round(Math.Abs(ew)) + 1, 0x3FF);
                rawV = (verticalRateFpm < 0 ? 0x200 : 0) | Math.Min((int)Math.Round(Math.Abs(verticalRateFpm) / 64.0) + 1, 0x1FF);
            }
            p[12] = (byte)(airGround << 6 | (rawA >> 6 & 0x1F));
            p[13] = (byte)((rawA & 0x3F) << 2 | (rawB >> 9 & 3));
            p[14] = (byte)(rawB >> 1);
            p[15] = (byte)((rawB & 1) << 7 | (rawV >> 4 & 0x7F));
            p[16] = (byte)((rawV & 0xF) << 4);

            if (longForm)
            {
                string cs = callsign!.ToUpperInvariant().PadRight(8)[..8];
                int C(int k) { int i = Base40.IndexOf(cs[k]); return i < 0 ? 36 : i; }
                int cat = Math.Clamp((char.ToUpperInvariant(category[0]) - 'A') * 8 + (category.Length > 1 ? category[1] - '0' : 0), 0, 39);
                int v1 = cat * 1600 + C(0) * 40 + C(1), v2 = C(2) * 1600 + C(3) * 40 + C(4), v3 = C(5) * 1600 + C(6) * 40 + C(7);
                p[17] = (byte)(v1 >> 8); p[18] = (byte)v1;
                p[19] = (byte)(v2 >> 8); p[20] = (byte)v2;
                p[21] = (byte)(v3 >> 8); p[22] = (byte)v3;
                p[23] = (byte)((emergency & 7) << 5 | 2 << 2); // UAT version 2
                p[26] = 0x02; // the field is a callsign
            }
            return p;
        }
    }
}
