using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <summary>
/// Answers Bluetooth setup requests (<see cref="ProbeSetupServer"/> has already checked who is asking): Wi-Fi, the
/// desktop's pairing invite, status, unpair.
/// </summary>
internal sealed class ProbeSetupHandler : IProbeSetupHandler
{
    private readonly ProbeHostOptions _options;
    private readonly ProbeHostStore _store;
    private readonly ProbeHostState _state;
    private readonly NetworkManagerWifi _wifi;
    private readonly WifiCountry _country;
    private readonly Action<string> _log;

    public ProbeSetupHandler(ProbeHostOptions options, ProbeHostStore store, ProbeHostState state, NetworkManagerWifi wifi, WifiCountry country, Action<string> log)
    {
        _options = options;
        _store = store;
        _state = state;
        _wifi = wifi;
        _country = country;
        _log = log;
    }

    private static string Version =>
        typeof(ProbeSetupHandler).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    public ProbeSetupAbout About()
    {
        var paired = _store.Load();
        bool hasCode = _store.SetupCode != null;
        return new ProbeSetupAbout(_store.DeviceId, _options.DeviceName, paired != null, paired?.ServerId, paired?.ServerName,
            paired == null && hasCode, 0, Version, Open: paired == null && !hasCode);
    }

    public string? SetupCode => _store.Load() == null ? _store.SetupCode : null;

    public string? OwnerKey(string serverId) =>
        _store.Load() is { } paired && paired.ServerId == serverId && !string.IsNullOrEmpty(paired.LanKey) ? paired.LanKey : null;

    public async Task<ProbeSetupReply> HandleAsync(ProbeSetupRequest request, bool owner, CancellationToken cancellationToken)
    {
        try
        {
            switch (request.Op)
            {
                case "status":
                    return new ProbeSetupReply(true, Status: await StatusAsync(cancellationToken));

                case "scan":
                    return new ProbeSetupReply(true, Networks: await _wifi.ScanAsync(cancellationToken));

                case "wifi-list":
                    return new ProbeSetupReply(true, Saved: await _wifi.SavedAsync(cancellationToken));

                case "wifi-add":
                    if (string.IsNullOrEmpty(request.Ssid))
                        return new ProbeSetupReply(false, "Which network?");
                    if (!string.IsNullOrWhiteSpace(request.Country))
                        await _country.SetAsync(request.Country, cancellationToken); // first: Wi-Fi may be off until it is set
                    await _wifi.AddAsync(request.Ssid, request.Password, request.Priority, request.Hidden, cancellationToken);
                    return new ProbeSetupReply(true, Saved: await _wifi.SavedAsync(cancellationToken));

                case "wifi-remove":
                    if (string.IsNullOrEmpty(request.Ssid))
                        return new ProbeSetupReply(false, "Which network?");
                    if (!await _wifi.RemoveAsync(request.Ssid, cancellationToken))
                        return new ProbeSetupReply(false, $"\"{request.Ssid}\" isn't saved.");
                    return new ProbeSetupReply(true, Saved: await _wifi.SavedAsync(cancellationToken));

                case "pair":
                    if (!ProbeInvite.TryParse(request.Invite, out var invite))
                        return new ProbeSetupReply(false, "That isn't a pairing invite.");
                    if (_store.Load() is { } current && current.ServerId != invite.ServerId)
                        return new ProbeSetupReply(false, $"This probe is paired with {current.ServerName}. Unpair it first.");
                    _store.SetPendingInvite(invite);
                    _state.Pairing = $"Invite from {invite.ServerName} received";
                    _log($"Bluetooth: pairing invite from {invite.ServerName} ({invite.Address})");
                    _state.PokeService();
                    return new ProbeSetupReply(true, Status: await StatusAsync(cancellationToken));

                case "unpair":
                    if (_store.Load() is not { } paired)
                        return new ProbeSetupReply(true, Status: await StatusAsync(cancellationToken));
                    _store.Clear();
                    _store.ClearPendingInvite();
                    _log($"Bluetooth: {paired.ServerName} unpaired this probe; it takes its setup code again.");
                    _ = Task.Run(() => ProbePairingClient.UnpairAsync(paired)); // tell the desktop's registry too, if reachable
                    _state.PokeService();
                    return new ProbeSetupReply(true, Status: await StatusAsync(cancellationToken));

                default:
                    return new ProbeSetupReply(false, $"Unknown request \"{request.Op}\" (is the desktop newer than this probe?).");
            }
        }
        catch (ProbeSetupException ex)
        {
            return new ProbeSetupReply(false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"Bluetooth: {request.Op} failed: {ex.Message}");
            return new ProbeSetupReply(false, ex.Message);
        }
    }

    private async Task<ProbeSetupStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var paired = _store.Load();
        string? ssid = await _wifi.CurrentSsidAsync(cancellationToken);
        var networks = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var v4 = nic.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (v4 == null)
                continue;
            bool wireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || nic.Name.StartsWith("wl", StringComparison.Ordinal);
            networks.Add($"{nic.Name} {v4.Address}{(wireless && ssid != null ? $" ({ssid})" : "")}");
        }
        return new ProbeSetupStatus(_store.DeviceId, _options.DeviceName, paired?.ServerName, paired?.ServerId,
            paired != null ? null : _state.Pairing, LanAddress.For(ProbeProtocol.DefaultPort), networks, _state.Radio,
            await _country.CurrentAsync(cancellationToken));
    }
}
