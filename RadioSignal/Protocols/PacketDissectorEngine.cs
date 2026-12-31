using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using RadioSignal.Dsp;

namespace RadioSignal.Protocols
{
    /// <summary>
    /// On-demand RF Packet Dissector, Reversible Packet Synthesizer,
    /// Multi-Packet Differential Bit Hunter, and Dual-Slicer Waveform Comparator.
    /// </summary>
    public static class PacketDissectorEngine
    {
        private static readonly string[] DefaultFieldPalette =
        {
            "#38bdf8", "#34d399", "#f59e0b", "#c084fc", "#fb7185", "#2dd4bf", "#a3e635", "#60a5fa"
        };

        /// <summary>
        /// Dissects a decoded packet into hierarchical protocol fields, bit masks, symbol time spans, and checksum validation.
        /// </summary>
        public static DissectedPacketResult Dissect(DecodedPacket packet, ProtocolSignature? signature = null)
        {
            if (packet == null)
                throw new ArgumentNullException(nameof(packet));

            signature ??= ProtocolDecoderEngine.FindSignature(packet.ProtocolName);
            if (signature != null)
            {
                signature = ProtocolDecoderEngine.EnsureDefaultDissectorSchema(signature);
            }

            string binary = packet.Binary ?? string.Empty;
            int totalBits = binary.Length;

            bool hasCustomSchema = signature?.Fields is { Length: > 0 };
            var fieldDefs = hasCustomSchema
                ? signature!.Fields
                : BuildFallbackFieldDefinitions(totalBits);

            var checksumDef = signature?.Checksum;
            bool hasChecksum = checksumDef != null && checksumDef.Algorithm != PacketChecksumAlgorithm.None;
            bool checksumValid = true;
            string expectedCrcHex = string.Empty;
            string actualCrcHex = string.Empty;

            if (hasChecksum && checksumDef != null && totalBits >= checksumDef.ChecksumBitOffset + checksumDef.ChecksumBitLength)
            {
                ulong expected = ProtocolDecoderEngine.ComputeChecksumValue(binary, checksumDef);
                string actualSlice = binary.Substring(checksumDef.ChecksumBitOffset, checksumDef.ChecksumBitLength);
                ulong actual = Convert.ToUInt64(actualSlice, 2);
                ulong mask = (1UL << checksumDef.ChecksumBitLength) - 1UL;
                ulong expMasked = expected & mask;
                checksumValid = expMasked == (actual & mask);
                int crcHexDigits = Math.Max(1, (checksumDef.ChecksumBitLength + 3) / 4);
                expectedCrcHex = $"0x{expMasked.ToString($"X{crcHexDigits}")}";
                actualCrcHex = $"0x{actual.ToString($"X{crcHexDigits}")}";
            }

            var dissectedFields = new List<DissectedFieldValue>(fieldDefs.Length);
            var summaryParts = new List<string>(fieldDefs.Length);

            for (int idx = 0; idx < fieldDefs.Length; idx++)
            {
                var def = fieldDefs[idx];
                if (def.BitOffset < 0 || def.BitOffset >= totalBits || def.BitLength <= 0)
                    continue;

                int actualLen = Math.Min(def.BitLength, totalBits - def.BitOffset);
                string wireSlice = binary.Substring(def.BitOffset, actualLen);
                string bitSlice = def.LsbFirst ? ReverseBits(wireSlice) : wireSlice;
                ulong rawUnsigned = actualLen <= 64 ? Convert.ToUInt64(bitSlice, 2) : 0UL;
                long rawSigned = ConvertToTwoComplement(rawUnsigned, actualLen);
                int hexDigits = Math.Max(1, (actualLen + 3) / 4);
                string rawHex = $"0x{rawUnsigned.ToString($"X{hexDigits}")}";

                var (startMs, endMs) = ResolveSymbolTimeRange(packet, def.BitOffset, def.BitOffset + actualLen - 1);
                bool isCrcField = def.FieldType == PacketFieldType.Checksum ||
                                  (hasChecksum && checksumDef != null &&
                                   def.BitOffset == checksumDef.ChecksumBitOffset &&
                                   def.BitLength == checksumDef.ChecksumBitLength);

                var (numericVal, formattedVal, editableVal) = FormatFieldValue(
                    def,
                    bitSlice,
                    rawUnsigned,
                    rawSigned,
                    rawHex,
                    isCrcField,
                    checksumValid,
                    expectedCrcHex);

                string color = string.IsNullOrWhiteSpace(def.ColorHex)
                    ? DefaultFieldPalette[idx % DefaultFieldPalette.Length]
                    : def.ColorHex;

                dissectedFields.Add(new DissectedFieldValue
                {
                    Definition = def with { ColorHex = color },
                    RawBitString = bitSlice,
                    RawUnsignedValue = rawUnsigned,
                    RawSignedValue = rawSigned,
                    RawHex = rawHex,
                    NumericValue = numericVal,
                    FormattedValue = formattedVal,
                    EditableValue = editableVal,
                    BitMaskGraphic = BuildFieldBitMask(binary, def.BitOffset, actualLen),
                    StartTimeMs = startMs,
                    EndTimeMs = endMs,
                    IsChecksumField = isCrcField,
                    IsChecksumValid = isCrcField && hasChecksum ? checksumValid : null,
                    IsAutoGenerated = !hasCustomSchema
                });

                if (!isCrcField && summaryParts.Count < 4)
                {
                    summaryParts.Add($"{def.Name}: {formattedVal}");
                }
            }

            var framingStyle = signature?.FramingStyle ??
                               (packet.ProtocolName.Contains("AcuRite", StringComparison.OrdinalIgnoreCase) ? PhysicalFramingStyle.Ppm :
                                packet.ProtocolName.Contains("Manchester", StringComparison.OrdinalIgnoreCase) ? PhysicalFramingStyle.Manchester :
                                packet.ProtocolName.Contains("NRZ", StringComparison.OrdinalIgnoreCase) ? PhysicalFramingStyle.FskNrz :
                                PhysicalFramingStyle.Pwm);

            string modType = packet.IsFrequencyModulated
                ? $"2-FSK (±{packet.MeasuredFskDeviationKHz:F1} kHz)"
                : "AM / OOK";

            string physicalSummary = $"{modType} @ {packet.CaptureCenterFrequencyMHz:F2} MHz | SNR: {packet.CaptureSnrDb:F1} dB | {packet.EstimatedBaudRate} bps";
            string framingSummary = $"{framingStyle} Framing | {packet.BitCount} bits | T0={packet.MeasuredTeShortUs:F0} µs, T1={packet.MeasuredTeLongUs:F0} µs, Sync={packet.MeasuredSyncUs:F0} µs";

            return new DissectedPacketResult
            {
                PacketId = packet.Id,
                ProtocolName = signature?.Name ?? packet.ProtocolName,
                ProtocolVersion = signature?.Version ?? 1,
                HasCustomSchema = hasCustomSchema,
                FramingStyle = framingStyle,
                PhysicalSummary = physicalSummary,
                FramingSummary = framingSummary,
                PayloadSummary = summaryParts.Count > 0 ? string.Join(" | ", summaryParts) : packet.Hex,
                Fields = dissectedFields,
                HasChecksum = hasChecksum,
                ChecksumAlgorithm = checksumDef?.Algorithm ?? PacketChecksumAlgorithm.None,
                ChecksumValid = checksumValid,
                ExpectedChecksumHex = expectedCrcHex,
                ActualChecksumHex = actualCrcHex
            };
        }

