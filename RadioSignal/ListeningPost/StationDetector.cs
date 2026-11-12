using System;
using System.Collections.Generic;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// Finds which channels of a fixed raster (the FM broadcast band's 200 kHz steps) carry a station, from averaged
    /// power spectra of the whole band. A channel becomes a station once it has stood clear of the noise floor for
    /// several updates in a row, and stays one: afterwards only <see cref="Channel.Active"/> follows the signal
    /// coming and going, so a list of stations never loses rows.
    /// <para>
    /// Two things that are not stations are turned away: energy on one side of the channel only (a neighbour's
    /// digital sidebands or splatter, where a station is roughly symmetric about its carrier) and a channel far below
    /// an adjacent one. The thresholds are properties; they are first guesses to tune against real captures.
    /// </para>
    /// Not thread-safe.
    /// </summary>
    public sealed class StationDetector
    {
        /// <summary>One raster channel and what the detector knows about it.</summary>
        public sealed class Channel
        {
            internal Channel(double offsetHz, int centreBin) { OffsetHz = offsetHz; CentreBin = centreBin; }

            /// <summary>Channel centre, relative to the spectrum's centre frequency.</summary>
            public double OffsetHz { get; }

            internal int CentreBin { get; }

            /// <summary>Mean power per bin across the channel, in dB (same reference as the spectrum).</summary>
            public double PowerDb { get; internal set; } = double.NegativeInfinity;

            /// <summary><see cref="PowerDb"/> above the noise floor.</summary>
            public double SnrDb { get; internal set; }

            /// <summary>Power in the lower half of the channel minus the upper half, in dB.</summary>
            public double AsymmetryDb { get; internal set; }

            /// <summary>True once the channel has been confirmed as a station. Never goes back to false.</summary>
            public bool Found { get; internal set; }

            /// <summary>True while a found station is on the air (with hysteresis).</summary>
            public bool Active { get; internal set; }

            internal int ConfirmCount, ReleaseCount;
        }

        private readonly Channel[] _channels;
        private readonly int _halfWidthBins;
        private readonly int _fftSize;
        private readonly float[] _sorted;
        private readonly bool _adjacentChannels;

        /// <param name="sampleRateHz">Span of the spectra passed to <see cref="Update"/>.</param>
        /// <param name="fftSize">Bins per spectrum, from −rate/2 to +rate/2.</param>
        /// <param name="channelOffsetsHz">Channel centres relative to the spectrum's centre, in ascending order.</param>
        /// <param name="occupiedWidthHz">Width around each centre that a station's power is measured over.</param>
        public StationDetector(double sampleRateHz, int fftSize, IReadOnlyList<double> channelOffsetsHz, double occupiedWidthHz = 150_000)
        {
            if (!(sampleRateHz > 0))
                throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
            ArgumentNullException.ThrowIfNull(channelOffsetsHz);

            _fftSize = fftSize;
            double binHz = sampleRateHz / fftSize;
            _halfWidthBins = Math.Max(1, (int)Math.Round(occupiedWidthHz / 2 / binHz));
            _channels = new Channel[channelOffsetsHz.Count];
            for (int i = 0; i < _channels.Length; i++)
            {
                int bin = fftSize / 2 + (int)Math.Round(channelOffsetsHz[i] / binHz);
                if (bin - _halfWidthBins < 0 || bin + _halfWidthBins >= fftSize)
                    throw new ArgumentOutOfRangeException(nameof(channelOffsetsHz), $"Channel {channelOffsetsHz[i]} Hz does not fit in the spectrum.");
                if (i > 0 && channelOffsetsHz[i] <= channelOffsetsHz[i - 1])
                    throw new ArgumentException("The channel offsets must be in ascending order.", nameof(channelOffsetsHz));
                _channels[i] = new Channel(channelOffsetsHz[i], bin);
            }
            // Neighbouring raster entries are adjacent channels when they sit about one channel width apart
            _adjacentChannels = _channels.Length > 1 && channelOffsetsHz[1] - channelOffsetsHz[0] <= 2 * occupiedWidthHz;
            _sorted = new float[fftSize];
        }

        /// <summary>A channel must be this far above the noise floor to count as a station or to become active again.</summary>
        public double OnSnrDb { get; set; } = 10.0;

        /// <summary>A station below this goes inactive after <see cref="ReleaseUpdates"/> updates.</summary>
        public double OffSnrDb { get; set; } = 6.0;

        /// <summary>Largest difference between the two halves of a channel that still looks like a station.</summary>
        public double MaxAsymmetryDb { get; set; } = 10.0;

        /// <summary>A channel this far below an adjacent channel is taken for the neighbour's splatter.</summary>
        public double NeighbourMaskDb { get; set; } = 30.0;

        /// <summary>Updates in a row a channel must qualify for before it becomes a station.</summary>
        public int ConfirmUpdates { get; set; } = 3;

        /// <summary>Updates in a row below <see cref="OffSnrDb"/> before a station goes inactive.</summary>
        public int ReleaseUpdates { get; set; } = 3;

        /// <summary>The noise floor found by the last <see cref="Update"/>: a low percentile of the bins, in dB.</summary>
        public double NoiseFloorDb { get; private set; } = double.NaN;

        public IReadOnlyList<Channel> Channels => _channels;

        /// <summary>
        /// Takes an averaged power spectrum (linear power per bin, −rate/2 to +rate/2) and returns the indexes of
        /// channels that became stations with this update.
        /// </summary>
        public IReadOnlyList<int> Update(ReadOnlySpan<float> power)
        {
            if (power.Length != _fftSize)
                throw new ArgumentException($"The spectrum must hold exactly {_fftSize} bins.", nameof(power));

            // Noise floor: a low percentile, so it holds even with most of the band occupied. The outer 5% on each
            // side is left out: the radio's anti-alias filter rolls off there and would drag the floor down.
            int margin = _fftSize / 20;
            var inner = power.Slice(margin, _fftSize - 2 * margin);
            inner.CopyTo(_sorted);
            Array.Sort(_sorted, 0, inner.Length);
            double floor = Math.Max(_sorted[(int)(inner.Length * 0.15)], 1e-20);
            NoiseFloorDb = 10 * Math.Log10(floor);

            foreach (var channel in _channels)
            {
                double lower = 0, upper = 0;
                for (int k = 1; k <= _halfWidthBins; k++)
                {
                    lower += power[channel.CentreBin - k];
                    upper += power[channel.CentreBin + k];
                }
                double mean = (lower + upper + power[channel.CentreBin]) / (2 * _halfWidthBins + 1);
                channel.PowerDb = 10 * Math.Log10(Math.Max(mean, 1e-20));
                channel.SnrDb = channel.PowerDb - NoiseFloorDb;
                channel.AsymmetryDb = 10 * Math.Log10(Math.Max(lower, 1e-20) / Math.Max(upper, 1e-20));
            }

            List<int>? found = null;
            for (int i = 0; i < _channels.Length; i++)
            {
                var channel = _channels[i];
                bool masked = false;
                if (_adjacentChannels)
                {
                    if (i > 0 && _channels[i - 1].PowerDb - channel.PowerDb > NeighbourMaskDb) masked = true;
                    if (i + 1 < _channels.Length && _channels[i + 1].PowerDb - channel.PowerDb > NeighbourMaskDb) masked = true;
                }
                bool qualifies = channel.SnrDb >= OnSnrDb && Math.Abs(channel.AsymmetryDb) <= MaxAsymmetryDb && !masked;

                if (!channel.Found)
                {
                    channel.ConfirmCount = qualifies ? channel.ConfirmCount + 1 : 0;
                    if (channel.ConfirmCount >= ConfirmUpdates)
                    {
                        channel.Found = true;
                        channel.Active = true;
                        channel.ReleaseCount = 0;
                        (found ??= new List<int>()).Add(i);
                    }
                    continue;
                }

                if (qualifies)
                {
                    channel.Active = true;
                    channel.ReleaseCount = 0;
                }
                else if (channel.SnrDb < OffSnrDb)
                {
                    if (++channel.ReleaseCount >= ReleaseUpdates)
                        channel.Active = false;
                }
                else
                {
                    channel.ReleaseCount = 0; // between the thresholds: hold the current state
                }
            }
            return found ?? (IReadOnlyList<int>)Array.Empty<int>();
        }
    }
}
