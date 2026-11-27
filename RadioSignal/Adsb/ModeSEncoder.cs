using System;
using static RadioSignal.Adsb.ModeSCodes;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Builds Mode S messages the way a transponder would, parity included. The simulator uses it to put traffic on
    /// the air in Sim mode, and the tests use it as ground truth.
    /// </summary>
    public static class ModeSEncoder
    {
        private static byte[] Header(int bytes, int df, int field6, uint address)
        {
            var m = new byte[bytes];
            SetBits(m, 1, 5, df);
            SetBits(m, 6, 8, field6);
            SetBits(m, 9, 32, address);
            return m;
        }

        /// <summary>Fills the last 24 bits with the CRC XOR <paramref name="overlay"/> (the address, or a DF11 interrogator code).</summary>
        public static byte[] Seal(byte[] m, uint overlay = 0)
        {
            uint crc = ModeSCrc.Compute(m.AsSpan(0, m.Length - 3)) ^ (overlay & 0xFFFFFF);
            m[^3] = (byte)(crc >> 16);
            m[^2] = (byte)(crc >> 8);
            m[^1] = (byte)crc;
            return m;
        }

        /// <summary>DF17 identification (type codes 1–4) with the emitter category, e.g. "A3".</summary>
        public static byte[] Identification(uint icao, string callsign, string category = "A3")
        {
            var m = Header(14, 17, 5, icao);
            int tc = 4 - (char.ToUpperInvariant(category[0]) - 'A');
            SetBits(m, 33, 37, Math.Clamp(tc, 1, 4));
            SetBits(m, 38, 40, category.Length > 1 ? category[1] - '0' : 0);
            string cs = callsign.PadRight(8)[..8];
            for (int k = 0; k < 8; k++) SetBits(m, 41 + 6 * k, 46 + 6 * k, EncodeChar(cs[k]));
            return Seal(m);
        }

        /// <summary>DF17 airborne position (type code 11 by default) with a 25 ft barometric altitude.</summary>
        public static byte[] AirbornePosition(uint icao, double lat, double lon, int altitudeFt, bool odd, int typeCode = 11)
        {
            var m = Header(14, 17, 5, icao);
            var f = Cpr.Encode(lat, lon, odd);
            SetBits(m, 33, 37, typeCode);
            SetBits(m, 41, 52, EncodeAc12(altitudeFt));
            SetBits(m, 54, 54, odd ? 1 : 0);
            SetBits(m, 55, 71, f.Lat);
            SetBits(m, 72, 88, f.Lon);
            return Seal(m);
        }

        /// <summary>DF17 surface position (type code 7, no movement or track information).</summary>
        public static byte[] SurfacePosition(uint icao, double lat, double lon, bool odd)
        {
            var m = Header(14, 17, 4, icao);
            var f = Cpr.Encode(lat, lon, odd, surface: true);
            SetBits(m, 33, 37, 7);
            SetBits(m, 54, 54, odd ? 1 : 0);
            SetBits(m, 55, 71, f.Lat);
            SetBits(m, 72, 88, f.Lon);
            return Seal(m);
        }

        /// <summary>DF17 airborne velocity, subtype 1 (ground speed).</summary>
        public static byte[] Velocity(uint icao, double groundSpeedKt, double trackDeg, int verticalRateFpm)
        {
            var m = Header(14, 17, 5, icao);
            double rad = trackDeg * Math.PI / 180;
            double vx = groundSpeedKt * Math.Sin(rad), vy = groundSpeedKt * Math.Cos(rad);
            SetBits(m, 33, 37, 19);
            SetBits(m, 38, 40, 1);
            SetBits(m, 46, 46, vx < 0 ? 1 : 0);
            SetBits(m, 47, 56, Math.Min((int)Math.Round(Math.Abs(vx)) + 1, 1023));
            SetBits(m, 57, 57, vy < 0 ? 1 : 0);
            SetBits(m, 58, 67, Math.Min((int)Math.Round(Math.Abs(vy)) + 1, 1023));
            SetBits(m, 69, 69, verticalRateFpm < 0 ? 1 : 0);
            SetBits(m, 70, 78, Math.Min((int)Math.Round(Math.Abs(verticalRateFpm) / 64.0) + 1, 511));
            return Seal(m);
        }

        /// <summary>DF17 emergency/priority status (type code 28 subtype 1) with the squawk.</summary>
        public static byte[] EmergencyStatus(uint icao, int emergency, int squawk)
        {
            var m = Header(14, 17, 5, icao);
            SetBits(m, 33, 37, 28);
            SetBits(m, 38, 40, 1);
            SetBits(m, 41, 43, emergency);
            SetBits(m, 44, 56, EncodeSquawk(squawk));
            return Seal(m);
        }

        /// <summary>DF11 all-call reply (an acquisition squitter when <paramref name="iid"/> is 0).</summary>
        public static byte[] AllCall(uint icao, int capability = 5, int iid = 0)
            => Seal(Header(7, 11, capability, icao), (uint)iid);

        /// <summary>DF4 altitude reply. The parity is overlaid with the address, as an interrogated reply is.</summary>
        public static byte[] AltitudeReply(uint icao, int altitudeFt, int flightStatus = 0)
        {
            var m = new byte[7];
            SetBits(m, 1, 5, 4);
            SetBits(m, 6, 8, flightStatus);
            SetBits(m, 20, 32, EncodeAc13(altitudeFt));
            return Seal(m, icao);
        }

        /// <summary>DF5 identity reply (squawk).</summary>
        public static byte[] IdentityReply(uint icao, int squawk, int flightStatus = 0)
        {
            var m = new byte[7];
            SetBits(m, 1, 5, 5);
            SetBits(m, 6, 8, flightStatus);
            SetBits(m, 20, 32, EncodeSquawk(squawk));
            return Seal(m, icao);
        }

        /// <summary>DF20 Comm-B altitude reply carrying register 2,0 (the callsign).</summary>
        public static byte[] CommBIdentification(uint icao, int altitudeFt, string callsign)
        {
            var m = new byte[14];
            SetBits(m, 1, 5, 20);
            SetBits(m, 20, 32, EncodeAc13(altitudeFt));
            SetBits(m, 33, 40, 0x20);
            string cs = callsign.PadRight(8)[..8];
            for (int k = 0; k < 8; k++) SetBits(m, 41 + 6 * k, 46 + 6 * k, EncodeChar(cs[k]));
            return Seal(m, icao);
        }
    }
}
