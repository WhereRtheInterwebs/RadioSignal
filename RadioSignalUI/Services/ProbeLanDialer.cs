using System.Collections.Concurrent;
using RadioSignal;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>The outcome of dialing a phone on the LAN, ready to show.</summary>
/// <param name="NotPaired">The phone answered but isn't paired with this desktop (or the keys differ): pairing would fix it.</param>
/// <param name="Answered">A phone answered (even if it refused): it's on the LAN at that address.</param>
/// <param name="WrongCode">The probe had a different pairing code typed in (it dropped it; it can be typed again).</param>
public sealed record ProbeDialResult(bool Connected, string Message, bool NotPaired = false, string? DeviceId = null, bool Answered = false, bool WrongCode = false);

/// <summary>
/// The desktop dialing paired phones on the LAN (<see cref="RemoteProbeRadio.ConnectLan"/>): one address on request,
/// or every paired phone at its last LAN address (<see cref="ScanAsync"/>). The Probes page calls it when it opens,
/// and the desktop does once at startup (Probe:ScanLanAtStartup=false turns that off). A phone that answers becomes a probe link
/// like one that dialed in, and replaces that phone's WAN link: the LAN wins.
/// </summary>
public sealed class ProbeLanDialer
{
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(3);

    private readonly ProbeDeviceRegistry _registry;
    private readonly ProbeLinks _links;
    private readonly RadioPipeline _radio;
    private readonly ProbeLanHttps _lan;
    private readonly ProbeUpdateKey _updateKey;
    private readonly ConcurrentDictionary<string, ProbeDialResult> _scanResults = new();
    private int _scanning;

    public ProbeLanDialer(ProbeDeviceRegistry registry, ProbeLinks links, RadioPipeline radio, ProbeLanHttps lan, ProbeUpdateKey updateKey)
    {
        _lan = lan;
        _updateKey = updateKey;
        _registry = registry;
        _links = links;
        _radio = radio;
        registry.DeviceRemoved += id => _scanResults.TryRemove(id, out _);
    }

    /// <summary>Raised when a scan starts or ends.</summary>
    public event Action? Changed;

    public bool Scanning => Volatile.Read(ref _scanning) != 0;

    /// <summary>When the last scan ended (null: none yet).</summary>
    public DateTimeOffset? LastScan { get; private set; }

    /// <summary>What the last scan found for a phone, or null when it wasn't dialed.</summary>
    public ProbeDialResult? ScanResult(string deviceId) => _scanResults.TryGetValue(deviceId, out var result) ? result : null;

