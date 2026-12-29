using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

public class TelecommandStudioService : IDisposable
{
    private readonly TelecommandWebhookService? _webhooks;
    private readonly RadioPipeline _radio;
    private readonly ToastService? _toast;
    private readonly List<TxLogEntry> _txLogs = new();
    private DragTransferPayload? _activeDragPayload;

    public event Action? OnLogsChanged;
    public event Action? OnActiveRemoteChanged;
    public event Action? OnTransmissionStateChanged;
    public event Action? OnSelectedButtonChanged;
    public event Action<DragTransferPayload>? OnInspectSignal;
    public event Action<DragTransferPayload>? OnEditSignal;

    public void InspectSignal(DragTransferPayload payload) => OnInspectSignal?.Invoke(payload);
    public void EditSignal(DragTransferPayload payload) => OnEditSignal?.Invoke(payload);

    public VirtualRemote ActiveRemote { get; private set; }
    public VirtualRemoteButton? SelectedButton { get; private set; }
    public IReadOnlyList<TxLogEntry> TxLogs => _txLogs;

    public string? TransmittingButtonId { get; private set; }
    public string ActiveStepProgress { get; private set; } = string.Empty;

    // Guards the switch from one held / toggled transmission to the next: the old one ends on its own thread
    private readonly object _continuousTxLock = new();
    private CancellationTokenSource? _continuousTxCts;
    public string? ActiveContinuousButtonId { get; private set; }
    public bool IsContinuousTransmitting => _continuousTxCts != null;
    public bool IsButtonToggledOn(VirtualRemoteButton button) => ActiveContinuousButtonId == button.Id && button.Mode == TelecommandButtonMode.ClickAndToggle;

    public List<DragTransferPayload> AvailableSignals { get; } = new();

    public int TotalButtonCount => ActiveRemote.Buttons.Count + ActiveRemote.Groups.Sum(g => g.Buttons.Count);

    public IEnumerable<VirtualRemoteButton> GetAllButtons(VirtualRemote? remote = null)
    {
        var target = remote ?? ActiveRemote;
        if (target == null) yield break;

        foreach (var b in target.Buttons)
            yield return b;
        foreach (var g in target.Groups)
        {
            foreach (var b in g.Buttons)
                yield return b;
        }
    }

    public string? ActiveRemoteFilePath { get; set; }
    private string? _lastSavedSnapshot;

    /// <summary>
    /// Set once the studio page has restored the last-opened remote from browser storage for this circuit,
    /// so returning to the page doesn't replace the in-memory remote again.
    /// </summary>
    public bool StartupRemoteRestored { get; set; }

    /// <summary>File name of a device the Signal Library should show (set by a /telecommand?device= link).</summary>
    public string? FocusedDeviceFile { get; private set; }
    public event Action? OnFocusDevice;

    public void ClearFocusedDevice() => FocusedDeviceFile = null;

    /// <summary>The library payload for the focused device, if its file exists.</summary>
    public DragTransferPayload? FindFocusedDevicePayload() =>
        string.IsNullOrWhiteSpace(FocusedDeviceFile)
            ? null
            : AvailableSignals.FirstOrDefault(s => s.FileFormat == "device"
                && string.Equals(s.SourceFileName, FocusedDeviceFile, StringComparison.OrdinalIgnoreCase));

    public void FocusDevice(string fileName)
    {
        FocusedDeviceFile = fileName;
        OnFocusDevice?.Invoke();
    }

    /// <summary>
    /// Indicates whether the active remote has modifications that have not been written to disk.
    /// </summary>
    public bool HasUnsavedChanges
    {
        get
        {
            if (_lastSavedSnapshot == null)
                return true;
            return !string.Equals(_lastSavedSnapshot, ExportRemoteToJson(ActiveRemote), StringComparison.Ordinal);
        }
    }

    public void MarkChangesSaved()
    {
        _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
    }

    public void MarkAsUnsaved()
    {
        _lastSavedSnapshot = null;
    }