        /// <summary>
        /// Reverses field formatting/scaling for user-edited field values, packs the updated bitstring,
        /// recalculates the configured checksum (LFSR-8, CRC-8, Sum8, XOR8, NibbleSum4), and synthesizes alternating µs pulse timings.
        /// </summary>
        public static (string Binary, string Hex, ulong RawValue, int[] TimingsUs) PackAndSynthesize(
            ProtocolSignature signature,
            IReadOnlyDictionary<string, string> editedFields,
            string? baseBinary = null,
            int repeats = 1)
        {
            if (signature == null)
                throw new ArgumentNullException(nameof(signature));

            signature = ProtocolDecoderEngine.EnsureDefaultDissectorSchema(signature);
            int targetBits = signature.ValidBitLengths.Length > 0 ? signature.ValidBitLengths[0] : 24;
            if (!string.IsNullOrEmpty(baseBinary) && signature.ValidBitLengths.Contains(baseBinary.Length))
            {
                targetBits = baseBinary.Length;
            }

            char[] bitBuffer = (!string.IsNullOrEmpty(baseBinary) && baseBinary.Length == targetBits)
                ? baseBinary.ToCharArray()
                : new string('0', targetBits).ToCharArray();

            if (editedFields != null)
            {
                foreach (var def in signature.Fields)
                {
                    if (def.FieldType == PacketFieldType.Checksum)
                        continue;

                    if (!editedFields.TryGetValue(def.Name, out string? userInput) || string.IsNullOrWhiteSpace(userInput))
                        continue;

                    int len = Math.Min(def.BitLength, targetBits - def.BitOffset);
                    if (len <= 0) continue;

                    ulong encodedRaw = EncodeFieldToRawBits(def, userInput.Trim(), len);
                    if (def.LsbFirst)
                        encodedRaw = ReverseValueBits(encodedRaw, len);
                    WriteBits(bitBuffer, def.BitOffset, len, encodedRaw);
                }
            }

            // Recompute and pack Checksum if configured
            if (signature.Checksum != null && signature.Checksum.Algorithm != PacketChecksumAlgorithm.None)
            {
                var crcDef = signature.Checksum;
                if (targetBits >= crcDef.ChecksumBitOffset + crcDef.ChecksumBitLength)
                {
                    string currentBin = new string(bitBuffer);
                    ulong crcVal = ProtocolDecoderEngine.ComputeChecksumValue(currentBin, crcDef);
                    WriteBits(bitBuffer, crcDef.ChecksumBitOffset, crcDef.ChecksumBitLength, crcVal);
                }
            }

            string finalBin = new string(bitBuffer);
            ulong rawVal = ProtocolDecoderEngine.ParseBinaryValue(finalBin);
            string hexStr = ProtocolDecoderEngine.BinaryToHex(finalBin);

            int[] timings = SynthesizeTimingsForSignature(signature, finalBin, Math.Max(1, repeats));
            return (finalBin, hexStr, rawVal, timings);
        }

