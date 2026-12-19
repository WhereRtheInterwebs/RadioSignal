using RadioSignal.ListeningPost;
using RadioSignal.Radios;

namespace RadioSignalUI.Services;

/// <summary>
/// Several bands at once, each a session of its own with its own radios, engine, stations and recordings. One browser
/// audio connection plays them all, so frequencies must not repeat: a band that overlaps one already open can't be
/// added. Any band can be closed while another stays open.
/// <para>
/// <see cref="Primary"/> is the session the page and the Audio Library are built on (the Listening Post's own, made
/// with the app). It always holds one of the open bands: closing its band has it take over another band, radios and
/// all, so the page always has one.
/// </para>
/// <para>
/// Radios: each band listens on the radios given to it (<see cref="ListeningPostService.RadioIds"/>), and a radio is
/// in one band at a time. A band with none takes a free one when it starts. <see cref="AddRadioAsync"/> gives a band
/// another radio, free or moved from another band; <see cref="RemoveRadioAsync"/> gives one back.
/// </para>
/// </summary>
public sealed class ListeningPostHub : IDisposable
{
    private readonly object _gate = new();
    private readonly RadioPipelines _pipelines;
    private readonly List<ListeningPostService> _extra = new();
    private readonly HashSet<ListeningPostService.AudioClient> _clients = new();
    private readonly ListeningPostRadioGains _gains = new();

    public ListeningPostHub(ListeningPostService primary, RadioPipelines pipelines)
    {
        Primary = primary;
        _pipelines = pipelines;
        Join(primary);
        Primary.Changed += OnSessionChanged;
    }

    /// <summary>Lets a band see the others' radios and share the radios' gains.</summary>
    private void Join(ListeningPostService session)
    {
        session.Peers = () => All;
        session.Gains = _gains;
    }

    /// <summary>
    /// Raised when any open band changes (a recording started or stopped, a station found, the band closed): what the
    /// Audio Library follows, since every band records into the same library.
    /// </summary>
    public event Action? SessionChanged;

    private void OnSessionChanged() => SessionChanged?.Invoke();

    // ---- Recordings, across every open band ----

    /// <summary>How long a library file has been recording, whichever band records it; null when none is.</summary>
    public double? ActiveRecordingSeconds(string fileName)
    {
        foreach (var session in All)
        {
            if (session.ActiveRecordingSeconds(fileName) is double seconds)
                return seconds;
        }
        return null;
    }

    /// <summary>The library file each station being recorded now writes to, by its frequency in kHz, on every band.</summary>
    public IReadOnlyDictionary<int, string> ActiveRecordingFiles()
    {
        var files = new Dictionary<int, string>();
        foreach (var session in All)
            foreach (var (khz, file) in session.ActiveRecordingFiles())
                files[khz] = file;
        return files;
    }

    /// <summary>Recordings running now, on every band.</summary>
    public int RecordingCount => All.Sum(s => s.RecordingCount);

    /// <summary>Deletes a finished recording. False for one still being recorded (on any band) or not there.</summary>
    public bool DeleteRecording(string fileName) =>
        ActiveRecordingSeconds(fileName) == null && Primary.DeleteRecording(fileName);

    /// <summary>Renames a finished recording; refused while any band is still recording it.</summary>
    public (string? FileName, string? Error) RenameRecording(string fileName, string newName) =>
        ActiveRecordingSeconds(fileName) != null
            ? (null, "It is still being recorded: stop the recording first")
            : Primary.RenameRecording(fileName, newName);

    /// <summary>The session the page is built on: always one of the open bands.</summary>
    public ListeningPostService Primary { get; }

    /// <summary>The other bands open, in the order added.</summary>
    public IReadOnlyList<ListeningPostService> Extra
    {
        get { lock (_gate) return _extra.ToList(); }
    }

    /// <summary>Every band open: <see cref="Primary"/>'s first.</summary>
    public IReadOnlyList<ListeningPostService> All => new[] { Primary }.Concat(Extra).ToList();

