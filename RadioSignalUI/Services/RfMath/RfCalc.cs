using System.Globalization;

namespace RadioSignalUI.Services.RfMath;

/// <summary>An ITU radio band designation, e.g. VHF: 30–300 MHz.</summary>
public sealed record ItuBand(string Abbreviation, string Name, double LowHz, double HighHz);

/// <summary>An everyday object of known size, used to show how big a wave is.</summary>
public sealed record ScaleReference(string Key, string Name, string Plural, double SizeMeters, string SizeNote);

/// <summary>
/// The RF arithmetic behind the RF Calculator, the 3D wave view and the frequency card. Everything is in SI units
/// (Hz, metres, seconds, watts, dB); formatting for people is in <see cref="RfFormat"/>.
/// </summary>
public static class RfCalc
{
    /// <summary>Speed of light in a vacuum, m/s (exact by definition).</summary>
    public const double SpeedOfLight = 299_792_458.0;

    /// <summary>The usual shortening for a thin wire antenna: the end effect makes it resonate about 5% short.</summary>
    public const double DefaultWireFactor = 0.95;

    /// <summary>Velocity factor of solid polyethylene coax (RG-58, RG-213 and similar).</summary>
    public const double DefaultCoaxVelocityFactor = 0.66;

    public const double EarthRadiusMeters = 6_371_000.0;

    /// <summary>Effective Earth radius factor for normal atmospheric refraction (the "4/3 Earth").</summary>
    public const double StandardRefractionK = 4.0 / 3.0;

    public const double HackRfLowHz = 1e6, HackRfHighHz = 6e9;
    public const double RtlSdrLowHz = 24e6, RtlSdrHighHz = 1.766e9;

    // ---- The wave itself ----

    public static double Wavelength(double hz) => SpeedOfLight / hz;

    public static double Period(double hz) => 1.0 / hz;

    public static double FrequencyFromWavelength(double meters) => SpeedOfLight / meters;

    /// <summary>
    /// Physical length of an antenna element that is <paramref name="fractionOfWavelength"/> of a wave long,
    /// shortened by <paramref name="factor"/> (wire end effect or a velocity factor; 1 = free-space length).
    /// </summary>
    public static double AntennaLength(double hz, double fractionOfWavelength, double factor = 1.0) =>
        Wavelength(hz) * fractionOfWavelength * factor;

    public static ItuBand? BandOf(double hz) =>
        ItuBands.FirstOrDefault(b => hz >= b.LowHz && hz < b.HighHz);

    /// <summary>ITU bands 1–12 (ELF to THF): each is one decade, 3·10ⁿ to 3·10ⁿ⁺¹ Hz.</summary>
    public static IReadOnlyList<ItuBand> ItuBands { get; } =
    [
        new("ELF", "Extremely low frequency", 3, 30),
        new("SLF", "Super low frequency", 30, 300),
        new("ULF", "Ultra low frequency", 300, 3e3),
        new("VLF", "Very low frequency", 3e3, 30e3),
        new("LF", "Low frequency", 30e3, 300e3),
        new("MF", "Medium frequency", 300e3, 3e6),
        new("HF", "High frequency", 3e6, 30e6),
        new("VHF", "Very high frequency", 30e6, 300e6),
        new("UHF", "Ultra high frequency", 300e6, 3e9),
        new("SHF", "Super high frequency", 3e9, 30e9),
        new("EHF", "Extremely high frequency", 30e9, 300e9),
        new("THF", "Tremendously high frequency", 300e9, 3e12),
    ];

    public static bool HackRfCovers(double hz) => hz >= HackRfLowHz && hz <= HackRfHighHz;

    public static bool RtlSdrCovers(double hz) => hz >= RtlSdrLowHz && hz <= RtlSdrHighHz;

    // ---- Scale ----

    public static IReadOnlyList<ScaleReference> ScaleReferences { get; } =
    [
        new("coin", "US quarter", "US quarters", 0.02426, "24.26 mm across"),
        new("card", "credit card", "credit cards", 0.0856, "85.6 mm long"),
        new("banana", "banana", "bananas", 0.18, "about 18 cm long"),
        new("person", "person", "people", 1.75, "1.75 m tall"),
        new("bus", "school bus", "school buses", 12.0, "about 12 m long"),
        new("field", "football field", "football fields", 109.7, "109.7 m including end zones"),
    ];

    /// <summary>The reference object closest in size to the wavelength (on a log scale), so the comparison reads well.</summary>
    public static ScaleReference ScaleReferenceFor(double wavelengthMeters) =>
        ScaleReferences.MinBy(r => Math.Abs(Math.Log(wavelengthMeters / r.SizeMeters)))!;

