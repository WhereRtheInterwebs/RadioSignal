namespace RadioSignal.Models
{
    public class ChartData : IComparable<ChartData>
    {
        public double x { get; set; }
        public double y { get; set; }
        public double z { get; set; }

        public int CompareTo(ChartData? other)
        {
            if (other == null) return 1;
            return this.x.CompareTo(other.x);
        }
    }
}