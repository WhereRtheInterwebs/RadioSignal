using System;
using System.Collections.Generic;

namespace RadioSignalUI.Models;

public enum RemoteActionType
{
    TransmitSignal,
    DelayPause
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
    public int[] TimingsUs { get; set; } = Array.Empty<int>();
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;

    // Burst parameters
    public int RepeatCount { get; set; } = 10;
    public int InterBurstGapMs { get; set; } = 25;

    // Delay parameters (if DelayPause)
    public int DelayMs { get; set; } = 500;
}

public class VirtualRemoteButton
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "New Button";
    public string Icon { get; set; } = "bi-broadcast";
    public string ColorAccent { get; set; } = "#38bdf8"; // Sky Blue
    public bool HoldToStream { get; set; } = false;

    public List<RemoteActionBlock> Actions { get; set; } = new();
}

public class VirtualRemoteGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Button Group";
    public string ColorAccent { get; set; } = "#38bdf8";
    public bool IsCollapsed { get; set; } = false;

    public List<VirtualRemoteButton> Buttons { get; set; } = new();
}

public class VirtualRemote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom Remote";
    public double DefaultFrequencyMHz { get; set; } = 433.92;
    public double DefaultTxPowerDb { get; set; } = 35.0;
    public bool OverrideFrequency { get; set; } = false;
    public List<VirtualRemoteButton> Buttons { get; set; } = new();
    public List<VirtualRemoteGroup> Groups { get; set; } = new();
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
    CanvasGroup
}

public class DragTransferPayload
{
    public DragItemType ItemType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? SourceFileName { get; set; }
    public string? Icon { get; set; }
    public string? FilePath { get; set; }
    public string? FileFormat { get; set; } // "sub", "cs8", "proto"
    public double? FrequencyMHz { get; set; }
    public string? ProtocolName { get; set; }
    public ulong? PayloadCode { get; set; }
    public int[] TimingsUs { get; set; } = Array.Empty<int>();
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;
    public int DefaultRepeats { get; set; } = 10;
    public int DefaultDelayMs { get; set; } = 500;
    public int SourceIndex { get; set; } = -1;
    public string? SourceGroupId { get; set; } // null if standalone
    public VirtualRemoteButton? SourceButton { get; set; }
    public VirtualRemoteGroup? SourceGroup { get; set; }
}
