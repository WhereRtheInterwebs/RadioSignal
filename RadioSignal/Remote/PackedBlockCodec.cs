using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The body of a <see cref="ProbeMessageType.PackedBlock"/>, all little-endian:
    /// <code>
    ///   i64 droppedTransfers (total), f32 ringFill, f64 centreMHz, f64 rateMHz, u32 inputSamples, u16 fftSize,
    ///   u16 powerBlocks, then if powerBlocks > 0: fftSize × u16 power (dB of the average per block, ×100, +30000),
    ///   u16 channelCount, then per channel: u16 id, u32 sampleCount, f32 scale, sampleCount × (i16 I, i16 Q)
    /// </code>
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
            ref byte[] buffer)
        {
            int fftSize = packer.FftSize;
            int powerBlocks = withPower ? Math.Min(packer.Power.Count, ushort.MaxValue) : 0;
            int length = HeaderBytes + (powerBlocks > 0 ? fftSize * 2 : 0) + 2;
            for (int c = 0; c < packer.ChannelCount; c++)
                length += ChannelHeaderBytes + packer.OutputAt(c).Length * 4;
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
                var power = packer.Power.Power;
                float scale = 1f / packer.Power.Count;
                for (int i = 0; i < fftSize; i++, at += 2)
                {
                    float db = 10f * MathF.Log10(power[i] * scale + 1e-12f);
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at),
                        (ushort)Math.Clamp(MathF.Round((db + PowerOffsetDb) * PowerStepsPerDb), 0f, ushort.MaxValue));
                }
            }

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at), (ushort)packer.ChannelCount);
            at += 2;
            for (int c = 0; c < packer.ChannelCount; c++)
            {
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
            return length;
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

            return new PackedBlock
            {
                CenterMHz = centre,
                SampleRateMHz = rate,
                InputSamples = inputSamples,
                PowerDb = power,
                PowerBlocks = power != null ? powerBlocks : 0,
                Channels = channels,
            };
        }

        /// <summary>The text of a <see cref="ProbeOp.SetPackedChannels"/> request: "id:offsetHz:bandwidthHz:bins" joined by ';'.</summary>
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
                if (parts.Length == 4 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id is >= 0 and <= ushort.MaxValue &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double offset) && double.IsFinite(offset) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double bandwidth) && bandwidth > 0 &&
                    int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bins))
                {
                    list.Add(new PackedChannelRequest(id, offset, bandwidth, bins));
                }
            }
            return list;
        }
    }
}
