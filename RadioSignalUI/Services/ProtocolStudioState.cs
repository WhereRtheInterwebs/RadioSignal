using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RadioSignal.Models;
using RadioSignal.Protocols;

namespace RadioSignalUI.Services;

/// <summary>
/// Scoped state container holding the in-progress draft for the Protocol & Dissector Studio.
/// Persists across tab switches, pane collapse/expansion, and docking changes without losing unsaved edits.
/// Includes full Undo/Redo stack history and live preview broadcast capabilities.
/// </summary>
public sealed class ProtocolStudioState
{
    public int ActiveSubTab { get; set; } = 0;
    public string SelectedProtocolKey { get; set; } = "AcuRite 606TX";
    public string? LastLoadedProtocol { get; private set; }
    public bool IsDirty { get; set; } = false;

    // Live Preview State (Broadcasts draft updates to Slicer B, Dissector & Bit Hunter)
    public bool IsPreviewActive { get; set; } = false;
    public event Action? OnPreviewToggled;
    public event Action? OnDraftUpdated;

    // Editable Physical Properties
    public string Name { get; set; } = "AcuRite 606TX";
    public int Version { get; set; } = 1;
    public string Category { get; set; } = "Weather Sensor";
    public PhysicalFramingStyle FramingStyle { get; set; } = PhysicalFramingStyle.Ppm;
    public double TeShortUs { get; set; } = 2000;
    public double TeLongUs { get; set; } = 4000;
    public double PpmMarkUs { get; set; } = 500;
    public double SyncMinUs { get; set; } = 8000;
    public double SyncMaxUs { get; set; } = 10500;
    public string ValidBitLengthsText { get; set; } = "32";
    public bool HasPilotPulseAfterSync { get; set; } = false;
    public bool LongHighIsOne { get; set; } = true;
    public bool RequireTrailerStopPulse { get; set; } = true;
    public double HeaderMarkUs { get; set; } = 4500;
    public double HeaderSpaceUs { get; set; } = 4500;
    public double RepeatHeaderSpaceUs { get; set; } = 2250;
    public double RepeatFramePeriodUs { get; set; } = 108_000;
    public bool MarkIsLow { get; set; } = false;
    public double IrCarrierKHz { get; set; } = 0;
    public double IrCarrierDutyPercent { get; set; } = 30;
    public double IrCarrierDipKHz { get; set; } = 85;
    public string IrPreamble { get; set; } = string.Empty;
    public string RepeatBurstBits { get; set; } = string.Empty;
    public string NrzSyncWord { get; set; } = string.Empty;
    public int NrzMinPreambleBits { get; set; } = 16;
    public double ToleranceRatio { get; set; } = 0.25;
    public string RtlFlexSpec { get; set; } = string.Empty;

    // Editable Dissector Fields
    public List<EditableFieldModel> Fields { get; set; } = new();

    // Editable Checksum
    public PacketChecksumAlgorithm ChecksumAlgorithm { get; set; } = PacketChecksumAlgorithm.None;
    public int ChecksumDataStartBit { get; set; } = 0;
    public int ChecksumDataBitLength { get; set; } = 24;
    // Legacy digest location: only used when no field resolves as the checksum digest (see ChecksumField).
    public int ChecksumBitOffset { get; set; } = 24;
    public int ChecksumBitLength { get; set; } = 8;

    /// <summary>
    /// The field that holds the transmitted digest: the first field typed Checksum / Digest, else a field whose bits
    /// exactly match the legacy digest location (older saved protocols). Null when none resolves.
    /// </summary>
    public EditableFieldModel? ChecksumField =>
        Fields.FirstOrDefault(f => f.FieldType == PacketFieldType.Checksum)
        ?? Fields.FirstOrDefault(f => f.BitOffset == ChecksumBitOffset && f.BitLength == ChecksumBitLength);

    /// <summary>Digest start bit: from the resolved field, else the legacy value.</summary>
    public int EffectiveChecksumBitOffset => ChecksumField?.BitOffset ?? ChecksumBitOffset;

    /// <summary>Digest bit length: from the resolved field, else the legacy value.</summary>
    public int EffectiveChecksumBitLength => ChecksumField?.BitLength ?? ChecksumBitLength;

    public string ChecksumPolyHex { get; set; } = "0x98";
    public string ChecksumInitHex { get; set; } = "0xF1";
    public string ChecksumXorHex { get; set; } = "0x00";
    public bool ChecksumReflectIn { get; set; }
    public bool ChecksumReflectOut { get; set; }
    public bool ChecksumLittleEndian { get; set; }
    public int ChecksumWordBits { get; set; } = 8;
    public bool ChecksumNegate { get; set; }
    // Linear-map checksum (from the checksum finder): digest contribution of each data bit
    public List<uint>? ChecksumLinearColumns { get; set; }

    // Golden Vectors & Version History
    public List<GoldenTestVector> GoldenVectors { get; set; } = new();
    public List<GoldenVectorValidationResult> ValidationResults { get; set; } = new();
    public List<ProtocolVersionSnapshot> History { get; set; } = new();

    // Save controls
    public string AuthorNote { get; set; } = string.Empty;
    public bool PinNewVersion { get; set; } = false;
    public string? StatusMessage { get; set; }
    public bool StatusIsError { get; set; }
    public bool HasFailedValidationWarning { get; set; }

    public event Action? OnStateChanged;

    // Undo / Redo Stacks
    private readonly Stack<ProtocolStudioSnapshot> _undoStack = new();
    private readonly Stack<ProtocolStudioSnapshot> _redoStack = new();
    private const int MaxUndoHistory = 50;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void NotifyChanged()
    {
        OnStateChanged?.Invoke();
    }

    public void NotifyDraftUpdated()
    {
        OnDraftUpdated?.Invoke();
    }

