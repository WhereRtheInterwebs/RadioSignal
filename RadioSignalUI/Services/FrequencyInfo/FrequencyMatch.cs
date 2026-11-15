namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>Where a piece of frequency information came from.</summary>
public enum FrequencySource
{
    /// <summary>The built-in US band plan: allocations and well-known channels. Always available, offline.</summary>
    BandPlan,

    /// <summary>A licence in the FCC Universal Licensing System, from a downloaded weekly file.</summary>
    Licence,

    /// <summary>An AM, FM or TV station from the FCC's broadcast query, cached on disk per location.</summary>
    Broadcast,

    /// <summary>A US aviation frequency (tower, approach, ATIS, centre, weather, navaid) from the FAA's NASR data.</summary>
    Aviation,
}

/// <summary>A question: what is on this frequency, here?</summary>
/// <param name="FrequencyHz">Centre of the signal.</param>
/// <param name="BandwidthHz">Its width; matches are taken within half of it (with a small floor).</param>
/// <param name="Location">Where it is heard. Without one, only the band plan answers.</param>
/// <param name="CallSignHint">A call sign the signal itself gave (RDS on FM), which wins over distance.</param>
public sealed record FrequencyQuery(long FrequencyHz, double BandwidthHz = 12_500, GeoPoint? Location = null, string? CallSignHint = null)
{
    public double FrequencyMHz => FrequencyHz / 1e6;

    public static FrequencyQuery FromMHz(double mhz, double bandwidthKHz = 12.5, GeoPoint? location = null, string? callSignHint = null) =>
        new((long)Math.Round(mhz * 1e6), bandwidthKHz * 1000, location, callSignHint);
}

/// <summary>One candidate answer: a band, a named channel, a licence or a broadcast station.</summary>
public sealed record FrequencyMatch
{
    public required FrequencySource Source { get; init; }

    /// <summary>Short headline, e.g. "Marine ch 16" or "KEJ238".</summary>
    public required string Title { get; init; }

    /// <summary>One line of detail, e.g. "Distress, safety and calling" or the licensee's name.</summary>
    public string Detail { get; init; } = "";

    /// <summary>The frequency the record is for, when it is a single frequency.</summary>
    public long? FrequencyHz { get; init; }

    public string? CallSign { get; init; }
    public string? Licensee { get; init; }
    public string? Service { get; init; }
    public string? Place { get; init; }
    public GeoPoint? Site { get; init; }
    public double? DistanceKm { get; init; }
    public double? BearingDeg { get; init; }

    /// <summary>Transmitter output or effective radiated power, watts, as filed.</summary>
    public double? PowerWatts { get; init; }

    /// <summary>ITU emission designators as filed, e.g. "11K2F3E".</summary>
    public string? Emission { get; init; }

    /// <summary>Band-plan entries only: nobody is licensed individually here (ISM, FRS, CB, Part 15).</summary>
    public bool Unlicensed { get; init; }

    /// <summary>Band-plan entries only: federal users, assigned by the NTIA and absent from FCC data.</summary>
    public bool Federal { get; init; }

    /// <summary>The RDS call sign matched this station.</summary>
    public bool CallSignMatched { get; init; }

    /// <summary>"12 km SW", or null without a distance.</summary>
    public string? Where => DistanceKm is double km && BearingDeg is double brg
        ? $"{(km < 10 ? km.ToString("F1") : km.ToString("F0"))} km {GeoPoint.Compass(brg)}"
        : null;
}

/// <summary>Everything known about one frequency: the band plan, then candidates ranked best first.</summary>
public sealed record FrequencyAnswer(FrequencyQuery Query, IReadOnlyList<FrequencyMatch> Plan, IReadOnlyList<FrequencyMatch> Candidates)
{
    /// <summary>The named channel if there is one, else the narrowest band.</summary>
    public FrequencyMatch? PlanEntry => Plan.FirstOrDefault();

    public FrequencyMatch? Best => Candidates.FirstOrDefault();

    /// <summary>A short line for a station row: the best candidate if any, else the band plan.</summary>
    public string Summary
    {
        get
        {
            if (Best is { } best)
            {
                string who = best.Licensee is { Length: > 0 } l && !string.Equals(l, best.Title, StringComparison.OrdinalIgnoreCase)
                    ? $"{best.Title} · {Shorten(l, 34)}" : best.Title;
                return best.Where is { } where ? $"{who} · {where}" : who;
            }
            return PlanEntry is { } plan ? (plan.Detail.Length > 0 ? $"{plan.Title} · {plan.Detail}" : plan.Title) : "";
        }
    }

    internal static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
