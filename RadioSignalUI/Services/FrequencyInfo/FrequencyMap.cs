namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>One frequency at a map site.</summary>
/// <param name="MHz">The frequency.</param>
/// <param name="BwKHz">The signal width the Frequency Directory card should assume for it.</param>
/// <param name="Label">What it is there: "Kennedy Tower", "WQZ244 · Industrial/Business, Mobile", "WCBS-FM".</param>
public sealed record MapFrequency(double MHz, double BwKHz, string Label, string? Call);

/// <summary>A place on the map with everything known to transmit there, from one source.</summary>
public sealed record MapSite(
    string Kind,
    double Lat,
    double Lon,
    string Name,
    string Sub,
    string Place,
    double Km,
    string Dir,
    double? PowerW,
    int Count,
    IReadOnlyList<MapFrequency> Freqs,
    IReadOnlyList<double>? AllMHz);

/// <summary>Everything the map shows: the location, the search radii and the sites.</summary>
public sealed record MapData(
    double Lat,
    double Lon,
    double AviationKm,
    double LicenceKm,
    double BroadcastKm,
    IReadOnlyList<MapSite> Sites,
    IReadOnlyList<string> Notes);

/// <summary>
/// Gathers every site with coordinates from the offline data around the saved location: FAA aviation sites, ULS
/// licence sites and the cached AM/FM/TV lists. Transmitters at the same spot (an airport, a tower) become one site.
/// Nothing is fetched: broadcast lists not cached yet are simply missing, and the notes say so.
/// </summary>
public static class FrequencyMap
{
    /// <summary>At most this many frequencies are listed per site (the count says how many there are).</summary>
    public const int FrequenciesPerSite = 40;

    public static async Task<MapData?> BuildAsync(FrequencyInfoService info, CancellationToken cancel = default)
    {
        var s = info.Settings;
        if (s.Home is not GeoPoint here)
            return null;
        var sites = new List<MapSite>();
        var notes = new List<string>();

        // Aviation: an airport's tower, ground and ATIS share its reference point
        if (info.Faa.LoadedCycle == null)
            notes.Add("FAA data not downloaded");
        foreach (var g in info.Faa.Within(here, s.AviationRadiusKm).GroupBy(r => Spot(r.Site, 4)))
        {
            var rows = g.ToList();
            var site = rows[0].Site;
            string name = rows.GroupBy(r => r.FacilityName).OrderByDescending(x => x.Count()).First().Key;
            var freqs = rows
                .GroupBy(r => (r.FrequencyHz, r.Title))
                .Select(x => x.First())
                .OrderBy(r => r.FrequencyHz)
                .Select(r => new MapFrequency(r.FrequencyHz / 1e6, r.FrequencyHz < 2_000_000 ? 1 : 8.33, r.Title, null))
                .ToList();
            sites.Add(Site("aviation", here, site, name, rows[0].Use, rows[0].Place, null, freqs));
        }

        // Licences: every frequency filed at one location
        var uls = info.Uls.Within(here, s.ImportRadiusKm);
        if (info.Uls.Files().Count == 0)
            notes.Add("no FCC licence files");
        foreach (var g in uls.GroupBy(m => Spot(m.Site!.Value, 4)))
        {
            var rows = g.ToList();
            var site = rows[0].Site!.Value;
            string name = rows.GroupBy(r => r.Licensee ?? "").OrderByDescending(x => x.Count()).First().Key;
            var calls = rows.Select(r => r.CallSign).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList();
            var freqs = rows
                .GroupBy(r => (r.FrequencyHz, r.CallSign))
                .Select(x => x.First())
                .OrderBy(r => r.FrequencyHz)
                .Select(r => new MapFrequency(r.FrequencyHz!.Value / 1e6, 12.5,
                    string.Join(" · ", new[] { r.CallSign, r.Service }.Where(x => !string.IsNullOrEmpty(x))), r.CallSign))
                .ToList();
            string sub = calls.Count == 1 ? calls[0]! : $"{calls.Count} licences";
            sites.Add(Site("licence", here, site, name.Length > 0 ? name : sub, sub, rows[0].Place ?? "",
                rows.Max(r => r.PowerWatts), freqs));
        }

        // Broadcast: only what is already cached (the map never fetches)
        var stations = new List<BroadcastStation>();
        foreach (var service in Enum.GetValues<BroadcastService>())
        {
            if (info.Broadcast.Cached(service, here, s.BroadcastRadiusKm) == null)
            {
                notes.Add($"{service.ToString().ToUpperInvariant()} stations not fetched yet");
                continue;
            }
            stations.AddRange(await info.Broadcast.StationsAsync(service, here, s.BroadcastRadiusKm, allowOnline: false, cancel: cancel));
        }
        // Stations sharing a tower (to about 100 m) are one site
        foreach (var g in stations.Where(st => here.DistanceKm(st.Site) <= s.BroadcastRadiusKm).GroupBy(st => Spot(st.Site, 3)))
        {
            var rows = g.OrderByDescending(st => st.PowerKw ?? 0).ToList();
            var freqs = rows
                .OrderBy(st => st.FrequencyHz)
                .Select(st => new MapFrequency(st.FrequencyHz / 1e6, Width(st.Service),
                    $"{st.Call} · {Kind(st)}", st.BaseCall))
                .ToList();
            string name = rows.Count == 1 ? rows[0].Call : string.Join(", ", rows.Take(3).Select(st => st.Call)) + (rows.Count > 3 ? "…" : "");
            string place = string.Join(", ", new[] { rows[0].City, rows[0].State }.Where(x => x.Length > 0));
            sites.Add(Site("broadcast", here, rows[0].Site, name, rows[0].Licensee, place,
                rows.Max(st => st.PowerKw) * 1000, freqs));
        }

        return new MapData(here.Latitude, here.Longitude, s.AviationRadiusKm, s.ImportRadiusKm, s.BroadcastRadiusKm,
            sites, notes);
    }

    private static MapSite Site(string kind, GeoPoint here, GeoPoint at, string name, string sub, string place, double? powerW,
        List<MapFrequency> freqs) =>
        new(kind, Math.Round(at.Latitude, 5), Math.Round(at.Longitude, 5), name, sub, place,
            Math.Round(here.DistanceKm(at), 1), GeoPoint.Compass(here.BearingTo(at)), powerW, freqs.Count,
            freqs.Take(FrequenciesPerSite).ToList(),
            // A busy site lists the first few; every frequency still counts when the map highlights a lookup
            freqs.Count > FrequenciesPerSite ? freqs.Select(f => f.MHz).ToList() : null);

    private static (double, double) Spot(GeoPoint p, int digits) => (Math.Round(p.Latitude, digits), Math.Round(p.Longitude, digits));

    private static double Width(BroadcastService service) => service switch
    {
        BroadcastService.Am => 10,
        BroadcastService.Tv => 6000,
        _ => 200,
    };

    private static string Kind(BroadcastStation st) => st.Service switch
    {
        BroadcastService.Am => "AM",
        BroadcastService.Tv => $"TV RF ch {st.TvChannel}",
        _ => st.Kind switch { "FX" => "FM translator", "FL" => "Low-power FM", "FB" => "FM booster", _ => "FM" },
    };
}