        /// <summary>
        /// Synthesizes alternating [OFF_us, ON_us, OFF_us, ON_us...] timings for a given ProtocolSignature and binary payload.
        /// Supports both PWM (with or without pilot pulse) and PPM (e.g. AcuRite 606TX with trailer stop mark).
        /// </summary>
        public static int[] SynthesizeTimingsForSignature(ProtocolSignature sig, string binary, int repeats = 1)
        {
            repeats = Math.Clamp(repeats, 1, 20);
            if (sig.FramingStyle == PhysicalFramingStyle.FskNrz)
            {
                return SynthesizeNrzTimings(sig, binary, repeats);
            }
            if (sig.FramingStyle == PhysicalFramingStyle.Manchester)
            {
                return SynthesizeManchesterTimings(sig, binary, repeats);
            }

            int shortUs = Math.Max(40, (int)Math.Round(sig.TeShortUs > 0 ? sig.TeShortUs : 350));
            int longUs = Math.Max(shortUs + 20, (int)Math.Round(sig.TeLongUs > 0 ? sig.TeLongUs : shortUs * 3));
            int syncUs = Math.Max(2500, (int)Math.Round(sig.SyncMinUs > 0 ? (sig.SyncMinUs + sig.SyncMaxUs) * 0.45 : shortUs * 30));

            if (sig.FramingStyle == PhysicalFramingStyle.IrPulseDistance)
            {
                return SynthesizeIrPulseDistanceTimings(sig, binary, shortUs, longUs, repeats);
            }

            if (sig.FramingStyle == PhysicalFramingStyle.Ppm)
            {
                int markUs = Math.Max(50, (int)Math.Round(sig.PpmMarkUs > 0 ? sig.PpmMarkUs : 800));
                int space0 = sig.LongHighIsOne ? longUs : shortUs;
                int space1 = sig.LongHighIsOne ? shortUs : longUs;

                if (string.Equals(sig.Name, "AcuRite 606TX", StringComparison.OrdinalIgnoreCase) && binary.Length == 32)
                {
                    // Native burst is one wakeup pulse + 5 frames; scale frames by repeats so polarity stays continuous.
                    ulong code = Convert.ToUInt64(binary, 2);
                    return Timings.GenerateAcurite606RawTimings(code, 5 * repeats, true, markUs, space0, space1).ToArray();
                }

                var ppmTimings = new List<int>(repeats * (binary.Length * 2 + 4));
                ppmTimings.Add(syncUs); // Initial OFF sync gap

                for (int r = 0; r < repeats; r++)
                {
                    for (int i = 0; i < binary.Length; i++)
                    {
                        ppmTimings.Add(markUs); // HIGH mark
                        ppmTimings.Add(binary[i] == '1' ? space1 : space0); // LOW space
                    }

                    if (sig.RequireTrailerStopPulse)
                    {
                        ppmTimings.Add(markUs); // Trailer HIGH stop mark
                        ppmTimings.Add(syncUs); // Trailing LOW sync gap
                    }
                    else
                    {
                        // Extend final LOW space into a sync gap
                        ppmTimings[^1] = syncUs;
                    }
                }

                return ppmTimings.ToArray();
            }

            // PWM Framing
            var pwmTimings = new List<int>(repeats * (binary.Length * 2 + 4));
            if (sig.HasPilotPulseAfterSync)
            {
                int space0 = sig.LongHighIsOne ? longUs : shortUs;
                int mark0 = sig.LongHighIsOne ? shortUs : longUs;
                int space1 = sig.LongHighIsOne ? shortUs : longUs;
                int mark1 = sig.LongHighIsOne ? longUs : shortUs;

                for (int r = 0; r < repeats; r++)
                {
                    pwmTimings.Add(syncUs);  // LOW Sync
                    pwmTimings.Add(shortUs); // HIGH Pilot
                    for (int i = 0; i < binary.Length; i++)
                    {
                        bool isOne = binary[i] == '1';
                        pwmTimings.Add(isOne ? space1 : space0);
                        pwmTimings.Add(isOne ? mark1 : mark0);
                    }
                }
                pwmTimings.Add(syncUs);
                return pwmTimings.ToArray();
            }
            else
            {
                int mark0 = sig.LongHighIsOne ? shortUs : longUs;
                int space0 = sig.LongHighIsOne ? longUs : shortUs;
                int mark1 = sig.LongHighIsOne ? longUs : shortUs;
                int space1 = sig.LongHighIsOne ? shortUs : longUs;

                pwmTimings.Add(syncUs); // Leading OFF sync gap
                for (int r = 0; r < repeats; r++)
                {
                    for (int i = 0; i < binary.Length; i++)
                    {
                        bool isOne = binary[i] == '1';
                        pwmTimings.Add(isOne ? mark1 : mark0);
                        pwmTimings.Add(isOne ? space1 : space0);
                    }
                    // Stop pulse + trailing sync gap
                    pwmTimings.Add(shortUs);
                    pwmTimings.Add(syncUs);
                }
                return pwmTimings.ToArray();
            }
        }

        /// <summary>
        /// NRZ burst: per frame, an alternating preamble (starting at the HIGH level), the sync word and the payload,
        /// one bit cell of TeShortUs each, separated by idle. Cell edges are rounded cumulatively so a fractional
        /// bit time (e.g. 12.4 µs) stays exact over long runs.
        /// </summary>
        private static int[] SynthesizeNrzTimings(ProtocolSignature sig, string binary, int repeats)
        {
            double tb = sig.TeShortUs > 0 ? sig.TeShortUs : 100;
            string sync = ProtocolSignature.ParseBitPattern(sig.NrzSyncWord);
            int preambleBits = Math.Max(24, Math.Clamp(sig.NrzMinPreambleBits, 4, 1024) + 8);
            char highBit = sig.MarkIsLow ? '0' : '1';
            char lowBit = sig.MarkIsLow ? '1' : '0';

            // The preamble starts HIGH; end it on the same level as the next bit so the two merge into one longer pulse.
            // The decoder counts that pulse's first cell as the preamble's last, so the boundary is unambiguous even
            // without a sync word (ending on the opposite level would let a following single bit extend the run).
            string next = sync + binary;
            char lastPreamble = (preambleBits % 2 == 1) ? highBit : lowBit;
            if (next.Length > 0 && next[0] != lastPreamble) preambleBits++;

            var frame = new StringBuilder(preambleBits + next.Length + 1);
            for (int j = 0; j < preambleBits; j++)
                frame.Append(j % 2 == 0 ? highBit : lowBit);
            frame.Append(next);
            // Trailing bits at the idle (LOW) level would vanish into the idle gap: close with one HIGH stop cell
            if (frame[^1] == lowBit) frame.Append(highBit);
            string bits = frame.ToString();

            int idleUs = (int)Math.Max(1000, Math.Round(tb * (ProtocolDecoderEngine.NrzIdleBits + 16)));
            return CellsToTimings(bits.Select(c => c == highBit).ToArray(), tb, idleUs, repeats);
        }

        /// <summary>
        /// Manchester burst: per frame, NrzMinPreambleBits '1' bits, the sync word and the payload, each bit as two
        /// half-bits of TeShortUs (G.E. Thomas '1' = HIGH,LOW; IEEE 802.3 when MarkIsLow), separated by idle.
        /// Half-bits at the idle level next to the gaps merge into them, exactly as a real transmitter's do.
        /// </summary>
        private static int[] SynthesizeManchesterTimings(ProtocolSignature sig, string binary, int repeats)
        {
            double te = sig.TeShortUs > 0 ? sig.TeShortUs : 250;
            string sync = ProtocolSignature.ParseBitPattern(sig.NrzSyncWord);
            int preambleBits = Math.Clamp(sig.NrzMinPreambleBits, 0, 1024);
            bool oneStartsHigh = !sig.MarkIsLow;

            string bits = new string('1', preambleBits) + sync + binary;
            var chips = new bool[bits.Length * 2];
            for (int b = 0; b < bits.Length; b++)
            {
                bool firstHigh = bits[b] == '1' ? oneStartsHigh : !oneStartsHigh;
                chips[2 * b] = firstHigh;
                chips[2 * b + 1] = !firstHigh;
            }

            int idleUs = (int)Math.Max(1000, Math.Round(te * 24));
            return CellsToTimings(chips, te, idleUs, repeats);
        }

