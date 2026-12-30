using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;

namespace RadioSignal.TelemetryHub
{
    /// <summary>What one transmission meant: a packet, when it was sent, and how often it was repeated.</summary>
    public sealed class PacketEvent
    {
        internal PacketEvent(PacketCopy first)
        {
            Strongest = first;
            StartUtc = first.StartUtc;
            EndUtc = first.EndUtc;
        }

        public Guid Id { get; } = Guid.NewGuid();

        public string WatchId => Strongest.WatchId;

        public string Protocol => Strongest.Protocol;

        public string Bits => Strongest.Bits;

        public DateTime StartUtc { get; internal set; }

        public DateTime EndUtc { get; internal set; }

        /// <summary>Copies heard so far. It still grows after the event is reported, until it ends.</summary>
        public int Copies => Starts.Count + Forgotten;

        /// <summary>The copy received best: its frequency, strength and burst.</summary>
        public PacketCopy Strongest { get; internal set; }

        public DecodedPacket Packet => Strongest.Packet;

        public bool HasValidChecksum => Strongest.HasValidChecksum;

        public bool IsTrusted { get; internal set; }

        public bool HasEnded { get; internal set; }

        internal List<DateTime> Starts { get; } = new();

        internal int Forgotten { get; set; }
    }

    /// <summary>
    /// Turns copies of packets into events: equal packets less than half a second apart are one. An event is reported once
    /// enough copies were heard to trust it, not when it ends, so that a button acts at once. Not thread-safe.
    /// </summary>
    public sealed class PacketEventGrouper
    {
        public static readonly TimeSpan MaxGap = TimeSpan.FromMilliseconds(500);

        private readonly List<PacketEvent> _open = new();

        /// <summary>
        /// How many copies this event needs before it is trusted. By default one when a checksum proves it right and
        /// two when nothing does, since noise reads as a short packet now and then.
        /// </summary>
        public Func<PacketEvent, int> CopiesNeeded { get; set; } = e => e.HasValidChecksum ? 1 : 2;

        /// <summary>An event has been heard often enough.</summary>
        public Action<PacketEvent>? Trusted { get; set; }

        /// <summary>A trusted event is over: its copies and duration are final.</summary>
        public Action<PacketEvent>? Ended { get; set; }

        /// <summary>Events dropped because too few copies were heard.</summary>
        public long Untrusted { get; private set; }

        public void Add(PacketCopy copy)
        {
            var found = _open.FirstOrDefault(e => e.Protocol == copy.Protocol && e.Bits == copy.Bits
                && copy.StartUtc - e.EndUtc < MaxGap && e.StartUtc - copy.EndUtc < MaxGap);
            if (found == null)
            {
                found = new PacketEvent(copy);
                _open.Add(found);
            }
            else if (copy.SignalDbfs > found.Strongest.SignalDbfs)
            {
                found.Strongest = copy;
            }

            // The same copy comes again from an overlapping channel, or from the next piece of a long burst
            var half = (copy.EndUtc - copy.StartUtc) / 2;
            if (!found.Starts.Any(s => (s - copy.StartUtc).Duration() < half))
            {
                found.Starts.Add(copy.StartUtc);
                if (found.Starts.Count > 256)
                {
                    found.Starts.RemoveAt(0);
                    found.Forgotten++;
                }
            }
            if (copy.StartUtc < found.StartUtc) found.StartUtc = copy.StartUtc;
            if (copy.EndUtc > found.EndUtc) found.EndUtc = copy.EndUtc;

            if (!found.IsTrusted && found.Copies >= Math.Max(1, CopiesNeeded(found)))
            {
                found.IsTrusted = true;
                Trusted?.Invoke(found);
            }
        }

        /// <summary>Ends the events that can't get another copy, now that everything sent before <paramref name="settledUtc"/> is decoded.</summary>
        public void Settle(DateTime settledUtc)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                if (settledUtc - _open[i].EndUtc >= MaxGap)
                    End(i);
            }
        }

        /// <summary>Ends every event: listening stops here.</summary>
        public void Finish()
        {
            for (int i = _open.Count - 1; i >= 0; i--)
                End(i);
        }

        private void End(int index)
        {
            var ended = _open[index];
            _open.RemoveAt(index);
            ended.HasEnded = true;
            if (ended.IsTrusted)
                Ended?.Invoke(ended);
            else
                Untrusted++;
        }
    }
}
