using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.Radios;

namespace RadioSignal.Adsb
{
    /// <summary>One gain setting for the front end.</summary>
    /// <param name="LnaDb">LNA (RF) gain; on an RTL-SDR, the tuner gain.</param>
    /// <param name="VgaDb">VGA (baseband) gain; 0 on an RTL-SDR.</param>
    /// <param name="Amp">The HackRF's RF amplifier.</param>
    public readonly record struct GainSetting(double LnaDb, double VgaDb, bool Amp)
    {
        /// <summary>Roughly the total gain, for ordering and display (the amplifier counts as 14 dB).</summary>
        public double TotalDb => LnaDb + VgaDb + (Amp ? 14 : 0);

        /// <inheritdoc />
        public override string ToString() => VgaDb == 0 && !Amp
            ? $"{LnaDb:0.#} dB"
            : $"LNA {LnaDb:0} · VGA {VgaDb:0}{(Amp ? " · amp" : "")}";
    }

    /// <summary>What the gain finder is doing.</summary>
    public enum GainFinderPhase
    {
        /// <summary>Trying each setting in turn, lowest gain first.</summary>
        Sweeping,
        /// <summary>Holding the best setting found.</summary>
        Holding,
        /// <summary>Briefly trying the settings either side of the one held, in case conditions changed.</summary>
        Checking,
    }

    /// <summary>How one setting did.</summary>
    /// <param name="Setting">The setting.</param>
    /// <param name="MessagesPerSecond">Messages that passed parity per second.</param>
    /// <param name="ClippedFraction">Share of samples at the 8-bit limit.</param>
    public readonly record struct GainTrial(GainSetting Setting, double MessagesPerSecond, double ClippedFraction);

    /// <summary>
    /// Finds the front-end gain that decodes the most aircraft. A generic AGC levels the average signal, which is
    /// the wrong target here: ADS-B arrives as 120 µs bursts at any strength, from overhead to 200 NM out. So this
    /// measures what matters, the messages that pass parity per second, and treats clipping as a penalty.
    /// <list type="bullet">
    /// <item><b>Sweep:</b> each setting gets a few seconds, lowest gain first. The sweep stops climbing once clipping
    /// is heavy, because more gain only makes that worse.</item>
    /// <item><b>Hold:</b> the best setting is kept. Heavy clipping (a strong signal nearby) steps it down at once.</item>
    /// <item><b>Check:</b> every few minutes the settings either side are tried. Traffic and interference change
    /// through the day, so the finder moves if a neighbour is clearly better.</item>
    /// </list>
    /// <para>
    /// It has no radio of its own. The caller feeds it each block's counts and stream time with <see cref="Report"/>,
    /// and applies the setting it returns. That keeps it testable and lets it drive a HackRF, an RTL-SDR or a
    /// phone's radio alike.
    /// </para>
    /// </summary>
    public sealed class AdsbGainFinder
    {
        private readonly IReadOnlyList<GainSetting> _ladder;
        private readonly List<GainTrial> _trials = new();
        private int _index;
        private int _holdIndex;
        private double _holdRate;
        private double _phaseTime;      // stream seconds spent in the current dwell or hold
        private double _settle;         // seconds left to ignore after a change
        private long _msgs, _clipped, _samples;
        private double _seconds;
        private double _guardSeconds;
        private long _guardClipped, _guardSamples;
        private readonly List<(int Index, double Rate)> _checks = new();

        /// <summary>The settings a radio of this kind offers, lowest gain first.</summary>
        public static IReadOnlyList<GainSetting> LadderFor(RadioKind kind) => kind switch
        {
            // A probe from before it said which radio it has is a phone with a HackRF
            RadioKind.HackRf or RadioKind.Probe => new GainSetting[]
            {
                new(16, 10, false), new(24, 10, false), new(32, 10, false), new(40, 10, false), new(40, 20, false),
                new(32, 20, true), new(40, 20, true), new(40, 30, true), new(40, 40, true),
            },
            RadioKind.RtlSdr => new GainSetting[]
            {
                new(19.7, 0, false), new(29.7, 0, false), new(33.8, 0, false), new(37.2, 0, false),
                new(40.2, 0, false), new(42.1, 0, false), new(44.5, 0, false), new(49.6, 0, false),
            },
            _ => Array.Empty<GainSetting>(),
        };

