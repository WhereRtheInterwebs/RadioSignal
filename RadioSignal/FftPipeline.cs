using MathNet.Numerics.IntegralTransforms;
using RadioSignal.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

namespace RadioSignal
{
    public class FftPipeline
    {
        public bool NeedsUpdate = true;

        public readonly SignalPipeline ParentSignalPipeline;
        public FftDataPoint[] FftDataPoints { get; set; } = Array.Empty<FftDataPoint>();

        public FftPipeline(SignalPipeline parentPipeline)
        {
            ParentSignalPipeline = parentPipeline;
        }

        /// <summary>
        /// Estimates the noise floor by finding a low percentile magnitude (e.g., 5th percentile).
        /// </summary>
        private double EstimateNoiseFloorMagnitude()
        {
            if (FftDataPoints == null || FftDataPoints.Length == 0)
            {
                return -1000.0;
            }

            // 1. Extract all magnitudes and sort them
            var magnitudes = FftDataPoints.Select(p => p.Magnitude).ToList();
            magnitudes.Sort();

            // 2. Find the 5th percentile index
            int index = (int)(magnitudes.Count * 0.05);

            // 3. Return the magnitude at this index.
            return magnitudes[index];
        }

        double PeakToNoiseThresholdDb = 10.0; // Minimum dB difference to consider a strong signal
        double _chartReferenceOffsetDb = 0.0;

        /// <summary>
        /// Adjusts the magnitudes of the FFT data points using a persistent offset derived
        /// from the absolute strongest signal ever captured since the last reset.
        /// </summary>
        /// <param name="fftData">The array of FFT data points (with Magnitudes in dB).</param>
        /// <param name="referenceLevelDb">The desired top-of-chart level (default is 0.0 dBm).</param>
        /// <returns>The modified FFT data array (modified in-place).</returns>
        public FftPipeline SetFftPersistentReferenceLevel(double referenceLevelDb = 0.0)
        {
            if (FftDataPoints == null || FftDataPoints.Length == 0)
                return this;

            // 1. Find the current maximum magnitude (the signal peak)
            double currentPeakMagnitude = FftDataPoints.Max(p => p.Magnitude);

            // 2. Estimate the noise floor magnitude (using P5)
            double noiseFloorMagnitude = EstimateNoiseFloorMagnitude();

            // 3. Signal Check: Only update the persistent offset if a strong signal is present.
            if (currentPeakMagnitude - noiseFloorMagnitude > PeakToNoiseThresholdDb)
            {
                // Calculate the required offset to move the CURRENT peak to the reference level.
                double newRequiredOffset = referenceLevelDb - currentPeakMagnitude;

                // Update the persistent offset ONLY if the current frame shows a STRONGER signal 
                // than the previous strongest. A stronger signal results in a smaller/more negative offset.
                if (newRequiredOffset < _chartReferenceOffsetDb)
                    _chartReferenceOffsetDb = newRequiredOffset;
            }

            // 4. Apply the PERSISTENT offset to every data point's magnitude.
            // This ensures the noise floor and all other signals move relative to the absolute strongest peak recorded.
            foreach (var dataPoint in FftDataPoints)
                dataPoint.Magnitude += _chartReferenceOffsetDb;

            return this;
        }

        public FftPipeline SetFftInstantaneousReferenceLevel(double referenceLevelDb = 0.0)
        {
            if (FftDataPoints == null || FftDataPoints.Length == 0)
                return this;

            double currentPeakMagnitude = FftDataPoints.Max(p => p.Magnitude);
            double noiseFloorMagnitude = EstimateNoiseFloorMagnitude();
            double requiredOffset = 0.0; // Default: no shift

            // Only calculate an offset if the peak is significantly above the noise floor
            if (currentPeakMagnitude - noiseFloorMagnitude > PeakToNoiseThresholdDb)
            {
                // Calculate the required offset to move the CURRENT frame's peak to the reference level.
                requiredOffset = referenceLevelDb - currentPeakMagnitude;
            }

            // Apply the calculated offset to the current frame. This offset is NOT stored.
            foreach (var dataPoint in FftDataPoints)
                dataPoint.Magnitude += requiredOffset;

            return this;
        }

        //public FftPipeline Clone()
        //{
        //    var clone = new FftPipeline(ParentSignalPipeline)
        //    {
        //        NeedsUpdate             = NeedsUpdate,
        //        FftDataPoints           = FftDataPoints.Select(x => new FftDataPoint { Frequency = x.Frequency, Magnitude = x.Magnitude }).ToArray(),
        //        PeakToNoiseThresholdDb  = PeakToNoiseThresholdDb,
        //        _chartReferenceOffsetDb = _chartReferenceOffsetDb
        //    };
        //    return clone;
        //}

        public static implicit operator FftDataPoint[](FftPipeline pipeline) => pipeline.FftDataPoints;
    }
}
