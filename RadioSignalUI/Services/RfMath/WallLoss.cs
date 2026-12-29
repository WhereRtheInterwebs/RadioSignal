using System.Numerics;

namespace RadioSignalUI.Services.RfMath;

/// <summary>
/// A building material from ITU-R P.2040-3 (Table 3). Its relative permittivity is ε′ = a·f^b and its conductivity
/// σ = c·f^d S/m, with f in GHz. The ITU fitted those curves to measurements between <see cref="LowGHz"/> and
/// <see cref="HighGHz"/>; outside that range they are an extrapolation.
/// </summary>
public sealed record BuildingMaterial(string Key, string Name, double A, double B, double C, double D, double LowGHz, double HighGHz)
{
    public double RelativePermittivity(double hz) => A * Math.Pow(hz / 1e9, B);

    public double Conductivity(double hz) => C == 0 ? 0 : C * Math.Pow(hz / 1e9, D);

    /// <summary>Complex relative permittivity ε′ − jσ/(ωε₀) (ITU-R P.2040 eq. 9b: ε″ = 17.98·σ/f(GHz)).</summary>
    public Complex ComplexPermittivity(double hz) =>
        new(RelativePermittivity(hz), -17.98 * Conductivity(hz) / (hz / 1e9));

    public bool Measured(double hz) => hz >= LowGHz * 1e9 && hz <= HighGHz * 1e9;
}

/// <summary>
/// One layer of a wall: a slab of a material, or (with <see cref="SheetOhms"/>) a thin conductive film such as the
/// metal-oxide coating on low-E glass or foil, described by its sheet resistance in ohms per square.
/// </summary>
public sealed record WallLayer(BuildingMaterial? Material, double ThicknessMeters, double? SheetOhms = null)
{
    public static WallLayer Of(BuildingMaterial material, double millimetres) => new(material, millimetres / 1000);

    public static WallLayer Gap(double millimetres) => new(WallMaterials.Air, millimetres / 1000);

    public static WallLayer Sheet(double ohmsPerSquare) => new(null, 0, ohmsPerSquare);
}

/// <summary>A kind of wall to draw on a floor plan: its layers from one face to the other, and how it is drawn.</summary>
public sealed record WallType(string Key, string Name, string Color, string Note, IReadOnlyList<WallLayer> Layers)
{
    public double ThicknessMeters => Layers.Sum(l => l.ThicknessMeters);

    /// <summary>A door or window: drawn along a wall, it takes the place of that stretch of the wall.</summary>
    public bool IsOpening => Key.StartsWith("door", StringComparison.Ordinal) || Key.StartsWith("window", StringComparison.Ordinal);

    /// <summary>Materials in this wall whose ITU figures were not measured at this frequency.</summary>
    public IEnumerable<BuildingMaterial> Extrapolated(double hz) =>
        Layers.Select(l => l.Material).OfType<BuildingMaterial>()
            .Where(m => m != WallMaterials.Air && !m.Measured(hz)).Distinct();
}

/// <summary>
/// Which way the electric field points against the wall. With vertical antennas and upright walls, a ray along the
/// floor has its electric field in the wall's plane and across the plane of incidence: transverse electric (TE).
/// </summary>
public enum WallPolarization { TransverseElectric, TransverseMagnetic }

/// <summary>
/// How much signal a wall takes out, by the transfer-matrix method of ITU-R P.2040 §3: each layer is a slab of
/// lossy dielectric (or a resistive sheet), the reflections at every face and the absorption inside are all counted,
/// and the angle of incidence changes both the path through the layers and the reflections.
/// </summary>
public static class WallMaterials
{
    /// <summary>A wall loss larger than this is shown as this: past it, signal leaking round the edges of the wall dominates.</summary>
    public const double MaxLossDb = 60;

    // ITU-R P.2040-3 Table 3
    public static readonly BuildingMaterial Air = new("air", "Air", 1, 0, 0, 0, 0, double.PositiveInfinity);
    public static readonly BuildingMaterial Concrete = new("concrete", "Concrete", 5.24, 0, 0.0462, 0.7822, 1, 100);
    public static readonly BuildingMaterial Brick = new("brick", "Brick", 3.91, 0, 0.0238, 0.16, 1, 40);
    public static readonly BuildingMaterial Plasterboard = new("plasterboard", "Plasterboard", 2.73, 0, 0.0085, 0.9395, 1, 100);
    public static readonly BuildingMaterial Wood = new("wood", "Wood", 1.99, 0, 0.0047, 1.0718, 0.001, 100);
    public static readonly BuildingMaterial Glass = new("glass", "Glass", 6.31, 0, 0.0036, 1.3394, 0.1, 100);
    public static readonly BuildingMaterial Chipboard = new("chipboard", "Chipboard", 2.58, 0, 0.0217, 0.78, 1, 100);

