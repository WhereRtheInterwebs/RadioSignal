namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>One frequency a station uses, with what it is for there.</summary>
public sealed record CallSignFrequency(long FrequencyHz, double BandwidthKHz, string Label);

/// <summary>A station found by call sign (or FAA identifier or name), with every frequency it uses.</summary>
/// <param name="Sites">Where it transmits from (a licence can have many sites); the nearest is <see cref="Site"/>.</param>
public sealed record CallSignResult(
    FrequencySource Source,
    string Call,
    string Name,
    string Detail,
    string Place,
    GeoPoint Site,
    double? DistanceKm,
    double? BearingDeg,
    double? PowerWatts,
    IReadOnlyList<GeoPoint> Sites,
    IReadOnlyList<CallSignFrequency> Frequencies)
{
    /// <summary>"12 km SW", or null without a location.</summary>
    public string? Where => DistanceKm is double km && BearingDeg is double brg
        ? $"{(km < 10 ? km.ToString("F1") : km.ToString("F0"))} km {GeoPoint.Compass(brg)}"
        : null;
}

/// <summary>
/// Finds stations by call sign across the offline data: FCC licences (by call sign prefix, e.g. "WQZ" or
/// "KEJ238"), AM/FM/TV stations (by call letters, "WCBS" finds WCBS-FM) and FAA facilities (by identifier,
/// "JFK" or "KJFK", or by name). Broadcast lists are fetched (once, then cached) only as a lookup would.
/// </summary>
public static class CallSignSearch
{
    public const int MaxResults = 60;

    public static async Task<IReadOnlyList<CallSignResult>> SearchAsync(FrequencyInfoService info, string text, CancellationToken cancel = default)
    {
        string q = text.Trim();
        if (q.Length < 2)
            return Array.Empty<CallSignResult>();
        var here = info.Settings.Home;
        var results = new List<CallSignResult>();

        // FCC licences: one result per call sign, every frequency and site it has
        foreach (var g in info.Uls.ByCallSign(q).GroupBy(m => m.CallSign!))
        {
            var rows = g.ToList();
            var sites = rows.Select(r => r.Site!.Value).Distinct().ToList();
            var nearest = here is GeoPoint h ? sites.MinBy(s => h.DistanceKm(s)) : sites[0];
            var at = rows.First(r => r.Site == nearest);
            var freqs = rows.GroupBy(r => r.FrequencyHz!.Value).Select(x => x.First())
                .Select(r => new CallSignFrequency(r.FrequencyHz!.Value, 12.5, r.Service ?? ""))
                .ToList();
            results.Add(Result(FrequencySource.Licence, g.Key, at.Licensee ?? "", at.Service ?? "",
                at.Place ?? "", here, nearest, rows.Max(r => r.PowerWatts), sites, freqs));
        }

        // AM/FM/TV: by call letters, in the lists for the saved location
        if (here is GeoPoint home)
        {
            foreach (var service in Enum.GetValues<BroadcastService>())
            {
                var stations = await info.Broadcast.StationsAsync(service, home, info.Settings.BroadcastRadiusKm,
                    info.Settings.AllowOnline, cancel: cancel);
                foreach (var st in stations.Where(st => st.Call.StartsWith(q, StringComparison.OrdinalIgnoreCase)))
                {
                    string kind = service switch
                    {
                        BroadcastService.Am => "AM",
                        BroadcastService.Tv => $"TV RF ch {st.TvChannel}",
                        _ => st.Kind switch { "FX" => "FM translator", "FL" => "Low-power FM", "FB" => "FM booster", _ => "FM" },
                    };
                    double width = service switch { BroadcastService.Am => 10, BroadcastService.Tv => 6000, _ => 200 };
                    results.Add(Result(FrequencySource.Broadcast, st.Call, st.Licensee, kind,
                        string.Join(", ", new[] { st.City, st.State }.Where(x => x.Length > 0)), here, st.Site,
                        st.PowerKw * 1000, new[] { st.Site }, new[] { new CallSignFrequency(st.FrequencyHz, width, kind) }));
                }
            }
        }

        // FAA: one result per facility site (an airport, a centre's remote site, a navaid)
        foreach (var g in info.Faa.Search(q).GroupBy(r => (r.FacilityName, r.Site)))
        {
            var rows = g.ToList();
            var freqs = rows.GroupBy(r => (r.FrequencyHz, r.Title)).Select(x => x.First())
                .OrderBy(r => r.FrequencyHz)
                .Select(r => new CallSignFrequency(r.FrequencyHz, r.FrequencyHz < 2_000_000 ? 1 : 8.33, r.Title))
                .ToList();
            // One role ("VOR/DME navaid") describes a single-purpose site; an airport is many, so count them
            string detail = freqs.Count == 1 ? rows[0].Use : $"{freqs.Count} frequencies";
            results.Add(Result(FrequencySource.Aviation, rows[0].Facility, g.Key.FacilityName, detail,
                rows[0].Place, here, g.Key.Site, null, new[] { g.Key.Site }, freqs));
        }

        // An exact call sign first, then nearest
        return results
            .OrderBy(r => string.Equals(r.Call, q, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Call.Split('-')[0], q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.DistanceKm ?? double.MaxValue)
            .Take(MaxResults)
            .ToList();
    }

    private static CallSignResult Result(FrequencySource source, string call, string name, string detail, string place,
        GeoPoint? here, GeoPoint site, double? powerW, IReadOnlyList<GeoPoint> sites, IReadOnlyList<CallSignFrequency> freqs) =>
        new(source, call, name, detail, place, site,
            here?.DistanceKm(site), here?.BearingTo(site), powerW, sites,
            freqs.OrderBy(f => f.FrequencyHz).ToList());
}