    public static ScaleReference? ScaleReferenceByKey(string? key) =>
        ScaleReferences.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));

    // ---- Propagation ----

    /// <summary>Free-space path loss in dB between isotropic antennas: 20·log₁₀(4πdf/c).</summary>
    public static double FreeSpacePathLossDb(double distanceMeters, double hz) =>
        20 * Math.Log10(4 * Math.PI * distanceMeters * hz / SpeedOfLight);

    /// <summary>Radius of the nth Fresnel zone at a point d1 from one end and d2 from the other.</summary>
    public static double FresnelRadius(double hz, double d1Meters, double d2Meters, int zone = 1) =>
        Math.Sqrt(zone * Wavelength(hz) * d1Meters * d2Meters / (d1Meters + d2Meters));

    /// <summary>Distance to the radio horizon from an antenna at this height, with normal refraction (k = 4/3).</summary>
    public static double RadioHorizon(double heightMeters, double k = StandardRefractionK) =>
        heightMeters <= 0 ? 0 : Math.Sqrt(2 * k * EarthRadiusMeters * heightMeters);

    /// <summary>The longest line-of-sight path between two antennas: the sum of their radio horizons.</summary>
    public static double LineOfSightRange(double h1Meters, double h2Meters, double k = StandardRefractionK) =>
        RadioHorizon(h1Meters, k) + RadioHorizon(h2Meters, k);

    /// <summary>
    /// How far the Earth's curve rises above the straight chord between the two ends of a path, at a point
    /// d1 from one end and d2 from the other: d1·d2 / (2kR).
    /// </summary>
    public static double EarthBulge(double d1Meters, double d2Meters, double k = StandardRefractionK) =>
        d1Meters * d2Meters / (2 * k * EarthRadiusMeters);

    /// <summary>Height of the straight line between antennas at h1 and h2 (above their own ground), x along a path of this length.</summary>
    public static double LineOfSightHeight(double h1Meters, double h2Meters, double distanceMeters, double xMeters) =>
        h1Meters + (h2Meters - h1Meters) * xMeters / distanceMeters;

    /// <summary>
    /// Clearance at x along the path as a fraction of the first Fresnel zone's radius there: the gap between the
    /// line of sight and the top of whatever is below it (Earth bulge plus an obstacle of this height).
    /// 1 or more keeps the whole first zone clear, 0.6 is the usual target, 0 grazes the line, below 0 blocks it.
    /// </summary>
    public static double FresnelClearance(double hz, double distanceMeters, double h1Meters, double h2Meters,
        double xMeters, double obstacleHeightMeters = 0, double k = StandardRefractionK)
    {
        var gap = LineOfSightHeight(h1Meters, h2Meters, distanceMeters, xMeters)
                  - EarthBulge(xMeters, distanceMeters - xMeters, k) - obstacleHeightMeters;
        return gap / FresnelRadius(hz, xMeters, distanceMeters - xMeters);
    }

    /// <summary>Received power in dBm over a free-space path.</summary>
    public static double ReceivedPowerDbm(double txDbm, double txGainDbi, double rxGainDbi, double lossesDb, double distanceMeters, double hz) =>
        txDbm + txGainDbi + rxGainDbi - lossesDb - FreeSpacePathLossDb(distanceMeters, hz);

    /// <summary>Distance at which free-space path loss reaches <paramref name="pathLossDb"/>.</summary>
    public static double DistanceForPathLoss(double pathLossDb, double hz) =>
        Math.Pow(10, pathLossDb / 20) * SpeedOfLight / (4 * Math.PI * hz);

    // ---- Power ----

    public static double DbmToWatts(double dbm) => Math.Pow(10, (dbm - 30) / 10);

    public static double WattsToDbm(double watts) => 10 * Math.Log10(watts) + 30;

    /// <summary>RMS voltage of a sine carrying this power into this resistance.</summary>
    public static double WattsToVrms(double watts, double ohms = 50) => Math.Sqrt(watts * ohms);

    public static double VrmsToWatts(double vrms, double ohms = 50) => vrms * vrms / ohms;

    public static double VrmsToVpp(double vrms) => vrms * 2 * Math.Sqrt(2);

    // ---- SDR ----

    /// <summary>Width of one FFT bin.</summary>
    public static double FftBinWidth(double sampleRate, int fftSize) => sampleRate / fftSize;

    /// <summary>How far a radio wave travels during one sample.</summary>
    public static double DistancePerSample(double sampleRate) => SpeedOfLight / sampleRate;

    // ---- Parsing ----

    /// <summary>
    /// Reads a frequency typed by a person: "915", "915 MHz", "2.4G", "433.92m", "7100 kHz", "1e9 Hz".
    /// A bare number is in <paramref name="defaultMultiplier"/> (MHz unless said otherwise). Case is ignored,
    /// so "m" means mega here, never milli.
    /// </summary>
    public static bool TryParseFrequency(string? text, out double hz, double defaultMultiplier = 1e6)
    {
        hz = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var s = text.Trim().Replace(",", "").Replace("_", "").ToLowerInvariant();
        if (s.EndsWith("hz"))
            s = s[..^2].TrimEnd();
        double multiplier = defaultMultiplier;
        if (s.Length > 0 && char.IsLetter(s[^1]))
        {
            multiplier = s[^1] switch
            {
                'k' => 1e3,
                'm' => 1e6,
                'g' => 1e9,
                't' => 1e12,
                _ => double.NaN,
            };
            if (double.IsNaN(multiplier))
                return false;
            s = s[..^1].TrimEnd();
            // "Hz" was stripped above, so a letter left behind like "915 k" is the unit, and "915 hz" is plain hertz
        }
        else if (text.Trim().EndsWith("hz", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1;
        }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value <= 0)
            return false;
        hz = value * multiplier;
        return true;
    }
}

