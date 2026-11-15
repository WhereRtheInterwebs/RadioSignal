namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>
/// The built-in, offline US band plan: what each range of spectrum is allocated to (simplified from the FCC Table of
/// Frequency Allocations, 1 MHz to 7 GHz, the HackRF's reach) and the well-known channels inside them. It answers
/// for everything the FCC's licence data cannot: federal spectrum (NTIA-assigned, so absent from ULS) and the bands
/// where nobody is licensed individually (ISM, FRS, CB, MURS, Part 15).
/// </summary>
public static class BandPlan
{
    /// <summary>A range of spectrum and what it is for.</summary>
    public sealed record Segment(double LowMHz, double HighMHz, string Name, string Detail, bool Unlicensed = false, bool Federal = false)
    {
        public double WidthMHz => HighMHz - LowMHz;
        public bool Contains(double mhz) => mhz >= LowMHz && mhz < HighMHz;
    }

    /// <summary>One named channel.</summary>
    public sealed record Channel(double MHz, string Name, string Detail, bool Unlicensed = false, bool Federal = false);

    public static IReadOnlyList<Segment> Segments { get; } = BuildSegments();
    public static IReadOnlyList<Channel> Channels { get; } = BuildChannels();

    /// <summary>
    /// The band plan's answer for <paramref name="mhz"/>: the nearest named channel within the tolerance first (if
    /// any), then every segment that holds the frequency, narrowest first.
    /// </summary>
    public static IReadOnlyList<FrequencyMatch> Lookup(double mhz, double bandwidthKHz = 12.5)
    {
        var result = new List<FrequencyMatch>();
        // Half the signal's width, at least 2.5 kHz (tuning error), at most 50 kHz so a wide signal doesn't grab
        // a neighbour's name
        double tolMHz = Math.Clamp(bandwidthKHz / 2, 2.5, 50) / 1000;
        var channel = Channels.Where(c => Math.Abs(c.MHz - mhz) <= tolMHz + 1e-9)
            .OrderBy(c => Math.Abs(c.MHz - mhz)).FirstOrDefault();
        if (channel != null)
            result.Add(new FrequencyMatch
            {
                Source = FrequencySource.BandPlan,
                Title = channel.Name,
                Detail = channel.Detail,
                FrequencyHz = (long)Math.Round(channel.MHz * 1e6),
                Unlicensed = channel.Unlicensed,
                Federal = channel.Federal,
            });
        foreach (var seg in Segments.Where(s => s.Contains(mhz)).OrderBy(s => s.WidthMHz))
            result.Add(new FrequencyMatch
            {
                Source = FrequencySource.BandPlan,
                Title = seg.Name,
                Detail = seg.Detail,
                Unlicensed = seg.Unlicensed,
                Federal = seg.Federal,
            });
        return result;
    }

    /// <summary>The broadcast service whose stations sit on this frequency, if any.</summary>
    public static BroadcastService? BroadcastServiceFor(double mhz) => mhz switch
    {
        >= 0.530 and < 1.710 => BroadcastService.Am,
        >= 87.7 and < 108.0 => BroadcastService.Fm,
        >= 54 and < 72 or >= 76 and < 88 or >= 174 and < 216 or >= 470 and < 608 => BroadcastService.Tv,
        _ => null,
    };

    /// <summary>The US TV RF channel whose 6 MHz holds <paramref name="mhz"/>, or null.</summary>
    public static int? TvChannelAt(double mhz) => mhz switch
    {
        >= 54 and < 72 => 2 + (int)((mhz - 54) / 6),
        >= 76 and < 88 => 5 + (int)((mhz - 76) / 6),
        >= 174 and < 216 => 7 + (int)((mhz - 174) / 6),
        >= 470 and < 608 => 14 + (int)((mhz - 470) / 6),
        _ => null,
    };

    /// <summary>The lower edge of a US TV RF channel, MHz, or null if there's no such channel.</summary>
    public static double? TvChannelLowMHz(int channel) => channel switch
    {
        >= 2 and <= 4 => 54 + (channel - 2) * 6,
        >= 5 and <= 6 => 76 + (channel - 5) * 6,
        >= 7 and <= 13 => 174 + (channel - 7) * 6,
        >= 14 and <= 36 => 470 + (channel - 14) * 6,
        _ => null,
    };