    public static IReadOnlyList<WallType> WallTypes { get; } =
    [
        new("stud", "Interior stud wall", "#cbd5e1", "Two 12.7 mm sheets of plasterboard on 89 mm studs",
            [WallLayer.Of(Plasterboard, 12.7), WallLayer.Gap(89), WallLayer.Of(Plasterboard, 12.7)]),
        new("exterior-frame", "Exterior wood-frame wall", "#d6b38a", "Plasterboard, 140 mm insulated cavity, 11 mm OSB and 19 mm wood siding",
            [WallLayer.Of(Plasterboard, 12.7), WallLayer.Gap(140), WallLayer.Of(Chipboard, 11), WallLayer.Of(Wood, 19)]),
        new("brick", "Brick wall", "#f87171", "One leaf of brick, 102 mm",
            [WallLayer.Of(Brick, 102)]),
        new("brick-cavity", "Brick cavity wall", "#dc2626", "Two leaves of 102 mm brick with a 50 mm cavity",
            [WallLayer.Of(Brick, 102), WallLayer.Gap(50), WallLayer.Of(Brick, 102)]),
        new("block", "Concrete block", "#a78bfa", "190 mm hollow block, as two 32 mm concrete shells round the cores",
            [WallLayer.Of(Concrete, 32), WallLayer.Gap(126), WallLayer.Of(Concrete, 32)]),
        new("concrete", "Poured concrete", "#7c3aed", "200 mm of solid concrete; steel rebar adds more",
            [WallLayer.Of(Concrete, 200)]),
        new("window", "Window, single pane", "#67e8f9", "6 mm glass",
            [WallLayer.Of(Glass, 6)]),
        new("window-double", "Window, double glazed", "#22d3ee", "4 mm glass, 12 mm gap, 4 mm glass",
            [WallLayer.Of(Glass, 4), WallLayer.Gap(12), WallLayer.Of(Glass, 4)]),
        new("window-lowe", "Window, low-E glazing", "#0891b2", "Double glazing with a metal-oxide coating of about 8 Ω per square",
            [WallLayer.Of(Glass, 4), WallLayer.Sheet(8), WallLayer.Gap(12), WallLayer.Of(Glass, 4)]),
        new("door-hollow", "Door, hollow core", "#fbbf24", "Two 4 mm wood skins with a 27 mm gap",
            [WallLayer.Of(Wood, 4), WallLayer.Gap(27), WallLayer.Of(Wood, 4)]),
        new("door-solid", "Door, solid wood", "#d97706", "44 mm of wood",
            [WallLayer.Of(Wood, 44)]),
        new("metal", "Metal (door, siding, foil)", "#94a3b8", "A sheet of metal or foil: almost nothing gets through",
            [WallLayer.Sheet(0.001)]),
    ];

    public static WallType? WallTypeByKey(string? key) =>
        WallTypes.FirstOrDefault(w => string.Equals(w.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Share of the power that gets through the wall (0 to 1) for a wave meeting it at this angle from its normal.</summary>
    public static double PowerTransmission(WallType wall, double hz, double incidenceRadians,
        WallPolarization polarization = WallPolarization.TransverseElectric)
    {
        var sin0 = Math.Sin(incidenceRadians);
        var cos0 = Math.Cos(incidenceRadians);
        if (cos0 <= 1e-9)
            return 0;
        bool te = polarization == WallPolarization.TransverseElectric;
        double k0 = 2 * Math.PI * hz / RfCalc.SpeedOfLight;

        // The tilted admittance of free space on either side, in units of free space's own admittance
        Complex y0 = te ? cos0 : 1 / cos0;
        Complex m11 = 1, m12 = 0, m21 = 0, m22 = 1;
        foreach (var layer in wall.Layers)
        {
            Complex a11, a12, a21, a22;
            if (layer.SheetOhms is double ohms)
            {
                // A thin resistive sheet adds a shunt admittance of Z₀/Rₛ across the tangential fields
                a11 = 1; a12 = 0; a21 = 376.730313668 / ohms; a22 = 1;
            }
            else
            {
                var eps = layer.Material!.ComplexPermittivity(hz);
                var n = Complex.Sqrt(eps);
                var cosT = Complex.Sqrt(1 - sin0 * sin0 / eps); // Snell's law inside the layer
                var eta = te ? n * cosT : n / cosT;
                var delta = k0 * layer.ThicknessMeters * n * cosT;
                // A layer this lossy already takes more than 130 dB, and its cosh would overflow
                if (Math.Abs(delta.Imaginary) > 15)
                    return 0;
                var c = Complex.Cos(delta);
                var s = Complex.Sin(delta);
                a11 = c; a12 = Complex.ImaginaryOne * s / eta; a21 = Complex.ImaginaryOne * eta * s; a22 = c;
            }
            (m11, m12, m21, m22) = (m11 * a11 + m12 * a21, m11 * a12 + m12 * a22, m21 * a11 + m22 * a21, m21 * a12 + m22 * a22);
        }
        var t = 2 * y0 / (y0 * m11 + y0 * y0 * m12 + m21 + y0 * m22);
        var power = t.Magnitude * t.Magnitude;
        return double.IsFinite(power) ? Math.Clamp(power, 0, 1) : 0;
    }

    /// <summary>Loss through the wall in dB at this angle from its normal, at most <see cref="MaxLossDb"/>.</summary>
    public static double LossDb(WallType wall, double hz, double incidenceRadians,
        WallPolarization polarization = WallPolarization.TransverseElectric)
    {
        var p = PowerTransmission(wall, hz, incidenceRadians, polarization);
        return p <= 0 ? MaxLossDb : Math.Min(MaxLossDb, -10 * Math.Log10(p));
    }

    /// <summary>The wall's loss in dB for every whole degree of incidence from 0° (straight through) to 89°.</summary>
    public static double[] LossTableDb(WallType wall, double hz, WallPolarization polarization = WallPolarization.TransverseElectric) =>
        Enumerable.Range(0, 90).Select(deg => LossDb(wall, hz, deg * Math.PI / 180, polarization)).ToArray();
}