        /// <summary>
        /// Folds fixed-width cells (true = HIGH) into alternating [OFF, ON, ...] timings: a leading idle, then each frame
        /// followed by idle. Cell edges are rounded cumulatively so a fractional cell width stays exact over long runs;
        /// LOW runs next to an idle merge into it.
        /// </summary>
        private static int[] CellsToTimings(bool[] cells, double cellUs, int idleUs, int repeats)
        {
            var timings = new List<int>(repeats * (cells.Length + 2) + 1) { idleUs }; // leading OFF idle

            for (int r = 0; r < repeats; r++)
            {
                int cell = 0;
                while (cell < cells.Length)
                {
                    int runEnd = cell;
                    while (runEnd < cells.Length && cells[runEnd] == cells[cell]) runEnd++;
                    int us = Math.Max(1, (int)Math.Round(runEnd * cellUs) - (int)Math.Round(cell * cellUs));
                    // The alternating convention has OFF at even indices; a LOW run after an idle merges into it
                    if (!cells[cell] && timings.Count % 2 == 1)
                        timings[^1] += us;
                    else
                        timings.Add(us);
                    cell = runEnd;
                }

                if (timings.Count % 2 == 0)
                    timings.Add(idleUs); // last run was HIGH: close with an OFF idle
                else
                    timings[^1] += idleUs;
            }

            return timings.ToArray();
        }

        /// <summary>
        /// IR pulse-distance burst: one full frame (header, bits, stop mark) followed by (repeats - 1)
        /// "button held" repeat bursts (header mark, repeat space, one mark), each padded to the frame period.
        /// </summary>
        private static int[] SynthesizeIrPulseDistanceTimings(ProtocolSignature sig, string binary, int shortUs, int longUs, int repeats)
        {
            bool markLevel = !sig.MarkIsLow;
            int markUs = Math.Max(50, (int)Math.Round(sig.PpmMarkUs > 0 ? sig.PpmMarkUs : 560));
            int hdrMarkUs = Math.Max(100, (int)Math.Round(sig.HeaderMarkUs > 0 ? sig.HeaderMarkUs : 4500));
            int hdrSpaceUs = Math.Max(100, (int)Math.Round(sig.HeaderSpaceUs > 0 ? sig.HeaderSpaceUs : 4500));
            int repSpaceUs = Math.Max(100, (int)Math.Round(sig.RepeatHeaderSpaceUs > 0 ? sig.RepeatHeaderSpaceUs : 2250));
            int periodUs = (int)Math.Round(sig.RepeatFramePeriodUs > 0 ? sig.RepeatFramePeriodUs : 108_000);
            int space0 = sig.LongHighIsOne ? shortUs : longUs;
            int space1 = sig.LongHighIsOne ? longUs : shortUs;
            int minIdleUs = Math.Max(10_000, longUs * 4);

            // (level, µs) segments, later folded into the alternating [OFF, ON, ...] convention
            var segs = new List<(bool High, int Us)>(binary.Length * 2 + repeats * 4 + 6);

            void AddIdle(int frameUs)
            {
                segs.Add((!markLevel, Math.Max(minIdleUs, periodUs - frameUs)));
            }

            // A mark is either one steady level or, with an IR carrier, carrier cycles of [mark level for the duty
            // fraction, space level for the rest]. Cycle edges are rounded cumulatively so the carrier period stays exact.
            double carrierPeriodUs = sig.HasIrCarrier ? 1000.0 / sig.IrCarrierKHz : 0;
            double carrierOnUs = carrierPeriodUs * Math.Clamp(sig.IrCarrierDutyPercent, 5, 95) / 100.0;
            void AddMark(int us)
            {
                if (carrierPeriodUs <= 0)
                {
                    segs.Add((markLevel, us));
                    return;
                }
                for (double t = 0; t < us; t += carrierPeriodUs)
                {
                    int onStart = (int)Math.Round(t);
                    int onEnd = (int)Math.Round(Math.Min(us, t + carrierOnUs));
                    int offEnd = (int)Math.Round(Math.Min(us, t + carrierPeriodUs));
                    if (onEnd > onStart) segs.Add((markLevel, onEnd - onStart));
                    if (offEnd > onEnd) segs.Add((!markLevel, offEnd - onEnd));
                }
            }

            // The alternating convention starts OFF: a HIGH mark needs a leading idle, a LOW mark starts the burst directly
            if (markLevel)
                segs.Add((false, minIdleUs));

            // Key-up preamble: solid (never carrier-chopped) marks that replace the start of the first header mark,
            // as the repeater does, so the header keeps its overall length
            int frameUs = hdrMarkUs + hdrSpaceUs;
            int preambleUs = 0;
            foreach (var (pMark, pSpace) in ProtocolSignature.ParseIrPreamble(sig.IrPreamble))
            {
                segs.Add((markLevel, pMark));
                if (pSpace > 0) segs.Add((!markLevel, pSpace));
                preambleUs += pMark + pSpace;
            }
            if (preambleUs >= hdrMarkUs)
                frameUs += preambleUs - hdrMarkUs + 1; // preamble longer than the header: it runs over, then one carrier µs
            AddMark(Math.Max(1, hdrMarkUs - preambleUs));
            segs.Add((!markLevel, hdrSpaceUs));
            foreach (char c in binary)
            {
                int space = c == '1' ? space1 : space0;
                AddMark(markUs);
                segs.Add((!markLevel, space));
                frameUs += markUs + space;
            }
            AddMark(markUs);
            AddIdle(frameUs + markUs);

            // NEC repeats are header + short space + stop mark; Samsung32 also sends one '0' bit before the stop mark
            string repeatBits = new string((sig.RepeatBurstBits ?? string.Empty).Where(c => c is '0' or '1').ToArray());
            for (int r = 1; r < repeats; r++)
            {
                int burstUs = hdrMarkUs + repSpaceUs + markUs;
                AddMark(hdrMarkUs);
                segs.Add((!markLevel, repSpaceUs));
                foreach (char c in repeatBits)
                {
                    int space = c == '1' ? space1 : space0;
                    AddMark(markUs);
                    segs.Add((!markLevel, space));
                    burstUs += markUs + space;
                }
                AddMark(markUs);
                AddIdle(burstUs);
            }

            var timings = new List<int>(segs.Count);
            bool level = true;
            foreach (var (high, us) in segs)
            {
                if (timings.Count > 0 && high == level)
                {
                    timings[^1] += us; // same level: merge
                }
                else
                {
                    timings.Add(us);
                    level = high;
                }
            }

            return timings.ToArray();
        }

