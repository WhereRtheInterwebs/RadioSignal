using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RadioSignal.Dsp;

namespace RadioSignal.Protocols
{
    public enum DecodedSymbolKind
    {
        Sync,
        Pilot,
        BitZero,
        BitOne,
        Stop,
        Repeat
    }

    /// <summary>
    /// Time-aligned symbol or bit annotation extracted by the protocol decoder for oscilloscope logic-slicer overlay.
    /// </summary>
    public readonly record struct DecodedSymbolSpan(
        DecodedSymbolKind Kind,
        string Label,
        int BitIndex,
        double StartTimeMs,
        double EndTimeMs,
        double FirstPhaseUs,
        double SecondPhaseUs,
        string ProtocolName,
        string PacketHex);

    /// <summary>
    /// Represents a single decoded frame burst span within the capture window (including individual repeats).
    /// </summary>
    public readonly record struct DecodedPacketSpan(
        string ProtocolName,
        string Hex,
        string Binary,
        int BitCount,
        double StartTimeMs,
        double EndTimeMs,
        double TeShortUs,
        double TeLongUs);

    /// <summary>
    /// Represents a decoded RF packet with full protocol metadata, timing measurements, and replay timings.
    /// </summary>
    public sealed class DecodedPacket
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string ProtocolName { get; init; } = "Unknown";
        public bool IsKnownSignature { get; init; }
        public string Binary { get; init; } = string.Empty;
        public string Hex { get; init; } = string.Empty;
        public ulong RawValue { get; init; }
        public int BitCount { get; init; }
        public double MeasuredTeShortUs { get; init; }
        public double MeasuredTeLongUs { get; init; }
        public double MeasuredSyncUs { get; init; }
        public double DutyRatio => MeasuredTeShortUs > 0 ? Math.Round(MeasuredTeLongUs / MeasuredTeShortUs, 2) : 0;
        public int EstimatedBaudRate => MeasuredTeShortUs > 0 && MeasuredTeLongUs > 0
            ? (int)Math.Round(1_000_000.0 / (MeasuredTeShortUs + MeasuredTeLongUs))
            : 0;
        public int RepeatCount { get; set; } = 1;
        /// <summary>
        /// Where the tracked frequency hopper was while this packet was on the air: "CLEAR", or "HIT" when it was on
        /// (or next to) the packet's channel and may have stepped on it. Null when no hopper is being tracked.
        /// </summary>
        public string? HopperState { get; set; }
        public double Confidence { get; init; } = 1.0;
        public string ModulationSummary { get; init; } = string.Empty;
        public bool IsFrequencyModulated { get; init; }
        public double MeasuredFskDeviationKHz { get; init; }

