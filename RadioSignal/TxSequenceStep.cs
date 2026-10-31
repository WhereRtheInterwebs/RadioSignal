using System;

namespace RadioSignal;

public enum TxSequenceStepType
{
    Signal,
    Delay
}

public class TxSequenceStep
{
    public TxSequenceStepType StepType { get; set; } = TxSequenceStepType.Signal;
    public int[]? TimingsUs { get; set; }
    public bool IsFsk { get; set; }
    public double FskDeviationKHz { get; set; } = 30.0;
    public bool InvertFsk { get; set; } = false;
    public int Repeats { get; set; } = 1;
    public int InterBurstGapMs { get; set; } = 0;
    public int DelayMs { get; set; } = 0;
    public double? FrequencyMHz { get; set; }
    public string? Label { get; set; }

    /// <summary>
    /// Pre-built interleaved signed 8-bit I/Q at the 8 MSPS TX rate, streamed as-is instead of synthesizing from TimingsUs
    /// (raw capture replay). FSK, deviation and gap settings do not apply.
    /// </summary>
    public byte[]? RawIqBytes { get; set; }

    public bool HasSignalData => (RawIqBytes is { Length: > 0 }) || (TimingsUs is { Length: > 0 });
}
