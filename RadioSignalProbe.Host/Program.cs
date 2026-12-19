using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using RadioSignalProbe.Host;

// radiosignal-probe [run] | pair <link> | pair <address> <code> | unpair | status | setup-code [new|off] | bench [test]
//   [--data DIR] [--name NAME] [--serial S] [--ignore-trust] [--no-bluetooth] [--hci ADAPTER]

string? data = null, name = null, serial = null;
bool ignoreTrust = false, bluetooth = Environment.GetEnvironmentVariable("RADIOSIGNAL_PROBE_BLUETOOTH") != "0";
string hci = Environment.GetEnvironmentVariable("RADIOSIGNAL_PROBE_HCI") is { Length: > 0 } h ? h : "hci0";
var words = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{arg} needs a value.");
    switch (arg)
    {
        case "--data": data = Value(); break;
        case "--name": name = Value(); break;
        case "--serial": serial = Value(); break;
        case "--ignore-trust": ignoreTrust = true; break;
        case "--no-bluetooth": bluetooth = false; break;
        case "--hci": hci = Value(); break;
        case "-h" or "--help" or "help": return Usage(0);
        default:
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"Unknown option {arg}.");
                return Usage(2);
            }
            words.Add(arg);
            break;
    }
}

var options = new ProbeHostOptions(
    data ?? ProbeHostStore.DefaultDirectory(),
    name ?? (Environment.GetEnvironmentVariable("RADIOSIGNAL_PROBE_NAME") is { Length: > 0 } n ? n : Environment.MachineName),
    serial ?? Environment.GetEnvironmentVariable("RADIOSIGNAL_PROBE_SERIAL"),
    Bluetooth: bluetooth, BluetoothAdapter: hci);

string command = words.Count > 0 ? words[0].ToLowerInvariant() : "run";
try
{
    return command switch
    {
        "run" => Run(args, options),
        "pair" when words.Count >= 2 && ProbeCodePake.Normalize(string.Concat(words.Skip(1))) is { Length: 6 } typed &&
                    words.Skip(1).All(w => w.All(c => char.IsAsciiDigit(c) || c is ' ' or '-'))
            => await PairByCode(options, typed),
        "pair" when words.Count is 2 or 3 => await Pair(options, words[1], words.Count == 3 ? words[2] : null, ignoreTrust),
        "unpair" => await Unpair(options),
        "status" => Status(options),
        "setup-code" when words.Count == 1 || (words.Count == 2 && words[1] is "new" or "off") => SetupCode(options, words.Count == 2 ? words[1] : null),
        "version" => PrintVersion(),
        "bench" => BenchCommand.Run(words, options.Serial),
        // The root update helper (linux/radiosignal-probe-update.sh) checks a staged update with the installed binary
        "verify-update" when words.Count == 3 => ProbeUpdater.VerifyStaged(words[1], words[2]),
        _ => Usage(2),
    };
}
catch (UnauthorizedAccessException ex)
{
    Console.Error.WriteLine($"{ex.Message}\nThe data folder belongs to the service: run this as administrator (Windows) or as the service's user, e.g. sudo -u radiosignal-probe (Linux).");
    return 1;
}

static int Run(string[] args, ProbeHostOptions options)
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "RadioSignalProbe");
    builder.Services.AddSystemd();
    if (!Microsoft.Extensions.Hosting.Systemd.SystemdHelpers.IsSystemdService())
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
            o.ColorBehavior = LoggerColorBehavior.Default;
        });
    bool interactive = !Microsoft.Extensions.Hosting.Systemd.SystemdHelpers.IsSystemdService() &&
        !Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService() && !Console.IsInputRedirected;
    builder.Services.AddSingleton(options with { Interactive = interactive });
    builder.Services.AddSingleton<ProbeHostState>();
    builder.Services.AddHostedService<ProbeHostService>();
    builder.Services.AddHostedService<BluetoothSetupService>();
    builder.Build().Run();
    return 0;
}