        /// <summary>
        /// Multi-Packet Differential Bit Hunter: analyzes bit stability, transitions, and entropy across multiple captures
        /// to help reverse-engineer unknown packet structures into Static ID, Changing Telemetry/Counter, and Checksum fields.
        /// </summary>
        public static BitHunterAnalysisResult AnalyzeBitHunter(IReadOnlyList<DecodedPacket> packets)
        {
            if (packets == null || packets.Count == 0)
            {
                return new BitHunterAnalysisResult();
            }

            var validPackets = packets.Where(p => !string.IsNullOrEmpty(p.Binary)).ToList();
            if (validPackets.Count == 0)
            {
                return new BitHunterAnalysisResult();
            }

            int maxBits = validPackets.Max(p => p.Binary.Length);
            var columns = new List<BitHunterColumnStat>(maxBits);

            for (int col = 0; col < maxBits; col++)
            {
                int zeros = 0;
                int ones = 0;
                int transitions = 0;
                char? prev = null;

                foreach (var pkt in validPackets)
                {
                    if (col >= pkt.Binary.Length) continue;
                    char c = pkt.Binary[col];
                    if (c == '1') ones++;
                    else zeros++;

                    if (prev.HasValue && prev.Value != c)
                        transitions++;
                    prev = c;
                }

                int total = zeros + ones;
                double p1 = total > 0 ? (double)ones / total : 0.0;
                double p0 = 1.0 - p1;
                double entropy = 0.0;
                if (p1 > 0 && p0 > 0)
                {
                    entropy = -(p1 * Math.Log2(p1) + p0 * Math.Log2(p0));
                }

                BitColumnBehavior behavior;
                string color;
                if (ones == 0)
                {
                    behavior = BitColumnBehavior.ConstantZero;
                    color = "#64748b";
                }
                else if (zeros == 0)
                {
                    behavior = BitColumnBehavior.ConstantOne;
                    color = "#38bdf8";
                }
                else if (col >= maxBits - 8 && entropy >= 0.75 && transitions >= Math.Max(1, total / 2))
                {
                    behavior = BitColumnBehavior.HighEntropyChecksum;
                    color = "#a855f7";
                }
                else
                {
                    behavior = BitColumnBehavior.Changing;
                    color = "#f59e0b";
                }

                columns.Add(new BitHunterColumnStat(
                    BitIndex: col,
                    Behavior: behavior,
                    ZeroCount: zeros,
                    OneCount: ones,
                    TransitionCount: transitions,
                    Entropy: Math.Round(entropy, 2),
                    SuggestedColorHex: color));
            }

            // Group contiguous columns into candidate field regions
            var regions = new List<BitHunterCandidateRegion>();
            int idx = 0;
            int regionCounter = 1;
            while (idx < columns.Count)
            {
                bool isConst = columns[idx].Behavior is BitColumnBehavior.ConstantZero or BitColumnBehavior.ConstantOne;
                var startBehavior = columns[idx].Behavior;
                int end = idx;

                while (end + 1 < columns.Count)
                {
                    var nextB = columns[end + 1].Behavior;
                    bool nextConst = nextB is BitColumnBehavior.ConstantZero or BitColumnBehavior.ConstantOne;
                    if (isConst && nextConst && (end - idx + 1) < 16)
                    {
                        end++;
                    }
                    else if (!isConst && nextB == startBehavior && (end - idx + 1) < 16)
                    {
                        end++;
                    }
                    else
                    {
                        break;
                    }
                }

                int len = end - idx + 1;
                string name;
                PacketFieldType fieldType;
                BitColumnBehavior dom;

                if (isConst)
                {
                    name = idx == 0 ? "Device / Sensor ID" : $"Static Field {regionCounter++}";
                    fieldType = PacketFieldType.Hex;
                    dom = BitColumnBehavior.ConstantOne;
                }
                else if (startBehavior == BitColumnBehavior.HighEntropyChecksum)
                {
                    name = "Checksum / CRC Candidate";
                    fieldType = PacketFieldType.Checksum;
                    dom = BitColumnBehavior.HighEntropyChecksum;
                }
                else
                {
                    name = len == 1 ? $"Status Flag {idx}" : $"Dynamic Payload {regionCounter++}";
                    fieldType = len == 1 ? PacketFieldType.Boolean : PacketFieldType.UnsignedInt;
                    dom = BitColumnBehavior.Changing;
                }

                regions.Add(new BitHunterCandidateRegion(
                    StartBit: idx,
                    EndBit: end,
                    BitLength: len,
                    SuggestedName: name,
                    SuggestedType: fieldType,
                    DominantBehavior: dom,
                    Summary: $"Bits {idx}..{end} ({len}b): {(isConst ? "Constant across captures" : startBehavior == BitColumnBehavior.HighEntropyChecksum ? "High-entropy digest candidate" : "Varies across captures")}"));

                idx = end + 1;
            }

            return new BitHunterAnalysisResult
            {
                PacketCount = validPackets.Count,
                MaxBitLength = maxBits,
                Columns = columns,
                SuggestedRegions = regions
            };
        }

