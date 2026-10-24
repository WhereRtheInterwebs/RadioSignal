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
}