static async Task<int> Pair(ProbeHostOptions options, string linkOrAddress, string? code, bool ignoreTrust)
{
    var store = new ProbeHostStore(options.DataDirectory);
    string address, label;
    string? serverId = null, keyPin = null;
    ProbeInvite? invite = null;
    if (code == null)
    {
        if (!ProbeInvite.TryParse(linkOrAddress, out var parsed))
        {
            Console.Error.WriteLine("That isn't a RadioSignal pairing link. On the desktop, open Probes > Pair a phone and copy the link under the QR code, or pass its address and 6-digit code.");
            return 2;
        }
        invite = parsed;
        (address, code, serverId, keyPin) = (parsed.Address, parsed.Code, parsed.ServerId, parsed.KeyPin);
        label = string.IsNullOrEmpty(parsed.ServerName) ? parsed.Address : parsed.ServerName;
    }
    else
    {
        address = label = linkOrAddress;
    }

    // If the desktop's address can't be reached from here, the desktop can finish the pairing over the LAN: it dials
    // this machine's LAN port while its Probes page shows the code. Not possible while the service holds the port.
    var lanPaired = new TaskCompletionSource<PairedDesktop>(TaskCreationOptions.RunContinuationsAsynchronously);
    ProbeLanResponder? responder = null;
    if (invite is { PairingSecret.Length: > 0 })
    {
        responder = new ProbeLanResponder(store.DeviceId, options.DeviceName, () => null, log: m => Console.WriteLine($"[lan] {m}"))
        {
            PendingInvite = () => invite,
            StorePairing = store.Save,
        };
        responder.PairedOverLan += paired => lanPaired.TrySetResult(paired);
        try
        {
            responder.Start();
        }
        catch (Exception)
        {
            responder.Dispose();
            responder = null;
        }
    }

    try
    {
        Console.WriteLine($"Pairing \"{options.DeviceName}\" with {label}...");
        try
        {
            var paired = await ProbePairingClient.PairAsync(address, code, store.DeviceId, options.DeviceName, serverId, keyPin, ignoreTrust,
                lanAddress: LanAddress.For(ProbeProtocol.DefaultPort));
            if (lanPaired.Task.IsCompleted)
                paired = lanPaired.Task.Result; // the LAN won the race for the code; that pairing is stored
            else
                store.Save(paired);
            Console.WriteLine($"Paired with {paired.ServerName}. A running probe service picks this up within a few seconds.");
            return 0;
        }
        catch (Exception ex) when (lanPaired.Task.IsCompleted)
        {
            _ = ex; // the LAN pairing finished meanwhile
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex is ProbePairingException ? ex.Message : $"Pairing failed: {ex.Message}");
            if (responder == null)
            {
                if (invite is { PairingSecret.Length: > 0 })
                    Console.Error.WriteLine($"Pairing over the LAN isn't possible either: LAN port {ProbeProtocol.DefaultPort} is in use (stop the probe service and try again).");
                return 1;
            }
            Console.WriteLine($"Waiting for {label} to finish pairing over the LAN: keep its Probes page open (up to {ProbeDeviceRegistry.CodeLifetime.TotalMinutes:0} minutes).");
            var done = await Task.WhenAny(lanPaired.Task, Task.Delay(ProbeDeviceRegistry.CodeLifetime));
            if (done != lanPaired.Task)
            {
                Console.Error.WriteLine("The pairing code expired. Pair a phone again on the desktop and rerun this.");
                return 1;
            }
        }
        Console.WriteLine($"Paired with {lanPaired.Task.Result.ServerName} over the LAN. A running probe service picks this up within a few seconds.");
        return 0;
    }
    finally
    {
        responder?.Dispose();
    }
}

