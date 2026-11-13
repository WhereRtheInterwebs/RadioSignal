using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// Measures the radio's frequency error from broadcast FM stations. A HackRF's crystal is commonly 5 to 20 ppm off,
    /// so everything it receives lands that far from where it should: about 1.2 kHz at 100 MHz for 12 ppm, which
    /// broadcast FM shrugs off, but 5.6 kHz at 462 MHz, which pushes a 12.5 kHz walkie-talkie channel half out of its
    /// filter. Broadcast stations are held to their frequency within a few Hz, so the offset every strong station shows
    /// is the radio's own error; it scales with frequency, and is corrected by tuning the radio that much higher.
    /// </summary>
    public static class TuningErrorEstimator
    {
        /// <summary>Only stations at least this strong are trusted: a weak one's offset wanders with the noise.</summary>
        public const double MinimumSnrDb = 15.0;

        /// <summary>Stations needed for an estimate, so that one off-frequency or misread station cannot decide it.</summary>
        public const int MinimumStations = 3;

        /// <summary>
        /// The error the stations show, in ppm: positive when signals arrive above their channels (the radio tuned
        /// low). The median of the strong stations' offsets per MHz; null with too few of them, or when they disagree
        /// by more than 3 ppm (no common error to measure).
        /// </summary>
        public static double? EstimatePpm(IEnumerable<ListeningPostEngine.Station> stations)
        {
            ArgumentNullException.ThrowIfNull(stations);
            var ppm = stations
                .Where(s => s.Active && s.SnrDb >= MinimumSnrDb && double.IsFinite(s.CarrierOffsetHz))
                .Select(s => s.CarrierOffsetHz / s.FrequencyMHz)
                .OrderBy(v => v)
                .ToArray();
            if (ppm.Length < MinimumStations)
                return null;
            double median = ppm.Length % 2 == 1 ? ppm[ppm.Length / 2] : (ppm[ppm.Length / 2 - 1] + ppm[ppm.Length / 2]) / 2;
            // Most stations within 3 ppm of the median: otherwise this is not one shared error
            int agree = ppm.Count(v => Math.Abs(v - median) <= 3);
            return agree * 2 > ppm.Length ? median : null;
        }

        /// <summary>The frequency to set the radio to so that it is really on <paramref name="wantedMHz"/>.</summary>
        public static double CorrectedTuningMHz(double wantedMHz, double correctionPpm) => wantedMHz * (1 + correctionPpm * 1e-6);
    }
}
