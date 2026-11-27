using System;
using static RadioSignal.Adsb.ModeSCodes;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Turns demodulated bits into a <see cref="ModeSMessage"/>. It checks the parity, corrects 1–2 bit errors in
    /// DF17/18 (one in DF11), recovers the address of address/parity replies, and decodes the fields.
    /// </summary>
    public static class ModeSDecoder
    {
        /// <summary>Message length in bytes for a downlink format, or 0 for one this decoder does not take.</summary>
        public static int MessageBytes(int df) => df switch
        {
            0 or 4 or 5 or 11 => 7,
            16 or 17 or 18 or 20 or 21 => 14,
            _ => 0,
        };

        /// <summary>
        /// Checks and decodes one message. <paramref name="raw"/> starts at the first data bit and may be longer than
        /// the message. Address/parity replies (DF0/4/5/16/20/21) are only accepted when
        /// <paramref name="isKnownAddress"/> knows the address their parity yields. Without that check, any damaged
        /// DF17 would pass as a reply from some made-up aircraft.
        /// </summary>
        public static ModeSMessage? TryDecode(ReadOnlySpan<byte> raw, int maxCorrectedBits = 2, Func<uint, bool>? isKnownAddress = null)
        {
            if (raw.Length < 7) return null;
            int df = raw[0] >> 3;
            int len = MessageBytes(df);
            if (len == 0 || raw.Length < len) return null;
            var frame = raw[..len];
            uint syndrome = ModeSCrc.Syndrome(frame);

            byte[]? bytes = null;
            int corrected = 0, iid = 0;
            bool fromParity = false;
            switch (df)
            {
                case 17:
                case 18:
                    if (syndrome != 0)
                    {
                        bytes = frame.ToArray();
                        corrected = ModeSCrc.TryCorrect(bytes, syndrome, maxCorrectedBits);
                        if (corrected < 0) return null;
                    }
                    break;
                case 11:
                    if ((syndrome & ~0x7Fu) == 0) iid = (int)syndrome;
                    else
                    {
                        bytes = frame.ToArray();
                        corrected = ModeSCrc.TryCorrect(bytes, syndrome, Math.Min(1, maxCorrectedBits));
                        if (corrected < 0) return null;
                    }
                    break;
                default:
                    if (isKnownAddress is null || !isKnownAddress(syndrome)) return null;
                    fromParity = true;
                    break;
            }

            bytes ??= frame.ToArray();
            uint address = fromParity ? syndrome : (uint)Bits(bytes, 9, 32);
            return Parse(bytes, df, address, fromParity, corrected, iid);
        }

        /// <summary>Decodes a message held as hex (for tests and replays); parity checked the same way.</summary>
        public static ModeSMessage? TryDecodeHex(string hex, int maxCorrectedBits = 2, Func<uint, bool>? isKnownAddress = null)
            => TryDecode(Convert.FromHexString(hex), maxCorrectedBits, isKnownAddress);

        /// <summary>
        /// Rebuilds a message from bytes that were checked and corrected elsewhere (a probe's decoder), keeping the
        /// count of bits that were corrected. The parity is checked again; the address of an address/parity reply is
        /// whatever its parity yields, and the tracker accepts it only for an aircraft it already knows.
        /// </summary>
        public static ModeSMessage? FromCorrected(byte[] bytes, int correctedBits)
        {
            if (bytes.Length < 7) return null;
            int df = bytes[0] >> 3;
            if (MessageBytes(df) != bytes.Length) return null;
            uint syndrome = ModeSCrc.Syndrome(bytes);
            switch (df)
            {
                case 17:
                case 18:
                    if (syndrome != 0) return null;
                    return Parse(bytes, df, (uint)Bits(bytes, 9, 32), false, correctedBits, 0);
                case 11:
                    if ((syndrome & ~0x7Fu) != 0) return null;
                    return Parse(bytes, df, (uint)Bits(bytes, 9, 32), false, correctedBits, (int)syndrome);
                default:
                    return Parse(bytes, df, syndrome, true, 0, 0);
            }
        }

        private static ModeSMessage Parse(byte[] b, int df, uint address, bool fromParity, int corrected, int iid)
        {
            var m = new ModeSMessage { Bytes = b, Df = df, Address = address, AddressFromParity = fromParity, CorrectedBits = corrected, Iid = iid };
            int f6 = (int)Bits(b, 6, 8);
            m.Capability = f6;
            switch (df)
            {
                case 0:
                case 16:
                    m.OnGround = (b[0] & 0x04) != 0;
                    m.AltitudeFt = DecodeAc13((int)Bits(b, 20, 32));
                    break;
                case 4:
                case 20:
                    ApplyFlightStatus(m, f6);
                    m.AltitudeFt = DecodeAc13((int)Bits(b, 20, 32));
                    if (df == 20) ParseCommB(m, b);
                    break;
                case 5:
                case 21:
                    ApplyFlightStatus(m, f6);
                    m.Squawk = DecodeSquawk((int)Bits(b, 20, 32));
                    if (df == 21) ParseCommB(m, b);
                    break;
                case 11:
                    ApplyCapability(m, f6);
                    break;
                case 17:
                    ApplyCapability(m, f6);
                    ParseExtendedSquitter(m, b);
                    break;
                case 18:
                    m.AddressType = f6 switch
                    {
                        0 => AdsbAddressType.Icao,
                        1 => AdsbAddressType.NonIcao,
                        2 or 3 or 5 => AdsbAddressType.TisB,
                        6 => AdsbAddressType.AdsR,
                        _ => AdsbAddressType.Unknown,
                    };
                    // CF3 is coarse TIS-B and CF4/7 are management messages, which use other layouts
                    if (f6 is 0 or 1 or 2 or 5 or 6) ParseExtendedSquitter(m, b);
                    break;
            }
            return m;
        }

        private static void ApplyCapability(ModeSMessage m, int ca)
        {
            if (ca == 4) m.OnGround = true;
            else if (ca == 5) m.OnGround = false;
        }

        private static void ApplyFlightStatus(ModeSMessage m, int fs)
        {
            switch (fs)
            {
                case 0: m.OnGround = false; break;
                case 1: m.OnGround = true; break;
                case 2: m.OnGround = false; m.Alert = true; break;
                case 3: m.OnGround = true; m.Alert = true; break;
                case 4: m.Alert = true; m.Spi = true; break;
                case 5: m.Spi = true; break;
            }
        }

        /// <summary>Comm-B: decodes register 2,0 (aircraft identification), which gives Mode S-only aircraft a callsign.</summary>
        private static void ParseCommB(ModeSMessage m, byte[] b)
        {
            if (b.Length != 14 || Bits(b, 33, 40) != 0x20) return;
            string? id = DecodeCallsign(b, 41);
            if (!string.IsNullOrEmpty(id)) m.Callsign = id;
        }

        private static void ParseExtendedSquitter(ModeSMessage m, byte[] b)
        {
            int tc = (int)Bits(b, 33, 37);
            m.TypeCode = tc;
            switch (tc)
            {
                case >= 1 and <= 4:
                    m.Category = $"{(char)('A' + 4 - tc)}{Bits(b, 38, 40)}";
                    m.Callsign = DecodeCallsign(b, 41);
                    break;

                case >= 5 and <= 8:
                    m.OnGround = true;
                    m.GroundSpeedKt = SurfaceMovement((int)Bits(b, 38, 44));
                    if (Bits(b, 45, 45) == 1) m.TrackDeg = Bits(b, 46, 52) * 360.0 / 128;
                    m.Cpr = new CprFrame(Bits(b, 54, 54) == 1, (int)Bits(b, 55, 71), (int)Bits(b, 72, 88), Surface: true);
                    break;

                case (>= 9 and <= 18) or (>= 20 and <= 22):
                    {
                        int ss = (int)Bits(b, 38, 39);
                        if (ss is 1 or 2) m.Alert = true;
                        if (ss == 3) m.Spi = true;
                        int alt = (int)Bits(b, 41, 52);
                        if (tc >= 20)
                        {
                            // GNSS height above the ellipsoid, in metres
                            if (alt != 0) m.AltitudeFt = (int)Math.Round(alt * 3.28084);
                            m.AltitudeIsGnss = true;
                        }
                        else m.AltitudeFt = DecodeAc12(alt);
                        m.OnGround ??= false;
                        m.Cpr = new CprFrame(Bits(b, 54, 54) == 1, (int)Bits(b, 55, 71), (int)Bits(b, 72, 88), Surface: false);
                        break;
                    }

                case 19:
                    ParseVelocity(m, b);
                    break;

                case 28 when Bits(b, 38, 40) == 1:
                    m.Emergency = (int)Bits(b, 41, 43);
                    m.Squawk = DecodeSquawk((int)Bits(b, 44, 56));
                    if (m.Emergency != 0) m.Alert = true;
                    break;

                case 31:
                    m.AdsbVersion = (int)Bits(b, 73, 75);
                    break;
            }
        }

        private static void ParseVelocity(ModeSMessage m, byte[] b)
        {
            int st = (int)Bits(b, 38, 40);
            int scale = st is 2 or 4 ? 4 : 1; // the supersonic subtypes count in 4 kt steps
            if (st is 1 or 2)
            {
                int vEw = (int)Bits(b, 47, 56), vNs = (int)Bits(b, 58, 67);
                if (vEw != 0 && vNs != 0)
                {
                    double vx = (vEw - 1) * scale * (Bits(b, 46, 46) == 1 ? -1 : 1); // 1 = flying west
                    double vy = (vNs - 1) * scale * (Bits(b, 57, 57) == 1 ? -1 : 1); // 1 = flying south
                    m.GroundSpeedKt = Math.Sqrt(vx * vx + vy * vy);
                    double trk = Math.Atan2(vx, vy) * 180 / Math.PI;
                    m.TrackDeg = trk < 0 ? trk + 360 : trk;
                }
            }
            else if (st is 3 or 4)
            {
                if (Bits(b, 46, 46) == 1) m.HeadingDeg = Bits(b, 47, 56) * 360.0 / 1024;
                int asp = (int)Bits(b, 58, 67);
                if (asp != 0)
                {
                    m.AirspeedKt = (asp - 1) * scale;
                    m.AirspeedIsTrue = Bits(b, 57, 57) == 1;
                }
            }
            else return;

            int vr = (int)Bits(b, 70, 78);
            if (vr != 0) m.VerticalRateFpm = (vr - 1) * 64 * (Bits(b, 69, 69) == 1 ? -1 : 1);
        }

        /// <summary>Surface movement code to ground speed in knots (null: no information or reserved).</summary>
        private static double? SurfaceMovement(int mov) => mov switch
        {
            1 => 0,
            >= 2 and <= 8 => 0.125 + (mov - 2) * 0.125,
            >= 9 and <= 12 => 1 + (mov - 9) * 0.25,
            >= 13 and <= 38 => 2 + (mov - 13) * 0.5,
            >= 39 and <= 93 => 15 + (mov - 39),
            >= 94 and <= 108 => 70 + (mov - 94) * 2,
            >= 109 and <= 123 => 100 + (mov - 109) * 5,
            124 => 175,
            _ => null,
        };
    }
}
