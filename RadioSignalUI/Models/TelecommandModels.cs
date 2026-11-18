using System;
using System.Collections.Generic;
using RadioSignal.Capture;

namespace RadioSignalUI.Models;

public enum RemoteActionType
{
    TransmitSignal,
    DelayPause
}

public enum TelecommandButtonMode
{
    Click = 0,
    ClickAndHold = 1,
    ClickAndToggle = 2
}

public class RemoteActionBlock
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public RemoteActionType ActionType { get; set; } = RemoteActionType.TransmitSignal;
    public string Label { get; set; } = "Burst Action";

    // Signal details (if TransmitSignal)
    public string? SourceFilePath { get; set; }
    public double? FrequencyMHz { get; set; }
    public string? ProtocolName { get; set; }
    public ulong? PayloadCode { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int[] TimingsUs { get; set; } = Array.Empty<int>();
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;
    public bool InvertFsk { get; set; } = false;

    // Burst parameters
    private int _repeatCount = 1;
    public int RepeatCount
    {
        get => _repeatCount;
        set => _repeatCount = value < 1 ? 1 : value;
    }

    private int _interBurstGapMs = 0;
    public int InterBurstGapMs
    {
        get => _interBurstGapMs;
        set => _interBurstGapMs = value < 0 ? 0 : value;
    }

    // Delay parameters (if DelayPause)
    public int DelayMs { get; set; } = 500;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMissingFile { get; set; } = false;

    // Device-synthesized signal (if TransmitSignal and DeviceFile is set): the .device file this step is built from,
    // and the field values this button changes on top of the device's shared fields (e.g. "Button" = "Light").
    // TimingsUs is then synthesized from the device's protocol when the remote loads or the step is edited.
    public string? DeviceFile { get; set; }
    public Dictionary<string, string>? FieldOverrides { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDeviceSignal => !string.IsNullOrWhiteSpace(DeviceFile);

    /// <summary>Why the device signal could not be synthesized (missing device, protocol, layout or field); null when it was.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SynthesisError { get; set; }

    /// <summary>The device's fields as last synthesized for this step, for the Button Inspector's editors.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<RadioSignal.Protocols.DissectedFieldValue> DeviceFields { get; set; } = Array.Empty<RadioSignal.Protocols.DissectedFieldValue>();

    [System.Text.Json.Serialization.JsonIgnore]
    public RemoteDevice? Device { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? ResolvedHex { get; set; }
}

public class VirtualRemoteButton
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "New Button";
    public string Icon { get; set; } = "bi-broadcast";
    public string ColorAccent { get; set; } = "#38bdf8"; // Sky Blue
    public TelecommandButtonMode Mode { get; set; } = TelecommandButtonMode.Click;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HoldToStream
    {
        get => Mode == TelecommandButtonMode.ClickAndHold;
        set => Mode = value ? TelecommandButtonMode.ClickAndHold : (Mode == TelecommandButtonMode.ClickAndHold ? TelecommandButtonMode.Click : Mode);
    }

    public string? KeyBinding { get; set; } // Keyboard shortcut key or combo (e.g., "1", "Space", "Ctrl+Enter")
    public string? GamepadBinding { get; set; } // Controller button or combo, standard layout names (e.g., "A", "LB+A", "DPadUp")

    // Webhook: when enabled, the saved remote's button can be fired over HTTP (see TelecommandWebhookService).
    // The token is the secret that authorizes the call; the remote/button names in the URL are only for readability.
    public bool WebhookEnabled { get; set; }
    public string? WebhookToken { get; set; }

    // Grid Layout Coordinates & Span
    public int GridX { get; set; } = 1;
    public int GridY { get; set; } = 1;
    public int Width { get; set; } = 1;
    public int Height { get; set; } = 1;

    public List<RemoteActionBlock> Actions { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMissingCapture { get; set; } = false;

    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> MissingCaptureFiles { get; set; } = new();
}

public class VirtualRemoteGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Button Group";
    public string ColorAccent { get; set; } = "#38bdf8";
    public bool IsCollapsed { get; set; } = false;

    // Grid Layout Coordinates on Canvas & Internal Column Count
    public int GridX { get; set; } = 1;
    public int GridY { get; set; } = 1;
    public int Width { get; set; } = 4;
    public int Height { get; set; } = 1;
    public int Columns { get; set; } = 4;

    public List<VirtualRemoteButton> Buttons { get; set; } = new();
}

public class VirtualRemote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom Remote";

    [System.Text.Json.Serialization.JsonIgnore]
    public string? FilePath { get; set; }

    public double DefaultFrequencyMHz { get; set; } = 433.92;
    public double DefaultTxPowerDb { get; set; } = 35.0;
    public bool EnableAmp { get; set; } = false;
    public bool OverrideFrequency { get; set; } = false;

    // Canvas Grid Settings
    public int CanvasColumns { get; set; } = 6;
    public bool ShowGridGuides { get; set; } = true;

    public List<VirtualRemoteButton> Buttons { get; set; } = new();
    public List<VirtualRemoteGroup> Groups { get; set; } = new();
}

