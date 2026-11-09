using System;
using System.IO;
using RadioSignal.Dsp;

namespace RadioSignal.Capture
{
    public sealed record CaptureSnapshotResult(
        string FilePath,
        bool IsChannelized,
        double TunedFrequencyMHz,
        double SampleRateMHz,
        int SampleCount)
    {
        public double DurationMs => SampleRateMHz > 0 ? SampleCount / (SampleRateMHz * 1000.0) : 0.0;
    }

    /// <summary>
    /// Saves what the scope shows for a window of the current buffer, so the file opens later looking exactly the same.
    /// <list type="bullet">
    /// <item>Narrowband filter on: the envelope comes from the filtered, frequency-shifted, decimated channel, so that
    /// channel is what is saved: centred on the tuned frequency, at the decimated rate, offset 0. Everything outside the
    /// filter is gone; the file is a fraction of the size.</item>
    /// <item>Narrowband filter off: the envelope is the wideband power of every raw sample, which a decimated channel cannot
    /// reproduce, so the full-rate samples are kept, with the channel offset and filter in the sidecar.</item>
    /// </list>
    /// Either way the DC offset the view removed is removed in the file too, and the sidecar carries every per-capture
    /// setting (trigger, demodulation, ...), so reopening it needs no re-tuning.
    /// </summary>
    public static class CaptureSnapshot
    {
        public static CaptureSnapshotResult? Save(
            byte[] rawBuffer,
            DsoSettings viewSettings,
            double? startMs,
            double? endMs,
            string? customName = null,
            CaptureSnapshotSource? source = null,
            string? directory = null)
        {
            if (rawBuffer == null || rawBuffer.Length < 2)
                return null;

            var s = viewSettings.Clone();
            double rateMHz = s.SampleRateMHz;
            int totalRaw = rawBuffer.Length / 2;
            var (startRaw, endRaw) = VisibleSampleRange(totalRaw, rateMHz, startMs, endMs);
            if (endRaw <= startRaw)
                return null;

            double tunedMHz = Math.Round(s.CenterFrequencyMHz + s.FrequencyOffsetKHz / 1000.0, 6);
            source ??= new CaptureSnapshotSource();
            source.SourceCenterFrequencyMHz = s.CenterFrequencyMHz;
            source.SourceSampleRateMHz = rateMHz;
            source.SourceFrequencyOffsetKHz = s.FrequencyOffsetKHz;
            source.SourceChannelBandwidthKHz = s.ChannelBandwidthKHz;
            source.SourceNarrowbandFirFilter = s.EnableNarrowbandFirFilter;

            string name = string.IsNullOrWhiteSpace(customName)
                ? $"snapshot_{tunedMHz:F3}MHz_{DateTime.Now:yyyyMMdd_HHmmss}"
                : Path.GetFileNameWithoutExtension(CaptureManager.GetNextVersionedFilePath(
                    string.Empty,
                    Path.GetFileNameWithoutExtension(customName.Trim()) + ".cs8",
                    directory ?? CaptureManager.DefaultCaptureDirectory)); // never overwrite: a taken name gets _v2, _v3...
            string from = string.IsNullOrEmpty(source.SourceFileName) ? "" : $" from {source.SourceFileName}";

            if (!s.EnableNarrowbandFirFilter)
            {
                // The view subtracted the median I/Q of the whole buffer. Those are whole sbyte values, so subtracting them
                // here is exact: the saved bytes are the very samples the view processed.
                var (dcI, dcQ) = s.RemoveDcOffset ? ComplexF.EstimateHackRfDcOffset(rawBuffer) : (0f, 0f);
                int di = (int)dcI, dq = (int)dcQ;
                var bytes = new byte[(endRaw - startRaw) * 2];
                for (int i = 0; i < endRaw - startRaw; i++)
                {
                    int src = 2 * (startRaw + i);
                    bytes[2 * i] = unchecked((byte)(sbyte)Math.Clamp((sbyte)rawBuffer[src] - di, -128, 127));
                    bytes[2 * i + 1] = unchecked((byte)(sbyte)Math.Clamp((sbyte)rawBuffer[src + 1] - dq, -128, 127));
                }

                var tuning = CaptureDsoSettings.FromSettings(s);
                tuning.RemoveDcOffset = false;
                string path = CaptureManager.SaveRawIqCapture(
                    bytes, s.CenterFrequencyMHz, rateMHz, name, directory, tuning, source,
                    description: $"Snapshot at {tunedMHz:F3} MHz (wideband, {rateMHz:F2} MSPS){from}");
                return new CaptureSnapshotResult(path, IsChannelized: false, tunedMHz, rateMHz, bytes.Length / 2);
            }
            else
            {
                // Recompute the channel exactly as the scope did: the whole buffer (so the DC estimate and the decimation
                // phase match), then keep the visible part.
                int m = Math.Clamp(s.DecimationFactor, 1, 500);
                var raw = new ComplexF[totalRaw];
                int converted = ComplexF.ConvertFromHackRfBytes(rawBuffer, raw, removeDc: s.RemoveDcOffset);
                var channel = new ComplexF[Math.Max(1, converted / m)];
                int channelCount = new DecimatingFirFilter().Process(
                    raw, converted, channel,
                    rateMHz * 1_000_000.0,
                    s.ChannelAlreadyFiltered ? rateMHz * 1_000_000.0 : s.ChannelBandwidthKHz * 1_000.0, // as the view did
                    m,
                    s.FrequencyOffsetKHz * 1_000.0);

                int startOut = Math.Min(channelCount, startRaw / m);
                int endOut = Math.Min(channelCount, (endRaw + m - 1) / m);
                if (endOut <= startOut)
                    return null;

                var bytes = new byte[(endOut - startOut) * 2];
                ComplexF.ConvertToHackRfBytes(channel.AsSpan(startOut, endOut - startOut), bytes);

                double channelRateMHz = rateMHz / m;
                string path = CaptureManager.SaveRawIqCapture(
                    bytes, tunedMHz, channelRateMHz, name, directory, ChannelizedTuning(s, channelRateMHz), source,
                    description: $"Snapshot at {tunedMHz:F3} MHz (channel {s.ChannelBandwidthKHz:0.#} kHz, {channelRateMHz * 1000.0:0.##} kSPS){from}");
                return new CaptureSnapshotResult(path, IsChannelized: true, tunedMHz, channelRateMHz, bytes.Length / 2);
            }
        }