    private static List<Segment> BuildSegments()
    {
        const string ntia = "Federal government; assigned by the NTIA, so not in FCC licence data";
        return
        [
            // MF / HF
            new(0.530, 1.710, "AM broadcast", "Medium-wave AM stations, 10 kHz channels"),
            new(1.800, 2.000, "160 m amateur", "Ham radio, CW and SSB"),
            new(2.4995, 2.5005, "WWV time signal", "NIST time and frequency, 2.5 MHz", Federal: true),
            new(3.500, 4.000, "80 m amateur", "Ham radio, CW, digital and SSB"),
            new(4.9995, 5.0005, "WWV time signal", "NIST time and frequency, 5 MHz", Federal: true),
            new(5.3305, 5.4065, "60 m amateur", "Ham radio, five channels"),
            new(7.000, 7.300, "40 m amateur", "Ham radio, CW, digital and SSB"),
            new(9.9995, 10.0005, "WWV time signal", "NIST time and frequency, 10 MHz", Federal: true),
            new(10.100, 10.150, "30 m amateur", "Ham radio, CW and digital"),
            new(14.000, 14.350, "20 m amateur", "Ham radio, CW, digital and SSB"),
            new(14.9995, 15.0005, "WWV time signal", "NIST time and frequency, 15 MHz", Federal: true),
            new(18.068, 18.168, "17 m amateur", "Ham radio"),
            new(21.000, 21.450, "15 m amateur", "Ham radio"),
            new(24.890, 24.990, "12 m amateur", "Ham radio"),
            new(26.960, 27.410, "Citizens Band", "40 AM/SSB channels, no licence needed", Unlicensed: true),
            new(28.000, 29.700, "10 m amateur", "Ham radio, incl. FM repeaters above 29.5"),
            new(1.0, 30.0, "HF", "Shortwave: international broadcast, maritime, aviation (HF), amateur, fixed"),
            // VHF
            new(30.0, 50.0, "VHF low band", "Land mobile (public safety, business), and federal/military"),
            new(50.0, 54.0, "6 m amateur", "Ham radio: SSB/CW near 50.1, FM repeaters above 51"),
            new(54.0, 72.0, "VHF TV (ch 2–4)", "Low-VHF television"),
            new(72.0, 76.0, "72–76 MHz fixed/mobile", "RC models (72 MHz), assistive listening, paging; 75 MHz aero marker"),
            new(76.0, 88.0, "VHF TV (ch 5–6)", "Low-VHF television"),
            new(88.0, 108.0, "FM broadcast", "FM stations, 200 kHz channels, 88.1–107.9"),
            new(108.0, 118.0, "Aeronautical navigation", "VOR and ILS localizer beacons", Federal: true),
            new(118.0, 137.0, "VHF airband", "Air traffic control and aircraft voice, AM. FAA facilities are federal; UNICOM, FBO and aircraft are FCC-licensed"),
            new(137.0, 138.0, "Weather satellites", "NOAA APT and Meteor LRPT downlinks", Federal: true),
            new(138.0, 144.0, "Federal VHF", ntia, Federal: true),
            new(144.0, 148.0, "2 m amateur", "Ham radio: SSB, APRS, satellites, FM repeaters and simplex"),
            new(148.0, 150.8, "Federal VHF", ntia, Federal: true),
            new(150.8, 157.45, "VHF high-band land mobile", "Business, public safety, utilities"),
            new(156.0, 162.025, "VHF marine", "Ships, coast stations and AIS, FM voice"),
            new(157.45, 161.575, "VHF high-band land mobile", "Business, public safety, railroads (160.2–161.6)"),
            new(159.81, 161.565, "Railroad (AAR channels)", "Railroad road, yard and dispatch channels"),
            new(162.0125, 173.2, "Federal VHF", ntia, Federal: true),
            new(162.3875, 162.5625, "NOAA Weather Radio", "National Weather Service broadcasts, seven channels", Federal: true),
            new(173.2, 174.0, "VHF land mobile", "Business and public safety"),
            new(174.0, 216.0, "VHF TV (ch 7–13)", "High-VHF television"),
            new(216.0, 220.0, "216–220 MHz", "AMTS, low-power telemetry and assistive listening"),
            new(219.0, 220.0, "1.25 m amateur (secondary)", "Ham radio digital links"),
            new(222.0, 225.0, "1.25 m amateur", "Ham radio, FM repeaters and simplex"),
            new(225.0, 400.0, "UHF military aviation", "Military air traffic and satellite links; 243.0 is military guard", Federal: true),
            // UHF
            new(400.15, 406.0, "Meteorological aids", "Radiosondes (weather balloons), ~400–406 MHz", Federal: true),
            new(406.0, 406.1, "Emergency beacons", "406 MHz EPIRB, ELT and PLB distress beacons to COSPAS-SARSAT"),
            new(406.1, 420.0, "Federal UHF", ntia, Federal: true),
            new(420.0, 450.0, "70 cm amateur", "Ham radio (shared with federal radar): ATV, satellites, FM repeaters"),
            new(433.05, 434.79, "433 MHz ISM / LPD", "Sensors, key fobs, weather stations, LoRa (Part 15)", Unlicensed: true),
            new(450.0, 470.0, "UHF land mobile", "Business, public safety, GMRS/FRS, broadcast auxiliary"),
            new(462.5375, 462.7375, "FRS / GMRS", "Family Radio Service and GMRS simplex/repeater outputs"),
            new(467.5375, 467.7375, "FRS / GMRS", "FRS channels 8–14 and GMRS repeater inputs"),
            new(470.0, 608.0, "UHF TV (ch 14–36)", "UHF television; some cities also have land mobile on 470–512"),
            new(608.0, 614.0, "Radio astronomy / WMTS", "Channel 37: radio astronomy and medical telemetry"),
            new(614.0, 698.0, "600 MHz mobile", "LTE/5G (band 71)"),
            new(698.0, 806.0, "700 MHz mobile & public safety", "LTE bands 12/13/14/17; FirstNet and public safety narrowband 769–775/799–805"),
            new(806.0, 824.0, "800 MHz land mobile (talk-in)", "Public safety and business trunked radio, mobile transmit"),
            new(824.0, 849.0, "850 MHz cellular (uplink)", "Phones to towers (LTE band 5)"),
            new(851.0, 869.0, "800 MHz land mobile (base)", "Public safety and business trunked radio, sites transmit"),
            new(869.0, 894.0, "850 MHz cellular (downlink)", "Towers to phones (LTE band 5)"),
            new(896.0, 901.0, "900 MHz land mobile", "Broadband/narrowband (mobile transmit)"),
            new(902.0, 928.0, "902–928 MHz ISM", "Part 15: LoRa, meters, sensors, hoppers, cordless; 33 cm amateur shares it", Unlicensed: true),
            new(928.0, 960.0, "900 MHz fixed, paging & land mobile", "Paging (929–932), MAS, 935–940 trunked base"),
            new(960.0, 1215.0, "Aeronautical navigation (L-band)", "DME/TACAN, ADS-B 1090 and UAT 978, transponders", Federal: true),
            new(1215.0, 1240.0, "GNSS L2", "GPS L2 and other satellite navigation", Federal: true),
            new(1240.0, 1300.0, "23 cm amateur", "Ham radio (shared with radar and Galileo E6)"),
            new(1300.0, 1390.0, "Long-range radar", "Air route surveillance radar", Federal: true),
            new(1525.0, 1559.0, "Mobile satellite (L-band)", "Inmarsat and Ligado downlinks"),
            new(1559.0, 1610.0, "GNSS L1", "GPS L1, Galileo E1, GLONASS L1, BeiDou B1", Federal: true),
            new(1610.0, 1626.5, "Mobile satellite", "Iridium (1616–1626.5) and Globalstar uplinks"),
            new(1675.0, 1710.0, "Weather satellites (L-band)", "GOES and polar-orbiter HRPT/HRIT downlinks", Federal: true),
            new(1710.0, 1780.0, "AWS (uplink)", "LTE/5G bands 4/66, phones to towers"),
            new(1850.0, 1915.0, "PCS (uplink)", "LTE/5G bands 2/25, phones to towers"),
            new(1930.0, 1995.0, "PCS (downlink)", "LTE/5G bands 2/25, towers to phones"),
            new(2110.0, 2200.0, "AWS (downlink)", "LTE/5G bands 4/66, towers to phones"),
            new(2305.0, 2360.0, "WCS & satellite radio", "SiriusXM 2320–2345; WCS LTE band 30"),
            new(2390.0, 2450.0, "13 cm amateur", "Ham radio (shares ISM)"),
            new(2400.0, 2483.5, "2.4 GHz ISM", "Part 15: Wi-Fi, Bluetooth, Zigbee, drones, microwave ovens", Unlicensed: true),
            new(2483.5, 2500.0, "Mobile satellite", "Globalstar downlink"),
            new(2496.0, 2690.0, "2.5 GHz mobile (BRS/EBS)", "5G/LTE band 41"),
            new(2700.0, 3100.0, "Weather and airport radar", "NEXRAD (2.7–3.0 GHz) and ASR", Federal: true),
            new(3100.0, 3550.0, "Federal radar", ntia, Federal: true),
            new(3550.0, 3700.0, "CBRS", "Citizens Broadband Radio Service: LTE/5G band 48"),
            new(3700.0, 3980.0, "C-band 5G", "5G band n77"),
            new(4200.0, 4400.0, "Radio altimeters", "Aircraft radar altimeters", Federal: true),
            new(5150.0, 5350.0, "5 GHz Wi-Fi (U-NII-1/2)", "Part 15: Wi-Fi channels 36–64", Unlicensed: true),
            new(5470.0, 5725.0, "5 GHz Wi-Fi (U-NII-2C)", "Part 15: Wi-Fi channels 100–144, shared with radar", Unlicensed: true),
            new(5650.0, 5925.0, "5 cm amateur", "Ham radio"),
            new(5725.0, 5850.0, "5.8 GHz ISM / U-NII-3", "Part 15: Wi-Fi channels 149–165, FPV video, cordless", Unlicensed: true),
            new(5850.0, 5925.0, "ITS (C-V2X)", "Vehicle-to-vehicle safety"),
            new(5925.0, 7125.0, "6 GHz Wi-Fi", "Part 15: Wi-Fi 6E/7; also fixed microwave links", Unlicensed: true),
            new(30.0, 300.0, "VHF", "Very high frequency"),
            new(300.0, 3000.0, "UHF", "Ultra high frequency"),
            new(3000.0, 30000.0, "SHF", "Super high frequency"),
        ];
    }

