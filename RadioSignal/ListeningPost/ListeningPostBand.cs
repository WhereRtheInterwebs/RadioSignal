using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// A band the Listening Post can take in whole: where to tune, how wide to capture, which channels to look on and
    /// how to demodulate them. Each fits in one capture of a HackRF (up to 20 MHz), so every channel in it is heard at
    /// once. Centres are kept off the channels, away from the radio's DC spike.
    /// </summary>
    /// <param name="Id">Stable name, for links and preferences.</param>
    /// <param name="Name">What the band is called.</param>
    /// <param name="Range">Its frequencies, for display.</param>
    /// <param name="Mode">The modulation's short name: FM, NFM or AM.</param>
    /// <param name="Description">One line on what is heard there.</param>
    /// <param name="Options">The engine settings.</param>
    public sealed record ListeningPostBand(string Id, string Name, string Range, string Mode, string Description, ListeningPostOptions Options)
    {
        /// <summary>US FM broadcast: 88.1 to 107.9 MHz every 200 kHz, stereo and RDS.</summary>
        public static readonly ListeningPostBand FmBroadcast = new("fm", "FM broadcast", "88–108 MHz", "FM",
            "Music and talk radio, in stereo with RDS", new ListeningPostOptions());

        /// <summary>
        /// VHF aviation: 118 to 137 MHz in 25 kHz channels, AM voice. Towers, approach, ground and aircraft; a
        /// transmission lasts seconds, so a channel is found the first time it keys up and lit while it talks.
        /// </summary>
        public static readonly ListeningPostBand Airband = new("air", "Airband", "118–137 MHz", "AM",
            "Towers, approach, ground and the aircraft they talk to",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 127.5125,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                FirstChannelMHz = 118.000,
                ChannelSpacingKHz = 25.0,
                LastChannelMHz = 136.975,
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Am,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// VHF marine, 156.000 to 162.025 MHz, and NOAA Weather Radio, 162.400 to 162.550 MHz: 25 kHz channels, FM
        /// voice at 5 kHz deviation. Channel 16 (156.800) is the calling and distress channel.
        /// </summary>
        public static readonly ListeningPostBand MarineWeather = new("marine", "Marine & weather", "156–162.55 MHz", "NFM",
            "Ships, harbours and the Coast Guard, and NOAA Weather Radio",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 159.2875,
                SampleRateMHz = 10.0,
                FftSize = 8192,
                FirstChannelMHz = 156.000,
                ChannelSpacingKHz = 25.0,
                LastChannelMHz = 162.550,
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 12.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 8.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// FRS and GMRS walkie-talkies: 462.5500 to 462.7250 MHz and 467.5500 to 467.7250 MHz in 12.5 kHz steps (the
        /// 22 FRS/GMRS channels and the GMRS repeater inputs), FM voice.
        /// </summary>
        public static readonly ListeningPostBand FrsGmrs = new("frs", "FRS / GMRS", "462–467 MHz", "NFM",
            "Walkie-talkies: the 22 FRS/GMRS channels and GMRS repeaters",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 465.14375,
                SampleRateMHz = 8.0,
                FftSize = 8192,
                ChannelsMHz = Steps(462.5500, 12.5, 15).Concat(Steps(467.5500, 12.5, 15)).ToArray(),
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 2.5,
                FilterBandwidthMHz = 7.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>Every band, in the order offered.</summary>
        public static IReadOnlyList<ListeningPostBand> All { get; } = new[] { FmBroadcast, Airband, MarineWeather, FrsGmrs };

        /// <summary>The band with this <see cref="Id"/>, or null.</summary>
        public static ListeningPostBand? Find(string? id) => All.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

        /// <summary>The width a channel takes on the band display.</summary>
        public double ChannelWidthMHz => (Options.ChannelsMHz != null ? Options.ChannelBandwidthKHz : Options.ChannelSpacingKHz) / 1000.0;

        /// <summary>Broadcast FM: stereo and RDS. The others carry voice only.</summary>
        public bool IsBroadcast => Options.Modulation == ListeningPostModulation.WidebandFm;

        private static IEnumerable<double> Steps(double firstMHz, double stepKHz, int count) =>
            Enumerable.Range(0, count).Select(i => Math.Round(firstMHz + i * stepKHz / 1000.0, 6));

        /// <summary>A frequency as the band's channels are named: 98.1, 156.8, 121.775, 462.5625.</summary>
        public static string FormatMHz(double mhz) => mhz.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture);
    }
}
