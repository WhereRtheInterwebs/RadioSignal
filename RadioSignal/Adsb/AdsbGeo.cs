using System;

namespace RadioSignal.Adsb
{
    /// <summary>Great-circle helpers in nautical miles, on a spherical Earth (accurate to well under 0.5%).</summary>
    public static class AdsbGeo
    {
        /// <summary>Mean Earth radius in nautical miles.</summary>
        public const double EarthRadiusNm = 3440.065;

        private const double D2R = Math.PI / 180;

        /// <summary>Distance between two points, NM.</summary>
        public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
        {
            double dLat = (lat2 - lat1) * D2R, dLon = (lon2 - lon1) * D2R;
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                     + Math.Cos(lat1 * D2R) * Math.Cos(lat2 * D2R) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * EarthRadiusNm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }

        /// <summary>Initial bearing from the first point to the second, degrees true.</summary>
        public static double BearingDeg(double lat1, double lon1, double lat2, double lon2)
        {
            double p1 = lat1 * D2R, p2 = lat2 * D2R, dl = (lon2 - lon1) * D2R;
            double y = Math.Sin(dl) * Math.Cos(p2);
            double x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            return (Math.Atan2(y, x) / D2R + 360) % 360;
        }

        /// <summary>The point <paramref name="distanceNm"/> away on <paramref name="bearingDeg"/>.</summary>
        public static (double Lat, double Lon) Offset(double lat, double lon, double bearingDeg, double distanceNm)
        {
            double d = distanceNm / EarthRadiusNm, b = bearingDeg * D2R, p1 = lat * D2R, l1 = lon * D2R;
            double p2 = Math.Asin(Math.Sin(p1) * Math.Cos(d) + Math.Cos(p1) * Math.Sin(d) * Math.Cos(b));
            double l2 = l1 + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(p1), Math.Cos(d) - Math.Sin(p1) * Math.Sin(p2));
            double outLon = (l2 / D2R + 540) % 360 - 180;
            return (p2 / D2R, outLon);
        }
    }
}