        /// <summary>
        /// Settings for a file that holds an already filtered, shifted and decimated channel: viewed as is, with no shift,
        /// no decimation and no DC removal, plus the trigger and demodulation settings it was saved with. The bandwidth
        /// stays the one it was filtered to and is marked as already applied, so the panel and the spectrum overlay show
        /// it while the FIR passes the samples through untouched (narrowing it later filters further).
        /// </summary>
        public static CaptureDsoSettings ChannelizedTuning(DsoSettings s, double channelRateMHz)
        {
            // A bandwidth wider than the channel rate was clipped to the rate by decimation: that is what the file holds
            double filteredKHz = Math.Round(Math.Min(
                s.ChannelAlreadyFiltered ? s.PrefilteredBandwidthKHz!.Value : s.ChannelBandwidthKHz,
                channelRateMHz * 1000.0), 3);

            var tuning = CaptureDsoSettings.FromSettings(s);
            tuning.FrequencyOffsetKHz = 0.0;
            tuning.EnableNarrowbandFirFilter = true;
            tuning.ChannelBandwidthKHz = filteredKHz;
            tuning.PrefilteredBandwidthKHz = filteredKHz;
            tuning.DecimationFactor = 1;
            tuning.RemoveDcOffset = false;
            return tuning;
        }

        /// <summary>The raw-sample range [start, end) for a visible window in ms (the whole buffer when none is given).</summary>
        public static (int Start, int End) VisibleSampleRange(int totalSamples, double sampleRateMHz, double? startMs, double? endMs)
        {
            if (startMs is not double a || endMs is not double b || sampleRateMHz <= 0 || b == a)
                return (0, totalSamples);

            double samplesPerMs = sampleRateMHz * 1000.0;
            int start = (int)Math.Clamp(Math.Round(Math.Min(a, b) * samplesPerMs), 0, totalSamples);
            int end = (int)Math.Clamp(Math.Round(Math.Max(a, b) * samplesPerMs), start, totalSamples);
            return end > start ? (start, end) : (0, totalSamples);
        }
    }
}