    /// <summary>
    /// Resolves a capture file path from either an absolute path, relative path, or filename in the default captures directory.
    /// Returns the existing full path or null if not found.
    /// </summary>
    public static string? ResolveCaptureFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        try
        {
            if (File.Exists(filePath))
                return filePath;

            string fileName = Path.GetFileName(filePath);
            if (!string.IsNullOrEmpty(fileName))
            {
                string defaultDirFile = Path.Combine(CaptureManager.DefaultCaptureDirectory, fileName);
                if (File.Exists(defaultDirFile))
                    return defaultDirFile;

                string appCaptures = Path.Combine(AppContext.BaseDirectory, "Captures", fileName);
                if (File.Exists(appCaptures))
                    return appCaptures;
            }

            if (!Path.IsPathRooted(filePath))
            {
                string relApp = Path.Combine(AppContext.BaseDirectory, filePath);
                if (File.Exists(relApp))
                    return relApp;
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Checks whether a capture file referenced by path or filename exists on disk.
    /// </summary>
    public static bool CheckCaptureFileExists(string? filePath) => ResolveCaptureFilePath(filePath) != null;

    /// <summary>
    /// Seeds default Flipper Zero (.sub) files for the built-in presets (Ceiling Fan & Keyfob) into Captures/ if missing.
    /// </summary>
    public static void EnsureBuiltInPresetCaptures()
    {
        var targetDir = CaptureManager.DefaultCaptureDirectory;

        var items = new (string FileName, string Proto, string Code, double Freq, string Description)[]
        {
            ("CeilingFan_Off.sub", "Princeton", "0xCC24C1", 433.92, "Living Room Ceiling Fan - Power / Fan Off"),
            ("CeilingFan_Speed1.sub", "Princeton", "0xCC24C2", 433.92, "Living Room Ceiling Fan - Speed 1 (Low)"),
            ("CeilingFan_Speed2.sub", "Princeton", "0xCC24C4", 433.92, "Living Room Ceiling Fan - Speed 2 (Med)"),
            ("CeilingFan_Speed3.sub", "Princeton", "0xCC24C8", 433.92, "Living Room Ceiling Fan - Speed 3 (High)"),
            ("CeilingFan_Light.sub", "EV1527", "0xA5F01D", 433.92, "Living Room Ceiling Fan - Light Toggle"),
            ("Keyfob_Lock.sub", "NiceFlo", "0xABC", 315.0, "4-Button Vehicle Keyfob - Lock"),
            ("Keyfob_Unlock.sub", "NiceFlo", "0xABD", 315.0, "4-Button Vehicle Keyfob - Unlock"),
            ("Keyfob_Trunk.sub", "NiceFlo", "0xABE", 315.0, "4-Button Vehicle Keyfob - Trunk"),
            ("Keyfob_Panic.sub", "NiceFlo", "0xABF", 315.0, "4-Button Vehicle Keyfob - Panic")
        };

        foreach (var item in items)
        {
            string fullPath = Path.Combine(targetDir, item.FileName);
            if (!File.Exists(fullPath))
            {
                try
                {
                    var sig = SignalGeneratorHelper.PrepareSignal(item.Proto, item.Code);
                    CaptureManager.ExportFlipperSubFileFromAlternating(
                        sig.Timings,
                        item.Freq,
                        description: item.Description,
                        customName: item.FileName,
                        directory: targetDir,
                        isFsk: sig.IsFsk);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TelecommandStudio] Error seeding preset capture {item.FileName}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Ensures that a dragged payload has a backing file in the capture library.
    /// If it is a synthetic protocol preset without a saved file, exports it as a .sub file in Captures/.
    /// </summary>
    public static string EnsurePayloadHasBackingFile(DragTransferPayload payload)
    {
        if (!string.IsNullOrEmpty(payload.FilePath))
            return payload.FilePath;

        try
        {
            string safeName = RemoteFileManager.SanitizeFileName(payload.Title.Replace(" ", "_"));
            string subFileName = $"{safeName}.sub";
            string targetDir = CaptureManager.DefaultCaptureDirectory;
            string fullPath = Path.Combine(targetDir, subFileName);
            if (!File.Exists(fullPath) && payload.TimingsUs != null && payload.TimingsUs.Length > 0)
            {
                CaptureManager.ExportFlipperSubFileFromAlternating(
                    payload.TimingsUs,
                    payload.FrequencyMHz ?? 433.92,
                    description: $"Generated preset signal {payload.Title}",
                    customName: subFileName,
                    directory: targetDir,
                    isFsk: payload.IsFsk,
                    fskDeviationKHz: payload.FskDeviationKHz,
                    invertFsk: payload.InvertFsk);
            }
            payload.FilePath = fullPath;
            return fullPath;
        }
        catch
        {
            return payload.SourceFileName ?? payload.Title;
        }
    }

    /// <summary>
    /// Validates the existence of any capture files referenced by buttons in the given remote.
    /// When missing, marks the button with HasMissingCapture = true and changes its color accent to red (#ef4444).
    /// When found, dynamically loads the alternating timings and modulation info from the capture file.
    /// </summary>
    /// <returns>The total number of buttons with missing capture files.</returns>
    public int ValidateRemoteCaptureFiles(VirtualRemote? remote = null)
    {
        var target = remote ?? ActiveRemote;
        if (target == null) return 0;

        int missingButtonsCount = 0;
        foreach (var btn in GetAllButtons(target))
        {
            btn.MissingCaptureFiles.Clear();
            bool buttonHasMissing = false;

            foreach (var action in btn.Actions)
            {
                if (action.ActionType == RemoteActionType.TransmitSignal && action.IsDeviceSignal)
                {
                    if (!ResolveDeviceAction(action))
                    {
                        buttonHasMissing = true;
                        string name = Path.GetFileName(action.DeviceFile) ?? "Device";
                        if (!btn.MissingCaptureFiles.Contains(name))
                            btn.MissingCaptureFiles.Add(name);
                    }
                }
                else if (action.ActionType == RemoteActionType.TransmitSignal)
                {
                    string? resolvedPath = ResolveCaptureFilePath(action.SourceFilePath);
                    bool exists = resolvedPath != null;
                    action.IsMissingFile = !exists;

                    if (!exists)
                    {
                        action.TimingsUs = Array.Empty<int>();
                        buttonHasMissing = true;
                        string fileName = !string.IsNullOrWhiteSpace(action.SourceFilePath)
                            ? Path.GetFileName(action.SourceFilePath)
                            : "Missing capture reference";
                        if (!btn.MissingCaptureFiles.Contains(fileName))
                        {
                            btn.MissingCaptureFiles.Add(fileName);
                        }
                    }
                    else
                    {
                        try
                        {
                            if (resolvedPath!.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                            {
                                var sub = CaptureManager.ImportFlipperSubFile(resolvedPath);
                                action.TimingsUs = sub.AlternatingTimingsUs;
                                action.IsFsk = sub.IsFsk;
                                if (sub.FskDeviationKHz > 0)
                                    action.FskDeviationKHz = sub.FskDeviationKHz;
                                action.InvertFsk = sub.InvertFsk;
                                if (!action.FrequencyMHz.HasValue && sub.FrequencyMHz > 0)
                                    action.FrequencyMHz = sub.FrequencyMHz;
                            }
                            else if (resolvedPath.EndsWith(".cs8", StringComparison.OrdinalIgnoreCase) ||
                                     resolvedPath.EndsWith(".iq", StringComparison.OrdinalIgnoreCase))
                            {
                                var meta = CaptureManager.TryLoadMetadata(resolvedPath);
                                if (!action.FrequencyMHz.HasValue && meta != null && meta.CenterFrequencyMHz > 0)
                                    action.FrequencyMHz = meta.CenterFrequencyMHz;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[TelecommandStudio] Error reading timings from {resolvedPath}: {ex.Message}");
                        }
                    }
                }
                else
                {
                    action.IsMissingFile = false;
                }
            }

            btn.HasMissingCapture = buttonHasMissing;
            if (buttonHasMissing)
            {
                btn.ColorAccent = "#ef4444"; // Red
                missingButtonsCount++;
            }
        }

        return missingButtonsCount;
    }

    /// <summary>
    /// Synthesizes a device step from its .device file and the current protocol definition, filling its timings,
    /// modulation and editable fields. On failure the step is marked missing with the reason in SynthesisError.
    /// </summary>
    public static bool ResolveDeviceAction(RemoteActionBlock action)
    {
        action.SynthesisError = null;
        // JSON rebuilds the dictionary with the default comparer; field names are case-insensitive
        if (action.FieldOverrides != null && action.FieldOverrides.Comparer != StringComparer.OrdinalIgnoreCase)
            action.FieldOverrides = new Dictionary<string, string>(action.FieldOverrides, StringComparer.OrdinalIgnoreCase);
        string? path = DeviceFileManager.ResolvePath(action.DeviceFile);
        var device = path != null ? DeviceFileManager.Load(path) : null;
        action.Device = device;

        DeviceResolution result = device == null
            ? DeviceResolution.Fail($"Device file '{Path.GetFileName(action.DeviceFile)}' not found.")
            : DeviceSignalResolver.Resolve(device, action.FieldOverrides);

        if (device != null)
        {
            action.IsFsk = device.IsFsk;
            action.FskDeviationKHz = device.FskDeviationKHz > 0 ? device.FskDeviationKHz : 30.0;
            action.InvertFsk = device.InvertFsk;
            action.ProtocolName = device.PresetId;
            if (!action.FrequencyMHz.HasValue && device.FrequencyMHz > 0)
                action.FrequencyMHz = device.FrequencyMHz;
        }

        if (!result.Success)
        {
            action.SynthesisError = result.Error;
            action.IsMissingFile = true;
            action.TimingsUs = Array.Empty<int>();
            action.ResolvedHex = null;
            // Keep the last good field editors so the button can still be fixed from the inspector
            if (result.Dissection != null)
                action.DeviceFields = result.Dissection.Fields.Where(f => !f.IsChecksumField).ToList();
            return false;
        }

        action.IsMissingFile = false;
        action.TimingsUs = result.Timings;
        action.ResolvedHex = result.Hex;
        action.PayloadCode = result.Bits.Length <= 64 ? Convert.ToUInt64(result.Bits, 2) : null;
        action.DeviceFields = result.Dissection?.Fields.Where(f => !f.IsChecksumField).ToList()
            ?? (IReadOnlyList<RadioSignal.Protocols.DissectedFieldValue>)Array.Empty<RadioSignal.Protocols.DissectedFieldValue>();
        return true;
    }

    /// <summary>
    /// Re-synthesizes one edited device step and refreshes its button's missing state.
    /// </summary>
    public void ResynthesizeDeviceAction(VirtualRemoteButton button, RemoteActionBlock action)
    {
        ResolveDeviceAction(action);
        RefreshButtonMissingState(button);
        OnActiveRemoteChanged?.Invoke();
    }

    /// <summary>Re-synthesizes every device step in the open remote, e.g. after a .device file was saved.</summary>
    public void RefreshDeviceActions()
    {
        foreach (var btn in GetAllButtons(ActiveRemote))
        {
            if (!btn.Actions.Any(a => a.IsDeviceSignal)) continue;
            foreach (var a in btn.Actions.Where(a => a.IsDeviceSignal))
                ResolveDeviceAction(a);
            RefreshButtonMissingState(btn);
        }
        OnActiveRemoteChanged?.Invoke();
    }

    private static void RefreshButtonMissingState(VirtualRemoteButton btn)
    {
        btn.MissingCaptureFiles.Clear();
        foreach (var a in btn.Actions.Where(a => a.ActionType == RemoteActionType.TransmitSignal && a.IsMissingFile))
        {
            string name = Path.GetFileName(a.IsDeviceSignal ? a.DeviceFile : a.SourceFilePath) ?? "Missing capture reference";
            if (!btn.MissingCaptureFiles.Contains(name))
                btn.MissingCaptureFiles.Add(name);
        }
        btn.HasMissingCapture = btn.MissingCaptureFiles.Count > 0;
        if (btn.HasMissingCapture)
            btn.ColorAccent = "#ef4444";
    }

    /// <summary>The library entry for a .device file, with its default button's timings for Quick TX and Inspect.</summary>
    private static DragTransferPayload BuildDevicePayload(RemoteDevice device)
    {
        var resolved = DeviceSignalResolver.Resolve(device, null);
        string layout = string.IsNullOrWhiteSpace(device.FieldLayout) ? string.Empty : $" · {device.FieldLayout}";
        return new DragTransferPayload
        {
            ItemType = DragItemType.LibrarySignal,
            Title = device.Name,
            SourceFileName = Path.GetFileName(device.FilePath),
            FilePath = device.FilePath,
            FileFormat = "device",
            Device = device,
            FrequencyMHz = device.FrequencyMHz,
            ProtocolName = device.PresetId + layout,
            FieldLayout = device.FieldLayout,
            TimingsUs = resolved.Timings,
            IsFsk = device.IsFsk,
            FskDeviationKHz = device.FskDeviationKHz > 0 ? device.FskDeviationKHz : 30.0,
            InvertFsk = device.InvertFsk,
            DefaultRepeats = 1,
            CreatedAt = device.CreatedAt,
            GeneratorOptions = resolved.Success ? BuildDeviceGeneratorOptions(device, resolved.Bits) : null
        };
    }

    /// <summary>
    /// A library-style payload for one device step, with that button's field overrides applied,
    /// so the pill's Edit (Signal Generator) and Inspect (waveform) act on what this step actually sends.
    /// </summary>
    public DragTransferPayload? BuildDeviceActionPayload(RemoteActionBlock act)
    {
        if (act.Device == null) return null;
        var resolved = DeviceSignalResolver.Resolve(act.Device, act.FieldOverrides);
        if (!resolved.Success) return null;
        var payload = BuildDevicePayload(act.Device);
        payload.TimingsUs = resolved.Timings;
        payload.GeneratorOptions = BuildDeviceGeneratorOptions(act.Device, resolved.Bits);
        return payload;
    }

    /// <summary>Signal Generator recipe for a device, so Edit loads it with its layout and shared field values.</summary>
    private static TcGeneratorMetadata? BuildDeviceGeneratorOptions(RemoteDevice device, string bits)
    {
        var preset = SignalGeneratorHelper.FindPreset(device.PresetId);
        if (preset == null) return null;
        return new TcGeneratorMetadata
        {
            PresetId = preset.Id,
            FrequencyMHz = device.FrequencyMHz,
            IsFsk = device.IsFsk,
            FskDeviationKHz = device.FskDeviationKHz,
            InvertFsk = device.InvertFsk,
            SyncMarkUs = preset.SyncMarkUs,
            SyncSpaceUs = preset.SyncSpaceUs,
            Bit0MarkUs = preset.Bit0MarkUs,
            Bit0SpaceUs = preset.Bit0SpaceUs,
            Bit1MarkUs = preset.Bit1MarkUs,
            Bit1SpaceUs = preset.Bit1SpaceUs,
            TrailingGapUs = preset.TrailingGapUs,
            PilotMarkUs = preset.PilotMarkUs,
            PilotSpaceUs = preset.PilotSpaceUs,
            CodeFormat = "FIELDS",
            CodeInput = SignalGeneratorHelper.BinaryToHex(bits),
            BitLength = bits.Length,
            CustomFileName = device.Name,
            Repeats = 1
        };
    }

    /// <summary>
    /// The step a library signal becomes when dropped on a button. A device drop starts with the device's
    /// own button-field value as this button's override, ready to change in the inspector.
    /// </summary>
    private static RemoteActionBlock CreateActionFromPayload(DragTransferPayload payload)
    {
        if (payload.FileFormat == "device" && payload.Device != null)
        {
            var device = payload.Device;
            string? buttonValue = !string.IsNullOrWhiteSpace(device.ButtonField) &&
                                  device.SharedFields.TryGetValue(device.ButtonField, out var shared) ? shared : null;
            return CreateDeviceAction(device, Path.GetFileName(payload.FilePath), buttonValue, payload.DefaultRepeats);
        }

        string backingPath = EnsurePayloadHasBackingFile(payload);
        return new RemoteActionBlock
        {
            Label = payload.Title,
            SourceFilePath = Path.GetFileName(backingPath),
            FrequencyMHz = payload.FrequencyMHz,
            ProtocolName = payload.ProtocolName,
            PayloadCode = payload.PayloadCode,
            TimingsUs = payload.TimingsUs,
            IsFsk = payload.IsFsk,
            FskDeviationKHz = payload.FskDeviationKHz,
            InvertFsk = payload.InvertFsk,
            RepeatCount = payload.DefaultRepeats,
            InterBurstGapMs = 0
        };
    }

    /// <summary>A synthesized device step that sets the device's button field to <paramref name="buttonValue"/> (when given).</summary>
    private static RemoteActionBlock CreateDeviceAction(RemoteDevice device, string? deviceFileName, string? buttonValue, int repeats)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string label = device.Name;
        if (!string.IsNullOrWhiteSpace(device.ButtonField) && !string.IsNullOrWhiteSpace(buttonValue))
        {
            overrides[device.ButtonField] = buttonValue;
            label = $"{device.Name}: {buttonValue}";
        }

        var action = new RemoteActionBlock
        {
            Label = label,
            DeviceFile = deviceFileName,
            FieldOverrides = overrides,
            RepeatCount = repeats,
            InterBurstGapMs = 0
        };
        ResolveDeviceAction(action);
        return action;
    }

    // --- Remotes and groups built from a device -------------------------------------------------

    /// <summary>Most columns a device's buttons are laid out in (fewer when the device has fewer buttons).</summary>
    public const int DeviceLayoutColumns = 4;

    /// <summary>The widest canvas a remote can have (see <see cref="SetCanvasColumns"/>).</summary>
    public const int MaxCanvasColumns = 12;

    /// <summary>
    /// One button per value of the device's button enum, laid out left to right in <paramref name="columns"/> columns
    /// (grid positions start at 1). Each button has one device step that overrides only the button field.
    /// </summary>
    public static List<VirtualRemoteButton> BuildDeviceButtons(RemoteDevice device, string deviceFileName,
                                                               IReadOnlyList<DeviceButtonValue> values, int columns, int repeats = 1)
    {
        columns = Math.Max(1, columns);
        var buttons = new List<VirtualRemoteButton>(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            var btn = new VirtualRemoteButton
            {
                Label = values[i].Label,
                GridX = i % columns + 1,
                GridY = i / columns + 1,
                Width = 1,
                Height = 1,
                Actions = { CreateDeviceAction(device, deviceFileName, values[i].OverrideValue, repeats) }
            };
            RefreshButtonMissingState(btn);
            buttons.Add(btn);
        }
        return buttons;
    }

    /// <summary>Why a device can't become a remote or button group (its button field isn't a named enum), or null when it can.</summary>
    public static string? GetDeviceRemoteError(DragTransferPayload? payload) =>
        payload?.Device is not { } device ? "Not a device." : DeviceSignalResolver.GetButtonValues(device).Error;

    /// <summary>
    /// A new, unsaved remote with one button per chosen value of the device's button enum (all values when
    /// <paramref name="selected"/> is null), filling <paramref name="columns"/> columns left to right.
    /// Returns null (with a toast) when the device's button field isn't a named enum or nothing was chosen.
    /// </summary>
    public VirtualRemote? CreateRemoteFromDevice(DragTransferPayload payload, IReadOnlyList<DeviceButtonValue>? selected = null,
                                                 int? columns = null, string? remoteName = null)
    {
        if (!TryGetDeviceButtonValues(payload, selected, out var device, out var values))
            return null;

        int cols = Math.Clamp(columns ?? Math.Min(DeviceLayoutColumns, values.Count), 1, MaxCanvasColumns);
        var remote = CreateBlankRemote();
        remote.Name = string.IsNullOrWhiteSpace(remoteName) ? RemoteFileManager.GetNextAvailableRemoteName(device.Name) : remoteName.Trim();
        remote.CanvasColumns = Math.Max(3, cols);
        if (device.FrequencyMHz > 0)
            remote.DefaultFrequencyMHz = device.FrequencyMHz;
        remote.Buttons = BuildDeviceButtons(device, Path.GetFileName(payload.FilePath!), values, cols, Math.Max(1, payload.DefaultRepeats));

        SetActiveRemote(remote, filePath: null);
        MarkAsUnsaved();
        int missing = remote.Buttons.Count(b => b.HasMissingCapture);
        ShowToast(missing > 0
            ? $"Created '{remote.Name}' with {remote.Buttons.Count} buttons; {missing} could not be synthesized and are marked red. Click Save to keep it."
            : $"Created '{remote.Name}' with {remote.Buttons.Count} buttons. Click Save to keep it.");
        return remote;
    }

    /// <summary>
    /// Adds the device to the open remote as a button group, one button per chosen value of its button enum (all
    /// values when <paramref name="selected"/> is null), <paramref name="columns"/> wide (at most the canvas width),
    /// placed in the first rows below everything already on the canvas. Returns null (with a toast) when it can't.
    /// </summary>
    public VirtualRemoteGroup? AddDeviceGroupToActiveRemote(DragTransferPayload payload, IReadOnlyList<DeviceButtonValue>? selected = null,
                                                            int? columns = null, string? groupName = null)
    {
        if (!TryGetDeviceButtonValues(payload, selected, out var device, out var values))
            return null;

        int width = Math.Clamp(columns ?? Math.Min(DeviceLayoutColumns, values.Count), 1, Math.Max(1, ActiveRemote.CanvasColumns));
        int bottom = 0;
        foreach (var b in ActiveRemote.Buttons) bottom = Math.Max(bottom, b.GridY + b.Height - 1);
        foreach (var g in ActiveRemote.Groups) bottom = Math.Max(bottom, g.GridY + g.Height - 1);

        var buttons = BuildDeviceButtons(device, Path.GetFileName(payload.FilePath!), values, width, Math.Max(1, payload.DefaultRepeats));
        var group = new VirtualRemoteGroup
        {
            Name = string.IsNullOrWhiteSpace(groupName) ? device.Name : groupName.Trim(),
            ColorAccent = "#38bdf8",
            GridX = 1,
            GridY = bottom + 1,
            Width = width,
            Columns = width,
            Height = buttons.Max(b => b.GridY),
            Buttons = buttons
        };

        if (ActiveRemote.Buttons.Count == 0 && ActiveRemote.Groups.Count == 0 && device.FrequencyMHz > 0)
            ActiveRemote.DefaultFrequencyMHz = device.FrequencyMHz;

        ActiveRemote.Groups.Add(group);
        SelectedButton = buttons.FirstOrDefault();
        OnActiveRemoteChanged?.Invoke();
        int missing = buttons.Count(b => b.HasMissingCapture);
        ShowToast(missing > 0
            ? $"Added '{group.Name}' group with {buttons.Count} buttons; {missing} could not be synthesized and are marked red."
            : $"Added '{group.Name}' group with {buttons.Count} buttons.");
        return group;
    }

    private bool TryGetDeviceButtonValues(DragTransferPayload payload, IReadOnlyList<DeviceButtonValue>? selected,
                                          out RemoteDevice device, out IReadOnlyList<DeviceButtonValue> values)
    {
        device = payload.Device!;
        values = Array.Empty<DeviceButtonValue>();
        if (payload.Device == null || string.IsNullOrWhiteSpace(payload.FilePath))
        {
            ShowToast("Only a saved device can build a remote.");
            return false;
        }

        var (buttons, error) = DeviceSignalResolver.GetButtonValues(payload.Device);
        if (error != null)
        {
            ShowToast(error);
            return false;
        }

        // Only the chosen values that the device still has, in the enum's order
        values = selected == null
            ? buttons
            : buttons.Where(b => selected.Any(s => string.Equals(s.Key, b.Key, StringComparison.OrdinalIgnoreCase))).ToList();
        if (values.Count == 0)
        {
            ShowToast("No buttons were chosen.");
            return false;
        }
        return true;
    }

    private static string GetDroppedButtonLabel(DragTransferPayload payload) =>
        payload.FileFormat == "device"
            ? payload.Title
            : !string.IsNullOrEmpty(payload.SourceFileName) ? Path.GetFileNameWithoutExtension(payload.SourceFileName) : payload.Title;

    /// <summary>
    /// A capture was renamed from the studio's signal library. Like Capture Vault, every saved remote that
    /// refers to it is rewritten on disk, and the open remote is updated in memory the same way. When the open
    /// remote had no unsaved changes it stays clean, since its saved file was rewritten to match.
    /// Returns how many saved remote files were updated.
    /// </summary>
    public int NotifyFileRenamed(string oldPath, string newPath)
    {
        bool wasClean = !HasUnsavedChanges;

        int updatedRemotes = 0;
        try
        {
            updatedRemotes = CaptureReferenceService.UpdateReferencesOnRename(oldPath, newPath);
        }
        catch (Exception ex)
        {
            ShowToast($"Renamed to {Path.GetFileName(newPath)}, but remotes couldn't be updated: {ex.Message}");
        }

        CaptureReferenceService.RetargetReferences(ActiveRemote, oldPath, newPath);
        if (wasClean)
            _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);

        ValidateRemoteCaptureFiles(ActiveRemote);
        OnActiveRemoteChanged?.Invoke();
        return updatedRemotes;
    }

    public DragTransferPayload? ActiveDragPayload
    {
        get => _activeDragPayload;
        set => _activeDragPayload = value;
    }

    public TelecommandStudioService(RadioPipeline radio, ToastService? toast = null, TelecommandWebhookService? webhooks = null)
    {
        _radio = radio;
        _toast = toast;
        _webhooks = webhooks;
        if (_webhooks != null)
            _webhooks.OnLog += AddLogEntry; // webhook transmissions show up in the open studio's TX log
        ActiveRemote = CreateCeilingFanPreset();
        EnsureGridLayout(ActiveRemote);
        ValidateRemoteCaptureFiles(ActiveRemote);
        SelectedButton = GetAllButtons().FirstOrDefault();
        _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
    }

    public void ShowToast(string message) => _toast?.Show(message);

    public void Dispose()
    {
        if (_webhooks != null)
            _webhooks.OnLog -= AddLogEntry;
    }

    public async Task LoadAvailableSignalsAsync()
    {
        AvailableSignals.Clear();

        // 1. Synthetic protocol presets
        var presets = new (string Proto, string Code, bool isFsk, double Freq)[]
        {
            ("Princeton", "0xCC24C1", false, 433.92),
            ("Princeton", "0xCC24C2", false, 433.92),
            ("Princeton", "0xCC24C4", false, 433.92),
            ("EV1527", "0xA5F01D", false, 433.92),
            ("NiceFlo", "0xABC", false, 315.00),
            ("NiceFlo", "0xABD", false, 315.00),
            ("FSK_Manchester", "0xA5C30F", true, 433.92),
            ("FSK_NRZ", "0xDEADBEEF", true, 433.92),
            ("FSK_CAME", "0xBB8", true, 433.92)
        };

        foreach (var p in presets)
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
                DefaultRepeats = 1
            });
        }

        // 2. Saved capture files (.sub, .cs8, .iq) from Captures directory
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
                        ProtocolName = sub.IsFsk ? "Flipper (FSK)" : "Flipper (OOK)",
                        TimingsUs = sub.AlternatingTimingsUs,
                        IsFsk = sub.IsFsk,
                        FskDeviationKHz = sub.FskDeviationKHz > 0 ? sub.FskDeviationKHz : 30.0,
                        InvertFsk = sub.InvertFsk,
                        DefaultRepeats = 1,
                        GeneratorOptions = meta?.GeneratorOptions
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
                        DefaultRepeats = 1
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TelecommandStudio] Error loading saved captures: {ex.Message}");
        }

        // 3. Devices (.device): buttons synthesized from protocol fields
        try
        {
            var devices = await Task.Run(() => DeviceFileManager.ListDevices());
            foreach (var device in devices)
                AvailableSignals.Add(BuildDevicePayload(device));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TelecommandStudio] Error loading devices: {ex.Message}");
        }