    /// <summary>Raised when a band is added or removed.</summary>
    public event Action? Changed;

    /// <summary>The frequencies a band's channels take up.</summary>
    public static FrequencyRange SpanOf(ListeningPostBand band) => SpanOf(band.Options);

    /// <summary>The frequencies the channels of a band (or a band's segment) take up.</summary>
    public static FrequencyRange SpanOf(ListeningPostOptions options)
    {
        var channels = ListeningPostEngine.ChannelList(options);
        double half = options.ChannelBandwidthKHz / 2000.0;
        return channels.Count == 0
            ? FrequencyRange.Around(options.CenterFrequencyMHz, options.SampleRateMHz)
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

    /// <summary>
    /// Opens <paramref name="band"/> beside the others and starts listening to it (on radio, or on simulated air with
    /// <paramref name="simulate"/>). It takes one free radio; more are added with <see cref="AddRadioAsync"/>.
    /// </summary>
    public async Task<ListeningPostService> AddAsync(ListeningPostBand band, bool simulate = false)
    {
        ArgumentNullException.ThrowIfNull(band);
        if (WhyNot(band) is { } why)
            throw new InvalidOperationException(why);
        var session = new ListeningPostService(_pipelines, recoverRecordings: false);
        Join(session);
        await session.SetBandAsync(band);
        session.Changed += OnSessionChanged;
        lock (_gate)
        {
            _extra.Add(session);
            foreach (var client in _clients)
                session.AttachAudioClient(client);
        }
        Changed?.Invoke();
        // Not awaited: its radio may be busy with something more urgent, and it waits its turn showing so
        _ = Task.Run(async () =>
        {
            try { await session.StartAsync(simulate); }
            catch (Exception ex) { Console.WriteLine($"[ListeningPost] {band.Name} could not start: {ex.Message}"); }
        });
        return session;
    }

    /// <summary>
    /// Stops and closes a band, giving back its radios. The last band open can't be closed. Closing
    /// <see cref="Primary"/>'s band has it take over the next band open (its radios, and listening if it was), and that
    /// band's own session closes: its stations are found again within seconds.
    /// </summary>
    public async Task RemoveAsync(ListeningPostService session)
    {
        if (session == Primary)
        {
            var next = Extra.FirstOrDefault();
            if (next == null)
                return;
            bool wasRunning = next.IsRunning || next.IsStarting, wasSimulated = next.IsSimulated;
            var radios = next.RadioIds;
            await Primary.StopAsync();
            // The band moves over before its own session closes, so the page never sees it gone (and keeps playing what
            // was listened to there); stopped, the primary only takes note of the band and its radios
            await Primary.SetBandAsync(next.Band);
            await Primary.SetRadiosAsync(radios);
            await RemoveExtraAsync(next);
            Changed?.Invoke();
            if (wasRunning)
                _ = Task.Run(async () =>
                {
                    try { await Primary.StartAsync(wasSimulated); }
                    catch (Exception ex) { Console.WriteLine($"[ListeningPost] {Primary.Band.Name} could not start: {ex.Message}"); }
                });
            return;
        }
        await RemoveExtraAsync(session);
    }

    private async Task RemoveExtraAsync(ListeningPostService session)
    {
        lock (_gate)
        {
            if (!_extra.Remove(session))
                return;
        }
        Changed?.Invoke();
        // Stopping ends its recordings: the library hears of it before the band lets go
        await session.StopAsync();
        session.Changed -= OnSessionChanged;
        session.Dispose();
        SessionChanged?.Invoke();
    }

    // ---- Radios ----

    /// <summary>The band that has radio <paramref name="radioId"/>, or null when it is free.</summary>
    public ListeningPostService? BandWith(string radioId) => All.FirstOrDefault(s => s.HasRadio(radioId));

    /// <summary>A radio <paramref name="session"/> could be given, and where it is now (null: free).</summary>
    public sealed record RadioOption(RadioHost Host, ListeningPostService? From, string? WhyNot);

    /// <summary>
    /// The radios that could be added to <paramref name="session"/>'s band: the free ones, then those in other bands.
    /// Each says why it can't be, when it can't (out of range, disabled, the only radio of a band that can have no other).
    /// </summary>
    public IReadOnlyList<RadioOption> RadioOptions(ListeningPostService session)
    {
        var list = new List<RadioOption>();
        foreach (var host in _pipelines.Registry.Hosts.Where(h => !session.HasRadio(h.Id)))
        {
            var from = BandWith(host.Id);
            string? why = ListeningPostService.WhyNotFor(host, session.Band);
            if (why == null && from != null && from.RadioIds.Count == 1 && ReplacementFor(from, host.Id) == null)
                why = $"it is {from.Band.Name}'s only radio, and no other radio is free to take its place";
            list.Add(new RadioOption(host, from, why));
        }
        return list.OrderBy(o => o.From == null ? 0 : 1).ThenBy(o => o.WhyNot == null ? 0 : 1).ThenBy(o => o.Host.DisplayName).ToList();
    }

    /// <summary>A free radio that can listen to <paramref name="session"/>'s band, other than <paramref name="except"/>.</summary>
    private RadioHost? ReplacementFor(ListeningPostService session, string except) =>
        _pipelines.Registry.Hosts
            .Where(h => h.Id != except && BandWith(h.Id) == null && ListeningPostService.WhyNotFor(h, session.Band) == null)
            .OrderBy(h => h.IsRemote ? 1 : 0)
            .ThenByDescending(h => h.Capabilities.MaxSampleRateMHz)
            .FirstOrDefault();

    /// <summary>
    /// Gives <paramref name="session"/>'s band radio <paramref name="radioId"/>: a free one, or one moved from another
    /// band. A band never loses its only radio: one moved from a band that has no other is replaced there by a free
    /// one, and refused when there is none. Both bands start again on their radios as they now are, recordings
    /// carrying on. Null when done, else why not.
    /// <paramref name="atMHz"/>: where its stretch starts, when it was dropped on the band there.
    /// </summary>
    public async Task<string?> AddRadioAsync(ListeningPostService session, string radioId, double? atMHz = null)
    {
        var host = _pipelines.Registry.Find(radioId);
        if (host == null)
            return "That radio isn't connected any more.";
        if (session.HasRadio(radioId))
            return null;
        if (ListeningPostService.WhyNotFor(host, session.Band) is { } why)
            return $"{host.DisplayName} can't listen to {session.Band.Name}: {why}.";
        var from = BandWith(radioId);
        if (from != null)
        {
            var rest = from.RadioIds.Where(id => id != radioId).ToList();
            if (rest.Count == 0)
            {
                if (ReplacementFor(from, radioId) is not { } replacement)
                    return $"{host.DisplayName} is {from.Band.Name}'s only radio and no other radio is free to take its place: add one to {from.Band.Name} first, or close it.";
                rest.Add(replacement.Id);
            }
            // The radio is let go before the other band asks for it
            await from.SetRadiosAsync(rest);
        }
        await session.SetRadiosAsync(session.RadioIds.Append(radioId).ToList(), atMHz is double at ? (radioId, at) : null);
        return null;
    }

    /// <summary>Takes radio <paramref name="radioId"/> from <paramref name="session"/>'s band. Refused for its only radio.</summary>
    public async Task<string?> RemoveRadioAsync(ListeningPostService session, string radioId)
    {
        var rest = session.RadioIds.Where(id => id != radioId).ToList();
        if (rest.Count == session.RadioIds.Count)
            return null;
        if (rest.Count == 0)
            return "A band keeps at least one radio: move another radio here first, or close the band.";
        await session.SetRadiosAsync(rest);
        return null;
    }

    // ---- Audio ----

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
        Primary.Changed -= OnSessionChanged;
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
