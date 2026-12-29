using RadioSignalUI.Services.RfMath;

namespace RadioSignal.Tests;

public class WallCalibrationTests
{
    private static CalibrationSample S(double measured, double predicted, params (string Type, int Count)[] walls) =>
        new(measured, predicted, walls.ToDictionary(w => w.Type, w => w.Count));

    [Fact]
    public void NoSamples_NoFit() => Assert.Null(WallCalibration.Fit([]));

    [Fact]
    public void RecoversOffsetAndPerWallLoss()
    {
        // A phone 7 dB down on the model everywhere, and stud walls 4 dB worse than the model each, brick 6 dB
        const double offset = -7, stud = 4, brick = 6;
        var samples = new List<CalibrationSample>();
        var rng = new Random(1);
        for (int i = 0; i < 40; i++)
        {
            int ns = rng.Next(0, 4), nb = rng.Next(0, 2);
            double predicted = -40 - rng.NextDouble() * 30;
            samples.Add(S(predicted + offset - ns * stud - nb * brick, predicted, ("stud", ns), ("brick", nb)));
        }
        var fit = WallCalibration.Fit(samples)!;
        Assert.InRange(fit.OffsetDb, offset - 0.5, offset + 0.5);
        Assert.InRange(fit.ExtraLossDb["stud"], stud - 0.3, stud + 0.3);
        Assert.InRange(fit.ExtraLossDb["brick"], brick - 0.4, brick + 0.4);
        Assert.True(fit.OffsetSeparated);
        Assert.True(fit.RmsAfterDb < 0.5);
        Assert.True(fit.RmsBeforeDb > 5);
    }

    [Fact]
    public void OneReading_ExplainsMostOfTheGap()
    {
        var fit = WallCalibration.Fit([S(-75, -55, ("stud", 2))])!;
        Assert.True(fit.RmsAfterDb < fit.RmsBeforeDb / 2);
        Assert.True(fit.OffsetDb < 0);
        Assert.True(fit.ExtraLossDb["stud"] > 0);
        Assert.False(fit.OffsetSeparated);
    }

    [Fact]
    public void WallTypesNeverCrossed_AreLeftOut()
    {
        var fit = WallCalibration.Fit([S(-60, -50), S(-70, -55, ("stud", 1)), S(-66, -52, ("stud", 1), ("concrete", 0))])!;
        Assert.Single(fit.ExtraLossDb);
        Assert.Contains("stud", fit.ExtraLossDb.Keys);
    }

    [Fact]
    public void ModelAlreadyRight_FitStaysNearZero()
    {
        var fit = WallCalibration.Fit([S(-50, -50), S(-62, -62, ("stud", 2)), S(-70, -70, ("brick", 1))])!;
        Assert.InRange(fit.OffsetDb, -1e-9, 1e-9);
        Assert.All(fit.ExtraLossDb.Values, v => Assert.InRange(v, -1e-9, 1e-9));
    }

    [Fact]
    public void Openings_AreDoorsAndWindows()
    {
        var openings = WallMaterials.WallTypes.Where(w => w.IsOpening).Select(w => w.Key).ToHashSet();
        Assert.Equal(new HashSet<string> { "window", "window-double", "window-lowe", "door-hollow", "door-solid" }, openings);
    }
}
