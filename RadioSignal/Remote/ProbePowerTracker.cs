using System;
using System.Collections.Generic;

namespace RadioSignal.Remote
{
    /// <summary>What the desktop shows for a probe's supply.</summary>
    public enum ProbePowerWarning
    {
        /// <summary>Nothing: the supply is fine, the probe has no monitor, or the note was dismissed.</summary>
        None,

        /// <summary>Under-voltage now (or ended less than <see cref="ProbePowerTracker.SettleTime"/> ago).</summary>
        Now,

        /// <summary>It had under-voltage since it started: a quieter note until the probe restarts or it's dismissed.</summary>
        Earlier,
    }

    /// <summary>A probe's supply as the desktop shows it.</summary>
    /// <param name="Since">When the probe's first under-voltage started (local to this desktop's clock).</param>
    /// <param name="Events">How many times it started since the probe did.</param>
    public readonly record struct ProbePowerState(ProbePowerWarning Warning, DateTime? Since, int Events);

    /// <summary>
    /// Turns the supply flags probes report (<see cref="ProbeDeviceStatus"/>) into what the desktop shows, per probe:
    /// <list type="bullet">
    /// <item>The full warning while under-voltage lasts, and for <see cref="SettleTime"/> after, so a flapping supply
    /// doesn't make it blink.</item>
    /// <item>Then a quieter "had under-voltage" note, until the probe restarts (its count resets) or the user
    /// dismisses it.</item>
    /// <item>A new event after a dismissal shows the full warning again.</item>
    /// </list>
    /// Thread-safe; the clock is passed in so tests can drive it.
    /// </summary>
    public sealed class ProbePowerTracker
    {
        /// <summary>How long the alarm must stay off before the warning turns into the quieter note.</summary>
        public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

        private sealed class Entry
        {
            public bool Now;
            public DateTime? OffSince;
            public int Events;
            public DateTime? Since;
            public int DismissedAt = -1; // the event count when the user dismissed the note
            public bool Showing; // the full warning is showing (so a flap within the settle time isn't a new start)
        }

        private readonly Dictionary<string, Entry> _probes = new();
        private readonly object _gate = new();

        /// <summary>
        /// Takes a probe's latest report. Returns true when the full warning starts showing (not when it already was):
        /// the moment to raise a notice.
        /// </summary>
        public bool Update(string deviceId, ProbeDeviceStatus status, DateTime nowUtc)
        {
            lock (_gate)
            {
                if (!_probes.TryGetValue(deviceId, out var entry))
                    _probes[deviceId] = entry = new Entry();

                Settle(entry, nowUtc);

                // The probe restarted (its count went back, or it has none): its history starts over
                if (status.UnderVoltageEvents < entry.Events || !status.UnderVoltageSinceStart)
                {
                    entry.Events = 0;
                    entry.Since = null;
                    entry.DismissedAt = -1;
                }
                if (status.UnderVoltageSinceStart)
                {
                    // The probe's own time of its first event; kept, so the clock skew of each report doesn't move it
                    if (entry.Since == null)
                        entry.Since = status.FirstUnderVoltage ?? nowUtc;
                    entry.Events = Math.Max(status.UnderVoltageEvents, 1);
                }

                bool wasNow = entry.Now;
                entry.Now = status.UnderVoltageNow;
                if (entry.Now)
                    entry.OffSince = null;
                else if (wasNow)
                    entry.OffSince = nowUtc;

                if (entry.Now && !entry.Showing)
                {
                    entry.Showing = true;
                    return true;
                }
                return false;
            }
        }

        /// <summary>What to show for a probe now.</summary>
        public ProbePowerState StateOf(string deviceId, DateTime nowUtc)
        {
            lock (_gate)
            {
                if (!_probes.TryGetValue(deviceId, out var entry))
                    return default;
                Settle(entry, nowUtc);
                if (entry.Showing)
                    return new ProbePowerState(ProbePowerWarning.Now, entry.Since, entry.Events);
                if (entry.Events > 0 && entry.DismissedAt != entry.Events)
                    return new ProbePowerState(ProbePowerWarning.Earlier, entry.Since, entry.Events);
                return new ProbePowerState(ProbePowerWarning.None, entry.Since, entry.Events);
            }
        }

        /// <summary>The full warning ends once the alarm has been off for <see cref="SettleTime"/>.</summary>
        private static void Settle(Entry entry, DateTime nowUtc)
        {
            if (entry.Showing && !entry.Now && (entry.OffSince is not { } off || nowUtc - off >= SettleTime))
                entry.Showing = false;
        }

        /// <summary>Hides a probe's "had under-voltage" note until its next event.</summary>
        public void Dismiss(string deviceId)
        {
            lock (_gate)
            {
                if (_probes.TryGetValue(deviceId, out var entry))
                    entry.DismissedAt = entry.Events;
            }
        }

        /// <summary>Forgets a probe (unpaired).</summary>
        public void Forget(string deviceId)
        {
            lock (_gate)
                _probes.Remove(deviceId);
        }
    }
}
