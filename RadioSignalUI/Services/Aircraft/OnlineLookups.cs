using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace RadioSignalUI.Services.Aircraft;

/// <summary>An airport at one end of a route.</summary>
public sealed record RouteAirport(string Icao, string? Iata, string? Name, string? City, string? Country, double? Latitude, double? Longitude);

/// <summary>
/// The route a callsign is filed for. Route databases map a callsign to its usual flight, which airlines change and
/// reuse, so this is what the flight normally does, not a flight plan.
/// </summary>
public sealed record FlightRoute
{
    public required string Callsign { get; init; }
    public string? Airline { get; init; }
    public string? AirlineIata { get; init; }
    public required IReadOnlyList<RouteAirport> Stops { get; init; }
    /// <summary>When the provider last confirmed the route, if it says (hexdb does; adsbdb doesn't).</summary>
    public DateTimeOffset? AsOf { get; init; }
    public string Source { get; init; } = "";
}

/// <summary>What an online database says about an aircraft (fills in when the local registries don't know it).</summary>
public sealed record OnlineAircraft
{
    public required uint Address { get; init; }
    public string? Registration { get; init; }
    public string? IcaoType { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Owner { get; init; }
    public string? Operator { get; init; }
    public string? Country { get; init; }
    public string Source { get; init; } = "";
}

public enum LookupOutcome { Found, NotFound, Failed }

public sealed record ProviderAnswer<T>(LookupOutcome Outcome, T? Value = default, string? Error = null)
{
    public static ProviderAnswer<T> Found(T value) => new(LookupOutcome.Found, value);
    public static readonly ProviderAnswer<T> NotFound = new(LookupOutcome.NotFound);
    public static ProviderAnswer<T> Failed(string error) => new(LookupOutcome.Failed, default, error);
}

/// <summary>A free online database Sky Watch can ask about routes or aircraft. Called from the server.</summary>
public interface IOnlineProvider
{
    /// <summary>Settings key ("adsbdb").</summary>
    string Id { get; }
    string Name { get; }
    string Homepage { get; }
    /// <summary>What it adds, in a few words, for the settings panel.</summary>
    string Gives { get; }
    bool GivesRoutes { get; }
    bool GivesAircraft { get; }
    Task<ProviderAnswer<FlightRoute>> RouteAsync(string callsign, CancellationToken cancel);
    Task<ProviderAnswer<OnlineAircraft>> AircraftAsync(uint address, CancellationToken cancel);
}

/// <summary>The provider asked us to slow down (HTTP 429).</summary>
public sealed class RateLimitedException(TimeSpan? retryAfter) : Exception("The service asked to slow down")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public abstract class JsonProvider(HttpClient http) : IOnlineProvider
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Homepage { get; }
    public abstract string Gives { get; }
    public virtual bool GivesRoutes => false;
    public virtual bool GivesAircraft => false;

    public virtual Task<ProviderAnswer<FlightRoute>> RouteAsync(string callsign, CancellationToken cancel) =>
        Task.FromResult(ProviderAnswer<FlightRoute>.NotFound);

    public virtual Task<ProviderAnswer<OnlineAircraft>> AircraftAsync(uint address, CancellationToken cancel) =>
        Task.FromResult(ProviderAnswer<OnlineAircraft>.NotFound);

    /// <summary>The JSON at a URL, or null for 404. Throws <see cref="RateLimitedException"/> on 429.</summary>
    protected async Task<JsonDocument?> GetAsync(string url, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync(url, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RateLimitedException(response.Headers.RetryAfter?.Delta);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode} {response.ReasonPhrase}");
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
    }

    protected static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;

    protected static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

/// <summary>adsbdb.com: free, no key. Routes by callsign (with airport names and positions) and aircraft by address.</summary>
public sealed class AdsbdbProvider(HttpClient http) : JsonProvider(http)
{
    public override string Id => "adsbdb";
    public override string Name => "adsbdb";
    public override string Homepage => "https://www.adsbdb.com";
    public override string Gives => "Routes by callsign, with airline and airports; aircraft type and operator";
    public override bool GivesRoutes => true;
    public override bool GivesAircraft => true;

