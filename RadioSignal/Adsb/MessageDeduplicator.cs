using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// Merges what several receivers hear. Two radios on the same link decode the same transmission. They get
    /// identical bytes, at times that differ by no more than the radios' buffering. The first copy goes to the
    /// tracker; a later copy within <see cref="WindowSeconds"/> is a duplicate.
    /// <para>
    /// Each receiver's own messages (the ones no other radio heard) are counted, which shows what each radio or
    /// antenna adds. Real repeats of identical content (an all-call reply every second) are much further apart
    /// than the window.
    /// </para>
    /// <para>Not thread-safe: the caller serialises it (the receivers share the tracker's lock).</para>
    /// </summary>
    public sealed class MessageDeduplicator
    {
        private readonly Dictionary<ulong, (double Time, int Receiver)> _seen = new();
        private readonly Dictionary<int, long> _unique = new();
        private readonly Dictionary<int, long> _total = new();
        private double _lastPurge;

        /// <summary>Copies further apart than this are separate transmissions, seconds.</summary>
        public double WindowSeconds { get; set; } = 0.15;

        /// <summary>True if this message is a copy of one another receiver (or this one) already delivered.</summary>
        public bool IsDuplicate(ModeSMessage m)
        {
            ulong key = Hash(m.Bytes, m.Link);
            _total[m.Receiver] = _total.GetValueOrDefault(m.Receiver) + 1;
            if (m.TimeSeconds - _lastPurge > 2) Purge(m.TimeSeconds);
            if (_seen.TryGetValue(key, out var was) && Math.Abs(m.TimeSeconds - was.Time) <= WindowSeconds)
            {
                // Heard twice: it is not the first receiver's alone after all
                if (was.Receiver != m.Receiver && was.Receiver >= 0)
                {
                    _unique[was.Receiver] = _unique.GetValueOrDefault(was.Receiver) - 1;
                    _seen[key] = (was.Time, -1);
                }
                return true;
            }
            _seen[key] = (m.TimeSeconds, m.Receiver);
            _unique[m.Receiver] = _unique.GetValueOrDefault(m.Receiver) + 1;
            return false;
        }

        /// <summary>Messages only this receiver heard, so far.</summary>
        public long UniqueFrom(int receiver) => _unique.GetValueOrDefault(receiver);

        /// <summary>Messages this receiver decoded, so far (copies included).</summary>
        public long TotalFrom(int receiver) => _total.GetValueOrDefault(receiver);

        private void Purge(double now)
        {
            _lastPurge = now;
            List<ulong>? old = null;
            foreach (var (key, v) in _seen)
                if (now - v.Time > WindowSeconds * 4) (old ??= new()).Add(key);
            if (old != null) foreach (var key in old) _seen.Remove(key);
        }

        private static ulong Hash(byte[] bytes, AdsbLinks link)
        {
            ulong h = 14695981039346656037UL ^ (ulong)link;
            foreach (byte b in bytes) { h ^= b; h *= 1099511628211UL; }
            return h;
        }
    }
}