    private static List<Channel> BuildChannels()
    {
        var list = new List<Channel>();

        // VHF marine (US): ship transmit frequency, with the coast side of the duplex channels
        (string Ch, double MHz, string Use)[] marine =
        [
            ("01A", 156.050, "Port operations and commercial (some areas)"),
            ("03A", 156.150, "US government"),
            ("05A", 156.250, "Port operations / VTS"),
            ("06", 156.300, "Intership safety"),
            ("07A", 156.350, "Commercial"),
            ("08", 156.400, "Commercial, intership"),
            ("09", 156.450, "Boater calling; commercial and non-commercial"),
            ("10", 156.500, "Commercial"),
            ("11", 156.550, "Commercial / VTS"),
            ("12", 156.600, "Port operations / VTS"),
            ("13", 156.650, "Bridge-to-bridge navigation safety"),
            ("14", 156.700, "Port operations / VTS"),
            ("15", 156.750, "Environmental, receive only"),
            ("16", 156.800, "Distress, safety and calling"),
            ("17", 156.850, "State and local government"),
            ("18A", 156.900, "Commercial"),
            ("19A", 156.950, "Commercial"),
            ("20", 161.600, "Port operations (coast side)"),
            ("20A", 157.000, "Port operations"),
            ("21A", 157.050, "US Coast Guard"),
            ("22A", 157.100, "Coast Guard liaison and safety broadcasts"),
            ("23A", 157.150, "US Coast Guard"),
            ("24", 161.800, "Public correspondence (marine operator, coast side)"),
            ("25", 161.850, "Public correspondence (coast side)"),
            ("26", 161.900, "Public correspondence (coast side)"),
            ("27", 161.950, "Public correspondence (coast side)"),
            ("28", 162.000, "Public correspondence (coast side)"),
            ("63A", 156.175, "Port operations / VTS"),
            ("65A", 156.275, "Port operations"),
            ("66A", 156.325, "Port operations"),
            ("67", 156.375, "Commercial; bridge-to-bridge on the lower Mississippi"),
            ("68", 156.425, "Non-commercial (recreational)"),
            ("69", 156.475, "Non-commercial (recreational)"),
            ("70", 156.525, "Digital Selective Calling (DSC) only"),
            ("71", 156.575, "Non-commercial (recreational)"),
            ("72", 156.625, "Non-commercial, intership"),
            ("73", 156.675, "Port operations"),
            ("74", 156.725, "Port operations"),
            ("77", 156.875, "Port operations, intership"),
            ("78A", 156.925, "Non-commercial (recreational)"),
            ("79A", 156.975, "Commercial"),
            ("80A", 157.025, "Commercial"),
            ("81A", 157.075, "US government (environmental)"),
            ("82A", 157.125, "US government"),
            ("83A", 157.175, "US Coast Guard"),
            ("84", 161.825, "Public correspondence (coast side)"),
            ("85", 161.875, "Public correspondence (coast side)"),
            ("86", 161.925, "Public correspondence (coast side)"),
            ("AIS 1", 161.975, "Automatic Identification System (ship positions)"),
            ("AIS 2", 162.025, "Automatic Identification System (ship positions)"),
        ];
        foreach (var (ch, mhz, use) in marine)
            list.Add(new(mhz, ch.StartsWith("AIS") ? ch : $"Marine ch {ch}", use,
                Federal: use.Contains("Coast Guard") || use.StartsWith("US government")));

        // NOAA Weather Radio
        double[] wx = [162.550, 162.400, 162.475, 162.425, 162.450, 162.500, 162.525];
        for (int i = 0; i < wx.Length; i++)
            list.Add(new(wx[i], $"NOAA WX{i + 1}", "NOAA Weather Radio broadcast", Federal: true));

        // FRS/GMRS: 1–7 462.5625–462.7125, 8–14 467.5625–467.7125 (FRS only), 15–22 462.550–462.725
        for (int i = 0; i < 7; i++)
            list.Add(new(462.5625 + i * 0.025, $"FRS/GMRS ch {i + 1}", "Walkie-talkies; shared FRS and GMRS", Unlicensed: true));
        for (int i = 0; i < 7; i++)
            list.Add(new(467.5625 + i * 0.025, $"FRS ch {i + 8}", "FRS walkie-talkies, 0.5 W", Unlicensed: true));
        for (int i = 0; i < 8; i++)
        {
            double mhz = 462.550 + i * 0.025;
            list.Add(new(mhz, $"FRS/GMRS ch {i + 15}", $"Walkie-talkies; GMRS repeater output (input {mhz + 5:F3})", Unlicensed: true));
            list.Add(new(mhz + 5, $"GMRS {i + 15}R input", $"GMRS repeater input, output on {mhz:F3}"));
        }

        // MURS
        double[] murs = [151.820, 151.880, 151.940, 154.570, 154.600];
        for (int i = 0; i < murs.Length; i++)
            list.Add(new(murs[i], $"MURS ch {i + 1}", "Multi-Use Radio Service: licence-free business/personal, 2 W", Unlicensed: true));

        // CB, the usual numbering (23 sits between 25 and 26)
        double[] cb =
        [
            26.965, 26.975, 26.985, 27.005, 27.015, 27.025, 27.035, 27.055, 27.065, 27.075,
            27.085, 27.105, 27.115, 27.125, 27.135, 27.155, 27.165, 27.175, 27.185, 27.205,
            27.215, 27.225, 27.255, 27.235, 27.245, 27.265, 27.275, 27.285, 27.295, 27.305,
            27.315, 27.325, 27.335, 27.345, 27.355, 27.365, 27.375, 27.385, 27.395, 27.405,
        ];
        for (int i = 0; i < cb.Length; i++)
            list.Add(new(cb[i], $"CB ch {i + 1}", (i + 1) switch
            {
                9 => "Emergency and traveller assistance",
                19 => "Highway / truckers",
                >= 36 and <= 40 => "Citizens Band, SSB by custom",
                _ => "Citizens Band",
            }, Unlicensed: true));

        // Aviation
        list.Add(new(121.500, "Aviation guard (121.5)", "International aeronautical emergency"));
        list.Add(new(122.750, "Air-to-air (122.75)", "Fixed-wing air-to-air"));
        list.Add(new(123.025, "Helicopter air-to-air", "Helicopter air-to-air"));
        list.Add(new(123.450, "Air-to-air (123.45)", "Air-to-air, oceanic and informal"));
        list.Add(new(122.200, "Flight service (122.2)", "Common FSS frequency"));
        foreach (double unicom in new[] { 122.700, 122.725, 122.800, 122.950, 122.975, 123.000, 123.050, 123.075 })
            list.Add(new(unicom, $"UNICOM/CTAF {unicom:F3}", "Advisory and common traffic at uncontrolled airports"));
        list.Add(new(122.900, "MULTICOM (122.9)", "CTAF at airports with no tower or UNICOM"));
        list.Add(new(243.000, "Military guard (243.0)", "UHF military aeronautical emergency", Federal: true));
        list.Add(new(978.000, "ADS-B UAT (978)", "Aircraft position broadcasts below 18,000 ft (US)", Federal: true));
        list.Add(new(1090.000, "ADS-B / Mode S (1090)", "Aircraft transponder replies and position broadcasts", Federal: true));
        list.Add(new(406.025, "406 MHz distress beacon", "EPIRB/ELT/PLB to COSPAS-SARSAT"));
        list.Add(new(406.040, "406 MHz distress beacon", "EPIRB/ELT/PLB to COSPAS-SARSAT"));

        // Satellites
        list.Add(new(137.100, "NOAA/Meteor 137.1", "Weather satellite downlink (Meteor-M LRPT / NOAA-19 APT)", Federal: true));
        list.Add(new(137.620, "NOAA-15 APT", "Weather satellite image downlink", Federal: true));
        list.Add(new(137.9125, "NOAA-18 APT", "Weather satellite image downlink", Federal: true));
        list.Add(new(145.800, "ISS voice downlink", "International Space Station, FM voice"));
        list.Add(new(145.825, "ISS APRS", "ISS packet digipeater"));
        list.Add(new(1575.420, "GPS L1", "GPS L1 C/A centre", Federal: true));

        // Amateur calling and APRS
        list.Add(new(50.125, "6 m SSB calling", "Ham radio SSB calling"));
        list.Add(new(52.525, "6 m FM simplex calling", "Ham radio FM calling"));
        list.Add(new(144.200, "2 m SSB calling", "Ham radio SSB calling"));
        list.Add(new(144.390, "APRS (144.39)", "Automatic Packet Reporting System, North America"));
        list.Add(new(146.520, "2 m FM simplex calling", "National FM simplex calling frequency"));
        list.Add(new(223.500, "1.25 m FM simplex calling", "Ham radio FM calling"));
        list.Add(new(432.100, "70 cm SSB calling", "Ham radio SSB calling"));
        list.Add(new(446.000, "70 cm FM simplex calling", "National FM simplex calling frequency"));
        list.Add(new(927.500, "33 cm FM simplex calling", "Ham radio FM calling"));
        list.Add(new(1294.500, "23 cm FM simplex calling", "Ham radio FM calling"));

        // Part 15 favourites
        list.Add(new(315.000, "315 MHz remotes", "Car key fobs, garage openers, TPMS (Part 15)", Unlicensed: true));
        list.Add(new(433.920, "433.92 MHz remotes", "Sensors, key fobs, weather stations, TPMS (Part 15)", Unlicensed: true));
        list.Add(new(390.000, "390 MHz garage remotes", "Garage door openers (Part 15)", Unlicensed: true));
        list.Add(new(310.000, "310 MHz remotes", "Garage and gate remotes (Part 15)", Unlicensed: true));
        list.Add(new(345.000, "345 MHz security sensors", "Wireless alarm sensors (Part 15)", Unlicensed: true));
        list.Add(new(319.500, "319.5 MHz security sensors", "Wireless alarm sensors (Part 15)", Unlicensed: true));

        // WWV
        foreach (double mhz in new[] { 2.5, 5.0, 10.0, 15.0, 20.0 })
            list.Add(new(mhz, $"WWV {mhz:0.#} MHz", "NIST time signal, Fort Collins CO (WWVH Hawaii)", Federal: true));

        return list;
    }
}