    public override async Task<ProviderAnswer<FlightRoute>> RouteAsync(string callsign, CancellationToken cancel)
    {
        using var doc = await GetAsync($"https://api.adsbdb.com/v0/callsign/{Uri.EscapeDataString(callsign)}", cancel);
        if (doc == null || !doc.RootElement.TryGetProperty("response", out var r) || !r.TryGetProperty("flightroute", out var fr))
            return ProviderAnswer<FlightRoute>.NotFound;
        var stops = new[] { "origin", "midpoint", "destination" }
            .Where(n => fr.TryGetProperty(n, out var a) && a.ValueKind == JsonValueKind.Object)
            .Select(n => Airport(fr.GetProperty(n)))
            .Where(a => a != null).Cast<RouteAirport>().ToList();
        if (stops.Count < 2) return ProviderAnswer<FlightRoute>.NotFound;
        fr.TryGetProperty("airline", out var airline);
        return ProviderAnswer<FlightRoute>.Found(new FlightRoute
        {
            Callsign = Str(fr, "callsign") ?? callsign,
            Airline = Str(airline, "name"),
            AirlineIata = Str(fr, "callsign_iata"),
            Stops = stops,
            Source = Name,
        });
    }

    private static RouteAirport? Airport(JsonElement a) => Str(a, "icao_code") is { } icao
        ? new RouteAirport(icao, Str(a, "iata_code"), Str(a, "name"), Str(a, "municipality"), Str(a, "country_name"), Num(a, "latitude"), Num(a, "longitude"))
        : null;

    public override async Task<ProviderAnswer<OnlineAircraft>> AircraftAsync(uint address, CancellationToken cancel)
    {
        using var doc = await GetAsync($"https://api.adsbdb.com/v0/aircraft/{address:X6}", cancel);
        if (doc == null || !doc.RootElement.TryGetProperty("response", out var r) || !r.TryGetProperty("aircraft", out var a))
            return ProviderAnswer<OnlineAircraft>.NotFound;
        return ProviderAnswer<OnlineAircraft>.Found(new OnlineAircraft
        {
            Address = address,
            Registration = Str(a, "registration"),
            IcaoType = Str(a, "icao_type"),
            Manufacturer = Str(a, "manufacturer"),
            Model = Str(a, "type"),
            Owner = Str(a, "registered_owner"),
            Operator = Str(a, "registered_owner_operator_flag_code") is { Length: 3 } op && op.All(char.IsLetter) ? op : null,
            Country = Str(a, "registered_owner_country_name"),
            Source = Name,
        });
    }
}

/// <summary>
/// hexdb.io: free, no key. Aircraft by address, and routes by callsign as airport codes with the date the route was
/// last seen, which can be years old; airport names come from its airport lookup.
/// </summary>
public sealed class HexdbProvider(HttpClient http) : JsonProvider(http)
{
    public override string Id => "hexdb";
    public override string Name => "hexdb";
    public override string Homepage => "https://hexdb.io";
    public override string Gives => "Aircraft type and operator; routes as a fallback (often years old)";
    public override bool GivesRoutes => true;
    public override bool GivesAircraft => true;

