using System;
using RadioSignal.Dsp;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// What the band's search decides about a station and its listener's settings, which its demodulator needs every
    /// block. On the desktop the engine fills it in; for a station demodulated on a probe it crosses the link
    /// (<see cref="PackedAudioControl"/>).
    /// </summary>
    /// <param name="AutoSquelch">Silence the audio while the station is off the air.</param>
    /// <param name="Listed">A voice channel heard at least once: only listed channels produce audio.</param>
    /// <param name="StereoEnabled">Broadcast FM: strong enough to decode stereo.</param>
    /// <param name="StereoBlend">Broadcast FM: the stereo width, 0 (mono) to 1, for its signal strength.</param>
    /// <param name="DetectorActive">Broadcast FM: the band's search sees the station on the air.</param>
    /// <param name="WantAudio">
    /// A probe-demodulated station: code its audio (someone is listening to it or recording it). Without it the probe
    /// sends only its waveform and measurements, which costs the phone a fraction of the work.
    /// </param>
    /// <param name="Peaks">A probe-demodulated station: send its waveform peaks, computed from the demodulator's audio.</param>
    public readonly record struct StationControl(bool AutoSquelch, bool Listed, bool StereoEnabled, double StereoBlend, bool DetectorActive,
        bool WantAudio = true, bool Peaks = false);

    /// <summary>
    /// One station's demodulator: broadcast FM (stereo and RDS) or a voice mode, with the audio of the last block. The
    /// same on the desktop (<see cref="ListeningPostEngine"/>) and on a probe that demodulates for it
    /// (<see cref="PackedAudioEncoder"/>), so a station sounds the same wherever it is demodulated.
    /// </summary>
    public sealed class StationDemodulator
    {
        /// <summary>The multiplex rate of the RDS decoder a voice station has (never fed: only broadcast FM carries RDS).</summary>
        internal const int NoRdsRateHz = 250_000;

        private StationDemodulator(WfmDemodulator? wfm, NarrowbandDemodulator? voice, RdsDecoder rds)
        {
            Wfm = wfm;
            Voice = voice;
            Rds = rds;
        }

        /// <summary>
        /// A demodulator for a channel at <paramref name="channelRateHz"/>, demodulated as <paramref name="modulation"/>
        /// (an SSB band's LSB channels already resolved by <see cref="ListeningPostEngine.ModulationAt"/>).
        /// </summary>
        public static StationDemodulator Create(ListeningPostModulation modulation, double channelRateHz, int audioRateHz,
            double deviationHz, double audioBandwidthHz, double deemphasisSeconds)
        {
            if (modulation == ListeningPostModulation.WidebandFm)
            {
                var wfm = new WfmDemodulator(channelRateHz, audioRateHz, deemphasisSeconds: deemphasisSeconds);
                return new StationDemodulator(wfm, null, new RdsDecoder(wfm.ChannelSampleRateHz));
            }
            var mode = modulation switch
            {
                ListeningPostModulation.Am => NarrowbandDemodulator.Mode.Am,
                ListeningPostModulation.Usb => NarrowbandDemodulator.Mode.Usb,
                ListeningPostModulation.Lsb => NarrowbandDemodulator.Mode.Lsb,
                _ => NarrowbandDemodulator.Mode.Fm,
            };
            var voice = new NarrowbandDemodulator(channelRateHz, mode, audioRateHz, deviationHz, audioBandwidthHz);
            return new StationDemodulator(null, voice, new RdsDecoder(NoRdsRateHz));
        }

        /// <summary>Broadcast FM's demodulator; null for a voice station.</summary>
        public WfmDemodulator? Wfm { get; }

        /// <summary>A voice station's demodulator; null for broadcast FM.</summary>
        public NarrowbandDemodulator? Voice { get; }

        public RdsDecoder Rds { get; }

        /// <summary>The audio of the last block (<see cref="AudioCount"/> samples): left and right, the same for mono.</summary>
        public float[] Left { get; private set; } = Array.Empty<float>();

        public float[] Right { get; private set; } = Array.Empty<float>();

        public int AudioCount { get; private set; }

        /// <summary>A voice station's squelch is open now; for broadcast FM, the band's search says it is on the air.</summary>
        public bool Active(bool detectorActive) => Voice != null ? Voice.SquelchOpen : detectorActive;

        /// <summary>Demodulates the station's next channel samples.</summary>
        public void Demodulate(ReadOnlySpan<ComplexF> samples, in StationControl control)
        {
            if (Voice != null)
            {
                int room = Voice.MaxAudioCount(samples.Length);
                if (Left.Length < room)
                {
                    Left = new float[room];
                    Right = new float[room];
                }
                // The demodulator's own noise squelch silences it between transmissions
                Voice.SquelchEnabled = control.AutoSquelch;
                if (!control.Listed)
                {
                    // Not heard yet: only the squelch is needed, to tell a signal from noise
                    Voice.Measure(samples);
                    AudioCount = 0;
                    return;
                }
                AudioCount = Voice.Process(samples, Left);
                Left.AsSpan(0, AudioCount).CopyTo(Right);
                return;
            }

            var wfm = Wfm!;
            int capacity = wfm.MaxAudioCount(samples.Length);
            // Stereo only for a station strong enough to carry it: the difference signal is the noisy part of FM.
            // Between the minimum and full strength, the difference is turned down to keep its hiss in check.
            wfm.StereoEnabled = control.StereoEnabled;
            wfm.StereoBlend = control.StereoBlend;
            if (Left.Length < capacity)
            {
                Left = new float[capacity];
                Right = new float[capacity];
            }
            AudioCount = wfm.Process(samples, Left, Right);
            if (control.DetectorActive)
                Rds.Process(wfm.Multiplex);
            if (control.AutoSquelch && !control.DetectorActive)
            {
                Array.Clear(Left, 0, AudioCount);
                Array.Clear(Right, 0, AudioCount);
            }
        }
    }
}
