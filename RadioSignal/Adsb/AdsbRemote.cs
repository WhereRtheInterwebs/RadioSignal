using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>
    /// A radio that decodes ADS-B itself and hands over messages rather than samples: a remote probe. Its link could
    /// never carry 1090 MHz raw IQ (64+ Mbit/s), so the phone runs the same demodulators and sends what they decoded.
    /// </summary>
    public interface IAdsbRadio
    {
        /// <summary>False for a probe app from before ADS-B.</summary>
        bool SupportsAdsb { get; }

        /// <summary>Starts decoding <paramref name="link"/> at the tuning already set. One stream at a time.</summary>
        IAdsbStream StartAdsbRx(AdsbLinks link, bool enableAmp);
    }

    /// <summary>Decoded ADS-B arriving from a radio that decodes itself. Dispose stops it.</summary>
    public interface IAdsbStream : IDisposable
    {
        /// <summary>
        /// Blocks for the next batch (about 50 ms of air). Throws <see cref="System.IO.IOException"/> once the radio
        /// stops, and <see cref="ObjectDisposedException"/> once disposed.
        /// </summary>
        AdsbBatch Read();

        /// <summary>Transfers the radio dropped, plus batches lost on the way (a running total).</summary>
        long DroppedTransfers { get; }
    }

    /// <summary>One block's worth of decoded messages, and its counts.</summary>
    /// <param name="Link">The link decoded.</param>
    /// <param name="EndSeconds">The stream's own clock at the end of the block. Message times are on the same clock.</param>
    /// <param name="Messages">What passed its checks, already corrected.</param>
    /// <param name="Samples">Samples in the block.</param>
    /// <param name="Clipped">Of those, clipped.</param>
    /// <param name="Syncs">Preambles or sync words tried.</param>
    /// <param name="NoiseFloorDb">The demodulator's noise floor, dBFS.</param>
    /// <param name="Dropped">Transfers the radio dropped (a running total).</param>
    public sealed record AdsbBatch(AdsbLinks Link, double EndSeconds, IReadOnlyList<ModeSMessage> Messages, long Samples,
        long Clipped, long Syncs, double NoiseFloorDb, long Dropped)
    {
        /// <summary>
        /// Moves the messages onto another clock: a batch ending at <paramref name="endOnThatClock"/> there.
        /// That is the time the batch arrived, so link latency counts as air time. The latency is tens of
        /// milliseconds, far below anything the tracker cares about.
        /// </summary>
        public void MoveToClock(double endOnThatClock)
        {
            double offset = endOnThatClock - EndSeconds;
            foreach (var m in Messages) m.TimeSeconds += offset;
        }
    }

    /// <summary>
    /// The wire layout of a probe's <c>AdsbBatch</c> message, all little-endian:
    /// <list type="bullet">
    /// <item>The header: u8 link, f64 end seconds, i64 dropped, i64 samples, i64 clipped, i64 syncs, f32 noise floor
    /// dB, u16 count.</item>
    /// <item>Then one entry per message: f64 time seconds, f32 signal dB, u8 corrected bits/bytes, u8 length, and the
    /// bytes.</item>
    /// </list>
    /// The bytes are a 1090 message after correction, or a UAT payload after Reed–Solomon. Either way, the desktop
    /// parses them again rather than trusting the phone's reading.
    /// </summary>
    public static class AdsbBatchCodec
    {
        public static byte[] Encode(AdsbBatch b)
        {
            int size = 1 + 8 + 8 * 4 + 4 + 2;
            foreach (var m in b.Messages) size += 8 + 4 + 1 + 1 + m.Bytes.Length;
            var buf = new byte[size];
            var s = buf.AsSpan();
            int o = 0;
            s[o++] = (byte)b.Link;
            BitConverter.TryWriteBytes(s[o..], b.EndSeconds); o += 8;
            BitConverter.TryWriteBytes(s[o..], b.Dropped); o += 8;
            BitConverter.TryWriteBytes(s[o..], b.Samples); o += 8;
            BitConverter.TryWriteBytes(s[o..], b.Clipped); o += 8;
            BitConverter.TryWriteBytes(s[o..], b.Syncs); o += 8;
            BitConverter.TryWriteBytes(s[o..], (float)b.NoiseFloorDb); o += 4;
            BitConverter.TryWriteBytes(s[o..], (ushort)Math.Min(b.Messages.Count, ushort.MaxValue)); o += 2;
            int n = 0;
            foreach (var m in b.Messages)
            {
                if (n++ == ushort.MaxValue) break;
                BitConverter.TryWriteBytes(s[o..], m.TimeSeconds); o += 8;
                BitConverter.TryWriteBytes(s[o..], m.SignalDb); o += 4;
                s[o++] = (byte)Math.Clamp(m.CorrectedBits, 0, 255);
                s[o++] = (byte)m.Bytes.Length;
                m.Bytes.CopyTo(s[o..]);
                o += m.Bytes.Length;
            }
            return buf;
        }

        /// <summary>Reads a batch; messages that no longer parse are left out.</summary>
        public static AdsbBatch Decode(ReadOnlySpan<byte> s)
        {
            int o = 0;
            var link = (AdsbLinks)s[o++];
            double end = BitConverter.ToDouble(s[o..]); o += 8;
            long dropped = BitConverter.ToInt64(s[o..]); o += 8;
            long samples = BitConverter.ToInt64(s[o..]); o += 8;
            long clipped = BitConverter.ToInt64(s[o..]); o += 8;
            long syncs = BitConverter.ToInt64(s[o..]); o += 8;
            double noise = BitConverter.ToSingle(s[o..]); o += 4;
            int count = BitConverter.ToUInt16(s[o..]); o += 2;
            var list = new List<ModeSMessage>(count);
            for (int k = 0; k < count && o + 14 <= s.Length; k++)
            {
                double t = BitConverter.ToDouble(s[o..]); o += 8;
                float sig = BitConverter.ToSingle(s[o..]); o += 4;
                int corrected = s[o++];
                int len = s[o++];
                if (o + len > s.Length) break;
                byte[] bytes = s.Slice(o, len).ToArray();
                o += len;
                var m = link == AdsbLinks.Uat978
                    ? (len is UatFrame.BasicBytes or UatFrame.LongBytes ? UatFrame.Parse(bytes, corrected) : null)
                    : ModeSDecoder.FromCorrected(bytes, corrected);
                if (m == null) continue;
                m.TimeSeconds = t;
                m.SignalDb = sig;
                list.Add(m);
            }
            return new AdsbBatch(link, end, list, samples, clipped, syncs, noise, dropped);
        }
    }
}
