using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>
/// Where the slice loaded into a slicer sits inside a raw capture that is longer than one window.
/// <paramref name="BurstIndex"/> is the burst in <paramref name="Bursts"/> shown in the window, or -1 when none is.
/// </summary>
public sealed record CaptureWindowInfo(
    string FilePath,
    double StartMs,
    double DurationMs,
    double TotalDurationMs,
    IReadOnlyList<CaptureTimelineMarker> Bursts,
    int BurstIndex);

/// <summary>
/// Per-tab isolated state and DSP controller for the Packet Analyzer page.
/// Maintains independent DsoFrameProcessor and DsoSettings instances for Slicer A (Primary)
/// and Slicer B (Comparison / Synthesized), a Signal Library of captures &amp; protocols,
/// and an ordered Bit Hunter packet list.
/// </summary>
public class PacketAnalyzerService
{
    private readonly PacketHistoryManager _packetHistory;
    private readonly ProtocolRepository _protocolRepository;

    private readonly DsoFrameProcessor _topProcessor = new();
    private readonly DsoFrameProcessor _bottomProcessor = new();

    private byte[] _topRawBuffer = Array.Empty<byte>();
    private byte[] _bottomRawBuffer = Array.Empty<byte>();

    public event Action? OnStateChanged;

    public DsoSettings TopSettings { get; private set; } = new()
    {
        CenterFrequencyMHz = 433.92,
        SampleRateMHz = 8.0,
        DecimationFactor = 16,
        ZoomWindowMs = 150.0,
        ChartPointCount = 900,
        CaptureDecodedPacketRawWindow = true
    };

    public DsoSettings BottomSettings { get; private set; } = new()
    {
        CenterFrequencyMHz = 433.92,
        SampleRateMHz = 8.0,
        DecimationFactor = 16,
        ZoomWindowMs = 150.0,
        ChartPointCount = 900,
        CaptureDecodedPacketRawWindow = false
    };

    public DsoFrameResult? TopFrame { get; private set; }
    public DsoFrameResult? BottomFrame { get; private set; }

    public DecodedPacket? ActiveTopPacket { get; private set; }
    public DecodedPacket? ActiveBottomPacket { get; private set; }

    /// <summary>
    /// Set when Slicer A shows one window of a long raw capture; drives the burst navigation in its header.
    /// </summary>
    public CaptureWindowInfo? TopCaptureWindow { get; private set; }

    public DissectedPacketResult? ActiveDissection { get; private set; }
    public DissectedPacketResult? ActiveDraftDissection { get; private set; }
    public bool IsBottomSlicerDraftPreview { get; private set; } = false;
    public bool IsDraftPreviewActive { get; private set; } = false;

    private ProtocolSignature? _activeDraftSignature;

    // Slicer B frame produced by SynthesizeEditsToBottomSlicer; draft preview edits regenerate it while it is still displayed.
    private DsoFrameResult? _editSynthesizedBottomFrame;
    private int _editSynthesizedRepeats = 1;

    public DissectedPacketResult? GetEffectiveDissection()
    {
        return (IsDraftPreviewActive && ActiveDraftDissection != null) ? ActiveDraftDissection : ActiveDissection;
    }

    public DissectedFieldValue? SelectedField { get; set; }
    public int? SelectedBitIndex { get; set; }
    public int HighlightStartBit { get; set; } = -1;
    public int HighlightEndBit { get; set; } = -1;
    public string SelectedSectionColor => SelectedField?.Definition.ColorHex ?? "#38bdf8";

    public void SelectField(DissectedFieldValue? field)
    {
        if (SelectedField == field)
        {
            ClearSelection();
            return;
        }

        SelectedField = field;
        if (field != null)
        {
            HighlightStartBit = field.StartBit;
            HighlightEndBit = field.EndBit;
            SelectedBitIndex = field.StartBit;
        }
        else
        {
            HighlightStartBit = -1;
            HighlightEndBit = -1;
            SelectedBitIndex = null;
        }
        NotifyStateChanged();
    }

    public void SelectBit(int bitIdx, DissectedFieldValue? ownerField = null)
    {
        var effective = GetEffectiveDissection();
        ownerField ??= effective?.Fields.FirstOrDefault(f => bitIdx >= f.StartBit && bitIdx <= f.EndBit);
        SelectedBitIndex = bitIdx;
        SelectedField = ownerField;
        if (ownerField != null)
        {
            HighlightStartBit = ownerField.StartBit;
            HighlightEndBit = ownerField.EndBit;
        }
        else
        {
            HighlightStartBit = bitIdx;
            HighlightEndBit = bitIdx;
        }
        NotifyStateChanged();
    }

    public void SelectBitRange(int startBit, int endBit)
    {
        var effective = GetEffectiveDissection();
        var matchingField = effective?.Fields.FirstOrDefault(f => f.StartBit == startBit && f.EndBit == endBit)
                         ?? effective?.Fields.FirstOrDefault(f => startBit >= f.StartBit && endBit <= f.EndBit);

        if (startBit == endBit && matchingField != null)
        {
            HighlightStartBit = matchingField.StartBit;
            HighlightEndBit = matchingField.EndBit;
            SelectedBitIndex = startBit;
            SelectedField = matchingField;
        }
        else
        {
            HighlightStartBit = startBit;
            HighlightEndBit = endBit;
            SelectedBitIndex = startBit;
            SelectedField = matchingField;
        }
        NotifyStateChanged();
    }

    public void ClearSelection()
    {
        SelectedField = null;
        SelectedBitIndex = null;
        HighlightStartBit = -1;
        HighlightEndBit = -1;
        NotifyStateChanged();
    }

