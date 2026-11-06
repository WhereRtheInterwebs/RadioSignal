namespace RadioSignal.Models
{
    /// <summary>
    /// One chart point. A struct so a ChartData[] is a single contiguous allocation instead of one heap object per
    /// point (a live frame builds ~10k points). Value semantics: copying a point copies it, so modify points in place
    /// through the array index (<c>arr[i].y += d</c>), not through a foreach variable or a local copy.
    /// </summary>
    public struct ChartData : IComparable<ChartData>
    {
        public double x { get; set; }
        public double y { get; set; }
        public double z { get; set; }

        public readonly int CompareTo(ChartData other) => x.CompareTo(other.x);
    }
}
