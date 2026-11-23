using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RadioSignal.Dsp;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// The band for a recorded capture (.cs8): its own centre and sample rate, with the channels of the preset band it
    /// was recorded in, or else a plain raster in the modulation guessed for it. The engine runs on it as on a band.
    /// </summary>
    public static class CaptureBand
    {
        /// <summary>The band's <see cref="ListeningPostBand.Id"/>: every capture shares it (noise settings are kept per band).</summary>
        public const string Id = "file";

        /// <summary>A capture's band, and why its modulation was picked.</summary>
        /// <param name="Band">The band to run the engine on.</param>
        /// <param name="Modulation">How its channels are demodulated.</param>
        /// <param name="Guessed">True when the modulation was guessed rather than asked for.</param>
        /// <param name="Reason">Why: the preset band it lies in, the scope's demodulation, or the frequency.</param>
        /// <param name="Preset">The preset band whose channels it uses, if any.</param>
        public sealed record Result(ListeningPostBand Band, ListeningPostModulation Modulation, bool Guessed, string Reason, ListeningPostBand? Preset);

        /// <summary>The modulation's short name, as bands show it.</summary>
        public static string ModeName(ListeningPostModulation modulation) => modulation switch
        {
            ListeningPostModulation.WidebandFm => "FM",
            ListeningPostModulation.NarrowbandFm => "NFM",
            ListeningPostModulation.Usb => "USB",
            ListeningPostModulation.Lsb => "LSB",
            _ => "AM",
        };

        /// <summary>
        /// Builds the band for a capture centred on <paramref name="centerMHz"/> at <paramref name="sampleRateMHz"/>.
        /// <paramref name="tunedMHz"/> is the frequency the scope was tuned to (its channel), heard as a channel of its
        /// own. <paramref name="modulation"/> null guesses it: from the preset band the capture lies in, then from the
        /// scope's demodulation (<paramref name="scopeMode"/>), then from the frequency.
        /// </summary>
        public static Result For(double centerMHz, double sampleRateMHz, double? tunedMHz = null,
            ListeningPostModulation? modulation = null, DemodulationMode scopeMode = DemodulationMode.Auto)
        {
            if (sampleRateMHz <= 0)
                throw new ArgumentOutOfRangeException(nameof(sampleRateMHz), "The sample rate must be above zero.");

            var preset = MatchPreset(centerMHz, sampleRateMHz, tunedMHz);
            ListeningPostModulation mode;
            string reason;
            bool guessed = modulation == null;
            if (modulation is { } asked)
            {
                mode = asked;
                reason = "chosen";
            }
            else if (preset != null)
            {
                mode = preset.Options.Modulation;
                reason = $"the capture lies in the {preset.Name} band";
            }
            else
            {
                (mode, reason) = GuessFromScope(centerMHz, tunedMHz, scopeMode);
            }

            // The preset's channels are used while its own modulation is kept
            if (preset != null && preset.Options.Modulation == mode)
            {
                var o = preset.Options;
                var options = new ListeningPostOptions
                {
                    CenterFrequencyMHz = centerMHz,
                    SampleRateMHz = sampleRateMHz,
                    FftSize = FftSizeFor(sampleRateMHz, o.SampleRateMHz / o.FftSize * 1e6),
                    ChannelsMHz = OffCenter(ListeningPostEngine.ChannelList(o), centerMHz, o.ChannelBandwidthKHz, tunedMHz),
                    Modulation = o.Modulation,
                    DeviationKHz = o.DeviationKHz,
                    AudioBandwidthKHz = o.AudioBandwidthKHz,
                    LsbBelowMHz = o.LsbBelowMHz,
                    PeakChannelsOnly = o.PeakChannelsOnly,
                    OccupiedWidthKHz = o.OccupiedWidthKHz,
                    MaxAsymmetryDb = o.MaxAsymmetryDb,
                    FilterBandwidthMHz = sampleRateMHz,
                    ChannelBandwidthKHz = o.ChannelBandwidthKHz,
                    DeemphasisMicroseconds = o.DeemphasisMicroseconds,
                    DetectIntervalSeconds = o.DetectIntervalSeconds,
                };
                return new Result(Make(options, $"{preset.Name} channels"), mode, guessed, reason, preset);
            }
            return new Result(Make(RasterOptions(centerMHz, sampleRateMHz, tunedMHz, mode), "every channel in the capture"), mode, guessed, reason, null);
        }

        /// <summary>
        /// The preset band with the most channels inside the capture: at least three, or the one the scope was tuned
        /// to. Null when there is none.
        /// </summary>
        public static ListeningPostBand? MatchPreset(double centerMHz, double sampleRateMHz, double? tunedMHz)
        {
            ListeningPostBand? best = null;
            int bestCount = 0;
            foreach (var band in ListeningPostBand.All)
            {
                double reachMHz = sampleRateMHz / 2 - band.Options.ChannelBandwidthKHz / 2000.0;
                var channels = ListeningPostEngine.ChannelList(band.Options);
                int count = channels.Count(mhz => Math.Abs(mhz - centerMHz) <= reachMHz);
                bool tunedOnOne = tunedMHz is double tuned &&
                    channels.Any(mhz => Math.Abs(mhz - tuned) * 1000 <= band.Options.ChannelBandwidthKHz / 2);
                if ((count >= 3 || (count > 0 && tunedOnOne)) && count > bestCount)
                {
                    best = band;
                    bestCount = count;
                }
            }
            return best;
        }

        /// <summary>The modulation for a capture in no preset band: the scope's demodulation, else the frequency's usual one.</summary>
        private static (ListeningPostModulation Mode, string Reason) GuessFromScope(double centerMHz, double? tunedMHz, DemodulationMode scopeMode)
        {
            if (scopeMode == DemodulationMode.FmFsk)
                return (ListeningPostModulation.NarrowbandFm, "the scope demodulated this capture as FM");
            if (scopeMode == DemodulationMode.AmOok)
                return (ListeningPostModulation.Am, "the scope demodulated this capture as AM");
            double mhz = tunedMHz ?? centerMHz;
            if (mhz is >= 87.5 and <= 108.0)
                return (ListeningPostModulation.WidebandFm, "FM broadcast is there");
            if (mhz is >= 25.0 and <= 30.0 || mhz is >= 108.0 and <= 137.0 || mhz < 25.0)
                return (ListeningPostModulation.Am, "voice there is usually AM");
            return (ListeningPostModulation.NarrowbandFm, "voice there is usually narrowband FM");
        }

        /// <summary>
        /// A plain raster across the whole capture in the modulation's usual spacing, aligned to it, plus the channel
        /// the scope was tuned to (which may sit off the raster) in place of the raster channels it overlaps.
        /// </summary>
        private static ListeningPostOptions RasterOptions(double centerMHz, double sampleRateMHz, double? tunedMHz, ListeningPostModulation mode)
        {
            var (spacingKHz, bandwidthKHz, occupiedKHz, binHz) = mode switch
            {
                ListeningPostModulation.WidebandFm => (100.0, 200.0, 150.0, 5000.0),
                ListeningPostModulation.NarrowbandFm => (12.5, 12.0, 10.0, 1250.0),
                // SSB is not channelised: 1 kHz steps, one station per signal
                ListeningPostModulation.Usb or ListeningPostModulation.Lsb => (1.0, 6.0, 2.4, 305.0),
                _ => (10.0, 10.0, 8.0, 1250.0),
            };
            double reachMHz = sampleRateMHz / 2 - bandwidthKHz / 2000.0;
            double step = spacingKHz / 1000.0;
            double first = Math.Ceiling((centerMHz - reachMHz) / step) * step;
            var channels = new List<double>();
            for (double mhz = first; mhz <= centerMHz + reachMHz + 1e-9; mhz += step)
            {
                double rounded = Math.Round(mhz, 6);
                if (tunedMHz is double tuned && Math.Abs(rounded - tuned) < step - 1e-9)
                    continue;
                channels.Add(rounded);
            }
            if (tunedMHz is double t && Math.Abs(t - centerMHz) <= reachMHz)
                channels.Add(Math.Round(t, 6));
            channels.Sort();
            return new ListeningPostOptions
            {
                CenterFrequencyMHz = centerMHz,
                SampleRateMHz = sampleRateMHz,
                FftSize = FftSizeFor(sampleRateMHz, binHz),
                ChannelsMHz = OffCenter(channels, centerMHz, bandwidthKHz, tunedMHz),
                Modulation = mode,
                DeviationKHz = 5.0,
                ChannelBandwidthKHz = bandwidthKHz,
                OccupiedWidthKHz = occupiedKHz,
                // Broadcast FM is symmetric about its carrier; voice need not be (tuning error alone moves it)
                MaxAsymmetryDb = mode == ListeningPostModulation.WidebandFm ? 10.0 : 100.0,
                FilterBandwidthMHz = sampleRateMHz,
                DetectIntervalSeconds = mode == ListeningPostModulation.WidebandFm ? 0.25 : 0.1,
                PeakChannelsOnly = ListeningPostEngine.IsSideband(mode),
            };
        }

        /// <summary>
        /// The channels without those on the capture's centre, where the radio's DC spike sits and would be heard as a
        /// station (the live bands keep their centres off their channels; a capture's centre is wherever it was tuned).
        /// The channel the scope was tuned to stays, wherever it is.
        /// </summary>
        private static double[] OffCenter(IEnumerable<double> channels, double centerMHz, double bandwidthKHz, double? tunedMHz) =>
            channels.Where(mhz => Math.Abs(mhz - centerMHz) * 1000 > bandwidthKHz / 2 || (tunedMHz is double t && Math.Abs(mhz - t) < 1e-6))
                .ToArray();

        /// <summary>The power-of-two transform that keeps bins about <paramref name="binHz"/> wide, within 1024 to 65536.</summary>
        private static int FftSizeFor(double sampleRateMHz, double binHz)
        {
            double wanted = sampleRateMHz * 1e6 / binHz;
            int size = 1024;
            while (size < 65536 && size * 1.5 < wanted)
                size <<= 1;
            return size;
        }

        private static ListeningPostBand Make(ListeningPostOptions options, string channels)
        {
            double low = options.CenterFrequencyMHz - options.SampleRateMHz / 2, high = options.CenterFrequencyMHz + options.SampleRateMHz / 2;
            string range = $"{low.ToString("0.###", CultureInfo.InvariantCulture)}–{high.ToString("0.###", CultureInfo.InvariantCulture)} MHz";
            string mode = ModeName(options.Modulation);
            return new ListeningPostBand(Id, "Recorded capture", range, mode, $"A recorded capture, {mode} on {channels}", options);
        }
    }
}
