namespace RadioSignalUI.Services.RfMath;

/// <summary>
/// One reading taken on the floor plan: what the receiver showed, what the model predicts there before any
/// calibration, and how many walls of each type the straight line from the transmitter crosses.
/// </summary>
public sealed record CalibrationSample(double MeasuredDbm, double PredictedDbm, IReadOnlyDictionary<string, int> WallCounts);

/// <summary>
/// The fit: a fixed offset for everything the model leaves out at the receiver (the phone's own antenna, the hand
/// holding it, how it reports signal) and an extra loss for every wall of a type crossed, the way the COST 231
/// multi-wall model has a constant per wall. Positive extra loss means real walls of that type take out more than
/// the model works out for them.
/// </summary>
public sealed record CalibrationFit(
    double OffsetDb,
    IReadOnlyDictionary<string, double> ExtraLossDb,
    double RmsBeforeDb,
    double RmsAfterDb,
    int Samples,
    bool OffsetSeparated)
{
    public double Predict(CalibrationSample s) =>
        s.PredictedDbm + OffsetDb - s.WallCounts.Sum(kv => kv.Value * ExtraLossDb.GetValueOrDefault(kv.Key));
}

public static class WallCalibration
{
    /// <summary>
    /// How strongly each unknown is pulled toward zero. Without it a handful of readings could put any split
    /// between the offset and the walls; with it, readings that don't tell them apart share the difference.
    /// </summary>
    public const double OffsetRidge = 0.5, WallRidge = 0.5;

    /// <summary>
    /// Least squares with a small ridge: measured − predicted ≈ offset − Σ count·extra. Null with no samples.
    /// </summary>
    public static CalibrationFit? Fit(IReadOnlyList<CalibrationSample> samples)
    {
        if (samples.Count == 0)
            return null;
        var types = samples.SelectMany(s => s.WallCounts.Where(kv => kv.Value > 0).Select(kv => kv.Key))
            .Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        int n = types.Count + 1;
        var ata = new double[n, n];
        var atr = new double[n];
        foreach (var s in samples)
        {
            var row = new double[n];
            row[0] = 1;
            for (int k = 0; k < types.Count; k++)
                row[k + 1] = -s.WallCounts.GetValueOrDefault(types[k]);
            double r = s.MeasuredDbm - s.PredictedDbm;
            for (int i = 0; i < n; i++)
            {
                atr[i] += row[i] * r;
                for (int j = 0; j < n; j++)
                    ata[i, j] += row[i] * row[j];
            }
        }
        ata[0, 0] += OffsetRidge;
        for (int k = 1; k < n; k++)
            ata[k, k] += WallRidge;

        var x = Solve(ata, atr);
        var extra = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int k = 0; k < types.Count; k++)
            extra[types[k]] = x[k + 1];

        var fit = new CalibrationFit(x[0], extra, 0, 0, samples.Count, samples.Any(s => s.WallCounts.Values.All(c => c == 0)));
        double before = Math.Sqrt(samples.Average(s => Sq(s.MeasuredDbm - s.PredictedDbm)));
        double after = Math.Sqrt(samples.Average(s => Sq(s.MeasuredDbm - fit.Predict(s))));
        return fit with { RmsBeforeDb = before, RmsAfterDb = after };
    }

    private static double Sq(double v) => v * v;

    // Gaussian elimination with partial pivoting; the ridge keeps the matrix well away from singular
    private static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var y = (double[])b.Clone();
        for (int c = 0; c < n; c++)
        {
            int p = c;
            for (int r = c + 1; r < n; r++)
                if (Math.Abs(m[r, c]) > Math.Abs(m[p, c]))
                    p = r;
            if (p != c)
            {
                for (int k = 0; k < n; k++)
                    (m[c, k], m[p, k]) = (m[p, k], m[c, k]);
                (y[c], y[p]) = (y[p], y[c]);
            }
            for (int r = c + 1; r < n; r++)
            {
                double f = m[r, c] / m[c, c];
                if (f == 0)
                    continue;
                for (int k = c; k < n; k++)
                    m[r, k] -= f * m[c, k];
                y[r] -= f * y[c];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = y[r];
            for (int k = r + 1; k < n; k++)
                sum -= m[r, k] * x[k];
            x[r] = sum / m[r, r];
        }
        return x;
    }
}