    public override async Task<ProviderAnswer<FlightRoute>> RouteAsync(string callsign, CancellationToken cancel)
    {
        string? route;
        long? updated;
        using (var doc = await GetAsync($"https://hexdb.io/api/v1/route/icao/{Uri.EscapeDataString(callsign)}", cancel))
        {
            if (doc == null || Str(doc.RootElement, "route") is not { } r)
                return ProviderAnswer<FlightRoute>.NotFound;
            route = r;
            updated = doc.RootElement.TryGetProperty("updatetime", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64() : null;
        }
        var codes = route.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (codes.Length < 2) return ProviderAnswer<FlightRoute>.NotFound;
        var stops = new List<RouteAirport>();
        foreach (string code in codes)
        {
            using var doc = await GetAsync($"https://hexdb.io/api/v1/airport/icao/{Uri.EscapeDataString(code)}", cancel);
            var a = doc?.RootElement;
            stops.Add(a is { } e
                ? new RouteAirport(code, Str(e, "iata"), Str(e, "airport"), Str(e, "region_name"), Str(e, "country_code"), Num(e, "latitude"), Num(e, "longitude"))
                : new RouteAirport(code, null, null, null, null, null, null));
        }
        return ProviderAnswer<FlightRoute>.Found(new FlightRoute
        {
            Callsign = callsign,
            Stops = stops,
            AsOf = updated is long t ? DateTimeOffset.FromUnixTimeSeconds(t) : null,
            Source = Name,
        });
    }

    public override async Task<ProviderAnswer<OnlineAircraft>> AircraftAsync(uint address, CancellationToken cancel)
    {
        using var doc = await GetAsync($"https://hexdb.io/api/v1/aircraft/{address:X6}", cancel);
        if (doc == null || Str(doc.RootElement, "ModeS") == null)
            return ProviderAnswer<OnlineAircraft>.NotFound;
        var a = doc.RootElement;
        return ProviderAnswer<OnlineAircraft>.Found(new OnlineAircraft
        {
            Address = address,
            Registration = Str(a, "Registration"),
            IcaoType = Str(a, "ICAOTypeCode"),
            Manufacturer = Str(a, "Manufacturer"),
            Model = Str(a, "Type"),
            Owner = Str(a, "RegisteredOwners"),
            Operator = Str(a, "OperatorFlagCode") is { Length: 3 } op && op.All(char.IsLetter) ? op : null,
            Source = Name,
        });
    }
}

/// <summary>
/// Asks the enabled online providers about routes and aircraft, in order, and keeps the answers in a local cache
/// (routes for a day, aircraft for a month; "not known" for less) so an aircraft seen again costs nothing. Requests
/// to one provider are spaced at least a second apart, the same question in flight is asked once, and a provider
/// that answers 429 is left alone for a while.
/// </summary>
public sealed class OnlineLookups
{
    public static readonly TimeSpan RouteTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan RouteMissTtl = TimeSpan.FromHours(6);
    public static readonly TimeSpan AircraftTtl = TimeSpan.FromDays(30);
    public static readonly TimeSpan AircraftMissTtl = TimeSpan.FromDays(3);
    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Airline callsigns: three letters, a flight number, maybe a letter or two (UAL622, SWA1234, BAW12A)
    private static readonly Regex AirlineCallsign = new("^[A-Z]{3}[0-9]{1,4}[A-Z]{0,2}$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly Func<AircraftInfoSettings> _settings;
    private readonly ConcurrentDictionary<string, Task<object?>> _inFlight = new();
    private readonly ConcurrentDictionary<string, ProviderStatus> _status = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    /// <summary>How a provider has been doing since the app started.</summary>
    public sealed class ProviderStatus
    {
        public int RequestsToday { get; internal set; }
        public DateOnly Day { get; internal set; }
        public DateTimeOffset? LastOk { get; internal set; }
        public string? LastError { get; internal set; }
        public DateTimeOffset? PausedUntil { get; internal set; }
        internal DateTimeOffset LastRequest { get; set; }
    }

    public OnlineLookups(string databasePath, IEnumerable<IOnlineProvider> providers, Func<AircraftInfoSettings> settings)
    {
        Providers = providers.ToList();
        _settings = settings;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS lookup (
                kind TEXT NOT NULL, key TEXT NOT NULL, found INTEGER NOT NULL, json TEXT, fetched_utc TEXT NOT NULL,
                PRIMARY KEY (kind, key)) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>In the order they are asked.</summary>
    public IReadOnlyList<IOnlineProvider> Providers { get; }

    /// <summary>Raised when a provider's status changes (a request made, an error, a pause).</summary>
    public event Action? Changed;

    public ProviderStatus Status(string id) => _status.GetOrAdd(id, _ => new ProviderStatus());

    public bool Enabled(string id) => _settings().IsOn(id);

    public bool AnyEnabled => Providers.Any(p => Enabled(p.Id));

    /// <summary>Only airline-style callsigns have routes; a registration used as a callsign (N123AB) has none.</summary>
    public static bool HasRoute(string? callsign) => callsign != null && AirlineCallsign.IsMatch(callsign.Trim().ToUpperInvariant());

    /// <summary>The usual route of an airline callsign, from the cache or the first enabled provider that knows it.</summary>
    public async Task<FlightRoute?> RouteAsync(string callsign, CancellationToken cancel = default)
    {
        string cs = callsign.Trim().ToUpperInvariant();
        if (!HasRoute(cs)) return null;
        return await Cached("route", cs, RouteTtl, RouteMissTtl,
            Providers.Where(p => p.GivesRoutes), (p, c) => p.RouteAsync(cs, c), cancel);
    }

    /// <summary>What the enabled providers say about an aircraft, from the cache or the first that knows it.</summary>
    public Task<OnlineAircraft?> AircraftAsync(uint address, CancellationToken cancel = default) =>
        Cached("aircraft", (address & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture), AircraftTtl, AircraftMissTtl,
            Providers.Where(p => p.GivesAircraft), (p, c) => p.AircraftAsync(address & 0xFFFFFF, c), cancel);

    /// <summary>Asks one provider about a known flight and aircraft, past the cache, and says how it went.</summary>
    public async Task<string> TestAsync(string id, CancellationToken cancel = default)
    {
        var p = Providers.FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException($"Unknown provider {id}");
        try
        {
            var parts = new List<string>();
            if (p.GivesRoutes)
            {
                var r = await Ask(p, c => p.RouteAsync("UAL622", c), cancel);
                parts.Add(r.Outcome == LookupOutcome.Found ? $"UAL622 {string.Join("→", r.Value!.Stops.Select(s => s.Iata ?? s.Icao))}" : $"route: {Describe(r)}");
            }
            if (p.GivesAircraft)
            {
                var a = await Ask(p, c => p.AircraftAsync(0xA835AF, c), cancel);
                parts.Add(a.Outcome == LookupOutcome.Found ? $"A835AF is {a.Value!.Registration}" : $"aircraft: {Describe(a)}");
            }
            return "Working: " + string.Join(" · ", parts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            return "Failed: " + ex.Message;
        }
    }

    private static string Describe<T>(ProviderAnswer<T> a) => a.Outcome == LookupOutcome.NotFound ? "not known" : a.Error ?? "failed";

    public int CachedCount
    {
        get
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM lookup";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void ClearCache()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM lookup";
        cmd.ExecuteNonQuery();
        Changed?.Invoke();
    }

    private async Task<T?> Cached<T>(string kind, string key, TimeSpan ttl, TimeSpan missTtl, IEnumerable<IOnlineProvider> candidates,
        Func<IOnlineProvider, CancellationToken, Task<ProviderAnswer<T>>> ask, CancellationToken cancel) where T : class
    {
        if (ReadCache(kind, key, ttl, missTtl) is { } cached)
            return cached.Found ? JsonSerializer.Deserialize<T>(cached.Json!, Json) : null;
        var enabled = candidates.Where(p => Enabled(p.Id)).ToList();
        if (enabled.Count == 0) return null;

        // The same question asked by two pages at once goes out once
        string flightKey = $"{kind}:{key}";
        var task = _inFlight.GetOrAdd(flightKey, _ => Task.Run(async () =>
        {
            bool anyFailed = false;
            foreach (var p in enabled)
            {
                var answer = await Ask(p, c => ask(p, c), CancellationToken.None);
                if (answer.Outcome == LookupOutcome.Found)
                {
                    WriteCache(kind, key, JsonSerializer.Serialize(answer.Value, Json));
                    return (object?)answer.Value;
                }
                anyFailed |= answer.Outcome == LookupOutcome.Failed;
            }
            // Only a clear "not known" from every provider is remembered; a failure is asked again next time
            if (!anyFailed) WriteCache(kind, key, null);
            return null;
        }));
        // Forget it once done (only this task: a newer question for the same key may already be in flight)
        _ = task.ContinueWith(t => _inFlight.TryRemove(new KeyValuePair<string, Task<object?>>(flightKey, t)), TaskScheduler.Default);
        return (T?)await task.WaitAsync(cancel);
    }

    /// <summary>One request to one provider, spaced from its last, skipped while it is paused, with its status kept.</summary>
    private async Task<ProviderAnswer<T>> Ask<T>(IOnlineProvider p, Func<CancellationToken, Task<ProviderAnswer<T>>> call, CancellationToken cancel)
    {
        var st = Status(p.Id);
        if (st.PausedUntil is { } until && until > DateTimeOffset.UtcNow)
            return ProviderAnswer<T>.Failed($"Paused until {until.ToLocalTime():t}: the service asked to slow down");
        var gate = _gates.GetOrAdd(p.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancel);
        try
        {
            var wait = st.LastRequest + Spacing - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cancel);
            st.LastRequest = DateTimeOffset.UtcNow;
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (st.Day != today) { st.Day = today; st.RequestsToday = 0; }
            st.RequestsToday++;
            var answer = await call(cancel);
            st.LastOk = DateTimeOffset.UtcNow;
            st.LastError = null;
            return answer;
        }
        catch (RateLimitedException ex)
        {
            st.PausedUntil = DateTimeOffset.UtcNow + (ex.RetryAfter is { } r && r > TimeSpan.Zero ? r : TimeSpan.FromMinutes(5));
            st.LastError = ex.Message;
            return ProviderAnswer<T>.Failed(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            st.LastError = ex is TaskCanceledException ? "No answer within 15 s" : ex.Message;
            return ProviderAnswer<T>.Failed(st.LastError);
        }
        finally
        {
            gate.Release();
            Changed?.Invoke();
        }
    }

    private sealed record CacheRow(bool Found, string? Json);

    private CacheRow? ReadCache(string kind, string key, TimeSpan ttl, TimeSpan missTtl)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT found, json, fetched_utc FROM lookup WHERE kind = $k AND key = $key";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        bool found = r.GetInt64(0) != 0;
        var age = DateTimeOffset.UtcNow - DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture);
        return age > (found ? ttl : missTtl) ? null : new CacheRow(found, r.IsDBNull(1) ? null : r.GetString(1));
    }

    private void WriteCache(string kind, string key, string? json)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO lookup (kind, key, found, json, fetched_utc) VALUES ($k, $key, $f, $j, $t)";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$f", json != null ? 1 : 0);
        cmd.Parameters.AddWithValue("$j", (object?)json ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }
}
