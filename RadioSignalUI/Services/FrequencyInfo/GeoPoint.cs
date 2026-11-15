using System.Globalization;

namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>A place on the Earth in decimal degrees (north and east positive).</summary>
public readonly record struct GeoPoint(double Latitude, double Longitude)
{
    private const double EarthRadiusKm = 6371.0;

    public bool IsValid => Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180
        && !double.IsNaN(Latitude) && !double.IsNaN(Longitude);

    /// <summary>Great-circle distance to <paramref name="other"/>, in kilometres.</summary>
    public double DistanceKm(GeoPoint other)
    {
        double dLat = Rad(other.Latitude - Latitude), dLon = Rad(other.Longitude - Longitude);
        double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(Rad(Latitude)) * Math.Cos(Rad(other.Latitude)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusKm * Math.Asin(Math.Min(1.0, Math.Sqrt(h)));
    }

    /// <summary>Initial bearing to <paramref name="other"/>, degrees clockwise from true north (0–360).</summary>
    public double BearingTo(GeoPoint other)
    {
        double y = Math.Sin(Rad(other.Longitude - Longitude)) * Math.Cos(Rad(other.Latitude));
        double x = Math.Cos(Rad(Latitude)) * Math.Sin(Rad(other.Latitude))
            - Math.Sin(Rad(Latitude)) * Math.Cos(Rad(other.Latitude)) * Math.Cos(Rad(other.Longitude - Longitude));
        return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
    }

    /// <summary>
    /// The latitude and longitude spans of a box that holds every point within <paramref name="radiusKm"/>, for a
    /// cheap prefilter before the exact distance.
    /// </summary>
    public (double MinLat, double MaxLat, double MinLon, double MaxLon) BoundingBox(double radiusKm)
    {
        double dLat = radiusKm / 111.0;
        double cos = Math.Max(0.01, Math.Cos(Rad(Latitude)));
        double dLon = Math.Min(180, radiusKm / (111.0 * cos));
        return (Latitude - dLat, Latitude + dLat, Longitude - dLon, Longitude + dLon);
    }

    /// <summary>Sixteen-point compass name for a bearing, e.g. 225 → "SW".</summary>
    public static string Compass(double bearingDeg)
    {
        string[] points = ["N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"];
        return points[(int)Math.Round(((bearingDeg % 360) + 360) % 360 / 22.5) % 16];
    }

    /// <summary>
    /// Degrees, minutes, seconds and a hemisphere letter as the FCC writes them ("40","42","46.8","N"). Null when the
    /// degrees are missing.
    /// </summary>
    public static double? FromDms(string degrees, string minutes, string seconds, string hemisphere)
    {
        if (!TryNumber(degrees, out double d))
            return null;
        TryNumber(minutes, out double m);
        TryNumber(seconds, out double s);
        double value = Math.Abs(d) + m / 60 + s / 3600;
        return hemisphere.Trim() is "S" or "W" ? -value : value;
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Latitude:F5}, {Longitude:F5}");

    internal static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static double Rad(double degrees) => degrees * Math.PI / 180;
}
