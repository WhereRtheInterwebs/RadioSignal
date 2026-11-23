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
    /// <param name="Mode">The modulation's short name: FM, NFM, AM, USB, LSB or SSB (both, by frequency).</param>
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

        /// <summary>
        /// AM broadcast, 530 to 1700 kHz every 10 kHz, with 4.5 kHz of audio. The HackRF is only specified down to
        /// 1 MHz and is deaf-ish below it, so a long wire (or an upconverter) helps; the radio sits at 2 MHz, above
        /// the band, so its DC spike is on no channel.
        /// </summary>
        public static readonly ListeningPostBand AmBroadcast = new("mw", "AM broadcast", "530–1700 kHz", "AM",
            "News, talk, sports and distant stations at night",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 2.0,
                SampleRateMHz = 4.0,
                FftSize = 8192,
                FirstChannelMHz = 0.530,
                ChannelSpacingKHz = 10.0,
                LastChannelMHz = 1.700,
                ChannelBandwidthKHz = 9.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Am,
                AudioBandwidthKHz = 4.5,
                FilterBandwidthMHz = 3.5,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The shortwave broadcast bands from 120 m to 15 m (2.3 to 19.02 MHz) every 5 kHz, plus the WWV time
        /// signals on 2.5, 10, 15 and 20 MHz, all in one 20 MHz capture. AM, with 3 kHz of audio so a station 5 kHz
        /// away stays out of the channel.
        /// </summary>
        public static readonly ListeningPostBand Shortwave = new("sw", "Shortwave broadcast", "2.3–20 MHz", "AM",
            "International broadcasters on every band from 120 m to 15 m, and WWV",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 11.0,
                SampleRateMHz = 20.0,
                FftSize = 32768,
                ChannelsMHz = Span(2.300, 2.495, 5).Append(2.500).Concat(Span(3.200, 3.400, 5)).Concat(Span(3.900, 4.000, 5))
                    .Concat(Span(4.750, 5.060, 5)).Concat(Span(5.900, 6.200, 5)).Concat(Span(7.200, 7.450, 5))
                    .Concat(Span(9.400, 9.900, 5)).Append(10.000).Concat(Span(11.600, 12.100, 5)).Concat(Span(13.570, 13.870, 5))
                    .Append(15.000).Concat(Span(15.100, 15.800, 5)).Concat(Span(17.480, 17.900, 5)).Concat(Span(18.900, 19.020, 5))
                    .Append(20.000).ToArray(),
                ChannelBandwidthKHz = 6.0,
                OccupiedWidthKHz = 4.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Am,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// HF voice on USB from 2 to 18 MHz: the North Atlantic and Caribbean oceanic air traffic families, the New
        /// York/Gander and Shannon VOLMET weather broadcasts, the US military HFGCS, the Coast Guard's aircraft,
        /// weather broadcasts and the maritime distress and ship-to-ship simplex channels. Channels are dial
        /// (suppressed-carrier) frequencies.
        /// </summary>
        public static readonly ListeningPostBand HfUtility = new("hf", "HF aviation & marine", "2.18–17.95 MHz", "USB",
            "Oceanic air traffic, VOLMET weather, the Coast Guard, ships and the HFGCS",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 10.0,
                SampleRateMHz = 20.0,
                FftSize = 32768,
                ChannelsMHz = new[]
                {
                    2182, 2887, 2899, 2962, 2971, 3016, 3413, 3455, 3476, 3485, 4125, 4146, 4149, 4426, 4675, 4724, 5505, 5520,
                    5550, 5598, 5616, 5649, 5696, 6215, 6224, 6227, 6230, 6501, 6577, 6586, 6604, 6622, 6739, 8291, 8294, 8297,
                    8764, 8825, 8831, 8846, 8864, 8879, 8891, 8906, 8918, 8957, 8983, 8992, 10051, 11175, 11279, 11309, 11330,
                    11336, 11387, 12290, 12353, 12356, 12359, 12362, 12365, 13089, 13200, 13264, 13270, 13291, 13297, 13306,
                    15016, 16420, 16528, 16531, 16534, 17314, 17907, 17946,
                }.Select(khz => khz / 1000.0).ToArray(),
                ChannelBandwidthKHz = 6.0,
                OccupiedWidthKHz = 2.4,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Usb,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The phone parts of the HF amateur bands (US General and Extra): 75/80 m 3.6–4.0 and 40 m 7.125–7.3 MHz on
        /// LSB, 20 m 14.15–14.35, 17 m 18.11–18.168 and 15 m 21.2–21.45 MHz on USB, every 1 kHz. SSB is not
        /// channelised, so a signal is placed on the 1 kHz step that best covers it; one a few hundred Hz off a step
        /// sounds high or low.
        /// </summary>
        public static readonly ListeningPostBand HfAmateur = new("hfham", "HF amateur SSB", "3.6–21.45 MHz", "SSB",
            "Ham voice on 80, 40, 20, 17 and 15 m",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 12.5,
                SampleRateMHz = 20.0,
                FftSize = 65536, // 305 Hz bins: fine enough to find the 300 Hz edge of a voice
                ChannelsMHz = Span(3.600, 3.999, 1).Concat(Span(7.125, 7.300, 1)).Concat(Span(14.150, 14.350, 1))
                    .Concat(Span(18.110, 18.168, 1)).Concat(Span(21.200, 21.450, 1)).ToArray(),
                ChannelBandwidthKHz = 6.0,
                OccupiedWidthKHz = 2.4,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Usb,
                LsbBelowMHz = 10.0,
                PeakChannelsOnly = true,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>The 40 CB channels on lower sideband: long-distance CB, mostly on channels 36 to 40 (38 LSB is the calling channel).</summary>
        public static readonly ListeningPostBand CitizensBandSsb = new("cbssb", "CB SSB", "26.965–27.405 MHz", "LSB",
            "Long-distance CB on single sideband, mostly channels 36–40",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 26.8,
                SampleRateMHz = 4.0,
                FftSize = 4096,
                ChannelsMHz = CitizensBand.Options.ChannelsMHz,
                ChannelBandwidthKHz = 6.0,
                OccupiedWidthKHz = 2.4,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Lsb,
                FilterBandwidthMHz = 3.5,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The FM part of the 10 m amateur band: 29.52 to 29.68 MHz every 20 kHz (repeater inputs, the 29.600
        /// calling frequency and repeater outputs). Busy when the band is open, quiet otherwise.
        /// </summary>
        public static readonly ListeningPostBand TenMetersFm = new("10m", "10 m FM", "29.52–29.68 MHz", "NFM",
            "Ham repeaters and simplex, often from far away",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 29.3,
                SampleRateMHz = 2.0,
                FftSize = 2048,
                ChannelsMHz = Steps(29.520, 20, 9).ToArray(),
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 1.75,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// VHF low band, 30.02 to 48.74 MHz every 20 kHz: rural sheriffs and fire departments, some state highway
        /// patrols, utilities, farms and forestry. The old 43–50 MHz cordless phone and baby monitor channels
        /// (43.72–44.48, 46.61–46.97 and 48.76–49.99 MHz) are left out.
        /// </summary>
        public static readonly ListeningPostBand VhfLowBand = new("lowband", "VHF low band", "30–48.7 MHz", "NFM",
            "Rural police and fire, highway patrols, utilities and farms",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 39.01,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                ChannelsMHz = Steps(30.020, 20, 684).Concat(Steps(44.500, 20, 105)).Concat(Steps(47.000, 20, 88)).ToArray(),
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The FM part of the 6 m amateur band, US band plan: the 52.525 national simplex frequency and 52.54 to
        /// 53.98 MHz every 20 kHz (simplex and repeaters). Summer brings openings from far away.
        /// </summary>
        public static readonly ListeningPostBand SixMeters = new("6m", "6 m amateur", "52.5–54 MHz", "NFM",
            "Ham repeaters and simplex, and summer openings",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 53.25,
                SampleRateMHz = 4.0,
                FftSize = 4096,
                ChannelsMHz = Steps(52.525, 15, 1).Concat(Steps(52.540, 20, 73)).ToArray(),
                ChannelBandwidthKHz = 10.0, // as on 2 m: 52.525 and 52.54 are only 15 kHz apart
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 3.5,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The 1.25 m amateur band: simplex 223.42 to 223.62 MHz (223.500 the national calling frequency) and the
        /// repeater outputs 223.94 to 224.98 MHz, every 20 kHz. FM voice at 5 kHz deviation.
        /// </summary>
        public static readonly ListeningPostBand OneTwentyFiveCentimeters = new("125cm", "1.25 m amateur", "223.4–225 MHz", "NFM",
            "Ham repeaters and simplex",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 223.75,
                SampleRateMHz = 4.0,
                FftSize = 4096,
                ChannelsMHz = Steps(223.420, 20, 11).Concat(Steps(223.940, 20, 53)).ToArray(),
                ChannelBandwidthKHz = 12.0,
                OccupiedWidthKHz = 10.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 5.0,
                FilterBandwidthMHz = 3.5,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// A 20 MHz slice of the military UHF airband (225–400 MHz), 233.025 to 252.975 MHz in 25 kHz channels with
        /// 243.000, the military guard frequency, in the middle. AM voice, as on the civil airband. The radio sits
        /// half a channel off 243.0, so its DC spike is on no channel.
        /// </summary>
        public static readonly ListeningPostBand MilitaryAirband = new("milair", "Military airband", "233–253 MHz", "AM",
            "Military aircraft, ranges and tankers, and 243.0 guard",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 243.0125,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                ChannelsMHz = Steps(233.025, 25, 799).ToArray(),
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.Am,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// UHF land mobile, 450.025 to 469.975 MHz on the 12.5 kHz raster: businesses, schools, security,
        /// construction, and what public safety is still analog. Much of the band is digital (DMR, P25, NXDN) now,
        /// which is heard as buzz rather than voice. It takes in the FRS/GMRS channels too.
        /// </summary>
        public static readonly ListeningPostBand UhfBusiness = new("uhf", "UHF business", "450–470 MHz", "NFM",
            "Shops, schools, security, construction and analog public safety",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 460.00625,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                ChannelsMHz = Steps(450.025, 12.5, 1597).ToArray(),
                ChannelBandwidthKHz = 10.0,
                OccupiedWidthKHz = 8.0,
                MaxAsymmetryDb = 100.0,
                Modulation = ListeningPostModulation.NarrowbandFm,
                DeviationKHz = 2.5,
                FilterBandwidthMHz = 20.0,
                DetectIntervalSeconds = 0.1,
            });

        /// <summary>
        /// The 33 cm amateur band's FM repeater outputs, 927.0125 to 927.9875 MHz every 12.5 kHz. The capture runs
        /// from 909 to 929 MHz, so the rest of the 902–928 MHz ISM band (hoppers, meters, sensors) shows on the band
        /// display too.
        /// </summary>
        public static readonly ListeningPostBand ThirtyThreeCentimeters = new("33cm", "33 cm amateur", "927–928 MHz", "NFM",
            "Ham repeaters, beside the 900 MHz ISM band",
            new ListeningPostOptions
            {
                CenterFrequencyMHz = 919.0,
                SampleRateMHz = 20.0,
                FftSize = 16384,
                ChannelsMHz = Steps(927.0125, 12.5, 79).ToArray(),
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
            AmBroadcast, HfUtility, Shortwave, HfAmateur, CitizensBand, CitizensBandSsb, TenMetersFm, VhfLowBand, SixMeters,
            FmBroadcast, Airband, TwoMeters, Murs, MarineWeather, Railroad, OneTwentyFiveCentimeters, MilitaryAirband,
            SeventyCentimeters, UhfBusiness, FrsGmrs, ThirtyThreeCentimeters,
        };

        /// <summary>The band with this <see cref="Id"/>, or null.</summary>
        public static ListeningPostBand? Find(string? id) => All.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

        /// <summary>The width a channel takes on the band display.</summary>
        public double ChannelWidthMHz => (Options.ChannelsMHz != null ? Options.ChannelBandwidthKHz : Options.ChannelSpacingKHz) / 1000.0;

        /// <summary>Broadcast FM: stereo and RDS. The others carry voice only.</summary>
        public bool IsBroadcast => Options.Modulation == ListeningPostModulation.WidebandFm;

        private static IEnumerable<double> Steps(double firstMHz, double stepKHz, int count) =>
            Enumerable.Range(0, count).Select(i => Math.Round(firstMHz + i * stepKHz / 1000.0, 6));

        /// <summary>From <paramref name="firstMHz"/> to <paramref name="lastMHz"/> inclusive, every <paramref name="stepKHz"/>.</summary>
        private static IEnumerable<double> Span(double firstMHz, double lastMHz, double stepKHz) =>
            Steps(firstMHz, stepKHz, (int)Math.Round((lastMHz - firstMHz) * 1000.0 / stepKHz) + 1);

        /// <summary>A frequency as the band's channels are named: 98.1, 156.8, 121.775, 462.5625.</summary>
        public static string FormatMHz(double mhz) => mhz.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture);
    }
}