    public void TogglePreview(bool? enable = null)
    {
        IsPreviewActive = enable ?? !IsPreviewActive;
        OnPreviewToggled?.Invoke();
        NotifyChanged();
    }

    private DateTime _lastSnapshotTime = DateTime.MinValue;

    public void RecordSnapshot(bool debounce = false)
    {
        if (debounce && (DateTime.UtcNow - _lastSnapshotTime).TotalSeconds < 1.0 && _undoStack.Count > 0)
        {
            return;
        }

        var snap = CreateCurrentSnapshot();
        _undoStack.Push(snap);
        if (_undoStack.Count > MaxUndoHistory)
        {
            var list = _undoStack.ToList();
            list.RemoveAt(list.Count - 1);
            _undoStack.Clear();
            for (int i = list.Count - 1; i >= 0; i--)
            {
                _undoStack.Push(list[i]);
            }
        }
        _redoStack.Clear();
        _lastSnapshotTime = DateTime.UtcNow;
        NotifyChanged();
    }

    public void Undo()
    {
        if (_undoStack.Count == 0) return;
        var current = CreateCurrentSnapshot();
        _redoStack.Push(current);
        var prev = _undoStack.Pop();
        RestoreSnapshot(prev);
        IsDirty = _undoStack.Count > 0;
        NotifyChanged();
        NotifyDraftUpdated();
    }

    public void Redo()
    {
        if (_redoStack.Count == 0) return;
        var current = CreateCurrentSnapshot();
        _undoStack.Push(current);
        var next = _redoStack.Pop();
        RestoreSnapshot(next);
        IsDirty = true;
        NotifyChanged();
        NotifyDraftUpdated();
    }

    private ProtocolStudioSnapshot CreateCurrentSnapshot()
    {
        return new ProtocolStudioSnapshot
        {
            Name = Name,
            Version = Version,
            Category = Category,
            FramingStyle = FramingStyle,
            TeShortUs = TeShortUs,
            TeLongUs = TeLongUs,
            PpmMarkUs = PpmMarkUs,
            SyncMinUs = SyncMinUs,
            SyncMaxUs = SyncMaxUs,
            ValidBitLengthsText = ValidBitLengthsText,
            HasPilotPulseAfterSync = HasPilotPulseAfterSync,
            LongHighIsOne = LongHighIsOne,
            RequireTrailerStopPulse = RequireTrailerStopPulse,
            HeaderMarkUs = HeaderMarkUs,
            HeaderSpaceUs = HeaderSpaceUs,
            RepeatHeaderSpaceUs = RepeatHeaderSpaceUs,
            RepeatFramePeriodUs = RepeatFramePeriodUs,
            MarkIsLow = MarkIsLow,
            IrCarrierKHz = IrCarrierKHz,
            IrCarrierDutyPercent = IrCarrierDutyPercent,
            IrCarrierDipKHz = IrCarrierDipKHz,
            IrPreamble = IrPreamble,
            RepeatBurstBits = RepeatBurstBits,
            NrzSyncWord = NrzSyncWord,
            NrzMinPreambleBits = NrzMinPreambleBits,
            ToleranceRatio = ToleranceRatio,
            RtlFlexSpec = RtlFlexSpec,
            Fields = Fields.Select(f => new EditableFieldModel
            {
                Name = f.Name,
                Description = f.Description,
                BitOffset = f.BitOffset,
                BitLength = f.BitLength,
                FieldType = f.FieldType,
                ColorHex = f.ColorHex,
                LsbFirst = f.LsbFirst,
                PreOffset = f.PreOffset,
                Scale = f.Scale,
                PostOffset = f.PostOffset,
                DecimalPlaces = f.DecimalPlaces,
                Unit = f.Unit,
                AppendFahrenheit = f.AppendFahrenheit,
                CustomFormula = f.CustomFormula,
                TrueLabel = f.TrueLabel,
                FalseLabel = f.FalseLabel,
                EnumMapString = f.EnumMapString
            }).ToList(),
            ChecksumAlgorithm = ChecksumAlgorithm,
            ChecksumDataStartBit = ChecksumDataStartBit,
            ChecksumDataBitLength = ChecksumDataBitLength,
            ChecksumBitOffset = ChecksumBitOffset,
            ChecksumBitLength = ChecksumBitLength,
            ChecksumPolyHex = ChecksumPolyHex,
            ChecksumInitHex = ChecksumInitHex,
            ChecksumXorHex = ChecksumXorHex,
            ChecksumReflectIn = ChecksumReflectIn,
            ChecksumReflectOut = ChecksumReflectOut,
            ChecksumLittleEndian = ChecksumLittleEndian,
            ChecksumWordBits = ChecksumWordBits,
            ChecksumNegate = ChecksumNegate,
            ChecksumLinearColumns = ChecksumLinearColumns,
            ActiveSubTab = ActiveSubTab
        };
    }