/// <summary>
/// Where the canvas context menu was opened: on a button, on an empty slot (canvas or group-relative), or on a group.
/// </summary>
public class TcContextMenuState
{
    public double ClientX { get; set; }
    public double ClientY { get; set; }
    public VirtualRemoteButton? Button { get; set; }
    public VirtualRemoteGroup? Group { get; set; }
    public int? SlotX { get; set; }
    public int? SlotY { get; set; }
}

public class TxLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string ButtonName { get; set; } = string.Empty;
    public string ActionSummary { get; set; } = string.Empty;
    public double FrequencyMHz { get; set; }
    public int TotalBursts { get; set; }
    public long DurationMs { get; set; }
    public bool IsSimulated { get; set; }
    public string Status { get; set; } = "Success";
}

public enum DragItemType
{
    ButtonPrimitive,
    ButtonGroupPrimitive,
    DelayPrimitive,
    LibrarySignal,
    CanvasButton,
    CanvasGroup,
    ResizeButton,
    ResizeGroup
}

public class DragTransferPayload
{
    public DragItemType ItemType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? SourceFileName { get; set; }
    public string? Icon { get; set; }
    public string? FilePath { get; set; }
    public string? FileFormat { get; set; } // "sub", "cs8", "proto", "device"
    /// <summary>Set for a "device" entry: the loaded .device file.</summary>
    public RemoteDevice? Device { get; set; }
    public double? FrequencyMHz { get; set; }
    public string? ProtocolName { get; set; }
    public ulong? PayloadCode { get; set; }
    public int[] TimingsUs { get; set; } = Array.Empty<int>();
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;
    public bool InvertFsk { get; set; } = false;
    public int DefaultRepeats { get; set; } = 1;
    public int DefaultDelayMs { get; set; } = 500;
    public int SourceIndex { get; set; } = -1;
    public string? SourceGroupId { get; set; } // null if standalone
    public VirtualRemoteButton? SourceButton { get; set; }
    public VirtualRemoteGroup? SourceGroup { get; set; }
    public TcGeneratorMetadata? GeneratorOptions { get; set; }
    /// <summary>The protocol field layout this capture is tagged with (its sidecar's FieldLayout), or null.</summary>
    public string? FieldLayout { get; set; }
    public int? TargetSlotX { get; set; }
    public int? TargetSlotY { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? DisplayCreatedAt => CreatedAt.HasValue && CreatedAt.Value != default ? CreatedAt.Value.ToString("yyyy-MM-dd HH:mm:ss") : null;

    /// <summary>Set for a Live entry: the in-memory Oscilloscope packet (PacketHistoryManager) this signal mirrors.</summary>
    public Guid? LivePacketId { get; set; }
    /// <summary>Live entry has replayable timings (exportable as .sub).</summary>
    public bool LiveHasSub { get; set; }
    /// <summary>Live entry still holds its raw I/Q window (savable as .cs8).</summary>
    public bool LiveHasCs8 { get; set; }

    public string GetSignalId()
    {
        if (LivePacketId.HasValue)
            return $"live:{LivePacketId.Value:N}:{FileFormat}"; // one packet is listed once as .sub and once as .cs8
        if (!string.IsNullOrWhiteSpace(FilePath))
        {
            try { return Path.GetFullPath(FilePath).ToLowerInvariant(); }
            catch { return FilePath.ToLowerInvariant(); }
        }
        if (PayloadCode.HasValue)
            return $"proto:{ProtocolName?.ToLowerInvariant()}:{PayloadCode.Value:x}";
        if (FileFormat == "proto" || string.IsNullOrWhiteSpace(FilePath))
            return $"proto:{ProtocolName?.ToLowerInvariant()}:{Title.ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(SourceFileName))
            return $"file:{SourceFileName.ToLowerInvariant()}";
        return Title.ToLowerInvariant();
    }
}

public static class TelecommandIcons
{
    public static readonly (string Icon, string Label)[] AvailableButtonIcons = new[]
    {
        ("bi-broadcast", "Broadcast"),
        ("bi-power", "Power"),
        ("bi-fan", "Fan"),
        ("bi-lightbulb", "Light"),
        ("bi-lightning-charge", "Macro / Turbo"),
        ("bi-lock-fill", "Lock"),
        ("bi-unlock-fill", "Unlock"),
        ("bi-box-arrow-up", "Trunk / Eject"),
        ("bi-bell-fill", "Bell / Alarm"),
        ("bi-arrow-up-circle", "Up / Open"),
        ("bi-arrow-down-circle", "Down / Close"),
        ("bi-arrow-left-circle", "Left"),
        ("bi-arrow-right-circle", "Right"),
        ("bi-volume-up", "Volume Up"),
        ("bi-volume-down", "Volume Down"),
        ("bi-volume-mute", "Mute"),
        ("bi-play-fill", "Play"),
        ("bi-pause-fill", "Pause"),
        ("bi-stop-fill", "Stop"),
        ("bi-gear", "Settings"),
        ("bi-controller", "Remote Control"),
        ("bi-door-open", "Door / Garage"),
        ("bi-shield-lock", "Security"),
        ("bi-key-fill", "Key")
    };

    public static string GetIconDisplayName(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return "Select Icon";
        var match = System.Linq.Enumerable.FirstOrDefault(AvailableButtonIcons, i => i.Icon == icon);
        if (!string.IsNullOrEmpty(match.Label)) return match.Label;
        return icon.StartsWith("bi-") ? icon.Substring(3) : icon;
    }
}
