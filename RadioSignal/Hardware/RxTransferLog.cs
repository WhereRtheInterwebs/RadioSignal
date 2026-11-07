using System;
using System.Diagnostics;

namespace RadioSignal.Hardware
{
    /// <summary>
    /// When each USB transfer of a receive stream arrived, so stream positions can be turned into air time and back
    /// (to within the USB latency): the sample rate is exact, so position p was on the air at offset + p / rate, with the
    /// offset the smallest (arrival − position / rate) seen recently. Dropped transfers still advance the air position, so
    /// the clock does not slip when the reader falls behind. Positions here are ring positions (bytes the reader sees).
    /// </summary>
    public sealed class RxTransferLog
    {
        private const int Capacity = 512;

        private readonly object _gate = new();
        private readonly (long Ring, long Air, long Ticks)[] _marks = new (long, long, long)[Capacity];
        private int _head, _count;
        private long _ring, _air;

        /// <summary>A transfer of <paramref name="acceptedBytes"/> (or <paramref name="droppedBytes"/>, when the ring was full) arrived now.</summary>
        public void Record(int acceptedBytes, int droppedBytes, long ticks)
        {
            lock (_gate)
            {
                _ring += acceptedBytes;
                _air += acceptedBytes + droppedBytes;
                _marks[_head] = (_ring, _air, ticks);
                _head = (_head + 1) % Capacity;
                if (_count < Capacity) _count++;
            }
        }

        public bool HasMarks
        {
            get { lock (_gate) return _count >= 2; }
        }

        private double TicksPerByte(double bytesPerSecond) => Stopwatch.Frequency / bytesPerSecond;

        // Earliest arrival of position 0 consistent with every recent transfer (callbacks can only be late)
        private double OffsetTicks(double tpb)
        {
            double best = double.MaxValue;
            for (int i = 0; i < _count; i++)
            {
                var m = _marks[i];
                double o = m.Ticks - m.Air * tpb;
                if (o < best) best = o;
            }
            return best;
        }

        private (long Ring, long Air, long Ticks) Latest => _marks[(_head - 1 + Capacity) % Capacity];

        /// <summary>Stopwatch ticks when the byte at ring position <paramref name="ringPos"/> was on the air.</summary>
        public long TicksOfRingPosition(long ringPos, double bytesPerSecond)
        {
            lock (_gate)
            {
                if (_count == 0)
                    return Stopwatch.GetTimestamp();
                double tpb = TicksPerByte(bytesPerSecond);
                double offset = OffsetTicks(tpb);
                var latest = Latest;
                long air;
                if (ringPos >= latest.Ring)
                {
                    air = latest.Air + (ringPos - latest.Ring);
                }
                else
                {
                    // The first transfer ending at or after the position: everything before its end within it is contiguous
                    air = latest.Air - (latest.Ring - ringPos);
                    for (int k = 0; k < _count; k++)
                    {
                        var m = _marks[(_head - 1 - k + 2 * Capacity) % Capacity];
                        if (m.Ring < ringPos)
                            break;
                        air = m.Air - (m.Ring - ringPos);
                    }
                }
                return (long)Math.Round(offset + air * tpb);
            }
        }

        /// <summary>The ring position on the air at <paramref name="ticks"/> (past or a little in the future).</summary>
        public long RingPositionAtTicks(long ticks, double bytesPerSecond)
        {
            lock (_gate)
            {
                if (_count == 0)
                    return 0;
                double tpb = TicksPerByte(bytesPerSecond);
                double offset = OffsetTicks(tpb);
                var latest = Latest;
                long air = (long)Math.Round((ticks - offset) / tpb);
                // Drops after the matching transfer are not in the ring; past positions use the drops up to their own transfer
                long dropped = latest.Air - latest.Ring;
                for (int k = 0; k < _count; k++)
                {
                    var m = _marks[(_head - 1 - k + 2 * Capacity) % Capacity];
                    if (m.Air < air)
                        break;
                    dropped = m.Air - m.Ring;
                }
                return air - dropped;
            }
        }
    }
}
