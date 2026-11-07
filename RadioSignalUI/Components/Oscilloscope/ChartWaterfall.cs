using System;
using System.Linq;
using RadioSignal.Dsp;

namespace RadioSignalUI.Components.Oscilloscope
{
    /// <summary>
    /// Compact waterfall payload for <see cref="SignalChart"/>: drawn as a strip under the spectrum's frequency axis,
    /// sharing its X mapping (so pan and zoom apply to both).
    /// </summary>
    public sealed class ChartWaterfall
    {
        /// <summary>Flat array, 5 values per burst: frequency MHz, width kHz, age ms (0 = newest), power dB, class (0 other, 1 hopper, 2 not the hopper, 3 steady).</summary>
        public double[] Points { get; init; } = Array.Empty<double>();
        /// <summary>Time covered top to bottom.</summary>
        public double SpanMs { get; init; }
        /// <summary>Height of one burst row (one sweep pass).</summary>
        public double RowMs { get; init; }
        /// <summary>Detected hopper channel frequencies, drawn as faint guide lines.</summary>
        public double[] Grid { get; init; } = Array.Empty<double>();
        public double PowerMin { get; init; }
        public double PowerMax { get; init; }

        public static ChartWaterfall From(HopAnalysis analysis)
        {
            var src = analysis.MapPoints;
            var points = new double[src.Count * 5];
            double pMin = double.MaxValue, pMax = double.MinValue;
            for (int i = 0; i < src.Count; i++)
            {
                var p = src[i];
                int o = i * 5;
                points[o] = Math.Round(p.FrequencyMHz, 4);
                points[o + 1] = Math.Round(p.BandwidthKHz, 1);
                points[o + 2] = Math.Round(p.AgeMs, 1);
                points[o + 3] = Math.Round(p.PowerDb, 1);
                points[o + 4] = (int)p.Class;
                if (p.PowerDb < pMin) pMin = p.PowerDb;
                if (p.PowerDb > pMax) pMax = p.PowerDb;
            }

            return new ChartWaterfall
            {
                Points = points,
                SpanMs = analysis.MapSeconds * 1000.0,
                RowMs = (analysis.PassIntervalMs > 0 ? analysis.PassIntervalMs : 5.0) * Math.Max(1, analysis.MapRowPasses),
                Grid = analysis.Hoppers.SelectMany(h => h.Channels.Select(c => c.FrequencyMHz)).ToArray(),
                PowerMin = src.Count > 0 ? pMin : 0,
                PowerMax = src.Count > 0 ? pMax : 0
            };
        }
    }
}
