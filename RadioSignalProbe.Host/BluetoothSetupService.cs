using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <summary>
/// Offers Bluetooth LE setup for as long as the probe runs (Linux with BlueZ only): an unpaired probe takes its setup
/// code, a paired one only its desktop. Comes back by itself after bluetoothd restarts. Off with --no-bluetooth.
/// </summary>
internal sealed class BluetoothSetupService : BackgroundService
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    private readonly ProbeHostOptions _options;
    private readonly ProbeHostState _state;
    private readonly ILogger _logger;

    public BluetoothSetupService(ProbeHostOptions options, ProbeHostState state, ILogger<BluetoothSetupService> logger)
    {
        _options = options;
        _state = state;
        _logger = logger;
    }

    private void Log(string line) => _logger.LogInformation("{Line}", line);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux() || !_options.Bluetooth)
            return;
        await Task.Yield();

        var store = new ProbeHostStore(_options.DataDirectory);
        var handler = new ProbeSetupHandler(_options, store, _state, new NetworkManagerWifi(Log), new WifiCountry(store.Directory, Log), Log);
        var server = new ProbeSetupServer(handler, log: Log);

        string? lastError = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var gatt = new BlueZSetupGatt(server, _options.BluetoothAdapter, Log);
            try
            {
                await gatt.StartAsync();
                lastError = null;
                Log($"Bluetooth setup is on ({_options.BluetoothAdapter}, advertised as \"{ProbeSetupGatt.AdvertisedName}\"; " +
                    (store.SetupCode != null ? "an unpaired probe asks for its setup code)." : "no setup code: anyone in range can set up an unpaired probe)."));
                var stopped = new TaskCompletionSource();
                using (stoppingToken.Register(() => stopped.TrySetResult()))
                    await Task.WhenAny(gatt.Disconnected, stopped.Task);
                if (stoppingToken.IsCancellationRequested)
                    return;
                Log("Bluetooth: lost the D-Bus connection; starting again.");
            }
            catch (Exception ex)
            {
                string message = ex.Message;
                if (message != lastError)
                {
                    lastError = message;
                    _logger.LogWarning("{Line}", IsBlocked()
                        ? $"Bluetooth setup isn't available: Bluetooth is turned off (rfkill). Turn it on with: sudo rfkill unblock bluetooth. Trying again every {Retry.TotalSeconds:0} s."
                        : $"Bluetooth setup isn't available: {message}. Trying again every {Retry.TotalSeconds:0} s (is bluetoothd running?)");
                }
            }
            try { await Task.Delay(Retry, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>True when the kernel has Bluetooth soft- or hard-blocked (Raspberry Pi OS ships it soft-blocked).</summary>
    private static bool IsBlocked()
    {
        try
        {
            foreach (string dir in Directory.EnumerateDirectories("/sys/class/rfkill"))
            {
                if (File.ReadAllText(Path.Combine(dir, "type")).Trim() == "bluetooth" &&
                    (File.ReadAllText(Path.Combine(dir, "soft")).Trim() == "1" || File.ReadAllText(Path.Combine(dir, "hard")).Trim() == "1"))
                    return true;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return false;
    }
}
