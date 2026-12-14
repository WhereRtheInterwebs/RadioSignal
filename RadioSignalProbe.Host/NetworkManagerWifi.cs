using System.Diagnostics;
using System.Text;
using RadioSignal.Remote;
using Tmds.DBus.Protocol;

namespace RadioSignalProbe.Host;

/// <summary>
/// Wi-Fi through NetworkManager (Raspberry Pi OS, Armbian and most desktops use it): scanning, the saved networks,
/// adding and removing them. Reads go through <c>nmcli</c>; a new network is added over D-Bus, so its password never
/// shows on a command line. The service's user needs NetworkManager's permission (the install script adds a polkit
/// rule for it).
/// </summary>
internal sealed class NetworkManagerWifi
{
    private const string Service = "org.freedesktop.NetworkManager";

    /// <summary>The priority the first network gets; each one added later gets one more, so the newest wins a tie.</summary>
    private const int BasePriority = 10;

    private readonly Action<string> _log;

    public NetworkManagerWifi(Action<string> log) => _log = log;

    /// <summary>Wi-Fi networks in range, strongest first, one entry per name.</summary>
    public async Task<List<ProbeWifiNetwork>> ScanAsync(CancellationToken cancellationToken)
    {
        var saved = (await SavedAsync(cancellationToken)).Select(s => s.Ssid).ToHashSet(StringComparer.Ordinal);
        string output = await NmcliAsync(cancellationToken, "-t", "-f", "SSID,SIGNAL,SECURITY", "device", "wifi", "list", "--rescan", "yes");
        var networks = new Dictionary<string, ProbeWifiNetwork>(StringComparer.Ordinal);
        foreach (string line in Lines(output))
        {
            var fields = SplitTerse(line);
            if (fields.Count < 3 || fields[0].Length == 0)
                continue; // a hidden network: no name to show
            int.TryParse(fields[1], out int signal);
            bool secured = fields[2].Length > 0 && fields[2] != "--";
            if (!networks.TryGetValue(fields[0], out var known) || known.Signal < signal)
                networks[fields[0]] = new ProbeWifiNetwork(fields[0], signal, secured, saved.Contains(fields[0]));
        }
        return networks.Values.OrderByDescending(n => n.Signal).ToList();
    }

