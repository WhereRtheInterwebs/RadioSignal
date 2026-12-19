using System;
using System.Collections.Generic;
using System.Linq;

namespace RadioSignal.Radios
{
    /// <summary>How strictly an antenna ties its radio to the antenna's frequency ranges.</summary>
    public enum PinMode
    {
        /// <summary>The ranges only describe the antenna; jobs anywhere are fine.</summary>
        None,

        /// <summary>The radio prefers jobs inside the ranges, but can be borrowed for others.</summary>
        Soft,

        /// <summary>The radio takes only jobs inside the ranges.</summary>
        Hard,
    }

    /// <summary>The antenna attached to a radio, as the user describes it.</summary>
    public sealed record AntennaProfile
    {
        public string Name { get; init; } = "Antenna";

        public IReadOnlyList<FrequencyRange> Ranges { get; init; } = Array.Empty<FrequencyRange>();

        public PinMode Pin { get; init; } = PinMode.None;

        /// <summary>May this antenna be transmitted into? Off for a receive-only antenna or one that would not survive it.</summary>
        public bool TxAllowed { get; init; } = true;

        /// <summary>An antenna with no ranges described covers any band.</summary>
        public bool Covers(FrequencyRange span) => Ranges.Count == 0 || Ranges.Any(r => r.Contains(span));
    }

    /// <summary>Where a radio's frequency correction came from.</summary>
    public enum CorrectionSource
    {
        Manual,

        /// <summary>Learned from broadcast FM stations (<see cref="ListeningPost.TuningErrorEstimator"/>).</summary>
        FmBroadcast,

        /// <summary>Measured against a tone another radio transmitted (calibration).</summary>
        Loopback,
    }

    /// <summary>A radio's frequency error: tune this many ppm higher than asked to really be there.</summary>
    public sealed record FrequencyCorrection(double Ppm, CorrectionSource Source, DateTime MeasuredUtc);

    /// <summary>How well a radio suits a job, by the user's configuration of it.</summary>
    public enum RadioFit
    {
        /// <summary>The configuration rules it out (disabled, a hard pin elsewhere, an antenna not for transmitting).</summary>
        Rejected,

        Allowed,

        /// <summary>A pinned antenna covers the job.</summary>
        Preferred,
    }

    /// <summary>
    /// The user's configuration of one radio, kept across restarts by <see cref="RadioProfileStore"/>: its name, whether
    /// it may be used, its frequency correction and its antennas. The scheduler's "auto" choice of radio follows these.
    /// </summary>
    public sealed record RadioProfile
    {
        /// <summary>The radio's id in the registry (<see cref="RadioHost.Id"/>).</summary>
        public string Id { get; init; } = "";

        /// <summary>What the user calls it ("HackRF – FM yagi"), or null to use the radio's own name.</summary>
        public string? DisplayName { get; init; }

        public bool Enabled { get; init; } = true;

        public FrequencyCorrection? Correction { get; init; }

        /// <summary>
        /// Power the radio down when no tool has streamed from it for a while (<see cref="Hardware.RtlSdrDevice.DefaultPowerDownDelay"/>),
        /// and up again for the next stream. Only RTL-SDRs on this computer act on it: an open dongle runs warm even
        /// when idle, and a closed one can be taken by another program.
        /// </summary>
        public bool PowerDownWhenIdle { get; init; } = true;

        public IReadOnlyList<AntennaProfile> Antennas { get; init; } = Array.Empty<AntennaProfile>();

        /// <summary>
        /// How well this radio suits a job on <paramref name="span"/>, receiving or (<paramref name="transmit"/>)
        /// transmitting:
        /// <list type="bullet">
        /// <item>A disabled radio is rejected.</item>
        /// <item>With hard-pinned antennas, a job outside all their ranges is rejected, and one inside is preferred.</item>
        /// <item>A soft-pinned antenna covering the job makes it preferred.</item>
        /// <item>Transmitting needs every antenna that covers the frequency to allow it. Transmitting outside every
        /// configured range is rejected; an antenna with no ranges covers any band, and with no antennas configured,
        /// anything goes.</item>
        /// </list>
        /// </summary>
        public RadioFit Fit(FrequencyRange span, bool transmit = false)
        {
            if (!Enabled)
                return RadioFit.Rejected;
            if (Antennas.Count == 0)
                return RadioFit.Allowed;

            var hard = Antennas.Where(a => a.Pin == PinMode.Hard).ToList();
            if (hard.Count > 0 && !hard.Any(a => a.Covers(span)))
                return RadioFit.Rejected;

            if (transmit)
            {
                var covering = Antennas.Where(a => a.Covers(span)).ToList();
                if (covering.Count == 0 || covering.Any(a => !a.TxAllowed))
                    return RadioFit.Rejected;
            }

            return Antennas.Any(a => a.Pin != PinMode.None && a.Covers(span)) ? RadioFit.Preferred : RadioFit.Allowed;
        }
    }
}