    private void RestoreSnapshot(ProtocolStudioSnapshot snap)
    {
        Name = snap.Name;
        Version = snap.Version;
        Category = snap.Category;
        FramingStyle = snap.FramingStyle;
        TeShortUs = snap.TeShortUs;
        TeLongUs = snap.TeLongUs;
        PpmMarkUs = snap.PpmMarkUs;
        SyncMinUs = snap.SyncMinUs;
        SyncMaxUs = snap.SyncMaxUs;
        ValidBitLengthsText = snap.ValidBitLengthsText;
        HasPilotPulseAfterSync = snap.HasPilotPulseAfterSync;
        LongHighIsOne = snap.LongHighIsOne;
        RequireTrailerStopPulse = snap.RequireTrailerStopPulse;
        HeaderMarkUs = snap.HeaderMarkUs;
        HeaderSpaceUs = snap.HeaderSpaceUs;
        RepeatHeaderSpaceUs = snap.RepeatHeaderSpaceUs;
        RepeatFramePeriodUs = snap.RepeatFramePeriodUs;
        MarkIsLow = snap.MarkIsLow;
        IrCarrierKHz = snap.IrCarrierKHz;
        IrCarrierDutyPercent = snap.IrCarrierDutyPercent;
        IrCarrierDipKHz = snap.IrCarrierDipKHz;
        IrPreamble = snap.IrPreamble;
        RepeatBurstBits = snap.RepeatBurstBits;
        NrzSyncWord = snap.NrzSyncWord;
        NrzMinPreambleBits = snap.NrzMinPreambleBits;
        ToleranceRatio = snap.ToleranceRatio;
        RtlFlexSpec = snap.RtlFlexSpec;
        Fields = snap.Fields.Select(f => new EditableFieldModel
        {
            Name = f.Name,
            Description = f.Description,
            BitOffset = f.BitOffset,
            BitLength = f.BitLength,
            FieldType = f.FieldType,
            ColorHex = f.ColorHex,
            LsbFirst = f.LsbFirst,
            PreOffset = f.PreOffset,
            Scale = f.Scale,
            PostOffset = f.PostOffset,
            DecimalPlaces = f.DecimalPlaces,
            Unit = f.Unit,
            AppendFahrenheit = f.AppendFahrenheit,
            CustomFormula = f.CustomFormula,
            TrueLabel = f.TrueLabel,
            FalseLabel = f.FalseLabel,
            EnumMapString = f.EnumMapString
        }).ToList();
        ChecksumAlgorithm = snap.ChecksumAlgorithm;
        ChecksumDataStartBit = snap.ChecksumDataStartBit;
        ChecksumDataBitLength = snap.ChecksumDataBitLength;
        ChecksumBitOffset = snap.ChecksumBitOffset;
        ChecksumBitLength = snap.ChecksumBitLength;
        ChecksumPolyHex = snap.ChecksumPolyHex;
        ChecksumInitHex = snap.ChecksumInitHex;
        ChecksumXorHex = snap.ChecksumXorHex;
        ChecksumReflectIn = snap.ChecksumReflectIn;
        ChecksumReflectOut = snap.ChecksumReflectOut;
        ChecksumLittleEndian = snap.ChecksumLittleEndian;
        ChecksumWordBits = snap.ChecksumWordBits;
        ChecksumNegate = snap.ChecksumNegate;
        ChecksumLinearColumns = snap.ChecksumLinearColumns;
        ActiveSubTab = snap.ActiveSubTab;
    }

    public sealed record ProtocolStudioSnapshot
    {
        public string Name { get; init; } = string.Empty;
        public int Version { get; init; } = 1;
        public string Category { get; init; } = string.Empty;
        public PhysicalFramingStyle FramingStyle { get; init; }
        public double TeShortUs { get; init; }
        public double TeLongUs { get; init; }
        public double PpmMarkUs { get; init; }
        public double SyncMinUs { get; init; }
        public double SyncMaxUs { get; init; }
        public string ValidBitLengthsText { get; init; } = string.Empty;
        public bool HasPilotPulseAfterSync { get; init; }
        public bool LongHighIsOne { get; init; }
        public bool RequireTrailerStopPulse { get; init; }
        public double HeaderMarkUs { get; init; }
        public double HeaderSpaceUs { get; init; }
        public double RepeatHeaderSpaceUs { get; init; }
        public double RepeatFramePeriodUs { get; init; }
        public bool MarkIsLow { get; init; }
        public double IrCarrierKHz { get; init; }
        public double IrCarrierDutyPercent { get; init; }
        public double IrCarrierDipKHz { get; init; }
        public string IrPreamble { get; init; } = string.Empty;
        public string RepeatBurstBits { get; init; } = string.Empty;
        public string NrzSyncWord { get; init; } = string.Empty;
        public int NrzMinPreambleBits { get; init; } = 16;
        public double ToleranceRatio { get; init; }
        public string RtlFlexSpec { get; init; } = string.Empty;
        public List<EditableFieldModel> Fields { get; init; } = new();
        public PacketChecksumAlgorithm ChecksumAlgorithm { get; init; }
        public int ChecksumDataStartBit { get; init; }
        public int ChecksumDataBitLength { get; init; }
        public int ChecksumBitOffset { get; init; }
        public int ChecksumBitLength { get; init; }
        public string ChecksumPolyHex { get; init; } = string.Empty;
        public string ChecksumInitHex { get; init; } = string.Empty;
        public string ChecksumXorHex { get; init; } = string.Empty;
        public bool ChecksumReflectIn { get; init; }
        public bool ChecksumReflectOut { get; init; }
        public bool ChecksumLittleEndian { get; init; }
        public int ChecksumWordBits { get; init; } = 8;
        public bool ChecksumNegate { get; init; }
        public List<uint>? ChecksumLinearColumns { get; init; }
        public int ActiveSubTab { get; init; }
    }

    public sealed class EditableFieldModel
    {
        public string Name { get; set; } = "Field";
        public string Description { get; set; } = string.Empty;
        public int BitOffset { get; set; }
        public int BitLength { get; set; } = 8;
        public PacketFieldType FieldType { get; set; } = PacketFieldType.Hex;
        public string ColorHex { get; set; } = "#38bdf8";
        public bool LsbFirst { get; set; }
        public double PreOffset { get; set; }
        public double Scale { get; set; } = 1.0;
        public double PostOffset { get; set; }
        public int DecimalPlaces { get; set; } = 1;
        public string Unit { get; set; } = string.Empty;
        public bool AppendFahrenheit { get; set; }
        public string? CustomFormula { get; set; }
        public string TrueLabel { get; set; } = "OK";
        public string FalseLabel { get; set; } = "LOW";
        public string EnumMapString { get; set; } = string.Empty;
    }