    /// <summary>
    /// Dials <paramref name="address"/> ("host" or "host:port"). A paired phone that answers becomes a probe link and
    /// its LAN address is remembered. Its radios join the radios tools may be given; it becomes the main radio only by
    /// the usual rules (<see cref="RadioPipeline.AutoUseProbe"/>): Radio Manager's Make main picks one otherwise.
    /// <paramref name="userAsked"/> (Connect on the Probes page) connects a probe the user disconnected
    /// (<see cref="ProbeDevice.Held"/>); a scan leaves it disconnected.
    /// </summary>
    public async Task<ProbeDialResult> DialAsync(string address, bool userAsked = true, TimeSpan? timeout = null)
    {
        string host;
        int port;
        try
        {
            (host, port) = ProbeAddress.LanEndpoint(address);
        }
        catch (FormatException ex)
        {
            return new ProbeDialResult(false, ex.Message);
        }

        // Caught inside the task, so the debugger doesn't report the failure as unhandled where it's thrown
        var (probe, failure) = await Task.Run<(RemoteProbeRadio?, ProbeDialResult?)>(() =>
        {
            try
            {
                var connected = RemoteProbeRadio.ConnectLan(host, port, _registry.ServerId,
                    id => _registry.Find(id)?.LanKey, timeout ?? DialTimeout, _registry.ServerName);
                return (connected, null);
            }
            catch (ProbeLanException ex)
            {
                return (null, new ProbeDialResult(false, ex.Message, NotPaired: ex.Refusal != ProbeLanRefusal.ProbeStopped, ex.DeviceId, Answered: true));
            }
            catch (Exception ex)
            {
                return (null, new ProbeDialResult(false, ex.Message.StartsWith("No answer", StringComparison.Ordinal) ? ex.Message : $"No probe answered at {host}:{port}: {ex.Message}"));
            }
        });
        if (probe == null)
            return failure!;

        var device = probe.DeviceId is { } id ? _registry.Find(id) : null;
        if (device == null)
        {
            // Revoked in the moment since the handshake
            probe.Dispose();
            return new ProbeDialResult(false, "That phone isn't paired with this desktop any more.", NotPaired: true);
        }
        if (device.Held)
        {
            if (!userAsked)
            {
                probe.Dispose();
                return new ProbeDialResult(false, $"You disconnected {device.Name}: choose Connect to use it again.", DeviceId: device.DeviceId);
            }
            // The user dialed it: connecting again is what they want
            _registry.SetHeld(device.DeviceId, false);
        }
        if (device.Mode == ProbeLinkMode.Wan)
        {
            probe.Dispose();
            return new ProbeDialResult(false, $"{device.Name} is set to WAN only. Set it to Auto or LAN to connect on the LAN.", DeviceId: device.DeviceId);
        }
        // A probe with several radios listens for each on the ports after its first: the address is the first's
        int basePort = port - probe.RadioIndex;
        try
        {
            _registry.SetLanAddress(device.DeviceId, basePort == ProbeProtocol.DefaultPort ? host : $"{host}:{basePort}");
        }
        catch (FormatException)
        {
            // Parsed above: can't happen
        }
        _registry.Touch(device.DeviceId);
        Serve(device.DeviceId, probe);
        if (!probe.HasRadio)
            return new ProbeDialResult(true, $"Connected to {device.Name} on the LAN. No radio is plugged into it yet: the same link serves one once it is.", DeviceId: device.DeviceId);

        // Its other radios: each a link (and a radio here) of its own, none taking over the radio in use
        int others = 0;
        for (int radio = 0; radio < probe.RadioCount; radio++)
        {
            if (radio == probe.RadioIndex || _links.IsOnLan(device.DeviceId, radio))
                continue;
            int radioPort = basePort + radio;
            var other = await Task.Run(() =>
            {
                try
                {
                    return RemoteProbeRadio.ConnectLan(host, radioPort, _registry.ServerId,
                        id => _registry.Find(id)?.LanKey, timeout ?? DialTimeout, _registry.ServerName);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Probe] {device.Name}'s radio {radio + 1} at {host}:{radioPort}: {ex.Message}");
                    return null;
                }
            });
            if (other == null)
                continue;
            if (other.DeviceId != device.DeviceId || other.RadioIndex != radio)
            {
                other.Dispose();
                continue;
            }
            Serve(device.DeviceId, other);
            others++;
        }
        return new ProbeDialResult(true, $"Connected to {device.Name} on the LAN{(others > 0 ? $", with {others + 1} radios" : "")}.", DeviceId: device.DeviceId);
    }

    /// <summary>Holds a probe link the desktop dialed until it ends.</summary>
    private void Serve(string deviceId, RemoteProbeRadio probe)
    {
        var link = _links.Open(deviceId, CancellationToken.None, onLan: true, "LAN, desktop dialed", probe.RadioIndex);
        _ = Task.Run(async () =>
        {
            using (link)
                await _radio.ServeProbeAsync(probe, link.Token);
        });
    }

    /// <summary>
    /// Pairs the phone at <paramref name="address"/> over the LAN with the code on show (<see cref="ProbeLanPairing"/>),
    /// once it has scanned the code. Until then the phone answers that it isn't paired: the result says
    /// <see cref="ProbeDialResult.NotPaired"/>, and the caller tries again shortly.
    /// </summary>
    public async Task<ProbeDialResult> PairAsync(string address)
    {
        string host;
        int port;
        try
        {
            (host, port) = ProbeAddress.LanEndpoint(address);
        }
        catch (FormatException ex)
        {
            return new ProbeDialResult(false, ex.Message);
        }
        if (_registry.ActiveCode is not { Secret.Length: > 0 } code)
            return new ProbeDialResult(false, "No pairing code is on show.");
        string phoneLan = port == ProbeProtocol.DefaultPort ? host : $"{host}:{port}";
        ProbeLanPairOffer Issue(string id, string phoneName)
        {
            var (token, device) = _registry.PairOverLan(code.Secret, id, phoneName, phoneLan);
            return new ProbeLanPairOffer(token, _registry.ServerId, _registry.ServerName, device.LanKey!, _lan.KeyPin, _lan.AddressFor(phoneLan),
                string.IsNullOrEmpty(code.Address) ? null : code.Address, _updateKey.PublicKey);
        }
        try
        {
            var (deviceId, name) = await Task.Run(() => ProbeLanPairing.PairPhone(host, port, _registry.ServerId, _registry.ServerName, code.Secret,
                Issue, ScanTimeout));
            return new ProbeDialResult(true, $"Paired {name} over the LAN.", DeviceId: deviceId, Answered: true);
        }
        catch (ProbeLanException ex) when (ex.Refusal == ProbeLanRefusal.AwaitingCode)
        {
            // A probe without a camera (Windows / Linux) with the code typed in: pair by the code itself
            try
            {
                var (deviceId, name) = await Task.Run(() => ProbeLanPairing.PairPhoneWithCode(host, port, _registry.ServerId, _registry.ServerName, code.Code,
                    Issue, ScanTimeout));
                return new ProbeDialResult(true, $"Paired {name} over the LAN by its typed code.", DeviceId: deviceId, Answered: true);
            }
            catch (ProbeLanException wrong) when (wrong.Refusal == ProbeLanRefusal.WrongCode)
            {
                string message = _registry.WrongCodeTyped() ? wrong.Message : "Wrong code, too many times: that code no longer works. Show a new one.";
                return new ProbeDialResult(false, message, NotPaired: true, wrong.DeviceId, Answered: true, WrongCode: true);
            }
            catch (ProbeLanException other)
            {
                return new ProbeDialResult(false, other.Message, NotPaired: true, other.DeviceId, Answered: true);
            }
            catch (Exception other) when (other is IOException or ProbePairingException)
            {
                return new ProbeDialResult(false, other.Message, NotPaired: true, ex.DeviceId, Answered: true);
            }
        }
        catch (ProbeLanException ex)
        {
            return new ProbeDialResult(false, ex.Message, NotPaired: true, ex.DeviceId, Answered: true);
        }
        catch (ProbePairingException ex)
        {
            return new ProbeDialResult(false, ex.Message);
        }
        catch (Exception ex)
        {
            return new ProbeDialResult(false, ex.Message.StartsWith("No answer", StringComparison.Ordinal) ? ex.Message : $"No probe answered at {host}:{port}: {ex.Message}");
        }
    }

    /// <summary>
    /// Dials every paired phone that may use the LAN (not <see cref="ProbeLinkMode.Wan"/>), has a LAN key and a
    /// known LAN address, and isn't on the LAN already. Phones found join as links; none takes over a radio in use.
    /// </summary>
    public async Task ScanAsync()
    {
        if (Interlocked.Exchange(ref _scanning, 1) != 0)
            return;
        Changed?.Invoke();
        try
        {
            var targets = _registry.Devices
                .Where(d => !d.Held && d.Mode != ProbeLinkMode.Wan && d.LanKey != null && d.LanAddress != null && !_links.IsOnLan(d.DeviceId))
                .ToList();
            await Task.WhenAll(targets.Select(async device =>
            {
                var result = await DialAsync(device.LanAddress!, userAsked: false, ScanTimeout);
                _scanResults[device.DeviceId] = result;
            }));
        }
        finally
        {
            LastScan = DateTimeOffset.UtcNow;
            Volatile.Write(ref _scanning, 0);
            Changed?.Invoke();
        }
    }
}