// The desktop dialed this probe (Probes > Connect to a phone on the LAN), found it unpaired and shows a code: the code
// typed here pairs them over the LAN. A running probe service answers for this machine; else this command does.
static async Task<int> PairByCode(ProbeHostOptions options, string code)
{
    var store = new ProbeHostStore(options.DataDirectory);
    var stamp = store.PairingStamp;
    string lan = LanAddress.For(ProbeProtocol.DefaultPort) ?? "this machine's address";

    var paired = new TaskCompletionSource<PairedDesktop>(TaskCreationOptions.RunContinuationsAsynchronously);
    var responder = new ProbeLanResponder(store.DeviceId, options.DeviceName, () => store.Load()?.ServerId, log: _ => { })
    {
        StorePairing = store.Save,
        PendingCode = () => store.PendingCode,
        CodeUsed = _ => store.ClearPendingCode(),
    };
    responder.PairedOverLan += p => paired.TrySetResult(p);
    try
    {
        responder.Start();
    }
    catch (Exception)
    {
        // The port is taken: the probe service (or another copy) is answering. It reads the code from the data folder,
        // unless its probe is running for a paired desktop.
        responder.Dispose();
        responder = null;
        if (store.Load() is { } current)
        {
            Console.Error.WriteLine($"The probe service is running for {current.ServerName}. Run radiosignal-probe unpair first, then pair again.");
            return 1;
        }
    }

    using (responder)
    {
        store.SetPendingCode(code);
        Console.WriteLine($"Code taken. Waiting for the desktop: on its Probes page, under Connect to a phone on the LAN, connect to {lan} " +
            "if it hasn't already (it then asks every few seconds while it shows the code).");
        var deadline = DateTime.UtcNow + ProbeDeviceRegistry.CodeLifetime;
        while (DateTime.UtcNow < deadline)
        {
            if (paired.Task.IsCompleted || store.PairingStamp != stamp)
            {
                var desktop = paired.Task.IsCompleted ? paired.Task.Result : store.Load();
                Console.WriteLine($"Paired with {desktop?.ServerName ?? "the desktop"}. A running probe service picks this up within a few seconds.");
                return 0;
            }
            if (store.PendingCode == null)
            {
                Console.Error.WriteLine("That code didn't match the desktop's. Check the code on its Probes page and run this again.");
                return 1;
            }
            await Task.Delay(500);
        }
        store.ClearPendingCode();
        Console.Error.WriteLine("No desktop asked within 5 minutes; the code has expired. Show a new one on the desktop.");
        return 1;
    }
}

static async Task<int> Unpair(ProbeHostOptions options)
{
    var store = new ProbeHostStore(options.DataDirectory);
    if (store.Load(out string? problem) is not { } paired)
    {
        store.Clear();
        Console.WriteLine(problem ?? "Not paired.");
        return 0;
    }
    store.Clear();
    Console.WriteLine($"Forgot {paired.ServerName}.");
    bool told = await ProbePairingClient.UnpairAsync(paired);
    Console.WriteLine(told ? $"{paired.ServerName} removed this probe too." : $"Couldn't reach {paired.ServerName} to tell it; revoke this probe on its Probes page.");
    return 0;
}

// The optional code a desktop needs to set this probe up over Bluetooth (Probes > Set up a probe over Bluetooth).
// Without one (the default), anyone in range can set up an unpaired probe. "new" makes or replaces it, "off" drops it;
// a running service follows at once.
static int SetupCode(ProbeHostOptions options, string? change)
{
    var store = new ProbeHostStore(options.DataDirectory);
    if (change == "off")
        store.ClearSetupCode();
    else if (change == "new")
        store.NewSetupCode();
    if (store.SetupCode is not { } code)
    {
        Console.WriteLine("No Bluetooth setup code: while unpaired, anyone in Bluetooth range can set this probe up. " +
            "'radiosignal-probe setup-code new' makes one.");
        return 0;
    }
    Console.WriteLine($"Bluetooth setup code: {ProbeHostStore.FormatSetupCode(code)}");
    if (store.Load() is { } paired)
        Console.WriteLine($"This probe is paired with {paired.ServerName}, so it doesn't take the code until it is unpaired.");
    return 0;
}

