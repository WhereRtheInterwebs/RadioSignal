using RadioSignalUI.Services.RfMath;

namespace RadioSignal.Tests;

public class WallLossTests
{
    private static WallType Slab(BuildingMaterial m, double mm) => new("t", "test", "#fff", "", [WallLayer.Of(m, mm)]);

    [Fact]
    public void Air_LetsEverythingThrough()
    {
        var air = new WallType("air", "air", "#fff", "", [WallLayer.Gap(100)]);
        Assert.Equal(1, WallMaterials.PowerTransmission(air, 2.4e9, 0), 9);
        Assert.Equal(1, WallMaterials.PowerTransmission(air, 2.4e9, 1.0), 9);
        Assert.Equal(0, WallMaterials.LossDb(air, 915e6, 0.5), 9);
    }

    [Fact]
    public void LosslessSlab_MatchesTheClosedFormAtNormalIncidence()
    {
        // A slab of index n, λ/4 thick inside: T = 4n² / (1 + n²)²
        var m = new BuildingMaterial("x", "x", 4, 0, 0, 0, 0, 100);
        double hz = 1e9, n = 2;
        double quarter = RfCalc.Wavelength(hz) / n / 4;
        var wall = new WallType("x", "x", "#fff", "", [new WallLayer(m, quarter)]);
        Assert.Equal(4 * n * n / Math.Pow(1 + n * n, 2), WallMaterials.PowerTransmission(wall, hz, 0), 6);

        // Half a wave thick, the two faces' reflections cancel
        var half = new WallType("x", "x", "#fff", "", [new WallLayer(m, quarter * 2)]);
        Assert.Equal(1, WallMaterials.PowerTransmission(half, hz, 0), 6);
    }

    [Fact]
    public void ResistiveSheet_MatchesTheClosedForm()
    {
        // A sheet of Rₛ ohms per square in free space passes |2 / (2 + Z₀/Rₛ)|²
        var sheet = new WallType("s", "s", "#fff", "", [WallLayer.Sheet(8)]);
        var t = 2 / (2 + 376.730313668 / 8);
        Assert.Equal(t * t, WallMaterials.PowerTransmission(sheet, 2.4e9, 0), 9);
    }

    [Fact]
    public void ThickConcrete_LossesAddUpFromAbsorption()
    {
        // 200 mm at 2.4 GHz: absorption alone is 8.686·k₀·n″·d ≈ 13 dB, plus a little reflection
        var loss = WallMaterials.LossDb(Slab(WallMaterials.Concrete, 200), 2.4e9, 0);
        Assert.InRange(loss, 13, 18);
        // Twice as thick roughly doubles the absorption
        var thick = WallMaterials.LossDb(Slab(WallMaterials.Concrete, 400), 2.4e9, 0);
        Assert.InRange(thick - loss, 11, 15);
    }

    [Theory]
    [InlineData("stud", 0.3, 4)]
    [InlineData("brick", 3, 9)]
    [InlineData("concrete", 12, 20)]
    [InlineData("window", 0.3, 3.5)]
    [InlineData("window-lowe", 20, 34)]
    [InlineData("door-hollow", 0, 2)]
    public void WallTypes_At24GHz_AreInTheUsualRange(string key, double low, double high)
    {
        var wall = WallMaterials.WallTypeByKey(key)!;
        Assert.InRange(WallMaterials.LossDb(wall, 2.4e9, 0), low, high);
    }

    [Fact]
    public void Metal_IsCappedAtTheMaximum()
    {
        Assert.Equal(WallMaterials.MaxLossDb, WallMaterials.LossDb(WallMaterials.WallTypeByKey("metal")!, 915e6, 0));
    }

    [Theory]
    [InlineData("concrete")]
    [InlineData("brick")]
    [InlineData("stud")]
    public void Loss_GrowsWithFrequency(string key)
    {
        var wall = WallMaterials.WallTypeByKey(key)!;
        Assert.True(WallMaterials.LossDb(wall, 5.8e9, 0) > WallMaterials.LossDb(wall, 433e6, 0));
    }

    [Fact]
    public void Loss_GrowsTowardGrazingIncidence()
    {
        var wall = WallMaterials.WallTypeByKey("concrete")!;
        var table = WallMaterials.LossTableDb(wall, 2.4e9);
        Assert.Equal(90, table.Length);
        Assert.True(table[60] > table[0] + 2);
        Assert.True(table[85] > table[60]);
    }

    [Theory]
    [InlineData(433.92e6)]
    [InlineData(2.45e9)]
    [InlineData(5.8e9)]
    public void EveryWallType_PassesAtMostAllThePower(double hz)
    {
        foreach (var wall in WallMaterials.WallTypes)
        foreach (var pol in new[] { WallPolarization.TransverseElectric, WallPolarization.TransverseMagnetic })
        for (int deg = 0; deg < 90; deg += 5)
        {
            var p = WallMaterials.PowerTransmission(wall, hz, deg * Math.PI / 180, pol);
            Assert.InRange(p, 0, 1 + 1e-9);
        }
    }

    [Fact]
    public void Extrapolated_FlagsMaterialsMeasuredOnlyAbove1GHz()
    {
        var brick = WallMaterials.WallTypeByKey("brick")!;
        Assert.Contains(WallMaterials.Brick, brick.Extrapolated(915e6));
        Assert.Empty(brick.Extrapolated(2.4e9));
        Assert.Empty(WallMaterials.WallTypeByKey("door-solid")!.Extrapolated(433e6));
    }
}