        /// <summary>
        /// Compares Top (Primary/Captured) and Bottom (Secondary/Synthesized) frames and packets for the Dual Logic Slicer.
        /// Calculates SYNC alignment offset, bit-by-bit match rate, and per-symbol pulse duration drift (Δµs).
        /// </summary>
        public static WaveformComparisonResult CompareWaveforms(
            DsoFrameResult? topFrame,
            DsoFrameResult? bottomFrame,
            DecodedPacket? topPacket = null,
            DecodedPacket? bottomPacket = null)
        {
            topPacket ??= topFrame?.Analysis.DecodedPackets.FirstOrDefault();
            bottomPacket ??= bottomFrame?.Analysis.DecodedPackets.FirstOrDefault();

            double topStartMs = topPacket?.BurstStartTimeMs ?? topFrame?.Slicer.BurstStartMs ?? 0.0;
            double bottomStartMs = bottomPacket?.BurstStartTimeMs ?? bottomFrame?.Slicer.BurstStartMs ?? 0.0;
            double alignOffsetMs = Math.Round(topStartMs - bottomStartMs, 3);

            string topBin = topPacket?.Binary ?? string.Empty;
            string botBin = bottomPacket?.Binary ?? string.Empty;
            int minBits = Math.Min(topBin.Length, botBin.Length);
            int maxBits = Math.Max(topBin.Length, botBin.Length);

            int matchingBits = 0;
            var mismatched = new List<int>();
            var symbolDiffs = new List<SymbolTimingDiff>(maxBits);

            var topBitSymbols = topPacket?.Symbols.Where(s => s.BitIndex >= 0).GroupBy(s => s.BitIndex).ToDictionary(g => g.Key, g => g.First())
                                ?? new Dictionary<int, DecodedSymbolSpan>();
            var botBitSymbols = bottomPacket?.Symbols.Where(s => s.BitIndex >= 0).GroupBy(s => s.BitIndex).ToDictionary(g => g.Key, g => g.First())
                                ?? new Dictionary<int, DecodedSymbolSpan>();

            double sumAbsDelta = 0;
            double sumSqDelta = 0;
            double maxAbsDelta = 0;
            int timingCount = 0;

            for (int b = 0; b < maxBits; b++)
            {
                char tc = b < topBin.Length ? topBin[b] : '-';
                char bc = b < botBin.Length ? botBin[b] : '-';
                bool match = b < minBits && tc == bc;
                if (match) matchingBits++;
                else mismatched.Add(b);

                double topDurUs = 0;
                double botDurUs = 0;
                double topSymMs = 0;
                double botSymMs = 0;

                if (topBitSymbols.TryGetValue(b, out var ts))
                {
                    topDurUs = ts.FirstPhaseUs + ts.SecondPhaseUs;
                    topSymMs = ts.StartTimeMs;
                }
                if (botBitSymbols.TryGetValue(b, out var bs))
                {
                    botDurUs = bs.FirstPhaseUs + bs.SecondPhaseUs;
                    botSymMs = bs.StartTimeMs;
                }

                double deltaUs = Math.Round(topDurUs - botDurUs, 1);
                if (topDurUs > 0 && botDurUs > 0)
                {
                    double absD = Math.Abs(deltaUs);
                    sumAbsDelta += absD;
                    sumSqDelta += absD * absD;
                    if (absD > maxAbsDelta) maxAbsDelta = absD;
                    timingCount++;
                }

                symbolDiffs.Add(new SymbolTimingDiff(
                    BitIndex: b,
                    TopBit: tc,
                    BottomBit: bc,
                    BitMatches: match,
                    TopDurationUs: Math.Round(topDurUs, 1),
                    BottomDurationUs: Math.Round(botDurUs, 1),
                    DeltaUs: deltaUs,
                    TopStartMs: Math.Round(topSymMs, 3),
                    BottomStartMs: Math.Round(botSymMs, 3)));
            }

            return new WaveformComparisonResult
            {
                ComparedBitCount = maxBits,
                MatchingBitCount = matchingBits,
                MismatchedBitIndices = mismatched,
                SuggestedAlignOffsetMs = alignOffsetMs,
                MeanAbsTimingDeltaUs = timingCount > 0 ? Math.Round(sumAbsDelta / timingCount, 1) : 0.0,
                MaxAbsTimingDeltaUs = Math.Round(maxAbsDelta, 1),
                RmsTimingDeltaUs = timingCount > 0 ? Math.Round(Math.Sqrt(sumSqDelta / timingCount), 1) : 0.0,
                TopSnrDb = topFrame?.Slicer.SnrDb ?? topPacket?.CaptureSnrDb ?? 0.0,
                BottomSnrDb = bottomFrame?.Slicer.SnrDb ?? bottomPacket?.CaptureSnrDb ?? 0.0,
                SymbolDiffs = symbolDiffs
            };
        }

        private static PacketFieldDefinition[] BuildFallbackFieldDefinitions(int totalBits)
        {
            if (totalBits <= 0)
                return Array.Empty<PacketFieldDefinition>();

            var list = new List<PacketFieldDefinition>();
            int step = totalBits >= 24 ? 8 : 4;
            int idx = 0;
            int fieldIndex = 0;

            while (idx < totalBits)
            {
                int len = Math.Min(step, totalBits - idx);
                string label = step == 8 ? $"Byte {fieldIndex}" : $"Nibble {fieldIndex}";
                list.Add(new PacketFieldDefinition
                {
                    Name = label,
                    Description = $"Auto-segmented {len}-bit slice (bits {idx}..{idx + len - 1})",
                    BitOffset = idx,
                    BitLength = len,
                    FieldType = PacketFieldType.Hex,
                    ColorHex = DefaultFieldPalette[fieldIndex % DefaultFieldPalette.Length]
                });
                idx += len;
                fieldIndex++;
            }

            return list.ToArray();
        }

