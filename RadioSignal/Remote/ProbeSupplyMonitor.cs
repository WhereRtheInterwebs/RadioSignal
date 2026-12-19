using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Watches a Raspberry Pi's supply monitor (the <c>rpi_volt</c> hwmon) for under-voltage. Under 4.63 V the
    /// firmware holds the ARM clock at 600 MHz, half a Pi 3's speed, while cpufreq still reports 1200 MHz, so nothing
    /// else on the board shows it. A HackRF on a Pi 3's own USB ports is enough to cause it.
    /// <para>
    /// <c>in0_lcrit_alarm</c> is readable without root. A board without the sensor (a PC, other boards) has no
    /// <see cref="Status"/>: it reports nothing.
    /// </para>
    /// </summary>
    public sealed class ProbeSupplyMonitor : IDisposable
    {
        public static readonly TimeSpan DefaultPoll = TimeSpan.FromSeconds(2);

        private readonly string? _alarmPath;
        private readonly Func<DateTime> _clock;
        private readonly Action<string>? _log;
        private readonly object _gate = new();
        private Timer? _timer;
        private bool _now;
        private int _events;
        private DateTime? _first;

        /// <param name="hwmonRoot">Where the hwmon devices are (<c>/sys/class/hwmon</c>; another folder in tests).</param>
        public ProbeSupplyMonitor(string hwmonRoot = "/sys/class/hwmon", Action<string>? log = null, Func<DateTime>? clock = null)
        {
            _log = log;
            _clock = clock ?? (() => DateTime.UtcNow);
            _alarmPath = FindAlarm(hwmonRoot);
        }

        /// <summary>True when the board has a supply monitor to watch.</summary>
        public bool HasSensor => _alarmPath != null;

        /// <summary>Raised (on the poll thread) when under-voltage starts or ends.</summary>
        public event Action? Changed;

        /// <summary>The supply state so far, or null on a board without the sensor.</summary>
        public ProbeDeviceStatus? Status
        {
            get
            {
                if (_alarmPath == null)
                    return null;
                lock (_gate)
                {
                    var flags = (_now ? ProbePowerFlags.UnderVoltageNow : 0) | (_events > 0 ? ProbePowerFlags.UnderVoltageSinceStart : 0);
                    return new ProbeDeviceStatus(-1, false, flags, _events, _first);
                }
            }
        }

        /// <summary>Polls the sensor every <paramref name="every"/> (2 s by default) until disposed. Does nothing without one.</summary>
        public void Start(TimeSpan? every = null)
        {
            if (_alarmPath == null || _timer != null)
                return;
            Poll();
            var period = every ?? DefaultPoll;
            _timer = new Timer(_ => Poll(), null, period, period);
        }

        /// <summary>Reads the alarm once and updates the state.</summary>
        public void Poll()
        {
            if (_alarmPath == null)
                return;
            string? alarm;
            try { alarm = File.ReadAllText(_alarmPath).Trim(); }
            catch (Exception) { return; } // a read that fails changes nothing
            bool now = alarm == "1";
            int events;
            lock (_gate)
            {
                if (now == _now)
                    return;
                _now = now;
                if (now)
                {
                    _events++;
                    _first ??= _clock();
                }
                events = _events;
            }
            _log?.Invoke(now
                ? $"Under-voltage: the board slows to half speed (event {events} since the probe started). Use a 5.1 V 2.5 A supply and put radios on a powered hub."
                : "The supply is back above the under-voltage threshold");
            try { Changed?.Invoke(); } catch { }
        }

        private static string? FindAlarm(string hwmonRoot)
        {
            try
            {
                if (!Directory.Exists(hwmonRoot))
                    return null;
                foreach (string hwmon in Directory.EnumerateDirectories(hwmonRoot).OrderBy(d => d, StringComparer.Ordinal))
                {
                    string name = Path.Combine(hwmon, "name");
                    string alarm = Path.Combine(hwmon, "in0_lcrit_alarm");
                    if (File.Exists(name) && File.ReadAllText(name).Trim() == "rpi_volt" && File.Exists(alarm))
                        return alarm;
                }
            }
            catch (Exception)
            {
                // No readable sensor: nothing to report
            }
            return null;
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