        /// <summary>
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...] or Flipper-compatible signed timings (+ON, -OFF) for direct replay/export.
        /// </summary>
        public int[] ReplayTimingsUs { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Per-symbol / per-bit timing annotations for this packet instance.
        /// </summary>
        public DecodedSymbolSpan[] Symbols { get; init; } = Array.Empty<DecodedSymbolSpan>();

        /// <summary>
        /// Optional in-memory raw signed 8-bit I/Q capture window (.cs8 format) from which this packet was decoded.
        /// </summary>
        public byte[] RawIqWindowBytes { get; set; } = Array.Empty<byte>();
        public double CaptureCenterFrequencyMHz { get; set; } = 315.0;
        public double CaptureSampleRateMHz { get; set; } = 8.0;
        public double CaptureSnrDb { get; set; }
        /// <summary>The scope settings (offset, channel filter, demodulation, trigger) in effect when the raw window was captured; needed to re-decode that window the same way.</summary>
        public RadioSignal.Capture.CaptureDsoSettings? CaptureTuning { get; set; }
        public double BurstStartTimeMs { get; init; }
        public double BurstEndTimeMs { get; init; }
        public bool HasRawCapture => RawIqWindowBytes is { Length: > 0 };
        public bool IsCs8Saved { get; set; }
        public bool IsSubSaved { get; set; }
        public string? SourceIdentifier { get; set; }
        public string? SourceFilePath { get; set; }
    }

    /// <summary>
    /// Summary of the blind pulse-width histogram / clustering analysis on a captured burst.
    /// </summary>
    public sealed class BurstAnalysisSummary
    {
        public int TotalPulses { get; init; }
        public double ShortPulseMeanUs { get; init; }
        public int ShortPulseCount { get; init; }
        public double LongPulseMeanUs { get; init; }
        public int LongPulseCount { get; init; }
        public double SyncGapMeanUs { get; init; }
        public int SyncGapCount { get; init; }
        public double RatioLongToShort => ShortPulseMeanUs > 0 ? Math.Round(LongPulseMeanUs / ShortPulseMeanUs, 2) : 0;
        public string EncodingGuess { get; init; } = "None";
        public List<DecodedPacket> DecodedPackets { get; init; } = new();
        public DecodedSymbolSpan[] AllSymbols { get; init; } = Array.Empty<DecodedSymbolSpan>();
        public DecodedPacketSpan[] PacketSpans { get; init; } = Array.Empty<DecodedPacketSpan>();
    }

    /// <summary>
    /// Signature definition for known Sub-GHz OOK/PWM protocols (Flipper Zero / rtl_433 / rc-switch style).
    /// </summary>
    public sealed record ProtocolSignature
    {
        public string Name { get; init; } = string.Empty;
        public int Version { get; init; } = 1;
        public string Category { get; init; } = string.Empty;
        public PhysicalFramingStyle FramingStyle { get; init; } = PhysicalFramingStyle.Pwm;
        public double TeShortUs { get; init; }
        public double TeLongUs { get; init; }
        public double PpmMarkUs { get; init; } = 800;
        public bool RequireTrailerStopPulse { get; init; }

        // IR pulse-distance framing (NEC / Samsung style, e.g. IR-over-RF repeaters)
        public double HeaderMarkUs { get; init; } = 4500;
        public double HeaderSpaceUs { get; init; } = 4500;
        public double RepeatHeaderSpaceUs { get; init; } = 2250;
        // Bits a "button held" repeat burst carries between its header and stop mark: "" for NEC, "0" for Samsung32
        public string RepeatBurstBits { get; init; } = string.Empty;
        public double RepeatFramePeriodUs { get; init; } = 108_000;
        public bool MarkIsLow { get; init; }

        // Optional IR carrier inside each mark (e.g. 37.95 kHz). IR-over-RF repeaters that FM-modulate the raw IR LED drive
        // dip the frequency by IrCarrierDipKHz for IrCarrierDutyPercent of every carrier cycle instead of holding one tone.
        public double IrCarrierKHz { get; init; }
        public double IrCarrierDutyPercent { get; init; } = 30;
        public double IrCarrierDipKHz { get; init; } = 85;
        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasIrCarrier =>FramingStyle == PhysicalFramingStyle.IrPulseDistance && IrCarrierKHz > 0;

        // Optional key-up preamble that replaces the start of the first header mark, as solid mark/space pairs in µs:
        // "15x10/10, 30/23, 177/13". The Samsung32 IR-over-RF repeater sends one whenever its carrier comes up, and its
        // receiver ignores bursts without it.
        public string IrPreamble { get; init; } = string.Empty;

        /// <summary>
        /// Parses <see cref="IrPreamble"/> ("[Nx]mark/space, ...") into (mark, space) pairs; malformed entries are skipped.
        /// </summary>
        public static List<(int MarkUs, int SpaceUs)> ParseIrPreamble(string? spec)
        {
            var pairs = new List<(int, int)>();
            if (string.IsNullOrWhiteSpace(spec)) return pairs;
            foreach (var raw in spec.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string item = raw.Trim();
                int count = 1;
                int x = item.IndexOfAny(new[] { 'x', 'X', '*' });
                if (x > 0)
                {
                    if (!int.TryParse(item[..x].Trim(), out count)) continue;
                    item = item[(x + 1)..].Trim();
                }
                var parts = item.Split('/');
                if (parts.Length != 2
                    || !int.TryParse(parts[0].Trim(), out int mark) || !int.TryParse(parts[1].Trim(), out int space)
                    || mark <= 0 || space < 0) continue;
                for (int i = 0; i < Math.Clamp(count, 1, 1000); i++) pairs.Add((mark, space));
            }
            return pairs;
        }

        // FSK NRZ framing: every bit is one fixed cell of TeShortUs. A frame is an alternating 1010... preamble of at least
        // NrzMinPreambleBits cells, then the optional sync word, then a payload of one of ValidBitLengths bits.
        // MarkIsLow inverts the bits (LOW level = '1'), for receivers that report the FSK tones the other way round.
        // Manchester framing reuses both: TeShortUs is the half-bit, NrzSyncWord is matched on the decoded bits, and
        // NrzMinPreambleBits counts decoded bits before the sync word (or, without one, the leading bits skipped).
        // There MarkIsLow selects IEEE 802.3 ('1' = LOW then HIGH) instead of G.E. Thomas ('1' = HIGH then LOW).
        public string NrzSyncWord { get; init; } = string.Empty;
        public int NrzMinPreambleBits { get; init; } = 16;

        /// <summary>
        /// Parses a bit pattern written as hex ("0x2DD4", "2DD4"), binary ("0b0010", "0010110111010100") or the
        /// rtl_433 "{bits}hex" form ("{12}2DD" = the first 12 bits of 0x2DD). Spaces and underscores are ignored.
        /// Returns "" for blank or malformed input.
        /// </summary>
        public static string ParseBitPattern(string? spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return string.Empty;
            string s = new string(spec.Where(c => !char.IsWhiteSpace(c) && c != '_').ToArray());

            int? bitLimit = null;
            if (s.StartsWith('{'))
            {
                int close = s.IndexOf('}');
                if (close < 2 || !int.TryParse(s[1..close], out int lim) || lim < 1) return string.Empty;
                bitLimit = lim;
                s = s[(close + 1)..];
            }

            string bits;
            if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase) && !bitLimit.HasValue)
            {
                bits = s[2..];
                if (bits.Length == 0 || bits.Any(c => c is not ('0' or '1'))) return string.Empty;
            }
            else if (!bitLimit.HasValue && !s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && s.All(c => c is '0' or '1'))
            {
                bits = s;
            }
            else
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
                if (s.Length == 0 || !s.All(Uri.IsHexDigit)) return string.Empty;
                var sb = new StringBuilder(s.Length * 4);
                foreach (char c in s)
                    sb.Append(Convert.ToString(Convert.ToInt32(c.ToString(), 16), 2).PadLeft(4, '0'));
                bits = sb.ToString();
            }

            if (bitLimit.HasValue)
                bits = bitLimit.Value <= bits.Length ? bits[..bitLimit.Value] : string.Empty;
            return bits.Length <= 256 ? bits : string.Empty;
        }

        public double SyncMinUs { get; init; }
        public double SyncMaxUs { get; init; }
        public int[] ValidBitLengths { get; init; } = Array.Empty<int>();
        public bool HasPilotPulseAfterSync { get; init; }
        public bool LongHighIsOne { get; init; } = true;
        public double ToleranceRatio { get; init; } = 0.35;
        public PacketFieldDefinition[] Fields { get; init; } = Array.Empty<PacketFieldDefinition>();
        public PacketChecksumDefinition? Checksum { get; init; }

        /// <summary>
        /// Named alternative field layouts for devices that share this signature's framing (see <see cref="PacketFieldLayout"/>).
        /// They never affect decoding; only which fields the Dissector and synthesizer apply.
        /// </summary>
        public PacketFieldLayout[] FieldLayouts { get; init; } = Array.Empty<PacketFieldLayout>();

        /// <summary>
        /// The layout named <paramref name="layoutName"/> (case-insensitive), or null when blank or not defined.
        /// </summary>
        public PacketFieldLayout? FindFieldLayout(string? layoutName)
        {
            if (string.IsNullOrWhiteSpace(layoutName) || FieldLayouts == null) return null;
            string key = layoutName.Trim();
            return FieldLayouts.FirstOrDefault(l => string.Equals(l.Name, key, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// This signature with the named layout's fields and checksum in place of its own. Returns the signature
        /// unchanged when the layout is blank or not defined.
        /// </summary>
        public ProtocolSignature WithFieldLayout(string? layoutName)
        {
            var layout = FindFieldLayout(layoutName);
            return layout == null
                ? this
                : this with { Fields = layout.Fields ?? Array.Empty<PacketFieldDefinition>(), Checksum = layout.Checksum };
        }

        public ProtocolSignature()
        {
        }

        public ProtocolSignature(
            string Name,
            double TeShortUs,
            double TeLongUs,
            double SyncMinUs,
            double SyncMaxUs,
            int[] ValidBitLengths,
            bool HasPilotPulseAfterSync,
            bool LongHighIsOne,
            double ToleranceRatio = 0.35)
        {
            this.Name = Name;
            this.TeShortUs = TeShortUs;
            this.TeLongUs = TeLongUs;
            this.SyncMinUs = SyncMinUs;
            this.SyncMaxUs = SyncMaxUs;
            this.ValidBitLengths = ValidBitLengths;
            this.HasPilotPulseAfterSync = HasPilotPulseAfterSync;
            this.LongHighIsOne = LongHighIsOne;
            this.ToleranceRatio = ToleranceRatio;
        }

        /// <summary>
        /// Parses an rtl_433 flex decoder command or definition string.
        /// Example: "-X 'n=Intertechno,m=OOK_PWM,s=380,l=1140,r=9000,g=1000,bits=24'"
        /// or: "n=Kerui,s=330,l=990,r=10000,bits=20,24"
        /// </summary>
        public static ProtocolSignature FromRtl433Flex(string flexStr, int[]? defaultBitLengths = null)
        {
            if (string.IsNullOrWhiteSpace(flexStr))
                throw new ArgumentException("Flex decoder string cannot be empty.", nameof(flexStr));

            string clean = flexStr.Trim();
            if (clean.StartsWith("-X", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean.Substring(2).Trim();
            }
            clean = clean.Trim('\'', '\"', ' ');

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parts = clean.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            string lastKey = "";
            foreach (var rawPart in parts)
            {
                var part = rawPart.Trim();
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    lastKey = part.Substring(0, eq).Trim();
                    dict[lastKey] = part.Substring(eq + 1).Trim();
                }
                else if (!string.IsNullOrEmpty(lastKey))
                {
                    dict[lastKey] += "," + part;
                }
            }

            string name = dict.TryGetValue("n", out var nVal) ? nVal : dict.GetValueOrDefault("name", "rtl_433 Flex");

            double shortUs = 0;
            if (dict.TryGetValue("s", out var sVal) || dict.TryGetValue("short", out sVal))
                double.TryParse(sVal, NumberStyles.Float, CultureInfo.InvariantCulture, out shortUs);
            if (shortUs <= 0) shortUs = 350;

            double longUs = 0;
            if (dict.TryGetValue("l", out var lVal) || dict.TryGetValue("long", out lVal))
                double.TryParse(lVal, NumberStyles.Float, CultureInfo.InvariantCulture, out longUs);
            if (longUs <= 0) longUs = shortUs * 3.0;

            double resetUs = 0;
            if (dict.TryGetValue("r", out var rVal) || dict.TryGetValue("reset", out rVal))
                double.TryParse(rVal, NumberStyles.Float, CultureInfo.InvariantCulture, out resetUs);
            if (resetUs <= 0) resetUs = shortUs * 28.0;

            double syncMin = resetUs * 0.70;
            double syncMax = resetUs * 2.2;

            List<int> bitLengths = new();
            if (dict.TryGetValue("bits", out var bVal) || dict.TryGetValue("len", out bVal))
            {
                var bitParts = bVal.Split(new[] { ',', ' ', '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var bp in bitParts)
                {
                    if (int.TryParse(bp.Trim(), out int b))
                        bitLengths.Add(b);
                }
            }

            if (bitLengths.Count == 0)
            {
                bitLengths = defaultBitLengths != null && defaultBitLengths.Length > 0
                    ? new List<int>(defaultBitLengths)
                    : new List<int> { 24 };
            }

            bool hasPilot = false;
            if (dict.TryGetValue("pilot", out var pVal) || dict.TryGetValue("has_pilot", out pVal))
            {
                hasPilot = pVal == "1" || pVal.Equals("true", StringComparison.OrdinalIgnoreCase);
            }

            bool longHighIsOne = true;
            if (dict.TryGetValue("inv", out var invVal) || dict.TryGetValue("invert", out invVal) || dict.TryGetValue("inverted", out invVal))
            {
                if (invVal == "1" || invVal.Equals("true", StringComparison.OrdinalIgnoreCase))
                    longHighIsOne = false;
            }

            double tolerance = 0.35;
            if (dict.TryGetValue("tol", out var tolVal) || dict.TryGetValue("tolerance", out tolVal))
            {
                if (double.TryParse(tolVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTol))
                    tolerance = Math.Clamp(parsedTol, 0.10, 0.60);
            }

            var sig = new ProtocolSignature(
                Name: name,
                TeShortUs: Math.Round(shortUs, 1),
                TeLongUs: Math.Round(longUs, 1),
                SyncMinUs: Math.Round(syncMin, 0),
                SyncMaxUs: Math.Round(syncMax, 0),
                ValidBitLengths: bitLengths.Distinct().OrderBy(x => x).ToArray(),
                HasPilotPulseAfterSync: hasPilot,
                LongHighIsOne: longHighIsOne,
                ToleranceRatio: tolerance);

            // rtl_433 Manchester (OOK_MC_ZEROBIT / FSK_MC_ZEROBIT): s = half-bit width, preamble = sync word
            if (dict.TryGetValue("m", out var mcVal) && mcVal.Contains("_MC", StringComparison.OrdinalIgnoreCase))
            {
                double halfUs = Math.Round(shortUs, 1);
                return sig with
                {
                    FramingStyle = PhysicalFramingStyle.Manchester,
                    TeShortUs = halfUs,
                    TeLongUs = halfUs * 2,
                    NrzSyncWord = dict.TryGetValue("preamble", out var mcPre) ? mcPre.Trim() : string.Empty,
                    NrzMinPreambleBits = 0
                };
            }

            // rtl_433 PCM modulations (FSK_PCM / OOK_PCM) are fixed-cell NRZ: s = l = bit width, preamble = sync word
            if (dict.TryGetValue("m", out var mVal) && mVal.Contains("PCM", StringComparison.OrdinalIgnoreCase))
            {
                double bitUs = Math.Round(shortUs, 1);
                sig = sig with
                {
                    FramingStyle = PhysicalFramingStyle.FskNrz,
                    TeShortUs = bitUs,
                    TeLongUs = bitUs,
                    NrzSyncWord = dict.TryGetValue("preamble", out var preVal) ? preVal.Trim() : string.Empty
                };
            }

            return sig;
        }

        /// <summary>
        /// Converts an Arduino rc-switch Protocol definition into a ProtocolSignature.
        /// Example Protocol 1: { 350, { 1, 31 }, { 1, 3 }, { 3, 1 }, false }
        /// </summary>
        public static ProtocolSignature FromRcSwitch(
            string name,
            int pulseLengthUs,
            (int high, int low) sync,
            (int high, int low) zero,
            (int high, int low) one,
            bool inverted = false,
            int[]? validBitLengths = null,
            double toleranceRatio = 0.38)
        {
            return FromRcSwitch(
                name,
                pulseLengthUs,
                sync.high,
                sync.low,
                zero.high,
                zero.low,
                one.high,
                one.low,
                inverted,
                validBitLengths,
                toleranceRatio);
        }

        /// <summary>
        /// Converts pulse multipliers from an rc-switch Protocol definition into a ProtocolSignature.
        /// </summary>
        public static ProtocolSignature FromRcSwitch(
            string name,
            int pulseLengthUs,
            int syncHighMultiplier,
            int syncLowMultiplier,
            int zeroHighMultiplier,
            int zeroLowMultiplier,
            int oneHighMultiplier,
            int oneLowMultiplier,
            bool inverted = false,
            int[]? validBitLengths = null,
            double toleranceRatio = 0.38)
        {
            if (pulseLengthUs <= 0)
                throw new ArgumentOutOfRangeException(nameof(pulseLengthUs), "Pulse length must be positive.");

            double teShort = pulseLengthUs * Math.Min(zeroHighMultiplier, oneHighMultiplier);
            if (teShort <= 0) teShort = pulseLengthUs;
            double teLong = pulseLengthUs * Math.Max(zeroHighMultiplier, oneHighMultiplier);
            if (teLong <= teShort) teLong = pulseLengthUs * 2.0;

            double syncUs = pulseLengthUs * syncLowMultiplier;
            double syncMin = syncUs * 0.70;
            double syncMax = syncUs * 1.50;

            bool longHighIsOne = !inverted;
            if (zeroHighMultiplier > oneHighMultiplier)
            {
                longHighIsOne = inverted;
            }

            return new ProtocolSignature(
                Name: name,
                TeShortUs: Math.Round(teShort, 1),
                TeLongUs: Math.Round(teLong, 1),
                SyncMinUs: Math.Round(syncMin, 0),
                SyncMaxUs: Math.Round(syncMax, 0),
                ValidBitLengths: validBitLengths ?? new[] { 24 },
                HasPilotPulseAfterSync: syncHighMultiplier > syncLowMultiplier,
                LongHighIsOne: longHighIsOne,
                ToleranceRatio: toleranceRatio);
        }

        /// <summary>
        /// Convenience helper for standard Flipper Zero Sub-GHz PWM keys (nominal 1:3 duty cycle).
        /// Example: "Princeton", 375µs, 24-bit.
        /// </summary>
        public static ProtocolSignature FromFlipper(string name, int teUs, int bitCount = 24, double toleranceRatio = 0.40)
        {
            return new ProtocolSignature(
                Name: name,
                TeShortUs: teUs,
                TeLongUs: teUs * 3.0,
                SyncMinUs: teUs * 20.0,
                SyncMaxUs: teUs * 40.0,
                ValidBitLengths: new[] { bitCount },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: toleranceRatio);
        }
    }

    /// <summary>
    /// Multi-stage Protocol Decoder Engine:
    /// 1. Matches pulse streams against known Sub-GHz protocol signatures (CAME, Princeton/PT2262, Nice FLO, EV1527, Chamberlain/Linear, rc-switch).
    /// 2. Runs a 1D K-Means / Histogram clustering analyzer to automatically identify unknown signals and decode their packets.
    /// </summary>
    public sealed class ProtocolDecoderEngine
    {
        private static readonly object _signaturesLock = new();
        private static readonly List<ProtocolSignature> _knownSignatures = new();

        static ProtocolDecoderEngine()
        {
            ResetSignaturesToDefault();
            TryLoadDefaultJsonFile();
        }

        /// <summary>
        /// Gets all currently registered Sub-GHz protocol signatures.
        /// </summary>
        public static IReadOnlyList<ProtocolSignature> KnownSignatures
        {
            get
            {
                lock (_signaturesLock)
                {
                    return _knownSignatures.ToArray();
                }
            }
        }

        /// <summary>
        /// Registers or updates a protocol signature in the engine.
        /// </summary>
        public static void RegisterSignature(ProtocolSignature signature)
        {
            if (signature == null)
                throw new ArgumentNullException(nameof(signature));

            var enriched = EnsureDefaultDissectorSchema(signature);

            lock (_signaturesLock)
            {
                int existingIdx = _knownSignatures.FindIndex(s => string.Equals(s.Name, enriched.Name, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    _knownSignatures[existingIdx] = enriched;
                }
                else
                {
                    _knownSignatures.Add(enriched);
                }
            }
        }

        /// <summary>
        /// Looks up a registered protocol signature by protocol name or prefix (e.g. "CAME 12bit" -> "CAME", "AcuRite 606TX" -> "AcuRite 606TX").
        /// </summary>
        public static ProtocolSignature? FindSignature(string? protocolName)
        {
            if (string.IsNullOrWhiteSpace(protocolName))
                return null;

            string clean = protocolName.Trim();
            int fskIdx = clean.IndexOf(" (2-FSK)", StringComparison.OrdinalIgnoreCase);
            if (fskIdx > 0)
            {
                clean = clean[..fskIdx].Trim();
            }

            lock (_signaturesLock)
            {
                var exact = _knownSignatures.FirstOrDefault(s => string.Equals(s.Name, clean, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                    return exact;

                // Match "<Name> <N>bit" suffix added by TryDecodeWithSignature
                return _knownSignatures
                    .OrderByDescending(s => s.Name.Length)
                    .FirstOrDefault(s => clean.StartsWith(s.Name + " ", StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Registers a collection of protocol signatures in the engine.
        /// </summary>
        public static void RegisterSignatures(IEnumerable<ProtocolSignature> signatures)
        {
            if (signatures == null)
                throw new ArgumentNullException(nameof(signatures));

            foreach (var sig in signatures)
            {
                RegisterSignature(sig);
            }
        }

        /// <summary>
        /// Removes a registered protocol signature by name.
        /// </summary>
        public static bool RemoveSignature(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            lock (_signaturesLock)
            {
                return _knownSignatures.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
            }
        }

        /// <summary>
        /// Parses and registers an rtl_433 flex decoder string.
        /// Example: "-X 'n=Intertechno,m=OOK_PWM,s=380,l=1140,r=9000,g=1000,bits=24'"
        /// </summary>
        public static ProtocolSignature RegisterRtl433Flex(string flexStr, int[]? defaultBitLengths = null)
        {
            var sig = ProtocolSignature.FromRtl433Flex(flexStr, defaultBitLengths);
            RegisterSignature(sig);
            return sig;
        }

        /// <summary>
        /// Converts and registers an Arduino rc-switch Protocol definition.
        /// </summary>
        public static ProtocolSignature RegisterRcSwitch(
            string name,
            int pulseLengthUs,
            (int high, int low) sync,
            (int high, int low) zero,
            (int high, int low) one,
            bool inverted = false,
            int[]? validBitLengths = null,
            double toleranceRatio = 0.38)
        {
            var sig = ProtocolSignature.FromRcSwitch(name, pulseLengthUs, sync, zero, one, inverted, validBitLengths, toleranceRatio);
            RegisterSignature(sig);
            return sig;
        }

        /// <summary>
        /// Ingests protocol signatures from a JSON file path or direct JSON string.
        /// Returns the count of signatures successfully loaded and registered.
        /// </summary>
        public static int LoadSignaturesFromJson(string jsonOrFilePath)
        {
            var loaded = ParseSignatures(jsonOrFilePath);
            RegisterSignatures(loaded);
            return loaded.Count;
        }

        /// <summary>The signatures in a JSON file or string, without registering them; none when it can't be read.</summary>
        internal static IReadOnlyList<ProtocolSignature> ParseSignatures(string jsonOrFilePath)
        {
            if (string.IsNullOrWhiteSpace(jsonOrFilePath))
                return Array.Empty<ProtocolSignature>();

            string jsonContent;
            if (File.Exists(jsonOrFilePath))
            {
                jsonContent = File.ReadAllText(jsonOrFilePath);
            }
            else
            {
                jsonContent = jsonOrFilePath;
            }

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            };

            List<ProtocolSignature>? loaded = null;
            try
            {
                loaded = JsonSerializer.Deserialize<List<ProtocolSignature>>(jsonContent, options);
            }
            catch
            {
                try
                {
                    var single = JsonSerializer.Deserialize<ProtocolSignature>(jsonContent, options);
                    if (single != null)
                        loaded = new List<ProtocolSignature> { single };
                }
                catch
                {
                    return Array.Empty<ProtocolSignature>();
                }
            }

            return loaded ?? (IReadOnlyList<ProtocolSignature>)Array.Empty<ProtocolSignature>();
        }

        /// <summary>
        /// Exports all currently registered protocol signatures to formatted JSON.
        /// </summary>
        public static string ExportSignaturesToJson(bool indented = true)
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = indented
            };

            lock (_signaturesLock)
            {
                return JsonSerializer.Serialize(_knownSignatures, options);
            }
        }

        /// <summary>
        /// Resets all registered signatures to the standard built-in defaults.
        /// </summary>
        public static void ResetSignaturesToDefault()
        {
            lock (_signaturesLock)
            {
                _knownSignatures.Clear();
                foreach (var sig in GetDefaultSignatures())
                {
                    _knownSignatures.Add(EnsureDefaultDissectorSchema(sig));
                }
            }
        }

        private static void TryLoadDefaultJsonFile()
        {
            try
            {
                string[] candidatePaths = new[]
                {
                    Path.Combine(AppContext.BaseDirectory, "Protocols", "protocols.json"),
                    Path.Combine("Protocols", "protocols.json"),
                    Path.Combine(AppContext.BaseDirectory, "protocols.json"),
                    "protocols.json"
                };

                foreach (var path in candidatePaths)
                {
                    if (File.Exists(path))
                    {
                        LoadSignaturesFromJson(path);
                        break;
                    }
                }
            }
            catch
            {
                // Fallback to built-in defaults
            }
        }

        private static List<ProtocolSignature> GetDefaultSignatures() => new()
        {
            // CAME 12/24-bit: Sync (~11-18ms LOW) + Pilot (1x Te HIGH ~320us), then (LOW, HIGH) pairs where Bit 0 = (1T Low, 2T High), Bit 1 = (2T Low, 1T High)
            new(
                Name: "CAME",
                TeShortUs: 325,
                TeLongUs: 650,
                SyncMinUs: 8_000,
                SyncMaxUs: 24_000,
                ValidBitLengths: new[] { 12, 24 },
                HasPilotPulseAfterSync: true,
                LongHighIsOne: false,
                ToleranceRatio: 0.40),

            // Princeton / PT2262 24-bit: (HIGH, LOW) pairs where Bit 0 = (1T High, 3T Low), Bit 1 = (3T High, 1T Low), Sync = (1T High, 31-36T Low)
            // Covers Flipper Zero Princeton TE=350us..400us+ (nominal 375us / 1125us)
            new(
                Name: "Princeton (PT2262)",
                TeShortUs: 375,
                TeLongUs: 1125,
                SyncMinUs: 8_000,
                SyncMaxUs: 20_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.42),

            // Nice FLO 12/24-bit: Same structure as CAME but with TeShort = 700us, TeLong = 1400us
            new(
                Name: "Nice FLO",
                TeShortUs: 700,
                TeLongUs: 1400,
                SyncMinUs: 16_000,
                SyncMaxUs: 36_000,
                ValidBitLengths: new[] { 12, 24 },
                HasPilotPulseAfterSync: true,
                LongHighIsOne: false,
                ToleranceRatio: 0.38),

            // EV1527 24-bit (fast ~280-325us Te 1:3 PWM learning code remotes)
            new(
                Name: "EV1527",
                TeShortUs: 300,
                TeLongUs: 900,
                SyncMinUs: 7_500,
                SyncMaxUs: 14_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.25),

            // Linear / MegaCode / 10-bit & 12-bit dip-switch remotes (1:2 duty cycle: TeShort = 500us, TeLong = 1000us)
            new(
                Name: "Linear",
                TeShortUs: 500,
                TeLongUs: 1000,
                SyncMinUs: 10_000,
                SyncMaxUs: 25_000,
                ValidBitLengths: new[] { 10, 12 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.32),

            // rc-switch Protocol 1 / SC2260 (350µs base)
            new(
                Name: "rc-switch 1 (SC2260)",
                TeShortUs: 350,
                TeLongUs: 1050,
                SyncMinUs: 7_500,
                SyncMaxUs: 15_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 2 (650µs base, 1:2 duty)
            new(
                Name: "rc-switch 2",
                TeShortUs: 650,
                TeLongUs: 1300,
                SyncMinUs: 4_500,
                SyncMaxUs: 10_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 3 (100µs base)
            new(
                Name: "rc-switch 3",
                TeShortUs: 400,
                TeLongUs: 900,
                SyncMinUs: 5_000,
                SyncMaxUs: 11_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 4 / Intertechno (380µs base)
            new(
                Name: "rc-switch 4 (Intertechno)",
                TeShortUs: 380,
                TeLongUs: 1140,
                SyncMinUs: 1_800,
                SyncMaxUs: 4_500,
                ValidBitLengths: new[] { 24, 32 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 5 (500µs base, 1:2 duty)
            new(
                Name: "rc-switch 5",
                TeShortUs: 500,
                TeLongUs: 1000,
                SyncMinUs: 5_000,
                SyncMaxUs: 10_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 6 / HT6P20B (450µs base, inverted)
            new(
                Name: "HT6P20B (rc-switch 6)",
                TeShortUs: 450,
                TeLongUs: 900,
                SyncMinUs: 7_000,
                SyncMaxUs: 15_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: false,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 7 (150µs base, 1:6 duty)
            new(
                Name: "rc-switch 7",
                TeShortUs: 150,
                TeLongUs: 900,
                SyncMinUs: 6_000,
                SyncMaxUs: 14_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 8 (200µs base, 1:6 duty)
            new(
                Name: "rc-switch 8",
                TeShortUs: 200,
                TeLongUs: 1200,
                SyncMinUs: 1_800,
                SyncMaxUs: 4_500,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // rc-switch Protocol 10 (400µs base, 1:2 duty)
            new(
                Name: "rc-switch 10",
                TeShortUs: 400,
                TeLongUs: 800,
                SyncMinUs: 8_000,
                SyncMaxUs: 16_000,
                ValidBitLengths: new[] { 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // Kerui Alarm Sensor (EV1527 330µs, 20/24 bit)
            new(
                Name: "Kerui D026 / Alarm",
                TeShortUs: 330,
                TeLongUs: 990,
                SyncMinUs: 7_500,
                SyncMaxUs: 16_000,
                ValidBitLengths: new[] { 20, 24 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.35),

            // Nexa / HomeEasy (250µs / 1250µs, 32/64 bit)
            new(
                Name: "Nexa / HomeEasy",
                TeShortUs: 250,
                TeLongUs: 1250,
                SyncMinUs: 7_500,
                SyncMaxUs: 14_000,
                ValidBitLengths: new[] { 32, 64 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.38),

            // Dooya Blind (360µs / 720µs, 40 bit)
            new(
                Name: "Dooya Blind",
                TeShortUs: 360,
                TeLongUs: 720,
                SyncMinUs: 4_000,
                SyncMaxUs: 9_000,
                ValidBitLengths: new[] { 40 },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true,
                ToleranceRatio: 0.35),

            // LaCrosse TX141TH-Bv2 (40-bit PWM temperature / humidity sensor): 4 wide sync pulses before each of 4+ repeats.
            // Built in here only, not in the shipped protocols.json.
            new ProtocolSignature
            {
                Name = "LaCrosse TX141",
                Version = 1,
                Category = "Weather & Telemetry Sensors",
                FramingStyle = PhysicalFramingStyle.Pwm,
                TeShortUs = 250,
                TeLongUs = 485,
                SyncMinUs = 8_000,
                SyncMaxUs = 20_000,
                ValidBitLengths = new[] { 40 },
                HasPilotPulseAfterSync = false,
                LongHighIsOne = true,
                ToleranceRatio = 0.25,
                Fields = new PacketFieldDefinition[]
                {
                    new() { Name = "Sensor ID", Description = "8-bit identifier, new after a battery change", BitOffset = 0, BitLength = 8, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                    new() { Name = "Battery", Description = "Transmitter battery status (0 = OK, 1 = LOW)", BitOffset = 8, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "LOW", FalseLabel = "OK", ColorHex = "#34d399" },
                    new() { Name = "TX Button", Description = "Manual transmit button flag", BitOffset = 9, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "Pressed", FalseLabel = "Idle", ColorHex = "#f59e0b" },
                    new() { Name = "Channel", Description = "2-bit sensor channel", BitOffset = 10, BitLength = 2, FieldType = PacketFieldType.UnsignedInt, DecimalPlaces = 0, ColorHex = "#c084fc" },
                    new() { Name = "Temperature", Description = "12-bit temperature ((raw - 500) * 0.1 °C)", BitOffset = 12, BitLength = 12, FieldType = PacketFieldType.UnsignedInt, PreOffset = -500, Scale = 0.1, DecimalPlaces = 1, Unit = "°C", AppendFahrenheit = true, ColorHex = "#fb7185" },
                    new() { Name = "Humidity", Description = "Relative humidity", BitOffset = 24, BitLength = 8, FieldType = PacketFieldType.UnsignedInt, DecimalPlaces = 0, Unit = "%", ColorHex = "#22d3ee" },
                    new() { Name = "Checksum", Description = "Reflected LFSR-8 digest (gen 0x31, key 0xF4) over bytes 0..3", BitOffset = 32, BitLength = 8, FieldType = PacketFieldType.Checksum, ColorHex = "#a855f7" }
                },
                Checksum = new PacketChecksumDefinition
                {
                    Algorithm = PacketChecksumAlgorithm.Lfsr,
                    DataStartBit = 0,
                    DataBitLength = 32,
                    ChecksumBitOffset = 32,
                    ChecksumBitLength = 8,
                    Polynomial = 0x31,
                    InitialValue = 0xF4,
                    ReflectIn = true
                }
            },

            // Nexus-TH and its many rebadges (36-bit PPM temperature / humidity sensor), 12 repeats with a ~4 ms gap between them.
            // Built in here only, not in the shipped protocols.json.
            new ProtocolSignature
            {
                Name = "Nexus-TH",
                Version = 1,
                Category = "Weather & Telemetry Sensors",
                FramingStyle = PhysicalFramingStyle.Ppm,
                PpmMarkUs = 500,
                TeShortUs = 1000,
                TeLongUs = 2000,
                SyncMinUs = 3_500,
                SyncMaxUs = 5_000,
                ValidBitLengths = new[] { 36 },
                HasPilotPulseAfterSync = false,
                LongHighIsOne = false,
                RequireTrailerStopPulse = true,
                ToleranceRatio = 0.30,
                Fields = new PacketFieldDefinition[]
                {
                    new() { Name = "Sensor ID", Description = "8-bit identifier, new after a battery change", BitOffset = 0, BitLength = 8, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                    new() { Name = "Battery", Description = "Transmitter battery status (1 = OK, 0 = LOW)", BitOffset = 8, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "OK", FalseLabel = "LOW", ColorHex = "#34d399" },
                    new() { Name = "TX Button", Description = "Probably the manual transmit button flag; normally 0", BitOffset = 9, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "Pressed", FalseLabel = "Idle", ColorHex = "#f59e0b" },
                    new() { Name = "Channel", Description = "2-bit sensor channel, sent as one less than its number", BitOffset = 10, BitLength = 2, FieldType = PacketFieldType.UnsignedInt, PostOffset = 1, DecimalPlaces = 0, ColorHex = "#c084fc" },
                    new() { Name = "Temperature", Description = "12-bit signed temperature (raw * 0.1 °C)", BitOffset = 12, BitLength = 12, FieldType = PacketFieldType.SignedIntTwosComplement, Scale = 0.1, DecimalPlaces = 1, Unit = "°C", AppendFahrenheit = true, ColorHex = "#fb7185" },
                    new() { Name = "Fixed Bits", Description = "Always 1111. The protocol has no checksum, so this is checked instead", BitOffset = 24, BitLength = 4, FieldType = PacketFieldType.Checksum, ColorHex = "#a855f7" },
                    new() { Name = "Humidity", Description = "Relative humidity", BitOffset = 28, BitLength = 8, FieldType = PacketFieldType.UnsignedInt, DecimalPlaces = 0, Unit = "%", ColorHex = "#22d3ee" }
                },
                // A linear map without columns is a constant: only packets with the fixed 1111 are accepted
                Checksum = new PacketChecksumDefinition
                {
                    Algorithm = PacketChecksumAlgorithm.LinearMap,
                    DataStartBit = 0,
                    DataBitLength = 24,
                    ChecksumBitOffset = 24,
                    ChecksumBitLength = 4,
                    FinalXor = 0xF
                }
            },

            // AcuRite 606TX / Technoline TX960 (32-bit PPM weather sensor with LFSR-8 CRC)
            new ProtocolSignature
            {
                Name = "AcuRite 606TX",
                Version = 1,
                Category = "Weather & Telemetry Sensors",
                FramingStyle = PhysicalFramingStyle.Ppm,
                PpmMarkUs = 800,
                TeShortUs = 1770,
                TeLongUs = 3850,
                SyncMinUs = 5_000,
                SyncMaxUs = 15_000,
                ValidBitLengths = new[] { 32 },
                HasPilotPulseAfterSync = false,
                LongHighIsOne = false,
                RequireTrailerStopPulse = true,
                ToleranceRatio = 0.40,
                Checksum = new PacketChecksumDefinition
                {
                    Algorithm = PacketChecksumAlgorithm.Lfsr8,
                    DataStartBit = 0,
                    DataBitLength = 24,
                    ChecksumBitOffset = 24,
                    ChecksumBitLength = 8,
                    Polynomial = 0x98,
                    InitialValue = 0xF1,
                    FinalXor = 0x00
                }
            }
        };

        /// <summary>
        /// Unsaved draft signature (e.g. a Protocol Studio live preview) this engine instance decodes with,
        /// in place of the registered signature of the same name.
        /// </summary>
        public ProtocolSignature? DraftSignatureOverride { get; set; }

        /// <summary>
        /// Decode registered protocols only: the generic Manchester, NRZ and PWM decoders, which guess at an unknown
        /// signal, are skipped. For unattended decoding (Telemetry Hub), where a guess would be logged as a reading.
        /// </summary>
        public bool RegisteredProtocolsOnly { get; set; }

        /// <summary>
        /// The registered protocols to try, by name, or null for all. Applied before decoding rather than to its results,
        /// because of protocols that read the same bits only one is reported, and it might be one not asked for.
        /// </summary>
        public IReadOnlySet<string>? AcceptedProtocols { get; set; }

        private IReadOnlyList<ProtocolSignature> GetActiveSignatures()
        {
            var known = KnownSignatures;
            if (AcceptedProtocols is { } accepted)
                known = known.Where(s => accepted.Contains(s.Name)).ToArray();
            var draft = DraftSignatureOverride;
            if (draft == null)
                return known;

            var active = new List<ProtocolSignature>(known.Count + 1);
            bool replaced = false;
            foreach (var sig in known)
            {
                if (!replaced && string.Equals(sig.Name, draft.Name, StringComparison.OrdinalIgnoreCase))
                {
                    active.Add(draft);
                    replaced = true;
                }
                else
                {
                    active.Add(sig);
                }
            }
            if (!replaced)
                active.Add(draft);
            return active;
        }

        /// <summary>
        /// Analyzes a sliced pulse stream using Known Signature Matching, Universal PWM Histogram Clustering,
        /// Manchester Bi-Phase Decoding, and FSK/NRZ Preamble+Sync Packet Decoding.
        /// </summary>
        public BurstAnalysisSummary Analyze(ReadOnlySpan<PulseSymbol> pulses, bool isFsk = false, double fskDeviationKHz = 0.0)
        {
            if (pulses.Length < 8)
            {
                return new BurstAnalysisSummary { TotalPulses = pulses.Length };
            }

            // 1. Run 1D K-Means / Histogram clustering on pulse durations to discover T0, T1, Sync, and cluster tightness
            var (tShort, nShort, tLong, nLong, tSync, nSync, clusterCv) = ClusterPulseDurations(pulses);

            var discoveredPackets = new List<DecodedPacket>();
            var allMatchedInstances = new List<DecodedPacket>();

            // 2. Try matching against all Known Signatures first (validates bit period, duty ratio, and sync boundaries!)
            var signatureCandidates = new List<DecodedPacket>();
            foreach (var sig in GetActiveSignatures())
            {
                if (sig.FramingStyle == PhysicalFramingStyle.FskNrz)
                {
                    // NRZ runs pack several bits into one pulse, so the pulses-per-bit pre-check below does not apply.
                    // Runs regardless of isFsk: golden vectors and OOK PCM links arrive without the FSK flag.
                    foreach (var nm in TryDecodeFskNrzWithSignature(pulses, sig, fskDeviationKHz))
                    {
                        var tagged = TagPacketModulation(nm, isFsk, fskDeviationKHz);
                        allMatchedInstances.Add(tagged);
                        AddOrIncrementPacket(signatureCandidates, tagged);
                    }
                    continue;
                }

                if (sig.FramingStyle == PhysicalFramingStyle.Manchester)
                {
                    // One or two pulses per bit, so the pulses-per-bit pre-check below does not apply either
                    foreach (var mm in TryDecodeManchesterWithSignature(pulses, sig, fskDeviationKHz))
                    {
                        var tagged = TagPacketModulation(mm, isFsk, fskDeviationKHz);
                        allMatchedInstances.Add(tagged);
                        AddOrIncrementPacket(signatureCandidates, tagged);
                    }
                    continue;
                }

                if (sig.ValidBitLengths.Length > 0 && pulses.Length < sig.ValidBitLengths.Min() * 2)
                    continue;

                if (sig.FramingStyle == PhysicalFramingStyle.IrPulseDistance)
                {
                    // IR-over-RF repeaters may ride on either OOK or FSK, so run regardless of isFsk.
                    foreach (var irm in TryDecodeIrPulseDistanceWithSignature(pulses, sig))
                    {
                        var tagged = TagPacketModulation(irm, isFsk, fskDeviationKHz);
                        allMatchedInstances.Add(tagged);
                        AddOrIncrementPacket(signatureCandidates, tagged);
                    }
                    continue;
                }

                if (sig.FramingStyle == PhysicalFramingStyle.Ppm)
                {
                    // Runs on FSK too (gap-coded data on a 2-FSK link)
                    foreach (var pm in TryDecodePpmWithSignature(pulses, sig))
                    {
                        var tagged = TagPacketModulation(pm, isFsk, fskDeviationKHz);
                        allMatchedInstances.Add(tagged);
                        AddOrIncrementPacket(signatureCandidates, tagged);
                    }
                    continue;
                }

                // Fast Hot-Path Pre-Filter: skip PWM signatures whose TeShort is nowhere near the clustered short pulse width
                if (tShort > 60 && sig.TeShortUs > 0)
                {
                    double ratio = tShort / sig.TeShortUs;
                    if (ratio < 0.35 || ratio > 2.65)
                        continue;
                }

                var matches = TryDecodeWithSignature(pulses, sig);
                foreach (var m in matches)
                {
                    if (sig.Checksum != null && sig.Checksum.Algorithm != PacketChecksumAlgorithm.None &&
                        !VerifySignatureChecksum(m.Binary, sig.Checksum))
                    {
                        continue;
                    }

                    var tagged = TagPacketModulation(m, isFsk, fskDeviationKHz);
                    allMatchedInstances.Add(tagged);
                    AddOrIncrementPacket(signatureCandidates, tagged);
                }
            }

            // Deduplicate overlapping protocol signatures that decoded the exact same bit string by picking the closest timing match.
            // On a tie the draft being edited / validated wins, so a renamed copy of a protocol is not shadowed by the original.
            string? draftName = DraftSignatureOverride?.Name;
            foreach (var group in signatureCandidates.GroupBy(p => p.Binary))
            {
                var best = group
                    .OrderByDescending(p => p.RepeatCount)
                    .ThenByDescending(p => p.Confidence)
                    .ThenByDescending(p => draftName != null && p.ProtocolName.StartsWith(draftName, StringComparison.OrdinalIgnoreCase))
                    .First();
                discoveredPackets.Add(best);
            }

            // If a shorter protocol candidate overlaps in time with a longer (e.g. 24-bit) matched packet,
            // discard only the spurious shorter prefix/fragment from that same burst.
            var longPackets = discoveredPackets.Where(p => p.BitCount >= 24).ToList();
            if (longPackets.Count > 0)
            {
                discoveredPackets.RemoveAll(shortPkt =>
                    shortPkt.BitCount < 24 &&
                    longPackets.Any(lp =>
                        shortPkt.BurstStartTimeMs >= lp.BurstStartTimeMs - 2.0 &&
                        shortPkt.BurstEndTimeMs <= lp.BurstEndTimeMs + 2.0));
            }

            // 3. Try Manchester (Bi-Phase) Decoding if no Known PWM signature matched
            if (!RegisteredProtocolsOnly && discoveredPackets.Count == 0 && tShort >= 80 && tLong >= tShort * 1.55 && tLong <= tShort * 2.55)
            {
                var manchesterPackets = TryManchesterDecode(pulses, tShort, tLong, tSync, clusterCv, isFsk, fskDeviationKHz);
                foreach (var mp in manchesterPackets)
                {
                    allMatchedInstances.Add(mp);
                    AddOrIncrementPacket(discoveredPackets, mp);
                }
            }

            // 4. Try NRZ / Preamble + Sync-Word Packet Decoding (especially common in 2-FSK / GFSK)
            if (!RegisteredProtocolsOnly && discoveredPackets.Count == 0)
            {
                var nrzPackets = TryFskNrzDecode(pulses, tSync, isFsk, fskDeviationKHz);
                foreach (var np in nrzPackets)
                {
                    allMatchedInstances.Add(np);
                    AddOrIncrementPacket(discoveredPackets, np);
                }
            }

            // 5. Run Universal Blind PWM Decoder if no known signature, Manchester, or NRZ packet matched AND pulses form tight clusters
            if (!RegisteredProtocolsOnly && discoveredPackets.Count == 0 &&
                tShort >= 120 &&
                tLong >= tShort * 1.6 &&
                tLong <= tShort * 4.5 &&
                clusterCv <= 0.24)
            {
                var blindPackets = TryBlindPwmDecode(pulses, tShort, tLong, tSync, clusterCv);
                foreach (var bp in blindPackets)
                {
                    var tagged = TagPacketModulation(bp, isFsk, fskDeviationKHz);
                    allMatchedInstances.Add(tagged);
                    AddOrIncrementPacket(discoveredPackets, tagged);
                }
            }

            // Collect per-frame PacketSpans and AllSymbols for all instances of the winning decoded packets
            var validInstances = allMatchedInstances
                .Where(inst => discoveredPackets.Any(dp =>
                    dp.ProtocolName == inst.ProtocolName &&
                    dp.Binary == inst.Binary))
                .OrderBy(inst => inst.BurstStartTimeMs)
                .ToList();

            var packetSpans = new List<DecodedPacketSpan>(validInstances.Count);
            var allSymbols = new List<DecodedSymbolSpan>(validInstances.Count * 28);

            foreach (var inst in validInstances)
            {
                packetSpans.Add(new DecodedPacketSpan(
                    ProtocolName: inst.ProtocolName,
                    Hex: inst.Hex,
                    Binary: inst.Binary,
                    BitCount: inst.BitCount,
                    StartTimeMs: inst.BurstStartTimeMs,
                    EndTimeMs: inst.BurstEndTimeMs,
                    TeShortUs: inst.MeasuredTeShortUs,
                    TeLongUs: inst.MeasuredTeLongUs));

                if (inst.Symbols.Length > 0)
                {
                    allSymbols.AddRange(inst.Symbols);
                }
            }

            string encodingGuess = "Noise / No Valid Frame";
            if (discoveredPackets.Count > 0)
            {
                encodingGuess = discoveredPackets[0].ModulationSummary;
            }
            else if (tShort > 100 && tLong > tShort * 1.5 && clusterCv <= 0.25)
            {
                double ratio = tLong / tShort;
                encodingGuess = ratio >= 2.5
                    ? $"Unmatched PWM ~1:3 (T0={tShort:F0}µs, T1={tLong:F0}µs)"
                    : $"Unmatched PWM ~1:2 (T0={tShort:F0}µs, T1={tLong:F0}µs)";
            }

            return new BurstAnalysisSummary
            {
                TotalPulses = pulses.Length,
                ShortPulseMeanUs = Math.Round(tShort, 1),
                ShortPulseCount = nShort,
                LongPulseMeanUs = Math.Round(tLong, 1),
                LongPulseCount = nLong,
                SyncGapMeanUs = Math.Round(tSync, 0),
                SyncGapCount = nSync,
                EncodingGuess = encodingGuess,
                DecodedPackets = discoveredPackets,
                AllSymbols = allSymbols.ToArray(),
                PacketSpans = packetSpans.ToArray()
            };
        }

        private static void AddOrIncrementPacket(List<DecodedPacket> list, DecodedPacket candidate)
        {
            var existing = list.FirstOrDefault(p =>
                p.ProtocolName == candidate.ProtocolName &&
                p.Binary == candidate.Binary);

            if (existing != null)
            {
                // Candidates normally carry RepeatCount = 1; IR pulse-distance frames also fold in their held-button repeat frames.
                existing.RepeatCount += Math.Max(1, candidate.RepeatCount);
            }
            else
            {
                list.Add(candidate);
            }
        }

        /// <summary>
        /// Matches pulse frames against a specific protocol signature.
        /// Uses self-clocking bit period tracking, duty-ratio verification (1:2 vs 1:3), and sync-gap boundary validation
        /// so truncated edge fragments never misidentify as shorter protocols.
        /// </summary>
        private static List<DecodedPacket> TryDecodeWithSignature(ReadOnlySpan<PulseSymbol> pulses, ProtocolSignature sig)
        {
            var results = new List<DecodedPacket>();
            double expectedBitPeriodUs = sig.TeShortUs + sig.TeLongUs;
            double periodTolUs = expectedBitPeriodUs * sig.ToleranceRatio;
            double expectedRatio = sig.TeLongUs / Math.Max(1.0, sig.TeShortUs);
            int maxValidBits = (sig.ValidBitLengths != null && sig.ValidBitLengths.Length > 0) ? sig.ValidBitLengths.Max() : 64;

            bool IsValidInitialPeriod(double lowUs, double highUs) =>
                Math.Abs((lowUs + highUs) - expectedBitPeriodUs) <= periodTolUs;

            int n = pulses.Length;

            if (sig.HasPilotPulseAfterSync)
            {
                // Framing style: [Sync/Quiet LOW] -> [Pilot Short HIGH] -> N pairs of (LOW, HIGH)
                for (int i = 0; i < n; i++)
                {
                    // Pilot pulse is a short HIGH pulse (allow 0.35x to 1.95x TeShort)
                    if (!pulses[i].IsHigh || pulses[i].DurationUs < sig.TeShortUs * 0.35 || pulses[i].DurationUs > sig.TeShortUs * 1.95)
                        continue;

                    bool precededBySync = (i > 0 && !pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= sig.TeLongUs * 2.0);
                    if (!precededBySync && i > 0)
                        continue;

                    double syncUs = (i > 0 && !pulses[i - 1].IsHigh) ? pulses[i - 1].DurationUs : sig.SyncMinUs;

                    var bitPairs = new List<(double LowUs, double HighUs)>(maxValidBits);
                    int p = i + 1;
                    double sumBitPeriod = 0;

                    while (p + 1 < n && !pulses[p].IsHigh && pulses[p + 1].IsHigh && bitPairs.Count < maxValidBits)
                    {
                        double lowUs = pulses[p].DurationUs;
                        double highUs = pulses[p + 1].DurationUs;

                        double refPeriod = bitPairs.Count > 0 ? (sumBitPeriod / bitPairs.Count) : expectedBitPeriodUs;
                        double refTol = bitPairs.Count > 0 ? refPeriod * 0.38 : periodTolUs;

                        if (Math.Abs((lowUs + highUs) - refPeriod) <= refTol &&
                            lowUs >= sig.TeShortUs * 0.30 &&
                            highUs >= sig.TeShortUs * 0.30)
                        {
                            bitPairs.Add((lowUs, highUs));
                            sumBitPeriod += lowUs + highUs;
                            p += 2;
                        }
                        else
                        {
                            break;
                        }
                    }

                    bool followedBySync = (p < n && !pulses[p].IsHigh && pulses[p].DurationUs >= sig.TeLongUs * 1.6);
                    bool cleanFrameEnd = followedBySync || (p >= n - 1 && precededBySync);
                    int bits = bitPairs.Count;

                    if (cleanFrameEnd && sig.ValidBitLengths.Contains(bits))
                    {
                        double minDiff = bitPairs.Min(bp => bp.HighUs - bp.LowUs);
                        double maxDiff = bitPairs.Max(bp => bp.HighUs - bp.LowUs);
                        double midDiff = (maxDiff - minDiff) >= sig.TeShortUs * 0.7
                            ? (minDiff + maxDiff) * 0.5
                            : 0.0;

                        var sb = new StringBuilder(bits);
                        double sumShort = 0; int countShort = 0;
                        double sumLong = 0; int countLong = 0;

                        foreach (var (lowUs, highUs) in bitPairs)
                        {
                            bool isLongHigh = (highUs - lowUs) >= midDiff;
                            if (isLongHigh)
                            {
                                sb.Append(sig.LongHighIsOne ? '1' : '0');
                                sumShort += lowUs; countShort++;
                                sumLong += highUs; countLong++;
                            }
                            else
                            {
                                sb.Append(sig.LongHighIsOne ? '0' : '1');
                                sumLong += lowUs; countLong++;
                                sumShort += highUs; countShort++;
                            }
                        }

                        double avgShort = countShort > 0 ? sumShort / countShort : sig.TeShortUs;
                        double avgLong = countLong > 0 ? sumLong / countLong : sig.TeLongUs;
                        double measuredRatio = avgLong / Math.Max(1.0, avgShort);

                        if (expectedRatio <= 2.2 && (measuredRatio < 1.30 || measuredRatio > 2.65))
                            continue;

                        string bin = sb.ToString();
                        ulong val = ParseBinaryValue(bin);
                        string protoName = $"{sig.Name} {bits}bit";
                        string hexStr = BinaryToHex(bin);

                        double avgBitPeriod = sumBitPeriod / bits;
                        double periodErr = Math.Abs(avgBitPeriod - expectedBitPeriodUs) / expectedBitPeriodUs;
                        double confidence = Math.Clamp(1.0 - periodErr, 0.55, 0.99);

                        int endPulseIdx = Math.Min(n - 1, p - 1);
                        int lastHighIdx = FindLastHighPulseIndex(pulses, i, endPulseIdx);

                        var symbols = new List<DecodedSymbolSpan>(bits + 2);
                        if (precededBySync && i > 0)
                        {
                            var syncPulse = pulses[i - 1];
                            double syncStartMs = (i - 1 == 0)
                                ? Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 1.2)
                                : Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 2.5);
                            symbols.Add(new DecodedSymbolSpan(
                                Kind: DecodedSymbolKind.Sync,
                                Label: "SYNC",
                                BitIndex: -1,
                                StartTimeMs: syncStartMs,
                                EndTimeMs: syncPulse.EndTimeMs,
                                FirstPhaseUs: Math.Round(syncPulse.DurationUs, 1),
                                SecondPhaseUs: 0,
                                ProtocolName: protoName,
                                PacketHex: hexStr));
                        }

                        // Pilot pulse
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: DecodedSymbolKind.Pilot,
                            Label: "P",
                            BitIndex: -1,
                            StartTimeMs: pulses[i].StartTimeMs,
                            EndTimeMs: pulses[i].EndTimeMs,
                            FirstPhaseUs: Math.Round(pulses[i].DurationUs, 1),
                            SecondPhaseUs: 0,
                            ProtocolName: protoName,
                            PacketHex: hexStr));

                        for (int bIdx = 0; bIdx < bits; bIdx++)
                        {
                            var lowP = pulses[i + 1 + bIdx * 2];
                            var highP = pulses[i + 1 + bIdx * 2 + 1];
                            char bitChar = bin[bIdx];
                            symbols.Add(new DecodedSymbolSpan(
                                Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                                Label: bitChar.ToString(),
                                BitIndex: bIdx,
                                StartTimeMs: lowP.StartTimeMs,
                                EndTimeMs: highP.EndTimeMs,
                                FirstPhaseUs: Math.Round(lowP.DurationUs, 1),
                                SecondPhaseUs: Math.Round(highP.DurationUs, 1),
                                ProtocolName: protoName,
                                PacketHex: hexStr));
                        }

                        results.Add(new DecodedPacket
                        {
                            ProtocolName = protoName,
                            IsKnownSignature = true,
                            Binary = bin,
                            Hex = hexStr,
                            RawValue = val,
                            BitCount = bits,
                            MeasuredTeShortUs = Math.Round(avgShort, 1),
                            MeasuredTeLongUs = Math.Round(avgLong, 1),
                            MeasuredSyncUs = Math.Round(syncUs, 0),
                            Confidence = Math.Round(confidence, 3),
                            ModulationSummary = $"PWM ({sig.Name}, T0={avgShort:F0}µs, T1={avgLong:F0}µs)",
                            ReplayTimingsUs = BuildReplayTimings(pulses, i, endPulseIdx),
                            Symbols = symbols.ToArray(),
                            BurstStartTimeMs = pulses[i].StartTimeMs,
                            BurstEndTimeMs = pulses[lastHighIdx].EndTimeMs
                        });

                        i = p - 1;
                    }
                }
            }
            else
            {
                // Standard Framing style (Princeton / PT2262 / EV1527 / Linear):
                // N pairs of (HIGH, LOW), optionally followed by a 1*TE HIGH Stop bit + long Sync LOW gap.
                for (int i = 0; i < n - 1; i++)
                {
                    if (!pulses[i].IsHigh)
                        continue;

                    // Skip standalone preamble/stop HIGH pulse immediately followed by a long Sync LOW gap
                    if (!pulses[i + 1].IsHigh && pulses[i + 1].DurationUs >= sig.TeLongUs * 1.8)
                        continue;

                    if (!IsValidInitialPeriod(pulses[i].DurationUs, pulses[i + 1].DurationUs))
                        continue;

                    bool precededBySync = (i > 0 && !pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= sig.TeShortUs * 7.5);
                    double syncUs = precededBySync ? pulses[i - 1].DurationUs : 0;

                    var bitPairs = new List<(double HighUs, double LowUs)>(maxValidBits);
                    int p = i;
                    double sumBitPeriod = 0;
                    bool followedBySync = false;

                    while (p < n && pulses[p].IsHigh && bitPairs.Count < maxValidBits)
                    {
                        double highUs = pulses[p].DurationUs;
                        double lowUs = (p + 1 < n && !pulses[p + 1].IsHigh) ? pulses[p + 1].DurationUs : -1;

                        double refPeriod = bitPairs.Count > 0 ? (sumBitPeriod / bitPairs.Count) : expectedBitPeriodUs;
                        double refTol = bitPairs.Count > 0 ? refPeriod * 0.36 : periodTolUs;
                        double estTe = refPeriod / (1.0 + expectedRatio);

                        // Check if this is the final bit of a valid bit-length frame and its LOW phase is the Sync/Quiet gap
                        bool isFinalBitCount = sig.ValidBitLengths.Contains(bitPairs.Count + 1);
                        if (isFinalBitCount &&
                            (lowUs >= estTe * 6.5 || (lowUs < 0 && precededBySync)) &&
                            highUs >= estTe * 0.40 && highUs <= estTe * (expectedRatio + 1.25))
                        {
                            double inferredLow = (highUs < estTe * 1.95) ? estTe * expectedRatio : estTe;
                            if (lowUs >= estTe * 6.5)
                            {
                                followedBySync = true;
                                syncUs = lowUs;
                            }
                            bitPairs.Add((highUs, inferredLow));
                            sumBitPeriod += highUs + inferredLow;
                            p += (lowUs >= 0) ? 2 : 1;
                            break;
                        }

                        if (lowUs > 0 &&
                            Math.Abs((highUs + lowUs) - refPeriod) <= refTol &&
                            highUs >= estTe * 0.35 &&
                            lowUs >= estTe * 0.35 &&
                            (Math.Max(highUs, lowUs) / Math.Min(highUs, lowUs)) >= 1.25)
                        {
                            bitPairs.Add((highUs, lowUs));
                            sumBitPeriod += highUs + lowUs;
                            p += 2;
                        }
                        else
                        {
                            break;
                        }
                    }

                    // Check what immediately follows the collected bit pairs (e.g. Princeton / PT2262 1*TE Stop Pulse + Sync Gap)
                    int? stopPulseIdx = null;
                    if (!followedBySync && bitPairs.Count > 0)
                    {
                        double estTe = (sumBitPeriod / bitPairs.Count) / (1.0 + expectedRatio);
                        if (p < n && !pulses[p].IsHigh && pulses[p].DurationUs >= estTe * 6.5)
                        {
                            followedBySync = true;
                            syncUs = pulses[p].DurationUs;
                            p += 1;
                        }
                        else if (p < n && pulses[p].IsHigh && pulses[p].DurationUs <= estTe * 2.6)
                        {
                            if (p + 1 < n && !pulses[p + 1].IsHigh && pulses[p + 1].DurationUs >= estTe * 6.5)
                            {
                                followedBySync = true;
                                syncUs = pulses[p + 1].DurationUs;
                                stopPulseIdx = p;
                                p += 2;
                            }
                            else if (p + 1 >= n && precededBySync)
                            {
                                stopPulseIdx = p;
                                p += 1;
                            }
                            else if (IsWidePreamble(pulses, p + 2, sumBitPeriod / bitPairs.Count))
                            {
                                // Same trailing pulse, but the next repeat's preamble follows it instead of a gap
                                stopPulseIdx = p;
                                p += 2;
                            }
                        }
                    }

                    int bits = bitPairs.Count;
                    if (!sig.ValidBitLengths.Contains(bits))
                        continue;

                    // Short non-pilot protocols (<= 12 bits, e.g. Linear) MUST be bounded by sync gaps on BOTH sides
                    // so a 24-bit Princeton frame cut off by the start/end of the capture buffer is never mistaken for Linear 10/12bit!
                    // A preamble of wide pulses marks a boundary as well as a gap does: repeats may follow each other with nothing else between.
                    double measuredPeriodUs = sumBitPeriod / bits;
                    bool startsAtBoundary = precededBySync || IsWidePreamble(pulses, i - 4, measuredPeriodUs);
                    bool endsAtBoundary = followedBySync || IsWidePreamble(pulses, p, measuredPeriodUs);
                    bool validSyncBoundaries = bits <= 12
                        ? (startsAtBoundary && endsAtBoundary)
                        : (startsAtBoundary || endsAtBoundary);

                    if (!validSyncBoundaries)
                        continue;

                    if (!precededBySync && !followedBySync)
                        syncUs = startsAtBoundary ? pulses[i - 1].DurationUs : pulses[p + 1].DurationUs;

                    // The transmission carries on past the frame, or was already under way before it: these bits are a
                    // slice of a longer message (e.g. the first 24 bits of a 32-bit one), not a frame of this protocol.
                    // A "sync" hardly longer than one bit is only a long LOW inside the message (seen by 1:6 signatures on 1:3 data).
                    double minGapUs = measuredPeriodUs * 1.25;
                    bool gapAfter = followedBySync && syncUs > minGapUs;
                    bool gapBefore = precededBySync && pulses[i - 1].DurationUs > minGapUs;
                    if ((!gapAfter && IsPwmBit(pulses, p, measuredPeriodUs)) ||
                        (!gapBefore && IsPwmBit(pulses, i - 2, measuredPeriodUs)))
                        continue;

                    double minDiff = bitPairs.Min(bp => bp.HighUs - bp.LowUs);
                    double maxDiff = bitPairs.Max(bp => bp.HighUs - bp.LowUs);
                    double midDiff = (maxDiff - minDiff) >= sig.TeShortUs * 0.7
                        ? (minDiff + maxDiff) * 0.5
                        : 0.0;

                    var sb = new StringBuilder(bits);
                    double sumShort = 0; int countShort = 0;
                    double sumLong = 0; int countLong = 0;

                    foreach (var (highUs, lowUs) in bitPairs)
                    {
                        bool isLongHigh = (highUs - lowUs) >= midDiff;
                        if (isLongHigh)
                        {
                            sb.Append(sig.LongHighIsOne ? '1' : '0');
                            sumLong += highUs; countLong++;
                            sumShort += lowUs; countShort++;
                        }
                        else
                        {
                            sb.Append(sig.LongHighIsOne ? '0' : '1');
                            sumShort += highUs; countShort++;
                            sumLong += lowUs; countLong++;
                        }
                    }

                    double avgShort = countShort > 0 ? sumShort / countShort : sig.TeShortUs;
                    double avgLong = countLong > 0 ? sumLong / countLong : sig.TeLongUs;
                    double measuredRatio = avgLong / Math.Max(1.0, avgShort);

                    // Enforce duty-ratio separation: 1:2 protocols (Linear) vs 1:3 protocols (Princeton / PT2262)
                    if (expectedRatio <= 2.2 && (measuredRatio < 1.35 || measuredRatio > 2.45))
                        continue;
                    if (expectedRatio >= 2.8 && (measuredRatio < 2.15 || measuredRatio > 4.80))
                        continue;

                    string bin = sb.ToString();
                    ulong val = ParseBinaryValue(bin);
                    string protoName = $"{sig.Name} {bits}bit";
                    string hexStr = BinaryToHex(bin);

                    double avgBitPeriod = sumBitPeriod / bits;
                    double periodErr = Math.Abs(avgBitPeriod - expectedBitPeriodUs) / expectedBitPeriodUs;
                    double confidence = Math.Clamp(1.0 - periodErr, 0.55, 0.99);

                    int endPulseIdx = Math.Min(n - 1, p - 1);
                    int lastHighIdx = FindLastHighPulseIndex(pulses, i, endPulseIdx);

                    var symbols = new List<DecodedSymbolSpan>(bits + 2);
                    if (precededBySync && i > 0)
                    {
                        var syncPulse = pulses[i - 1];
                        double syncStartMs = (i - 1 == 0)
                            ? Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 1.2)
                            : Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 2.5);
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: DecodedSymbolKind.Sync,
                            Label: "SYNC",
                            BitIndex: -1,
                            StartTimeMs: syncStartMs,
                            EndTimeMs: syncPulse.EndTimeMs,
                            FirstPhaseUs: Math.Round(syncPulse.DurationUs, 1),
                            SecondPhaseUs: 0,
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    for (int bIdx = 0; bIdx < bits; bIdx++)
                    {
                        int hpIdx = i + bIdx * 2;
                        var highP = pulses[hpIdx];
                        var (highUs, lowUs) = bitPairs[bIdx];
                        double bitEndMs = (hpIdx + 1 < n && !pulses[hpIdx + 1].IsHigh && Math.Abs(pulses[hpIdx + 1].DurationUs - lowUs) < 1.0)
                            ? pulses[hpIdx + 1].EndTimeMs
                            : Math.Round(highP.EndTimeMs + (lowUs / 1000.0), 4);
                        char bitChar = bin[bIdx];

                        symbols.Add(new DecodedSymbolSpan(
                            Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                            Label: bitChar.ToString(),
                            BitIndex: bIdx,
                            StartTimeMs: highP.StartTimeMs,
                            EndTimeMs: bitEndMs,
                            FirstPhaseUs: Math.Round(highUs, 1),
                            SecondPhaseUs: Math.Round(lowUs, 1),
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    if (stopPulseIdx.HasValue && stopPulseIdx.Value < n)
                    {
                        var sp = pulses[stopPulseIdx.Value];
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: DecodedSymbolKind.Stop,
                            Label: "S",
                            BitIndex: -1,
                            StartTimeMs: sp.StartTimeMs,
                            EndTimeMs: sp.EndTimeMs,
                            FirstPhaseUs: Math.Round(sp.DurationUs, 1),
                            SecondPhaseUs: 0,
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    results.Add(new DecodedPacket
                    {
                        ProtocolName = protoName,
                        IsKnownSignature = true,
                        Binary = bin,
                        Hex = hexStr,
                        RawValue = val,
                        BitCount = bits,
                        MeasuredTeShortUs = Math.Round(avgShort, 1),
                        MeasuredTeLongUs = Math.Round(avgLong, 1),
                        MeasuredSyncUs = Math.Round(syncUs, 0),
                        Confidence = Math.Round(confidence, 3),
                        ModulationSummary = $"PWM ({sig.Name}, T0={avgShort:F0}µs, T1={avgLong:F0}µs)",
                        ReplayTimingsUs = BuildReplayTimings(pulses, i, endPulseIdx),
                        Symbols = symbols.ToArray(),
                        BurstStartTimeMs = pulses[i].StartTimeMs,
                        BurstEndTimeMs = pulses[lastHighIdx].EndTimeMs
                    });

                    i = Math.Max(i, p - 1);
                }
            }

            return results;
        }

        /// <summary>
        /// True when two equal HIGH/LOW pairs too wide to be bits start at <paramref name="highIdx"/>: the sync pulses some
        /// protocols send before every repeat (e.g. LaCrosse TX141, 4 x ~700/770 us before ~735 us bits).
        /// </summary>
        private static bool IsWidePreamble(ReadOnlySpan<PulseSymbol> pulses, int highIdx, double periodUs)
        {
            if (highIdx < 0 || highIdx + 3 >= pulses.Length || !pulses[highIdx].IsHigh)
                return false;

            // A PWM bit is never this wide in both halves
            for (int k = highIdx; k < highIdx + 4; k++)
            {
                if (pulses[k].DurationUs < periodUs * 0.7 || pulses[k].DurationUs > periodUs * 4.0)
                    return false;
            }

            return Math.Abs(pulses[highIdx].DurationUs - pulses[highIdx + 2].DurationUs) <= periodUs * 0.25 &&
                   Math.Abs(pulses[highIdx + 1].DurationUs - pulses[highIdx + 3].DurationUs) <= periodUs * 0.25;
        }

        /// <summary>True when the HIGH/LOW pair starting at <paramref name="highIdx"/> looks like one PWM bit of the given period.</summary>
        private static bool IsPwmBit(ReadOnlySpan<PulseSymbol> pulses, int highIdx, double periodUs)
        {
            if (highIdx < 0 || highIdx + 1 >= pulses.Length || !pulses[highIdx].IsHigh || pulses[highIdx + 1].IsHigh)
                return false;

            double highUs = pulses[highIdx].DurationUs;
            double lowUs = pulses[highIdx + 1].DurationUs;
            return Math.Abs(highUs + lowUs - periodUs) <= periodUs * 0.36 &&
                   Math.Min(highUs, lowUs) >= periodUs * 0.08 &&
                   Math.Max(highUs, lowUs) >= Math.Min(highUs, lowUs) * 1.25;
        }

        /// <summary>
        /// 1D K-Means / Histogram Clustering to automatically find T0 (short pulse), T1 (long pulse), Sync gap,
        /// and cluster tightness (Coefficient of Variation = stdDev / mean) to distinguish real clocks from random noise.
        /// </summary>
        private static (double TShort, int NShort, double TLong, int NLong, double TSync, int NSync, double ClusterCv) ClusterPulseDurations(
            ReadOnlySpan<PulseSymbol> pulses)
        {
            var dataDurations = new List<double>(pulses.Length);
            var syncDurations = new List<double>(16);

            for (int i = 0; i < pulses.Length; i++)
            {
                double d = pulses[i].DurationUs;
                if (d < 60) continue;
                if (!pulses[i].IsHigh && d >= 3500)
                {
                    syncDurations.Add(d);
                }
                else if (d < 3500)
                {
                    dataDurations.Add(d);
                }
            }

            if (dataDurations.Count < 12)
                return (0, 0, 0, 0, 0, 0, 1.0);

            dataDurations.Sort();

            double c1 = dataDurations[(int)(dataDurations.Count * 0.20)];
            double c2 = dataDurations[(int)(dataDurations.Count * 0.80)];

            int count1 = 0, count2 = 0;

            for (int iter = 0; iter < 8; iter++)
            {
                double sum1 = 0, sum2 = 0;
                count1 = 0; count2 = 0;
                double mid = (c1 + c2) * 0.5;

                for (int i = 0; i < dataDurations.Count; i++)
                {
                    double v = dataDurations[i];
                    if (v <= mid)
                    {
                        sum1 += v;
                        count1++;
                    }
                    else
                    {
                        sum2 += v;
                        count2++;
                    }
                }

                if (count1 > 0) c1 = sum1 / count1;
                if (count2 > 0) c2 = sum2 / count2;
            }

            // Compute relative dispersion (Coefficient of Variation) around cluster centers c1 and c2
            double midFinal = (c1 + c2) * 0.5;
            double varSum1 = 0, varSum2 = 0;
            for (int i = 0; i < dataDurations.Count; i++)
            {
                double v = dataDurations[i];
                if (v <= midFinal)
                    varSum1 += (v - c1) * (v - c1);
                else
                    varSum2 += (v - c2) * (v - c2);
            }

            double cv1 = (count1 > 1 && c1 > 0) ? Math.Sqrt(varSum1 / count1) / c1 : 1.0;
            double cv2 = (count2 > 1 && c2 > 0) ? Math.Sqrt(varSum2 / count2) / c2 : 1.0;
            double avgCv = (cv1 + cv2) * 0.5;

            double syncMean = syncDurations.Count > 0 ? syncDurations.Average() : 0;
            return (c1, count1, c2, count2, syncMean, syncDurations.Count, avgCv);
        }

        /// <summary>
        /// Universal blind PWM packet decoder using K-Means discovered cluster centers (TShort, TLong).
        /// Requires frames to be bounded on BOTH sides by a sync/quiet gap (>= 3,500 us) so packets sliced in half
        /// by the start or end of a capture buffer never emit false Generic PWM bit counts!
        /// </summary>
        private static List<DecodedPacket> TryBlindPwmDecode(
            ReadOnlySpan<PulseSymbol> pulses,
            double tShort,
            double tLong,
            double tSync,
            double clusterCv)
        {
            var results = new List<DecodedPacket>();
            double expectedPeriod = tShort + tLong;
            double periodTol = expectedPeriod * 0.34;
            double midDiff = 0.0;

            int n = pulses.Length;
            for (int i = 0; i < n - 1; i++)
            {
                if (!pulses[i].IsHigh)
                    continue;

                // Must be preceded by a real sync/quiet gap (>= 3,500 us LOW) so left-edge cut packets are ignored
                bool precededBySync = (i > 0 && !pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= 3500);
                if (!precededBySync)
                    continue;

                var sb = new StringBuilder(32);
                int p = i;

                while (p + 1 < n && pulses[p].IsHigh && !pulses[p + 1].IsHigh)
                {
                    double highUs = pulses[p].DurationUs;
                    double lowUs = pulses[p + 1].DurationUs;

                    if (Math.Abs((highUs + lowUs) - expectedPeriod) <= periodTol &&
                        highUs >= tShort * 0.40 &&
                        lowUs >= tShort * 0.40)
                    {
                        sb.Append((highUs - lowUs) >= midDiff ? '1' : '0');
                        p += 2;
                    }
                    else
                    {
                        break;
                    }
                }

                // Check if followed by a real sync/quiet gap (either directly or after a 1*TShort stop pulse)
                bool followedBySync = false;
                int? stopPulseIdx = null;
                if (p < n && !pulses[p].IsHigh && pulses[p].DurationUs >= 3500)
                {
                    followedBySync = true;
                }
                else if (p + 1 < n && pulses[p].IsHigh && pulses[p].DurationUs <= tShort * 2.2 &&
                         !pulses[p + 1].IsHigh && pulses[p + 1].DurationUs >= 3500)
                {
                    followedBySync = true;
                    stopPulseIdx = p;
                    p += 2;
                }

                int bits = sb.Length;
                if (followedBySync && bits >= 12 && bits <= 64)
                {
                    string bin = sb.ToString();
                    ulong val = Convert.ToUInt64(bin, 2);
                    int hexDigits = (bits + 3) / 4;
                    string protoName = $"Generic PWM ({bits}bit)";
                    string hexStr = $"0x{val.ToString($"X{hexDigits}")}";
                    int endPulseIdx = Math.Min(n - 1, p - 1);
                    int lastHighIdx = FindLastHighPulseIndex(pulses, i, endPulseIdx);

                    var symbols = new List<DecodedSymbolSpan>(bits + 2);
                    if (precededBySync && i > 0)
                    {
                        var syncPulse = pulses[i - 1];
                        double syncStartMs = (i - 1 == 0)
                            ? Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 1.2)
                            : Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 2.5);
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: DecodedSymbolKind.Sync,
                            Label: "SYNC",
                            BitIndex: -1,
                            StartTimeMs: syncStartMs,
                            EndTimeMs: syncPulse.EndTimeMs,
                            FirstPhaseUs: Math.Round(syncPulse.DurationUs, 1),
                            SecondPhaseUs: 0,
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    for (int bIdx = 0; bIdx < bits; bIdx++)
                    {
                        var highP = pulses[i + bIdx * 2];
                        var lowP = pulses[i + bIdx * 2 + 1];
                        char bitChar = bin[bIdx];
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                            Label: bitChar.ToString(),
                            BitIndex: bIdx,
                            StartTimeMs: highP.StartTimeMs,
                            EndTimeMs: lowP.EndTimeMs,
                            FirstPhaseUs: Math.Round(highP.DurationUs, 1),
                            SecondPhaseUs: Math.Round(lowP.DurationUs, 1),
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    if (stopPulseIdx.HasValue && stopPulseIdx.Value < n)
                    {
                        var sp = pulses[stopPulseIdx.Value];
                        symbols.Add(new DecodedSymbolSpan(
                            Kind: DecodedSymbolKind.Stop,
                            Label: "S",
                            BitIndex: -1,
                            StartTimeMs: sp.StartTimeMs,
                            EndTimeMs: sp.EndTimeMs,
                            FirstPhaseUs: Math.Round(sp.DurationUs, 1),
                            SecondPhaseUs: 0,
                            ProtocolName: protoName,
                            PacketHex: hexStr));
                    }

                    results.Add(new DecodedPacket
                    {
                        ProtocolName = protoName,
                        IsKnownSignature = false,
                        Binary = bin,
                        Hex = hexStr,
                        RawValue = val,
                        BitCount = bits,
                        MeasuredTeShortUs = Math.Round(tShort, 1),
                        MeasuredTeLongUs = Math.Round(tLong, 1),
                        MeasuredSyncUs = Math.Round(tSync, 0),
                        Confidence = Math.Round(Math.Clamp(1.0 - clusterCv, 0.65, 0.90), 2),
                        ModulationSummary = $"Blind PWM (T0={tShort:F0}µs, T1={tLong:F0}µs)",
                        ReplayTimingsUs = BuildReplayTimings(pulses, i, endPulseIdx),
                        Symbols = symbols.ToArray(),
                        BurstStartTimeMs = pulses[i].StartTimeMs,
                        BurstEndTimeMs = pulses[lastHighIdx].EndTimeMs
                    });

                    i = Math.Max(i, p - 1);
                }
            }

            return results;
        }

        private static DecodedPacket TagPacketModulation(DecodedPacket pkt, bool isFsk, double fskDevKHz)
        {
            if (!isFsk)
                return pkt;

            string fskProto = pkt.ProtocolName.Contains("FSK", StringComparison.OrdinalIgnoreCase)
                ? pkt.ProtocolName
                : $"{pkt.ProtocolName} (2-FSK)";

            string devTag = fskDevKHz > 0 ? $"±{fskDevKHz:F1}kHz" : "2-FSK";
            string modSummary = pkt.ModulationSummary.StartsWith("PWM", StringComparison.OrdinalIgnoreCase)
                ? $"2-FSK {pkt.ModulationSummary} [{devTag}]"
                : $"{pkt.ModulationSummary} [{devTag}]";

            var updatedSymbols = pkt.Symbols.Select(s => s with { ProtocolName = fskProto }).ToArray();

            return new DecodedPacket
            {
                Id = pkt.Id,
                Timestamp = pkt.Timestamp,
                ProtocolName = fskProto,
                IsKnownSignature = pkt.IsKnownSignature,
                Binary = pkt.Binary,
                Hex = pkt.Hex,
                RawValue = pkt.RawValue,
                BitCount = pkt.BitCount,
                MeasuredTeShortUs = pkt.MeasuredTeShortUs,
                MeasuredTeLongUs = pkt.MeasuredTeLongUs,
                MeasuredSyncUs = pkt.MeasuredSyncUs,
                RepeatCount = pkt.RepeatCount,
                Confidence = pkt.Confidence,
                ModulationSummary = modSummary,
                IsFrequencyModulated = true,
                MeasuredFskDeviationKHz = Math.Round(fskDevKHz, 1),
                ReplayTimingsUs = pkt.ReplayTimingsUs,
                Symbols = updatedSymbols,
                RawIqWindowBytes = pkt.RawIqWindowBytes,
                CaptureCenterFrequencyMHz = pkt.CaptureCenterFrequencyMHz,
                CaptureSampleRateMHz = pkt.CaptureSampleRateMHz,
                CaptureSnrDb = pkt.CaptureSnrDb,
                CaptureTuning = pkt.CaptureTuning,
                BurstStartTimeMs = pkt.BurstStartTimeMs,
                BurstEndTimeMs = pkt.BurstEndTimeMs
            };
        }

        private readonly record struct HalfBitSlot(bool IsHigh, double StartMs, double EndMs, double DurationUs);

        /// <summary>
        /// Decodes Manchester (Bi-Phase) encoded frames where each bit cell (2*Te) contains a mid-bit transition:
        /// - Bit '1' = (HIGH Te, LOW Te)
        /// - Bit '0' = (LOW Te, HIGH Te)
        /// preceded by a Sync gap + Start bit '1' (or preamble).
        /// Every half-bit pair (s_{2k}, s_{2k+1}) MUST have opposite polarity (s_{2k} != s_{2k+1}).
        /// </summary>
        private static List<DecodedPacket> TryManchesterDecode(
            ReadOnlySpan<PulseSymbol> pulses,
            double tShort,
            double tLong,
            double tSync,
            double clusterCv,
            bool isFsk,
            double fskDevKHz)
        {
            var results = new List<DecodedPacket>();
            int n = pulses.Length;
            double teUs = (tShort + (tLong * 0.5)) * 0.5;
            if (teUs < 70 || teUs > 1500)
                return results;

            double minOneT = teUs * 0.52;
            double maxOneT = teUs * 1.48;
            double maxTwoT = teUs * 2.65;

            for (int i = 0; i < n - 4; i++)
            {
                if (!pulses[i].IsHigh)
                    continue;

                bool precededBySync = (i > 0 && !pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= Math.Max(2500.0, teUs * 6.0));
                if (!precededBySync)
                    continue;

                double syncUs = pulses[i - 1].DurationUs;
                var slots = new List<HalfBitSlot>(140);
                int p = i;
                bool followedBySync = false;

                while (p < n && slots.Count < 134)
                {
                    var pulse = pulses[p];
                    double dur = pulse.DurationUs;

                    if (!pulse.IsHigh && dur >= Math.Max(2500.0, teUs * 5.0))
                    {
                        followedBySync = true;
                        // If we have an odd number of half-bit slots and the last slot was HIGH,
                        // the trailing LOW half-bit of the final '1' bit merged into this Sync LOW gap!
                        if ((slots.Count & 1) == 1 && slots[^1].IsHigh)
                        {
                            double halfMs = teUs / 1000.0;
                            slots.Add(new HalfBitSlot(
                                IsHigh: false,
                                StartMs: pulse.StartTimeMs,
                                EndMs: Math.Min(pulse.EndTimeMs, pulse.StartTimeMs + halfMs),
                                DurationUs: teUs));
                        }
                        break;
                    }

                    if (dur >= minOneT && dur <= maxOneT)
                    {
                        slots.Add(new HalfBitSlot(pulse.IsHigh, pulse.StartTimeMs, pulse.EndTimeMs, dur));
                        p++;
                    }
                    else if (dur > maxOneT && dur <= maxTwoT)
                    {
                        double midMs = (pulse.StartTimeMs + pulse.EndTimeMs) * 0.5;
                        double halfDur = dur * 0.5;
                        slots.Add(new HalfBitSlot(pulse.IsHigh, pulse.StartTimeMs, midMs, halfDur));
                        slots.Add(new HalfBitSlot(pulse.IsHigh, midMs, pulse.EndTimeMs, halfDur));
                        p++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (!followedBySync && p >= n && (slots.Count & 1) == 1 && slots[^1].IsHigh)
                {
                    double halfMs = teUs / 1000.0;
                    slots.Add(new HalfBitSlot(false, slots[^1].EndMs, slots[^1].EndMs + halfMs, teUs));
                    followedBySync = true;
                }

                int totalPairs = slots.Count / 2;
                if (!followedBySync || totalPairs < 12)
                    continue;

                // Validate Manchester bi-phase invariant: every pair (2k, 2k+1) MUST be opposite polarity
                int validPairs = 0;
                for (int k = 0; k < totalPairs; k++)
                {
                    if (slots[2 * k].IsHigh != slots[2 * k + 1].IsHigh)
                        validPairs++;
                    else
                        break;
                }

                if (validPairs < 12)
                    continue;

                // Extract raw bit string (where pair (HIGH, LOW) = '1' and (LOW, HIGH) = '0')
                var rawBits = new char[validPairs];
                for (int k = 0; k < validPairs; k++)
                {
                    rawBits[k] = slots[2 * k].IsHigh ? '1' : '0';
                }

                // Check if frame starts with a 1-bit Start Pilot ('1') before a standard 12, 16, 24, 32, or 48-bit payload
                int dataStartPair = 0;
                bool hasStartPilot = false;
                if (rawBits[0] == '1' && ((validPairs - 1) is 12 or 16 or 24 or 32 or 48 or 64))
                {
                    dataStartPair = 1;
                    hasStartPilot = true;
                }

                int bitCount = Math.Min(64, validPairs - dataStartPair);
                if (bitCount < 12)
                    continue;

                string bin = new string(rawBits, dataStartPair, bitCount);
                ulong val = Convert.ToUInt64(bin, 2);
                int hexDigits = (bitCount + 3) / 4;
                string modPrefix = isFsk ? "FSK Manchester" : "Manchester";
                string protoName = $"{modPrefix} ({bitCount}bit)";
                string hexStr = $"0x{val.ToString($"X{hexDigits}")}";

                var symbols = new List<DecodedSymbolSpan>(bitCount + 2);
                if (precededBySync && i > 0)
                {
                    var syncPulse = pulses[i - 1];
                    double syncStartMs = Math.Max(syncPulse.StartTimeMs, pulses[i].StartTimeMs - 2.0);
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Sync,
                        Label: "SYNC",
                        BitIndex: -1,
                        StartTimeMs: syncStartMs,
                        EndTimeMs: syncPulse.EndTimeMs,
                        FirstPhaseUs: Math.Round(syncPulse.DurationUs, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: protoName,
                        PacketHex: hexStr));
                }

                if (hasStartPilot)
                {
                    var p0 = slots[0];
                    var p1 = slots[1];
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Pilot,
                        Label: "P",
                        BitIndex: -1,
                        StartTimeMs: p0.StartMs,
                        EndTimeMs: p1.EndMs,
                        FirstPhaseUs: Math.Round(p0.DurationUs, 1),
                        SecondPhaseUs: Math.Round(p1.DurationUs, 1),
                        ProtocolName: protoName,
                        PacketHex: hexStr));
                }

                for (int bIdx = 0; bIdx < bitCount; bIdx++)
                {
                    int pairIdx = dataStartPair + bIdx;
                    var firstHalf = slots[2 * pairIdx];
                    var secondHalf = slots[2 * pairIdx + 1];
                    char bitChar = bin[bIdx];

                    symbols.Add(new DecodedSymbolSpan(
                        Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                        Label: bitChar.ToString(),
                        BitIndex: bIdx,
                        StartTimeMs: firstHalf.StartMs,
                        EndTimeMs: secondHalf.EndMs,
                        FirstPhaseUs: Math.Round(firstHalf.DurationUs, 1),
                        SecondPhaseUs: Math.Round(secondHalf.DurationUs, 1),
                        ProtocolName: protoName,
                        PacketHex: hexStr));
                }

                int endPulseIdx = Math.Min(n - 1, Math.Max(i, p - 1));
                int lastHighIdx = FindLastHighPulseIndex(pulses, i, endPulseIdx);
                string devInfo = isFsk && fskDevKHz > 0 ? $", ±{fskDevKHz:F1}kHz" : "";

                results.Add(new DecodedPacket
                {
                    ProtocolName = protoName,
                    IsKnownSignature = true,
                    Binary = bin,
                    Hex = hexStr,
                    RawValue = val,
                    BitCount = bitCount,
                    MeasuredTeShortUs = Math.Round(teUs, 1),
                    MeasuredTeLongUs = Math.Round(teUs * 2.0, 1),
                    MeasuredSyncUs = Math.Round(syncUs, 0),
                    Confidence = Math.Round(Math.Clamp(0.95 - clusterCv * 0.5, 0.72, 0.98), 2),
                    ModulationSummary = $"{modPrefix} (Te={teUs:F0}µs, 2Te={teUs * 2:F0}µs{devInfo})",
                    IsFrequencyModulated = isFsk,
                    MeasuredFskDeviationKHz = Math.Round(fskDevKHz, 1),
                    ReplayTimingsUs = BuildReplayTimings(pulses, i, endPulseIdx),
                    Symbols = symbols.ToArray(),
                    BurstStartTimeMs = pulses[i].StartTimeMs,
                    BurstEndTimeMs = slots[2 * (dataStartPair + bitCount) - 1].EndMs
                });

                i = Math.Max(i, p - 1);
            }

            return results;
        }

        /// <summary>
        /// Decodes fixed-baud NRZ FSK/OOK packets preceded by an alternating 101010... preamble (>= 6 transitions)
        /// and an optional 16-bit Sync Word (e.g. 0x2DD4 or 0xD391).
        /// </summary>
        private static List<DecodedPacket> TryFskNrzDecode(
            ReadOnlySpan<PulseSymbol> pulses,
            double tSync,
            bool isFsk,
            double fskDevKHz)
        {
            var results = new List<DecodedPacket>();
            int n = pulses.Length;
            if (n < 12)
                return results;

            for (int i = 0; i < n - 8; i++)
            {
                if (!pulses[i].IsHigh)
                    continue;

                bool precededBySync = (i > 0 && !pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= 2000.0);
                if (!precededBySync)
                    continue;

                // Check for at least 6 alternating preamble pulses of approximately equal 1*Tb duration
                double seedTb = (pulses[i].DurationUs + pulses[i + 1].DurationUs + pulses[i + 2].DurationUs + pulses[i + 3].DurationUs) * 0.25;
                if (seedTb < 50 || seedTb > 1200)
                    continue;

                int preamblePulses = 0;
                double sumPreambleUs = 0;
                for (int k = i; k < n; k++)
                {
                    double d = pulses[k].DurationUs;
                    if (Math.Abs(d - seedTb) <= seedTb * 0.30)
                    {
                        preamblePulses++;
                        sumPreambleUs += d;
                    }
                    else
                    {
                        break;
                    }
                }

                if (preamblePulses < 6)
                    continue;

                double tbUs = sumPreambleUs / preamblePulses;
                double tbMs = tbUs / 1000.0;
                double syncUs = pulses[i - 1].DurationUs;

                // Decompose all pulses from i onwards into individual NRZ bit cells of width tbUs
                var nrzBits = new List<(char Bit, double StartMs, double EndMs)>(96);
                int p = i;
                bool followedBySync = false;

                while (p < n && nrzBits.Count < 112)
                {
                    var pulse = pulses[p];
                    if (!pulse.IsHigh && pulse.DurationUs >= Math.Max(2500.0, tbUs * 9.0))
                    {
                        followedBySync = true;
                        break;
                    }

                    int runBits = (int)Math.Round(pulse.DurationUs / tbUs);
                    if (runBits < 1 || runBits > 8)
                        break;

                    double expectedDur = runBits * tbUs;
                    if (Math.Abs(pulse.DurationUs - expectedDur) > tbUs * 0.48)
                        break;

                    double stepMs = (pulse.EndTimeMs - pulse.StartTimeMs) / runBits;
                    char bitChar = pulse.IsHigh ? '1' : '0';
                    for (int b = 0; b < runBits; b++)
                    {
                        double bStart = pulse.StartTimeMs + b * stepMs;
                        double bEnd = (b == runBits - 1) ? pulse.EndTimeMs : (bStart + stepMs);
                        nrzBits.Add((bitChar, bStart, bEnd));
                    }

                    p++;
                }

                if (!followedBySync || nrzBits.Count < preamblePulses + 16)
                    continue;

                string fullBitStr = new string(nrzBits.Select(b => b.Bit).ToArray());

                // Look for standard 16-bit FSK Sync Word (0x2DD4 = "0010110111010100" or 0xD391 = "1101001110010001")
                const string sync2DD4 = "0010110111010100";
                const string syncD391 = "1101001110010001";

                int syncWordIdx = fullBitStr.IndexOf(sync2DD4, Math.Max(0, preamblePulses - 2), StringComparison.Ordinal);
                string matchedSyncHex = "0x2DD4";
                if (syncWordIdx < 0)
                {
                    syncWordIdx = fullBitStr.IndexOf(syncD391, Math.Max(0, preamblePulses - 2), StringComparison.Ordinal);
                    matchedSyncHex = "0xD391";
                }

                int payloadStartIdx;
                int payloadBitCount;
                bool hasSyncWord = syncWordIdx >= 0;

                if (hasSyncWord)
                {
                    payloadStartIdx = syncWordIdx + 16;
                    int remainingBits = nrzBits.Count - payloadStartIdx;

                    // If transmitter appended a 1-bit HIGH trailer pulse after a standard 16/24/32/48/64-bit payload, strip the 1-bit trailer
                    if ((remainingBits - 1) is 16 or 24 or 32 or 48 or 64 && nrzBits[^1].Bit == '1')
                    {
                        payloadBitCount = remainingBits - 1;
                    }
                    else
                    {
                        payloadBitCount = Math.Min(64, remainingBits);
                    }
                }
                else
                {
                    payloadStartIdx = preamblePulses;
                    int remainingBits = nrzBits.Count - payloadStartIdx;
                    if ((remainingBits - 1) is 16 or 24 or 32 or 48 or 64 && nrzBits[^1].Bit == '1')
                    {
                        payloadBitCount = remainingBits - 1;
                    }
                    else
                    {
                        payloadBitCount = Math.Min(64, remainingBits);
                    }
                }

                if (payloadBitCount < 12)
                    continue;

                string payloadBin = fullBitStr.Substring(payloadStartIdx, payloadBitCount);
                ulong val = Convert.ToUInt64(payloadBin, 2);
                int hexDigits = (payloadBitCount + 3) / 4;
                string modPrefix = isFsk ? "FSK NRZ" : "NRZ Packet";
                string protoName = $"{modPrefix} ({payloadBitCount}bit)";
                string hexStr = $"0x{val.ToString($"X{hexDigits}")}";
                int baudRate = (int)Math.Round(1_000_000.0 / tbUs);

                var symbols = new List<DecodedSymbolSpan>(payloadBitCount + 3);
                // Mark Preamble span
                symbols.Add(new DecodedSymbolSpan(
                    Kind: DecodedSymbolKind.Pilot,
                    Label: "PRE",
                    BitIndex: -1,
                    StartTimeMs: nrzBits[0].StartMs,
                    EndTimeMs: nrzBits[(hasSyncWord ? syncWordIdx : payloadStartIdx) - 1].EndMs,
                    FirstPhaseUs: Math.Round((hasSyncWord ? syncWordIdx : payloadStartIdx) * tbUs, 1),
                    SecondPhaseUs: 0,
                    ProtocolName: protoName,
                    PacketHex: hexStr));

                if (hasSyncWord)
                {
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Sync,
                        Label: $"SYNC {matchedSyncHex}",
                        BitIndex: -1,
                        StartTimeMs: nrzBits[syncWordIdx].StartMs,
                        EndTimeMs: nrzBits[payloadStartIdx - 1].EndMs,
                        FirstPhaseUs: Math.Round(16 * tbUs, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: protoName,
                        PacketHex: hexStr));
                }

                for (int bIdx = 0; bIdx < payloadBitCount; bIdx++)
                {
                    var bitCell = nrzBits[payloadStartIdx + bIdx];
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: bitCell.Bit == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                        Label: bitCell.Bit.ToString(),
                        BitIndex: bIdx,
                        StartTimeMs: Math.Round(bitCell.StartMs, 4),
                        EndTimeMs: Math.Round(bitCell.EndMs, 4),
                        FirstPhaseUs: Math.Round(tbUs, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: protoName,
                        PacketHex: hexStr));
                }

                int endPulseIdx = Math.Min(n - 1, Math.Max(i, p - 1));
                string devInfo = isFsk && fskDevKHz > 0 ? $", ±{fskDevKHz:F1}kHz" : "";
                string syncInfo = hasSyncWord ? $", Sync={matchedSyncHex}" : "";

                results.Add(new DecodedPacket
                {
                    ProtocolName = protoName,
                    IsKnownSignature = hasSyncWord,
                    Binary = payloadBin,
                    Hex = hexStr,
                    RawValue = val,
                    BitCount = payloadBitCount,
                    MeasuredTeShortUs = Math.Round(tbUs, 1),
                    MeasuredTeLongUs = Math.Round(tbUs, 1),
                    MeasuredSyncUs = Math.Round(syncUs, 0),
                    Confidence = hasSyncWord ? 0.97 : 0.86,
                    ModulationSummary = $"{modPrefix} ({baudRate} bps, Tb={tbUs:F0}µs{syncInfo}{devInfo})",
                    IsFrequencyModulated = isFsk,
                    MeasuredFskDeviationKHz = Math.Round(fskDevKHz, 1),
                    ReplayTimingsUs = BuildReplayTimings(pulses, i, endPulseIdx),
                    Symbols = symbols.ToArray(),
                    BurstStartTimeMs = pulses[i].StartTimeMs,
                    BurstEndTimeMs = nrzBits[payloadStartIdx + payloadBitCount - 1].EndMs
                });

                i = Math.Max(i, p - 1);
            }

            return results;
        }

        /// <summary>
        /// Run length (in bit cells) above which an NRZ pulse is taken as idle, ending the frame.
        /// </summary>
        internal const int NrzIdleBits = 32;

        /// <summary>
        /// Signature-driven NRZ decoder (FSK or OOK PCM): fixed bit cell <see cref="ProtocolSignature.TeShortUs"/>,
        /// an alternating preamble of at least <see cref="ProtocolSignature.NrzMinPreambleBits"/> cells, the optional
        /// <see cref="ProtocolSignature.NrzSyncWord"/>, then a payload of the longest <see cref="ProtocolSignature.ValidBitLengths"/>
        /// that fits before the burst goes idle (and passes the checksum, when one is configured).
        /// The bit cell is re-measured on each preamble, so small clock offsets do not accumulate over long runs.
        /// </summary>
        private static List<DecodedPacket> TryDecodeFskNrzWithSignature(ReadOnlySpan<PulseSymbol> pulses, ProtocolSignature sig, double fskDevKHz)
        {
            var results = new List<DecodedPacket>();
            double nominalTb = sig.TeShortUs;
            if (nominalTb <= 0 || sig.ValidBitLengths.Length == 0)
                return results;

            string sync = ProtocolSignature.ParseBitPattern(sig.NrzSyncWord);
            int minPreamble = Math.Clamp(sig.NrzMinPreambleBits, 4, 1024);
            double tol = Math.Clamp(sig.ToleranceRatio, 0.05, 0.65);
            int[] lengthsDesc = sig.ValidBitLengths.Where(l => l > 0).Distinct().OrderByDescending(l => l).ToArray();
            if (lengthsDesc.Length == 0)
                return results;
            int maxPayload = lengthsDesc[0];
            char highBit = sig.MarkIsLow ? '0' : '1';
            char lowBit = sig.MarkIsLow ? '1' : '0';
            string syncHex = sync.Length > 0 ? BinaryToHex(sync) : string.Empty;

            int n = pulses.Length;
            int i = 0;
            while (i < n)
            {
                // 1. Preamble: at least minPreamble consecutive one-cell pulses. Each pulse only has to round to one
                // cell: slicers commonly stretch one level and shrink the other by a sample or two, which can push a
                // single 12 µs pulse well past the tolerance. The tolerance applies to the preamble's mean bit time.
                // The pulse that ends the run starts with one more alternating cell: when the bit after the preamble
                // repeats its last bit, the two merge into one longer pulse (e.g. preamble ...10 + sync 01... ends
                // in a 3-cell LOW). That cell belongs to the preamble, so it is counted too.
                int runStart = -1, runLen = 0;
                bool tailMerged = false;
                double highSumUs = 0, lowSumUs = 0;
                int highCount = 0, lowCount = 0;
                int k = i;
                for (; k < n; k++)
                {
                    double d = pulses[k].DurationUs;
                    if (d >= nominalTb * 0.5 && d < nominalTb * 1.5)
                    {
                        if (runLen == 0) runStart = k;
                        runLen++;
                        if (pulses[k].IsHigh) { highSumUs += d; highCount++; }
                        else { lowSumUs += d; lowCount++; }
                        continue;
                    }

                    bool merged = runLen > 0 && d >= nominalTb * 1.5 && d <= nominalTb * (NrzIdleBits + 0.5);
                    if (runLen + (merged ? 1 : 0) >= minPreamble)
                    {
                        tailMerged = merged;
                        break;
                    }
                    runLen = 0;
                    highSumUs = lowSumUs = 0;
                    highCount = lowCount = 0;
                }
                if (runLen + (tailMerged ? 1 : 0) < minPreamble)
                    break;

                double highMean = highSumUs / Math.Max(1, highCount);
                double lowMean = lowSumUs / Math.Max(1, lowCount);
                double tb = (highMean + lowMean) / 2.0;
                if (highCount == 0 || lowCount == 0 || Math.Abs(tb - nominalTb) > nominalTb * tol)
                {
                    i = runStart + runLen; // a run of one-cell pulses, but at another bit rate
                    continue;
                }
                // Duty skew: HIGH pulses come out (tb + skew) and LOW pulses (tb - skew); undo it before cutting cells
                double skewUs = (highMean - lowMean) / 2.0;
                double idleUs = tb * (NrzIdleBits + 0.5);

                // 2. Cut every pulse from the preamble on into bit cells, up to idle or the longest possible frame
                int maxBits = runLen + 1 + sync.Length + 8 + maxPayload;
                var bits = new StringBuilder(maxBits);
                var cellStartMs = new List<double>(maxBits);
                var cellEndMs = new List<double>(maxBits);
                var cellPulse = new List<int>(maxBits);
                int idlePulseIdx = -1;
                for (int p = runStart; p < n && bits.Length < maxBits; p++)
                {
                    var pulse = pulses[p];
                    if (pulse.DurationUs > idleUs)
                    {
                        idlePulseIdx = p;
                        break;
                    }
                    double correctedUs = pulse.DurationUs + (pulse.IsHigh ? -skewUs : skewUs);
                    int cells = Math.Max(1, (int)Math.Round(correctedUs / tb));
                    double stepMs = (pulse.EndTimeMs - pulse.StartTimeMs) / cells;
                    char bit = pulse.IsHigh ? highBit : lowBit;
                    for (int c = 0; c < cells; c++)
                    {
                        bits.Append(bit);
                        cellStartMs.Add(pulse.StartTimeMs + c * stepMs);
                        cellEndMs.Add(c == cells - 1 ? pulse.EndTimeMs : pulse.StartTimeMs + (c + 1) * stepMs);
                        cellPulse.Add(p);
                    }
                }
                string frameBits = bits.ToString();

                // Preamble length in cells: the one-cell run plus the merged first cell of the pulse that ended it
                int preambleCells = runLen;
                if (tailMerged && frameBits.Length > runLen + 1 && cellPulse[runLen] == cellPulse[runLen + 1])
                    preambleCells++;
                if (preambleCells < minPreamble)
                {
                    i = runStart + runLen;
                    continue;
                }

                // 3. Sync word: its first bits may overlap the end of the preamble, and allow a few bits of slack after it
                int payloadStart;
                int syncIdx = -1;
                if (sync.Length > 0)
                {
                    int from = Math.Max(0, preambleCells - sync.Length);
                    int to = Math.Min(frameBits.Length - sync.Length, preambleCells + 8);
                    for (int s = from; s <= to; s++)
                    {
                        if (string.CompareOrdinal(frameBits, s, sync, 0, sync.Length) == 0)
                        {
                            syncIdx = s;
                            break;
                        }
                    }
                    if (syncIdx < 0)
                    {
                        i = runStart + runLen;
                        continue;
                    }
                    payloadStart = syncIdx + sync.Length;
                }
                else
                {
                    payloadStart = preambleCells;
                }

                // 4. Payload: longest valid length that fits (and checks out). Trailing bits at the idle level run
                // straight into the idle gap, so when nothing fits, borrow cells from the idle for the shortest length
                // that then does.
                int available = frameBits.Length - payloadStart;
                bool Accept(string candidate) =>
                    sig.Checksum == null || sig.Checksum.Algorithm == PacketChecksumAlgorithm.None ||
                    VerifySignatureChecksum(candidate, sig.Checksum);

                string? payload = null;
                int paddedCells = 0;
                foreach (int len in lengthsDesc)
                {
                    if (len > available) continue;
                    string candidate = frameBits.Substring(payloadStart, len);
                    if (!Accept(candidate)) continue;
                    payload = candidate;
                    break;
                }
                if (payload == null && idlePulseIdx >= 0 && available > 0)
                {
                    char idleBit = pulses[idlePulseIdx].IsHigh ? highBit : lowBit;
                    int idleCells = (int)(pulses[idlePulseIdx].DurationUs / tb);
                    foreach (int len in lengthsDesc.Reverse())
                    {
                        int pad = len - available;
                        if (pad <= 0 || pad > idleCells) continue;
                        string candidate = frameBits.Substring(payloadStart) + new string(idleBit, pad);
                        if (!Accept(candidate)) continue;
                        payload = candidate;
                        paddedCells = pad;
                        break;
                    }
                }
                if (payload == null)
                {
                    i = runStart + runLen;
                    continue;
                }

                for (int c = 0; c < paddedCells; c++)
                {
                    double startMs = cellEndMs[^1];
                    cellStartMs.Add(startMs);
                    cellEndMs.Add(startMs + tb / 1000.0);
                    cellPulse.Add(idlePulseIdx);
                }

                int lastCell = payloadStart + payload.Length - 1;
                int endPulseIdx = paddedCells > 0 ? idlePulseIdx : cellPulse[lastCell];
                string hexStr = BinaryToHex(payload);
                int baud = (int)Math.Round(1_000_000.0 / tb);
                int preambleEnd = Math.Min(preambleCells, syncIdx >= 0 ? syncIdx : payloadStart); // exclusive; a sync word may overlap the preamble

                var symbols = new List<DecodedSymbolSpan>(payload.Length + 2);
                if (preambleEnd > 0)
                {
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Pilot,
                        Label: "PRE",
                        BitIndex: -1,
                        StartTimeMs: cellStartMs[0],
                        EndTimeMs: cellEndMs[preambleEnd - 1],
                        FirstPhaseUs: Math.Round(preambleEnd * tb, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }
                if (syncIdx >= 0)
                {
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Sync,
                        Label: $"SYNC {syncHex}",
                        BitIndex: -1,
                        StartTimeMs: cellStartMs[syncIdx],
                        EndTimeMs: cellEndMs[payloadStart - 1],
                        FirstPhaseUs: Math.Round(sync.Length * tb, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }
                for (int b = 0; b < payload.Length; b++)
                {
                    int cell = payloadStart + b;
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: payload[b] == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                        Label: payload[b].ToString(),
                        BitIndex: b,
                        StartTimeMs: Math.Round(cellStartMs[cell], 4),
                        EndTimeMs: Math.Round(cellEndMs[cell], 4),
                        FirstPhaseUs: Math.Round(tb, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }

                string syncInfo = syncIdx >= 0 ? $", Sync={syncHex}" : "";
                results.Add(new DecodedPacket
                {
                    ProtocolName = sig.Name,
                    IsKnownSignature = true,
                    Binary = payload,
                    Hex = hexStr,
                    RawValue = ParseBinaryValue(payload),
                    BitCount = payload.Length,
                    MeasuredTeShortUs = Math.Round(tb, 1),
                    MeasuredTeLongUs = Math.Round(tb, 1),
                    MeasuredSyncUs = runStart > 0 ? Math.Round(pulses[runStart - 1].DurationUs, 0) : 0,
                    Confidence = syncIdx >= 0 ? 0.96 : 0.85,
                    ModulationSummary = $"NRZ ({sig.Name}, {baud} bps, Tb={tb:F1}µs, Preamble={preambleCells}b{syncInfo})",
                    MeasuredFskDeviationKHz = Math.Round(fskDevKHz, 1),
                    ReplayTimingsUs = BuildReplayTimings(pulses, runStart, endPulseIdx),
                    Symbols = symbols.ToArray(),
                    BurstStartTimeMs = pulses[runStart].StartTimeMs,
                    BurstEndTimeMs = cellEndMs[lastCell]
                });

                i = endPulseIdx + 1;
            }

            return results;
        }

        /// <summary>
        /// Signature-driven Manchester (bi-phase) decoder. A burst is a run of pulses that are one or two half-bits
        /// (<see cref="ProtocolSignature.TeShortUs"/>) long; the half-bit and the HIGH/LOW duty skew are measured on the
        /// burst itself. A first or last half-bit at the idle level merges into the gap around the burst and is restored.
        /// Both pair alignments are tried; the one that decodes the most bits and yields a payload wins. Then the sync word
        /// is located (at or after <see cref="ProtocolSignature.NrzMinPreambleBits"/> bits) or that many leading bits
        /// are skipped, and the longest <see cref="ProtocolSignature.ValidBitLengths"/> that fits and checks out is taken.
        /// </summary>
        private static List<DecodedPacket> TryDecodeManchesterWithSignature(ReadOnlySpan<PulseSymbol> pulses, ProtocolSignature sig, double fskDevKHz)
        {
            var results = new List<DecodedPacket>();
            double nominalTe = sig.TeShortUs;
            if (nominalTe <= 0 || sig.ValidBitLengths.Length == 0)
                return results;

            int[] lengthsDesc = sig.ValidBitLengths.Where(l => l > 0).Distinct().OrderByDescending(l => l).ToArray();
            if (lengthsDesc.Length == 0)
                return results;

            string sync = ProtocolSignature.ParseBitPattern(sig.NrzSyncWord);
            int preambleBits = Math.Clamp(sig.NrzMinPreambleBits, 0, 1024);
            double tol = Math.Clamp(sig.ToleranceRatio, 0.05, 0.65);
            bool oneStartsHigh = !sig.MarkIsLow; // G.E. Thomas: '1' = HIGH then LOW; IEEE 802.3: '1' = LOW then HIGH
            int minBurstPulses = Math.Max(4, lengthsDesc[^1] / 2);
            double minChipUs = nominalTe * 0.5 * (1.0 - tol);
            double maxChipUs = nominalTe * (2.0 * (1.0 + tol) + 0.5);
            string syncHex = sync.Length > 0 ? BinaryToHex(sync) : string.Empty;
            string convention = sig.MarkIsLow ? "IEEE 802.3" : "G.E. Thomas";

            bool IsChipPulse(double d) => d >= minChipUs && d <= maxChipUs;

            int n = pulses.Length;
            int i = 0;
            while (i < n)
            {
                // 1. Burst: consecutive pulses of one or two half-bits
                while (i < n && !IsChipPulse(pulses[i].DurationUs)) i++;
                if (i >= n) break;
                int start = i;
                while (i < n && IsChipPulse(pulses[i].DurationUs)) i++;
                int end = i; // exclusive
                if (end - start < minBurstPulses)
                    continue;

                // 2. Half-bit and duty skew, measured twice so the 1/2 half-bit split follows the measured half-bit
                double te = nominalTe, skewUs = 0;
                for (int pass = 0; pass < 2; pass++)
                {
                    double hSum = 0, lSum = 0;
                    int hChips = 0, lChips = 0;
                    for (int p = start; p < end; p++)
                    {
                        double d = pulses[p].DurationUs;
                        int chips = d < te * 1.5 ? 1 : 2;
                        if (pulses[p].IsHigh) { hSum += d; hChips += chips; }
                        else { lSum += d; lChips += chips; }
                    }
                    if (hChips == 0 || lChips == 0) { te = -1; break; }
                    double hMean = hSum / hChips, lMean = lSum / lChips;
                    te = (hMean + lMean) / 2.0;
                    skewUs = (hMean - lMean) / 2.0;
                }
                if (te <= 0 || Math.Abs(te - nominalTe) > nominalTe * tol)
                    continue;

                // 3. Half-bit chips with their times and source pulse
                var level = new List<bool>((end - start) * 2 + 2);
                var chipStartMs = new List<double>(level.Capacity);
                var chipEndMs = new List<double>(level.Capacity);
                var chipPulse = new List<int>(level.Capacity);
                for (int p = start; p < end; p++)
                {
                    var pulse = pulses[p];
                    double corrected = pulse.DurationUs + (pulse.IsHigh ? -skewUs : skewUs);
                    int chips = (int)Math.Round(corrected / te);
                    if (chips < 1 || chips > 2)
                        break; // a pulse that is not one or two half-bits after all: the burst ends here
                    double stepMs = (pulse.EndTimeMs - pulse.StartTimeMs) / chips;
                    for (int c = 0; c < chips; c++)
                    {
                        level.Add(pulse.IsHigh);
                        chipStartMs.Add(pulse.StartTimeMs + c * stepMs);
                        chipEndMs.Add(c == chips - 1 ? pulse.EndTimeMs : pulse.StartTimeMs + (c + 1) * stepMs);
                        chipPulse.Add(p);
                    }
                }
                if (level.Count < 4)
                    continue;

                // A first half-bit at the idle level merged into the gap before the burst: restore it in front
                double teMs = te / 1000.0;
                level.Insert(0, !level[0]);
                chipStartMs.Insert(0, chipStartMs[0] - teMs);
                chipEndMs.Insert(0, chipStartMs[1]);
                chipPulse.Insert(0, start > 0 ? start - 1 : start);

                // 4. Decode both alignments: pairs from chip 1 (burst as received) or chip 0 (with the restored half-bit)
                (string Bits, int FirstChip, string Payload, int PayloadStart, int SyncIdx, bool TailRestored)? best = null;
                foreach (int firstChip in new[] { 1, 0 })
                {
                    var bits = new StringBuilder(level.Count / 2 + 1);
                    int k = firstChip;
                    while (k + 1 < level.Count && level[k] != level[k + 1])
                    {
                        bits.Append(level[k] == oneStartsHigh ? '1' : '0');
                        k += 2;
                    }
                    // The last half-bit, at the idle level, merged into the gap after the burst
                    bool tailRestored = false;
                    if (k == level.Count - 1)
                    {
                        bits.Append(level[k] == oneStartsHigh ? '1' : '0');
                        tailRestored = true;
                    }

                    string decoded = bits.ToString();
                    int payloadStart, syncIdx = -1;
                    if (sync.Length > 0)
                    {
                        syncIdx = decoded.IndexOf(sync, Math.Min(preambleBits, decoded.Length), StringComparison.Ordinal);
                        if (syncIdx < 0) continue;
                        payloadStart = syncIdx + sync.Length;
                    }
                    else
                    {
                        payloadStart = preambleBits;
                    }

                    string? payload = null;
                    int available = decoded.Length - payloadStart;
                    foreach (int len in lengthsDesc)
                    {
                        if (len > available) continue;
                        string candidate = decoded.Substring(payloadStart, len);
                        if (sig.Checksum != null && sig.Checksum.Algorithm != PacketChecksumAlgorithm.None &&
                            !VerifySignatureChecksum(candidate, sig.Checksum))
                            continue;
                        payload = candidate;
                        break;
                    }
                    if (payload == null) continue;

                    if (best == null || decoded.Length > best.Value.Bits.Length)
                        best = (decoded, firstChip, payload, payloadStart, syncIdx, tailRestored);
                }
                if (best == null)
                    continue;

                var (allBits, chip0, payloadBits, pStart, sIdx, tailRestoredBest) = best.Value;
                if (tailRestoredBest)
                {
                    level.Add(!level[^1]);
                    chipStartMs.Add(chipEndMs[^1]);
                    chipEndMs.Add(chipEndMs[^1] + teMs);
                    chipPulse.Add(end < n ? end : end - 1);
                }
                string hexStr = BinaryToHex(payloadBits);
                int Chip(int bitIdx, int half) => chip0 + bitIdx * 2 + half;

                var symbols = new List<DecodedSymbolSpan>(payloadBits.Length + 2);
                int preambleEnd = sIdx >= 0 ? sIdx : pStart;
                if (preambleEnd > 0)
                {
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Pilot,
                        Label: "PRE",
                        BitIndex: -1,
                        StartTimeMs: chipStartMs[Chip(0, 0)],
                        EndTimeMs: chipEndMs[Chip(preambleEnd - 1, 1)],
                        FirstPhaseUs: Math.Round(preambleEnd * 2 * te, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }
                if (sIdx >= 0)
                {
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Sync,
                        Label: $"SYNC {syncHex}",
                        BitIndex: -1,
                        StartTimeMs: chipStartMs[Chip(sIdx, 0)],
                        EndTimeMs: chipEndMs[Chip(pStart - 1, 1)],
                        FirstPhaseUs: Math.Round(sync.Length * 2 * te, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }
                for (int b = 0; b < payloadBits.Length; b++)
                {
                    int c0 = Chip(pStart + b, 0);
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: payloadBits[b] == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                        Label: payloadBits[b].ToString(),
                        BitIndex: b,
                        StartTimeMs: Math.Round(chipStartMs[c0], 4),
                        EndTimeMs: Math.Round(chipEndMs[c0 + 1], 4),
                        FirstPhaseUs: Math.Round(te, 1),
                        SecondPhaseUs: Math.Round(te, 1),
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }

                int lastChip = Chip(pStart + payloadBits.Length - 1, 1);
                int endPulseIdx = Math.Min(n - 1, chipPulse[lastChip]);
                int baud = (int)Math.Round(1_000_000.0 / (2 * te));
                string syncInfo = sIdx >= 0 ? $", Sync={syncHex}" : "";
                results.Add(new DecodedPacket
                {
                    ProtocolName = sig.Name,
                    IsKnownSignature = true,
                    Binary = payloadBits,
                    Hex = hexStr,
                    RawValue = ParseBinaryValue(payloadBits),
                    BitCount = payloadBits.Length,
                    MeasuredTeShortUs = Math.Round(te, 1),
                    MeasuredTeLongUs = Math.Round(2 * te, 1),
                    MeasuredSyncUs = start > 0 ? Math.Round(pulses[start - 1].DurationUs, 0) : 0,
                    Confidence = sIdx >= 0 ? 0.96 : 0.88,
                    ModulationSummary = $"Manchester ({sig.Name}, {convention}, {baud} bps, Te={te:F1}µs, Preamble={preambleEnd}b{syncInfo})",
                    MeasuredFskDeviationKHz = Math.Round(fskDevKHz, 1),
                    ReplayTimingsUs = BuildReplayTimings(pulses, start, Math.Max(start, endPulseIdx)),
                    Symbols = symbols.ToArray(),
                    BurstStartTimeMs = chipStartMs[Chip(0, 0)],
                    BurstEndTimeMs = chipEndMs[lastChip]
                });
            }

            return results;
        }

        private static int FindLastHighPulseIndex(ReadOnlySpan<PulseSymbol> pulses, int startIdx, int endIdx)
        {
            for (int k = Math.Min(endIdx, pulses.Length - 1); k >= startIdx; k--)
            {
                if (pulses[k].IsHigh)
                    return k;
            }
            return startIdx;
        }

        private static int[] BuildReplayTimings(ReadOnlySpan<PulseSymbol> pulses, int startIdx, int endIdx)
        {
            if (startIdx < 0 || endIdx < startIdx || startIdx >= pulses.Length)
                return Array.Empty<int>();

            endIdx = Math.Min(endIdx, pulses.Length - 1);
            var timings = new List<int>(endIdx - startIdx + 2);

            // RadioPipeline.TransmitCode expects alternating [OFF_us, ON_us, OFF_us, ON_us...]
            if (pulses[startIdx].IsHigh)
            {
                timings.Add(12000); // Leading 12ms silence before first HIGH pulse
            }

            for (int i = startIdx; i <= endIdx; i++)
            {
                int durUs = (int)Math.Round(pulses[i].DurationUs);
                if (!pulses[i].IsHigh && durUs > 25000)
                {
                    durUs = 12000;
                }
                timings.Add(durUs);
            }

            return timings.ToArray();
        }

        /// <summary>
        /// Computes an 8-bit LFSR digest / CRC used by AcuRite 606TX / Technoline TX960 weather sensors.
        /// Generator polynomial: 0x98, Initial Key: 0xF1.
        /// </summary>
        public static byte ComputeLfsr8(ReadOnlySpan<byte> message, byte gen = 0x98, byte key = 0xF1)
        {
            byte sum = 0;
            for (int k = 0; k < message.Length; ++k)
            {
                byte data = message[k];
                for (int i = 7; i >= 0; --i)
                {
                    if (((data >> i) & 1) != 0)
                        sum ^= key;

                    if ((key & 1) != 0)
                        key = (byte)((key >> 1) ^ gen);
                    else
                        key = (byte)(key >> 1);
                }
            }
            return sum;
        }

        /// <summary>
        /// Computes a standard 8-bit CRC (e.g., polynomial 0x07 or 0x31) over a byte span.
        /// </summary>
        public static byte ComputeCrc8(ReadOnlySpan<byte> message, byte polynomial = 0x31, byte init = 0x00, byte finalXor = 0x00)
        {
            byte crc = init;
            for (int k = 0; k < message.Length; k++)
            {
                crc ^= message[k];
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((crc & 0x80) != 0)
                        crc = (byte)((crc << 1) ^ polynomial);
                    else
                        crc = (byte)(crc << 1);
                }
            }
            return (byte)(crc ^ finalXor);
        }

        /// <summary>
        /// Computes an 8-bit modular sum over a byte span.
        /// </summary>
        public static byte ComputeSum8(ReadOnlySpan<byte> message, byte init = 0x00, byte finalXor = 0x00)
        {
            int sum = init;
            for (int k = 0; k < message.Length; k++)
            {
                sum = (sum + message[k]) & 0xFF;
            }
            return (byte)(sum ^ finalXor);
        }

        /// <summary>
        /// Computes an 8-bit longitudinal XOR checksum over a byte span.
        /// </summary>
        public static byte ComputeXor8(ReadOnlySpan<byte> message, byte init = 0x00, byte finalXor = 0x00)
        {
            byte xor = init;
            for (int k = 0; k < message.Length; k++)
            {
                xor ^= message[k];
            }
            return (byte)(xor ^ finalXor);
        }

        /// <summary>
        /// Computes a 4-bit nibble sum across a bitstring segment.
        /// </summary>
        public static byte ComputeNibbleSum4(string dataBits, byte init = 0x00, byte finalXor = 0x00)
        {
            int sum = init & 0x0F;
            for (int i = 0; i < dataBits.Length; i += 4)
            {
                int len = Math.Min(4, dataBits.Length - i);
                int nib = Convert.ToInt32(dataBits.Substring(i, len).PadRight(4, '0'), 2);
                sum = (sum + nib) & 0x0F;
            }
            return (byte)((sum ^ finalXor) & 0x0F);
        }

        /// <summary>
        /// The digest the checksum definition expects for this packet, as it should appear in the digest field (up to 32 bits for the
        /// generic algorithms, 8 for the legacy ones).
        /// </summary>
        public static ulong ComputeChecksumValue(string binary, PacketChecksumDefinition checksum)
        {
            if (checksum.Algorithm == PacketChecksumAlgorithm.None || string.IsNullOrEmpty(binary))
                return 0;

            int start = Math.Clamp(checksum.DataStartBit, 0, Math.Max(0, binary.Length - 1));
            int len = Math.Clamp(checksum.DataBitLength, 0, binary.Length - start);
            if (len <= 0)
                return 0;

            string dataSlice = binary.Substring(start, len);
            ulong? generic = ChecksumEngine.Compute(dataSlice, checksum);
            if (generic.HasValue)
                return generic.Value;

            if (checksum.Algorithm == PacketChecksumAlgorithm.NibbleSum4)
            {
                return ComputeNibbleSum4(dataSlice, (byte)checksum.InitialValue, (byte)checksum.FinalXor);
            }

            if (checksum.Algorithm == PacketChecksumAlgorithm.InvertedCopy)
            {
                // Digest is the bitwise NOT of the data bits (e.g. NEC command / ~command); bit order does not matter.
                int n = Math.Min(8, len);
                ulong data = Convert.ToUInt64(dataSlice.Substring(0, n), 2);
                return (byte)(~data & ((1UL << n) - 1UL));
            }

            int byteCount = (len + 7) / 8;
            Span<byte> bytes = stackalloc byte[byteCount];
            bytes.Clear();

            for (int i = 0; i < len; i++)
            {
                if (dataSlice[i] == '1')
                {
                    int bIdx = i >> 3;
                    int bitPos = 7 - (i & 7);
                    bytes[bIdx] |= (byte)(1 << bitPos);
                }
            }

            return checksum.Algorithm switch
            {
                PacketChecksumAlgorithm.Lfsr8 => (byte)(ComputeLfsr8(bytes, (byte)checksum.Polynomial, (byte)checksum.InitialValue) ^ (byte)checksum.FinalXor),
                PacketChecksumAlgorithm.Crc8 => ComputeCrc8(bytes, (byte)checksum.Polynomial, (byte)checksum.InitialValue, (byte)checksum.FinalXor),
                PacketChecksumAlgorithm.Sum8 => ComputeSum8(bytes, (byte)checksum.InitialValue, (byte)checksum.FinalXor),
                PacketChecksumAlgorithm.Xor8 => ComputeXor8(bytes, (byte)checksum.InitialValue, (byte)checksum.FinalXor),
                _ => 0UL
            };
        }

        public static bool VerifySignatureChecksum(string binary, PacketChecksumDefinition? checksum)
        {
            if (checksum == null || checksum.Algorithm == PacketChecksumAlgorithm.None)
                return true;

            // Definitions can come from hand-edited or imported protocols.json, so treat the field layout as untrusted:
            // a bad offset/length must fail the match, never throw on every received packet.
            int offset = checksum.ChecksumBitOffset;
            int length = checksum.ChecksumBitLength;
            if (offset < 0 || length < 1 || length > 64 || (long)offset + length > binary.Length)
                return false;

            ulong expected = ComputeChecksumValue(binary, checksum);
            ulong actual = ParseBinaryValue(binary.AsSpan(offset, length));
            ulong mask = length >= 64 ? ulong.MaxValue : (1UL << length) - 1UL;
            return (expected & mask) == (actual & mask);
        }

        /// <summary>
        /// Parses a '0'/'1' string as an unsigned big-endian value. Returns 0 when it is longer than 64 bits (the full
        /// bits are still carried in <see cref="DecodedPacket.Binary"/> and <see cref="BinaryToHex"/>), so an over-long
        /// frame received over the air can never throw an OverflowException out of the decoder.
        /// </summary>
        internal static ulong ParseBinaryValue(ReadOnlySpan<char> bin)
        {
            if (bin.Length == 0 || bin.Length > 64)
                return 0UL;

            ulong v = 0;
            foreach (char c in bin)
                v = (v << 1) | (c == '1' ? 1UL : 0UL);
            return v;
        }

        /// <summary>
        /// Formats a '0'/'1' string of any length as "0x" + hex, right-aligned exactly like
        /// <c>value.ToString("X" + (bits + 3) / 4)</c> does for 64 bits or fewer.
        /// </summary>
        internal static string BinaryToHex(string bin)
        {
            int digits = (bin.Length + 3) / 4;
            if (digits == 0)
                return "0x0";

            const string hex = "0123456789ABCDEF";
            int pad = digits * 4 - bin.Length;
            var chars = new char[digits + 2];
            chars[0] = '0';
            chars[1] = 'x';
            for (int d = 0; d < digits; d++)
            {
                int nibble = 0;
                for (int k = 0; k < 4; k++)
                {
                    int idx = d * 4 + k - pad;
                    nibble = (nibble << 1) | (idx >= 0 && bin[idx] == '1' ? 1 : 0);
                }
                chars[d + 2] = hex[nibble];
            }
            return new string(chars);
        }

        /// <summary>
        /// Rejoins marks that a carrier dip split in two (HIGH, short LOW, HIGH), e.g. when the trigger threshold sits
        /// near the top of the envelope. A LOW shorter than <paramref name="maxNotchUs"/> cannot be a data gap, so a
        /// HIGH-notch-HIGH run whose total still fits a mark (<= <paramref name="maxMarkUs"/>) is one mark.
        /// Returns the input unchanged when there is nothing to repair.
        /// </summary>
        internal static ReadOnlySpan<PulseSymbol> RepairNotchedMarks(ReadOnlySpan<PulseSymbol> pulses, double maxNotchUs, double maxMarkUs)
        {
            bool IsNotch(ReadOnlySpan<PulseSymbol> p, int k) =>
                k + 2 < p.Length && p[k].IsHigh && !p[k + 1].IsHigh && p[k + 1].DurationUs < maxNotchUs && p[k + 2].IsHigh &&
                p[k].DurationUs + p[k + 1].DurationUs + p[k + 2].DurationUs <= maxMarkUs;

            int first = -1;
            for (int k = 0; k < pulses.Length; k++)
            {
                if (IsNotch(pulses, k)) { first = k; break; }
            }
            if (first < 0)
                return pulses;

            var merged = new List<PulseSymbol>(pulses.Length);
            for (int k = 0; k < first; k++)
                merged.Add(pulses[k]);
            for (int k = first; k < pulses.Length; k++)
            {
                var cur = pulses[k];
                while (cur.IsHigh && k + 2 < pulses.Length && !pulses[k + 1].IsHigh && pulses[k + 1].DurationUs < maxNotchUs &&
                       pulses[k + 2].IsHigh && cur.DurationUs + pulses[k + 1].DurationUs + pulses[k + 2].DurationUs <= maxMarkUs)
                {
                    var next = pulses[k + 2];
                    cur = new PulseSymbol(
                        IsHigh: true,
                        DurationUs: cur.DurationUs + pulses[k + 1].DurationUs + next.DurationUs,
                        StartTimeMs: cur.StartTimeMs,
                        EndTimeMs: next.EndTimeMs,
                        SampleCount: cur.SampleCount + pulses[k + 1].SampleCount + next.SampleCount);
                    k += 2;
                }
                merged.Add(cur);
            }
            return merged.ToArray();
        }

        /// <summary>
        /// Data-driven Pulse Position Modulation (PPM) decoder for custom or user-defined PPM protocols.
        /// Notched marks are rejoined first (see <see cref="RepairNotchedMarks"/>).
        /// </summary>
        private static List<DecodedPacket> TryDecodePpmWithSignature(ReadOnlySpan<PulseSymbol> pulses, ProtocolSignature sig)
        {
            var results = new List<DecodedPacket>();
            if (sig.ValidBitLengths.Length == 0)
                return results;

            int minBits = sig.ValidBitLengths.Min();
            int maxBits = sig.ValidBitLengths.Max();
            int n = pulses.Length;
            if (n < minBits * 2)
                return results;

            double markUs = sig.PpmMarkUs > 0 ? sig.PpmMarkUs : 800.0;
            double markMin = markUs * (1.0 - sig.ToleranceRatio);
            double markMax = markUs * (1.0 + sig.ToleranceRatio + 0.25);

            double midPoint = (sig.TeShortUs + sig.TeLongUs) * 0.5;
            double shortMin = sig.TeShortUs * (1.0 - sig.ToleranceRatio);
            double shortMax = Math.Min(midPoint, sig.TeShortUs * (1.0 + sig.ToleranceRatio));
            double longMin = Math.Max(midPoint, sig.TeLongUs * (1.0 - sig.ToleranceRatio));
            double longMax = sig.TeLongUs * (1.0 + sig.ToleranceRatio);

            pulses = RepairNotchedMarks(pulses, shortMin, markMax);
            n = pulses.Length;
            if (n < minBits * 2)
                return results;

            for (int i = 0; i <= n - minBits * 2; i++)
            {
                if (!pulses[i].IsHigh || pulses[i].DurationUs < markMin || pulses[i].DurationUs > markMax)
                    continue;

                bool precededBySync = (i == 0) || (!pulses[i - 1].IsHigh && pulses[i - 1].DurationUs >= sig.SyncMinUs * 0.75);
                if (!precededBySync)
                    continue;

                double syncUs = (i > 0 && !pulses[i - 1].IsHigh) ? pulses[i - 1].DurationUs : sig.SyncMinUs;
                var sb = new StringBuilder(maxBits);
                double sumShort = 0; int countShort = 0;
                double sumLong = 0; int countLong = 0;
                int b = 0;

                while (b < maxBits && (i + b * 2 + 1) < n)
                {
                    ref readonly var highP = ref pulses[i + b * 2];
                    ref readonly var lowP = ref pulses[i + b * 2 + 1];

                    if (!highP.IsHigh || highP.DurationUs < markMin || highP.DurationUs > markMax || lowP.IsHigh)
                        break;

                    double lowDur = lowP.DurationUs;
                    if (lowDur >= shortMin && lowDur <= shortMax)
                    {
                        sb.Append(sig.LongHighIsOne ? '1' : '0');
                        sumShort += lowDur;
                        countShort++;
                        b++;
                    }
                    else if (lowDur > longMin && lowDur <= longMax)
                    {
                        sb.Append(sig.LongHighIsOne ? '0' : '1');
                        sumLong += lowDur;
                        countLong++;
                        b++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (!sig.ValidBitLengths.Contains(b))
                    continue;

                int endIdx = i + b * 2 - 1;
                if (sig.RequireTrailerStopPulse)
                {
                    int trailerIdx = i + b * 2;
                    if (trailerIdx >= n || !pulses[trailerIdx].IsHigh || pulses[trailerIdx].DurationUs < markMin || pulses[trailerIdx].DurationUs > markMax)
                        continue;
                    endIdx = trailerIdx;
                }

                string bin = sb.ToString();
                if (sig.Checksum != null && sig.Checksum.Algorithm != PacketChecksumAlgorithm.None &&
                    !VerifySignatureChecksum(bin, sig.Checksum))
                {
                    continue;
                }

                ulong rawVal = ParseBinaryValue(bin);
                string hexStr = BinaryToHex(bin);
                double avgShort = countShort > 0 ? sumShort / countShort : sig.TeShortUs;
                double avgLong = countLong > 0 ? sumLong / countLong : sig.TeLongUs;

                var symbols = new List<DecodedSymbolSpan>(b + 3);
                if (i > 0 && !pulses[i - 1].IsHigh)
                {
                    var syncPulse = pulses[i - 1];
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Sync,
                        Label: "SYNC",
                        BitIndex: -1,
                        StartTimeMs: syncPulse.StartTimeMs,
                        EndTimeMs: syncPulse.EndTimeMs,
                        FirstPhaseUs: Math.Round(syncPulse.DurationUs, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }

                for (int bitIdx = 0; bitIdx < b; bitIdx++)
                {
                    int highIdx = i + bitIdx * 2;
                    int lowIdx = highIdx + 1;
                    char bitChar = bin[bitIdx];
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                        Label: bitChar.ToString(),
                        BitIndex: bitIdx,
                        StartTimeMs: pulses[highIdx].StartTimeMs,
                        EndTimeMs: pulses[lowIdx].EndTimeMs,
                        FirstPhaseUs: Math.Round(pulses[highIdx].DurationUs, 1),
                        SecondPhaseUs: Math.Round(pulses[lowIdx].DurationUs, 1),
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }

                if (sig.RequireTrailerStopPulse && endIdx < n)
                {
                    var sp = pulses[endIdx];
                    symbols.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Stop,
                        Label: "STOP",
                        BitIndex: -1,
                        StartTimeMs: sp.StartTimeMs,
                        EndTimeMs: sp.EndTimeMs,
                        FirstPhaseUs: Math.Round(sp.DurationUs, 1),
                        SecondPhaseUs: 0,
                        ProtocolName: sig.Name,
                        PacketHex: hexStr));
                }

                results.Add(new DecodedPacket
                {
                    ProtocolName = sig.Name,
                    IsKnownSignature = true,
                    Binary = bin,
                    Hex = hexStr,
                    RawValue = rawVal,
                    BitCount = b,
                    MeasuredTeShortUs = Math.Round(avgShort, 1),
                    MeasuredTeLongUs = Math.Round(avgLong, 1),
                    MeasuredSyncUs = Math.Round(syncUs, 0),
                    Confidence = 0.94,
                    ModulationSummary = $"PPM ({sig.Name}, Mark={markUs:F0}µs, T0={avgShort:F0}µs, T1={avgLong:F0}µs)",
                    ReplayTimingsUs = BuildReplayTimings(pulses, i, endIdx),
                    Symbols = symbols.ToArray(),
                    BurstStartTimeMs = pulses[i].StartTimeMs,
                    BurstEndTimeMs = pulses[endIdx].EndTimeMs
                });

                i = endIdx;
            }

            return results;
        }

        /// <summary>
        /// Data-driven IR pulse-distance decoder (NEC / Samsung32 style), e.g. for IR-over-RF repeaters:
        /// [header mark][header space] then N x ([fixed mark][short/long space]) and a trailing stop mark.
        /// Shorter "button still held" repeat bursts that follow a decoded frame within ~1.5 frame periods are
        /// folded into that frame's RepeatCount and annotated with REPEAT symbols instead of decoding as noise.
        /// </summary>
        /// <summary>
        /// Merges runs of [mark, short space-level gap, mark, ...] separated by gaps no longer than <paramref name="maxGapUs"/>
        /// (IR carrier cycles) into a single mark spanning the first to the last mark pulse.
        /// </summary>
        internal static PulseSymbol[] BridgeIrCarrierCycles(ReadOnlySpan<PulseSymbol> pulses, bool markLevel, double maxGapUs)
        {
            var bridged = new List<PulseSymbol>(pulses.Length);
            int i = 0;
            while (i < pulses.Length)
            {
                var first = pulses[i];
                if (first.IsHigh == markLevel)
                {
                    int j = i;
                    int samples = first.SampleCount;
                    while (j + 2 < pulses.Length &&
                           pulses[j + 1].IsHigh != markLevel && pulses[j + 1].DurationUs <= maxGapUs &&
                           pulses[j + 2].IsHigh == markLevel)
                    {
                        samples += pulses[j + 1].SampleCount + pulses[j + 2].SampleCount;
                        j += 2;
                    }
                    if (j > i)
                    {
                        var last = pulses[j];
                        bridged.Add(new PulseSymbol(markLevel, (last.EndTimeMs - first.StartTimeMs) * 1000.0, first.StartTimeMs, last.EndTimeMs, samples));
                        i = j + 1;
                        continue;
                    }
                }
                bridged.Add(first);
                i++;
            }
            return bridged.ToArray();
        }

        private static List<DecodedPacket> TryDecodeIrPulseDistanceWithSignature(ReadOnlySpan<PulseSymbol> pulses, ProtocolSignature sig)
        {
            var results = new List<DecodedPacket>();
            if (sig.ValidBitLengths.Length == 0 || sig.HeaderMarkUs <= 0 || sig.HeaderSpaceUs <= 0)
                return results;

            bool markLevel = !sig.MarkIsLow;
            if (sig.HasIrCarrier)
            {
                // Carrier cycles arrive as a burst of short mark pulses; fold each burst back into one mark
                pulses = BridgeIrCarrierCycles(pulses, markLevel, maxGapUs: 3000.0 / sig.IrCarrierKHz);
            }

            int maxBits = sig.ValidBitLengths.Max();
            int n = pulses.Length;
            double tol = sig.ToleranceRatio;
            double hdrTol = Math.Max(0.25, tol);

            double hdrMarkMin = sig.HeaderMarkUs * (1.0 - hdrTol);
            double hdrMarkMax = sig.HeaderMarkUs * (1.0 + hdrTol);
            double hdrSpaceMin = sig.HeaderSpaceUs * (1.0 - hdrTol);
            double hdrSpaceMax = sig.HeaderSpaceUs * (1.0 + hdrTol);

            double markUs = sig.PpmMarkUs > 0 ? sig.PpmMarkUs : 560.0;
            double markMin = markUs * (1.0 - tol);
            double markMax = markUs * (1.0 + tol + 0.25);

            double midPoint = (sig.TeShortUs + sig.TeLongUs) * 0.5;
            double shortMin = sig.TeShortUs * (1.0 - tol);
            double shortMax = Math.Min(midPoint, sig.TeShortUs * (1.0 + tol));
            double longMin = Math.Max(midPoint, sig.TeLongUs * (1.0 - tol));
            double longMax = sig.TeLongUs * (1.0 + tol);

            double repeatWindowMs = (sig.RepeatFramePeriodUs > 0 ? sig.RepeatFramePeriodUs * 1.5 : 250_000) / 1000.0;
            double repeatGapLimitUs = Math.Max(sig.HeaderSpaceUs, sig.TeLongUs) * 1.6;
            char shortBit = sig.LongHighIsOne ? '0' : '1';
            char longBit = sig.LongHighIsOne ? '1' : '0';

            // Frame awaiting finalization so trailing repeat bursts can be attached to it.
            DecodedPacket? pending = null;
            List<DecodedSymbolSpan>? pendingSymbols = null;
            int pendingRepeats = 0;
            double lastBurstStartMs = double.NegativeInfinity;

            void FlushPending()
            {
                if (pending == null) return;
                results.Add(new DecodedPacket
                {
                    ProtocolName = pending.ProtocolName,
                    IsKnownSignature = true,
                    Binary = pending.Binary,
                    Hex = pending.Hex,
                    RawValue = pending.RawValue,
                    BitCount = pending.BitCount,
                    MeasuredTeShortUs = pending.MeasuredTeShortUs,
                    MeasuredTeLongUs = pending.MeasuredTeLongUs,
                    MeasuredSyncUs = pending.MeasuredSyncUs,
                    RepeatCount = 1 + pendingRepeats,
                    Confidence = pending.Confidence,
                    ModulationSummary = pending.ModulationSummary,
                    ReplayTimingsUs = pending.ReplayTimingsUs,
                    Symbols = pendingSymbols!.ToArray(),
                    BurstStartTimeMs = pending.BurstStartTimeMs,
                    BurstEndTimeMs = pending.BurstEndTimeMs
                });
                pending = null;
                pendingSymbols = null;
                pendingRepeats = 0;
            }

            for (int i = 0; i < n - 1; i++)
            {
                ref readonly var hdrMark = ref pulses[i];
                if (hdrMark.IsHigh != markLevel || hdrMark.DurationUs < hdrMarkMin || hdrMark.DurationUs > hdrMarkMax)
                    continue;

                ref readonly var hdrSpace = ref pulses[i + 1];
                if (hdrSpace.IsHigh == markLevel)
                    continue;

                // 1. Full data frame: header space matches, then (mark, space) bit pairs and a stop mark
                if (hdrSpace.DurationUs >= hdrSpaceMin && hdrSpace.DurationUs <= hdrSpaceMax)
                {
                    int k = i + 2;
                    var sb = new StringBuilder(maxBits);
                    double sumShort = 0; int countShort = 0;
                    double sumLong = 0; int countLong = 0;
                    int b = 0;

                    while (b < maxBits && (k + b * 2 + 1) < n)
                    {
                        ref readonly var markP = ref pulses[k + b * 2];
                        ref readonly var spaceP = ref pulses[k + b * 2 + 1];

                        if (markP.IsHigh != markLevel || markP.DurationUs < markMin || markP.DurationUs > markMax || spaceP.IsHigh == markLevel)
                            break;

                        double spaceDur = spaceP.DurationUs;
                        if (spaceDur >= shortMin && spaceDur <= shortMax)
                        {
                            sb.Append(shortBit);
                            sumShort += spaceDur;
                            countShort++;
                            b++;
                        }
                        else if (spaceDur > longMin && spaceDur <= longMax)
                        {
                            sb.Append(longBit);
                            sumLong += spaceDur;
                            countLong++;
                            b++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    int stopIdx = k + b * 2;
                    // A real stop mark is followed by idle; another bit-sized space means the frame was cut short at maxBits.
                    bool hasStop = stopIdx < n && pulses[stopIdx].IsHigh == markLevel &&
                                   pulses[stopIdx].DurationUs >= markMin && pulses[stopIdx].DurationUs <= markMax &&
                                   (stopIdx + 1 >= n || pulses[stopIdx + 1].DurationUs > longMax);
                    bool endsAtIdle = hasStop || stopIdx >= n || pulses[stopIdx].DurationUs > longMax;

                    string bin = sb.ToString();
                    bool valid = sig.ValidBitLengths.Contains(b) &&
                                 (sig.RequireTrailerStopPulse ? hasStop : endsAtIdle) &&
                                 (sig.Checksum == null || sig.Checksum.Algorithm == PacketChecksumAlgorithm.None ||
                                  VerifySignatureChecksum(bin, sig.Checksum));

                    if (valid)
                    {
                        FlushPending();

                        int endIdx = hasStop ? stopIdx : k + b * 2 - 1;
                        ulong rawVal = ParseBinaryValue(bin);
                        string hexStr = BinaryToHex(bin);
                        double avgShort = countShort > 0 ? sumShort / countShort : sig.TeShortUs;
                        double avgLong = countLong > 0 ? sumLong / countLong : sig.TeLongUs;

                        var symbols = new List<DecodedSymbolSpan>(b + 4)
                        {
                            new DecodedSymbolSpan(
                                Kind: DecodedSymbolKind.Sync,
                                Label: "HDR",
                                BitIndex: -1,
                                StartTimeMs: hdrMark.StartTimeMs,
                                EndTimeMs: hdrSpace.EndTimeMs,
                                FirstPhaseUs: Math.Round(hdrMark.DurationUs, 1),
                                SecondPhaseUs: Math.Round(hdrSpace.DurationUs, 1),
                                ProtocolName: sig.Name,
                                PacketHex: hexStr)
                        };

                        for (int bitIdx = 0; bitIdx < b; bitIdx++)
                        {
                            int markIdx = k + bitIdx * 2;
                            char bitChar = bin[bitIdx];
                            symbols.Add(new DecodedSymbolSpan(
                                Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                                Label: bitChar.ToString(),
                                BitIndex: bitIdx,
                                StartTimeMs: pulses[markIdx].StartTimeMs,
                                EndTimeMs: pulses[markIdx + 1].EndTimeMs,
                                FirstPhaseUs: Math.Round(pulses[markIdx].DurationUs, 1),
                                SecondPhaseUs: Math.Round(pulses[markIdx + 1].DurationUs, 1),
                                ProtocolName: sig.Name,
                                PacketHex: hexStr));
                        }

                        if (hasStop)
                        {
                            var sp = pulses[stopIdx];
                            symbols.Add(new DecodedSymbolSpan(
                                Kind: DecodedSymbolKind.Stop,
                                Label: "STOP",
                                BitIndex: -1,
                                StartTimeMs: sp.StartTimeMs,
                                EndTimeMs: sp.EndTimeMs,
                                FirstPhaseUs: Math.Round(sp.DurationUs, 1),
                                SecondPhaseUs: 0,
                                ProtocolName: sig.Name,
                                PacketHex: hexStr));
                        }

                        pending = new DecodedPacket
                        {
                            ProtocolName = sig.Name,
                            IsKnownSignature = true,
                            Binary = bin,
                            Hex = hexStr,
                            RawValue = rawVal,
                            BitCount = b,
                            MeasuredTeShortUs = Math.Round(avgShort, 1),
                            MeasuredTeLongUs = Math.Round(avgLong, 1),
                            MeasuredSyncUs = Math.Round(hdrMark.DurationUs, 0),
                            Confidence = 0.94,
                            ModulationSummary = $"IR Pulse-Distance ({sig.Name}, Hdr={hdrMark.DurationUs:F0}/{hdrSpace.DurationUs:F0}µs, Mark={markUs:F0}µs, T0={avgShort:F0}µs, T1={avgLong:F0}µs)",
                            ReplayTimingsUs = BuildReplayTimings(pulses, i, endIdx),
                            BurstStartTimeMs = hdrMark.StartTimeMs,
                            BurstEndTimeMs = pulses[endIdx].EndTimeMs
                        };
                        pendingSymbols = symbols;
                        lastBurstStartMs = hdrMark.StartTimeMs;
                        i = endIdx;
                        continue;
                    }
                }

                // 2. Repeat burst: a header mark shortly after a decoded frame that does not carry a full payload
                if (pending != null && hdrMark.StartTimeMs - lastBurstStartMs <= repeatWindowMs)
                {
                    int j = i + 1;
                    while (j < n && pulses[j].DurationUs <= repeatGapLimitUs &&
                           !(pulses[j].IsHigh == markLevel && pulses[j].DurationUs >= hdrMarkMin))
                    {
                        j++;
                    }
                    int repeatEnd = Math.Max(i + 1, j - 1);
                    if (repeatEnd >= n) repeatEnd = n - 1;

                    pendingSymbols!.Add(new DecodedSymbolSpan(
                        Kind: DecodedSymbolKind.Repeat,
                        Label: "REPEAT",
                        BitIndex: -1,
                        StartTimeMs: hdrMark.StartTimeMs,
                        EndTimeMs: pulses[repeatEnd].EndTimeMs,
                        FirstPhaseUs: Math.Round(hdrMark.DurationUs, 1),
                        SecondPhaseUs: Math.Round(hdrSpace.DurationUs, 1),
                        ProtocolName: sig.Name,
                        PacketHex: pending.Hex));
                    pendingRepeats++;
                    lastBurstStartMs = hdrMark.StartTimeMs;
                    i = repeatEnd;
                }
            }

            FlushPending();
            return results;
        }

        /// <summary>
        /// Attaches default dissector schemas (fields + checksum) to known protocols when not already populated in JSON.
        /// </summary>
        public static ProtocolSignature EnsureDefaultDissectorSchema(ProtocolSignature sig)
        {
            if (sig.Fields is { Length: > 0 })
                return sig;

            if (string.Equals(sig.Name, "AcuRite 606TX", StringComparison.OrdinalIgnoreCase))
            {
                return sig with
                {
                    Category = string.IsNullOrEmpty(sig.Category) ? "Weather & Telemetry Sensors" : sig.Category,
                    FramingStyle = PhysicalFramingStyle.Ppm,
                    PpmMarkUs = sig.PpmMarkUs > 0 ? sig.PpmMarkUs : 800,
                    RequireTrailerStopPulse = true,
                    Fields = new PacketFieldDefinition[]
                    {
                        new()
                        {
                            Name = "Sensor ID",
                            Description = "8-bit rolling power-on transmitter identifier",
                            BitOffset = 0,
                            BitLength = 8,
                            FieldType = PacketFieldType.Hex,
                            ColorHex = "#38bdf8"
                        },
                        new()
                        {
                            Name = "Battery",
                            Description = "Transmitter battery status (1 = OK, 0 = LOW)",
                            BitOffset = 8,
                            BitLength = 1,
                            FieldType = PacketFieldType.Boolean,
                            TrueLabel = "OK",
                            FalseLabel = "LOW",
                            ColorHex = "#34d399"
                        },
                        new()
                        {
                            Name = "TX Button",
                            Description = "Manual transmit button flag",
                            BitOffset = 9,
                            BitLength = 1,
                            FieldType = PacketFieldType.Boolean,
                            TrueLabel = "Pressed",
                            FalseLabel = "Idle",
                            ColorHex = "#f59e0b"
                        },
                        new()
                        {
                            Name = "Channel",
                            Description = "2-bit sensor channel selector",
                            BitOffset = 10,
                            BitLength = 2,
                            FieldType = PacketFieldType.Enum,
                            EnumMap = new Dictionary<string, string>
                            {
                                ["0"] = "A",
                                ["1"] = "B",
                                ["2"] = "C",
                                ["3"] = "D"
                            },
                            ColorHex = "#c084fc"
                        },
                        new()
                        {
                            Name = "Temperature",
                            Description = "12-bit signed temperature (raw * 0.1 °C)",
                            BitOffset = 12,
                            BitLength = 12,
                            FieldType = PacketFieldType.SignedIntTwosComplement,
                            PreOffset = 0.0,
                            Scale = 0.1,
                            PostOffset = 0.0,
                            DecimalPlaces = 1,
                            Unit = "°C",
                            AppendFahrenheit = true,
                            ColorHex = "#fb7185"
                        },
                        new()
                        {
                            Name = "Checksum",
                            Description = "LFSR-8 digest (poly=0x98, init=0xF1) over bytes 0..2",
                            BitOffset = 24,
                            BitLength = 8,
                            FieldType = PacketFieldType.Checksum,
                            ColorHex = "#a855f7"
                        }
                    },
                    Checksum = sig.Checksum ?? new PacketChecksumDefinition
                    {
                        Algorithm = PacketChecksumAlgorithm.Lfsr8,
                        DataStartBit = 0,
                        DataBitLength = 24,
                        ChecksumBitOffset = 24,
                        ChecksumBitLength = 8,
                        Polynomial = 0x98,
                        InitialValue = 0xF1,
                        FinalXor = 0x00
                    }
                };
            }

            if (sig.Name.Contains("Eurochron", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Auriol", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Rubicson", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("WG-PB12V1", StringComparison.OrdinalIgnoreCase))
            {
                return sig with
                {
                    Category = string.IsNullOrEmpty(sig.Category) ? "Weather & Telemetry Sensors" : sig.Category,
                    Fields = new PacketFieldDefinition[]
                    {
                        new() { Name = "Sensor ID", Description = "8-bit station ID", BitOffset = 0, BitLength = 8, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                        new() { Name = "Battery", Description = "Battery status", BitOffset = 8, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "OK", FalseLabel = "LOW", ColorHex = "#34d399" },
                        new() { Name = "TX Mode", Description = "Manual/Forced transmit bit", BitOffset = 9, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "Manual", FalseLabel = "Auto", ColorHex = "#f59e0b" },
                        new()
                        {
                            Name = "Channel",
                            Description = "Channel number (1..3)",
                            BitOffset = 10,
                            BitLength = 2,
                            FieldType = PacketFieldType.Enum,
                            EnumMap = new Dictionary<string, string> { ["0"] = "Ch 1", ["1"] = "Ch 2", ["2"] = "Ch 3", ["3"] = "Ch 4" },
                            ColorHex = "#c084fc"
                        },
                        new()
                        {
                            Name = "Temperature",
                            Description = "12-bit signed temperature (0.1 °C resolution)",
                            BitOffset = 12,
                            BitLength = 12,
                            FieldType = PacketFieldType.SignedIntTwosComplement,
                            PreOffset = 0.0,
                            Scale = 0.1,
                            PostOffset = 0.0,
                            DecimalPlaces = 1,
                            Unit = "°C",
                            AppendFahrenheit = true,
                            ColorHex = "#fb7185"
                        },
                        new() { Name = "Humidity / Status", Description = "Trailing sensor telemetry / CRC byte", BitOffset = 24, BitLength = 12, FieldType = PacketFieldType.UnsignedInt, Unit = "%", ColorHex = "#2dd4bf" }
                    }
                };
            }

            if (sig.Name.Contains("CAME", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Nice FLO", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Holtek", StringComparison.OrdinalIgnoreCase))
            {
                return sig with
                {
                    Category = string.IsNullOrEmpty(sig.Category) ? "Gates & Garage Remotes" : sig.Category,
                    Fields = new PacketFieldDefinition[]
                    {
                        new() { Name = "Address / Dip Code", Description = "8-bit remote address / dip-switch bank", BitOffset = 0, BitLength = 8, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                        new()
                        {
                            Name = "Button Code",
                            Description = "4-bit key/channel selector",
                            BitOffset = 8,
                            BitLength = 4,
                            FieldType = PacketFieldType.Enum,
                            EnumMap = new Dictionary<string, string>
                            {
                                ["1"] = "Button 1",
                                ["2"] = "Button 2",
                                ["4"] = "Button 3",
                                ["8"] = "Button 4",
                                ["0"] = "Button A (0)"
                            },
                            ColorHex = "#34d399"
                        }
                    }
                };
            }

            if (sig.Name.Contains("Princeton", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("EV1527", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("rc-switch", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("SMC5326", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("PT2240", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Kerui", StringComparison.OrdinalIgnoreCase) ||
                sig.Name.Contains("Chuango", StringComparison.OrdinalIgnoreCase))
            {
                return sig with
                {
                    Category = string.IsNullOrEmpty(sig.Category) ? "Remotes & Security Sensors" : sig.Category,
                    Fields = new PacketFieldDefinition[]
                    {
                        new() { Name = "Device Address", Description = "20-bit fixed learning/tristate address", BitOffset = 0, BitLength = 20, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                        new()
                        {
                            Name = "Key / Zone Data",
                            Description = "4-bit button or sensor trigger nibble (D0..D3)",
                            BitOffset = 20,
                            BitLength = 4,
                            FieldType = PacketFieldType.BitFlags,
                            ColorHex = "#34d399"
                        }
                    }
                };
            }

            if (sig.Name.Contains("KeeLoq", StringComparison.OrdinalIgnoreCase))
            {
                return sig with
                {
                    Category = string.IsNullOrEmpty(sig.Category) ? "Gates & Garage Remotes" : sig.Category,
                    Fields = new PacketFieldDefinition[]
                    {
                        new() { Name = "Encrypted Hopping Code", Description = "32-bit KeeLoq NLFSR encrypted block", BitOffset = 0, BitLength = 32, FieldType = PacketFieldType.Hex, ColorHex = "#a855f7" },
                        new() { Name = "Serial Number", Description = "28-bit transmitter serial number", BitOffset = 32, BitLength = 28, FieldType = PacketFieldType.Hex, ColorHex = "#38bdf8" },
                        new() { Name = "Button Map", Description = "4-bit function/button code (S0..S3)", BitOffset = 60, BitLength = 4, FieldType = PacketFieldType.Hex, ColorHex = "#34d399" },
                        new() { Name = "Vlow (Battery Low)", Description = "Battery low indicator flag", BitOffset = 64, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "LOW", FalseLabel = "OK", ColorHex = "#fb7185" },
                        new() { Name = "Repeat Flag", Description = "Repeat frame indicator", BitOffset = 65, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "Repeat", FalseLabel = "First", ColorHex = "#f59e0b" }
                    }
                };
            }

            return sig;
        }
    }
}