        /// <summary>
        /// Lightweight single-field decode for on-demand lookups (e.g. Bit Hunter right-click).
        /// Skips bit-mask graphics, symbol timing and checksum validation that <see cref="Dissect"/> performs.
        /// Returns null when the field lies outside the bitstring.
        /// </summary>
        public static string? DecodeField(PacketFieldDefinition def, string? binary)
        {
            if (def == null || string.IsNullOrEmpty(binary) || def.BitLength <= 0 ||
                def.BitOffset < 0 || def.BitOffset >= binary.Length)
                return null;

            int actualLen = Math.Min(def.BitLength, binary.Length - def.BitOffset);
            string wireSlice = binary.Substring(def.BitOffset, actualLen);
            string bitSlice = def.LsbFirst ? ReverseBits(wireSlice) : wireSlice;
            ulong rawUnsigned = actualLen <= 64 ? Convert.ToUInt64(bitSlice, 2) : 0UL;
            long rawSigned = ConvertToTwoComplement(rawUnsigned, actualLen);
            int hexDigits = Math.Max(1, (actualLen + 3) / 4);
            string rawHex = $"0x{rawUnsigned.ToString($"X{hexDigits}")}";

            if (def.FieldType == PacketFieldType.Checksum)
                return rawHex;

            return FormatFieldValue(def, bitSlice, rawUnsigned, rawSigned, rawHex, false, true, string.Empty).FormattedValue;
        }

        private static long ConvertToTwoComplement(ulong rawUnsigned, int bitLength)
        {
            if (bitLength <= 0 || bitLength >= 64)
                return (long)rawUnsigned;

            ulong signBit = 1UL << (bitLength - 1);
            if ((rawUnsigned & signBit) != 0)
            {
                return (long)rawUnsigned - (1L << bitLength);
            }
            return (long)rawUnsigned;
        }

        private static (double NumericValue, string FormattedValue, string EditableValue) FormatFieldValue(
            PacketFieldDefinition def,
            string bitSlice,
            ulong rawUnsigned,
            long rawSigned,
            string rawHex,
            bool isCrcField,
            bool checksumValid,
            string expectedCrcHex)
        {
            if (isCrcField)
            {
                string status = string.IsNullOrEmpty(expectedCrcHex)
                    ? rawHex
                    : (checksumValid ? $"{rawHex} (Valid ✓)" : $"{rawHex} (Invalid ✗, expected {expectedCrcHex})");
                return (rawUnsigned, status, rawHex);
            }

            switch (def.FieldType)
            {
                case PacketFieldType.Boolean:
                {
                    bool isTrue = rawUnsigned != 0;
                    string label = isTrue
                        ? (string.IsNullOrWhiteSpace(def.TrueLabel) ? "1 (True)" : def.TrueLabel)
                        : (string.IsNullOrWhiteSpace(def.FalseLabel) ? "0 (False)" : def.FalseLabel);
                    return (rawUnsigned, label, isTrue ? "1" : "0");
                }

                case PacketFieldType.Enum:
                {
                    string key = rawUnsigned.ToString(CultureInfo.InvariantCulture);
                    if (def.EnumMap != null && def.EnumMap.TryGetValue(key, out string? mapped))
                    {
                        return (rawUnsigned, $"{mapped} ({rawUnsigned})", mapped);
                    }
                    return (rawUnsigned, $"{rawHex} ({rawUnsigned})", rawUnsigned.ToString(CultureInfo.InvariantCulture));
                }

                case PacketFieldType.Hex:
                {
                    return (rawUnsigned, $"{rawHex} ({rawUnsigned})", rawHex);
                }

                case PacketFieldType.BitFlags:
                {
                    var activeFlags = new List<string>();
                    for (int i = 0; i < bitSlice.Length; i++)
                    {
                        if (bitSlice[i] == '1')
                            activeFlags.Add($"D{bitSlice.Length - 1 - i}");
                    }
                    string flagsStr = activeFlags.Count > 0 ? string.Join(", ", activeFlags) : "None";
                    return (rawUnsigned, $"{rawHex} [{flagsStr}]", rawHex);
                }

                case PacketFieldType.SignedIntTwosComplement:
                case PacketFieldType.UnsignedInt:
                default:
                {
                    double baseVal = def.FieldType == PacketFieldType.SignedIntTwosComplement ? rawSigned : rawUnsigned;
                    double scaledVal;

                    if (!string.IsNullOrWhiteSpace(def.CustomFormula))
                    {
                        scaledVal = EvaluateCustomFormula(def.CustomFormula, baseVal);
                    }
                    else
                    {
                        scaledVal = (baseVal + def.PreOffset) * (def.Scale == 0 ? 1.0 : def.Scale) + def.PostOffset;
                    }

                    int decimals = Math.Clamp(def.DecimalPlaces, 0, 6);
                    if (!string.IsNullOrWhiteSpace(def.CustomFormula) && decimals == 0 && Math.Abs(scaledVal % 1.0) > 1e-6)
                    {
                        decimals = 2;
                    }
                    double rounded = Math.Round(scaledVal, decimals);
                    string numStr = (Math.Abs(def.Scale - 1.0) < 1e-9 && Math.Abs(def.PreOffset) < 1e-9 && Math.Abs(def.PostOffset) < 1e-9 && string.IsNullOrWhiteSpace(def.CustomFormula))
                        ? ((long)Math.Round(baseVal)).ToString(CultureInfo.InvariantCulture)
                        : rounded.ToString($"F{decimals}", CultureInfo.InvariantCulture);

                    string unitSuffix = string.IsNullOrWhiteSpace(def.Unit) ? "" : $" {def.Unit}";
                    string formatted = $"{numStr}{unitSuffix}";

                    if (def.AppendFahrenheit)
                    {
                        double tempF = Math.Round(rounded * 1.8 + 32.0, decimals);
                        formatted += $" ({tempF.ToString($"F{decimals}", CultureInfo.InvariantCulture)} °F)";
                    }

                    return (rounded, formatted, numStr);
                }
            }
        }

        private static double EvaluateCustomFormula(string formula, double x)
        {
            try
            {
                string xVal = $"({x.ToString(CultureInfo.InvariantCulture)})";
                string expr = formula.Replace("x", xVal, StringComparison.OrdinalIgnoreCase)
                                     .Replace("raw", xVal, StringComparison.OrdinalIgnoreCase);
                using var dt = new DataTable();
                dt.Locale = CultureInfo.InvariantCulture;
                object? res = dt.Compute(expr, string.Empty);
                return Convert.ToDouble(res, CultureInfo.InvariantCulture);
            }
            catch
            {
                return x;
            }
        }