static int Status(ProbeHostOptions options)
{
    var store = new ProbeHostStore(options.DataDirectory);
    Console.WriteLine($"Name:     {options.DeviceName}");
    Console.WriteLine($"Id:       {store.DeviceId}");
    Console.WriteLine($"Data:     {store.Directory}");
    var paired = store.Load(out string? problem);
    Console.WriteLine($"Paired:   {(paired != null ? $"{paired.ServerName} at {paired.Address}{(paired.LanAddress is { } lan ? $" (LAN {lan})" : "")}" : problem ?? "no")}");
    Console.WriteLine($"LAN:      {LanAddress.For(ProbeProtocol.DefaultPort) ?? "no wired or Wi-Fi address"}");
    if (OperatingSystem.IsLinux())
        Console.WriteLine($"Setup:    {(!options.Bluetooth ? "Bluetooth off" : store.SetupCode is { } code ? $"Bluetooth ({options.BluetoothAdapter}), code {ProbeHostStore.FormatSetupCode(code)}" : "Bluetooth, no setup code (open while unpaired)")}");
    try
    {
        Console.WriteLine($"libhackrf {HackRfDevice.LibraryRelease}");
        using var hackrf = HackRfDevice.OpenFirst();
        Console.WriteLine(hackrf != null ? $"HackRF:   {hackrf.SerialNumber}, firmware {hackrf.FirmwareVersion}" : "HackRF:   none free (not connected, or the probe service has it)");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"HackRF:   {ex.Message}");
    }
    if (!RtlSdrDevice.IsLibraryAvailable)
    {
        Console.WriteLine(OperatingSystem.IsLinux() ? "RTL-SDR:  librtlsdr isn't installed (sudo apt install librtlsdr0)" : "RTL-SDR:  rtlsdr.dll is missing");
    }
    else
    {
        try
        {
            using var rtl = RtlSdrDevice.OpenFirst();
            Console.WriteLine(rtl != null ? $"RTL-SDR:  {rtl.Description}" : "RTL-SDR:  none free (not connected, or the probe service has it)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RTL-SDR:  {ex.Message}");
        }
    }
    return 0;
}

static int PrintVersion()
{
    Console.WriteLine($"{ProbeUpdater.Version} {ProbeUpdater.Runtime}");
    return 0;
}

static int Usage(int code)
{
    Console.WriteLine($"""
        RadioSignal remote probe: streams a HackRF or RTL-SDR to the paired RadioSignal desktop.

          radiosignal-probe [run]                  Run the probe (in a terminal, as a Windows service, or under systemd)
          radiosignal-probe pair "<link>"          Pair with a desktop: Probes > Pair a phone, copy the pairing link
          radiosignal-probe pair <code>            Pair over the LAN: the desktop connects to this probe (Probes > Connect
                                                   to a phone on the LAN) and shows a code; type it here. In a terminal,
                                                   'radiosignal-probe run' also takes the code typed straight in.
          radiosignal-probe pair <address> <code>  Pair with the desktop's address and 6-digit code
          radiosignal-probe unpair                 Forget the desktop (and tell it)
          radiosignal-probe status                 Show the pairing, the LAN address and the radios
          radiosignal-probe setup-code [new|off]   The Bluetooth setup code (Linux), off by default: with one, the
                                                   desktop needs it to set up this probe over Bluetooth
          radiosignal-probe version                This build's version and runtime
        {BenchCommand.Help}
          radiosignal-probe verify-update <dir> <image key>
                                                   (Used by the root update helper) check a staged update's signature

        Options:
          --data <dir>      Data folder (pairing, outbox). Default: %ProgramData%\RadioSignalProbe on Windows,
                            /var/lib/radiosignal-probe on Linux (or ~/.local/share/radiosignal-probe). Env RADIOSIGNAL_PROBE_DATA.
          --name <name>     Name desktops show (default: this computer's name). Env RADIOSIGNAL_PROBE_NAME.
          --serial <s>      Use the HackRF or RTL-SDR whose serial ends with this (default: the first HackRF, else the
                            first RTL-SDR). Env RADIOSIGNAL_PROBE_SERIAL.
          --ignore-trust    pair: accept the desktop's certificate without checking it (testing only).
          --no-bluetooth    run: don't offer Bluetooth setup. Env RADIOSIGNAL_PROBE_BLUETOOTH=0.
          --hci <adapter>   run: the Bluetooth adapter for setup (default hci0). Env RADIOSIGNAL_PROBE_HCI.
        """);
    return code;
}