        /// <param name="ladder">Settings in order of increasing gain. The sweep starts at the first.</param>
        public AdsbGainFinder(IReadOnlyList<GainSetting> ladder)
        {
            if (ladder.Count == 0) throw new ArgumentException("No gain settings to choose from", nameof(ladder));
            _ladder = ladder;
            Phase = GainFinderPhase.Sweeping;
            _settle = SettleSeconds;
        }

        /// <summary>Seconds each setting is tried for, at least.</summary>
        public double DwellSeconds { get; set; } = 4;

        /// <summary>A dwell runs on, up to <see cref="MaxDwellSeconds"/>, until this many messages have been counted (so a quiet sky still gets a fair comparison).</summary>
        public int DwellMessages { get; set; } = 40;

        /// <summary>The longest a dwell runs, seconds.</summary>
        public double MaxDwellSeconds { get; set; } = 10;

        /// <summary>Seconds ignored after each change while the radio settles.</summary>
        public double SettleSeconds { get; set; } = 0.3;

        /// <summary>Clipping above this share of samples halves a setting's score.</summary>
        public double ClipLimit { get; set; } = 0.005;

        /// <summary>Clipping above this stops the sweep climbing, and steps a held setting down at once.</summary>
        public double HeavyClip { get; set; } = 0.03;

        /// <summary>Seconds between checks of the neighbouring settings.</summary>
        public double RecheckSeconds { get; set; } = 300;

        /// <summary>How much better a neighbour must do to be moved to (0.15 = 15% more messages).</summary>
        public double MoveMargin { get; set; } = 0.15;

        /// <summary>The settings, lowest gain first.</summary>
        public IReadOnlyList<GainSetting> Ladder => _ladder;

        /// <summary>The setting to run now.</summary>
        public GainSetting Current => _ladder[_index];

        /// <summary>What it is doing.</summary>
        public GainFinderPhase Phase { get; private set; }

        /// <summary>The settings tried in the last sweep, with how each did.</summary>
        public IReadOnlyList<GainTrial> Trials => _trials;

        /// <summary>Messages per second at the held setting, measured over its last full hold period.</summary>
        public double HeldRate => _holdRate;

        /// <summary>One line for the page.</summary>
        public string Status => Phase switch
        {
            GainFinderPhase.Sweeping => $"Finding the best gain: trying {Current} ({_index + 1} of {_ladder.Count})",
            GainFinderPhase.Checking => $"Checking a neighbouring gain: {Current}",
            _ => Resumed ? $"Gain {Current}, as last time" : $"Gain {Current}",
        };

        /// <summary>
        /// Takes one block's counts: messages that passed parity, clipped samples and all samples, over
        /// <paramref name="seconds"/> of stream. Returns the new setting when it should change; otherwise null.
        /// </summary>
        public GainSetting? Report(long messages, long clippedSamples, long samples, double seconds)
        {
            if (seconds <= 0) return null;
            if (_settle > 0)
            {
                _settle -= seconds;
                return null;
            }
            _msgs += messages;
            _clipped += clippedSamples;
            _samples += samples;
            _seconds += seconds;
            _phaseTime += seconds;

            return Phase switch
            {
                GainFinderPhase.Sweeping => Sweep(),
                GainFinderPhase.Checking => Check(),
                _ => Hold(messages, clippedSamples, samples, seconds),
            };
        }

        private bool DwellDone => _phaseTime >= DwellSeconds && (_msgs >= DwellMessages || _phaseTime >= MaxDwellSeconds);

        private double Clip => _samples > 0 ? (double)_clipped / _samples : 0;

        private double Rate => _seconds > 0 ? _msgs / _seconds : 0;

        private double Score(GainTrial t) => t.MessagesPerSecond * (t.ClippedFraction > ClipLimit ? 0.5 : 1);