        OnActiveRemoteChanged?.Invoke();
    }

    public async Task TriggerButtonTransmitAsync(VirtualRemoteButton button)
    {
        if (TransmittingButtonId != null) return;

        TransmittingButtonId = button.Id;
        ActiveStepProgress = "Initiating...";
        OnTransmissionStateChanged?.Invoke();

        try
        {
            await ExecuteButtonSequenceAsync(
                ActiveRemote,
                button,
                progressText =>
                {
                    ActiveStepProgress = progressText;
                    OnTransmissionStateChanged?.Invoke();
                });
        }
        finally
        {
            TransmittingButtonId = null;
            ActiveStepProgress = string.Empty;
            OnTransmissionStateChanged?.Invoke();
        }
    }

    public async Task TriggerButtonAsync(VirtualRemoteButton button)
    {
        switch (button.Mode)
        {
            case TelecommandButtonMode.ClickAndToggle:
                await ToggleTransmissionAsync(button);
                break;
            case TelecommandButtonMode.ClickAndHold:
            case TelecommandButtonMode.Click:
            default:
                await TriggerButtonTransmitAsync(button);
                break;
        }
    }

    public void StopContinuousTransmission()
    {
        CancellationTokenSource? cts;
        lock (_continuousTxLock)
            cts = _continuousTxCts;
        CancelQuietly(cts);
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch { } // it may just have ended by itself
    }

    /// <summary>Makes <paramref name="button"/> the held / toggled transmission, stopping the one it replaces.</summary>
    private CancellationTokenSource BeginContinuousTransmission(VirtualRemoteButton button, string progress)
    {
        var cts = new CancellationTokenSource();
        CancellationTokenSource? replaced;
        lock (_continuousTxLock)
        {
            replaced = _continuousTxCts;
            _continuousTxCts = cts;
            ActiveContinuousButtonId = button.Id;
            TransmittingButtonId = button.Id;
            ActiveStepProgress = progress;
        }
        CancelQuietly(replaced);
        return cts;
    }

    /// <summary>Clears the state of a transmission that ended; false when another has already taken its place.</summary>
    private bool EndContinuousTransmission(CancellationTokenSource cts)
    {
        lock (_continuousTxLock)
        {
            if (_continuousTxCts != cts) return false;
            _continuousTxCts = null;
            ActiveContinuousButtonId = null;
            TransmittingButtonId = null;
            ActiveStepProgress = string.Empty;
            return true;
        }
    }

    public Task StartHoldTransmissionAsync(VirtualRemoteButton button)
    {
        if (TransmittingButtonId != null)
        {
            if (ActiveContinuousButtonId == button.Id) return Task.CompletedTask;
            StopContinuousTransmission();
        }

        var cts = BeginContinuousTransmission(button, "Streaming (Hold)...");
        OnTransmissionStateChanged?.Invoke();

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteButtonSequenceAsync(
                    ActiveRemote,
                    button,
                    progressText =>
                    {
                        ActiveStepProgress = $"{progressText} (Hold)";
                        OnTransmissionStateChanged?.Invoke();
                    },
                    cts.Token,
                    loopUntilCancelled: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelecommandStudio] Hold stream error: {ex.Message}");
            }
            finally
            {
                if (EndContinuousTransmission(cts))
                    OnTransmissionStateChanged?.Invoke();
                cts.Dispose();
            }
        });

        return Task.CompletedTask;
    }

    public Task ToggleTransmissionAsync(VirtualRemoteButton button)
    {
        if (ActiveContinuousButtonId == button.Id)
        {
            StopContinuousTransmission();
            return Task.CompletedTask;
        }

        if (_continuousTxCts != null)
        {
            StopContinuousTransmission();
        }
        else if (TransmittingButtonId != null)
        {
            return Task.CompletedTask;
        }

        var cts = BeginContinuousTransmission(button, "Streaming (Toggle ON)...");
        OnTransmissionStateChanged?.Invoke();

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteButtonSequenceAsync(
                    ActiveRemote,
                    button,
                    progressText =>
                    {
                        ActiveStepProgress = $"{progressText} (Toggle ON)";
                        OnTransmissionStateChanged?.Invoke();
                    },
                    cts.Token,
                    loopUntilCancelled: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelecommandStudio] Toggle stream error: {ex.Message}");
            }
            finally
            {
                if (EndContinuousTransmission(cts))
                    OnTransmissionStateChanged?.Invoke();
                cts.Dispose();
            }
        });

        return Task.CompletedTask;
    }

    // Prepared raw-replay buffers keyed by capture path + last write time, so held / repeated presses skip re-processing
    private readonly Dictionary<string, (DateTime WrittenUtc, byte[] Iq)> _rawReplayCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rawReplayCacheLock = new();

    /// <summary>
    /// Loads a .cs8 capture as a replay-ready I/Q buffer: trimmed to its burst (±2 ms), DC removed, noise squelched and
    /// level-normalized. Returns an error message instead when the capture cannot be replayed.
    /// </summary>
    /// <summary>
    /// Burst length of a raw capture's trimmed replay buffer, or null if it hasn't been prepared (transmitted) yet.
    /// Cheap enough to call while rendering: it only checks the cache, never reads the capture.
    /// </summary>
    public double? TryGetCachedRawReplayDurationMs(string? sourceFilePath)
    {
        string? cs8Path = ResolveCaptureFilePath(sourceFilePath);
        if (cs8Path == null) return null;
        lock (_rawReplayCacheLock)
        {
            if (_rawReplayCache.TryGetValue(cs8Path, out var cached))
                return cached.Iq.Length / 2 / (RawIqReplayBuilder.TxSampleRateMHz * 1000.0);
        }
        return null;
    }

    public (byte[]? Iq, string? Error) GetRawReplayIq(string cs8Path)
    {
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(cs8Path);
            lock (_rawReplayCacheLock)
            {
                if (_rawReplayCache.TryGetValue(cs8Path, out var cached) && cached.WrittenUtc == written)
                    return (cached.Iq, null);
            }

            var meta = CaptureManager.TryLoadMetadata(cs8Path);
            if (meta == null)
                return (null, "no .json metadata (sample rate unknown)");
            if (Math.Abs(meta.SampleRateMHz - RawIqReplayBuilder.TxSampleRateMHz) > 1e-6)
                return (null, $"recorded at {meta.SampleRateMHz:0.###} MSPS, replay needs {RawIqReplayBuilder.TxSampleRateMHz:0} MSPS");

            byte[] raw = File.ReadAllBytes(cs8Path);
            double durationMs = raw.Length / 2 / (meta.SampleRateMHz * 1000.0);
            var burst = RawIqReplayBuilder.DetectBurst(raw, meta.SampleRateMHz);
            double start = burst is { } b ? Math.Max(0, b.StartMs - 2.0) : 0;
            double end = burst is { } b2 ? Math.Min(durationMs, b2.EndMs + 2.0) : durationMs;
            byte[] iq = RawIqReplayBuilder.Prepare(raw, meta.SampleRateMHz, start, end).IqBytes;

            lock (_rawReplayCacheLock)
            {
                if (_rawReplayCache.Count >= 8) _rawReplayCache.Clear();
                _rawReplayCache[cs8Path] = (written, iq);
            }
            return (iq, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    public async Task QuickTestSignalAsync(DragTransferPayload sig)
    {
        try
        {
            double freq = ActiveRemote.OverrideFrequency
                ? ActiveRemote.DefaultFrequencyMHz
                : (sig.FrequencyMHz ?? ActiveRemote.DefaultFrequencyMHz);

            if (string.Equals(sig.FileFormat, "cs8", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(sig.FilePath))
            {
                string cs8Path = sig.FilePath;
                var (iq, error) = await Task.Run(() => GetRawReplayIq(cs8Path));
                if (iq == null)
                {
                    ShowToast($"Quick TX error: {error}");
                    return;
                }
                await _radio.SetTXVGAGainDb(ActiveRemote.DefaultTxPowerDb)
                    .TransmitRawIq(iq, freq, repeats: 1, enableAmp: ActiveRemote.EnableAmp, label: sig.Title);
                AddLogEntry(new TxLogEntry
                {
                    ButtonName = "[Quick TX]",
                    ActionSummary = $"Raw I/Q replay: {sig.Title}",
                    FrequencyMHz = freq,
                    TotalBursts = 1,
                    IsSimulated = _radio.TxIsLoopback,
                    Status = "Success"
                });
                ShowToast($"Quick TX (raw I/Q): {sig.Title}");
                return;
            }

            await _radio.SetTXVGAGainDb(ActiveRemote.DefaultTxPowerDb)
                .TransmitCode(
                    sig.TimingsUs,
                    FrequencyMHz: freq,
                    isFsk: sig.IsFsk,
                    fskDeviationKHz: sig.FskDeviationKHz,
                    invertFsk: sig.InvertFsk,
                    repeats: sig.DefaultRepeats > 0 ? sig.DefaultRepeats : 10,
                    interBurstGapMs: 0,
                    enableAmp: ActiveRemote.EnableAmp);

            AddLogEntry(new TxLogEntry
            {
                ButtonName = "[Quick TX]",
                ActionSummary = $"Fired single burst: {sig.Title}",
                FrequencyMHz = freq,
                TotalBursts = 5,
                IsSimulated = _radio.TxIsLoopback,
                Status = "Success"
            });
            ShowToast($"Quick TX: {sig.Title}");
        }
        catch (Exception ex)
        {
            ShowToast($"Quick TX error: {ex.Message}");
        }
    }

    public void DropOnCanvas()
    {
        var payload = ActiveDragPayload;
        if (payload?.ItemType == DragItemType.ResizeButton || payload?.ItemType == DragItemType.ResizeGroup)
        {
            ActiveDragPayload = null;
            NotifyRemoteChanged();
            return;
        }

        var (nextX, nextY) = FindNextAvailableCanvasSlot();
        DropOnCanvasSlot(nextX, nextY);
    }

    public (int X, int Y, int Width, int Height)? GetProposedFootprint(int slotX, int slotY)
    {
        var payload = ActiveDragPayload;
        if (payload == null) return null;

        if (payload.ItemType == DragItemType.CanvasGroup && payload.SourceGroup != null)
        {
            int w = Math.Max(1, payload.SourceGroup.Width);
            int h = Math.Max(1, payload.SourceGroup.Height);
            int clampedX = Math.Min(slotX, Math.Max(1, ActiveRemote.CanvasColumns - w + 1));
            int clampedY = Math.Max(1, slotY);
            return (clampedX, clampedY, w, h);
        }

        if (payload.ItemType == DragItemType.ButtonGroupPrimitive)
        {
            int w = Math.Min(4, ActiveRemote.CanvasColumns);
            int h = 1;
            int clampedX = Math.Min(slotX, Math.Max(1, ActiveRemote.CanvasColumns - w + 1));
            int clampedY = Math.Max(1, slotY);
            return (clampedX, clampedY, w, h);
        }

        if (payload.ItemType == DragItemType.ResizeGroup && payload.SourceGroup != null)
        {
            int startX = payload.SourceGroup.GridX;
            int startY = payload.SourceGroup.GridY;
            int targetW = Math.Max(1, slotX - startX + 1);
            int targetH = Math.Max(1, slotY - startY + 1);
            return (startX, startY, targetW, targetH);
        }

        return null;
    }

    public bool DoesFootprintIntersectOtherGroup(int targetX, int targetY, int width, int height, string? excludeGroupId)
    {
        int targetX2 = targetX + width - 1;
        int targetY2 = targetY + height - 1;

        foreach (var g in ActiveRemote.Groups)
        {
            if (!string.IsNullOrEmpty(excludeGroupId) && g.Id == excludeGroupId)
                continue;

            int gX1 = g.GridX;
            int gY1 = g.GridY;
            int gX2 = g.GridX + g.Width - 1;
            int gY2 = g.GridY + g.Height - 1;

            bool overlapX = Math.Max(targetX, gX1) <= Math.Min(targetX2, gX2);
            bool overlapY = Math.Max(targetY, gY1) <= Math.Min(targetY2, gY2);

            if (overlapX && overlapY)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsActiveDragIntersectingGroup(int slotX, int slotY)
    {
        var footprint = GetProposedFootprint(slotX, slotY);
        if (!footprint.HasValue) return false;

        var (x, y, w, h) = footprint.Value;
        string? excludeId = ActiveDragPayload?.SourceGroup?.Id;
        return DoesFootprintIntersectOtherGroup(x, y, w, h, excludeId);
    }

    public bool IsGroupIntersectedByProposedDrag(VirtualRemoteGroup targetGroup, int slotX, int slotY)
    {
        if (ActiveDragPayload == null) return false;
        if (targetGroup.Id == ActiveDragPayload.SourceGroup?.Id) return false;

        var footprint = GetProposedFootprint(slotX, slotY);
        if (!footprint.HasValue) return false;

        var (fx, fy, fw, fh) = footprint.Value;
        int fx2 = fx + fw - 1;
        int fy2 = fy + fh - 1;

        int gx1 = targetGroup.GridX;
        int gy1 = targetGroup.GridY;
        int gx2 = targetGroup.GridX + targetGroup.Width - 1;
        int gy2 = targetGroup.GridY + targetGroup.Height - 1;

        bool overlapX = Math.Max(fx, gx1) <= Math.Min(fx2, gx2);
        bool overlapY = Math.Max(fy, gy1) <= Math.Min(fy2, gy2);

        return overlapX && overlapY;
    }

    public void DropOnCanvasSlot(int slotX, int slotY)
    {
        var payload = ActiveDragPayload;
        if (payload == null) return;

        slotX = Math.Clamp(slotX, 1, ActiveRemote.CanvasColumns);
        slotY = Math.Max(1, slotY);

        if (payload.ItemType == DragItemType.ButtonGroupPrimitive)
        {
            int w = Math.Min(4, ActiveRemote.CanvasColumns);
            int clampedX = Math.Min(slotX, Math.Max(1, ActiveRemote.CanvasColumns - w + 1));

            if (DoesFootprintIntersectOtherGroup(clampedX, slotY, w, 1, null))
            {
                ShowToast("Cannot place button group over another group.");
                ActiveDragPayload = null;
                OnActiveRemoteChanged?.Invoke();
                return;
            }

            var group = new VirtualRemoteGroup
            {
                Name = $"Button Group {ActiveRemote.Groups.Count + 1}",
                ColorAccent = "#38bdf8",
                GridX = clampedX,
                GridY = slotY,
                Width = w,
                Height = 1,
                Columns = w
            };
            AddGroupToActiveRemote(group);
            ShowToast($"Created {group.Name} on canvas at ({clampedX}, {slotY}).");
        }
        else if (payload.ItemType == DragItemType.ButtonPrimitive)
        {
            var occupant = ActiveRemote.Buttons.FirstOrDefault(b => b.GridX == slotX && b.GridY == slotY);
            if (occupant != null)
            {
                var (freeX, freeY) = FindNextAvailableCanvasSlot();
                occupant.GridX = freeX;
                occupant.GridY = freeY;
            }

            var btn = new VirtualRemoteButton
            {
                Label = $"Button {TotalButtonCount + 1}",
                ColorAccent = "#38bdf8",
                GridX = slotX,
                GridY = slotY,
                Width = 1,
                Height = 1
            };
            AddButtonToActiveRemote(btn);
            ShowToast($"Button added to canvas at ({slotX}, {slotY}).");
        }
        else if (payload.ItemType == DragItemType.LibrarySignal)
        {
            if (ActiveRemote.Buttons.Count == 0 && payload.FrequencyMHz.HasValue && payload.FrequencyMHz.Value > 0)
            {
                ActiveRemote.DefaultFrequencyMHz = payload.FrequencyMHz.Value;
            }

            var occupant = ActiveRemote.Buttons.FirstOrDefault(b => b.GridX == slotX && b.GridY == slotY);
            if (occupant != null)
            {
                var (freeX, freeY) = FindNextAvailableCanvasSlot();
                occupant.GridX = freeX;
                occupant.GridY = freeY;
            }

            var btn = new VirtualRemoteButton
            {
                Label = GetDroppedButtonLabel(payload),
                ColorAccent = payload.IsFsk ? "#8b5cf6" : "#38bdf8",
                GridX = slotX,
                GridY = slotY,
                Width = 1,
                Height = 1,
                Actions = new List<RemoteActionBlock> { CreateActionFromPayload(payload) }
            };
            RefreshButtonMissingState(btn);
            AddButtonToActiveRemote(btn);
            string freqInfo = payload.FrequencyMHz.HasValue ? $" ({payload.FrequencyMHz.Value:F2} MHz)" : string.Empty;
            ShowToast($"Created button '{btn.Label}' at ({slotX}, {slotY}){freqInfo}.");
        }
        else if (payload.ItemType == DragItemType.CanvasButton && payload.SourceButton != null)
        {
            var movedBtn = payload.SourceButton;
            bool wasInGroup = !string.IsNullOrEmpty(payload.SourceGroupId) && payload.SourceGroup != null;
            var occupant = ActiveRemote.Buttons.FirstOrDefault(b => b.Id != movedBtn.Id && b.GridX == slotX && b.GridY == slotY);

            if (wasInGroup)
            {
                payload.SourceGroup!.Buttons.Remove(movedBtn);
                if (occupant != null)
                {
                    var (freeX, freeY) = FindNextAvailableCanvasSlot();
                    occupant.GridX = freeX;
                    occupant.GridY = freeY;
                }
                movedBtn.GridX = slotX;
                movedBtn.GridY = slotY;
                ActiveRemote.Buttons.Add(movedBtn);
                ShowToast($"Moved '{movedBtn.Label}' to canvas at ({slotX}, {slotY}).");
            }
            else
            {
                if (occupant != null)
                {
                    int oldX = movedBtn.GridX;
                    int oldY = movedBtn.GridY;
                    occupant.GridX = oldX;
                    occupant.GridY = oldY;
                }
                movedBtn.GridX = slotX;
                movedBtn.GridY = slotY;
                ShowToast($"Moved '{movedBtn.Label}' to ({slotX}, {slotY}).");
            }
            SelectButton(movedBtn);
        }
        else if (payload.ItemType == DragItemType.CanvasGroup && payload.SourceGroup != null)
        {
            var movedGroup = payload.SourceGroup;
            int clampedX = Math.Min(slotX, Math.Max(1, ActiveRemote.CanvasColumns - movedGroup.Width + 1));

            if (DoesFootprintIntersectOtherGroup(clampedX, slotY, movedGroup.Width, movedGroup.Height, movedGroup.Id))
            {
                ShowToast("Cannot place button group over another group.");
                ActiveDragPayload = null;
                OnActiveRemoteChanged?.Invoke();
                return;
            }

            movedGroup.GridX = clampedX;
            movedGroup.GridY = slotY;
            ShowToast($"Moved '{movedGroup.Name}' to ({clampedX}, {slotY}).");
        }
        else if (payload.ItemType == DragItemType.ResizeButton && payload.SourceButton != null)
        {
            var btn = payload.SourceButton;
            int targetW = Math.Max(1, slotX - btn.GridX + 1);
            int targetH = Math.Max(1, slotY - btn.GridY + 1);
            ResizeButton(btn, targetW, targetH, ActiveRemote.CanvasColumns);
            ShowToast($"Resized '{btn.Label}' to {btn.Width}x{btn.Height}.");
        }
        else if (payload.ItemType == DragItemType.ResizeGroup && payload.SourceGroup != null)
        {
            var grp = payload.SourceGroup;
            int targetW = Math.Max(1, slotX - grp.GridX + 1);
            int targetH = Math.Max(1, slotY - grp.GridY + 1);

            if (DoesFootprintIntersectOtherGroup(grp.GridX, grp.GridY, targetW, targetH, grp.Id))
            {
                ShowToast("Cannot expand group over another group.");
                ActiveDragPayload = null;
                OnActiveRemoteChanged?.Invoke();
                return;
            }

            ResizeGroup(grp, targetW, targetH, ActiveRemote.CanvasColumns);
            ShowToast($"Resized '{grp.Name}' to {grp.Width}x{grp.Height}.");
        }

        ActiveDragPayload = null;
        OnActiveRemoteChanged?.Invoke();
    }

    public void DropOnGroup(VirtualRemoteGroup targetGroup, int targetGroupIndex)
    {
        var payload = ActiveDragPayload;
        if (payload == null) return;

        if (payload.ItemType == DragItemType.CanvasGroup || payload.ItemType == DragItemType.ButtonGroupPrimitive)
        {
            if (payload.ItemType == DragItemType.CanvasGroup && payload.SourceGroup?.Id == targetGroup.Id)
            {
                DropOnCanvasSlot(targetGroup.GridX, targetGroup.GridY);
                return;
            }
            ShowToast("Cannot place a button group inside another group.");
            ActiveDragPayload = null;
            return;
        }

        var (nextX, nextY) = FindNextAvailableGroupSlot(targetGroup);
        DropOnGroupSlot(targetGroup, nextX, nextY);
    }

    public void DropOnGroupSlot(VirtualRemoteGroup targetGroup, int slotX, int slotY)
    {
        var payload = ActiveDragPayload;
        if (payload == null) return;

        if (payload.ItemType == DragItemType.CanvasGroup || payload.ItemType == DragItemType.ButtonGroupPrimitive)
        {
            if (payload.ItemType == DragItemType.CanvasGroup && payload.SourceGroup?.Id == targetGroup.Id)
            {
                int targetX = targetGroup.GridX + slotX - 1;
                int targetY = targetGroup.GridY + slotY - 1;
                DropOnCanvasSlot(targetX, targetY);
                return;
            }
            ShowToast("Cannot place a button group inside another group.");
            ActiveDragPayload = null;
            return;
        }

        slotX = Math.Clamp(slotX, 1, targetGroup.Width);
        if (slotY > targetGroup.Height)
        {
            ResizeGroup(targetGroup, targetGroup.Width, slotY, ActiveRemote.CanvasColumns);
        }
        slotY = Math.Max(1, slotY);

        if (payload.ItemType == DragItemType.ButtonPrimitive)
        {
            var occupant = targetGroup.Buttons.FirstOrDefault(b => b.GridX == slotX && b.GridY == slotY);
            if (occupant != null)
            {
                var (freeX, freeY) = FindNextAvailableGroupSlot(targetGroup);
                occupant.GridX = freeX;
                occupant.GridY = freeY;
            }

            var btn = new VirtualRemoteButton
            {
                Label = $"Button {TotalButtonCount + 1}",
                ColorAccent = targetGroup.ColorAccent,
                GridX = slotX,
                GridY = slotY,
                Width = 1,
                Height = 1
            };
            AddButtonToGroup(targetGroup, btn);
            ShowToast($"Added '{btn.Label}' to '{targetGroup.Name}' at ({slotX}, {slotY}).");
        }
        else if (payload.ItemType == DragItemType.LibrarySignal)
        {
            var occupant = targetGroup.Buttons.FirstOrDefault(b => b.GridX == slotX && b.GridY == slotY);
            if (occupant != null)
            {
                var (freeX, freeY) = FindNextAvailableGroupSlot(targetGroup);
                occupant.GridX = freeX;
                occupant.GridY = freeY;
            }

            var btn = new VirtualRemoteButton
            {
                Label = GetDroppedButtonLabel(payload),
                ColorAccent = payload.IsFsk ? "#8b5cf6" : targetGroup.ColorAccent,
                GridX = slotX,
                GridY = slotY,
                Width = 1,
                Height = 1,
                Actions = new List<RemoteActionBlock> { CreateActionFromPayload(payload) }
            };
            RefreshButtonMissingState(btn);
            AddButtonToGroup(targetGroup, btn);
            ShowToast($"Created '{btn.Label}' in '{targetGroup.Name}' at ({slotX}, {slotY}).");
        }
        else if (payload.ItemType == DragItemType.CanvasButton && payload.SourceButton != null)
        {
            var movedBtn = payload.SourceButton;
            bool isSameGroup = payload.SourceGroupId == targetGroup.Id;
            var occupant = targetGroup.Buttons.FirstOrDefault(b => b.Id != movedBtn.Id && b.GridX == slotX && b.GridY == slotY);

            if (isSameGroup)
            {
                if (occupant != null)
                {
                    int oldX = movedBtn.GridX;
                    int oldY = movedBtn.GridY;
                    occupant.GridX = oldX;
                    occupant.GridY = oldY;
                }
                movedBtn.GridX = slotX;
                movedBtn.GridY = slotY;
                ShowToast($"Moved '{movedBtn.Label}' to ({slotX}, {slotY}) in '{targetGroup.Name}'.");
            }
            else
            {
                if (!string.IsNullOrEmpty(payload.SourceGroupId) && payload.SourceGroup != null)
                {
                    payload.SourceGroup.Buttons.Remove(movedBtn);
                }
                else
                {
                    ActiveRemote.Buttons.Remove(movedBtn);
                }

                if (occupant != null)
                {
                    var (freeX, freeY) = FindNextAvailableGroupSlot(targetGroup);
                    occupant.GridX = freeX;
                    occupant.GridY = freeY;
                }

                movedBtn.GridX = slotX;
                movedBtn.GridY = slotY;
                targetGroup.Buttons.Add(movedBtn);
                ShowToast($"Moved '{movedBtn.Label}' into '{targetGroup.Name}' at ({slotX}, {slotY}).");
            }
            SelectButton(movedBtn);
        }
        else if (payload.ItemType == DragItemType.ResizeButton && payload.SourceButton != null)
        {
            var btn = payload.SourceButton;
            int targetW = Math.Max(1, slotX - btn.GridX + 1);
            int targetH = Math.Max(1, slotY - btn.GridY + 1);
            ResizeButton(btn, targetW, targetH, targetGroup.Width);
            ShowToast($"Resized '{btn.Label}' to {btn.Width}x{btn.Height}.");
        }
        else if (payload.ItemType == DragItemType.ResizeGroup && payload.SourceGroup != null)
        {
            var grp = payload.SourceGroup;
            if (grp.Id == targetGroup.Id)
            {
                int targetW = Math.Max(1, slotX);
                int targetH = Math.Max(1, slotY);
                ResizeGroup(grp, targetW, targetH, ActiveRemote.CanvasColumns);
                ShowToast($"Resized '{grp.Name}' to {grp.Width}x{grp.Height}.");
            }
        }

        ActiveDragPayload = null;
        OnActiveRemoteChanged?.Invoke();
    }

    public void DropGroupOnCanvasSlot(VirtualRemoteGroup group, int slotX, int slotY)
    {
        if (group == null) return;
        int clampedX = Math.Min(slotX, Math.Max(1, ActiveRemote.CanvasColumns - group.Width + 1));
        group.GridX = clampedX;
        group.GridY = Math.Max(1, slotY);
        OnActiveRemoteChanged?.Invoke();
    }

    public void ResizeButton(VirtualRemoteButton button, int width, int height, int maxCols = 6)
    {
        if (button == null) return;
        button.Width = Math.Clamp(width, 1, Math.Max(1, maxCols - button.GridX + 1));
        button.Height = Math.Clamp(height, 1, 6);
        NotifyRemoteChanged();
    }

    public void ResizeGroup(VirtualRemoteGroup group, int width, int height, int maxCols = 6)
    {
        if (group == null) return;
        group.Width = Math.Clamp(width, 1, Math.Max(1, maxCols - group.GridX + 1));
        group.Height = Math.Clamp(height, 1, 10);
        group.Columns = group.Width; // 1:1 sync: internal columns matches group width

        // Clamp child buttons so they stay within group boundaries (1..group.Width, 1..group.Height)
        foreach (var b in group.Buttons)
        {
            if (b.GridX + b.Width - 1 > group.Width)
            {
                if (b.GridX > group.Width) b.GridX = Math.Max(1, group.Width - b.Width + 1);
                b.Width = Math.Min(b.Width, group.Width - b.GridX + 1);
            }
            if (b.GridY + b.Height - 1 > group.Height)
            {
                if (b.GridY > group.Height) b.GridY = Math.Max(1, group.Height - b.Height + 1);
                b.Height = Math.Min(b.Height, group.Height - b.GridY + 1);
            }
        }

        NotifyRemoteChanged();
    }

    public void SetCanvasColumns(int cols)
    {
        ActiveRemote.CanvasColumns = Math.Clamp(cols, 1, 12);
        foreach (var b in ActiveRemote.Buttons)
        {
            if (b.GridX + b.Width - 1 > ActiveRemote.CanvasColumns)
            {
                if (b.GridX > ActiveRemote.CanvasColumns) b.GridX = 1;
                b.Width = Math.Min(b.Width, ActiveRemote.CanvasColumns - b.GridX + 1);
            }
        }
        foreach (var g in ActiveRemote.Groups)
        {
            if (g.GridX + g.Width - 1 > ActiveRemote.CanvasColumns)
            {
                if (g.GridX > ActiveRemote.CanvasColumns) g.GridX = 1;
                g.Width = Math.Min(g.Width, ActiveRemote.CanvasColumns - g.GridX + 1);
            }
        }
        NotifyRemoteChanged();
    }

    public void ToggleGridGuides()
    {
        ActiveRemote.ShowGridGuides = !ActiveRemote.ShowGridGuides;
        NotifyRemoteChanged();
    }

    public void CompactCanvasGrid()
    {
        int maxRow = 1;
        foreach (var b in ActiveRemote.Buttons) maxRow = Math.Max(maxRow, b.GridY + b.Height - 1);
        foreach (var g in ActiveRemote.Groups) maxRow = Math.Max(maxRow, g.GridY + g.Height - 1);

        for (int y = 1; y <= maxRow; y++)
        {
            bool hasItem = ActiveRemote.Buttons.Any(b => b.GridY <= y && b.GridY + b.Height - 1 >= y) ||
                           ActiveRemote.Groups.Any(g => g.GridY <= y && g.GridY + g.Height - 1 >= y);

            if (!hasItem)
            {
                foreach (var b in ActiveRemote.Buttons.Where(b => b.GridY > y)) b.GridY--;
                foreach (var g in ActiveRemote.Groups.Where(g => g.GridY > y)) g.GridY--;
                maxRow--;
                y--;
            }
        }
        NotifyRemoteChanged();
        ShowToast("Compacted canvas layout.");
    }

    public void CompactGroupGrid(VirtualRemoteGroup group)
    {
        if (group == null || group.Buttons.Count == 0) return;

        int maxRow = 1;
        foreach (var b in group.Buttons) maxRow = Math.Max(maxRow, b.GridY + b.Height - 1);

        for (int y = 1; y <= maxRow; y++)
        {
            bool hasItem = group.Buttons.Any(b => b.GridY <= y && b.GridY + b.Height - 1 >= y);
            if (!hasItem)
            {
                foreach (var b in group.Buttons.Where(b => b.GridY > y)) b.GridY--;
                maxRow--;
                y--;
            }
        }
        group.Height = Math.Max(1, maxRow);
        NotifyRemoteChanged();
        ShowToast($"Compacted '{group.Name}' layout.");
    }

    public (int X, int Y) FindNextAvailableCanvasSlot(int width = 1, int height = 1)
    {
        var occupied = new HashSet<(int X, int Y)>();
        foreach (var g in ActiveRemote.Groups)
        {
            for (int dx = 0; dx < g.Width; dx++)
                for (int dy = 0; dy < g.Height; dy++)
                    occupied.Add((g.GridX + dx, g.GridY + dy));
        }
        foreach (var b in ActiveRemote.Buttons)
        {
            for (int dx = 0; dx < b.Width; dx++)
                for (int dy = 0; dy < b.Height; dy++)
                    occupied.Add((b.GridX + dx, b.GridY + dy));
        }
        return FindNextSlotInOccupied(occupied, width, height, ActiveRemote.CanvasColumns);
    }

    public (int X, int Y) FindNextAvailableGroupSlot(VirtualRemoteGroup group, int width = 1, int height = 1)
    {
        var occupied = new HashSet<(int X, int Y)>();
        foreach (var b in group.Buttons)
        {
            for (int dx = 0; dx < b.Width; dx++)
                for (int dy = 0; dy < b.Height; dy++)
                    occupied.Add((b.GridX + dx, b.GridY + dy));
        }
        var slot = FindNextSlotInOccupied(occupied, width, height, group.Width);
        if (slot.Y + height - 1 > group.Height)
        {
            ResizeGroup(group, group.Width, slot.Y + height - 1, ActiveRemote.CanvasColumns);
        }
        return slot;
    }

    public void EnsureGridLayout(VirtualRemote? target = null)
    {
        var remote = target ?? ActiveRemote;
        if (remote == null) return;

        if (remote.CanvasColumns < 1) remote.CanvasColumns = 6;

        var occupiedCanvas = new HashSet<(int X, int Y)>();

        foreach (var g in remote.Groups)
        {
            if (g.Width < 1) g.Width = Math.Min(4, remote.CanvasColumns);
            if (g.Height < 1) g.Height = 1;
            g.Columns = g.Width;

            if (g.GridX <= 0 || g.GridY <= 0)
            {
                var (gx, gy) = FindNextSlotInOccupied(occupiedCanvas, g.Width, g.Height, remote.CanvasColumns);
                g.GridX = gx;
                g.GridY = gy;
            }

            for (int dx = 0; dx < g.Width; dx++)
                for (int dy = 0; dy < g.Height; dy++)
                    occupiedCanvas.Add((g.GridX + dx, g.GridY + dy));

            var occupiedGroup = new HashSet<(int X, int Y)>();
            foreach (var b in g.Buttons)
            {
                if (b.Width < 1) b.Width = 1;
                if (b.Height < 1) b.Height = 1;

                if (b.GridX <= 0 || b.GridY <= 0)
                {
                    var (bx, by) = FindNextSlotInOccupied(occupiedGroup, b.Width, b.Height, g.Columns);
                    b.GridX = bx;
                    b.GridY = by;
                }

                for (int dx = 0; dx < b.Width; dx++)
                    for (int dy = 0; dy < b.Height; dy++)
                        occupiedGroup.Add((b.GridX + dx, b.GridY + dy));
            }
        }

        foreach (var b in remote.Buttons)
        {
            if (b.Width < 1) b.Width = 1;
            if (b.Height < 1) b.Height = 1;

            if (b.GridX <= 0 || b.GridY <= 0)
            {
                var (bx, by) = FindNextSlotInOccupied(occupiedCanvas, b.Width, b.Height, remote.CanvasColumns);
                b.GridX = bx;
                b.GridY = by;
            }

            for (int dx = 0; dx < b.Width; dx++)
                for (int dy = 0; dy < b.Height; dy++)
                    occupiedCanvas.Add((b.GridX + dx, b.GridY + dy));
        }
    }

    private static (int X, int Y) FindNextSlotInOccupied(HashSet<(int X, int Y)> occupied, int width, int height, int maxCols)
    {
        int y = 1;
        while (true)
        {
            for (int x = 1; x <= Math.Max(1, maxCols - width + 1); x++)
            {
                bool fits = true;
                for (int dx = 0; dx < width; dx++)
                {
                    for (int dy = 0; dy < height; dy++)
                    {
                        if (occupied.Contains((x + dx, y + dy)))
                        {
                            fits = false;
                            break;
                        }
                    }
                    if (!fits) break;
                }
                if (fits)
                {
                    return (x, y);
                }
            }
            y++;
        }
    }

    public void DropOnButton(VirtualRemoteButton targetButton, int targetIndex, string? targetGroupId)
    {
        var payload = ActiveDragPayload;
        if (payload == null) return;

        if (payload.ItemType == DragItemType.ResizeButton || payload.ItemType == DragItemType.ResizeGroup)
        {
            int targetX = targetButton.GridX + targetButton.Width - 1;
            int targetY = targetButton.GridY + targetButton.Height - 1;
            if (!string.IsNullOrEmpty(targetGroupId))
            {
                var targetGroup = ActiveRemote.Groups.FirstOrDefault(g => g.Id == targetGroupId);
                if (targetGroup != null)
                {
                    DropOnGroupSlot(targetGroup, targetX, targetY);
                    return;
                }
            }
            DropOnCanvasSlot(targetX, targetY);
            return;
        }

        if (payload.ItemType == DragItemType.CanvasGroup || payload.ItemType == DragItemType.ButtonGroupPrimitive)
        {
            if (string.IsNullOrEmpty(targetGroupId))
            {
                DropOnCanvasSlot(targetButton.GridX, targetButton.GridY);
                return;
            }
            if (payload.ItemType == DragItemType.CanvasGroup && payload.SourceGroup?.Id == targetGroupId)
            {
                var targetGroup = ActiveRemote.Groups.FirstOrDefault(g => g.Id == targetGroupId);
                if (targetGroup != null)
                {
                    int canvasX = targetGroup.GridX + targetButton.GridX - 1;
                    int canvasY = targetGroup.GridY + targetButton.GridY - 1;
                    DropOnCanvasSlot(canvasX, canvasY);
                    return;
                }
            }
            ShowToast("Cannot place a button group inside another group.");
            ActiveDragPayload = null;
            return;
        }

        if (payload.ItemType == DragItemType.CanvasButton)
        {
            if (!string.IsNullOrEmpty(targetGroupId))
            {
                var targetGroup = ActiveRemote.Groups.FirstOrDefault(g => g.Id == targetGroupId);
                if (targetGroup != null)
                {
                    DropOnGroupSlot(targetGroup, targetButton.GridX, targetButton.GridY);
                    return;
                }
            }
            DropOnCanvasSlot(targetButton.GridX, targetButton.GridY);
            return;
        }

        if (payload.ItemType == DragItemType.DelayPrimitive)
        {
            AddActionToButton(targetButton, new RemoteActionBlock
            {
                ActionType = RemoteActionType.DelayPause,
                Label = "Pause (500 ms)",
                DelayMs = 500
            });
            ShowToast($"Added 500ms delay to '{targetButton.Label}'.");
        }
        else if (payload.ItemType == DragItemType.LibrarySignal)
        {
            AddActionToButton(targetButton, CreateActionFromPayload(payload));
            RefreshButtonMissingState(targetButton);
            string freqInfo = payload.FrequencyMHz.HasValue ? $" ({payload.FrequencyMHz.Value:F2} MHz)" : string.Empty;
            ShowToast($"Bound '{payload.Title}' to '{targetButton.Label}'{freqInfo}.");
        }

        SelectButton(targetButton);
        ActiveDragPayload = null;
        OnActiveRemoteChanged?.Invoke();
    }

    public void ReorderActionInButton(VirtualRemoteButton button, int sourceIndex, int targetIndex)
    {
        if (sourceIndex >= 0 && sourceIndex < button.Actions.Count && sourceIndex != targetIndex)
        {
            var act = button.Actions[sourceIndex];
            button.Actions.RemoveAt(sourceIndex);
            button.Actions.Insert(targetIndex, act);
            OnActiveRemoteChanged?.Invoke();
            ShowToast($"Moved step to position {targetIndex + 1}.");
        }
    }

    public void SetActiveRemote(VirtualRemote remote, string? filePath = null)
    {
        StopContinuousTransmission();
        ActiveRemote = remote;
        ActiveRemoteFilePath = filePath ?? remote.FilePath;
        ActiveRemote.FilePath = ActiveRemoteFilePath;
        EnsureGridLayout(ActiveRemote);
        ValidateRemoteCaptureFiles(ActiveRemote);
        SelectedButton = GetAllButtons().FirstOrDefault();
        OnActiveRemoteChanged?.Invoke();
    }

    public Task<string> SaveActiveRemoteAsync(string? customPath = null)
    {
        string path = RemoteFileManager.SaveRemote(ActiveRemote, customPath ?? ActiveRemoteFilePath);
        ActiveRemoteFilePath = path;
        ActiveRemote.FilePath = path;
        _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
        ShowToast($"Saved remote '{ActiveRemote.Name}'.");
        OnActiveRemoteChanged?.Invoke();
        return Task.FromResult(path);
    }

    public bool DeleteActiveRemoteFile()
    {
        if (!string.IsNullOrEmpty(ActiveRemoteFilePath))
        {
            RemoteFileManager.DeleteRemote(ActiveRemoteFilePath);
        }
        string deletedName = ActiveRemote.Name;
        ActiveRemoteFilePath = null;
        var blank = CreateBlankRemote();
        SetActiveRemote(blank);
        _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
        ShowToast($"Deleted remote '{deletedName}'.");
        return true;
    }

    public bool RenameActiveRemoteFile(string newName)
    {
        string trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
            return false;

        ActiveRemote.Name = trimmed;

        if (string.IsNullOrWhiteSpace(ActiveRemoteFilePath) || !File.Exists(ActiveRemoteFilePath))
        {
            OnActiveRemoteChanged?.Invoke();
            return true;
        }

        if (RemoteFileManager.TryRenameRemote(ActiveRemoteFilePath, trimmed, out string newPath, out string error))
        {
            ActiveRemoteFilePath = newPath;
            ActiveRemote.FilePath = newPath;
            _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
            ShowToast($"Renamed remote file to '{Path.GetFileName(newPath)}'.");
            OnActiveRemoteChanged?.Invoke();
            return true;
        }
        else
        {
            ShowToast($"Could not rename file: {error}");
            return false;
        }
    }

    public bool LoadRemoteFromFile(string filePath)
    {
        var remote = RemoteFileManager.LoadRemote(filePath);
        if (remote != null)
        {
            SetActiveRemote(remote, filePath);
            _lastSavedSnapshot = ExportRemoteToJson(ActiveRemote);
            ShowToast($"Loaded remote '{remote.Name}'.");
            OnActiveRemoteChanged?.Invoke();
            return true;
        }
        ShowToast($"Failed to load remote from '{Path.GetFileName(filePath)}'.");
        return false;
    }

    public bool LoadRemoteByName(string nameOrFileName)
    {
        var match = RemoteFileManager.FindSavedRemote(nameOrFileName);
        if (match != null)
        {
            return LoadRemoteFromFile(match.FilePath);
        }
        ShowToast($"Remote '{nameOrFileName}' not found.");
        return false;
    }

    public void NotifyRemoteChanged()
    {
        OnActiveRemoteChanged?.Invoke();
    }

    public void ClearRemoteButtons()
    {
        StopContinuousTransmission();
        ActiveRemote.Buttons.Clear();
        ActiveRemote.Groups.Clear();
        SelectedButton = null;
        OnActiveRemoteChanged?.Invoke();
        ShowToast("Cleared remote canvas.");
    }

    public void SelectButton(VirtualRemoteButton? button)
    {
        SelectedButton = button;
        OnSelectedButtonChanged?.Invoke();
        OnActiveRemoteChanged?.Invoke();
    }

    public void SetButtonKeyBinding(VirtualRemoteButton button, string? keyBinding)
    {
        var normalized = string.IsNullOrWhiteSpace(keyBinding) ? null : NormalizeKeyChord(keyBinding);

        if (!string.IsNullOrEmpty(normalized))
        {
            // If another button already has this key binding, take it away from what it is already assigned to
            var existingButtons = GetAllButtons()
                .Where(b => b.Id != button.Id && !string.IsNullOrWhiteSpace(b.KeyBinding) && AreKeyChordsEquivalent(b.KeyBinding, normalized))
                .ToList();

            foreach (var other in existingButtons)
            {
                other.KeyBinding = null;
                ShowToast($"Reassigned [{FormatKeyChordForDisplay(normalized)}] from '{other.Label}' to '{button.Label}'.");
            }
        }

        button.KeyBinding = normalized;
        OnActiveRemoteChanged?.Invoke();
    }

    /// <summary>
    /// Normalizes a single key token (e.g., arrow aliases, space, single-letter casing).
    /// </summary>
    public static string NormalizeKeyToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return string.Empty;
        token = token.Trim();

        if (string.Equals(token, "Spacebar", StringComparison.OrdinalIgnoreCase) ||
            token == " " ||
            string.Equals(token, "Space", StringComparison.OrdinalIgnoreCase))
        {
            return "Space";
        }
        if (string.Equals(token, "ArrowUp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Up", StringComparison.OrdinalIgnoreCase) ||
            token == "↑")
        {
            return "ArrowUp";
        }
        if (string.Equals(token, "ArrowDown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Down", StringComparison.OrdinalIgnoreCase) ||
            token == "↓")
        {
            return "ArrowDown";
        }
        if (string.Equals(token, "ArrowLeft", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Left", StringComparison.OrdinalIgnoreCase) ||
            token == "←")
        {
            return "ArrowLeft";
        }
        if (string.Equals(token, "ArrowRight", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Right", StringComparison.OrdinalIgnoreCase) ||
            token == "→")
        {
            return "ArrowRight";
        }
        if (string.Equals(token, "Enter", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Return", StringComparison.OrdinalIgnoreCase))
        {
            return "Enter";
        }
        if (string.Equals(token, "Escape", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "Esc", StringComparison.OrdinalIgnoreCase))
        {
            return "Escape";
        }
        if (string.Equals(token, "Tab", StringComparison.OrdinalIgnoreCase))
        {
            return "Tab";
        }
        if (token.Length == 1)
        {
            return token.ToUpperInvariant();
        }

        return char.ToUpperInvariant(token[0]) + token[1..];
    }

    /// <summary>
    /// Normalizes a key chord string into a canonical representation so that
    /// chords with different orderings (e.g. "W+D" vs "D+W") or casing match.
    /// Modifiers (Ctrl, Alt, Shift) come first in fixed order, followed by alphabetically sorted keys.
    /// </summary>
    public static string NormalizeKeyChord(string? chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return string.Empty;

        var tokens = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool hasCtrl = false;
        bool hasAlt = false;
        bool hasShift = false;
        var nonModifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawToken in tokens)
        {
            var token = rawToken.Trim();
            if (string.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "Control", StringComparison.OrdinalIgnoreCase))
            {
                hasCtrl = true;
            }
            else if (string.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase))
            {
                hasAlt = true;
            }
            else if (string.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase))
            {
                hasShift = true;
            }
            else
            {
                var norm = NormalizeKeyToken(token);
                if (!string.IsNullOrEmpty(norm))
                {
                    nonModifiers.Add(norm);
                }
            }
        }

        var result = new List<string>(4);
        if (hasCtrl) result.Add("Ctrl");
        if (hasAlt) result.Add("Alt");
        if (hasShift) result.Add("Shift");

        var sortedKeys = nonModifiers.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        result.AddRange(sortedKeys);

        return string.Join("+", result);
    }

    /// <summary>
    /// Checks whether two key chord strings represent the exact same combination of keys.
    /// </summary>
    public static bool AreKeyChordsEquivalent(string? chord1, string? chord2)
    {
        if (string.IsNullOrWhiteSpace(chord1) && string.IsNullOrWhiteSpace(chord2)) return true;
        if (string.IsNullOrWhiteSpace(chord1) || string.IsNullOrWhiteSpace(chord2)) return false;

        return string.Equals(NormalizeKeyChord(chord1), NormalizeKeyChord(chord2), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Formats a key chord for clear visual presentation (e.g. replaces ArrowUp with ↑, spaces out '+').
    /// </summary>
    public static string FormatKeyChordForDisplay(string? chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return string.Empty;

        var tokens = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var formattedTokens = tokens.Select(t =>
        {
            var norm = NormalizeKeyToken(t);
            return norm switch
            {
                "ArrowUp" => "↑",
                "ArrowDown" => "↓",
                "ArrowLeft" => "←",
                "ArrowRight" => "→",
                _ => norm
            };
        });

        return string.Join(" + ", formattedTokens);
    }

    public bool TriggerButtonByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        var normalizedTarget = NormalizeKeyChord(key);
        if (string.IsNullOrEmpty(normalizedTarget)) return false;

        var btn = GetAllButtons().FirstOrDefault(b =>
            !string.IsNullOrWhiteSpace(b.KeyBinding) &&
            AreKeyChordsEquivalent(b.KeyBinding, normalizedTarget));

        return ActivateButtonFromShortcut(btn);
    }

    public bool ReleaseButtonByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        var btn = GetAllButtons().FirstOrDefault(b =>
            !string.IsNullOrWhiteSpace(b.KeyBinding) &&
            AreKeyChordsEquivalent(b.KeyBinding, key));

        return ReleaseButtonFromShortcut(btn);
    }

    private bool ActivateButtonFromShortcut(VirtualRemoteButton? btn)
    {
        if (btn == null) return false;

        SelectButton(btn);

        if (btn.Mode == TelecommandButtonMode.ClickAndToggle)
        {
            _ = ToggleTransmissionAsync(btn);
        }
        else if (btn.Mode == TelecommandButtonMode.ClickAndHold)
        {
            _ = StartHoldTransmissionAsync(btn);
        }
        else
        {
            if (TransmittingButtonId == null)
            {
                _ = InvokeButtonTransmitSafeAsync(btn);
            }
        }
        return true;
    }

    private bool ReleaseButtonFromShortcut(VirtualRemoteButton? btn)
    {
        if (btn != null && btn.Mode == TelecommandButtonMode.ClickAndHold && ActiveContinuousButtonId == btn.Id)
        {
            StopContinuousTransmission();
            return true;
        }

        return false;
    }

    private async Task InvokeButtonTransmitSafeAsync(VirtualRemoteButton btn)
    {
        try
        {
            await TriggerButtonTransmitAsync(btn);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TelecommandStudio] Error in shortcut-triggered transmit ({btn.Label}): {ex.Message}");
        }
    }

    /// <summary>
    /// Controller buttons in W3C "standard" gamepad order, followed by analog stick directions.
    /// Chords are canonicalized into this order so "A+LB" and "LB+A" are the same binding.
    /// </summary>
    private static readonly string[] GamepadTokenOrder =
    {
        "A", "B", "X", "Y", "LB", "RB", "LT", "RT", "Back", "Start", "LS", "RS",
        "DPadUp", "DPadDown", "DPadLeft", "DPadRight", "Guide",
        "LStickUp", "LStickDown", "LStickLeft", "LStickRight",
        "RStickUp", "RStickDown", "RStickLeft", "RStickRight"
    };

    private static readonly Dictionary<string, string> GamepadTokenAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["View"] = "Back",
        ["Select"] = "Back",
        ["Share"] = "Back",
        ["Menu"] = "Start",
        ["Options"] = "Start",
        ["Home"] = "Guide",
        ["L1"] = "LB",
        ["R1"] = "RB",
        ["L2"] = "LT",
        ["R2"] = "RT",
        ["L3"] = "LS",
        ["R3"] = "RS",
        ["Up"] = "DPadUp",
        ["Down"] = "DPadDown",
        ["Left"] = "DPadLeft",
        ["Right"] = "DPadRight",
    };

    /// <summary>
    /// Normalizes a single controller token (casing and common aliases such as "Menu" → "Start", "L1" → "LB").
    /// Unknown tokens (e.g. "Btn17" from non-standard controllers) are kept as-is.
    /// </summary>
    public static string NormalizeGamepadToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return string.Empty;
        token = token.Trim();

        if (GamepadTokenAliases.TryGetValue(token, out var alias)) return alias;

        var known = GamepadTokenOrder.FirstOrDefault(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase));
        if (known != null) return known;

        if (token.StartsWith("Btn", StringComparison.OrdinalIgnoreCase)) return "Btn" + token[3..];

        return token;
    }

    /// <summary>
    /// Normalizes a controller chord into canonical order (standard button order, then unknown tokens alphabetically).
    /// </summary>
    public static string NormalizeGamepadChord(string? chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return string.Empty;

        var tokens = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeGamepadToken)
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t =>
            {
                int idx = Array.IndexOf(GamepadTokenOrder, t);
                return idx < 0 ? int.MaxValue : idx;
            })
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase);

        return string.Join("+", tokens);
    }

    public static bool AreGamepadChordsEquivalent(string? chord1, string? chord2)
    {
        if (string.IsNullOrWhiteSpace(chord1) && string.IsNullOrWhiteSpace(chord2)) return true;
        if (string.IsNullOrWhiteSpace(chord1) || string.IsNullOrWhiteSpace(chord2)) return false;

        return string.Equals(NormalizeGamepadChord(chord1), NormalizeGamepadChord(chord2), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Formats a controller chord for display (e.g. "LB+DPadUp" → "LB + D-Pad ↑").
    /// </summary>
    public static string FormatGamepadChordForDisplay(string? chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return string.Empty;

        var tokens = NormalizeGamepadChord(chord).Split('+', StringSplitOptions.RemoveEmptyEntries);
        var formatted = tokens.Select(t => t switch
        {
            "DPadUp" => "D-Pad ↑",
            "DPadDown" => "D-Pad ↓",
            "DPadLeft" => "D-Pad ←",
            "DPadRight" => "D-Pad →",
            "LStickUp" => "LS ↑",
            "LStickDown" => "LS ↓",
            "LStickLeft" => "LS ←",
            "LStickRight" => "LS →",
            "RStickUp" => "RS ↑",
            "RStickDown" => "RS ↓",
            "RStickLeft" => "RS ←",
            "RStickRight" => "RS →",
            "LS" => "L3",
            "RS" => "R3",
            _ => t
        });

        return string.Join(" + ", formatted);
    }

    public void SetButtonGamepadBinding(VirtualRemoteButton button, string? gamepadBinding)
    {
        var normalized = string.IsNullOrWhiteSpace(gamepadBinding) ? null : NormalizeGamepadChord(gamepadBinding);
        if (string.IsNullOrEmpty(normalized)) normalized = null;

        if (normalized != null)
        {
            // A controller combo can only drive one button; take it away from any other button that has it
            var existingButtons = GetAllButtons()
                .Where(b => b.Id != button.Id && !string.IsNullOrWhiteSpace(b.GamepadBinding) && AreGamepadChordsEquivalent(b.GamepadBinding, normalized))
                .ToList();

            foreach (var other in existingButtons)
            {
                other.GamepadBinding = null;
                ShowToast($"Reassigned controller [{FormatGamepadChordForDisplay(normalized)}] from '{other.Label}' to '{button.Label}'.");
            }
        }

        button.GamepadBinding = normalized;
        OnActiveRemoteChanged?.Invoke();
    }

    /// <summary>
    /// Canonical list of every controller chord bound in the active remote, for the JS gamepad poller.
    /// </summary>
    public string[] GetBoundGamepadChords()
    {
        return GetAllButtons()
            .Where(b => !string.IsNullOrWhiteSpace(b.GamepadBinding))
            .Select(b => NormalizeGamepadChord(b.GamepadBinding))
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool TriggerButtonByGamepad(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return false;

        var btn = GetAllButtons().FirstOrDefault(b =>
            !string.IsNullOrWhiteSpace(b.GamepadBinding) &&
            AreGamepadChordsEquivalent(b.GamepadBinding, chord));

        return ActivateButtonFromShortcut(btn);
    }

    public bool ReleaseButtonByGamepad(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord)) return false;

        var btn = GetAllButtons().FirstOrDefault(b =>
            !string.IsNullOrWhiteSpace(b.GamepadBinding) &&
            AreGamepadChordsEquivalent(b.GamepadBinding, chord));

        return ReleaseButtonFromShortcut(btn);
    }

    public void AddButtonToActiveRemote(VirtualRemoteButton button)
    {
        ActiveRemote.Buttons.Add(button);
        SelectedButton = button;
        OnActiveRemoteChanged?.Invoke();
    }

    public void AddGroupToActiveRemote(VirtualRemoteGroup group)
    {
        ActiveRemote.Groups.Add(group);
        OnActiveRemoteChanged?.Invoke();
    }

    public void AddButtonToGroup(VirtualRemoteGroup group, VirtualRemoteButton button)
    {
        group.Buttons.Add(button);
        SelectedButton = button;
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveGroupFromActiveRemote(VirtualRemoteGroup group, bool keepButtons = false)
    {
        var target = ActiveRemote.Groups.FirstOrDefault(g => g == group || g.Id == group.Id);
        if (target == null) return;

        if (keepButtons)
        {
            foreach (var b in target.Buttons)
            {
                int newX = target.GridX + b.GridX - 1;
                int newY = target.GridY + b.GridY - 1;
                b.GridX = Math.Clamp(newX, 1, Math.Max(1, ActiveRemote.CanvasColumns - b.Width + 1));
                b.GridY = Math.Max(1, newY);
            }
            ActiveRemote.Buttons.AddRange(target.Buttons);
        }
        else if (SelectedButton != null && target.Buttons.Any(b => b.Id == SelectedButton.Id))
        {
            SelectedButton = GetAllButtons().FirstOrDefault(b => !target.Buttons.Any(tb => tb.Id == b.Id));
        }

        ActiveRemote.Groups.Remove(target);
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveButtonFromActiveRemote(VirtualRemoteButton button)
    {
        if (ActiveContinuousButtonId == button.Id || TransmittingButtonId == button.Id)
        {
            StopContinuousTransmission();
        }

        var targetBtn = ActiveRemote.Buttons.FirstOrDefault(b => b == button || b.Id == button.Id);
        if (targetBtn != null)
        {
            ActiveRemote.Buttons.Remove(targetBtn);
        }
        else
        {
            foreach (var group in ActiveRemote.Groups)
            {
                var grpBtn = group.Buttons.FirstOrDefault(b => b == button || b.Id == button.Id);
                if (grpBtn != null)
                {
                    group.Buttons.Remove(grpBtn);
                    break;
                }
            }
        }

        if (SelectedButton?.Id == button.Id)
            SelectedButton = GetAllButtons().FirstOrDefault();
        OnActiveRemoteChanged?.Invoke();
    }

    // ---- Button clipboard (copy / paste via the canvas context menu) ----

    public event Action? OnContextMenuChanged;

    /// <summary>The open canvas context menu, or null when closed.</summary>
    public TcContextMenuState? ContextMenu { get; private set; }

    /// <summary>Snapshot of the last copied button. Pastes clone it again so it can be pasted repeatedly.</summary>
    public VirtualRemoteButton? ClipboardButton { get; private set; }

    public bool HasClipboardButton => ClipboardButton != null;

    public void OpenContextMenu(TcContextMenuState state)
    {
        ContextMenu = state;
        OnContextMenuChanged?.Invoke();
    }

    public void CloseContextMenu()
    {
        if (ContextMenu == null) return;
        ContextMenu = null;
        OnContextMenuChanged?.Invoke();
    }

    public void CopyButton(VirtualRemoteButton button)
    {
        ClipboardButton = CloneButton(button);
        ShowToast($"Copied '{button.Label}'.");
    }

    /// <summary>
    /// Pastes the clipboard button onto the canvas. When a slot is given, the copy goes there (shrinking to 1x1 if its
    /// full size doesn't fit); otherwise it goes in the next free slot.
    /// </summary>
    public VirtualRemoteButton? PasteButtonToCanvas(int? slotX = null, int? slotY = null)
    {
        if (ClipboardButton == null) return null;
        var btn = CloneButton(ClipboardButton);
        int cols = ActiveRemote.CanvasColumns;
        btn.Width = Math.Clamp(btn.Width, 1, cols);

        if (slotX.HasValue && slotY.HasValue)
        {
            int x = Math.Clamp(slotX.Value, 1, Math.Max(1, cols - btn.Width + 1));
            if (IsCanvasFootprintFree(x, slotY.Value, btn.Width, btn.Height))
            {
                btn.GridX = x;
            }
            else
            {
                btn.GridX = slotX.Value;
                btn.Width = 1;
                btn.Height = 1;
            }
            btn.GridY = slotY.Value;
        }
        else
        {
            (btn.GridX, btn.GridY) = FindNextAvailableCanvasSlot(btn.Width, btn.Height);
        }

        AddButtonToActiveRemote(btn);
        ShowToast($"Pasted '{btn.Label}' at ({btn.GridX}, {btn.GridY}).");
        return btn;
    }

    /// <summary>Pastes the clipboard button into a group, at a group-relative slot when given.</summary>
    public VirtualRemoteButton? PasteButtonToGroup(VirtualRemoteGroup group, int? slotX = null, int? slotY = null)
    {
        if (ClipboardButton == null) return null;
        var btn = CloneButton(ClipboardButton);
        btn.Width = Math.Clamp(btn.Width, 1, group.Width);

        if (slotX.HasValue && slotY.HasValue)
        {
            int x = Math.Clamp(slotX.Value, 1, Math.Max(1, group.Width - btn.Width + 1));
            if (IsGroupFootprintFree(group, x, slotY.Value, btn.Width, btn.Height))
            {
                btn.GridX = x;
            }
            else
            {
                btn.GridX = slotX.Value;
                btn.Width = 1;
                btn.Height = 1;
            }
            btn.GridY = slotY.Value;
            if (btn.GridY + btn.Height - 1 > group.Height)
            {
                ResizeGroup(group, group.Width, btn.GridY + btn.Height - 1, ActiveRemote.CanvasColumns);
            }
        }
        else
        {
            (btn.GridX, btn.GridY) = FindNextAvailableGroupSlot(group, btn.Width, btn.Height);
        }

        AddButtonToGroup(group, btn);
        ShowToast($"Pasted '{btn.Label}' into {group.Name} at ({btn.GridX}, {btn.GridY}).");
        return btn;
    }

    /// <summary>Pastes the clipboard button into the same container (canvas or group) as the given button.</summary>
    public VirtualRemoteButton? PasteButtonNextTo(VirtualRemoteButton anchor)
    {
        var group = ActiveRemote.Groups.FirstOrDefault(g => g.Buttons.Any(b => b.Id == anchor.Id));
        return group != null ? PasteButtonToGroup(group) : PasteButtonToCanvas();
    }

    public void DuplicateButton(VirtualRemoteButton button)
    {
        var previous = ClipboardButton;
        ClipboardButton = CloneButton(button);
        PasteButtonNextTo(button);
        ClipboardButton = previous;
    }

    private bool IsCanvasFootprintFree(int x, int y, int w, int h)
    {
        if (x < 1 || y < 1 || x + w - 1 > ActiveRemote.CanvasColumns) return false;
        static bool Overlaps(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh)
            => ax < bx + bw && bx < ax + aw && ay < by + bh && by < ay + ah;
        foreach (var g in ActiveRemote.Groups)
            if (Overlaps(x, y, w, h, g.GridX, g.GridY, g.Width, g.Height)) return false;
        foreach (var b in ActiveRemote.Buttons)
            if (Overlaps(x, y, w, h, b.GridX, b.GridY, b.Width, b.Height)) return false;
        return true;
    }

    private static bool IsGroupFootprintFree(VirtualRemoteGroup group, int x, int y, int w, int h)
    {
        if (x < 1 || y < 1 || x + w - 1 > group.Width) return false;
        foreach (var b in group.Buttons)
            if (x < b.GridX + b.Width && b.GridX < x + w && y < b.GridY + b.Height && b.GridY < y + h) return false;
        return true;
    }

    // Deep copy with fresh ids. Key / controller bindings are dropped so one press doesn't fire both buttons.
    // (Not a JSON round-trip: TimingsUs is [JsonIgnore] and would be lost.)
    private static VirtualRemoteButton CloneButton(VirtualRemoteButton src) => new()
    {
        Label = src.Label,
        Icon = src.Icon,
        ColorAccent = src.ColorAccent,
        Mode = src.Mode,
        GridX = src.GridX,
        GridY = src.GridY,
        Width = src.Width,
        Height = src.Height,
        HasMissingCapture = src.HasMissingCapture,
        MissingCaptureFiles = new List<string>(src.MissingCaptureFiles),
        Actions = src.Actions.Select(a => new RemoteActionBlock
        {
            ActionType = a.ActionType,
            Label = a.Label,
            SourceFilePath = a.SourceFilePath,
            FrequencyMHz = a.FrequencyMHz,
            ProtocolName = a.ProtocolName,
            PayloadCode = a.PayloadCode,
            TimingsUs = a.TimingsUs?.ToArray() ?? Array.Empty<int>(),
            IsFsk = a.IsFsk,
            FskDeviationKHz = a.FskDeviationKHz,
            InvertFsk = a.InvertFsk,
            RepeatCount = a.RepeatCount,
            InterBurstGapMs = a.InterBurstGapMs,
            DelayMs = a.DelayMs,
            IsMissingFile = a.IsMissingFile,
            DeviceFile = a.DeviceFile,
            FieldOverrides = a.FieldOverrides == null ? null : new Dictionary<string, string>(a.FieldOverrides, StringComparer.OrdinalIgnoreCase),
            SynthesisError = a.SynthesisError,
            DeviceFields = a.DeviceFields,
            Device = a.Device,
            ResolvedHex = a.ResolvedHex
        }).ToList()
    };

    public void AddActionToButton(VirtualRemoteButton button, RemoteActionBlock action)
    {
        button.Actions.Add(action);
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveActionFromButton(VirtualRemoteButton button, RemoteActionBlock action)
    {
        button.Actions.Remove(action);
        OnActiveRemoteChanged?.Invoke();
    }

    public void ClearLogs()
    {
        _txLogs.Clear();
        OnLogsChanged?.Invoke();
    }

    public void AddLogEntry(TxLogEntry entry)
    {
        _txLogs.Insert(0, entry);
        if (_txLogs.Count > 150)
            _txLogs.RemoveAt(_txLogs.Count - 1);
        OnLogsChanged?.Invoke();
    }

    public async Task ExecuteButtonSequenceAsync(
        VirtualRemote remote,
        VirtualRemoteButton button,
        Action<string>? onStepProgress = null,
        CancellationToken ct = default,
        bool loopUntilCancelled = false)
    {
        if (button.Actions.Count == 0)
        {
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = "No actions bound to button",
                FrequencyMHz = remote.DefaultFrequencyMHz,
                Status = "Warning",
                IsSimulated = _radio.TxIsLoopback
            });
            return;
        }

        var steps = new List<TxSequenceStep>();
        int totalBurstsFired = 0;
        var freqsUsed = new List<double>();
        double txGain = remote.DefaultTxPowerDb;
        double defaultFreq = remote.DefaultFrequencyMHz;

        for (int i = 0; i < button.Actions.Count; i++)
        {
            var action = button.Actions[i];
            if (action.ActionType == RemoteActionType.DelayPause)
            {
                if (action.DelayMs > 0)
                {
                    steps.Add(new TxSequenceStep
                    {
                        StepType = TxSequenceStepType.Delay,
                        DelayMs = action.DelayMs,
                        Label = string.IsNullOrWhiteSpace(action.Label) ? $"Pause {action.DelayMs}ms" : action.Label
                    });
                }
            }
            else if (action.ActionType == RemoteActionType.TransmitSignal && action.IsDeviceSignal)
            {
                if (action.IsMissingFile || action.TimingsUs == null || action.TimingsUs.Length == 0)
                {
                    AddLogEntry(new TxLogEntry
                    {
                        ButtonName = button.Label,
                        ActionSummary = $"Device signal unavailable: {action.SynthesisError ?? $"'{Path.GetFileName(action.DeviceFile)}' could not be synthesized"}",
                        FrequencyMHz = action.FrequencyMHz ?? remote.DefaultFrequencyMHz,
                        Status = "Error",
                        IsSimulated = _radio.TxIsLoopback
                    });
                    continue;
                }

                double devFreq = remote.OverrideFrequency
                    ? remote.DefaultFrequencyMHz
                    : (action.FrequencyMHz ?? remote.DefaultFrequencyMHz);
                if (!freqsUsed.Contains(devFreq))
                    freqsUsed.Add(devFreq);

                steps.Add(new TxSequenceStep
                {
                    StepType = TxSequenceStepType.Signal,
                    TimingsUs = action.TimingsUs,
                    IsFsk = action.IsFsk,
                    FskDeviationKHz = action.FskDeviationKHz,
                    InvertFsk = action.InvertFsk,
                    Repeats = action.RepeatCount,
                    InterBurstGapMs = action.InterBurstGapMs,
                    FrequencyMHz = devFreq,
                    Label = action.Label
                });
                totalBurstsFired += action.RepeatCount;
            }
            else if (action.ActionType == RemoteActionType.TransmitSignal)
            {
                if (action.IsMissingFile || (!string.IsNullOrWhiteSpace(action.SourceFilePath) && !CheckCaptureFileExists(action.SourceFilePath)))
                {
                    string? missName = Path.GetFileName(action.SourceFilePath);
                    string displayName = !string.IsNullOrEmpty(missName) ? missName : (action.SourceFilePath ?? "Unknown file");
                    AddLogEntry(new TxLogEntry
                    {
                        ButtonName = button.Label,
                        ActionSummary = $"Capture file missing: '{displayName}'",
                        FrequencyMHz = action.FrequencyMHz ?? remote.DefaultFrequencyMHz,
                        Status = "Error",
                        IsSimulated = _radio.TxIsLoopback
                    });
                    continue;
                }

                // Raw .cs8 captures carry no timings: replay their recorded I/Q instead
                byte[]? rawIq = null;
                if (action.TimingsUs == null || action.TimingsUs.Length == 0)
                {
                    string? rawPath = ResolveCaptureFilePath(action.SourceFilePath);
                    if (rawPath != null && rawPath.EndsWith(".cs8", StringComparison.OrdinalIgnoreCase))
                    {
                        var (iq, error) = await Task.Run(() => GetRawReplayIq(rawPath));
                        if (iq == null)
                        {
                            AddLogEntry(new TxLogEntry
                            {
                                ButtonName = button.Label,
                                ActionSummary = $"Raw replay unavailable for '{Path.GetFileName(rawPath)}': {error}",
                                FrequencyMHz = action.FrequencyMHz ?? remote.DefaultFrequencyMHz,
                                Status = "Error",
                                IsSimulated = _radio.TxIsLoopback
                            });
                            continue;
                        }
                        rawIq = iq;
                    }
                    else
                    {
                        continue;
                    }
                }

                double freq = remote.OverrideFrequency
                    ? remote.DefaultFrequencyMHz
                    : (action.FrequencyMHz ?? remote.DefaultFrequencyMHz);

                if (!freqsUsed.Contains(freq))
                {
                    freqsUsed.Add(freq);
                }

                steps.Add(new TxSequenceStep
                {
                    StepType = TxSequenceStepType.Signal,
                    RawIqBytes = rawIq,
                    TimingsUs = action.TimingsUs,
                    IsFsk = action.IsFsk,
                    FskDeviationKHz = action.FskDeviationKHz,
                    InvertFsk = action.InvertFsk,
                    Repeats = action.RepeatCount,
                    InterBurstGapMs = action.InterBurstGapMs,
                    FrequencyMHz = freq,
                    Label = action.Label
                });

                totalBurstsFired += action.RepeatCount;
            }
        }

        if (steps.Count == 0)
        {
            return;
        }

        int totalSteps = steps.Count;
        double primaryFreq = freqsUsed.Count > 0 ? freqsUsed[0] : remote.DefaultFrequencyMHz;
        var sw = Stopwatch.StartNew();

        try
        {
            await _radio.SetTXVGAGainDb(txGain)
                .TransmitSequence(
                    steps,
                    defaultFrequencyMHz: primaryFreq,
                    enableAmp: remote.EnableAmp,
                    onStepStarting: (idx, step) =>
                    {
                        int stepNum = idx + 1;
                        if (step.StepType == TxSequenceStepType.Delay)
                        {
                            onStepProgress?.Invoke($"Pausing ({step.DelayMs} ms) [{stepNum}/{totalSteps}]");
                        }
                        else
                        {
                            string overrideTag = remote.OverrideFrequency ? " [OVERRIDE]" : "";
                            onStepProgress?.Invoke($"Transmitting {step.Label} @ {step.FrequencyMHz:F2} MHz{overrideTag} ({step.Repeats}x) [{stepNum}/{totalSteps}]");
                        }
                    },
                    cancellationToken: ct,
                    loopUntilCancelled: loopUntilCancelled);

            sw.Stop();
            onStepProgress?.Invoke(string.Empty);

            string overrideLog = remote.OverrideFrequency ? " [Override]" : "";
            string freqDetail = freqsUsed.Count > 1
                ? $" [{string.Join(", ", freqsUsed.Select(f => $"{f:F2} MHz"))}]"
                : "";

            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = $"{button.Actions.Count} action(s) executed ({totalBurstsFired} total bursts){overrideLog}{freqDetail}",
                FrequencyMHz = primaryFreq,
                TotalBursts = totalBurstsFired,
                DurationMs = sw.ElapsedMilliseconds,
                IsSimulated = _radio.TxIsLoopback,
                Status = "Success"
            });
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            onStepProgress?.Invoke(string.Empty);
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = "Transmission sequence cancelled by user",
                FrequencyMHz = primaryFreq,
                DurationMs = sw.ElapsedMilliseconds,
                Status = "Cancelled",
                IsSimulated = _radio.TxIsLoopback
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            onStepProgress?.Invoke(string.Empty);
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = $"Error: {ex.Message}",
                FrequencyMHz = primaryFreq,
                DurationMs = sw.ElapsedMilliseconds,
                Status = "Error",
                IsSimulated = _radio.TxIsLoopback
            });
        }
    }

    public string ExportRemoteToJson(VirtualRemote remote)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        return JsonSerializer.Serialize(remote, options);
    }

    public VirtualRemote? ImportRemoteFromJson(string json)
    {
        try
        {
            var remote = JsonSerializer.Deserialize<VirtualRemote>(json);
            if (remote != null)
            {
                EnsureGridLayout(remote);
                SetActiveRemote(remote);
                return remote;
            }
        }
        catch { }
        return null;
    }

    public VirtualRemote CreateCeilingFanPreset()
    {
        EnsureBuiltInPresetCaptures();

        var remote = new VirtualRemote
        {
            Name = "Living Room Ceiling Fan",
            DefaultFrequencyMHz = 433.92,
            DefaultTxPowerDb = 35.0,
            CanvasColumns = 6,
            ShowGridGuides = true
        };

        // Button 1: Fan Off / Power
        var btnOff = new VirtualRemoteButton
        {
            Label = "Fan Off",
            Icon = "bi-power",
            ColorAccent = "#ef4444", // Red
            KeyBinding = "0",
            GridX = 1,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Fan Off Burst",
                    SourceFilePath = "CeilingFan_Off.sub",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 2: Fan Low + Light Macro
        var btnMacro = new VirtualRemoteButton
        {
            Label = "Fan Low & Light",
            Icon = "bi-lightning-charge",
            ColorAccent = "#38bdf8", // Sky Blue
            KeyBinding = "M",
            GridX = 2,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Fan Speed 1 Burst",
                    SourceFilePath = "CeilingFan_Speed1.sub",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    RepeatCount = 8,
                    InterBurstGapMs = 20
                },
                new RemoteActionBlock
                {
                    ActionType = RemoteActionType.DelayPause,
                    Label = "Pause between commands",
                    DelayMs = 400
                },
                new RemoteActionBlock
                {
                    Label = "EV1527 Light Toggle",
                    SourceFilePath = "CeilingFan_Light.sub",
                    ProtocolName = "EV1527",
                    FrequencyMHz = 433.92,
                    RepeatCount = 8,
                    InterBurstGapMs = 20
                }
            }
        };

        // Button 3: Light Toggle
        var btnLight = new VirtualRemoteButton
        {
            Label = "Light Toggle",
            Icon = "bi-lightbulb",
            ColorAccent = "#facc15", // Amber Yellow
            KeyBinding = "L",
            GridX = 1,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "EV1527 Light Toggle",
                    SourceFilePath = "CeilingFan_Light.sub",
                    ProtocolName = "EV1527",
                    FrequencyMHz = 433.92,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 4: Speed 1
        var btnSpd1 = new VirtualRemoteButton
        {
            Label = "Speed 1 (Low)",
            Icon = "bi-fan",
            ColorAccent = "#10b981", // Emerald
            KeyBinding = "1",
            GridX = 2,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 1",
                    SourceFilePath = "CeilingFan_Speed1.sub",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 5: Speed 2
        var btnSpd2 = new VirtualRemoteButton
        {
            Label = "Speed 2 (Med)",
            Icon = "bi-fan",
            ColorAccent = "#06b6d4", // Cyan
            KeyBinding = "2",
            GridX = 3,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 2",
                    SourceFilePath = "CeilingFan_Speed2.sub",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 6: Speed 3
        var btnSpd3 = new VirtualRemoteButton
        {
            Label = "Speed 3 (High)",
            Icon = "bi-fan",
            ColorAccent = "#8b5cf6", // Purple
            KeyBinding = "3",
            GridX = 4,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 3",
                    SourceFilePath = "CeilingFan_Speed3.sub",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        var fanGroup = new VirtualRemoteGroup
        {
            Name = "Fan Speeds & Power",
            ColorAccent = "#38bdf8",
            GridX = 1,
            GridY = 1,
            Width = 4,
            Height = 2,
            Columns = 4,
            Buttons = new List<VirtualRemoteButton> { btnOff, btnSpd1, btnSpd2, btnSpd3 }
        };

        var lightGroup = new VirtualRemoteGroup
        {
            Name = "Light & Automation",
            ColorAccent = "#facc15",
            GridX = 5,
            GridY = 1,
            Width = 2,
            Height = 2,
            Columns = 2,
            Buttons = new List<VirtualRemoteButton> { btnLight, btnMacro }
        };

        remote.Groups.Add(fanGroup);
        remote.Groups.Add(lightGroup);
        return remote;
    }

    public VirtualRemote CreateKeyfobPreset()
    {
        EnsureBuiltInPresetCaptures();

        var remote = new VirtualRemote
        {
            Name = "4-Button Vehicle Keyfob",
            DefaultFrequencyMHz = 315.0,
            DefaultTxPowerDb = 40.0,
            CanvasColumns = 4,
            ShowGridGuides = true
        };

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Lock",
            Icon = "bi-lock-fill",
            ColorAccent = "#38bdf8",
            KeyBinding = "1",
            GridX = 1,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Lock", SourceFilePath = "Keyfob_Lock.sub", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, RepeatCount = 12, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Unlock",
            Icon = "bi-unlock-fill",
            ColorAccent = "#10b981",
            KeyBinding = "2",
            GridX = 2,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Unlock", SourceFilePath = "Keyfob_Unlock.sub", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, RepeatCount = 12, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Trunk",
            Icon = "bi-box-arrow-up",
            ColorAccent = "#f59e0b",
            KeyBinding = "3",
            GridX = 3,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Trunk", SourceFilePath = "Keyfob_Trunk.sub", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, RepeatCount = 15, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Panic",
            Icon = "bi-bell-fill",
            ColorAccent = "#ef4444",
            KeyBinding = "4",
            GridX = 4,
            GridY = 1,
            Width = 1,
            Height = 1,
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Panic", SourceFilePath = "Keyfob_Panic.sub", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, RepeatCount = 20, InterBurstGapMs = 25 }
            }
        });

        return remote;
    }

    public VirtualRemote CreateBlankRemote()
    {
        return new VirtualRemote
        {
            Name = "New Virtual Remote",
            DefaultFrequencyMHz = 433.92,
            DefaultTxPowerDb = 35.0,
            CanvasColumns = 6,
            ShowGridGuides = true,
            Buttons = new List<VirtualRemoteButton>(),
            Groups = new List<VirtualRemoteGroup>()
        };
    }
}
