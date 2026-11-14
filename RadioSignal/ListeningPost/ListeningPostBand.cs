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

        /// <summary>
        /// Citizens Band: the 40 channels from 26.965 to 27.405 MHz (10 kHz apart, skipping the five radio-control
        /// slots), AM voice. Channel 19 (27.185) is the highway channel. SSB on 36–40 is heard but not understood.
        /// The radio is tuned below the band so its DC spike sits on no channel.
        /// </summary>
        public static readonly ListeningPostBand CitizensBand = new("cb", "CB radio", "26.965–27.405 MHz", "AM",
            "Truckers, farmers and hobbyists on the 40 CB channels",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 26.8,
                SampleRateMHz = 4.0,
                FftSize = 4096,
                ChannelsMHz = Steps(26.965, 10, 3).Concat(Steps(27.005, 10, 4)).Concat(Steps(27.055, 10, 4))
                    .Concat(Steps(27.105, 10, 4)).Concat(Steps(27.155, 10, 4)).Concat(Steps(27.205, 10, 21)).ToArray(),
                ChannelBandwidthKHz = 8.0,
                OccupiedWidthKHz = 6.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Am,
                FilterBandwidthMHz = 3.5,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The FM part of the 2 m amateur band, US band plan: repeater outputs 145.11 to 145.49 MHz (20 kHz apart),
        /// the ISS voice downlink on 145.800, and 146.01 to 147.99 MHz every 15 kHz (repeater inputs and outputs and
        /// the simplex channels, 146.52 the national calling frequency). FM voice at 5 kHz deviation.
        /// </summary>
        public static readonly ListeningPostBand TwoMeters = new("2m", "2 m amateur", "145.1–148 MHz", "NFM",
            "Ham repeaters, simplex and the ISS",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 146.1975,
                SampleRateMHz = 8.0,
                FftSize = 8192,
                ChannelsMHz = Steps(145.110, 20, 20).Append(145.800).Concat(Steps(146.010, 15, 133)).ToArray(),
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 7.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// MURS, the licence-free VHF channels: 151.820, 151.880 and 151.940 MHz (narrow) and 154.570 and 154.600
        /// (wide, the "blue dot" and "green dot" of business radios). FM voice.
        /// </summary>
        public static readonly ListeningPostBand Murs = new("murs", "MURS", "151.8–154.6 MHz", "NFM",
            "Licence-free VHF: farms, shops, drive-throughs and hunters",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 153.2,
                SampleRateMHz = 8.0,
                FftSize = 8192,
                ChannelsMHz = new[] { 151.820, 151.880, 151.940, 154.570, 154.600 },
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 2.5,
                FilterBandwidthMHz = 7.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// North American railroads: the AAR channels 007 to 097, 160.215 to 161.565 MHz every 15 kHz, narrowband FM
        /// voice. Road, yard and dispatcher channels, and the automated defect detectors that call out each train.
        /// </summary>
        public static readonly ListeningPostBand Railroad = new("rail", "Railroad", "160.2–161.6 MHz", "NFM",
            "Train crews, dispatchers, yards and trackside defect detectors",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 160.8975,
                SampleRateMHz = 8.0,
                FftSize = 8192,
                ChannelsMHz = Steps(160.215, 15, 91).ToArray(),
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 2.5,
                FilterBandwidthMHz = 7.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The FM repeater part of the 70 cm amateur band, US band plan: 442 to 450 MHz on a 12.5 kHz raster, so
        /// repeaters on either 25 kHz alignment and the narrowband splits are all heard; 446.000 is the national
        /// simplex frequency. FM voice at 5 kHz deviation. The radio sits below the band, as for airband, so its DC
        /// spike is on no channel.
        /// </summary>
        public static readonly ListeningPostBand SeventyCentimeters = new("70cm", "70 cm amateur", "442–450 MHz", "NFM",
            "Ham repeaters and simplex",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 440.5,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                ChannelsMHz = Steps(442.000, 12.5, 640).ToArray(),
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>Every band, in the order offered: by frequency.</summary>
        public static IReadOnlyList<ListeningPostBand> All { get; } = new[]
        {
            CitizensBand, FmBroadcast, Airband, TwoMeters, Murs, MarineWeather, Railroad, SeventyCentimeters, FrsGmrs,
        };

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
