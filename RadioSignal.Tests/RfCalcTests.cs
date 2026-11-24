using RadioSignalUI.Services.RfMath;

namespace RadioSignal.Tests;

public class RfCalcTests
{
    [Theory]
    [InlineData(915e6, 0.32764)]
    [InlineData(146.52e6, 2.04609)]
    [InlineData(2.45e9, 0.12236)]
    [InlineData(7.1e6, 42.2243)]
    public void Wavelength_IsSpeedOfLightOverFrequency(double hz, double meters)
    {
        Assert.Equal(meters, RfCalc.Wavelength(hz), 4);
        Assert.Equal(hz, RfCalc.FrequencyFromWavelength(RfCalc.Wavelength(hz)), 3);
    }

    [Fact]
    public void HalfWaveDipole_At146MHz_IsAbout97cmWithEndEffect()
    {
        // The ham rule of thumb: 468 / f(MHz) feet for a half-wave dipole is the 0.95 end-effect factor
        double cut = RfCalc.AntennaLength(146e6, 0.5, RfCalc.DefaultWireFactor);
        Assert.Equal(468.0 / 146 * 0.3048, cut, 2);
        Assert.Equal(RfCalc.Wavelength(146e6) / 4, RfCalc.AntennaLength(146e6, 0.25), 9);
    }

    [Theory]
    [InlineData(1e6, "MF")]
    [InlineData(3e6, "HF")]
    [InlineData(29.999e6, "HF")]
    [InlineData(146e6, "VHF")]
    [InlineData(915e6, "UHF")]
    [InlineData(5.8e9, "SHF")]
    [InlineData(60e9, "EHF")]
    public void BandOf_FollowsItuDecades(double hz, string abbreviation)
    {
        Assert.Equal(abbreviation, RfCalc.BandOf(hz)?.Abbreviation);
    }

    [Fact]
    public void BandOf_IsNullOutsideTheBands()
    {
        Assert.Null(RfCalc.BandOf(1));
        Assert.Null(RfCalc.BandOf(5e12));
    }

    [Theory]
    [InlineData(5.8e9, "card")]
    [InlineData(2.45e9, "card")]
    [InlineData(1.2e9, "banana")]
    [InlineData(915e6, "banana")]
    [InlineData(146e6, "person")]
    [InlineData(27e6, "bus")]
    [InlineData(1e6, "field")]
    public void ScaleReference_IsTheObjectNearestTheWavelength(double hz, string key)
    {
        Assert.Equal(key, RfCalc.ScaleReferenceFor(RfCalc.Wavelength(hz)).Key);
    }

    [Fact]
    public void FreeSpacePathLoss_MatchesTheTextbookFigure()
    {
        // 1 km at 2.4 GHz is about 100 dB
        Assert.InRange(RfCalc.FreeSpacePathLossDb(1000, 2.4e9), 100.0, 100.1);
        // Doubling the distance adds 6 dB
        double delta = RfCalc.FreeSpacePathLossDb(2000, 915e6) - RfCalc.FreeSpacePathLossDb(1000, 915e6);
        Assert.Equal(6.02, delta, 2);
        Assert.Equal(1000, RfCalc.DistanceForPathLoss(RfCalc.FreeSpacePathLossDb(1000, 915e6), 915e6), 6);
    }

    [Fact]
    public void ReceivedPower_SubtractsPathLossAndLosses()
    {
        double fspl = RfCalc.FreeSpacePathLossDb(5000, 433.92e6);
        double rx = RfCalc.ReceivedPowerDbm(10, 2, 3, 1.5, 5000, 433.92e6);
        Assert.Equal(10 + 2 + 3 - 1.5 - fspl, rx, 9);
    }

    [Fact]
    public void FresnelRadius_AtMidpointOf1km_At2_4GHz_IsAbout5_6m()
    {
        Assert.Equal(5.59, RfCalc.FresnelRadius(2.4e9, 500, 500), 2);
        Assert.Equal(Math.Sqrt(2) * RfCalc.FresnelRadius(2.4e9, 500, 500), RfCalc.FresnelRadius(2.4e9, 500, 500, 2), 9);
    }

    [Fact]
    public void RadioHorizon_FromTenMetres_IsAbout13km()
    {
        // The usual approximation is 4.12·√h km
        Assert.Equal(4.12 * Math.Sqrt(10), RfCalc.RadioHorizon(10) / 1000, 1);
        Assert.Equal(0, RfCalc.RadioHorizon(0));
        Assert.Equal(RfCalc.RadioHorizon(10) + RfCalc.RadioHorizon(30), RfCalc.LineOfSightRange(10, 30), 9);
    }

    [Fact]
    public void EarthBulge_AtMidpointOf20km_IsAbout5_9m()
    {
        // 10 km × 10 km / (2 × 4/3 × 6371 km) ≈ 5.89 m
        Assert.Equal(5.89, RfCalc.EarthBulge(10_000, 10_000), 2);
        Assert.Equal(0, RfCalc.EarthBulge(0, 20_000));
    }