    public Dictionary<string, string> FieldEditValues { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Slicer A & Slicer B Visibility and Collapse State
    public bool ShowSlicerA { get; set; } = false;
    public bool ShowSlicerB { get; set; } = false;

    private bool _isSlicerACollapsed = false;
    public bool IsSlicerACollapsed
    {
        get => _isSlicerACollapsed;
        set
        {
            if (_isSlicerACollapsed != value)
            {
                _isSlicerACollapsed = value;
                NotifyStateChanged();
            }
        }
    }

    private bool _isSlicerBCollapsed = false;
    public bool IsSlicerBCollapsed
    {
        get => _isSlicerBCollapsed;
        set
        {
            if (_isSlicerBCollapsed != value)
            {
                _isSlicerBCollapsed = value;
                NotifyStateChanged();
            }
        }
    }

    /// <summary>
    /// Alias for ShowSlicerB for backward compatibility.
    /// </summary>
    public bool ShowSecondSlicer
    {
        get => ShowSlicerB;
        set => ShowSlicerB = value;
    }

    public bool LockSlicerZoom { get; set; } = true;
    public bool AutoAlignOnSync { get; set; } = true;
    public double BottomTimeShiftMs { get; set; } = 0.0;
    public double SimOffsetKHz { get; set; } = 15.0;
    public double SimNoiseStd { get; set; } = 1.2;
    public WaveformComparisonResult? ComparisonResult { get; private set; }

    // Pane Visibility & Active Loaded Signal IDs
    public bool ShowDissector { get; set; } = false;
    public string? ActiveDissectorSignalId { get; private set; }
    public string? ActiveSlicerASignalId { get; private set; }
    public string? ActiveSlicerBSignalId { get; private set; }

    // Signal Library & Ordered Bit Hunter State
    public List<DragTransferPayload> AvailableSignals { get; } = new();

    /// <summary>The .sub file the Dissector's signal came from, or null for presets, synthesized signals and raw I/Q captures.</summary>
    public string? DissectorSourceSubPath
    {
        get
        {
            if (string.IsNullOrEmpty(ActiveDissectorSignalId)) return null;
            var sig = AvailableSignals.FirstOrDefault(s => s.GetSignalId() == ActiveDissectorSignalId);
            string? path = sig?.FilePath;
            return !string.IsNullOrEmpty(path) && path.EndsWith(".sub", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                ? path
                : null;
        }
    }

    public List<DecodedPacket> BitHunterPackets { get; } = new();
    public bool ShowBitHunter => BitHunterPackets.Count > 0;

    private bool _isBitHunterCollapsed = false;
    public bool IsBitHunterCollapsed
    {
        get => _isBitHunterCollapsed;
        set
        {
            if (_isBitHunterCollapsed != value)
            {
                _isBitHunterCollapsed = value;
                NotifyStateChanged();
            }
        }
    }

    public PacketAnalyzerService(PacketHistoryManager packetHistory, ProtocolRepository protocolRepository)
    {
        _packetHistory = packetHistory;
        _protocolRepository = protocolRepository;
        _packetHistory.OnHistoryChanged += HandleLiveHistoryChanged;
    }

    public void NotifyStateChanged() => OnStateChanged?.Invoke();

    // ---- Live signals: the Oscilloscope's in-memory captured packets, mirrored for the Signal Library ----

    private List<DragTransferPayload>? _liveSignals;

    /// <summary>Raised (possibly from a background thread) whenever the Oscilloscope's captured packets change.</summary>
    public event Action? OnLiveSignalsChanged;

    /// <summary>In-memory captured packets, newest first. Rebuilt lazily after each history change.</summary>
    public IReadOnlyList<DragTransferPayload> LiveSignals
    {
        get
        {
            var cached = _liveSignals;
            if (cached != null) return cached;

            int version = Volatile.Read(ref _liveVersion);
            var built = BuildLiveSignals();
            // Don't cache a list built from a snapshot that a change has since outdated
            if (version == Volatile.Read(ref _liveVersion))
                _liveSignals = built;
            return built;
        }
    }

    private int _liveVersion;

    private void HandleLiveHistoryChanged()
    {
        Interlocked.Increment(ref _liveVersion);
        _liveSignals = null;
        OnLiveSignalsChanged?.Invoke();
    }

    /// <summary>
    /// The timings a packet's .sub export writes (repeats included), as one alternating [OFF, ON, ...] list that ends
    /// on a gap so the last pulse is closed and not cut off when the library re-synthesizes it.
    /// </summary>
    private static int[] BuildLiveSubTimings(DecodedPacket pkt)
    {
        var (timings, repeats) = CaptureExportHelper.GetSubExportTimings(pkt);
        var alt = new List<int>(timings.Count * Math.Max(1, repeats) + 1);
        for (int r = 0; r < Math.Max(1, repeats); r++)
        {
            for (int i = 0; i < timings.Count; i++)
            {
                int dur = timings[i];
                if (dur <= 0) continue;
                bool on = i % 2 == 1;
                bool expectingOn = alt.Count % 2 == 1;
                if (on == expectingOn) alt.Add(dur);
                else if (alt.Count == 0) { alt.Add(0); alt.Add(dur); }
                else alt[^1] += dur; // same polarity twice in a row: merge
            }
        }
        if (alt.Count % 2 == 0 && alt.Count > 0)
            alt.Add(12000); // closing gap after the final ON pulse
        return alt.ToArray();
    }

    private List<DragTransferPayload> BuildLiveSignals()
    {
        var list = new List<DragTransferPayload>();
        foreach (var pkt in _packetHistory.GetSnapshot())
        {
            bool hasRaw = pkt.HasRawCapture;
            bool hasTimings = pkt.ReplayTimingsUs.Length > 0;
            if (!hasRaw && !hasTimings) continue;

            // A packet is listed once per format it can be exported as, like the saved .sub and .cs8 files
            foreach (var (format, isRaw) in new[] { ("cs8", true), ("sub", false) })
            {
                if (isRaw ? !hasRaw : !hasTimings) continue;
                list.Add(new DragTransferPayload
                {
                    ItemType = DragItemType.LibrarySignal,
                    Title = $"{pkt.ProtocolName} · {pkt.Hex}",
                    FileFormat = format,
                    LivePacketId = pkt.Id,
                    LiveHasCs8 = isRaw,
                    LiveHasSub = !isRaw,
                    FrequencyMHz = pkt.CaptureCenterFrequencyMHz,
                    ProtocolName = pkt.ProtocolName,
                    TimingsUs = isRaw ? pkt.ReplayTimingsUs : BuildLiveSubTimings(pkt),
                    IsFsk = pkt.IsFrequencyModulated,
                    FskDeviationKHz = pkt.MeasuredFskDeviationKHz > 0 ? pkt.MeasuredFskDeviationKHz : 30.0,
                    CreatedAt = pkt.Timestamp
                });
            }
        }
        return list;
    }

    /// <summary>
    /// Populates AvailableSignals with built-in/custom protocol presets and all saved .sub / .cs8 captures from Captures/.
    /// </summary>
    public async Task LoadAvailableSignalsAsync()
    {
        TelecommandStudioService.EnsureBuiltInPresetCaptures();
        AvailableSignals.Clear();

        // 1. Saved capture files (.sub, .cs8, .iq) from Captures directory
        try
        {
            var savedFiles = await Task.Run(() => CaptureManager.ListSavedCapturesDetailed());
            foreach (var file in savedFiles)
            {
                if (file.FileName.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = CaptureManager.ImportFlipperSubFile(file.FilePath);
                    var meta = file.Metadata ?? CaptureManager.TryLoadMetadata(file.FilePath);
                    AvailableSignals.Add(new DragTransferPayload
                    {
                        ItemType = DragItemType.LibrarySignal,
                        Title = file.FileName,
                        SourceFileName = file.FileName,
                        FilePath = file.FilePath,
                        FileFormat = "sub",
                        FrequencyMHz = sub.FrequencyMHz > 0 ? sub.FrequencyMHz : (meta?.CenterFrequencyMHz ?? 433.92),
                        ProtocolName = !string.IsNullOrWhiteSpace(meta?.GeneratorOptions?.PresetId)
                            ? meta.GeneratorOptions.PresetId
                            : (sub.IsFsk ? "Flipper (FSK)" : "Flipper (OOK)"),
                        TimingsUs = sub.AlternatingTimingsUs,
                        IsFsk = sub.IsFsk,
                        FskDeviationKHz = sub.FskDeviationKHz > 0 ? sub.FskDeviationKHz : 30.0,
                        InvertFsk = sub.InvertFsk,
                        DefaultRepeats = 5,
                        GeneratorOptions = meta?.GeneratorOptions,
                        FieldLayout = meta?.FieldLayout,
                        CreatedAt = file.CreatedAt
                    });
                }
                else if (file.FileName.EndsWith(".cs8", StringComparison.OrdinalIgnoreCase) ||
                         file.FileName.EndsWith(".iq", StringComparison.OrdinalIgnoreCase))
                {
                    var meta = CaptureManager.TryLoadMetadata(file.FilePath);
                    double freq = meta?.CenterFrequencyMHz ?? file.Metadata?.CenterFrequencyMHz ?? 433.92;
                    AvailableSignals.Add(new DragTransferPayload
                    {
                        ItemType = DragItemType.LibrarySignal,
                        Title = file.FileName,
                        SourceFileName = file.FileName,
                        FilePath = file.FilePath,
                        FileFormat = "cs8",
                        FrequencyMHz = freq,
                        ProtocolName = "Raw I/Q Capture",
                        IsFsk = false,
                        DefaultRepeats = 1,
                        FieldLayout = meta?.FieldLayout,
                        CreatedAt = file.CreatedAt
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PacketAnalyzerService] Error loading saved captures: {ex.Message}");
        }

        // 2. Reference & Custom Protocol Presets
        var acuriteCold = Timings.GenerateAcurite606Timings(0x3E, 0, 11.9, batteryOk: true, repeats: 2, includeWakeup: false).ToArray();
        var acuriteWarm = Timings.GenerateAcurite606Timings(0x3E, 0, 22.4, batteryOk: true, repeats: 2, includeWakeup: false).ToArray();
        var acuriteLowBatt = Timings.GenerateAcurite606Timings(0x3E, 1, 18.5, batteryOk: false, repeats: 2, includeWakeup: false).ToArray();

        AvailableSignals.Add(new DragTransferPayload
        {
            ItemType = DragItemType.LibrarySignal,
            Title = "AcuRite 606TX (11.9°C, Ch A, Batt OK)",
            SourceFileName = "AcuRite 606TX (11.9°C)",
            ProtocolName = "AcuRite 606TX",
            PayloadCode = 0x3E80771DUL,
            TimingsUs = acuriteCold,
            IsFsk = false,
            FileFormat = "proto",
            FrequencyMHz = 433.92,
            DefaultRepeats = 2
        });

        AvailableSignals.Add(new DragTransferPayload
        {
            ItemType = DragItemType.LibrarySignal,
            Title = "AcuRite 606TX (22.4°C, Ch A, Batt OK)",
            SourceFileName = "AcuRite 606TX (22.4°C)",
            ProtocolName = "AcuRite 606TX",
            PayloadCode = 0x3E80E0FEUL,
            TimingsUs = acuriteWarm,
            IsFsk = false,
            FileFormat = "proto",
            FrequencyMHz = 433.92,
            DefaultRepeats = 2
        });

        AvailableSignals.Add(new DragTransferPayload
        {
            ItemType = DragItemType.LibrarySignal,
            Title = "AcuRite 606TX (18.5°C, Ch B, Batt LOW)",
            SourceFileName = "AcuRite 606TX (18.5°C LowBatt)",
            ProtocolName = "AcuRite 606TX",
            PayloadCode = 0x3E10B9ABUL,
            TimingsUs = acuriteLowBatt,
            IsFsk = false,
            FileFormat = "proto",
            FrequencyMHz = 433.92,
            DefaultRepeats = 2
        });

        var presets = new (string Proto, string Code, bool isFsk, double Freq)[]
        {
            ("Princeton", "0xCC24C1", false, 433.92),
            ("Princeton", "0xCC24C2", false, 433.92),
            ("Princeton", "0xCC24C4", false, 433.92),
            ("EV1527", "0xA5F01D", false, 433.92),
            ("NiceFlo", "0xABC", false, 315.00),
            ("NiceFlo", "0xABD", false, 315.00),
            ("CAME", "0xBB8", false, 433.92),
            ("FSK_Manchester", "0xA5C30F", true, 433.92),
            ("FSK_NRZ", "0xDEADBEEF", true, 433.92),
            ("FSK_CAME", "0xBB8", true, 433.92)
        };

        foreach (var p in presets)
        {
            try
            {
                var sig = SignalGeneratorHelper.PrepareSignal(p.Proto, p.Code);
                AvailableSignals.Add(new DragTransferPayload
                {
                    ItemType = DragItemType.LibrarySignal,
                    Title = sig.Label,
                    SourceFileName = $"{p.Proto} ({p.Code})",
                    ProtocolName = p.Proto,
                    PayloadCode = sig.Code,
                    TimingsUs = sig.Timings,
                    IsFsk = sig.IsFsk,
                    FileFormat = "proto",
                    FrequencyMHz = p.Freq,
                    DefaultRepeats = 5
                });
            }
            catch
            {
            }
        }

        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Safely resolves a capture file name from a URL query parameter, strictly enforcing that the file resides
    /// inside the application's Captures directory to prevent directory traversal.
    /// </summary>
    public static string? ResolveSafeCapturePath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        // Strip directory traversal components and path delimiters by isolating the file name only
        string fileName = Path.GetFileName(input);
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        try
        {
            string capturesDir = Path.GetFullPath(CaptureManager.DefaultCaptureDirectory);
            string candidate = Path.GetFullPath(Path.Combine(capturesDir, fileName));

            // Enforce that candidate strictly resides inside the Captures directory
            if (candidate.StartsWith(capturesDir, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                return candidate;

            string appCaptures = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Captures"));
            string appCandidate = Path.GetFullPath(Path.Combine(appCaptures, fileName));
            if (appCandidate.StartsWith(appCaptures, StringComparison.OrdinalIgnoreCase) && File.Exists(appCandidate))
                return appCandidate;
        }
        catch
        {
            return null;
        }

        return null;
    }

    public async Task EnsureInitializedAsync(Guid? requestedPacketId = null, string? requestedFilePath = null, double? requestedStartMs = null, Guid? requestedLivePacketId = null)
    {
        string? safeFilePath = ResolveSafeCapturePath(requestedFilePath);
        bool hasLive = requestedLivePacketId.HasValue && requestedLivePacketId.Value != Guid.Empty;

        // Pre-emptively open Slicer A if a target file or packet parameter was supplied,
        // preventing the empty state demo from flashing during initial asynchronous load.
        if (!string.IsNullOrWhiteSpace(safeFilePath) || hasLive || (requestedPacketId.HasValue && requestedPacketId.Value != Guid.Empty))
        {
            ShowSlicerA = true;
            IsSlicerACollapsed = false;
        }

        if (AvailableSignals.Count == 0)
        {
            await LoadAvailableSignalsAsync();
        }

        if (!string.IsNullOrWhiteSpace(safeFilePath))
        {
            // A capture sent from another page opens with its dissection alongside
            ShowDissector = true;
            await LoadCaptureFileAsync(safeFilePath, intoBottomSlicer: false, requestedStartMs);
            return;
        }

        if (hasLive)
        {
            if (await LoadLiveSignalAsync(requestedLivePacketId!.Value) == null)
            {
                // The packet left the history: undo the pre-opened (empty) Slicer A
                ShowSlicerA = false;
                OnStateChanged?.Invoke();
            }
            return;
        }

        EnsureInitialized(requestedPacketId);
    }

    /// <summary>
    /// Loads an Oscilloscope in-memory capture (a Live library entry) into Slicer A with its dissection alongside,
    /// preferring the raw .cs8 window over the synthesized .sub timings. Returns null when the packet is no longer
    /// in the capture history.
    /// </summary>
    public async Task<string?> LoadLiveSignalAsync(Guid packetId)
    {
        var entries = LiveSignals.Where(s => s.LivePacketId == packetId).ToList();
        var sig = entries.FirstOrDefault(s => s.LiveHasCs8) ?? entries.FirstOrDefault();
        if (sig == null) return null;

        ShowDissector = true;
        return await InspectSignalInSlicerAAsync(sig);
    }

    public void NotifyFileRenamed(string oldPath, string newPath)
    {
        string? oldId = null;
        string? newId = null;
        try
        {
            oldId = Path.GetFullPath(oldPath).ToLowerInvariant();
            newId = Path.GetFullPath(newPath).ToLowerInvariant();
        }
        catch { }

        foreach (var sig in AvailableSignals)
        {
            if (string.Equals(sig.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
            {
                sig.FilePath = newPath;
                sig.SourceFileName = Path.GetFileName(newPath);
                sig.Title = Path.GetFileName(newPath);
            }
        }

        if (oldId != null && newId != null)
        {
            if (string.Equals(ActiveSlicerASignalId, oldId, StringComparison.OrdinalIgnoreCase))
                ActiveSlicerASignalId = newId;
            if (string.Equals(ActiveSlicerBSignalId, oldId, StringComparison.OrdinalIgnoreCase))
                ActiveSlicerBSignalId = newId;
            if (string.Equals(ActiveDissectorSignalId, oldId, StringComparison.OrdinalIgnoreCase))
                ActiveDissectorSignalId = newId;

            foreach (var pkt in BitHunterPackets)
            {
                if (string.Equals(pkt.SourceIdentifier, oldId, StringComparison.OrdinalIgnoreCase))
                    pkt.SourceIdentifier = newId;
                if (string.Equals(pkt.SourceFilePath, oldPath, StringComparison.OrdinalIgnoreCase))
                    pkt.SourceFilePath = newPath;
            }
        }

        OnStateChanged?.Invoke();
    }

    public void EnsureInitialized(Guid? requestedPacketId = null)
    {
        if (requestedPacketId.HasValue && requestedPacketId.Value != Guid.Empty)
        {
            var match = _packetHistory.GetPacketById(requestedPacketId.Value);
            if (match != null)
            {
                LoadPacketIntoTopSlicer(match);
                return;
            }
        }

        // On fresh load without query parameters, keep optional panes hidden
        // and do not seed a preselected signal so the user begins with clear instructions.
    }

    /// <summary>
    /// Launches the Protocol Dissector with the built-in AcuRite 606TX weather sensor demo.
    /// </summary>
    public async Task<string> LaunchDissectorDemoAsync()
    {
        var sig = AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL)
               ?? AvailableSignals.FirstOrDefault(s => s.ProtocolName?.Contains("AcuRite", StringComparison.OrdinalIgnoreCase) == true);
        if (sig != null)
        {
            return await DissectSignalAsync(sig);
        }
        return "Demo signal not found in library.";
    }

    /// <summary>
    /// Launches Slicer A with the built-in AcuRite 606TX weather sensor demo.
    /// </summary>
    public async Task<string> LaunchSlicerDemoAsync()
    {
        var sig = AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL)
               ?? AvailableSignals.FirstOrDefault(s => s.ProtocolName?.Contains("AcuRite", StringComparison.OrdinalIgnoreCase) == true);
        if (sig != null)
        {
            return await InspectSignalInSlicerAAsync(sig);
        }
        return "Demo signal not found in library.";
    }

    /// <summary>
    /// Launches Bit Hunter with multiple AcuRite variations to demonstrate differential analysis.
    /// </summary>
    public async Task<string> LaunchBitHunterDemoAsync()
    {
        var cold = AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL);
        var warm = AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80E0FEUL);
        var lowBatt = AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E10B9ABUL);

        int added = 0;
        if (cold != null && !IsSignalActiveInBitHunter(cold)) { await AddSignalToBitHunterAsync(cold); added++; }
        if (warm != null && !IsSignalActiveInBitHunter(warm)) { await AddSignalToBitHunterAsync(warm); added++; }
        if (lowBatt != null && !IsSignalActiveInBitHunter(lowBatt)) { await AddSignalToBitHunterAsync(lowBatt); added++; }

        NotifyStateChanged();
        return added > 0 ? $"Loaded {added} demo signals into Bit Hunter." : "Bit Hunter demo signals already loaded.";
    }

    /// <summary>
    /// Closes Slicer A. If Slicer B is currently open, moves Slicer B's signal into Slicer A and closes Slicer B instead,
    /// ensuring Slicer B is never visible without Slicer A.
    /// </summary>
    public void CloseSlicerA()
    {
        if (ShowSlicerB)
        {
            // Promote Slicer B into Slicer A and close Slicer B
            TopCaptureWindow = null;
            _topRawBuffer = _bottomRawBuffer;
            TopFrame = BottomFrame;
            ActiveTopPacket = ActiveBottomPacket;
            ActiveSlicerASignalId = ActiveSlicerBSignalId;
            ActiveDissectorSignalId = ActiveSlicerBSignalId;
            CopyDsoSettings(BottomSettings, TopSettings);
            IsSlicerACollapsed = IsSlicerBCollapsed;

            _bottomRawBuffer = Array.Empty<byte>();
            BottomFrame = null;
            ActiveBottomPacket = null;
            ActiveSlicerBSignalId = null;
            ShowSlicerB = false;
            IsSlicerBCollapsed = false;
            BottomTimeShiftMs = 0.0;
            ComparisonResult = null;

            RefreshDissection();
        }
        else
        {
            ShowSlicerA = false;
            ActiveSlicerASignalId = null;
            TopCaptureWindow = null;
        }

        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Closes Slicer B and clears comparison state.
    /// </summary>
    public void CloseSlicerB()
    {
        ShowSlicerB = false;
        IsSlicerBCollapsed = false;
        ActiveSlicerBSignalId = null;
        _bottomRawBuffer = Array.Empty<byte>();
        BottomFrame = null;
        ActiveBottomPacket = null;
        ComparisonResult = null;
        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Closes the Dissection pane and resets dissector & preview state.
    /// </summary>
    public void CloseDissector()
    {
        ShowDissector = false;
        ActiveDissectorSignalId = null;
        ActiveTopPacket = null;
        ActiveDissection = null;
        ActiveDraftDissection = null;
        SelectedField = null;
        SelectedBitIndex = null;
        HighlightStartBit = -1;
        HighlightEndBit = -1;
        FieldEditValues.Clear();
        ClearDraftPreview();
        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Probes and builds the decoded packet for a signal without changing any analyzer state.
    /// Used to inspect protocol identity before loading into slicers or dissector.
    /// </summary>
    public async Task<(DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)> ProbeSignalPacketAsync(DragTransferPayload sig)
    {
        return await BuildFrameAndPacketForSignalAsync(sig, TopSettings, _topProcessor, window: null, TopRawWindowMs);
    }

    /// <summary>
    /// Loads a Signal Library item into the Protocol Dissection Tree and Bit Matrix.
    /// </summary>
    public async Task<string> DissectSignalAsync(DragTransferPayload sig, (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? prebuilt = null)
    {
        ShowDissector = true;
        ActiveDissectorSignalId = sig.GetSignalId();

        // Keep the burst Slicer A is already showing for this capture
        double? keepStartMs = TopCaptureWindow != null &&
                              string.Equals(TopCaptureWindow.FilePath, sig.FilePath, StringComparison.OrdinalIgnoreCase)
            ? TopCaptureWindow.StartMs
            : null;
        var window = await ResolveCaptureWindowAsync(sig, prebuilt == null ? keepStartMs : null, TopRawWindowMs);
        var (frame, rawBytes, pkt) = prebuilt ?? await BuildFrameAndPacketForSignalAsync(sig, TopSettings, _topProcessor, window, TopRawWindowMs);
        if (ShowSlicerA)
        {
            if (window != null && TopCaptureWindow?.FilePath == window.FilePath && TopCaptureWindow.StartMs == window.StartMs)
                window = window with { BurstIndex = TopCaptureWindow.BurstIndex };
            TopCaptureWindow = window;
            _topRawBuffer = rawBytes;
            TopFrame = frame;
            ActiveSlicerASignalId = sig.GetSignalId();
        }
        ActiveTopPacket = pkt;
        SelectedField = null;
        SelectedBitIndex = null;
        HighlightStartBit = -1;
        HighlightEndBit = -1;
        RefreshDissection();
        UpdateComparison();
        OnStateChanged?.Invoke();
        return $"Loaded '{sig.SourceFileName ?? sig.Title}' ({pkt.ProtocolName} · {pkt.BitCount} bits) into Dissector.";
    }

    /// <summary>
    /// Loads a Signal Library item into Slicer A (showing Slicer A if hidden) and updates the Dissection Tree &amp; Bit Matrix.
    /// </summary>
    public async Task<string> InspectSignalInSlicerAAsync(
        DragTransferPayload sig,
        (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? prebuilt = null,
        double? windowStartMs = null)
    {
        ShowSlicerA = true;
        IsSlicerACollapsed = false;
        ActiveSlicerASignalId = sig.GetSignalId();

        // A prebuilt frame was probed with the default window, so resolve the same one
        var window = await ResolveCaptureWindowAsync(sig, prebuilt == null ? windowStartMs : null, TopRawWindowMs);
        var (frame, rawBytes, pkt) = prebuilt ?? await BuildFrameAndPacketForSignalAsync(sig, TopSettings, _topProcessor, window, TopRawWindowMs);
        TopCaptureWindow = window;
        _topRawBuffer = rawBytes;
        TopFrame = frame;
        ActiveTopPacket = pkt;
        ActiveDissectorSignalId = sig.GetSignalId();
        SelectedField = null;
        SelectedBitIndex = null;
        HighlightStartBit = -1;
        HighlightEndBit = -1;
        RefreshDissection();
        UpdateComparison();
        OnStateChanged?.Invoke();
        return window == null
            ? $"Loaded '{sig.SourceFileName ?? sig.Title}' into Slicer A."
            : $"Loaded '{sig.SourceFileName ?? sig.Title}' into Slicer A at {window.StartMs / 1000.0:F2} s ({window.Bursts.Count} burst(s) in {window.TotalDurationMs / 1000.0:F1} s).";
    }

    /// <summary>
    /// Moves Slicer A's window to the previous (<paramref name="direction"/> &lt; 0) or next burst of the long capture it shows.
    /// </summary>
    public async Task<string> StepTopCaptureBurstAsync(int direction)
    {
        var win = TopCaptureWindow;
        if (win == null || win.Bursts.Count == 0 || direction == 0)
            return "No bursts to step through.";

        int target;
        if (win.BurstIndex >= 0)
        {
            target = win.BurstIndex + Math.Sign(direction);
        }
        else
        {
            double centreMs = win.StartMs + (win.DurationMs / 2.0);
            target = direction > 0
                ? win.Bursts.ToList().FindIndex(m => m.TimeMs > centreMs)
                : win.Bursts.ToList().FindLastIndex(m => m.TimeMs + m.DurationMs < centreMs);
        }

        if (target < 0 || target >= win.Bursts.Count)
            return direction > 0 ? "Already at the last burst." : "Already at the first burst.";

        double startMs = GetWindowStartForBurst(win.Bursts[target], win.DurationMs);
        await InspectSignalInSlicerAAsync(CreateCapturePayload(win.FilePath), windowStartMs: startMs);

        // Overlap can favour a long neighbouring burst; the user asked for this one
        if (TopCaptureWindow != null)
        {
            TopCaptureWindow = TopCaptureWindow with { BurstIndex = target };
            OnStateChanged?.Invoke();
        }
        return $"Burst {target + 1} of {win.Bursts.Count} at {win.Bursts[target].TimeMs / 1000.0:F2} s.";
    }

    /// <summary>
    /// Ensures Slicer B is active for the current capture when Live Preview is turned on.
    /// If Slicer B is not currently active, loads the current capture into Slicer B so it
    /// operates on the capture and illuminates Slicer B in the Signal Library.
    /// </summary>
    public async Task EnsureSlicerBActiveForCurrentCaptureAsync()
    {
        if (ShowSlicerB && (ActiveSlicerBSignalId != null || ActiveBottomPacket != null || BottomFrame != null))
        {
            return;
        }

        var currentSigId = ActiveDissectorSignalId ?? ActiveSlicerASignalId;
        var currentSig = AvailableSignals.FirstOrDefault(s => s.GetSignalId() == currentSigId)
                         ?? LiveSignals.FirstOrDefault(s => s.GetSignalId() == currentSigId);
        if (currentSig != null)
        {
            if (!ShowSlicerA)
            {
                await InspectSignalInSlicerAAsync(currentSig);
            }
            await InspectSignalInSlicerBAsync(currentSig);
        }
        else if (TopFrame != null && ActiveTopPacket != null)
        {
            ShowSlicerB = true;
            IsSlicerBCollapsed = false;
            BottomFrame = TopFrame;
            _bottomRawBuffer = _topRawBuffer;
            ActiveBottomPacket = ActiveTopPacket;
            ActiveSlicerBSignalId = ActiveSlicerASignalId;
            CopyDsoSettings(TopSettings, BottomSettings);
            UpdateComparison(applyAutoAlign: AutoAlignOnSync);
            OnStateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Loads a Signal Library item into Slicer B (showing Slicer B if Slicer A is visible).
    /// Disabled if both Slicer A and Slicer B are hidden.
    /// </summary>
    public async Task<string> InspectSignalInSlicerBAsync(DragTransferPayload sig)
    {
        if (!ShowSlicerA && !ShowSlicerB)
        {
            return "Open Slicer A first before loading a comparison signal into Slicer B.";
        }

        ShowSlicerB = true;
        IsSlicerBCollapsed = false;
        ActiveSlicerBSignalId = sig.GetSignalId();

        var (frame, rawBytes, pkt) = await BuildFrameAndPacketForSignalAsync(sig, BottomSettings, _bottomProcessor);
        _bottomRawBuffer = rawBytes;
        BottomFrame = frame;
        ActiveBottomPacket = pkt;

        if (IsDraftPreviewActive && _activeDraftSignature != null && pkt != null)
        {
            ActiveDraftDissection = PacketDissectorEngine.Dissect(pkt, _activeDraftSignature);
        }

        UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        OnStateChanged?.Invoke();
        return $"Loaded '{sig.SourceFileName ?? sig.Title}' into Slicer B.";
    }

    /// <summary>
    /// Adds a Signal Library item's decoded/blind packet to the ordered Bit Hunter list and reveals the Bit Hunter pane.
    /// </summary>
    public async Task<string> AddSignalToBitHunterAsync(DragTransferPayload sig)
    {
        var tempSettings = new DsoSettings
        {
            CenterFrequencyMHz = sig.FrequencyMHz ?? 433.92,
            SampleRateMHz = 8.0,
            DecimationFactor = 16,
            ZoomWindowMs = 150.0,
            ChartPointCount = 900
        };
        var tempProcessor = new DsoFrameProcessor();
        var (_, _, pkt) = await BuildFrameAndPacketForSignalAsync(sig, tempSettings, tempProcessor);

        // Label the packet clearly with the signal source name so rows are easy to identify in Bit Hunter
        string displayProto = !string.IsNullOrWhiteSpace(sig.SourceFileName)
            ? $"{Path.GetFileNameWithoutExtension(sig.SourceFileName)} ({pkt.ProtocolName})"
            : pkt.ProtocolName;

        var bhPacket = new DecodedPacket
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.Now,
            ProtocolName = displayProto,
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
            ModulationSummary = pkt.ModulationSummary,
            IsFrequencyModulated = pkt.IsFrequencyModulated,
            MeasuredFskDeviationKHz = pkt.MeasuredFskDeviationKHz,
            ReplayTimingsUs = pkt.ReplayTimingsUs,
            Symbols = pkt.Symbols,
            BurstStartTimeMs = pkt.BurstStartTimeMs,
            BurstEndTimeMs = pkt.BurstEndTimeMs,
            SourceIdentifier = sig.GetSignalId(),
            SourceFilePath = sig.FilePath
        };

        BitHunterPackets.Add(bhPacket);
        IsBitHunterCollapsed = false;
        OnStateChanged?.Invoke();
        return $"Added '{sig.SourceFileName ?? sig.Title}' ({bhPacket.Hex}, {bhPacket.BitCount}b) to Bit Hunter.";
    }

    /// <summary>
    /// When true, the Signal Library automatically adds newly visible items to Bit Hunter.
    /// Any removal from Bit Hunter (or clearing/closing it) turns this off.
    /// </summary>
    public bool AutoAddToBitHunter { get; set; }

    public string RemoveSignalFromBitHunter(string sigId, string? filePath, string displayName)
    {
        AutoAddToBitHunter = false;
        BitHunterPackets.RemoveAll(p =>
            string.Equals(p.SourceIdentifier, sigId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(filePath) && string.Equals(p.SourceFilePath, filePath, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(p.ProtocolName, displayName, StringComparison.OrdinalIgnoreCase));

        if (BitHunterPackets.Count == 0)
        {
            IsBitHunterCollapsed = false;
        }

        OnStateChanged?.Invoke();
        return $"Removed '{displayName}' from Bit Hunter.";
    }

    public void RemoveFromBitHunterAt(int index)
    {
        if (index >= 0 && index < BitHunterPackets.Count)
        {
            AutoAddToBitHunter = false;
            BitHunterPackets.RemoveAt(index);
            if (BitHunterPackets.Count == 0)
            {
                IsBitHunterCollapsed = false;
            }
            OnStateChanged?.Invoke();
        }
    }

    public void MoveBitHunterPacket(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= BitHunterPackets.Count ||
            toIndex < 0 || toIndex >= BitHunterPackets.Count ||
            fromIndex == toIndex)
        {
            return;
        }

        var item = BitHunterPackets[fromIndex];
        BitHunterPackets.RemoveAt(fromIndex);
        BitHunterPackets.Insert(toIndex, item);
        OnStateChanged?.Invoke();
    }

    public void ClearBitHunter()
    {
        AutoAddToBitHunter = false;
        BitHunterPackets.Clear();
        IsBitHunterCollapsed = false;
        OnStateChanged?.Invoke();
    }

    public bool IsSignalActiveInDissector(DragTransferPayload sig)
    {
        if (!ShowDissector) return false;
        string id = sig.GetSignalId();
        if (ActiveDissectorSignalId != null)
            return string.Equals(ActiveDissectorSignalId, id, StringComparison.OrdinalIgnoreCase);

        if (ActiveTopPacket == null) return false;
        if (sig.PayloadCode.HasValue && ActiveTopPacket.Hex.Equals($"0x{sig.PayloadCode.Value:X}", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(sig.SourceFileName) && TopFrame?.SourceLabel != null &&
            TopFrame.SourceLabel.Contains(sig.SourceFileName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(sig.FilePath) && TopFrame?.SourceLabel != null &&
            TopFrame.SourceLabel.Contains(Path.GetFileName(sig.FilePath), StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public bool IsSignalActiveInSlicerA(DragTransferPayload sig)
    {
        if (!ShowSlicerA) return false;
        string id = sig.GetSignalId();
        if (ActiveSlicerASignalId != null)
            return string.Equals(ActiveSlicerASignalId, id, StringComparison.OrdinalIgnoreCase);

        if (TopFrame == null) return false;
        if (!string.IsNullOrEmpty(sig.SourceFileName) && TopFrame.SourceLabel != null &&
            TopFrame.SourceLabel.Contains(sig.SourceFileName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(sig.FilePath) && TopFrame.SourceLabel != null &&
            TopFrame.SourceLabel.Contains(Path.GetFileName(sig.FilePath), StringComparison.OrdinalIgnoreCase))
            return true;
        if (sig.PayloadCode.HasValue && ActiveTopPacket != null &&
            ActiveTopPacket.Hex.Equals($"0x{sig.PayloadCode.Value:X}", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public bool IsSignalActiveInSlicerB(DragTransferPayload sig)
    {
        if (!ShowSlicerB) return false;
        string id = sig.GetSignalId();
        if (ActiveSlicerBSignalId != null)
            return string.Equals(ActiveSlicerBSignalId, id, StringComparison.OrdinalIgnoreCase);

        if (BottomFrame == null) return false;
        if (!string.IsNullOrEmpty(sig.SourceFileName) && BottomFrame.SourceLabel != null &&
            BottomFrame.SourceLabel.Contains(sig.SourceFileName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(sig.FilePath) && BottomFrame.SourceLabel != null &&
            BottomFrame.SourceLabel.Contains(Path.GetFileName(sig.FilePath), StringComparison.OrdinalIgnoreCase))
            return true;
        if (sig.PayloadCode.HasValue && ActiveBottomPacket != null &&
            ActiveBottomPacket.Hex.Equals($"0x{sig.PayloadCode.Value:X}", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// Returns the 1-based order index of the specified signal within Bit Hunter, or 0 if not present.
    /// </summary>
    public int GetBitHunterOrder(DragTransferPayload sig)
    {
        if (BitHunterPackets.Count == 0) return 0;
        string id = sig.GetSignalId();
        string? name = sig.SourceFileName ?? sig.Title;

        int idx = BitHunterPackets.FindIndex(p =>
            string.Equals(p.SourceIdentifier, id, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(sig.FilePath) && string.Equals(p.SourceFilePath, sig.FilePath, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(name) && string.Equals(p.ProtocolName, name, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(name) && p.ProtocolName != null && p.ProtocolName.StartsWith(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase)) ||
            (sig.PayloadCode.HasValue && p.Hex.Equals($"0x{sig.PayloadCode.Value:X}", StringComparison.OrdinalIgnoreCase)));

        return idx >= 0 ? idx + 1 : 0;
    }

    public bool IsSignalActiveInBitHunter(DragTransferPayload sig)
    {
        return ShowBitHunter && GetBitHunterOrder(sig) > 0;
    }

    public void LoadPacketIntoTopSlicer(DecodedPacket pkt)
    {
        if (pkt == null) return;

        ShowSlicerA = true;
        IsSlicerACollapsed = false;
        TopCaptureWindow = null;

        double targetZoom = PacketInspectionHelper.CalculateTargetZoomMs(pkt, TopSettings.ZoomWindowMs);
        TopSettings = PacketInspectionHelper.CreatePacketViewSettings(pkt, TopSettings, targetZoom);
        TopSettings.CaptureDecodedPacketRawWindow = true;

        if (pkt.HasRawCapture)
        {
            _topRawBuffer = pkt.RawIqWindowBytes;
            TopFrame = _topProcessor.ProcessFrame(
                _topRawBuffer,
                TopSettings,
                $"Packet Window: {pkt.ProtocolName} ({pkt.Hex})");
        }
        else if (pkt.ReplayTimingsUs.Length > 0)
        {
            TopFrame = SynthesizeFrameInternal(
                pkt.ReplayTimingsUs,
                $"Synthesized: {pkt.ProtocolName} ({pkt.Hex})",
                pkt.IsFrequencyModulated,
                PacketInspectionHelper.GetFskDevOrDefault(pkt),
                TopSettings,
                _topProcessor,
                out _topRawBuffer);
        }

        ActiveTopPacket = (TopFrame != null ? EnsurePacketForFrame(TopFrame, pkt.ProtocolName, pkt.ReplayTimingsUs) : null)
                          ?? pkt;
        ActiveSlicerASignalId = pkt.SourceIdentifier;
        ActiveDissectorSignalId = pkt.SourceIdentifier;
        SelectedField = null;
        SelectedBitIndex = null;
        HighlightStartBit = -1;
        HighlightEndBit = -1;
        RefreshDissection();
        UpdateComparison();
        OnStateChanged?.Invoke();
    }

    public void LoadPacketIntoBottomSlicer(DecodedPacket pkt)
    {
        if (pkt == null) return;
        if (!ShowSlicerA && !ShowSlicerB) return;

        ShowSlicerB = true;
        IsSlicerBCollapsed = false;

        double targetZoom = PacketInspectionHelper.CalculateTargetZoomMs(pkt, BottomSettings.ZoomWindowMs);
        BottomSettings = PacketInspectionHelper.CreatePacketViewSettings(pkt, BottomSettings, targetZoom);

        if (pkt.HasRawCapture)
        {
            _bottomRawBuffer = pkt.RawIqWindowBytes;
            BottomFrame = _bottomProcessor.ProcessFrame(
                _bottomRawBuffer,
                BottomSettings,
                $"Compare Window: {pkt.ProtocolName} ({pkt.Hex})");
        }
        else if (pkt.ReplayTimingsUs.Length > 0)
        {
            BottomFrame = SynthesizeFrameInternal(
                pkt.ReplayTimingsUs,
                $"Compare Synthesized: {pkt.ProtocolName} ({pkt.Hex})",
                pkt.IsFrequencyModulated,
                PacketInspectionHelper.GetFskDevOrDefault(pkt),
                BottomSettings,
                _bottomProcessor,
                out _bottomRawBuffer);
        }

        ActiveBottomPacket = (BottomFrame != null ? EnsurePacketForFrame(BottomFrame, pkt.ProtocolName, pkt.ReplayTimingsUs) : null)
                             ?? pkt;
        ActiveSlicerBSignalId = pkt.SourceIdentifier;
        UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        OnStateChanged?.Invoke();
    }

    /// <param name="windowStartMs">For long raw captures, where Slicer A's window starts; null picks the strongest burst.</param>
    public async Task<string> LoadCaptureFileAsync(string filePath, bool intoBottomSlicer, double? windowStartMs = null)
    {
        string? resolved = ResolveSafeCapturePath(filePath)
                        ?? TelecommandStudioService.ResolveCaptureFilePath(filePath)
                        ?? (File.Exists(filePath) ? filePath : null);
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            return "Capture file not found.";

        var payload = CreateCapturePayload(resolved);

        return intoBottomSlicer
            ? await InspectSignalInSlicerBAsync(payload)
            : await InspectSignalInSlicerAAsync(payload, windowStartMs: windowStartMs);
    }

    private static DragTransferPayload CreateCapturePayload(string resolvedPath) => new()
    {
        ItemType = DragItemType.LibrarySignal,
        Title = Path.GetFileName(resolvedPath),
        SourceFileName = Path.GetFileName(resolvedPath),
        FilePath = resolvedPath,
        FileFormat = resolvedPath.EndsWith(".sub", StringComparison.OrdinalIgnoreCase) ? "sub" : "cs8"
    };

    public void ReprocessTopSlicer()
    {
        if (_topRawBuffer.Length == 0) return;
        TopFrame = _topProcessor.ProcessFrame(_topRawBuffer, TopSettings, TopFrame?.SourceLabel ?? "Slicer A Capture");
        ActiveTopPacket = EnsurePacketForFrame(TopFrame, ActiveTopPacket?.ProtocolName ?? "Capture", ActiveTopPacket?.ReplayTimingsUs);
        RefreshDissection();
        UpdateComparison();
        OnStateChanged?.Invoke();
    }

    public void ReprocessBottomSlicer()
    {
        if (_bottomRawBuffer.Length == 0) return;
        BottomFrame = _bottomProcessor.ProcessFrame(_bottomRawBuffer, BottomSettings, BottomFrame?.SourceLabel ?? "Slicer B Capture");
        ActiveBottomPacket = EnsurePacketForFrame(BottomFrame, ActiveBottomPacket?.ProtocolName ?? "Capture", ActiveBottomPacket?.ReplayTimingsUs);
        UpdateComparison();
        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Builds the synthesized protocol signature, binary payload, hex digest, pulse timings, and modulation parameters
    /// reflecting the current field values in the dissector synthesis section.
    /// </summary>
    public (ProtocolSignature Signature, string Binary, string Hex, int[] Timings, bool IsFsk, double FskDev) BuildSynthesizedPacket(int repeats = 1)
    {
        string? protoName = ActiveTopPacket?.ProtocolName ?? ActiveDissection?.ProtocolName;
        if (!string.IsNullOrEmpty(protoName) && protoName.StartsWith("Unmatched (", StringComparison.OrdinalIgnoreCase) && protoName.EndsWith(")"))
        {
            protoName = protoName.Substring(11, protoName.Length - 12).Trim();
        }

        // The capture's field layout decides which fields the edit values pack into
        var sig = ProtocolDecoderEngine.FindSignature(protoName)?.WithFieldLayout(ActiveFieldLayout);
        if (sig == null && ActiveTopPacket != null)
        {
            sig = new ProtocolSignature(
                Name: !string.IsNullOrEmpty(protoName) ? protoName : ActiveTopPacket.ProtocolName,
                TeShortUs: ActiveTopPacket.MeasuredTeShortUs > 0 ? ActiveTopPacket.MeasuredTeShortUs : 350,
                TeLongUs: ActiveTopPacket.MeasuredTeLongUs > 0 ? ActiveTopPacket.MeasuredTeLongUs : 1050,
                SyncMinUs: 7000,
                SyncMaxUs: 16000,
                ValidBitLengths: new[] { Math.Max(8, ActiveTopPacket.BitCount) },
                HasPilotPulseAfterSync: false,
                LongHighIsOne: true);
        }

        sig ??= ProtocolDecoderEngine.FindSignature("AcuRite 606TX")!;

        // A live Protocol Studio draft overrides the committed signature so timing edits reach Slicer B and TX.
        if (IsDraftPreviewActive && _activeDraftSignature != null)
            sig = _activeDraftSignature;

        sig = ProtocolDecoderEngine.EnsureDefaultDissectorSchema(sig);

        var (bin, hex, _, timings) = PacketDissectorEngine.PackAndSynthesize(
            sig,
            FieldEditValues,
            ActiveTopPacket?.Binary,
            repeats: Math.Max(1, repeats));

        bool isFsk = ActiveTopPacket?.IsFrequencyModulated ?? false;
        double fskDev = ActiveTopPacket != null ? PacketInspectionHelper.GetFskDevOrDefault(ActiveTopPacket) : 30.0;

        // IR-carrier repeaters swing the full dip depth between rest tone and IR-on, so the two FSK levels sit ±dip/2 apart
        if (sig.HasIrCarrier && sig.IrCarrierDipKHz > 0)
            fskDev = sig.IrCarrierDipKHz / 2.0;

        return (sig, bin, hex, timings, isFsk, fskDev);
    }

    /// <summary>
    /// Takes the user's edited field values from the packet dissector, reverses the field math,
    /// recalculates the packet checksum, and synthesizes the resulting RF burst into Slicer B (or Slicer A if Slicer A was hidden).
    /// </summary>
    public (string Hex, string Binary, string SummaryMessage) SynthesizeEditsToBottomSlicer(int repeats = 1)
    {
        var (sig, bin, hex, timings, isFsk, fskDev) = BuildSynthesizedPacket(repeats);

        if (!ShowSlicerA)
        {
            ShowSlicerA = true;
            IsSlicerACollapsed = false;
        }
        ShowSlicerB = true;
        IsSlicerBCollapsed = false;

        BottomSettings.CenterFrequencyMHz = TopSettings.CenterFrequencyMHz;
        BottomSettings.SampleRateMHz = TopSettings.SampleRateMHz;
        BottomSettings.DecimationFactor = TopSettings.DecimationFactor;
        BottomSettings.ZoomWindowMs = TopSettings.ZoomWindowMs;
        BottomSettings.DemodulationMode = isFsk ? DemodulationMode.FmFsk : DemodulationMode.AmOok;

        BottomFrame = SynthesizeFrameInternal(
            timings,
            $"Synthesized {sig.Name} ({hex})",
            isFsk,
            fskDev,
            BottomSettings,
            _bottomProcessor,
            out _bottomRawBuffer);

        ActiveBottomPacket = EnsurePacketForFrame(BottomFrame, sig.Name, timings) ?? new DecodedPacket
        {
            ProtocolName = sig.Name,
            IsKnownSignature = true,
            Binary = bin,
            Hex = hex,
            BitCount = bin.Length,
            MeasuredTeShortUs = sig.TeShortUs,
            MeasuredTeLongUs = sig.TeLongUs,
            MeasuredSyncUs = sig.SyncMinUs,
            ReplayTimingsUs = timings
        };

        ActiveSlicerBSignalId = null;
        _editSynthesizedBottomFrame = BottomFrame;
        _editSynthesizedRepeats = repeats;
        UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        OnStateChanged?.Invoke();
        return (hex, bin, $"Synthesized {sig.Name} {hex} ({bin.Length} bits) into Slicer B.");
    }

    private bool _isApplyingDraftPreview = false;
    private string? _draftDecodeKey;

    /// <summary>
    /// Re-runs protocol decoding on both slicers' captures with the current signatures (e.g. after a protocol is saved).
    /// </summary>
    public void RedecodeSlicers()
    {
        _probedProtocols.Clear(); // protocol timings may have changed what each capture decodes as
        _matchesFrame = null;
        RedecodeSlicerBuffers();
        RefreshDissection();
        if (IsDraftPreviewActive && _activeDraftSignature != null && ActiveTopPacket != null)
            ActiveDraftDissection = PacketDissectorEngine.Dissect(ActiveTopPacket, _activeDraftSignature);
        UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        NotifyStateChanged();
    }

    // ---- Which protocols the slicers decode with ----

    /// <summary>The only protocol both slicers decode with (the picker in Slicer A's header), or null to try them all.</summary>
    public string? ProtocolFilter { get; private set; }

    /// <summary>Decodes both slicers with one protocol only, or with all of them when null.</summary>
    public void SetProtocolFilter(string? protocolName)
    {
        string? name = string.IsNullOrWhiteSpace(protocolName) ? null : protocolName;
        if (string.Equals(name, ProtocolFilter, StringComparison.Ordinal)) return;

        ProtocolFilter = name;
        ApplyDecoderScope();
        if (RedecodeSlicerBuffers())
        {
            // The packet changed under the selection
            SelectedField = null;
            SelectedBitIndex = null;
            HighlightStartBit = -1;
            HighlightEndBit = -1;
            RefreshDissection();
        }
        UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        NotifyStateChanged();
    }

    // A draft being previewed is decoded on its own, so what shows is what the draft matches; otherwise the picker decides.
    private void ApplyDecoderScope()
    {
        string? only = _activeDraftSignature?.Name ?? ProtocolFilter;
        foreach (var processor in new[] { _topProcessor, _bottomProcessor })
        {
            processor.DraftSignatureOverride = _activeDraftSignature;
            processor.AcceptedProtocols = only == null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { only };
            processor.RegisteredProtocolsOnly = only != null;
        }
    }

    private DsoFrameResult? _matchesFrame;
    private IReadOnlyList<(string Protocol, DecodedPacket Packet)> _matches = Array.Empty<(string, DecodedPacket)>();

    /// <summary>
    /// Every protocol that reads something in Slicer A's capture when tried on its own, with its best packet, the one
    /// explaining the most bits first. Normal decoding hides some: of protocols reading the same bits it reports one.
    /// </summary>
    public IReadOnlyList<(string Protocol, DecodedPacket Packet)> GetMatchingProtocols()
    {
        if (ReferenceEquals(_matchesFrame, TopFrame)) return _matches;

        var found = new List<(string Protocol, DecodedPacket Packet)>();
        if (TopFrame is { } frame)
        {
            bool isFsk = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk;
            foreach (var sig in ProtocolDecoderEngine.KnownSignatures)
            {
                var decoder = new ProtocolDecoderEngine
                {
                    AcceptedProtocols = new HashSet<string> { sig.Name },
                    RegisteredProtocolsOnly = true
                };
                try
                {
                    var best = decoder.Analyze(frame.Slicer.Pulses, isFsk, frame.Slicer.FskDeviationKHz).DecodedPackets
                        .MaxBy(p => p.BitCount * p.RepeatCount);
                    if (best != null) found.Add((sig.Name, best));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // One protocol failing on odd pulses must not take the page down; it just isn't listed as a match
                }
            }
        }

        _matches = found
            .OrderByDescending(m => m.Packet.BitCount * m.Packet.RepeatCount)
            .ThenByDescending(m => m.Packet.Confidence)
            .ToList();
        _matchesFrame = TopFrame;
        return _matches;
    }

    /// <summary>Returns true when Slicer A's decoded packets changed.</summary>
    private bool RedecodeSlicerBuffers()
    {
        bool topChanged = false;
        if (TopFrame != null && _topRawBuffer.Length > 0)
        {
            var frame = _topProcessor.ProcessFrame(_topRawBuffer, TopSettings, TopFrame.SourceLabel);
            if (!HasSameDecodes(TopFrame, frame))
            {
                TopFrame = frame;
                ActiveTopPacket = PacketBeforePreview(_topBeforePreview, frame, _topRawBuffer)
                    ?? EnsurePacketForFrame(TopFrame, UnmatchedLabel(ActiveTopPacket), ActiveTopPacket?.ReplayTimingsUs);
                topChanged = true;
            }
        }

        // A synthesized Slicer B is rebuilt from the signature itself; only loaded captures need re-decoding
        if (BottomFrame != null && _bottomRawBuffer.Length > 0 && !ReferenceEquals(BottomFrame, _editSynthesizedBottomFrame))
        {
            var frame = _bottomProcessor.ProcessFrame(_bottomRawBuffer, BottomSettings, BottomFrame.SourceLabel);
            if (!HasSameDecodes(BottomFrame, frame))
            {
                BottomFrame = frame;
                ActiveBottomPacket = PacketBeforePreview(_bottomBeforePreview, frame, _bottomRawBuffer)
                    ?? EnsurePacketForFrame(BottomFrame, UnmatchedLabel(ActiveBottomPacket), ActiveBottomPacket?.ReplayTimingsUs);
            }
        }
        return topChanged;
    }

    // With one protocol picked, a capture it doesn't match isn't named after what the other protocols made of it
    private string UnmatchedLabel(DecodedPacket? previous) =>
        ProtocolFilter != null ? "Capture" : previous?.ProtocolName ?? "Capture";

    // What each slicer's capture (by its raw buffer) decoded as when the preview was turned on
    private (byte[] Capture, DecodedPacket? Packet)? _topBeforePreview;
    private (byte[] Capture, DecodedPacket? Packet)? _bottomBeforePreview;

    // While a previewed draft doesn't match, its fields are shown over the packet the capture decoded as before,
    // so they can be worked on before the timings are right.
    private DecodedPacket? PacketBeforePreview((byte[] Capture, DecodedPacket? Packet)? before, DsoFrameResult frame, byte[] capture) =>
        _activeDraftSignature != null && frame.Analysis.DecodedPackets.Count == 0 && ReferenceEquals(before?.Capture, capture)
            ? before?.Packet
            : null;

    // Keeps the existing frame (and the packet/dissection built from it) when a re-decode finds exactly the same packets.
    private static bool HasSameDecodes(DsoFrameResult current, DsoFrameResult redecoded) =>
        current.Analysis.DecodedPackets.Select(p => (p.ProtocolName, p.Hex, p.RepeatCount))
            .SequenceEqual(redecoded.Analysis.DecodedPackets.Select(p => (p.ProtocolName, p.Hex, p.RepeatCount)));

    // Everything except the field layout affects whether the decoder matches a capture.
    private static string BuildDraftDecodeKey(ProtocolSignature sig) =>
        System.Text.Json.JsonSerializer.Serialize(sig with
        {
            Fields = Array.Empty<PacketFieldDefinition>(),
            FieldLayouts = Array.Empty<PacketFieldLayout>()
        });

    /// <summary>
    /// Applies a candidate protocol signature from Protocol Studio as a live draft preview.
    /// Evaluates draft decoding in the Dissector and Bit Hunter, without forcing Slicer B open.
    /// If Slicer B is open, operates on Slicer B's capture without overwriting it.
    /// </summary>
    public void ApplyDraftPreview(ProtocolSignature draftSig, string? binaryOverride = null)
    {
        if (draftSig == null) throw new ArgumentNullException(nameof(draftSig));
        if (_isApplyingDraftPreview) return;

        try
        {
            _isApplyingDraftPreview = true;
            if (_activeDraftSignature == null)
            {
                _topBeforePreview = (_topRawBuffer, ActiveTopPacket);
                _bottomBeforePreview = (_bottomRawBuffer, ActiveBottomPacket);
            }
            _activeDraftSignature = draftSig;

            // Field edits only re-dissect; timing/framing/checksum edits must re-run the slicer decoder so the draft can match
            string decodeKey = BuildDraftDecodeKey(draftSig);
            ApplyDecoderScope();
            if (decodeKey != _draftDecodeKey)
            {
                _draftDecodeKey = decodeKey;
                RedecodeSlicerBuffers();
            }

            var packetToDissect = ActiveTopPacket ?? ActiveBottomPacket;
            if (packetToDissect == null && !string.IsNullOrEmpty(binaryOverride))
            {
                packetToDissect = new DecodedPacket
                {
                    ProtocolName = draftSig.Name,
                    Binary = binaryOverride,
                    Hex = BinaryToHex(binaryOverride),
                    BitCount = binaryOverride.Length,
                    MeasuredTeShortUs = draftSig.TeShortUs,
                    MeasuredTeLongUs = draftSig.TeLongUs,
                    MeasuredSyncUs = draftSig.SyncMinUs
                };
            }

            if (packetToDissect != null)
            {
                ActiveDraftDissection = PacketDissectorEngine.Dissect(packetToDissect, draftSig);
            }
            else
            {
                ActiveDraftDissection = null;
            }

            FieldEditValues.Clear();
            IsDraftPreviewActive = true;
            IsBottomSlicerDraftPreview = ShowSlicerB;

            if (ShowSlicerB && BottomFrame != null && ReferenceEquals(BottomFrame, _editSynthesizedBottomFrame))
            {
                // Slicer B holds a synthesized packet: rebuild it from the draft so timing edits are visible live.
                SynthesizeEditsToBottomSlicer(_editSynthesizedRepeats);
            }
            else if (ShowSlicerB && BottomFrame != null)
            {
                UpdateComparison(applyAutoAlign: AutoAlignOnSync);
            }

            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ApplyDraftPreview Error]: {ex.Message}");
        }
        finally
        {
            _isApplyingDraftPreview = false;
        }
    }

    /// <summary>
    /// Clears any active candidate draft preview and reverts the Dissector to the active committed schema.
    /// </summary>
    public void ClearDraftPreview()
    {
        if (!IsDraftPreviewActive) return;

        ActiveDraftDissection = null;
        IsBottomSlicerDraftPreview = false;
        IsDraftPreviewActive = false;
        _activeDraftSignature = null;
        _topBeforePreview = null;
        _bottomBeforePreview = null;

        ApplyDecoderScope();
        _draftDecodeKey = null;
        if (RedecodeSlicerBuffers())
            RefreshDissection();

        if (ShowSlicerB && BottomFrame != null && ReferenceEquals(BottomFrame, _editSynthesizedBottomFrame))
        {
            // Revert the synthesized Slicer B packet to the committed signature's timings.
            SynthesizeEditsToBottomSlicer(_editSynthesizedRepeats);
        }
        else if (ShowSlicerB)
        {
            UpdateComparison(applyAutoAlign: AutoAlignOnSync);
        }

        NotifyStateChanged();
    }

    private static string BinaryToHex(string binary)
    {
        if (string.IsNullOrEmpty(binary)) return "0x0";
        try
        {
            int hexLength = (binary.Length + 3) / 4;
            string padded = binary.PadLeft(hexLength * 4, '0');
            var sb = new System.Text.StringBuilder("0x");
            for (int i = 0; i < padded.Length; i += 4)
            {
                byte nibble = Convert.ToByte(padded.Substring(i, 4), 2);
                sb.Append(nibble.ToString("X1"));
            }
            return sb.ToString();
        }
        catch
        {
            return "0x0";
        }
    }

    // ---- Field layouts: which of a protocol's named field layouts applies to the Dissector's capture ----

    // Layouts picked for signals with no capture file to tag (live packets, presets), by signal id, for this session
    private readonly Dictionary<string, string?> _sessionFieldLayouts = new(StringComparer.OrdinalIgnoreCase);

    // Last layout picked in the Dissector for each protocol (by base name), for this session. A capture that isn't
    // tagged with a layout (no sidecar tag, or a live packet) opens with it, so viewing doesn't require tagging.
    private readonly Dictionary<string, string> _sessionDefaultLayouts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The field layout the Dissector applies to its capture, or null for the protocol's own fields: the layout picked
    /// for this signal, else the one its capture is tagged with, else the layout last picked for its protocol this session.
    /// </summary>
    public string? ActiveFieldLayout
    {
        get
        {
            string? id = ActiveDissectorSignalId;
            if (!string.IsNullOrEmpty(id) && _sessionFieldLayouts.TryGetValue(id, out var picked)) return picked;
            return GetFieldLayoutForSignal(id) ?? ActiveSessionDefaultLayout;
        }
    }

    /// <summary>True when <see cref="ActiveFieldLayout"/> comes from the session default rather than the capture's own tag.</summary>
    public bool IsActiveFieldLayoutSessionDefault
    {
        get
        {
            string? id = ActiveDissectorSignalId;
            if (ActiveSessionDefaultLayout == null) return false;
            if (!string.IsNullOrEmpty(id) && _sessionFieldLayouts.ContainsKey(id)) return false;
            return GetFieldLayoutForSignal(id) == null;
        }
    }

    private string? ActiveSessionDefaultLayout =>
        ActiveBaseSignature?.Name is { } proto && _sessionDefaultLayouts.TryGetValue(proto, out var layout) ? layout : null;

    /// <summary>The committed protocol signature the Dissector's packet decoded as, before any field layout is applied.</summary>
    public ProtocolSignature? ActiveBaseSignature =>
        ActiveTopPacket == null ? null : ProtocolDecoderEngine.FindSignature(ActiveTopPacket.ProtocolName);

    /// <summary>The field layouts the Dissector's protocol defines (empty when it has none).</summary>
    public IReadOnlyList<PacketFieldLayout> ActiveFieldLayouts =>
        (IReadOnlyList<PacketFieldLayout>?)ActiveBaseSignature?.FieldLayouts ?? Array.Empty<PacketFieldLayout>();

    /// <summary>True when the capture names a layout its protocol doesn't define (renamed or deleted): the protocol's own fields apply.</summary>
    public bool IsActiveFieldLayoutMissing =>
        !string.IsNullOrWhiteSpace(ActiveFieldLayout) && ActiveBaseSignature?.FindFieldLayout(ActiveFieldLayout) == null;

    public string? GetFieldLayoutForSignal(string? signalId)
    {
        if (string.IsNullOrEmpty(signalId)) return null;
        if (_sessionFieldLayouts.TryGetValue(signalId, out var session)) return session;

        var sig = AvailableSignals.FirstOrDefault(s => s.GetSignalId() == signalId);
        if (sig != null) return sig.FieldLayout;

        // A capture opened by path that isn't in the library list (e.g. burst stepping): read its sidecar
        if (!signalId.Contains(':', StringComparison.Ordinal) || Path.IsPathRooted(signalId))
        {
            try
            {
                if (File.Exists(signalId))
                    return CaptureManager.TryLoadMetadata(signalId)?.FieldLayout;
            }
            catch { }
        }
        return null;
    }

    /// <summary>The committed signature with the Dissector capture's field layout applied.</summary>
    private ProtocolSignature? ResolveActiveSignature() => ActiveBaseSignature?.WithFieldLayout(ActiveFieldLayout);

    /// <summary>
    /// Tags the Dissector's capture with a field layout of its protocol (null = the protocol's own fields).
    /// Saved captures record it in their sidecar; live packets and presets keep it for this session only.
    /// </summary>
    public string SetActiveFieldLayout(string? layoutName)
    {
        string? id = ActiveDissectorSignalId;
        if (string.IsNullOrEmpty(id) || ActiveTopPacket == null)
            return "Load a capture into the Dissector first.";

        string? name = string.IsNullOrWhiteSpace(layoutName) ? null : layoutName.Trim();
        string label = name ?? "protocol default";
        string message;

        // Untagged captures of this protocol follow this pick for the rest of the session
        if (ActiveBaseSignature?.Name is { } proto)
        {
            if (name == null) _sessionDefaultLayouts.Remove(proto);
            else _sessionDefaultLayouts[proto] = name;
        }

        var payload = AvailableSignals.FirstOrDefault(s => s.GetSignalId() == id);
        string? path = payload?.FilePath ?? (File.Exists(id) ? id : null);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            if (!CaptureManager.SetFieldLayout(path, name))
                return $"Could not write the sidecar for '{Path.GetFileName(path)}'.";
            _sessionFieldLayouts.Remove(id);
            foreach (var s in AvailableSignals.Where(s => s.GetSignalId() == id))
                s.FieldLayout = name;
            message = $"'{Path.GetFileName(path)}' now uses field layout: {label}.";
        }
        else
        {
            _sessionFieldLayouts[id] = name;
            message = $"Using field layout '{label}' for this signal (session only: save the capture to keep it).";
        }

        RefreshDissection();
        if (IsDraftPreviewActive && _activeDraftSignature != null)
            ActiveDraftDissection = PacketDissectorEngine.Dissect(ActiveTopPacket, _activeDraftSignature);
        NotifyStateChanged();
        return message;
    }

    /// <summary>
    /// Tags saved library captures with a field layout in one go (e.g. every button of one remote).
    /// Signals without a capture file are skipped. Returns how many were tagged.
    /// </summary>
    public int SetFieldLayoutForSignals(IEnumerable<DragTransferPayload> signals, string? layoutName)
    {
        string? name = string.IsNullOrWhiteSpace(layoutName) ? null : layoutName.Trim();
        int count = 0;
        foreach (var s in signals)
        {
            if (string.IsNullOrEmpty(s.FilePath) || !File.Exists(s.FilePath)) continue;
            if (!CaptureManager.SetFieldLayout(s.FilePath, name)) continue;
            s.FieldLayout = name;
            _sessionFieldLayouts.Remove(s.GetSignalId());
            count++;
        }

        if (count > 0)
        {
            RefreshDissection();
            NotifyStateChanged();
        }
        return count;
    }

    /// <summary>Supplied by the Signal Library: the signals its filter currently shows. Null when the library isn't open.</summary>
    public Func<IReadOnlyList<DragTransferPayload>>? VisibleLibrarySignals { get; set; }

    // What each saved capture decodes as, so layouts are only ever tagged onto captures of the protocol that owns them.
    // Keyed by path; stale when the capture file changes, and cleared when protocols are re-decoded (see RedecodeSlicers).
    private readonly Dictionary<string, (DateTime Stamp, string? Protocol)> _probedProtocols = new(StringComparer.OrdinalIgnoreCase);

    private static string? BaseProtocolName(string? decodedName) =>
        string.IsNullOrWhiteSpace(decodedName) ? null : (ProtocolDecoderEngine.FindSignature(decodedName)?.Name ?? decodedName);

    /// <summary>The protocol a saved capture decodes as (decoding it once and remembering), or null when it doesn't decode.</summary>
    private async Task<string?> ProbeBaseProtocolAsync(DragTransferPayload s)
    {
        string path = s.FilePath!;
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        if (_probedProtocols.TryGetValue(path, out var cached) && cached.Stamp == stamp)
            return cached.Protocol;

        string? name = null;
        try
        {
            // Not the slicers' processor: what a saved capture decodes as must not depend on the protocol picker or a draft
            var (_, _, pkt) = await BuildFrameAndPacketForSignalAsync(s, TopSettings.Clone(), new DsoFrameProcessor(), window: null, TopRawWindowMs);
            name = BaseProtocolName(pkt.ProtocolName);
        }
        catch
        {
            // Not decodable as anything: it isn't one of any protocol's captures
        }
        _probedProtocols[path] = (stamp, name);
        return name;
    }

    /// <summary>
    /// Saved captures the library currently shows that are not yet tagged with <paramref name="layout"/>. Captures
    /// already known to decode as a different protocol than the Dissector's are left out; ones not yet decoded are
    /// included and settled when tagging (see <see cref="FilterToProtocolAsync"/>).
    /// </summary>
    public List<DragTransferPayload> GetUntaggedVisibleCaptures(string layout)
    {
        string? proto = ActiveBaseSignature?.Name;
        return (VisibleLibrarySignals?.Invoke() ?? Array.Empty<DragTransferPayload>())
            .Where(s => !string.IsNullOrEmpty(s.FilePath) && !s.LivePacketId.HasValue
                        && !string.Equals(s.FieldLayout, layout, StringComparison.OrdinalIgnoreCase))
            .Where(s => proto == null
                        || !_probedProtocols.TryGetValue(s.FilePath!, out var known)
                        || string.Equals(known.Protocol, proto, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Splits saved captures into those that decode as <paramref name="protocolName"/> and those that decode as something else
    /// (with what they decode as), decoding each one not seen before.
    /// </summary>
    public async Task<(List<DragTransferPayload> Matching, List<(DragTransferPayload Signal, string? Protocol)> Other)> FilterToProtocolAsync(
        IEnumerable<DragTransferPayload> signals, string protocolName)
    {
        string baseName = BaseProtocolName(protocolName) ?? protocolName;
        var matching = new List<DragTransferPayload>();
        var other = new List<(DragTransferPayload, string?)>();

        foreach (var s in signals.Where(s => !string.IsNullOrEmpty(s.FilePath) && File.Exists(s.FilePath)).ToList())
        {
            string? decoded = await ProbeBaseProtocolAsync(s);
            if (string.Equals(decoded, baseName, StringComparison.OrdinalIgnoreCase)) matching.Add(s);
            else other.Add((s, decoded));
        }
        return (matching, other);
    }

    /// <summary>
    /// Every saved library capture (.sub / .cs8) that decodes as <paramref name="protocolName"/>, regardless of any
    /// library filter. Each file is probed (decoded) without changing analyzer state; files that fail to decode are skipped.
    /// </summary>
    public async Task<List<DragTransferPayload>> FindSavedCapturesForProtocolAsync(string protocolName) =>
        (await FilterToProtocolAsync(AvailableSignals, protocolName)).Matching;

    public void RefreshDissection()
    {
        if (ActiveTopPacket == null)
        {
            ActiveDissection = null;
            ActiveDraftDissection = null;
            FieldEditValues.Clear();
            return;
        }

        var sig = ResolveActiveSignature();
        ActiveDissection = PacketDissectorEngine.Dissect(ActiveTopPacket, sig);

        FieldEditValues.Clear();
        foreach (var f in ActiveDissection.Fields)
        {
            if (!f.IsChecksumField)
            {
                FieldEditValues[f.Name] = f.EditableValue;
            }
        }
    }

    public void UpdateComparison(bool applyAutoAlign = false)
    {
        if (!ShowSlicerB || (BottomFrame == null && ActiveBottomPacket == null))
        {
            ComparisonResult = null;
            return;
        }

        ComparisonResult = PacketDissectorEngine.CompareWaveforms(
            TopFrame,
            BottomFrame,
            ActiveTopPacket,
            ActiveBottomPacket);

        if (applyAutoAlign && ComparisonResult != null)
        {
            BottomTimeShiftMs = ComparisonResult.SuggestedAlignOffsetMs;
        }
    }

    public ChartData[] GetShiftedBottomEnvelope(bool fullCapture)
    {
        if (BottomFrame == null)
            return Array.Empty<ChartData>();

        var src = fullCapture
            ? BottomFrame.Slicer.FullCaptureEnvelope
            : BottomFrame.Slicer.BurstWindowEnvelope;

        return ShiftChartData(src, BottomTimeShiftMs);
    }

    public ChartData[]? GetShiftedBottomDigitalTrace(bool fullCapture, bool showDigital)
    {
        if (!showDigital || BottomFrame == null)
            return null;

        var src = fullCapture
            ? BottomFrame.Slicer.FullDigitalSlicerTrace
            : BottomFrame.Slicer.DigitalSlicerTrace;

        return ShiftChartData(src, BottomTimeShiftMs);
    }

    public DecodedSymbolSpan[]? GetShiftedBottomSymbols()
    {
        var syms = BottomFrame?.Analysis.AllSymbols;
        if ((syms == null || syms.Length == 0) && ActiveBottomPacket?.Symbols is { Length: > 0 })
        {
            syms = ActiveBottomPacket.Symbols;
        }

        if (syms == null || syms.Length == 0 || Math.Abs(BottomTimeShiftMs) < 1e-4)
            return syms;

        var shifted = new DecodedSymbolSpan[syms.Length];
        for (int i = 0; i < syms.Length; i++)
        {
            var s = syms[i];
            shifted[i] = s with
            {
                StartTimeMs = Math.Round(s.StartTimeMs + BottomTimeShiftMs, 4),
                EndTimeMs = Math.Round(s.EndTimeMs + BottomTimeShiftMs, 4)
            };
        }
        return shifted;
    }

    public DecodedPacketSpan[]? GetShiftedBottomPacketSpans()
    {
        var spans = BottomFrame?.Analysis.PacketSpans;
        if (spans == null || spans.Length == 0 || Math.Abs(BottomTimeShiftMs) < 1e-4)
            return spans;

        var shifted = new DecodedPacketSpan[spans.Length];
        for (int i = 0; i < spans.Length; i++)
        {
            var sp = spans[i];
            shifted[i] = sp with
            {
                StartTimeMs = Math.Round(sp.StartTimeMs + BottomTimeShiftMs, 4),
                EndTimeMs = Math.Round(sp.EndTimeMs + BottomTimeShiftMs, 4)
            };
        }
        return shifted;
    }

    /// <summary>
    /// Raw I/Q samples loaded into a slicer at once (100 ms at 8 MSPS). Captures longer than this are viewed one window at a time.
    /// </summary>
    public const int RawIqWindowSamples = 800_000;

    /// <summary>
    /// Largest raw I/Q slice a custom Slicer A length may load (5 s at 8 MSPS, 80 MB of cs8).
    /// </summary>
    public const int MaxRawIqWindowSamples = 40_000_000;

    /// <summary>
    /// Custom Slicer A window length (ms) chosen in the slicer header, or null for the default
    /// <see cref="RawIqWindowSamples"/> window. Long raw captures are read in slices of at least this length.
    /// </summary>
    public double? TopRawWindowMs { get; private set; }

    /// <summary>Drops a custom Slicer A length so later loads use the default window (the loaded slice is kept).</summary>
    public void ClearTopRawWindowOverride() => TopRawWindowMs = null;

    private static int GetWindowSamples(double? windowMs, double sampleRateMHz)
    {
        if (windowMs is not > 0 || sampleRateMHz <= 0)
            return RawIqWindowSamples;
        double samples = Math.Ceiling(windowMs.Value * sampleRateMHz * 1000.0);
        return (int)Math.Clamp(samples, RawIqWindowSamples, MaxRawIqWindowSamples);
    }

    /// <summary>
    /// Sets Slicer A's view length to <paramref name="ms"/>. When Slicer A shows a slice of a long raw capture that is
    /// shorter than the requested length, a longer slice is re-read from the file at the same start.
    /// </summary>
    public async Task<string> SetTopWindowLengthAsync(double ms)
    {
        if (double.IsNaN(ms) || ms <= 0)
            return "Enter a window length in milliseconds.";

        ms = Math.Min(ms, DsoSettings.MaxZoomWindowMs);
        TopSettings.ZoomWindowMs = ms;
        TopRawWindowMs = ms;

        double loadedMs = TopFrame?.CaptureDurationMs ?? 0;
        var win = TopCaptureWindow;
        bool needsLongerSlice = win != null && ms > win.DurationMs + 0.05 && win.DurationMs < win.TotalDurationMs - 0.05;
        if (!needsLongerSlice)
        {
            ReprocessTopSlicer();
            return loadedMs > 0 && ms > loadedMs + 0.05
                ? $"Window set to {ms:0.#} ms; the whole signal is only {loadedMs:0.#} ms."
                : $"Window set to {ms:0.#} ms.";
        }

        await InspectSignalInSlicerAAsync(CreateCapturePayload(win!.FilePath), windowStartMs: win.StartMs);
        var loaded = TopCaptureWindow;
        if (loaded == null)
            return $"Loaded the whole capture ({TopFrame?.CaptureDurationMs ?? 0:0.#} ms).";
        return loaded.DurationMs + 0.05 < Math.Min(ms, loaded.TotalDurationMs)
            ? $"Loaded {loaded.DurationMs:0.#} ms from {loaded.StartMs / 1000.0:F2} s (capped at {MaxRawIqWindowSamples / 1_000_000} M samples)."
            : $"Loaded {loaded.DurationMs:0.#} ms from {loaded.StartMs / 1000.0:F2} s.";
    }

    private readonly Dictionary<string, (DateTime WriteUtc, long Length, CaptureTimelineOverview Overview)> _overviewCache =
        new(StringComparer.OrdinalIgnoreCase);

    private async Task<CaptureTimelineOverview> GetCaptureOverviewAsync(string filePath, double centerFreqMHz, double sampleRateMHz)
    {
        var fi = new FileInfo(filePath);
        lock (_overviewCache)
        {
            if (_overviewCache.TryGetValue(filePath, out var cached) &&
                cached.WriteUtc == fi.LastWriteTimeUtc && cached.Length == fi.Length)
            {
                return cached.Overview;
            }
        }

        var overview = await CaptureManager.BuildTimelineOverviewAsync(
            filePath,
            fallbackCenterFreqMHz: centerFreqMHz,
            fallbackSampleRateMHz: sampleRateMHz);
        lock (_overviewCache)
        {
            _overviewCache[filePath] = (fi.LastWriteTimeUtc, fi.Length, overview);
        }
        return overview;
    }

    /// <summary>
    /// For a raw .cs8 / .iq capture longer than one window, picks the window to load:
    /// <paramref name="requestedStartMs"/> when given, otherwise centred on the strongest detected burst.
    /// The window is <see cref="RawIqWindowSamples"/> long, or <paramref name="windowMsOverride"/> when that is longer.
    /// Returns null for short captures, .sub files and synthesized signals, which are loaded whole.
    /// </summary>
    private async Task<CaptureWindowInfo?> ResolveCaptureWindowAsync(DragTransferPayload sig, double? requestedStartMs, double? windowMsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(sig.FilePath) || !File.Exists(sig.FilePath) ||
            sig.FilePath.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
            return null;

        var meta = CaptureManager.TryLoadMetadata(sig.FilePath);
        double sampleRate = meta?.SampleRateMHz > 0 ? meta.SampleRateMHz : 8.0;
        double centerFreq = meta?.CenterFrequencyMHz > 0 ? meta.CenterFrequencyMHz : 433.92;

        long totalSamples = new FileInfo(sig.FilePath).Length / 2;
        int windowSamples = GetWindowSamples(windowMsOverride, sampleRate);
        if (totalSamples <= windowSamples)
            return null;

        double windowMs = windowSamples / (sampleRate * 1000.0);

        var overview = await GetCaptureOverviewAsync(sig.FilePath, centerFreq, sampleRate);
        var bursts = overview.Markers;

        double startMs = requestedStartMs
            ?? (bursts.Count > 0 ? GetWindowStartForBurst(bursts.MaxBy(m => m.PeakDb)!, windowMs) : 0.0);
        startMs = Math.Round(Math.Clamp(startMs, 0.0, Math.Max(0.0, overview.TotalDurationMs - windowMs)), 1);

        return new CaptureWindowInfo(sig.FilePath, startMs, windowMs, overview.TotalDurationMs, bursts,
            FindBurstInWindow(bursts, startMs, windowMs));
    }

    /// <summary>
    /// Window start that frames a burst: centred when the burst fits, otherwise starting just before it.
    /// </summary>
    public static double GetWindowStartForBurst(CaptureTimelineMarker burst, double windowMs)
    {
        double startMs = burst.DurationMs <= windowMs * 0.8
            ? burst.TimeMs + (burst.DurationMs / 2.0) - (windowMs / 2.0)
            : burst.TimeMs - Math.Min(10.0, windowMs * 0.1);
        return Math.Max(0.0, startMs);
    }

    /// <summary>
    /// Index of the burst overlapping [startMs .. startMs + windowMs] the most, or -1 when the window holds none.
    /// </summary>
    public static int FindBurstInWindow(IReadOnlyList<CaptureTimelineMarker> bursts, double startMs, double windowMs)
    {
        int best = -1;
        double bestOverlap = 0.0;
        double endMs = startMs + windowMs;
        for (int i = 0; i < bursts.Count; i++)
        {
            double overlap = Math.Min(endMs, bursts[i].TimeMs + bursts[i].DurationMs) - Math.Max(startMs, bursts[i].TimeMs);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                best = i;
            }
        }
        return best;
    }

    private Task<(DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)> BuildFrameAndPacketForSignalAsync(
        DragTransferPayload sig,
        DsoSettings settings,
        DsoFrameProcessor processor)
    {
        return BuildFrameAndPacketForSignalAsync(sig, settings, processor, window: null);
    }

    private async Task<(DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)> BuildFrameAndPacketForSignalAsync(
        DragTransferPayload sig,
        DsoSettings settings,
        DsoFrameProcessor processor,
        CaptureWindowInfo? window,
        double? rawWindowMs = null)
    {
        // Channel/filter/trigger settings belong to one capture: start from defaults so a previous capture's
        // offset or filter (e.g. from a cs8's saved tuning) never carries into a .sub or synthesized signal.
        CaptureDsoSettings.Defaults().ApplyTo(settings, includeDecimation: false);

        var livePacket = sig.LivePacketId.HasValue ? _packetHistory.GetPacketById(sig.LivePacketId.Value) : null;
        if (livePacket is { HasRawCapture: true } && sig.FileFormat == "cs8")
        {
            byte[] rawBytes = livePacket.RawIqWindowBytes;
            double sampleRate = livePacket.CaptureSampleRateMHz > 0 ? livePacket.CaptureSampleRateMHz : 8.0;
            settings.CenterFrequencyMHz = livePacket.CaptureCenterFrequencyMHz > 0 ? livePacket.CaptureCenterFrequencyMHz : 433.92;
            settings.SampleRateMHz = sampleRate;
            settings.DecimationFactor = sampleRate <= 1.0 ? 1 : 16;
            settings.RemoveDcOffset = true;
            settings.PrefilteredBandwidthKHz = null;
            livePacket.CaptureTuning?.ApplyTo(settings); // the offset, filter and trigger it was captured with

            string label = $"Live: {livePacket.ProtocolName} ({livePacket.Hex})";
            var frame = await Task.Run(() => processor.ProcessFrame(rawBytes, settings, label));
            var pkt = EnsurePacketForFrame(frame, livePacket.ProtocolName, livePacket.ReplayTimingsUs);
            return (frame, rawBytes, pkt);
        }

        if (!string.IsNullOrWhiteSpace(sig.FilePath) && File.Exists(sig.FilePath))
        {
            string ext = Path.GetExtension(sig.FilePath).ToLowerInvariant();
            if (ext == ".sub")
            {
                var sub = await Task.Run(() => CaptureManager.ImportFlipperSubFile(sig.FilePath));
                settings.CenterFrequencyMHz = sub.FrequencyMHz > 0 ? sub.FrequencyMHz : 433.92;
                settings.SampleRateMHz = 8.0;
                settings.DecimationFactor = 16;
                settings.DemodulationMode = sub.IsFsk ? DemodulationMode.FmFsk : DemodulationMode.AmOok;

                byte[] rawBytes = Array.Empty<byte>();
                var frame = await Task.Run(() => SynthesizeFrameInternal(
                    sub.AlternatingTimingsUs,
                    $"Flipper .sub ({Path.GetFileName(sig.FilePath)})",
                    sub.IsFsk,
                    sub.FskDeviationKHz > 0 ? sub.FskDeviationKHz : 30.0,
                    settings,
                    processor,
                    out rawBytes));

                var pkt = EnsurePacketForFrame(frame, Path.GetFileNameWithoutExtension(sig.FilePath), sub.AlternatingTimingsUs);
                return (frame, rawBytes, pkt);
            }
            else
            {
                var meta = CaptureManager.TryLoadMetadata(sig.FilePath);
                double sampleRate = meta?.SampleRateMHz ?? 8.0;
                double centerFreq = meta?.CenterFrequencyMHz ?? 433.92;
                settings.CenterFrequencyMHz = centerFreq;
                settings.SampleRateMHz = sampleRate;
                settings.DecimationFactor = sampleRate <= 1.0 ? 1 : 16;
                settings.RemoveDcOffset = true;
                settings.PrefilteredBandwidthKHz = null;
                meta?.Tuning?.ApplyTo(settings); // a snapshot opens the way it was saved

                byte[] rawBytes;
                string label = $"File: {Path.GetFileName(sig.FilePath)}";
                window ??= await ResolveCaptureWindowAsync(sig, null, rawWindowMs);
                if (window != null)
                {
                    // Long capture: read one window around a burst instead of the head of the file
                    string path = sig.FilePath;
                    double startMs = window.StartMs;
                    double durationMs = window.DurationMs;
                    rawBytes = await Task.Run(() => CaptureManager.ReadRawIqSlice(
                        path, startMs, durationMs, centerFreq, sampleRate, out _, out _, out _,
                        maxWindowSamples: MaxRawIqWindowSamples));
                    label += $" @ {window.StartMs / 1000.0:F2} s";
                }
                else
                {
                    int maxSamples = GetWindowSamples(rawWindowMs, sampleRate > 0 ? sampleRate : 8.0);
                    (rawBytes, _) = await Task.Run(() => CaptureManager.LoadRawIqCapture(sig.FilePath, maxSamples: maxSamples));
                }

                var frame = await Task.Run(() => processor.ProcessFrame(rawBytes, settings, label));
                var pkt = EnsurePacketForFrame(frame, Path.GetFileNameWithoutExtension(sig.FilePath), null);
                return (frame, rawBytes, pkt);
            }
        }
        else
        {
            int[] timings = sig.TimingsUs ?? Array.Empty<int>();
            if (timings.Length == 0 && !string.IsNullOrWhiteSpace(sig.ProtocolName))
            {
                string codeHex = sig.PayloadCode.HasValue ? $"0x{sig.PayloadCode.Value:X}" : "0xBB8";
                var prep = SignalGeneratorHelper.PrepareSignal(sig.ProtocolName, codeHex);
                timings = prep.Timings;
            }

            settings.CenterFrequencyMHz = sig.FrequencyMHz ?? 433.92;
            settings.SampleRateMHz = 8.0;
            settings.DecimationFactor = 16;
            settings.DemodulationMode = sig.IsFsk ? DemodulationMode.FmFsk : DemodulationMode.AmOok;

            byte[] rawBytes = Array.Empty<byte>();
            var frame = await Task.Run(() => SynthesizeFrameInternal(
                timings,
                sig.SourceFileName ?? sig.Title,
                sig.IsFsk,
                sig.FskDeviationKHz > 0 ? sig.FskDeviationKHz : 30.0,
                settings,
                processor,
                out rawBytes));

            var pkt = EnsurePacketForFrame(frame, sig.ProtocolName ?? sig.Title, timings);
            return (frame, rawBytes, pkt);
        }
    }

    /// <summary>
    /// Returns the first decoded packet in the frame, OR constructs a Raw Blind Burst DecodedPacket directly from
    /// the sliced pulses when a capture contains an unknown/unmatched protocol so the user can always dissect and
    /// reverse-engineer unseen signals!
    /// </summary>
    public static DecodedPacket EnsurePacketForFrame(DsoFrameResult frame, string fallbackLabel, int[]? fallbackTimingsUs)
    {
        if (frame.Analysis.DecodedPackets.Count > 0)
        {
            return frame.Analysis.DecodedPackets[0];
        }

        var pulses = frame.Slicer.Pulses;
        if (pulses == null || pulses.Length < 4)
        {
            return new DecodedPacket
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.Now,
                ProtocolName = $"Raw Capture ({fallbackLabel})",
                IsKnownSignature = false,
                Binary = "00000000",
                Hex = "0x00",
                BitCount = 8,
                ReplayTimingsUs = fallbackTimingsUs ?? Array.Empty<int>(),
                CaptureCenterFrequencyMHz = 433.92,
                CaptureSnrDb = frame.Slicer.SnrDb
            };
        }

        // Find the longest contiguous run of HIGH/LOW pulse pairs separated by sync gaps (> 2500 us)
        double syncThreshUs = frame.Analysis.SyncGapMeanUs > 1500 ? frame.Analysis.SyncGapMeanUs * 0.7 : 2800.0;
        int bestStart = 0;
        int bestEnd = pulses.Length - 1;
        int bestPairs = 0;

        int curStart = 0;
        while (curStart < pulses.Length && !pulses[curStart].IsHigh)
            curStart++;

        for (int i = curStart; i < pulses.Length; i++)
        {
            bool isSync = !pulses[i].IsHigh && pulses[i].DurationUs >= syncThreshUs;
            bool isLast = i == pulses.Length - 1;
            if (isSync || isLast)
            {
                int segEnd = isSync ? i - 1 : i;
                int pairs = (segEnd - curStart + 1) / 2;
                if (pairs > bestPairs)
                {
                    bestPairs = pairs;
                    bestStart = curStart;
                    bestEnd = segEnd;
                }

                curStart = i + 1;
                while (curStart < pulses.Length && !pulses[curStart].IsHigh)
                    curStart++;
            }
        }

        if (bestPairs < 2)
        {
            bestStart = 0;
            while (bestStart < pulses.Length && !pulses[bestStart].IsHigh)
                bestStart++;
            bestEnd = pulses.Length - 1;
        }

        // Gather HIGH and LOW durations in the selected burst window
        var highDurs = new List<double>();
        var lowDurs = new List<double>();
        for (int i = bestStart; i <= bestEnd; i++)
        {
            if (pulses[i].IsHigh) highDurs.Add(pulses[i].DurationUs);
            else lowDurs.Add(pulses[i].DurationUs);
        }

        double highMin = highDurs.Count > 0 ? highDurs.Min() : 400;
        double highMax = highDurs.Count > 0 ? highDurs.Max() : 400;
        double lowMin = lowDurs.Count > 0 ? lowDurs.Min() : 400;
        double lowMax = lowDurs.Count > 0 ? lowDurs.Max() : 1200;

        // Determine if PPM (constant HIGH mark, varying LOW space) or PWM (varying HIGH mark & LOW space)
        bool isPpmLike = (highMax / Math.Max(1.0, highMin) < 1.75) && (lowMax / Math.Max(1.0, lowMin) >= 1.65);
        double lowSplit = (lowMin + lowMax) * 0.5;

        var sb = new StringBuilder();
        var symbols = new List<DecodedSymbolSpan>();
        int bitIdx = 0;

        for (int i = bestStart; i + 1 <= bestEnd && bitIdx < 128; i += 2)
        {
            var highP = pulses[i];
            var lowP = pulses[i + 1];
            if (!highP.IsHigh) continue;

            char bitChar;
            if (isPpmLike)
            {
                bitChar = lowP.DurationUs >= lowSplit ? '1' : '0';
            }
            else
            {
                bitChar = highP.DurationUs >= lowP.DurationUs ? '1' : '0';
            }

            sb.Append(bitChar);
            symbols.Add(new DecodedSymbolSpan(
                Kind: bitChar == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                Label: bitChar.ToString(),
                BitIndex: bitIdx,
                StartTimeMs: highP.StartTimeMs,
                EndTimeMs: lowP.EndTimeMs,
                FirstPhaseUs: Math.Round(highP.DurationUs, 1),
                SecondPhaseUs: Math.Round(lowP.DurationUs, 1),
                ProtocolName: $"Unmatched ({fallbackLabel})",
                PacketHex: ""));
            bitIdx++;
        }

        if (sb.Length == 0)
        {
            // Fallback: treat each pulse duration relative to median as a bit
            double medianUs = pulses.Select(p => p.DurationUs).OrderBy(x => x).ElementAt(pulses.Length / 2);
            for (int i = 0; i < Math.Min(64, pulses.Length); i++)
            {
                char c = pulses[i].DurationUs >= medianUs ? '1' : '0';
                sb.Append(c);
                symbols.Add(new DecodedSymbolSpan(
                    Kind: c == '1' ? DecodedSymbolKind.BitOne : DecodedSymbolKind.BitZero,
                    Label: c.ToString(),
                    BitIndex: i,
                    StartTimeMs: pulses[i].StartTimeMs,
                    EndTimeMs: pulses[i].EndTimeMs,
                    FirstPhaseUs: Math.Round(pulses[i].DurationUs, 1),
                    SecondPhaseUs: 0,
                    ProtocolName: $"Unmatched ({fallbackLabel})",
                    PacketHex: ""));
            }
        }

        string bin = sb.ToString();
        string hexStr = BinaryToHexString(bin);
        ulong rawVal = bin.Length <= 64 ? Convert.ToUInt64(bin, 2) : 0UL;

        var replayList = new List<int>(pulses.Length + 1);
        if (pulses[0].IsHigh) replayList.Add(5000);
        foreach (var p in pulses)
        {
            replayList.Add(Math.Max(10, (int)Math.Round(p.DurationUs)));
        }

        return new DecodedPacket
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.Now,
            ProtocolName = $"Unmatched ({fallbackLabel})",
            IsKnownSignature = false,
            Binary = bin,
            Hex = hexStr,
            RawValue = rawVal,
            BitCount = bin.Length,
            MeasuredTeShortUs = frame.Analysis.ShortPulseMeanUs > 0 ? frame.Analysis.ShortPulseMeanUs : Math.Round(Math.Min(highMin, lowMin), 1),
            MeasuredTeLongUs = frame.Analysis.LongPulseMeanUs > 0 ? frame.Analysis.LongPulseMeanUs : Math.Round(Math.Max(highMax, lowMax), 1),
            MeasuredSyncUs = frame.Analysis.SyncGapMeanUs > 0 ? frame.Analysis.SyncGapMeanUs : Math.Round(syncThreshUs, 0),
            RepeatCount = 1,
            Confidence = 0.70,
            ModulationSummary = isPpmLike ? "Blind PPM Extraction" : "Blind PWM Extraction",
            IsFrequencyModulated = frame.Slicer.ActiveDemodulation == DemodulationMode.FmFsk,
            MeasuredFskDeviationKHz = frame.Slicer.FskDeviationKHz,
            ReplayTimingsUs = fallbackTimingsUs is { Length: > 0 } ? fallbackTimingsUs : replayList.ToArray(),
            Symbols = symbols.ToArray(),
            CaptureCenterFrequencyMHz = 433.92,
            CaptureSnrDb = frame.Slicer.SnrDb,
            BurstStartTimeMs = pulses[bestStart].StartTimeMs,
            BurstEndTimeMs = pulses[Math.Min(pulses.Length - 1, bestEnd)].EndTimeMs
        };
    }

    private static string BinaryToHexString(string binary)
    {
        if (string.IsNullOrEmpty(binary)) return "0x0";
        int pad = (4 - (binary.Length % 4)) % 4;
        string padded = binary.PadLeft(binary.Length + pad, '0');
        var sb = new StringBuilder("0x", 2 + padded.Length / 4);
        for (int i = 0; i < padded.Length; i += 4)
        {
            int nibble = Convert.ToInt32(padded.Substring(i, 4), 2);
            sb.Append(nibble.ToString("X"));
        }
        return sb.ToString();
    }

    private static void CopyDsoSettings(DsoSettings src, DsoSettings dst)
    {
        dst.CenterFrequencyMHz = src.CenterFrequencyMHz;
        dst.SampleRateMHz = src.SampleRateMHz;
        dst.DecimationFactor = src.DecimationFactor;
        dst.ZoomWindowMs = src.ZoomWindowMs;
        dst.DemodulationMode = src.DemodulationMode;
        dst.UseManualTrigger = src.UseManualTrigger;
        dst.ManualTriggerDb = src.ManualTriggerDb;
        dst.HysteresisDb = src.HysteresisDb;
    }

    private static ChartData[] ShiftChartData(ChartData[] src, double shiftMs)
    {
        if (src == null || src.Length == 0 || Math.Abs(shiftMs) < 1e-4)
            return src ?? Array.Empty<ChartData>();

        var dst = new ChartData[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            dst[i] = new ChartData
            {
                x = Math.Round(src[i].x + shiftMs, 3),
                y = src[i].y
            };
        }
        return dst;
    }

    private DsoFrameResult SynthesizeFrameInternal(
        int[] alternatingTimingsUs,
        string label,
        bool isFsk,
        double fskDevKHz,
        DsoSettings settings,
        DsoFrameProcessor processor,
        out byte[] rawBytes)
    {
        if (isFsk)
        {
            rawBytes = CaptureManager.SynthesizeFskRawIqBurst(
                alternatingTimingsUs,
                sampleRateMHz: settings.SampleRateMHz,
                carrierOffsetKHz: SimOffsetKHz,
                fskDeviationKHz: fskDevKHz > 0 ? fskDevKHz : 30.0,
                signalAmplitude: 95.0,
                noiseStdDev: SimNoiseStd,
                repeats: 1);
        }
        else
        {
            rawBytes = CaptureManager.SynthesizeRawIqBurst(
                alternatingTimingsUs,
                sampleRateMHz: settings.SampleRateMHz,
                carrierOffsetKHz: SimOffsetKHz,
                signalAmplitude: 95.0,
                noiseStdDev: SimNoiseStd,
                repeats: 1);
        }

        double totalBurstMs = alternatingTimingsUs.Sum(t => Math.Abs((double)t)) / 1000.0;
        if (settings.ZoomWindowMs < Math.Min(300.0, totalBurstMs + 8.0))
        {
            settings.ZoomWindowMs = Math.Clamp(Math.Ceiling((totalBurstMs + 10.0) / 15.0) * 15.0, 30.0, 500.0);
        }

        return processor.ProcessFrame(rawBytes, settings, label);
    }
}
