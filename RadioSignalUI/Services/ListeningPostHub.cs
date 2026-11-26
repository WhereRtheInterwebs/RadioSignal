using RadioSignal.ListeningPost;
using RadioSignal.Radios;

namespace RadioSignalUI.Services;

/// <summary>
/// Several bands at once: the Listening Post's own session (<see cref="Primary"/>, the band at the top of the page)
/// plus a session of its own for every band added below it. Each has its own radio or radios (handed out by the
/// scheduler), engine, stations and recordings. One browser audio connection plays them all, so frequencies must not
/// repeat: a band that overlaps one already open can't be added.
/// </summary>
public sealed class ListeningPostHub : IDisposable
{
    private readonly object _gate = new();
    private readonly RadioPipelines _pipelines;
    private readonly List<ListeningPostService> _extra = new();
    private readonly HashSet<ListeningPostService.AudioClient> _clients = new();

    public ListeningPostHub(ListeningPostService primary, RadioPipelines pipelines)
    {
        Primary = primary;
        _pipelines = pipelines;
    }

    /// <summary>The Listening Post's own band, at the top of the page.</summary>
    public ListeningPostService Primary { get; }

    /// <summary>The bands added below it, in the order added.</summary>
    public IReadOnlyList<ListeningPostService> Extra
    {
        get { lock (_gate) return _extra.ToList(); }
    }

    public IReadOnlyList<ListeningPostService> All => new[] { Primary }.Concat(Extra).ToList();

    /// <summary>Raised when a band is added or removed.</summary>
    public event Action? Changed;

    /// <summary>The frequencies a band's channels take up.</summary>
    public static FrequencyRange SpanOf(ListeningPostBand band)
    {
        var channels = ListeningPostEngine.ChannelList(band.Options);
        double half = band.Options.ChannelBandwidthKHz / 2000.0;
        return channels.Count == 0
            ? FrequencyRange.Around(band.Options.CenterFrequencyMHz, band.Options.SampleRateMHz)
            : new FrequencyRange(channels[0] - half, channels[^1] + half);
    }

    /// <summary>Why <paramref name="band"/> can't be added (already open, or overlapping one that is), or null when it can.</summary>
    public string? WhyNot(ListeningPostBand band)
    {
        var span = SpanOf(band);
        foreach (var open in All)
        {
            if (open.Band.Id == band.Id)
                return $"{band.Name} is already open";
            if (SpanOf(open.Band).Overlaps(span))
                return $"{band.Name} overlaps {open.Band.Name}, which is open";
        }
        return null;
    }

    /// <summary>Opens <paramref name="band"/> below the others and starts listening to it (on radio, or on simulated air with <paramref name="simulate"/>).</summary>
    public async Task<ListeningPostService> AddAsync(ListeningPostBand band, bool simulate = false)
    {
        ArgumentNullException.ThrowIfNull(band);
        if (WhyNot(band) is { } why)
            throw new InvalidOperationException(why);
        var session = new ListeningPostService(_pipelines, recoverRecordings: false);
        await session.SetBandAsync(band);
        lock (_gate)
        {
            _extra.Add(session);
            foreach (var client in _clients)
                session.AttachAudioClient(client);
        }
        Changed?.Invoke();
        // Not awaited: with every radio busy the band waits its turn in the scheduler, showing so in its panel
        _ = Task.Run(async () =>
        {
            try { await session.StartAsync(simulate); }
            catch (Exception ex) { Console.WriteLine($"[ListeningPost] {band.Name} could not start: {ex.Message}"); }
        });
        return session;
    }

    /// <summary>Stops and closes a band added below the others, giving back its radios.</summary>
    public async Task RemoveAsync(ListeningPostService session)
    {
        lock (_gate)
        {
            if (!_extra.Remove(session))
                return;
        }
        Changed?.Invoke();
        await session.StopAsync();
        session.Dispose();
    }

    /// <summary>A browser's audio connection, fed by every open band.</summary>
    public ListeningPostService.AudioClient AddAudioClient()
    {
        var client = Primary.AddAudioClient();
        lock (_gate)
        {
            _clients.Add(client);
            foreach (var session in _extra)
                session.AttachAudioClient(client);
        }
        return client;
    }

    public void RemoveAudioClient(ListeningPostService.AudioClient client)
    {
        lock (_gate)
        {
            _clients.Remove(client);
            foreach (var session in _extra)
                session.DetachAudioClient(client);
        }
        Primary.RemoveAudioClient(client);
    }

    public void Dispose()
    {
        List<ListeningPostService> extra;
        lock (_gate)
        {
            extra = _extra.ToList();
            _extra.Clear();
        }
        foreach (var session in extra)
        {
            try { session.StopAsync().Wait(TimeSpan.FromSeconds(3)); } catch { }
            session.Dispose();
        }
    }
}