    [Fact]
    public void FresnelClearance_MatchesLineMinusGroundOverRadius()
    {
        const double hz = 915e6, d = 10_000;
        var r = RfCalc.FresnelRadius(hz, d / 2, d / 2);
        var bulge = RfCalc.EarthBulge(d / 2, d / 2);
        Assert.Equal((20 - bulge) / r, RfCalc.FresnelClearance(hz, d, 20, 20, d / 2), 9);
        Assert.Equal((15 - bulge - 4) / r, RfCalc.FresnelClearance(hz, d, 10, 20, d / 2, 4), 9);
    }

    [Fact]
    public void FresnelClearance_IsBlocked_BeyondTheRadioHorizon()
    {
        // Equal heights touch the horizon at the midpoint: just inside it grazes above, just beyond it is blocked
        var range = RfCalc.LineOfSightRange(10, 10);
        Assert.True(RfCalc.FresnelClearance(915e6, range * 0.99, 10, 10, range * 0.99 / 2) > 0);
        Assert.True(RfCalc.FresnelClearance(915e6, range * 1.01, 10, 10, range * 1.01 / 2) < 0);
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(0, 0.001)]
    [InlineData(-30, 1e-6)]
    [InlineData(50, 100)]
    public void Dbm_ConvertsToWattsAndBack(double dbm, double watts)
    {
        Assert.Equal(watts, RfCalc.DbmToWatts(dbm), 12);
        Assert.Equal(dbm, RfCalc.WattsToDbm(watts), 9);
    }

    [Fact]
    public void OneMilliwattInto50Ohms_Is224mVrms()
    {
        double vrms = RfCalc.WattsToVrms(1e-3);
        Assert.Equal(0.2236, vrms, 4);
        Assert.Equal(0.6325, RfCalc.VrmsToVpp(vrms), 4);
        Assert.Equal(1e-3, RfCalc.VrmsToWatts(vrms), 12);
    }

    [Fact]
    public void Sdr_BinWidthAndDistancePerSample()
    {
        Assert.Equal(9765.625, RfCalc.FftBinWidth(20e6, 2048), 6);
        Assert.Equal(14.99, RfCalc.DistancePerSample(20e6), 2);
    }

    [Fact]
    public void HardwareCoverage()
    {
        Assert.True(RfCalc.HackRfCovers(915e6));
        Assert.False(RfCalc.HackRfCovers(500e3));
        Assert.False(RfCalc.HackRfCovers(10e9));
        Assert.True(RfCalc.RtlSdrCovers(433.92e6));
        Assert.False(RfCalc.RtlSdrCovers(2.4e9));
        Assert.False(RfCalc.RtlSdrCovers(7e6));
    }

    [Theory]
    [InlineData("915", 915e6)]
    [InlineData("915 MHz", 915e6)]
    [InlineData("433.92m", 433.92e6)]
    [InlineData("2.4G", 2.4e9)]
    [InlineData("2.4 ghz", 2.4e9)]
    [InlineData("7100 kHz", 7.1e6)]
    [InlineData("7100k", 7.1e6)]
    [InlineData("60 Hz", 60)]
    [InlineData("1e9 Hz", 1e9)]
    [InlineData("1,575.42", 1575.42e6)]
    public void TryParseFrequency_ReadsWhatPeopleType(string text, double hz)
    {
        Assert.True(RfCalc.TryParseFrequency(text, out var parsed));
        Assert.Equal(hz, parsed, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("915 x")]
    [InlineData("-5")]
    [InlineData("0")]
    public void TryParseFrequency_RejectsNonsense(string text)
    {
        Assert.False(RfCalc.TryParseFrequency(text, out _));
    }

    [Theory]
    [InlineData(0.32764, false, "32.8 cm")]
    [InlineData(2.046, false, "2.05 m")]
    [InlineData(42.22, false, "42.2 m")]
    [InlineData(299.79, false, "300 m")]
    [InlineData(1500, false, "1.5 km")]
    [InlineData(0.0052, false, "5.2 mm")]
    [InlineData(0.32764, true, "1 ft 0.9 in")]
    [InlineData(0.1, true, "3.94 in")]
    [InlineData(42.22, true, "139 ft")]
    [InlineData(5000, true, "3.11 mi")]
    public void FormatLength(double meters, bool imperial, string expected)
    {
        Assert.Equal(expected, RfFormat.Length(meters, imperial));
    }

    [Fact]
    public void FormatOther()
    {
        Assert.Equal("915 MHz", RfFormat.Frequency(915e6));
        Assert.Equal("2.45 GHz", RfFormat.Frequency(2.45e9));
        Assert.Equal("1.09 ns", RfFormat.Time(1 / 915e6));
        Assert.Equal("1 mW", RfFormat.Power(1e-3));
        Assert.Equal("224 mV", RfFormat.Voltage(0.2236));
        Assert.Equal("915 million", RfFormat.Ratio(915e6));
        var banana = RfCalc.ScaleReferenceByKey("banana")!;
        Assert.Equal("1.82 bananas", RfFormat.HowMany(0.32764 / banana.SizeMeters, banana));
        Assert.Equal("1 banana", RfFormat.HowMany(1, banana));
    }
}
