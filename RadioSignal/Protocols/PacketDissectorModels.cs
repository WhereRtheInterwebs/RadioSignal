using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RadioSignal.Protocols
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PhysicalFramingStyle
    {
        Pwm,
        Ppm,
        Manchester,
        FskNrz,
        IrPulseDistance
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PacketFieldType
    {
        UnsignedInt,
        SignedIntTwosComplement,
        Boolean,
        Enum,
        Hex,
        BitFlags,
        Checksum
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PacketChecksumAlgorithm
    {
        None,
        Lfsr8,
        Crc8,
        Sum8,
        Xor8,
        NibbleSum4,
        InvertedCopy,
        /// <summary>CRC of any width 1..32 (the digest length) over the exact data bits, Rocksoft model: poly, init, reflect in/out, final XOR.</summary>
        Crc,
        /// <summary>LFSR digest (rtl_433 lfsr_digest8/16 style) of any width: Polynomial = generator, InitialValue = key, ReflectIn = the reflected variant.</summary>
        Lfsr,
        /// <summary>Modular sum of WordBits-wide words (4, 8 or 16) into a digest-width total, optionally negated (two's complement).</summary>
        Sum,
        /// <summary>
        /// Any linear/affine checksum, as found by the checksum finder: digest = FinalXor XOR the LinearColumns entry of every set data bit.
        /// Covers CRCs, LFSR digests and XOR checks of unknown structure.
        /// </summary>
        LinearMap
    }

    /// <summary>
    /// Declarative definition for a single field within a decoded RF packet bitstring.
    /// Supports reversible linear scaling ((raw + PreOffset) * Scale + PostOffset), optional custom formulas,
    /// boolean labels, and enum lookup maps.
    /// </summary>
    public sealed record PacketFieldDefinition
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public int BitOffset { get; init; }
        public int BitLength { get; init; } = 8;
        public PacketFieldType FieldType { get; init; } = PacketFieldType.Hex;
        public string ColorHex { get; init; } = "#38bdf8";

        // When true the field is transmitted LSB-first (e.g. NEC IR bytes): the bit slice is reversed before interpretation
        public bool LsbFirst { get; init; } = false;

        // Reversible linear scaling: Value = (Raw + PreOffset) * Scale + PostOffset
        public double PreOffset { get; init; } = 0.0;
        public double Scale { get; init; } = 1.0;
        public double PostOffset { get; init; } = 0.0;
        public int DecimalPlaces { get; init; } = 1;
        public string Unit { get; init; } = string.Empty;
        public bool AppendFahrenheit { get; init; } = false;

        // Optional advanced formula override (e.g. "(x - 500) * 0.1")
        public string? CustomFormula { get; init; }

        // Boolean labels
        public string TrueLabel { get; init; } = "OK";
        public string FalseLabel { get; init; } = "LOW";

        // Enum lookup map (key: integer raw value as string for JSON compatibility, value: label)
        public Dictionary<string, string>? EnumMap { get; init; }
    }

    /// <summary>
    /// Declarative checksum / CRC rule for validating and synthesizing packet integrity digests.
    /// </summary>
    public sealed record PacketChecksumDefinition
    {
        public PacketChecksumAlgorithm Algorithm { get; init; } = PacketChecksumAlgorithm.None;
        public int DataStartBit { get; init; } = 0;
        public int DataBitLength { get; init; } = 24;
        public int ChecksumBitOffset { get; init; } = 24;
        public int ChecksumBitLength { get; init; } = 8;
        public uint Polynomial { get; init; } = 0x98;
        public uint InitialValue { get; init; } = 0xF1;
        public uint FinalXor { get; init; } = 0x00;

        /// <summary>Crc: each data byte is fed LSB-first. Lfsr: the reflected digest (bits processed last to first, key rolled left).</summary>
        public bool ReflectIn { get; init; }
        /// <summary>Crc: the register is bit-reversed before the final XOR.</summary>
        public bool ReflectOut { get; init; }
        /// <summary>The digest is sent low byte first (16/24/32-bit digests).</summary>
        public bool DigestLittleEndian { get; init; }
        /// <summary>Sum: width of each summed word (4 = nibbles, 8 = bytes, 16).</summary>
        public int WordBits { get; init; } = 8;
        /// <summary>Sum: the digest is the two's-complement negation of the total.</summary>
        public bool Negate { get; init; }
        /// <summary>LinearMap: digest contribution of each data bit, in data order.</summary>
        public List<uint>? LinearColumns { get; init; }
    }

    /// <summary>
    /// A named alternative field layout within one protocol signature. Several devices can share one physical
    /// protocol (same timings, same bit count, so the decoder matches the same signature) while packing different
    /// fields into the bits, e.g. a ceiling fan remote's 5-bit address + toggle + 6-bit button inside a generic
    /// 12-bit protocol. A capture picks a layout by name in its sidecar (<c>CaptureMetadata.FieldLayout</c>);
    /// captures without one use the signature's own <see cref="ProtocolSignature.Fields"/>.
    /// </summary>
    public sealed record PacketFieldLayout
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public PacketFieldDefinition[] Fields { get; init; } = Array.Empty<PacketFieldDefinition>();
        /// <summary>The layout's own checksum rule; null = no checksum.</summary>
        public PacketChecksumDefinition? Checksum { get; init; }
    }

    /// <summary>
    /// Evaluated field value produced by PacketDissectorEngine for dissector tree and bit-matrix display.
    /// </summary>
    public sealed class DissectedFieldValue
    {
        public PacketFieldDefinition Definition { get; init; } = new();
        public string Name => Definition.Name;
        public int StartBit => Definition.BitOffset;
        public int BitLength => Definition.BitLength;
        public int EndBit => Definition.BitOffset + Math.Max(1, Definition.BitLength) - 1;
        public string RawBitString { get; init; } = string.Empty;
        public ulong RawUnsignedValue { get; init; }
        public long RawSignedValue { get; init; }
        public string RawHex { get; init; } = string.Empty;
        public double NumericValue { get; init; }
        public string FormattedValue { get; init; } = string.Empty;
        public string EditableValue { get; init; } = string.Empty;
        public string BitMaskGraphic { get; init; } = string.Empty;
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public bool IsChecksumField { get; init; }
        public bool? IsChecksumValid { get; init; }
        public bool IsAutoGenerated { get; init; }
    }

    /// <summary>
    /// Complete dissection result for a single DecodedPacket.
    /// </summary>
    public sealed class DissectedPacketResult
    {
        public Guid PacketId { get; init; }
        public string ProtocolName { get; init; } = "Unknown";
        public int ProtocolVersion { get; init; } = 1;
        public bool HasCustomSchema { get; init; }
        public PhysicalFramingStyle FramingStyle { get; init; } = PhysicalFramingStyle.Pwm;
        public string PhysicalSummary { get; init; } = string.Empty;
        public string FramingSummary { get; init; } = string.Empty;
        public string PayloadSummary { get; init; } = string.Empty;
        public List<DissectedFieldValue> Fields { get; init; } = new();
        public bool HasChecksum { get; init; }
        public PacketChecksumAlgorithm ChecksumAlgorithm { get; init; } = PacketChecksumAlgorithm.None;
        public bool ChecksumValid { get; init; } = true;
        public string ExpectedChecksumHex { get; init; } = string.Empty;
        public string ActualChecksumHex { get; init; } = string.Empty;
    }

    public enum BitColumnBehavior
    {
        ConstantZero,
        ConstantOne,
        Changing,
        Incrementing,
        HighEntropyChecksum
    }

    public sealed record BitHunterColumnStat(
        int BitIndex,
        BitColumnBehavior Behavior,
        int ZeroCount,
        int OneCount,
        int TransitionCount,
        double Entropy,
        string SuggestedColorHex);

    public sealed record BitHunterCandidateRegion(
        int StartBit,
        int EndBit,
        int BitLength,
        string SuggestedName,
        PacketFieldType SuggestedType,
        BitColumnBehavior DominantBehavior,
        string Summary);

    public sealed class BitHunterAnalysisResult
    {
        public int PacketCount { get; init; }
        public int MaxBitLength { get; init; }
        public List<BitHunterColumnStat> Columns { get; init; } = new();
        public List<BitHunterCandidateRegion> SuggestedRegions { get; init; } = new();
    }

    public sealed record SymbolTimingDiff(
        int BitIndex,
        char TopBit,
        char BottomBit,
        bool BitMatches,
        double TopDurationUs,
        double BottomDurationUs,
        double DeltaUs,
        double TopStartMs,
        double BottomStartMs);

    public sealed class WaveformComparisonResult
    {
        public int ComparedBitCount { get; init; }
        public int MatchingBitCount { get; init; }
        public List<int> MismatchedBitIndices { get; init; } = new();
        public double BitMatchPercentage => ComparedBitCount > 0
            ? Math.Round(MatchingBitCount * 100.0 / ComparedBitCount, 1)
            : 0.0;
        public double SuggestedAlignOffsetMs { get; init; }
        public double MeanAbsTimingDeltaUs { get; init; }
        public double MaxAbsTimingDeltaUs { get; init; }
        public double RmsTimingDeltaUs { get; init; }
        public double TopSnrDb { get; init; }
        public double BottomSnrDb { get; init; }
        public List<SymbolTimingDiff> SymbolDiffs { get; init; } = new();
    }

    /// <summary>
    /// Cold-path immutable snapshot of a protocol signature and dissector schema for version history and rollback.
    /// </summary>
    public sealed class ProtocolVersionSnapshot
    {
        public string ProtocolSlug { get; init; } = string.Empty;
        public int Version { get; init; } = 1;
        public DateTime SavedAtUtc { get; init; } = DateTime.UtcNow;
        public string AuthorNote { get; init; } = "Initial version";
        public bool IsPinned { get; set; }
        public ProtocolSignature Signature { get; init; } = new();
    }

    /// <summary>
    /// Golden test vector used to verify that protocol edits in the GUI do not break decoding or field extraction.
    /// </summary>
    public sealed class GoldenTestVector
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public string Name { get; init; } = "Golden Sample";
        public string ExpectedHex { get; init; } = string.Empty;
        public string ExpectedBinary { get; init; } = string.Empty;
        public int[] AlternatingTimingsUs { get; init; } = Array.Empty<int>();
        public Dictionary<string, string> ExpectedFields { get; init; } = new();
    }

    public sealed class GoldenVectorValidationResult
    {
        public string VectorName { get; init; } = string.Empty;
        public bool Passed { get; init; }
        public string DecodedHex { get; init; } = string.Empty;
        public bool ChecksumValid { get; init; }
        public string Message { get; init; } = string.Empty;
    }
}
