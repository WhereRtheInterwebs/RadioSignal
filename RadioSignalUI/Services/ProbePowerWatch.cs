using System;
using System.Threading;
using RadioSignal;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// Watches the supply of every connected probe that reports one (a Raspberry Pi's <c>rpi_volt</c> monitor), for the
/// Probes page, the home page's radio status and a notice when under-voltage starts. Dismissals are kept here, per
/// probe, for the life of the desktop.
/// </summary>
public sealed class ProbePowerWatch : IDisposable
{
    public const string Advice = "Under-voltage: the board slows to half speed. Use a 5.1 V 2.5 A supply and put radios on a powered hub.";

    private readonly ProbeDeviceRegistry _registry;
    private readonly RadioPipeline _radio;
    private readonly ProbePowerTracker _tracker = new();
    private readonly Timer _timer;
    private int _polling;

    public ProbePowerWatch(ProbeDeviceRegistry registry, RadioPipeline radio)
    {
        _registry = registry;
        _radio = radio;
        registry.DeviceRemoved += _tracker.Forget;
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Raised (on a pool thread) when under-voltage starts on a probe: its device id and name. At most once per probe
    /// every <see cref="NoticeEvery"/>: a supply that dips every half minute (a HackRF on a Pi 3's own USB) would
    /// otherwise pop it up again each time. The Probes page still shows each start.
    /// </summary>
    public event Action<string, string>? UnderVoltageStarted;

    public static readonly TimeSpan NoticeEvery = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _noticed = new();

    /// <summary>Raised when what a probe shows may have changed.</summary>
    public event Action? Changed;

    public ProbePowerState StateOf(string deviceId) => _tracker.StateOf(deviceId, DateTime.UtcNow);

    /// <summary>The note for a probe's supply, or null when there's nothing to show.</summary>
    public string? NoteOf(string deviceId) => StateOf(deviceId) switch
    {
        { Warning: ProbePowerWarning.Now } => Advice,
        { Warning: ProbePowerWarning.Earlier } s => $"Had under-voltage since {Since(s.Since)} ({s.Events} {(s.Events == 1 ? "time" : "times")})",
        _ => null,
    };

    public void Dismiss(string deviceId)
    {
        _tracker.Dismiss(deviceId);
        Changed?.Invoke();
    }

    private static string Since(DateTime? utc)
    {
        if (utc is not { } since)
            return "earlier";
        var local = since.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("MMM d HH:mm");
    }

    private ProbePowerWarning[] _shown = Array.Empty<ProbePowerWarning>();

    private void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
            return;
        try
        {
            var now = DateTime.UtcNow;
            var devices = _registry.Devices;
            var shown = new ProbePowerWarning[devices.Count];
            bool changed = shown.Length != _shown.Length;
            for (int i = 0; i < devices.Count; i++)
            {
                var device = devices[i];
                var link = _radio.ProbeLinkOf(device.DeviceId) ?? _radio.ProbeWithoutRadio(device.DeviceId);
                if (link?.DeviceStatus is { } status && _tracker.Update(device.DeviceId, status, now))
                {
                    Console.WriteLine($"[Probe] {device.Name}: {Advice}");
                    if (!_noticed.TryGetValue(device.DeviceId, out var noticed) || now - noticed >= NoticeEvery)
                    {
                        _noticed[device.DeviceId] = now;
                        try { UnderVoltageStarted?.Invoke(device.DeviceId, device.Name); } catch { }
                    }
                }
                shown[i] = _tracker.StateOf(device.DeviceId, now).Warning;
                changed |= !changed && shown[i] != _shown[i];
            }
            _shown = shown;
            if (changed)
                Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Probe] Supply watch: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    public void Dispose() => _timer.Dispose();
}
