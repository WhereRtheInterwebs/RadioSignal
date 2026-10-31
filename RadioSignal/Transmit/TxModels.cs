using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Transmit
{
    /// <summary>
    /// Where a transmission's I/Q samples go, resolved from <c>RadioPipeline.TxUseHardware</c>,
    /// <c>TxRecordFile</c> and whether a HackRF is connected.
    /// </summary>
    public enum TxOutputMode
    {
        HackRf,
        /// <summary>Transmit on the HackRF and record the identical bytes to a .cs8 file.</summary>
        HackRfWithFileTap,
        /// <summary>Real TX I/Q (plus offset/noise channel model) fed into the oscilloscope.</summary>
        Loopback,
        /// <summary>Loopback, plus a real-time paced .cs8 file of exactly what the HackRF would have received.</summary>
        LoopbackWithFileTap
    }

    public sealed record TxSessionInfo(
        double CenterFrequencyMHz,
        double SampleRateMHz,
        double TxVgaGainDb,
        bool EnableAmp,
        string Description);

    /// <summary>
    /// A stretch of time where the producer fell behind and the radio would have run its ring buffer dry.
    /// </summary>
    public readonly record struct TxUnderrun(double AtMs, double DurationMs);

    public sealed class TxSinkStats
    {
        private readonly List<TxUnderrun> _underruns = new();

        /// <summary>Bytes written by the TX scheduler (signal, silence and drain cushions).</summary>
        public long BytesWritten { get; internal set; }

        /// <summary>Shallowest ring depth observed between writes after the stream was primed, or -1 if never measured.</summary>
        public long MinQueuedBytes { get; internal set; } = -1;

        /// <summary>Writes that found the ring below one USB transfer (256 KB) — close to a hardware underrun.</summary>
        public int NearUnderruns { get; internal set; }

        public IReadOnlyList<TxUnderrun> Underruns => _underruns;
        public double TotalUnderrunMs => _underruns.Sum(u => u.DurationMs);

        /// <summary>Records a gap; one that starts where the previous gap ended is the same stall and extends it.</summary>
        internal void AddUnderrun(TxUnderrun underrun)
        {
            if (_underruns.Count > 0)
            {
                var last = _underruns[^1];
                if (Math.Abs(last.AtMs + last.DurationMs - underrun.AtMs) < 1e-6)
                {
                    _underruns[^1] = last with { DurationMs = last.DurationMs + underrun.DurationMs };
                    return;
                }
            }
            _underruns.Add(underrun);
        }

        internal void ObserveQueueDepth(long queuedBytes, long nearUnderrunThreshold)
        {
            if (MinQueuedBytes < 0 || queuedBytes < MinQueuedBytes)
                MinQueuedBytes = queuedBytes;
            if (queuedBytes < nearUnderrunThreshold)
                NearUnderruns++;
        }

        public string Summarize()
        {
            string depth = MinQueuedBytes >= 0 ? $", min ring depth {MinQueuedBytes / 1024} KB" : "";
            if (_underruns.Count == 0)
                return $"0 underruns{depth}";

            string where = string.Join(", ", _underruns.Take(5).Select(u => $"{u.DurationMs:F1} ms @ {u.AtMs:F0} ms"));
            if (_underruns.Count > 5) where += ", …";
            return $"{_underruns.Count} underrun(s), {TotalUnderrunMs:F1} ms total gap ({where}){depth}";
        }
    }

    public sealed class TxSessionResult
    {
        public string SinkName { get; init; } = string.Empty;
        public TxOutputMode Mode { get; init; }
        public double CenterFrequencyMHz { get; init; }
        public IReadOnlyList<string> FilePaths { get; init; } = Array.Empty<string>();
        public TxSinkStats Stats { get; init; } = new();
        public bool Cancelled { get; init; }
        public Exception? Error { get; init; }
        public bool IsLoopback => Mode is TxOutputMode.Loopback or TxOutputMode.LoopbackWithFileTap;
    }
}