    /// <summary>The saved Wi-Fi networks, highest priority first.</summary>
    public async Task<List<ProbeWifiSaved>> SavedAsync(CancellationToken cancellationToken)
    {
        var result = new List<ProbeWifiSaved>();
        foreach (var connection in await WifiConnectionsAsync(cancellationToken))
            result.Add(new ProbeWifiSaved(connection.Ssid, connection.Priority, connection.Active));
        return result.OrderByDescending(s => s.Priority).ThenBy(s => s.Ssid, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Saves a network (replacing a saved one of the same name) so the probe joins it by itself, above the networks
    /// saved before it unless <paramref name="priority"/> says otherwise. Joins it now when no Wi-Fi is up.
    /// </summary>
    public async Task AddAsync(string ssid, string? password, int? priority, bool hidden, CancellationToken cancellationToken)
    {
        byte[] ssidBytes = Encoding.UTF8.GetBytes(ssid);
        if (ssidBytes.Length is 0 or > 32)
            throw new ProbeSetupException("A Wi-Fi network name is 1 to 32 bytes.");
        if (!string.IsNullOrEmpty(password) && password.Length is < 8 or > 63)
            throw new ProbeSetupException("A WPA password is 8 to 63 characters.");

        var existing = await WifiConnectionsAsync(cancellationToken);
        int newPriority = priority ?? Math.Max(BasePriority, existing.Count == 0 ? BasePriority : existing.Max(c => c.Priority) + 1);
        foreach (var old in existing.Where(c => c.Ssid == ssid))
            await NmcliAsync(cancellationToken, "connection", "delete", "uuid", old.Uuid);

        string uuid = Guid.NewGuid().ToString();
        var connection = new Dictionary<string, VariantValue>
        {
            ["id"] = $"{ssid} (RadioSignal)",
            ["uuid"] = uuid,
            ["type"] = "802-11-wireless",
            ["autoconnect"] = VariantValue.Bool(true),
            ["autoconnect-priority"] = VariantValue.Int32(newPriority),
        };
        var wireless = new Dictionary<string, VariantValue>
        {
            ["ssid"] = VariantValue.Array(ssidBytes),
            ["mode"] = "infrastructure",
            ["hidden"] = VariantValue.Bool(hidden),
        };
        var sections = new List<(string, Dictionary<string, VariantValue>)>
        {
            ("connection", connection),
            ("802-11-wireless", wireless),
            ("ipv4", new Dictionary<string, VariantValue> { ["method"] = "auto" }),
            ("ipv6", new Dictionary<string, VariantValue> { ["method"] = "auto" }),
        };
        if (!string.IsNullOrEmpty(password))
        {
            sections.Add(("802-11-wireless-security", new Dictionary<string, VariantValue>
            {
                ["key-mgmt"] = "wpa-psk",
                ["psk"] = password,
            }));
        }

        using (var bus = new DBusConnection(DBusAddress.System!))
        {
            await bus.ConnectAsync();
            await bus.CallMethodAsync(AddConnection(bus, sections));
        }
        _log($"Wi-Fi: saved \"{ssid}\" (priority {newPriority})");

        // Join it now if the probe has no Wi-Fi up (else NetworkManager moves over by itself when that one drops)
        if (!existing.Any(c => c.Active))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await NmcliAsync(CancellationToken.None, "--wait", "45", "connection", "up", "uuid", uuid);
                    _log($"Wi-Fi: joined \"{ssid}\"");
                }
                catch (Exception ex)
                {
                    _log($"Wi-Fi: couldn't join \"{ssid}\" yet: {ex.Message}");
                }
            });
        }
    }

    private static MessageBuffer AddConnection(DBusConnection bus, List<(string Name, Dictionary<string, VariantValue> Settings)> sections)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, "/org/freedesktop/NetworkManager/Settings", "org.freedesktop.NetworkManager.Settings",
            "AddConnection", "a{sa{sv}}");
        var outer = writer.WriteDictionaryStart();
        foreach (var (name, settings) in sections)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(name);
            writer.WriteDictionary(settings);
        }
        writer.WriteDictionaryEnd(outer);
        return writer.CreateMessage();
    }

    /// <summary>Forgets every saved network with this name. False when there was none.</summary>
    public async Task<bool> RemoveAsync(string ssid, CancellationToken cancellationToken)
    {
        bool any = false;
        foreach (var connection in (await WifiConnectionsAsync(cancellationToken)).Where(c => c.Ssid == ssid))
        {
            try
            {
                await NmcliAsync(cancellationToken, "connection", "delete", "uuid", connection.Uuid);
            }
            catch (ProbeSetupException ex)
            {
                // Deleting the active network makes NetworkManager (with netplan, on Raspberry Pi OS) reload its
                // profiles, so the delete can report "no such connection profile" for one that is in fact gone
                await Task.Delay(1000, cancellationToken);
                if ((await WifiConnectionsAsync(cancellationToken)).Any(c => c.Uuid == connection.Uuid))
                    throw new ProbeSetupException($"NetworkManager didn't forget \"{ssid}\": {ex.Message}");
            }
            any = true;
        }
        if (any)
            _log($"Wi-Fi: forgot \"{ssid}\"");
        return any;
    }

    /// <summary>The Wi-Fi network the probe is on now, or null.</summary>
    public async Task<string?> CurrentSsidAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await WifiConnectionsAsync(cancellationToken)).FirstOrDefault(c => c.Active)?.Ssid;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record WifiConnection(string Uuid, string Ssid, int Priority, bool Active);

    private async Task<List<WifiConnection>> WifiConnectionsAsync(CancellationToken cancellationToken)
    {
        string list = await NmcliAsync(cancellationToken, "-t", "-f", "UUID,TYPE,AUTOCONNECT-PRIORITY,ACTIVE", "connection", "show");
        var result = new List<WifiConnection>();
        foreach (string line in Lines(list))
        {
            var fields = SplitTerse(line);
            if (fields.Count < 4 || fields[1] != "802-11-wireless")
                continue;
            int.TryParse(fields[2], out int priority);
            string ssid;
            try
            {
                ssid = (await NmcliAsync(cancellationToken, "-g", "802-11-wireless.ssid", "connection", "show", "uuid", fields[0])).TrimEnd('\n', '\r');
            }
            catch (ProbeSetupException)
            {
                continue; // deleted (or reloaded) between the list and this query
            }
            result.Add(new WifiConnection(fields[0], ssid, priority, fields[3] == "yes"));
        }
        return result;
    }

    private static IEnumerable<string> Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'));

    /// <summary>One line of <c>nmcli -t</c>: fields split on ':', with "\:" and "\\" unescaped.</summary>
    internal static List<string> SplitTerse(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && i + 1 < line.Length)
                current.Append(line[++i]);
            else if (c == ':')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }

    private static async Task<string> NmcliAsync(CancellationToken cancellationToken, params string[] args)
    {
        var start = new ProcessStartInfo("nmcli")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["LC_ALL"] = "C";
        using var process = Process.Start(start) ?? throw new ProbeSetupException("nmcli didn't start.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            string error = (await stderr).Trim();
            throw new ProbeSetupException(error.Length > 0 ? error.Replace("Error: ", "") : $"nmcli failed ({process.ExitCode}).");
        }
        return await stdout;
    }
}
