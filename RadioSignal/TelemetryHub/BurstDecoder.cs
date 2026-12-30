using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Protocols;

namespace RadioSignal.TelemetryHub
{
    /// <summary>One copy of a packet, as heard. A transmission usually holds several.</summary>
    public sealed record PacketCopy
    {
        public required string WatchId { get; init; }

        /// <summary>The registered protocol's name.</summary>
        public required string Protocol { get; init; }

        public required string Bits { get; init; }

        public required DateTime StartUtc { get; init; }

        public required DateTime EndUtc { get; init; }

        /// <summary>The protocol has a checksum of its own and this packet passes it.</summary>
        public bool HasValidChecksum { get; init; }

        public double FrequencyMHz { get; init; }

        /// <summary>Peak power relative to the radio's full scale.</summary>
        public double SignalDbfs { get; init; }

        public double SnrDb { get; init; }

        /// <summary>The decoder's own record of it.</summary>
        public required DecodedPacket Packet { get; init; }

        /// <summary>The burst it came from.</summary>
        public SignalBurst? Burst { get; init; }
    }

    /// <summary>Slices and decodes whole bursts, for registered protocols only. Not thread-safe.</summary>
    public sealed class BurstDecoder
    {
        private readonly DsoFrameProcessor _processor = new() { RegisteredProtocolsOnly = true };

        /// <summary>
        /// Protocols that win when two read the same stretch of signal differently and neither has a checksum: those of
        /// the devices the user has named.
        /// </summary>
        public Func<IReadOnlySet<string>>? PreferredProtocols { get; set; }

        /// <summary>
        /// Every copy of every packet in <paramref name="burst"/>, in order of time.
        /// </summary>
        /// <param name="accepted">The protocols to try, or null for all that are registered.</param>
        /// <param name="toUtc">Turns the burst's seconds into time of day.</param>
        public IReadOnlyList<PacketCopy> Decode(SignalBurst burst, WatchChannel channel, IReadOnlySet<string>? accepted, Func<double, DateTime> toUtc)
        {
            var settings = new DsoSettings
            {
                CenterFrequencyMHz = channel.CenterMHz,
                SampleRateMHz = burst.SampleRateHz / 1e6,
                AutoDecimation = false,
                DecimationFactor = 1,
                ChannelBandwidthKHz = channel.WidthKHz,
                PrefilteredBandwidthKHz = channel.WidthKHz,
                RemoveDcOffset = false,
                CaptureDecodedPacketRawWindow = false,
                ChartPointCount = 16,
            };
            _processor.AcceptedProtocols = accepted;
            // The bytes are only looked at when raw windows are kept
            var frame = _processor.ProcessFrame(burst.Samples, new byte[burst.Samples.Length * 2], settings, "Telemetry Hub");
            if (frame.Analysis.DecodedPackets.Count == 0)
                return Array.Empty<PacketCopy>();

            double frequency = channel.CenterMHz + CarrierOffsetHz(burst) / 1e6;
            double dbfs = 10 * Math.Log10(Math.Max(1e-9, burst.PeakPower) / (128.0 * 128.0));
            var readings = new List<Reading>();
            foreach (var packet in frame.Analysis.DecodedPackets)
            {
                var signature = ProtocolDecoderEngine.FindSignature(packet.ProtocolName);
                if (signature == null || packet.Binary.Length == 0)
                    continue;
                bool hasChecksum = signature.Checksum is { Algorithm: not PacketChecksumAlgorithm.None };
                if (hasChecksum && !PacketDissectorEngine.Dissect(packet, signature).ChecksumValid)
                    continue;
                var spans = frame.Analysis.PacketSpans
                    .Where(s => s.ProtocolName == packet.ProtocolName && s.Binary == packet.Binary)
                    .Select(s => (s.StartTimeMs, s.EndTimeMs))
                    .ToList();
                if (spans.Count == 0)
                    spans.Add((packet.BurstStartTimeMs, packet.BurstEndTimeMs));
                readings.Add(new Reading(signature.Name, packet, hasChecksum, spans));
            }

            var preferred = PreferredProtocols?.Invoke();
            var ranked = readings
                .OrderByDescending(r => r.HasChecksum)
                .ThenByDescending(r => preferred?.Contains(r.Protocol) == true)
                .ThenByDescending(r => r.Spans.Count)
                .ThenByDescending(r => r.Packet.Confidence)
                .ToList();
            var taken = new List<(double Start, double End)>();
            var copies = new List<PacketCopy>();
            foreach (var reading in ranked)
            {
                // One stretch of signal is one packet: the better reading of it wins
                var free = reading.Spans.Where(s => !taken.Any(t => s.Start < t.End - 1 && s.End > t.Start + 1)).ToList();
                taken.AddRange(free);
                foreach (var (start, end) in free)
                {
                    copies.Add(new PacketCopy
                    {
                        WatchId = channel.WatchId,
                        Protocol = reading.Protocol,
                        Bits = reading.Packet.Binary,
                        StartUtc = toUtc(burst.StartSeconds + start / 1000),
                        EndUtc = toUtc(burst.StartSeconds + end / 1000),
                        HasValidChecksum = reading.HasChecksum,
                        FrequencyMHz = Math.Round(frequency, 4),
                        SignalDbfs = Math.Round(dbfs, 1),
                        SnrDb = Math.Round(burst.SnrDb, 1),
                        Packet = reading.Packet,
                        Burst = burst,
                    });
                }
            }
            copies.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            return copies;
        }

        private sealed record Reading(string Protocol, DecodedPacket Packet, bool HasChecksum, List<(double Start, double End)> Spans);

        /// <summary>Where the signal sits in its channel: the average turn from one sample to the next, weighted by power.</summary>
        private static double CarrierOffsetHz(SignalBurst burst)
        {
            double re = 0, im = 0;
            double threshold = burst.PeakPower / 4;
            var x = burst.Samples;
            for (int i = 1; i < x.Length; i++)
            {
                if (x[i].MagnitudeSquared < threshold)
                    continue;
                re += x[i].Real * (double)x[i - 1].Real + x[i].Imag * (double)x[i - 1].Imag;
                im += x[i].Imag * (double)x[i - 1].Real - x[i].Real * (double)x[i - 1].Imag;
            }
            return re == 0 && im == 0 ? 0 : Math.Atan2(im, re) * burst.SampleRateHz / (2 * Math.PI);
        }

        /// <summary>The burst as signed 8-bit I/Q, scaled up to use the range (a channel's samples are far below one step).</summary>
        public static byte[] ToCs8(SignalBurst burst)
        {
            float peak = 1e-6f;
            foreach (var s in burst.Samples)
                peak = Math.Max(peak, Math.Max(Math.Abs(s.Real), Math.Abs(s.Imag)));
            float scale = 110f / peak;
            var bytes = new byte[burst.Samples.Length * 2];
            for (int i = 0; i < burst.Samples.Length; i++)
            {
                bytes[2 * i] = unchecked((byte)(sbyte)MathF.Round(burst.Samples[i].Real * scale));
                bytes[2 * i + 1] = unchecked((byte)(sbyte)MathF.Round(burst.Samples[i].Imag * scale));
            }
            return bytes;
        }
    }
}
