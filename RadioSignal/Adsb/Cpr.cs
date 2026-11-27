using System;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Compact Position Reporting. A position is sent as 17-bit fractions of a latitude zone and a longitude zone.
    /// The even and odd formats use 60 and 59 latitude zones. An even/odd pair received close together resolves
    /// globally. One frame resolves locally against a reference within half a zone: about 180 NM airborne, or 45 NM
    /// on the surface, where zones are a quarter the size.
    /// </summary>
    public static class Cpr
    {
        /// <summary>2^17: the encoded fraction's full scale.</summary>
        public const double Scale = 131072.0;

        private static double Mod(double a, double b) => a - b * Math.Floor(a / b);

        /// <summary>How many longitude zones there are at a latitude (1..59).</summary>
        public static int NL(double lat)
        {
            lat = Math.Abs(lat);
            if (lat < 1e-9) return 59;
            if (lat > 87) return 1;
            if (lat == 87) return 2;
            double a = 1 - Math.Cos(Math.PI / 30);
            double c = Math.Cos(Math.PI / 180 * lat);
            return (int)Math.Floor(2 * Math.PI / Math.Acos(1 - a / (c * c)));
        }

        /// <summary>
        /// Resolves an airborne even/odd pair. The newer frame's format sets which latitude is reported. Fails if the
        /// two fall in different longitude-zone bands, which happens when the aircraft crossed a band edge between
        /// them.
        /// </summary>
        public static bool TryGlobalAirborne(CprFrame even, CprFrame odd, bool oddIsNewest, out double lat, out double lon)
        {
            lat = lon = 0;
            double yE = even.Lat / Scale, yO = odd.Lat / Scale, xE = even.Lon / Scale, xO = odd.Lon / Scale;
            double j = Math.Floor(59 * yE - 60 * yO + 0.5);
            double rlatE = 360.0 / 60 * (Mod(j, 60) + yE);
            double rlatO = 360.0 / 59 * (Mod(j, 59) + yO);
            if (rlatE >= 270) rlatE -= 360;
            if (rlatO >= 270) rlatO -= 360;
            if (rlatE is < -90 or > 90 || rlatO is < -90 or > 90) return false;
            if (NL(rlatE) != NL(rlatO)) return false;

            lat = oddIsNewest ? rlatO : rlatE;
            int nl = NL(lat);
            int ni = Math.Max(nl - (oddIsNewest ? 1 : 0), 1);
            double m = Math.Floor(xE * (nl - 1) - xO * nl + 0.5);
            lon = 360.0 / ni * (Mod(m, ni) + (oddIsNewest ? xO : xE));
            if (lon >= 180) lon -= 360;
            return true;
        }

        /// <summary>
        /// Resolves one frame against a reference position. Both an airborne and a surface frame can be resolved this
        /// way. The answer is unambiguous only while the aircraft is within half a zone of the reference.
        /// </summary>
        public static void Local(CprFrame f, double refLat, double refLon, out double lat, out double lon)
        {
            double zone = f.Surface ? 90 : 360;
            int i = f.Odd ? 1 : 0;
            double yz = f.Lat / Scale, xz = f.Lon / Scale;
            double dLat = zone / (60 - i);
            double j = Math.Floor(refLat / dLat) + Math.Floor(0.5 + Mod(refLat, dLat) / dLat - yz);
            lat = dLat * (j + yz);
            double dLon = zone / Math.Max(NL(lat) - i, 1);
            double m = Math.Floor(refLon / dLon) + Math.Floor(0.5 + Mod(refLon, dLon) / dLon - xz);
            lon = dLon * (m + xz);
            lon = Mod(lon + 180, 360) - 180;
        }

        /// <summary>Encodes a position (the transmitter's side, for the simulator and tests).</summary>
        public static CprFrame Encode(double lat, double lon, bool odd, bool surface = false)
        {
            double zone = surface ? 90 : 360;
            int i = odd ? 1 : 0;
            double dLat = zone / (60 - i);
            double yz = Math.Floor(Scale * Mod(lat, dLat) / dLat + 0.5);
            double rlat = dLat * (yz / Scale + Math.Floor(lat / dLat));
            int nl = NL(rlat) - i;
            double dLon = nl > 0 ? zone / nl : zone;
            double xz = Math.Floor(Scale * Mod(lon, dLon) / dLon + 0.5);
            return new CprFrame(odd, (int)yz & 0x1FFFF, (int)xz & 0x1FFFF, surface);
        }
    }
}
