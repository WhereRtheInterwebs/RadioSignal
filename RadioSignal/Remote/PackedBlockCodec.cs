using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.ListeningPost;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The body of a <see cref="ProbeMessageType.PackedBlock"/>, all little-endian:
    /// <code>
    ///   i64 droppedTransfers (total), f32 ringFill, f64 centreMHz, f64 rateMHz, u32 inputSamples, u16 fftSize,
    ///   u16 powerBlocks, then if powerBlocks > 0: fftSize × u16 power (dB of the average per block, ×100, +30000),
    ///   u16 channelCount, then per channel: u16 id, u32 sampleCount, f32 scale, sampleCount × (i16 I, i16 Q),
    ///   then (only when some channel is asked for as audio) u16 audioCount, then per channel:
    ///   u16 id, u32 audioSamples, u8 flags (squelchOpen 1, hasOpened 2, stereo 4, rdsSynced 8, peaks 16),
    ///   f32 carrierOffsetHz, f32 stereoWidth, f32 noiseDensity, f32 noiseIndex, f32 rdsErrorRate,
    ///   u16 groupCount, then (with the peaks flag) u8 columns, columns × (i8 leftMin, leftMax, rightMin, rightMax),
    ///   then groupCount × (u16 A, u16 B, u16 C, u16 D, u8 valid), u16 packetCount, packetCount × (u16 length, Opus packet)
    /// </code>
    /// Peaks go only to a desktop that asked for them (<see cref="PackedAudioControl"/>), so an older desktop never
    /// meets the flag.
    /// A desktop from before audio never asks for it, so never sees the audio section. The I/Q channels then carry
    /// only the channels asked for as I/Q.
    /// Each channel is scaled to its own peak in every block (a sample is its int16 × scale, in 8-bit steps), so a
    /// weak station keeps its noise floor and a strong one does not clip, whatever their levels. The power spectrum
    /// rides along only every ~100 ms.
    /// </summary>
    internal static class PackedBlockCodec
    {
        internal const int HeaderBytes = 8 + 4 + 8 + 8 + 4 + 2 + 2;
        private const int ChannelHeaderBytes = 2 + 4 + 4;
        private const float PowerOffsetDb = 300f, PowerStepsPerDb = 100f;

        /// <summary>
        /// Writes the block <paramref name="packer"/> just produced into <paramref name="buffer"/> (grown as needed),
        /// with its power spectrum when <paramref name="withPower"/> and it has some. Returns the body length.
        /// </summary>
        public static int Encode(BandPacker packer, bool withPower, long dropped, float ringFill, double centreMHz, int inputSamples,
            ref byte[] buffer, IReadOnlyList<PackedAudioReport>? audio = null) =>
            Encode(packer.Snapshot(withPower), dropped, ringFill, centreMHz, inputSamples, ref buffer, audio);

        /// <summary>As above, from a block the packer copied out (<see cref="BandPacker.Snapshot"/>), so the packer can go on to the next.</summary>
        public static int Encode(PackedSnapshot packer, long dropped, float ringFill, double centreMHz, int inputSamples,
            ref byte[] buffer, IReadOnlyList<PackedAudioReport>? audio = null)
        {
            int fftSize = packer.FftSize;
            int powerBlocks = packer.PowerDb != null ? Math.Min(packer.PowerBlocks, ushort.MaxValue) : 0;
            int length = HeaderBytes + (powerBlocks > 0 ? fftSize * 2 : 0) + 2;
            int iqChannels = 0;
            for (int c = 0; c < packer.ChannelCount; c++)
            {
                if (packer.RequestAt(c).Audio != null)
                    continue; // demodulated here: its audio goes in the audio section
                length += ChannelHeaderBytes + packer.OutputAt(c).Length * 4;
                iqChannels++;
            }
            if (audio is { Count: > 0 })
                length += AudioLength(audio);
            if (buffer.Length < length)
                buffer = new byte[Math.Max(length, buffer.Length * 2)];

            var span = buffer.AsSpan(0, length);
            BinaryPrimitives.WriteInt64LittleEndian(span, dropped);
            BinaryPrimitives.WriteSingleLittleEndian(span.Slice(8), ringFill);
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(12), centreMHz);
            BinaryPrimitives.WriteDoubleLittleEndian(span.Slice(20), packer.InputSampleRateHz / 1e6);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28), (uint)inputSamples);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32), (ushort)fftSize);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34), (ushort)powerBlocks);
            int at = HeaderBytes;
            if (powerBlocks > 0)
            {
                var power = packer.PowerDb!;
                for (int i = 0; i < fftSize; i++, at += 2)
                {
                    float db = power[i];
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at),
                        (ushort)Math.Clamp(MathF.Round((db + PowerOffsetDb) * PowerStepsPerDb), 0f, ushort.MaxValue));
                }
            }

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)iqChannels);
            at += 2;
            for (int c = 0; c < packer.ChannelCount; c++)
            {
                if (packer.RequestAt(c).Audio != null)
                    continue;
                var samples = packer.OutputAt(c);
                float peak = 0f;
                foreach (var s in samples)
                    peak = MathF.Max(peak, MathF.Max(MathF.Abs(s.Real), MathF.Abs(s.Imag)));
                float scale = peak > 0f ? peak / short.MaxValue : 1f;
                float inverse = 1f / scale;
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)packer.RequestAt(c).Id);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 2), (uint)samples.Length);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 6), scale);
                at += ChannelHeaderBytes;
                for (int i = 0; i < samples.Length; i++, at += 4)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(span.Slice(at), ToInt16(samples[i].Real * inverse));
                    BinaryPrimitives.WriteInt16LittleEndian(span.Slice(at + 2), ToInt16(samples[i].Imag * inverse));
                }
            }
            if (audio is { Count: > 0 })
                WriteAudio(span, at, audio);
            return length;
        }

        private const int AudioHeaderBytes = 2 + 4 + 1 + 5 * 4 + 2;
        private const int GroupBytes = 9;

        private static int AudioLength(IReadOnlyList<PackedAudioReport> audio)
        {
            int length = 2;
            foreach (var report in audio)
            {
                length += AudioHeaderBytes + Math.Min(report.RdsGroups.Count, ushort.MaxValue) * GroupBytes + 2;
                if (report.Peaks is { } peaks)
                    length += 1 + Math.Min(peaks.Length / 4, byte.MaxValue) * 4;
                for (int p = 0; p < Math.Min(report.Packets.Count, ushort.MaxValue); p++)
                    length += 2 + report.Packets[p].Length;
            }
            return length;
        }

        private static void WriteAudio(Span<byte> span, int at, IReadOnlyList<PackedAudioReport> audio)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)audio.Count);
            at += 2;
            foreach (var r in audio)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)r.Id);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 2), (uint)r.AudioSamples);
                span[at + 6] = (byte)((r.SquelchOpen ? 1 : 0) | (r.HasOpened ? 2 : 0) | (r.Stereo ? 4 : 0) | (r.RdsSynced ? 8 : 0) |
                    (r.Peaks != null ? 16 : 0));
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 7), r.CarrierOffsetHz);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 11), r.StereoWidth);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 15), r.NoiseDensity);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 19), r.NoiseIndex);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(at + 23), r.RdsErrorRate);
                int groups = Math.Min(r.RdsGroups.Count, ushort.MaxValue);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 27), (ushort)groups);
                at += AudioHeaderBytes;
                if (r.Peaks is { } peaks)
                {
                    int columns = Math.Min(peaks.Length / 4, byte.MaxValue);
                    span[at] = (byte)columns;
                    peaks.AsSpan(0, columns * 4).CopyTo(span.Slice(at + 1));
                    at += 1 + columns * 4;
                }
                for (int g = 0; g < groups; g++, at += GroupBytes)
                {
                    var group = r.RdsGroups[g];
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), group.A);
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 2), group.B);
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 4), group.C);
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 6), group.D);
                    span[at + 8] = group.Valid;
                }
                int packets = Math.Min(r.Packets.Count, ushort.MaxValue);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)packets);
                at += 2;
                for (int p = 0; p < packets; p++)
                {
                    var packet = r.Packets[p];
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)packet.Length);
                    packet.CopyTo(span.Slice(at + 2));
                    at += 2 + packet.Length;
                }
            }
        }

        /// <summary>Reads the audio section at <paramref name="at"/>; null when it is malformed.</summary>
        private static List<PackedAudioReport>? ReadAudio(ReadOnlySpan<byte> body, int at)
        {
            if (body.Length < at + 2)
                return null;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
            at += 2;
            var reports = new List<PackedAudioReport>(count);
            for (int c = 0; c < count; c++)
            {
                if (body.Length < at + AudioHeaderBytes)
                    return null;
                int id = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
                long samples = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at + 2));
                byte flags = body[at + 6];
                float offset = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 7));
                float width = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 11));
                float density = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 15));
                float noiseIndex = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 19));
                float errorRate = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 23));
                int groupCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at + 27));
                at += AudioHeaderBytes;
                byte[]? peaks = null;
                if ((flags & 16) != 0)
                {
                    if (body.Length < at + 1 || body.Length < at + 1 + body[at] * 4)
                        return null;
                    peaks = body.Slice(at + 1, body[at] * 4).ToArray();
                    at += 1 + peaks.Length;
                }
                // A block is ~50 ms: a claim of more than a few seconds of audio is a broken body
                if (samples > 1_000_000 || body.Length < at + groupCount * GroupBytes + 2)
                    return null;
                var groups = new RdsGroup[groupCount];
                for (int g = 0; g < groupCount; g++, at += GroupBytes)
                {
                    groups[g] = new RdsGroup(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at)),
                        BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at + 2)), BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at + 4)),
                        BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at + 6)), body[at + 8]);
                }
                int packetCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
                at += 2;
                var packets = new byte[packetCount][];
                for (int p = 0; p < packetCount; p++)
                {
                    if (body.Length < at + 2)
                        return null;
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
                    if (body.Length < at + 2 + length)
                        return null;
                    packets[p] = body.Slice(at + 2, length).ToArray();
                    at += 2 + length;
                }
                reports.Add(new PackedAudioReport
                {
                    Id = id,
                    AudioSamples = (int)samples,
                    SquelchOpen = (flags & 1) != 0,
                    HasOpened = (flags & 2) != 0,
                    Stereo = (flags & 4) != 0,
                    RdsSynced = (flags & 8) != 0,
                    Peaks = peaks,
                    CarrierOffsetHz = offset,
                    StereoWidth = width,
                    NoiseDensity = density,
                    NoiseIndex = noiseIndex,
                    RdsErrorRate = errorRate,
                    RdsGroups = groups,
                    Packets = packets,
                });
            }
            return reports;
        }

        private static short ToInt16(float v) => (short)Math.Clamp(MathF.Round(v), -short.MaxValue, short.MaxValue);

        /// <summary>Reads a block; null when the body is malformed. <paramref name="dropped"/> and <paramref name="ringFill"/> are the probe's.</summary>
        public static PackedBlock? Decode(ReadOnlySpan<byte> body, out long dropped, out float ringFill)
        {
            dropped = 0;
            ringFill = 0;
            if (body.Length < HeaderBytes + 2)
                return null;
            dropped = BinaryPrimitives.ReadInt64LittleEndian(body);
            ringFill = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(8));
            double centre = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(12));
            double rate = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(20));
            int inputSamples = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(28)));
            int fftSize = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(32));
            int powerBlocks = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(34));
            int at = HeaderBytes;
            float[]? power = null;
            if (powerBlocks > 0)
            {
                if (body.Length < at + fftSize * 2 + 2)
                    return null;
                power = new float[fftSize];
                for (int i = 0; i < fftSize; i++, at += 2)
                    power[i] = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at)) / PowerStepsPerDb - PowerOffsetDb;
            }

            int count = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
            at += 2;
            var channels = new List<(int, ComplexF[])>(count);
            for (int c = 0; c < count; c++)
            {
                if (body.Length < at + ChannelHeaderBytes)
                    return null;
                int id = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at));
                long samplesLong = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at + 2));
                float scale = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(at + 6));
                at += ChannelHeaderBytes;
                if (samplesLong * 4 > body.Length - at)
                    return null;
                var samples = new ComplexF[(int)samplesLong];
                for (int i = 0; i < samples.Length; i++, at += 4)
                {
                    samples[i] = new ComplexF(
                        BinaryPrimitives.ReadInt16LittleEndian(body.Slice(at)) * scale,
                        BinaryPrimitives.ReadInt16LittleEndian(body.Slice(at + 2)) * scale);
                }
                channels.Add((id, samples));
            }

            IReadOnlyList<PackedAudioReport> audio = Array.Empty<PackedAudioReport>();
            if (at < body.Length)
            {
                if (ReadAudio(body, at) is not { } reports)
                    return null;
                audio = reports;
            }

            return new PackedBlock
            {
                CenterMHz = centre,
                SampleRateMHz = rate,
                InputSamples = inputSamples,
                PowerDb = power,
                PowerBlocks = power != null ? powerBlocks : 0,
                Channels = channels,
                Audio = audio,
            };
        }

        /// <summary>
        /// The text of a <see cref="ProbeOp.SetPackedChannels"/> request: "id:offsetHz:bandwidthHz:bins" joined by ';',
        /// with ":audio" (<see cref="PackedAudio.Format"/>) on a channel the probe is to demodulate. A probe from before
        /// audio would skip such entries, but is never sent them.
        /// </summary>
        public static string FormatChannels(IReadOnlyList<PackedChannelRequest> channels)
        {
            var text = new StringBuilder();
            foreach (var c in channels)
            {
                if (text.Length > 0)
                    text.Append(';');
                text.Append(c.Id.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(c.OffsetHz.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                    .Append(c.BandwidthHz.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                    .Append(c.Bins.ToString(CultureInfo.InvariantCulture));
                if (c.Audio != null)
                    text.Append(':').Append(c.Audio.Format());
            }
            return text.ToString();
        }

        /// <summary>Reads <see cref="FormatChannels"/>'s text; entries that don't parse, or ids outside 0-65535, are skipped.</summary>
        public static List<PackedChannelRequest> ParseChannels(string text)
        {
            var list = new List<PackedChannelRequest>();
            foreach (var entry in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(':');
                PackedAudio? audio = null;
                if (parts.Length == 5 && (audio = PackedAudio.Parse(parts[4])) == null)
                    continue;
                if (parts.Length is 4 or 5 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id is >= 0 and <= ushort.MaxValue &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double offset) && double.IsFinite(offset) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double bandwidth) && bandwidth > 0 &&
                    int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bins))
                {
                    list.Add(new PackedChannelRequest(id, offset, bandwidth, bins, audio));
                }
            }
            return list;
        }
    }
}