    public IEnumerable<IGrouping<string, ProtocolSignature>> GetGroupedProtocols(ProtocolRepository repo)
    {
        return repo.GetActiveProtocols()
            .OrderBy(p => string.IsNullOrWhiteSpace(p.Category) ? "General" : p.Category)
            .ThenBy(p => p.Name)
            .GroupBy(p => string.IsNullOrWhiteSpace(p.Category) ? "General" : p.Category);
    }

    public void EnsureInitialized(ProtocolRepository repo, string? preferredProtocol = null, DecodedPacket? activePacket = null)
    {
        if (LastLoadedProtocol == null)
        {
            if (!string.IsNullOrWhiteSpace(preferredProtocol) && !preferredProtocol.Equals("__new__", StringComparison.OrdinalIgnoreCase))
            {
                var sig = repo.GetLatestSignature(preferredProtocol)
                          ?? ProtocolDecoderEngine.FindSignature(preferredProtocol);
                if (sig != null)
                {
                    LoadProtocolIntoForm(sig.Name, repo);
                    return;
                }
            }

            if (activePacket != null)
            {
                SyncWithDissector(activePacket, repo, force: true);
            }
            else
            {
                CreateNewProtocol();
            }
        }
    }

    /// <summary>
    /// Evaluates whether two protocol identifiers represent the same underlying protocol family,
    /// accounting for naming variations, parenthesized suffixes (e.g. "(PT2262)", "(12b) [OOK]"),
    /// prefix/suffix abbreviations (e.g. "FSK_Manchester" vs "2-FSK Manchester"), and punctuation.
    /// </summary>
    public static bool AreProtocolsMatching(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        string normA = NormalizeProtocolName(a);
        string normB = NormalizeProtocolName(b);
        if (normA.Length > 0 && normB.Length > 0)
        {
            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
                return true;

            // Handle prefixes like "Acurite606" and "Acurite606tx", or "Princeton" and "PrincetonPT2262"
            if (normA.StartsWith(normB, StringComparison.OrdinalIgnoreCase) ||
                normB.StartsWith(normA, StringComparison.OrdinalIgnoreCase))
                return true;

            // Handle "2fskmanchester" and "fskmanchester", or "2fskcame" and "fskcame"
            if (normA.EndsWith(normB, StringComparison.OrdinalIgnoreCase) ||
                normB.EndsWith(normA, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Substring check for decorated names (e.g. "Princeton" in "Princeton (PT2262)")
        string cleanA = ExtractCoreProtocolName(a);
        string cleanB = ExtractCoreProtocolName(b);
        if (cleanA.Length >= 4 && cleanB.Length >= 4)
        {
            if (cleanA.Contains(cleanB, StringComparison.OrdinalIgnoreCase) ||
                cleanB.Contains(cleanA, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static string ExtractCoreProtocolName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        string trimmed = s.Trim();

        // If wrapped in Unmatched(...) or Raw Capture(...), extract inner payload label
        string[] wrapperPrefixes = { "Unmatched (", "Raw Capture (", "Raw (", "Synthesized: " };
        foreach (var prefix in wrapperPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(")"))
            {
                trimmed = trimmed.Substring(prefix.Length, trimmed.Length - prefix.Length - 1).Trim();
                break;
            }
        }

        // If has trailing parenthetical/bracketed specifier (e.g. "Princeton (PT2262)"), strip it
        int p = trimmed.IndexOf('(');
        if (p > 0) trimmed = trimmed.Substring(0, p);
        p = trimmed.IndexOf('[');
        if (p > 0) trimmed = trimmed.Substring(0, p);

        return trimmed.Trim();
    }

    public static string StripDecorations(string? s) => ExtractCoreProtocolName(s);

    public static string NormalizeProtocolName(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        string clean = ExtractCoreProtocolName(s);
        var sb = new System.Text.StringBuilder();
        foreach (char c in clean)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Synchronizes the selected protocol in Protocol Studio to match the active packet in the dissector.
    /// If the packet is null or its protocol is unknown/unmatched, "+ Create New Protocol..." is selected
    /// and seeded with measured timings, ready to enter data.
    /// If the user has unsaved edits (IsDirty == true) and force is false, the existing edits are preserved.
    /// </summary>
    public void SyncWithDissector(DecodedPacket? activePacket, ProtocolRepository repo, bool force = false)
    {
        if (IsDirty && !force)
            return;

        if (activePacket == null)
        {
            CreateNewProtocol();
            return;
        }

        string? protoName = activePacket.ProtocolName;
        if (string.IsNullOrWhiteSpace(protoName) ||
            protoName.StartsWith("Unmatched", StringComparison.OrdinalIgnoreCase) ||
            protoName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            CreateNewProtocol(activePacket);
            return;
        }

        var sig = repo.GetLatestSignature(protoName)
                  ?? ProtocolDecoderEngine.FindSignature(protoName);
        if (sig != null)
        {
            LoadProtocolIntoForm(sig.Name, repo, force);
        }
        else
        {
            CreateNewProtocol(activePacket);
        }
    }

    public void LoadProtocolIntoForm(string protocolName, ProtocolRepository repo, bool force = false)
    {
        if (!force && string.Equals(LastLoadedProtocol, protocolName, StringComparison.OrdinalIgnoreCase) && Fields.Count > 0)
        {
            return;
        }

        var sig = repo.GetLatestSignature(protocolName)
                  ?? ProtocolDecoderEngine.FindSignature(protocolName)
                  ?? repo.GetActiveProtocols().FirstOrDefault();

        if (sig == null) return;

        _undoStack.Clear();
        _redoStack.Clear();

        LastLoadedProtocol = sig.Name;
        SelectedProtocolKey = sig.Name;
        Name = sig.Name;
        Version = Math.Max(1, sig.Version);
        Category = sig.Category;
        FramingStyle = sig.FramingStyle;
        TeShortUs = sig.TeShortUs;
        TeLongUs = sig.TeLongUs;
        PpmMarkUs = sig.PpmMarkUs;
        SyncMinUs = sig.SyncMinUs;
        SyncMaxUs = sig.SyncMaxUs;
        ValidBitLengthsText = sig.ValidBitLengths != null && sig.ValidBitLengths.Length > 0
            ? string.Join(", ", sig.ValidBitLengths)
            : "32";
        HasPilotPulseAfterSync = sig.HasPilotPulseAfterSync;
        LongHighIsOne = sig.LongHighIsOne;
        RequireTrailerStopPulse = sig.RequireTrailerStopPulse;
        HeaderMarkUs = sig.HeaderMarkUs;
        HeaderSpaceUs = sig.HeaderSpaceUs;
        RepeatHeaderSpaceUs = sig.RepeatHeaderSpaceUs;
        RepeatFramePeriodUs = sig.RepeatFramePeriodUs;
        MarkIsLow = sig.MarkIsLow;
        IrCarrierKHz = sig.IrCarrierKHz;
        IrCarrierDutyPercent = sig.IrCarrierDutyPercent;
        IrCarrierDipKHz = sig.IrCarrierDipKHz;
        IrPreamble = sig.IrPreamble ?? string.Empty;
        RepeatBurstBits = sig.RepeatBurstBits ?? string.Empty;
        NrzSyncWord = sig.NrzSyncWord ?? string.Empty;
        NrzMinPreambleBits = sig.FramingStyle == PhysicalFramingStyle.Manchester
            ? Math.Max(0, sig.NrzMinPreambleBits)
            : (sig.NrzMinPreambleBits > 0 ? sig.NrzMinPreambleBits : 16);
        ToleranceRatio = sig.ToleranceRatio;

        Fields = (sig.Fields ?? Array.Empty<PacketFieldDefinition>()).Select(f => new EditableFieldModel
        {
            Name = f.Name,
            Description = f.Description,
            BitOffset = f.BitOffset,
            BitLength = f.BitLength,
            FieldType = f.FieldType,
            ColorHex = f.ColorHex,
            LsbFirst = f.LsbFirst,
            PreOffset = f.PreOffset,
            Scale = f.Scale,
            PostOffset = f.PostOffset,
            DecimalPlaces = f.DecimalPlaces,
            Unit = f.Unit,
            AppendFahrenheit = f.AppendFahrenheit,
            CustomFormula = f.CustomFormula,
            TrueLabel = f.TrueLabel,
            FalseLabel = f.FalseLabel,
            EnumMapString = f.EnumMap != null
                ? string.Join(", ", f.EnumMap.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty
        }).ToList();

        if (sig.Checksum != null)
        {
            ChecksumAlgorithm = sig.Checksum.Algorithm;
            ChecksumDataStartBit = sig.Checksum.DataStartBit;
            ChecksumDataBitLength = sig.Checksum.DataBitLength;
            ChecksumBitOffset = sig.Checksum.ChecksumBitOffset;
            ChecksumBitLength = sig.Checksum.ChecksumBitLength;
            LoadChecksumParameters(sig.Checksum);
        }
        else
        {
            ChecksumAlgorithm = PacketChecksumAlgorithm.None;
        }

        GoldenVectors = repo.GetGoldenTestVectors(sig.Name).ToList();
        ValidationResults.Clear();
        History = repo.GetVersionHistory(sig.Name).ToList();
        StatusMessage = null;
        HasFailedValidationWarning = false;
        IsDirty = false;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    public void CreateNewProtocol(DecodedPacket? seedPacket = null)
    {
        _undoStack.Clear();
        _redoStack.Clear();

        LastLoadedProtocol = "__new__";
        SelectedProtocolKey = "__new__";
        Name = "Custom Sensor";
        Version = 1;
        Category = "Custom";
        FramingStyle = (seedPacket?.IsFrequencyModulated ?? false) ? PhysicalFramingStyle.FskNrz : PhysicalFramingStyle.Pwm;
        TeShortUs = seedPacket?.MeasuredTeShortUs > 0 ? seedPacket.MeasuredTeShortUs : 400;
        TeLongUs = seedPacket?.MeasuredTeLongUs > 0 ? seedPacket.MeasuredTeLongUs : 1200;
        PpmMarkUs = 500;
        HeaderMarkUs = 4500;
        HeaderSpaceUs = 4500;
        RepeatHeaderSpaceUs = 2250;
        RepeatFramePeriodUs = 108_000;
        MarkIsLow = false;
        IrCarrierKHz = 0;
        IrCarrierDutyPercent = 30;
        IrCarrierDipKHz = 85;
        IrPreamble = string.Empty;
        RepeatBurstBits = string.Empty;
        NrzSyncWord = string.Empty;
        NrzMinPreambleBits = 16;
        SyncMinUs = seedPacket?.MeasuredSyncUs > 0 ? Math.Round(seedPacket.MeasuredSyncUs * 0.8) : 4000;
        SyncMaxUs = seedPacket?.MeasuredSyncUs > 0 ? Math.Round(seedPacket.MeasuredSyncUs * 1.2) : 15000;
        ValidBitLengthsText = seedPacket?.BitCount > 0 ? seedPacket.BitCount.ToString() : "24, 32";
        Fields.Clear();
        ChecksumAlgorithm = PacketChecksumAlgorithm.None;
        GoldenVectors.Clear();
        ValidationResults.Clear();
        History.Clear();
        StatusMessage = null;
        HasFailedValidationWarning = false;
        IsDirty = false;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    public void AddCandidateRegion(string? protocolName, BitHunterCandidateRegion region, ProtocolRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(protocolName) && !string.Equals(LastLoadedProtocol, protocolName, StringComparison.OrdinalIgnoreCase))
        {
            LoadProtocolIntoForm(protocolName, repo);
        }

        RecordSnapshot();

        int nextOffset = region.StartBit;
        Fields.Add(new EditableFieldModel
        {
            Name = region.SuggestedName,
            BitOffset = nextOffset,
            BitLength = region.BitLength,
            FieldType = region.SuggestedType,
            ColorHex = region.DominantBehavior == BitColumnBehavior.HighEntropyChecksum ? "#f43f5e" : "#38bdf8"
        });

        ActiveSubTab = 1;
        StatusMessage = $"Added candidate field '{region.SuggestedName}' (bits {region.StartBit}..{region.EndBit}) from Bit Hunter.";
        StatusIsError = false;
        IsDirty = true;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    public void AddNewField()
    {
        RecordSnapshot();
        int nextOffset = Fields.Count > 0 ? Fields.Max(f => f.BitOffset + f.BitLength) : 0;
        string[] palette = { "#38bdf8", "#a855f7", "#4ade80", "#facc15", "#fb923c", "#f43f5e" };
        Fields.Add(new EditableFieldModel
        {
            Name = $"Field {Fields.Count + 1}",
            BitOffset = nextOffset,
            BitLength = 8,
            FieldType = PacketFieldType.UnsignedInt,
            ColorHex = palette[Fields.Count % palette.Length]
        });
        IsDirty = true;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    /// <summary>Moves the field at <paramref name="from"/> so it ends up at index <paramref name="to"/>.</summary>
    public void MoveFieldTo(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= Fields.Count || to >= Fields.Count) return;
        RecordSnapshot();
        var item = Fields[from];
        Fields.RemoveAt(from);
        Fields.Insert(to, item);
        IsDirty = true;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    public void MoveField(int index, int delta)
    {
        int target = index + delta;
        if (target < 0 || target >= Fields.Count) return;
        RecordSnapshot();
        (Fields[index], Fields[target]) = (Fields[target], Fields[index]);
        IsDirty = true;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }

    public void RemoveField(int index)
    {
        if (index >= 0 && index < Fields.Count)
        {
            RecordSnapshot();
            Fields.RemoveAt(index);
            IsDirty = true;
            NotifyChanged();
            if (IsPreviewActive)
            {
                NotifyDraftUpdated();
            }
        }
    }

    public int[] ParseValidBitLengths()
    {
        if (string.IsNullOrWhiteSpace(ValidBitLengthsText))
            return new[] { 32 };

        var parts = ValidBitLengthsText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<int>();
        foreach (var p in parts)
        {
            if (int.TryParse(p.Trim(), out int v) && v > 0 && v <= 512)
                list.Add(v);
        }
        return list.Count > 0 ? list.Distinct().OrderBy(x => x).ToArray() : new[] { 32 };
    }

    public int GetTargetBitCount()
    {
        var lengths = ParseValidBitLengths();
        int maxLen = lengths.Length > 0 ? lengths.Max() : 32;
        if (Fields.Count > 0)
            maxLen = Math.Max(maxLen, Fields.Max(f => f.BitOffset + f.BitLength));
        return Math.Clamp(maxLen, 8, 512);
    }

    public ProtocolSignature BuildCandidateSignature()
    {
        var fieldDefs = Fields.Select(f =>
        {
            Dictionary<string, string>? enumDict = null;
            if (f.FieldType == PacketFieldType.Enum && !string.IsNullOrWhiteSpace(f.EnumMapString))
            {
                enumDict = new Dictionary<string, string>();
                foreach (var pair in f.EnumMapString.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2)
                        enumDict[kv[0].Trim()] = kv[1].Trim();
                }
            }

            return new PacketFieldDefinition
            {
                Name = string.IsNullOrWhiteSpace(f.Name) ? "Field" : f.Name.Trim(),
                Description = f.Description,
                BitOffset = Math.Max(0, f.BitOffset),
                BitLength = Math.Clamp(f.BitLength, 1, 64),
                FieldType = f.FieldType,
                ColorHex = f.ColorHex,
                LsbFirst = f.LsbFirst,
                PreOffset = f.PreOffset,
                Scale = f.Scale == 0 ? 1.0 : f.Scale,
                PostOffset = f.PostOffset,
                DecimalPlaces = Math.Clamp(f.DecimalPlaces, 0, 6),
                Unit = f.Unit ?? string.Empty,
                AppendFahrenheit = f.AppendFahrenheit,
                CustomFormula = string.IsNullOrWhiteSpace(f.CustomFormula) ? null : f.CustomFormula.Trim(),
                TrueLabel = string.IsNullOrWhiteSpace(f.TrueLabel) ? "OK" : f.TrueLabel,
                FalseLabel = string.IsNullOrWhiteSpace(f.FalseLabel) ? "LOW" : f.FalseLabel,
                EnumMap = enumDict
            };
        }).ToArray();

        PacketChecksumDefinition? checksumDef = null;
        if (ChecksumAlgorithm != PacketChecksumAlgorithm.None)
        {
            checksumDef = new PacketChecksumDefinition
            {
                Algorithm = ChecksumAlgorithm,
                DataStartBit = Math.Max(0, ChecksumDataStartBit),
                DataBitLength = Math.Max(1, ChecksumDataBitLength),
                ChecksumBitOffset = Math.Max(0, EffectiveChecksumBitOffset),
                ChecksumBitLength = Math.Clamp(EffectiveChecksumBitLength, 1, ChecksumEngine.MaxWidth),
                Polynomial = ParseHex(ChecksumPolyHex, 0x98),
                InitialValue = ParseHex(ChecksumInitHex, 0xF1),
                FinalXor = ParseHex(ChecksumXorHex, 0x00),
                ReflectIn = ChecksumReflectIn,
                ReflectOut = ChecksumReflectOut,
                DigestLittleEndian = ChecksumLittleEndian,
                WordBits = ChecksumWordBits is 4 or 8 or 16 ? ChecksumWordBits : 8,
                Negate = ChecksumNegate,
                LinearColumns = ChecksumAlgorithm == PacketChecksumAlgorithm.LinearMap ? ChecksumLinearColumns : null
            };
        }

        return new ProtocolSignature
        {
            Name = string.IsNullOrWhiteSpace(Name) ? "Unnamed Protocol" : Name.Trim(),
            Version = Version,
            Category = string.IsNullOrWhiteSpace(Category) ? "Custom" : Category.Trim(),
            FramingStyle = FramingStyle,
            TeShortUs = Math.Max(10, TeShortUs),
            TeLongUs = Math.Max(10, TeLongUs),
            PpmMarkUs = Math.Max(10, PpmMarkUs),
            SyncMinUs = Math.Max(50, SyncMinUs),
            SyncMaxUs = Math.Max(SyncMinUs + 100, SyncMaxUs),
            ValidBitLengths = ParseValidBitLengths(),
            HasPilotPulseAfterSync = HasPilotPulseAfterSync,
            LongHighIsOne = LongHighIsOne,
            RequireTrailerStopPulse = RequireTrailerStopPulse,
            HeaderMarkUs = Math.Max(100, HeaderMarkUs),
            HeaderSpaceUs = Math.Max(100, HeaderSpaceUs),
            RepeatHeaderSpaceUs = Math.Max(0, RepeatHeaderSpaceUs),
            RepeatFramePeriodUs = Math.Max(0, RepeatFramePeriodUs),
            MarkIsLow = MarkIsLow,
            IrCarrierKHz = Math.Max(0, IrCarrierKHz),
            IrCarrierDutyPercent = Math.Clamp(IrCarrierDutyPercent, 5, 95),
            IrCarrierDipKHz = Math.Max(0, IrCarrierDipKHz),
            IrPreamble = (IrPreamble ?? string.Empty).Trim(),
            RepeatBurstBits = new string((RepeatBurstBits ?? string.Empty).Where(c => c is '0' or '1').ToArray()),
            NrzSyncWord = (NrzSyncWord ?? string.Empty).Trim(),
            NrzMinPreambleBits = Math.Clamp(NrzMinPreambleBits, FramingStyle == PhysicalFramingStyle.Manchester ? 0 : 4, 1024),
            ToleranceRatio = Math.Clamp(ToleranceRatio, 0.05, 0.65),
            Fields = fieldDefs,
            Checksum = checksumDef
        };
    }

    public void AddCurrentPacketAsGoldenVector(DecodedPacket? currentPacket, ProtocolRepository repo)
    {
        if (currentPacket == null) return;
        var candidate = BuildCandidateSignature();
        var dissected = PacketDissectorEngine.Dissect(currentPacket, candidate);

        var expectedFields = new Dictionary<string, string>();
        foreach (var f in dissected.Fields.Where(x => !x.IsChecksumField && !x.IsAutoGenerated))
        {
            expectedFields[f.Name] = f.EditableValue;
        }

        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(candidate, currentPacket.Binary, repeats: 2);
        GoldenVectors.Add(new GoldenTestVector
        {
            Name = $"{candidate.Name} Sample ({currentPacket.Hex})",
            ExpectedHex = currentPacket.Hex,
            ExpectedBinary = currentPacket.Binary,
            AlternatingTimingsUs = timings,
            ExpectedFields = expectedFields
        });

        repo.SaveGoldenTestVectors(candidate.Name, GoldenVectors);
        StatusMessage = $"Saved packet {currentPacket.Hex} as a Golden Test Vector for '{candidate.Name}'.";
        StatusIsError = false;
        NotifyChanged();
    }

    public void RemoveGoldenVector(int index, ProtocolRepository repo)
    {
        if (index >= 0 && index < GoldenVectors.Count)
        {
            GoldenVectors.RemoveAt(index);
            repo.SaveGoldenTestVectors(Name, GoldenVectors);
            NotifyChanged();
        }
    }

    public bool RunGoldenValidation(ProtocolRepository repo)
    {
        var candidate = BuildCandidateSignature();
        if (GoldenVectors.Count == 0)
        {
            StatusMessage = "Validation passed (no Golden Test Vectors registered yet).";
            StatusIsError = false;
            NotifyChanged();
            return true;
        }

        ValidationResults = repo.ValidateCandidate(candidate, GoldenVectors).ToList();
        int passed = ValidationResults.Count(r => r.Passed);
        bool allPass = passed == ValidationResults.Count;

        StatusMessage = allPass
            ? $"All {passed}/{ValidationResults.Count} Golden Test Vector(s) PASSED ✓"
            : $"Validation failed on {ValidationResults.Count - passed} of {ValidationResults.Count} Golden Test Vector(s). Review Tab 3 before saving.";
        StatusIsError = !allPass;
        NotifyChanged();
        return allPass;
    }

    public ProtocolSignature? SaveProtocol(ProtocolRepository repo, bool forceIgnoreFailures)
    {
        var candidate = BuildCandidateSignature();
        if (GoldenVectors.Count > 0 && !forceIgnoreFailures)
        {
            bool allPassed = RunGoldenValidation(repo);
            if (!allPassed)
            {
                HasFailedValidationWarning = true;
                ActiveSubTab = 2; // Jump to Golden Vectors tab so user sees why
                NotifyChanged();
                return null;
            }
        }

        HasFailedValidationWarning = false;
        repo.SaveGoldenTestVectors(candidate.Name, GoldenVectors);

        string note = string.IsNullOrWhiteSpace(AuthorNote)
            ? $"Updated {candidate.Name} ({candidate.Fields?.Length ?? 0} fields)"
            : AuthorNote;

        var snap = repo.SaveProtocolVersion(candidate, note, PinNewVersion);
        Version = snap.Version;
        AuthorNote = string.Empty;
        History = repo.GetVersionHistory(candidate.Name).ToList();

        StatusMessage = $"Saved '{candidate.Name}' v{snap.Version} to hot protocols.json & archived snapshot in History.";
        StatusIsError = false;
        IsDirty = false;
        _undoStack.Clear();
        _redoStack.Clear();
        NotifyChanged();

        return snap.Signature;
    }

    public void TogglePinVersion(ProtocolVersionSnapshot snap, ProtocolRepository repo)
    {
        bool newPin = !snap.IsPinned;
        if (repo.SetVersionPinned(Name, snap.Version, newPin))
        {
            snap.IsPinned = newPin;
            NotifyChanged();
        }
    }

    public ProtocolSignature? RollbackTo(int version, ProtocolRepository repo)
    {
        var rolled = repo.RollbackToVersion(Name, version);
        if (rolled != null)
        {
            LoadProtocolIntoForm(rolled.Signature.Name, repo, force: true);
            ActiveSubTab = 3;
            StatusMessage = $"Rolled back '{Name}' to v{version} (saved as new active v{rolled.Version}).";
            StatusIsError = false;
            IsDirty = false;
            _undoStack.Clear();
            _redoStack.Clear();
            NotifyChanged();
            return rolled.Signature;
        }
        return null;
    }

    public void ImportRtl433Spec()
    {
        try
        {
            RecordSnapshot();
            var parsed = ProtocolSignature.FromRtl433Flex(RtlFlexSpec);
            Name = parsed.Name;
            FramingStyle = parsed.FramingStyle;
            TeShortUs = parsed.TeShortUs;
            TeLongUs = parsed.TeLongUs;
            SyncMinUs = parsed.SyncMinUs;
            SyncMaxUs = parsed.SyncMaxUs;
            ToleranceRatio = parsed.ToleranceRatio;
            ValidBitLengthsText = string.Join(", ", parsed.ValidBitLengths);
            NrzSyncWord = parsed.NrzSyncWord;
            NrzMinPreambleBits = parsed.NrzMinPreambleBits;
            StatusMessage = $"Imported rtl_433 flex spec '{parsed.Name}' ({parsed.FramingStyle}).";
            StatusIsError = false;
            IsDirty = true;
            NotifyChanged();
            if (IsPreviewActive)
            {
                NotifyDraftUpdated();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to parse rtl_433 spec: {ex.Message}";
            StatusIsError = true;
            NotifyChanged();
        }
    }

    private static uint ParseHex(string? text, uint fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        string clean = text.Trim();
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean[2..];
        return uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint b) ? b : fallback;
    }

    private void LoadChecksumParameters(PacketChecksumDefinition c)
    {
        int hex = Math.Max(2, (Math.Clamp(c.ChecksumBitLength, 1, ChecksumEngine.MaxWidth) + 3) / 4);
        ChecksumPolyHex = "0x" + c.Polynomial.ToString("X" + hex);
        ChecksumInitHex = "0x" + c.InitialValue.ToString("X" + hex);
        ChecksumXorHex = "0x" + c.FinalXor.ToString("X" + hex);
        ChecksumReflectIn = c.ReflectIn;
        ChecksumReflectOut = c.ReflectOut;
        ChecksumLittleEndian = c.DigestLittleEndian;
        ChecksumWordBits = c.WordBits;
        ChecksumNegate = c.Negate;
        ChecksumLinearColumns = c.LinearColumns?.ToList();
    }

    /// <summary>
    /// Applies a checksum found by the checksum finder: algorithm, data range and parameters, and points the Checksum / Digest
    /// field at the digest bits (moving the existing digest field, or adding one). Undoable.
    /// </summary>
    public void ApplyChecksumDefinition(string? protocolName, PacketChecksumDefinition c, string label, ProtocolRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(protocolName) && !string.Equals(LastLoadedProtocol, protocolName, StringComparison.OrdinalIgnoreCase))
        {
            LoadProtocolIntoForm(protocolName, repo);
        }

        RecordSnapshot();
        ChecksumAlgorithm = c.Algorithm;
        ChecksumDataStartBit = c.DataStartBit;
        ChecksumDataBitLength = c.DataBitLength;
        ChecksumBitOffset = c.ChecksumBitOffset;
        ChecksumBitLength = c.ChecksumBitLength;
        LoadChecksumParameters(c);

        var digest = Fields.FirstOrDefault(f => f.FieldType == PacketFieldType.Checksum);
        if (digest == null)
        {
            digest = new EditableFieldModel { Name = "Checksum", FieldType = PacketFieldType.Checksum, ColorHex = "#f43f5e" };
            Fields.Add(digest);
        }
        digest.BitOffset = c.ChecksumBitOffset;
        digest.BitLength = c.ChecksumBitLength;
        Fields = Fields.OrderBy(f => f.BitOffset).ToList();

        ActiveSubTab = 1;
        StatusMessage = $"Applied checksum {label} from Bit Hunter (digest bits {c.ChecksumBitOffset}..{c.ChecksumBitOffset + c.ChecksumBitLength - 1}).";
        StatusIsError = false;
        IsDirty = true;
        NotifyChanged();
        if (IsPreviewActive)
        {
            NotifyDraftUpdated();
        }
    }
}
