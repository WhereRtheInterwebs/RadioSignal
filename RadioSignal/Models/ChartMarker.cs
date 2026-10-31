namespace RadioSignal.Models
{
    /// <summary>
    /// A clickable marker drawn on a chart above a data point (e.g. a "tune here" button above a sweep peak).
    /// </summary>
    public sealed record ChartMarker(double X, double Y, string Label, string Color);
}