        private GainSetting? Sweep()
        {
            // Heavy clipping ends this setting early: there is nothing to learn by waiting
            bool heavy = _phaseTime >= 1 && Clip > HeavyClip;
            if (!DwellDone && !heavy) return null;
            _trials.Add(new GainTrial(Current, Rate, Clip));
            if (!heavy && _index + 1 < _ladder.Count) return MoveTo(_index + 1, GainFinderPhase.Sweeping);

            // Done: the best score. Near-ties (within 5%) go to the lower gain, which leaves more headroom
            double best = _trials.Max(Score);
            int pick;
            if (best <= 0)
            {
                // A silent sky: the most gain that doesn't clip, so the first aircraft is heard
                pick = _trials.FindLastIndex(t => t.ClippedFraction <= ClipLimit);
                if (pick < 0) pick = 0;
            }
            else pick = _trials.FindIndex(t => Score(t) >= best * 0.95);
            _holdIndex = pick;
            _holdRate = _trials[pick].MessagesPerSecond;
            return MoveTo(pick, GainFinderPhase.Holding);
        }

        private GainSetting? Hold(long messages, long clippedSamples, long samples, double seconds)
        {
            // Overload guard over the last couple of seconds
            _guardSeconds += seconds;
            _guardClipped += clippedSamples;
            _guardSamples += samples;
            if (_guardSeconds >= 2)
            {
                double clip = _guardSamples > 0 ? (double)_guardClipped / _guardSamples : 0;
                _guardSeconds = 0;
                _guardClipped = _guardSamples = 0;
                if (clip > HeavyClip && _index > 0)
                {
                    _holdIndex = _index - 1;
                    return MoveTo(_holdIndex, GainFinderPhase.Holding);
                }
            }

            if (_phaseTime < RecheckSeconds) return null;
            _holdRate = Rate;
            _checks.Clear();
            _checks.Add((_holdIndex, _holdRate));
            int first = _holdIndex + 1 < _ladder.Count ? _holdIndex + 1 : _holdIndex - 1;
            if (first < 0) { Reset(); return null; }
            return MoveTo(first, GainFinderPhase.Checking);
        }

        private GainSetting? Check()
        {
            if (!DwellDone && !(_phaseTime >= 1 && Clip > HeavyClip)) return null;
            _checks.Add((_index, Clip > ClipLimit ? Rate * 0.5 : Rate));
            // Up first, then down
            if (_index == _holdIndex + 1 && _holdIndex > 0) return MoveTo(_holdIndex - 1, GainFinderPhase.Checking);

            var (bestIndex, bestRate) = _checks.MaxBy(c => c.Rate);
            if (bestIndex != _holdIndex && bestRate > _holdRate * (1 + MoveMargin))
            {
                _holdIndex = bestIndex;
                _holdRate = bestRate;
            }
            return MoveTo(_holdIndex, GainFinderPhase.Holding);
        }

        private GainSetting MoveTo(int index, GainFinderPhase phase)
        {
            Phase = phase;
            Resumed = false;
            _index = index;
            Reset();
            _settle = SettleSeconds;
            return _ladder[index];
        }

        private void Reset()
        {
            _msgs = _clipped = _samples = 0;
            _seconds = 0;
            _phaseTime = 0;
            _guardSeconds = 0;
            _guardClipped = _guardSamples = 0;
        }

        /// <summary>True while holding a remembered setting that hasn't been checked against its neighbours yet.</summary>
        public bool Resumed { get; private set; }

        /// <summary>
        /// Skips the sweep: holds <paramref name="setting"/> (the one that worked last time) straight away. The
        /// neighbouring settings are checked after <paramref name="firstCheckSeconds"/> rather than the usual
        /// <see cref="RecheckSeconds"/>, so a setting that no longer suits is left soon. False, sweeping as before, when
        /// the setting isn't on this ladder.
        /// </summary>
        public bool Resume(GainSetting setting, double firstCheckSeconds = 60)
        {
            int index = -1;
            for (int k = 0; k < _ladder.Count; k++)
            {
                if (_ladder[k] == setting) { index = k; break; }
            }
            if (index < 0) return false;
            _trials.Clear();
            _holdIndex = index;
            _holdRate = 0;
            MoveTo(index, GainFinderPhase.Holding);
            _settle = 0;    // the lease opens at this setting: nothing changes
            _phaseTime = Math.Max(0, RecheckSeconds - firstCheckSeconds);
            Resumed = true;
            return true;
        }

        /// <summary>Starts a new sweep from the bottom (after a retune, or when asked).</summary>
        public GainSetting Restart()
        {
            _trials.Clear();
            return MoveTo(0, GainFinderPhase.Sweeping);
        }
    }
}
