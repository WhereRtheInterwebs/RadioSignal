using System.Text.Json.Serialization;
using RadioSignal.Dsp;

namespace RadioSignal.Capture
{
    /// <summary>
    /// The scope settings a capture is meant to be viewed with, kept in its sidecar so the file opens looking the way it
    /// did when it was saved. Everything here belongs to one capture: channel, filter, demodulation and trigger. Display
    /// preferences (zoom window, chart points, peak hold) stay global and are not stored. A capture without one opens with
    /// <see cref="Defaults"/>, never with whatever the previous capture left behind.
    /// </summary>
    public sealed class CaptureDsoSettings
    {
        public double FrequencyOffsetKHz { get; set; }
        public bool EnableNarrowbandFirFilter { get; set; }
        public double ChannelBandwidthKHz { get; set; } = 500.0;
        public int DecimationFactor { get; set; } = 16;

        [JsonConverter(typeof(JsonStringEnumConverter<DemodulationMode>))]
        public DemodulationMode DemodulationMode { get; set; } = DemodulationMode.Auto;

        public bool InvertFskPolarity { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter<TriggerMode>))]
        public TriggerMode TriggerMode { get; set; } = TriggerMode.Auto;

        public bool UseManualTrigger { get; set; }
        public double ManualTriggerDb { get; set; } = 35.0;
        public double HysteresisDb { get; set; } = 3.0;
        public double MinPulseWidthUs { get; set; } = 80.0;

        /// <summary>See <see cref="DsoSettings.RemoveDcOffset"/>: false for files whose samples were saved already processed.</summary>
        public bool RemoveDcOffset { get; set; } = true;

        /// <summary>See <see cref="DsoSettings.PrefilteredBandwidthKHz"/>: the bandwidth the samples were already filtered to, if any.</summary>
        public double? PrefilteredBandwidthKHz { get; set; }

        public static CaptureDsoSettings FromSettings(DsoSettings s) => new()
        {
            FrequencyOffsetKHz = s.FrequencyOffsetKHz,
            EnableNarrowbandFirFilter = s.EnableNarrowbandFirFilter,
            ChannelBandwidthKHz = s.ChannelBandwidthKHz,
            DecimationFactor = s.DecimationFactor,
            DemodulationMode = s.DemodulationMode,
            InvertFskPolarity = s.InvertFskPolarity,
            TriggerMode = s.TriggerMode,
            UseManualTrigger = s.UseManualTrigger,
            ManualTriggerDb = s.ManualTriggerDb,
            HysteresisDb = s.HysteresisDb,
            MinPulseWidthUs = s.MinPulseWidthUs,
            RemoveDcOffset = s.RemoveDcOffset,
            PrefilteredBandwidthKHz = s.PrefilteredBandwidthKHz,
        };

        /// <summary>The settings a fresh scope starts with (decimation is left to the caller, which picks it from the file's rate).</summary>
        public static CaptureDsoSettings Defaults() => FromSettings(new DsoSettings());

        public void ApplyTo(DsoSettings s, bool includeDecimation = true)
        {
            s.FrequencyOffsetKHz = FrequencyOffsetKHz;
            s.EnableNarrowbandFirFilter = EnableNarrowbandFirFilter;
            s.ChannelBandwidthKHz = ChannelBandwidthKHz;
            if (includeDecimation)
                s.DecimationFactor = DecimationFactor;
            s.DemodulationMode = DemodulationMode;
            s.InvertFskPolarity = InvertFskPolarity;
            s.TriggerMode = TriggerMode;
            s.UseManualTrigger = UseManualTrigger;
            s.ManualTriggerDb = ManualTriggerDb;
            s.HysteresisDb = HysteresisDb;
            s.MinPulseWidthUs = MinPulseWidthUs;
            s.RemoveDcOffset = RemoveDcOffset;
            s.PrefilteredBandwidthKHz = PrefilteredBandwidthKHz;
        }
    }

    /// <summary>Where a snapshot was cut from, for the record (nothing reads it back to process the file).</summary>
    public sealed class CaptureSnapshotSource
    {
        public string? SourceFileName { get; set; }
        /// <summary>Start of the snapshot in the source file's timeline, when the source was a file.</summary>
        public double? SourceStartMs { get; set; }
        public double SourceCenterFrequencyMHz { get; set; }
        public double SourceSampleRateMHz { get; set; }
        public double SourceFrequencyOffsetKHz { get; set; }
        public double SourceChannelBandwidthKHz { get; set; }
        public bool SourceNarrowbandFirFilter { get; set; }
    }
}