        /// <summary>
        /// Packing keeps only a field's low bits, so an over-long value would silently become a different one.
        /// Returns why a typed hex / binary value (or a plain number in a Hex field) doesn't fit, or null when it does.
        /// Scaled numeric fields are not checked.
        /// </summary>
        public static string? FieldOverflowError(PacketFieldDefinition def, string input)
        {
            if (def.FieldType is PacketFieldType.Boolean or PacketFieldType.Enum or PacketFieldType.Checksum ||
                def.BitLength is <= 0 or >= 64)
                return null;

            string v = (input ?? string.Empty).Trim();
            ulong value = 0;
            bool parsed = false;
            if (v.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            {
                string bits = v[2..].Replace("_", "").Replace(" ", "");
                parsed = bits.Length is > 0 and <= 64 && bits.All(c => c == '0' || c == '1');
                if (parsed) value = Convert.ToUInt64(bits, 2);
            }
            else if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                parsed = ulong.TryParse(v[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }
            else if (def.FieldType == PacketFieldType.Hex)
            {
                parsed = ulong.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
                         ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }

            ulong max = (1UL << def.BitLength) - 1UL;
            return parsed && value > max
                ? $"'{v}' doesn't fit field '{def.Name}': it is {def.BitLength} bits, so the largest value is 0x{max:X}."
                : null;
        }

        private static ulong EncodeFieldToRawBits(PacketFieldDefinition def, string input, int bitLength)
        {
            ulong mask = bitLength >= 64 ? ulong.MaxValue : ((1UL << bitLength) - 1UL);

            if (def.FieldType == PacketFieldType.Boolean)
            {
                if (string.Equals(input, def.TrueLabel, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(input, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(input, "1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(input, "ok", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(input, "yes", StringComparison.OrdinalIgnoreCase))
                {
                    return 1UL;
                }
                return 0UL;
            }

            if (def.FieldType == PacketFieldType.Enum && def.EnumMap != null)
            {
                foreach (var kvp in def.EnumMap)
                {
                    if (string.Equals(kvp.Value, input, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kvp.Key, input, StringComparison.OrdinalIgnoreCase))
                    {
                        if (ulong.TryParse(kvp.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong enumKey))
                            return enumKey & mask;
                    }
                }
            }

            if (input.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            {
                string bits = input[2..].Replace("_", "").Replace(" ", "");
                if (bits.Length is > 0 and <= 64 && bits.All(c => c == '0' || c == '1'))
                    return Convert.ToUInt64(bits, 2) & mask;
            }

            if (input.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(input[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hexVal))
                    return hexVal & mask;
            }

            if (double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double numVal))
            {
                double scale = Math.Abs(def.Scale) < 1e-12 ? 1.0 : def.Scale;
                double rawDouble = ((numVal - def.PostOffset) / scale) - def.PreOffset;
                long rawInt = (long)Math.Round(rawDouble);

                if (def.FieldType == PacketFieldType.SignedIntTwosComplement && rawInt < 0 && bitLength < 64)
                {
                    ulong twoComp = (ulong)(rawInt + (1L << bitLength));
                    return twoComp & mask;
                }

                return ((ulong)Math.Max(0L, rawInt)) & mask;
            }

            if (ulong.TryParse(input, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong fallbackHex))
            {
                return fallbackHex & mask;
            }

            return 0UL;
        }

        private static string ReverseBits(string bits)
        {
            var chars = bits.ToCharArray();
            Array.Reverse(chars);
            return new string(chars);
        }

        private static ulong ReverseValueBits(ulong value, int length)
        {
            ulong result = 0;
            for (int i = 0; i < length; i++)
            {
                result = (result << 1) | ((value >> i) & 1UL);
            }
            return result;
        }

        private static void WriteBits(char[] bitBuffer, int offset, int length, ulong value)
        {
            for (int i = 0; i < length; i++)
            {
                int targetIdx = offset + i;
                if (targetIdx < 0 || targetIdx >= bitBuffer.Length)
                    continue;

                int shift = length - 1 - i;
                bool isOne = ((value >> shift) & 1UL) != 0;
                bitBuffer[targetIdx] = isOne ? '1' : '0';
            }
        }

        private static (double StartTimeMs, double EndTimeMs) ResolveSymbolTimeRange(DecodedPacket packet, int startBit, int endBit)
        {
            if (packet.Symbols == null || packet.Symbols.Length == 0)
            {
                return (packet.BurstStartTimeMs, packet.BurstEndTimeMs);
            }

            double minMs = double.MaxValue;
            double maxMs = double.MinValue;
            bool found = false;

            for (int i = 0; i < packet.Symbols.Length; i++)
            {
                ref readonly var sym = ref packet.Symbols[i];
                if (sym.BitIndex >= startBit && sym.BitIndex <= endBit)
                {
                    if (sym.StartTimeMs < minMs) minMs = sym.StartTimeMs;
                    if (sym.EndTimeMs > maxMs) maxMs = sym.EndTimeMs;
                    found = true;
                }
            }

            return found
                ? (Math.Round(minMs, 3), Math.Round(maxMs, 3))
                : (packet.BurstStartTimeMs, packet.BurstEndTimeMs);
        }

        private static string BuildFieldBitMask(string binary, int startBit, int length)
        {
            if (string.IsNullOrEmpty(binary))
                return string.Empty;

            int windowStart = (startBit / 8) * 8;
            int windowEnd = Math.Min(binary.Length, ((startBit + length + 7) / 8) * 8);
            var sb = new StringBuilder(windowEnd - windowStart + 8);

            for (int i = windowStart; i < windowEnd; i++)
            {
                if (i > windowStart && (i % 4 == 0))
                    sb.Append(' ');

                if (i >= startBit && i < startBit + length)
                    sb.Append(binary[i]);
                else
                    sb.Append('.');
            }

            return sb.ToString();
        }
    }
}
