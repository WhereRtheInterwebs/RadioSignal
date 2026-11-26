using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Radios;

namespace RadioSignal.ListeningPost
{
    /// <summary>A radio the planner may give part of a band to: how wide it samples and how much of that is clean.</summary>
    public sealed record CoverageRadio(string Id, string Name, double MaxSampleRateMHz, double UsableFraction = 0.8);

    /// <summary>
    /// One radio's share of a band: the channels it listens to (<see cref="Covers"/>, the channels' full width) and the
    /// options its own engine runs with: its centre, rate and filter, and exactly its channels.
    /// </summary>
    public sealed record CoverageSegment(string RadioId, string RadioName, FrequencyRange Covers, ListeningPostOptions Options);

    /// <summary>How a band is split over radios, and the stretches of it left uncovered.</summary>
    public sealed record CoveragePlan(IReadOnlyList<CoverageSegment> Segments, IReadOnlyList<FrequencyRange> Gaps)
    {
        public bool IsComplete => Gaps.Count == 0;
    }

    /// <summary>
    /// Splits a Listening Post band over radios too narrow for it alone (see docs/multi-radio-architecture.md), so
    /// several cheap radios hear what one wide one would. Each segment is a run of neighbouring channels that fits one
    /// radio's clean bandwidth, with the radio tuned between two channels so its DC spike lands on none. The widest
    /// radios go first. Channels no radio is left for are gaps, shown as such. Every segment runs its own engine and
    /// its own spectrum: nothing is stitched together.
    /// </summary>
    public static class CoveragePlanner
    {
        /// <summary>
        /// The plan for <paramref name="band"/> over <paramref name="radios"/>, each used at most once. A radio that
        /// samples as fast as the band asks takes the whole band as it is defined (a single segment, as with one radio).
        /// </summary>
        public static CoveragePlan Plan(ListeningPostOptions band, IReadOnlyList<CoverageRadio> radios)
        {
            ArgumentNullException.ThrowIfNull(band);
            ArgumentNullException.ThrowIfNull(radios);
            var channels = ListeningPostEngine.ChannelList(band);
            double half = band.ChannelBandwidthKHz / 2000.0;
            if (channels.Count == 0)
                return new CoveragePlan(Array.Empty<CoverageSegment>(), Array.Empty<FrequencyRange>());

            var whole = new FrequencyRange(channels[0] - half, channels[^1] + half);
            if (radios.FirstOrDefault(r => r.MaxSampleRateMHz >= band.SampleRateMHz - 1e-9) is { } wide)
                return new CoveragePlan(new[] { new CoverageSegment(wide.Id, wide.Name, whole, band) }, Array.Empty<FrequencyRange>());

            var segments = new List<CoverageSegment>();
            int next = 0;
            foreach (var radio in radios.OrderByDescending(r => r.MaxSampleRateMHz * r.UsableFraction))
            {
                if (next >= channels.Count)
                    break;
                double rate = Math.Min(radio.MaxSampleRateMHz, band.SampleRateMHz);
                double usable = rate * radio.UsableFraction;
                // A run of channels that fits the radio's clean span, edges included
                int first = next, last = next;
                while (last + 1 < channels.Count && channels[last + 1] + half - (channels[first] - half) <= usable)
                    last++;
                if (channels[last] + half - (channels[first] - half) > usable)
                    continue; // not even one channel fits this radio
                next = last + 1;

                var mine = channels.Skip(first).Take(last - first + 1).ToList();
                var covers = new FrequencyRange(mine[0] - half, mine[^1] + half);
                double center = CenterBetweenChannels(mine, covers.CenterMHz);
                segments.Add(new CoverageSegment(radio.Id, radio.Name, covers, Segment(band, center, rate, covers, mine)));
            }

            var gaps = new List<FrequencyRange>();
            if (next < channels.Count)
            {
                // What is left, in runs of neighbouring channels (a raster's step apart, or a cluster)
                double step = band.ChannelSpacingKHz / 1000.0;
                int runStart = next;
                for (int i = next + 1; i <= channels.Count; i++)
                {
                    bool breaks = i == channels.Count || channels[i] - channels[i - 1] > Math.Max(step, 2 * half) * 1.5;
                    if (!breaks)
                        continue;
                    gaps.Add(new FrequencyRange(channels[runStart] - half, channels[i - 1] + half));
                    runStart = i;
                }
            }
            return new CoveragePlan(segments, gaps);
        }

        /// <summary>The middle of the run, moved to the nearest point halfway between two of its channels.</summary>
        internal static double CenterBetweenChannels(IReadOnlyList<double> channels, double middle)
        {
            if (channels.Count < 2)
                return middle; // one channel: the DC spike sits on it unless offset; keep it simple and centred
            double best = middle, bestDistance = double.MaxValue;
            for (int i = 0; i + 1 < channels.Count; i++)
            {
                double between = (channels[i] + channels[i + 1]) / 2;
                double distance = Math.Abs(between - middle);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = between;
                }
            }
            return best;
        }

        /// <summary>The band's options for one segment: its tuning and exactly its channels; everything else as the band's.</summary>
        private static ListeningPostOptions Segment(ListeningPostOptions band, double centerMHz, double rateMHz, FrequencyRange covers,
            IReadOnlyList<double> channels)
        {
            // Keep the band's spectrum resolution: the same bin width at the segment's rate
            int fft = 512;
            double wanted = band.FftSize * rateMHz / band.SampleRateMHz;
            while (fft < wanted)
                fft *= 2;
            double reach = Math.Max(Math.Abs(covers.HighMHz - centerMHz), Math.Abs(centerMHz - covers.LowMHz));
            return band.With(
                centerFrequencyMHz: centerMHz,
                sampleRateMHz: rateMHz,
                fftSize: fft,
                filterBandwidthMHz: Math.Min(rateMHz, 2 * reach * 1.1),
                channelsMHz: channels);
        }
    }
}