/// <summary>Turns RfCalc's SI numbers into short readable strings.</summary>
public static class RfFormat
{
    private const double MetersPerFoot = 0.3048;
    private const double MetersPerMile = 1609.344;

    public static string Frequency(double hz)
    {
        var (value, unit) = hz switch
        {
            >= 1e12 => (hz / 1e12, "THz"),
            >= 1e9 => (hz / 1e9, "GHz"),
            >= 1e6 => (hz / 1e6, "MHz"),
            >= 1e3 => (hz / 1e3, "kHz"),
            _ => (hz, "Hz"),
        };
        return $"{Trim(value, 6)} {unit}";
    }

    /// <summary>A length in the most readable unit: mm/cm/m/km, or in/ft/mi when <paramref name="imperial"/>.</summary>
    public static string Length(double meters, bool imperial = false)
    {
        if (!double.IsFinite(meters))
            return "—";
        if (imperial)
        {
            double feet = meters / MetersPerFoot;
            if (meters >= MetersPerMile)
                return $"{Sig(meters / MetersPerMile)} mi";
            if (feet >= 10)
                return $"{Sig(feet)} ft";
            if (feet >= 1)
            {
                int whole = (int)Math.Floor(feet);
                double inches = (feet - whole) * 12;
                if (inches >= 11.95) { whole++; inches = 0; }
                return $"{whole} ft {inches.ToString("0.0", CultureInfo.InvariantCulture)} in";
            }
            return $"{Sig(feet * 12)} in";
        }
        return meters switch
        {
            >= 1000 => $"{Sig(meters / 1000)} km",
            >= 1 => $"{Sig(meters)} m",
            >= 0.01 => $"{Sig(meters * 100)} cm",
            >= 0.001 => $"{Sig(meters * 1000)} mm",
            _ => $"{Sig(meters * 1e6)} µm",
        };
    }

    public static string Time(double seconds) => seconds switch
    {
        >= 1 => $"{Sig(seconds)} s",
        >= 1e-3 => $"{Sig(seconds * 1e3)} ms",
        >= 1e-6 => $"{Sig(seconds * 1e6)} µs",
        >= 1e-9 => $"{Sig(seconds * 1e9)} ns",
        _ => $"{Sig(seconds * 1e12)} ps",
    };

    public static string Power(double watts) => watts switch
    {
        >= 1e3 => $"{Sig(watts / 1e3)} kW",
        >= 1 => $"{Sig(watts)} W",
        >= 1e-3 => $"{Sig(watts * 1e3)} mW",
        >= 1e-6 => $"{Sig(watts * 1e6)} µW",
        >= 1e-9 => $"{Sig(watts * 1e9)} nW",
        >= 1e-12 => $"{Sig(watts * 1e12)} pW",
        _ => $"{Sig(watts * 1e15)} fW",
    };

    public static string Voltage(double volts) => volts switch
    {
        >= 1 => $"{Sig(volts)} V",
        >= 1e-3 => $"{Sig(volts * 1e3)} mV",
        >= 1e-6 => $"{Sig(volts * 1e6)} µV",
        _ => $"{Sig(volts * 1e9)} nV",
    };

    public static string Db(double db, string unit = "dB") => $"{db.ToString("0.0", CultureInfo.InvariantCulture)} {unit}";

    /// <summary>"1.8 bananas", "1 person", "0.42 school buses".</summary>
    public static string HowMany(double count, ScaleReference reference)
    {
        string n = Sig(count);
        return n == "1" ? $"1 {reference.Name}" : $"{n} {reference.Plural}";
    }

    /// <summary>A big ratio in words, e.g. 9.15e8 → "915 million".</summary>
    public static string Ratio(double ratio) => ratio switch
    {
        >= 1e12 => $"{Sig(ratio / 1e12)} trillion",
        >= 1e9 => $"{Sig(ratio / 1e9)} billion",
        >= 1e6 => $"{Sig(ratio / 1e6)} million",
        >= 1e3 => $"{Sig(ratio / 1e3)} thousand",
        _ => Sig(ratio),
    };

    /// <summary>Three significant figures, without trailing zeros.</summary>
    public static string Sig(double value)
    {
        if (value == 0 || !double.IsFinite(value))
            return value == 0 ? "0" : "—";
        int digits = Math.Clamp(2 - (int)Math.Floor(Math.Log10(Math.Abs(value))), 0, 15);
        return Math.Round(value, digits).ToString("0.###############", CultureInfo.InvariantCulture);
    }

    private static string Trim(double value, int decimals) =>
        Math.Round(value, decimals).ToString("0.######", CultureInfo.InvariantCulture);
}
