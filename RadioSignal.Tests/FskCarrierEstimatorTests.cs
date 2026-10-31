using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

public class FskCarrierEstimatorTests
{
    private static ProtocolSignature RepeaterSig() => new()
    {
        Name = "EstimatorTest",
        FramingStyle = PhysicalFramingStyle.IrPulseDistance,
        MarkIsLow = true,
        PpmMarkUs = 560,
        TeShortUs = 560,
        TeLongUs = 1690,
        ValidBitLengths = new[] { 32 },
        LongHighIsOne = true,
        RequireTrailerStopPulse = true
    };

    [Theory]
    [InlineData(128.7, 10.5)]   // IR repeater measured at 915 MHz: tones sit well above the tuned centre
    [InlineData(-42.0, 25.0)]
    public void Estimate_RecoversOffCentreTonePair(double offsetKHz, double devKHz)
    {
        var timings = PacketDissectorEngine.SynthesizeTimingsForSignature(RepeaterSig(), "10000001100000010110000010011111", repeats: 2);
        byte[] iq = CaptureManager.SynthesizeFskRawIqBurst(timings, sampleRateMHz: 8.0, carrierOffsetKHz: offsetKHz,
            fskDeviationKHz: devKHz, repeats: 1, leadInMs: 3.0, leadOutMs: 3.0);

        var est = FskCarrierEstimator.Estimate(iq, 8_000_000.0);

        Assert.NotNull(est);
        Assert.InRange(est!.Value.CenterOffsetKHz, offsetKHz - 1.5, offsetKHz + 1.5);
        Assert.InRange(est.Value.DeviationKHz, devKHz - 1.5, devKHz + 1.5);
    }

    [Fact]
    public void Estimate_ReturnsNullForSingleTone()
    {
        // One continuous tone: no second cluster, so no deviation can be measured
        byte[] iq = CaptureManager.SynthesizeFskRawIqBurst(new[] { 0, 40_000 }, sampleRateMHz: 8.0, carrierOffsetKHz: 50, fskDeviationKHz: 10, repeats: 1);

        Assert.Null(FskCarrierEstimator.Estimate(iq, 8_000_000.0));
    }
}
