using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>One aircraft the simulator flies.</summary>
    public sealed class SimulatedAircraft
    {
        /// <summary>24-bit address.</summary>
        public uint Icao { get; init; }
        /// <summary>Flight number.</summary>
        public string Callsign { get; init; } = "";
        /// <summary>The emitter category it broadcasts on 1090 MHz: "A3" large airplane, "A7" rotorcraft.</summary>
        public string Category { get; init; } = "A3";
        /// <summary>True for ADS-B out; false for a Mode S-only transponder (no position, only replies).</summary>
        public bool AdsB { get; init; } = true;
        /// <summary>Current latitude.</summary>
        public double Lat { get; set; }
        /// <summary>Current longitude.</summary>
        public double Lon { get; set; }
        /// <summary>Barometric altitude, ft.</summary>
        public double AltitudeFt { get; set; }
        /// <summary>Ground speed, kt.</summary>
        public double GroundSpeedKt { get; set; }
        /// <summary>Track, degrees true.</summary>
        public double TrackDeg { get; set; }
        /// <summary>Vertical rate, ft/min.</summary>
        public int VerticalRateFpm { get; set; }
        /// <summary>Squawk (four octal digits).</summary>
        public int Squawk { get; set; } = 1200;
        /// <summary>The link it transmits on: 1090 MHz, or (US general aviation) 978 MHz UAT only.</summary>
        public AdsbLinks Link { get; init; } = AdsbLinks.Es1090;

        internal double NextPosition, NextVelocity, NextIdent, NextAllCall, NextReply, NextUat;
        internal int UatSent;
        internal bool NextOdd;
    }

    /// <summary>
    /// Flies made-up traffic around a point and renders what it transmits as 8-bit IQ, so Sim mode exercises the real
    /// demodulator, tracker and map. Message rates follow real transponders: positions and velocities twice a
    /// second, identification every 5 s, acquisition squitters every second, and replies to (imagined) radar
    /// interrogations. Signal falls off with distance, and overlapping messages collide as they do on the air.
    /// </summary>
    public sealed class AdsbFlightSimulator
    {
        private readonly ModeSSignalSynth _synth;
        private readonly double _rateHz;
        private readonly double _centerLat, _centerLon;
        private readonly Random _rng;
        private readonly List<SimulatedAircraft> _aircraft = new();
        private readonly List<(byte[] Msg, double Start, double Amp, double Phase)> _pending = new();
        private readonly List<(byte[] Frame, double Start, double Amp, double Phase)> _uatPending = new();
        private readonly int _uatEvery;
        private UatSignalSynth? _uat;
        private double _time, _uatTime, _moveTime;

        /// <param name="sampleRateHz">The IQ rate to produce.</param>
        /// <param name="centerLat">Receiver latitude.</param>
        /// <param name="centerLon">Receiver longitude.</param>
        /// <param name="aircraft">How many to fly.</param>
        /// <param name="seed">Traffic and noise seed.</param>
        /// <param name="radiusNm">How far out they fly before turning back.</param>
        /// <param name="uatEvery">Every this many aircraft is a light aircraft on 978 MHz UAT only (0: none).</param>
        public AdsbFlightSimulator(double sampleRateHz, double centerLat, double centerLon, int aircraft = 12, int seed = 7,
            double radiusNm = 120, int uatEvery = 0)
        {
            _rateHz = sampleRateHz;
            _centerLat = centerLat;
            _centerLon = centerLon;
            RadiusNm = radiusNm;
            _uatEvery = uatEvery;
            _rng = new Random(seed);
            _synth = new ModeSSignalSynth(sampleRateHz, 3, seed + 1);
            NoiseRms = 3;
            for (int k = 0; k < aircraft; k++) _aircraft.Add(NewAircraft(k));
        }

        /// <summary>The rate <see cref="FillUat"/> produces (set before its first call): 4 samples per bit by default.</summary>
        public double UatSampleRateHz { get; set; } = UatDemodulator.RateFor(4);

        /// <summary>The traffic being flown.</summary>
        public IReadOnlyList<SimulatedAircraft> Aircraft => _aircraft;

        /// <summary>How far out the traffic flies, NM.</summary>
        public double RadiusNm { get; }

        /// <summary>Seconds of signal produced so far.</summary>
        public double TimeSeconds => _time;

        /// <summary>Signal amplitude (8-bit counts) of an aircraft 1 NM away; the rest fall off as 1 / distance.</summary>
        public double AmplitudeAt1Nm { get; set; } = 3000;

        /// <summary>
        /// Noise per component at 2.4 MSPS, in 8-bit counts. Other rates scale it by √(rate / 2.4 MHz), as a real
        /// front end does: noise power grows with the bandwidth let through.
        /// </summary>
        public double NoiseRms
        {
            get => _synth.NoiseRms / Math.Sqrt(_rateHz / 2.4e6);
            set => _synth.NoiseRms = value * Math.Sqrt(_rateHz / 2.4e6);
        }

        private SimulatedAircraft NewAircraft(int k)
        {
            double bearing = _rng.NextDouble() * 360, dist = 5 + _rng.NextDouble() * (RadiusNm - 5);
            var (lat, lon) = AdsbGeo.Offset(_centerLat, _centerLon, bearing, dist);
            bool adsb = k % 5 != 4; // one in five is Mode S only
            uint icao = (uint)_rng.Next(0x100000, 0xFFFFFF);
            if (adsb && _uatEvery > 0 && k % _uatEvery == _uatEvery - 1)
            {
                // A light aircraft with UAT out: low and slow, and silent on 1090
                return new SimulatedAircraft
                {
                    Icao = icao,
                    Callsign = $"N{_rng.Next(100, 999)}SM",
                    Link = AdsbLinks.Uat978,
                    Lat = lat,
                    Lon = lon,
                    AltitudeFt = 1500 + _rng.Next(0, 26) * 500,
                    GroundSpeedKt = 80 + _rng.NextDouble() * 100,
                    TrackDeg = _rng.NextDouble() * 360,
                    VerticalRateFpm = _rng.Next(-2, 3) * 256,
                    NextUat = _rng.NextDouble(),
                };
            }
            bool helicopter = adsb && k % 6 == 3; // a few are helicopters: low, slow and level
            int level = _rng.Next(0, 37);
            double speed = _rng.NextDouble();
            return new SimulatedAircraft
            {
                Icao = icao,
                Callsign = helicopter ? $"HELI{k}" : $"SIM{100 + k}",
                Category = helicopter ? "A7" : "A3",
                AdsB = adsb,
                Lat = lat,
                Lon = lon,
                AltitudeFt = helicopter ? 800 + level * 50 : 2000 + level * 1000,
                GroundSpeedKt = helicopter ? 60 + speed * 80 : 120 + speed * 360,
                TrackDeg = _rng.NextDouble() * 360,
                VerticalRateFpm = _rng.Next(-3, 4) * (helicopter ? 0 : 512),
                Squawk = 1000 + _rng.Next(0, 8) * 100 + _rng.Next(0, 8) * 10 + _rng.Next(0, 8),
                NextPosition = _rng.NextDouble() * 0.5,
                NextVelocity = _rng.NextDouble() * 0.5,
                NextIdent = _rng.NextDouble() * 5,
                NextAllCall = _rng.NextDouble(),
                NextReply = _rng.NextDouble() * 1.5,
                NextOdd = _rng.Next(2) == 0,
            };
        }

        /// <summary>Fills <paramref name="iq"/> with the next stretch of signal (2 bytes per sample) and moves the traffic on.</summary>
        public void Fill(Span<byte> iq)
        {
            int n = iq.Length / 2;
            double dt = n / _rateHz, t1 = _time + dt;
            MoveTo(t1);
            foreach (var a in _aircraft)
            {
                if (a.Link == AdsbLinks.Es1090) Schedule(a, t1);
            }

            _synth.Begin(n);
            long chunkEnd = _synth.ChunkStart + n;
            for (int k = _pending.Count - 1; k >= 0; k--)
            {
                var p = _pending[k];
                if (p.Start >= chunkEnd) continue;
                if (!_synth.Add(p.Msg, p.Start, p.Amp, p.Phase)) _pending.RemoveAt(k);
            }
            _synth.End(iq);
            _time = t1;
        }

        /// <summary>
        /// Fills <paramref name="iq"/> with the next stretch of the 978 MHz UAT channel at <see cref="UatSampleRateHz"/>.
        /// Each UAT aircraft sends one frame a second, a long one with its callsign every fourth. The UAT channel has
        /// its own clock; the traffic moves with whichever channel is furthest along.
        /// </summary>
        public void FillUat(Span<byte> iq)
        {
            _uat ??= new UatSignalSynth(UatSampleRateHz, 3 * Math.Sqrt(UatSampleRateHz / 2.4e6), _rng.Next());
            int n = iq.Length / 2;
            double t1 = _uatTime + n / UatSampleRateHz;
            MoveTo(t1);
            foreach (var a in _aircraft)
            {
                if (a.Link != AdsbLinks.Uat978) continue;
                double amp = Math.Min(100, AmplitudeAt1Nm / Math.Max(AdsbGeo.DistanceNm(_centerLat, _centerLon, a.Lat, a.Lon), 1));
                while (a.NextUat < t1)
                {
                    var payload = UatFrame.Encode(a.Icao, a.Lat, a.Lon, (int)a.AltitudeFt, a.GroundSpeedKt, a.TrackDeg, a.VerticalRateFpm,
                        callsign: a.UatSent++ % 4 == 0 ? a.Callsign : null);
                    _uatPending.Add((UatFrame.Seal(payload), a.NextUat * UatSampleRateHz, amp, _rng.NextDouble() * 2 * Math.PI));
                    a.NextUat += Jitter(1);
                }
            }
            _uat.Begin(n);
            long chunkEnd = _uat.ChunkStart + n;
            for (int k = _uatPending.Count - 1; k >= 0; k--)
            {
                var p = _uatPending[k];
                if (p.Start >= chunkEnd) continue;
                if (!_uat.Add(p.Frame, p.Start, p.Amp, p.Phase)) _uatPending.RemoveAt(k);
            }
            _uat.End(iq);
            _uatTime = t1;
        }

        /// <summary>Moves the traffic on to <paramref name="t"/> seconds, if it isn't there already.</summary>
        private void MoveTo(double t)
        {
            if (t <= _moveTime) return;
            double dt = t - _moveTime;
            foreach (var a in _aircraft) Move(a, dt);
            _moveTime = t;
        }

        private void Schedule(SimulatedAircraft a, double until)
        {
            double amp = Math.Min(100, AmplitudeAt1Nm / Math.Max(AdsbGeo.DistanceNm(_centerLat, _centerLon, a.Lat, a.Lon), 1));
            int alt = (int)Math.Round(a.AltitudeFt / 25) * 25;

            if (a.AdsB)
            {
                while (a.NextPosition < until)
                {
                    Queue(ModeSEncoder.AirbornePosition(a.Icao, a.Lat, a.Lon, alt, a.NextOdd), a.NextPosition, amp);
                    a.NextOdd = !a.NextOdd;
                    a.NextPosition += Jitter(0.5);
                }
                while (a.NextVelocity < until)
                {
                    Queue(ModeSEncoder.Velocity(a.Icao, a.GroundSpeedKt, a.TrackDeg, a.VerticalRateFpm), a.NextVelocity, amp);
                    a.NextVelocity += Jitter(0.5);
                }
                while (a.NextIdent < until)
                {
                    Queue(ModeSEncoder.Identification(a.Icao, a.Callsign, a.Category), a.NextIdent, amp);
                    a.NextIdent += Jitter(5);
                }
            }
            while (a.NextAllCall < until)
            {
                Queue(ModeSEncoder.AllCall(a.Icao), a.NextAllCall, amp);
                a.NextAllCall += Jitter(1);
            }
            while (a.NextReply < until)
            {
                byte[] reply = _rng.Next(3) switch
                {
                    0 => ModeSEncoder.AltitudeReply(a.Icao, alt),
                    1 => ModeSEncoder.IdentityReply(a.Icao, a.Squawk),
                    _ => ModeSEncoder.CommBIdentification(a.Icao, alt, a.Callsign),
                };
                Queue(reply, a.NextReply, amp);
                a.NextReply += Jitter(1.5);
            }
        }

        private void Queue(byte[] msg, double atSeconds, double amp)
            => _pending.Add((msg, atSeconds * _rateHz, amp, _rng.NextDouble() * 2 * Math.PI));

        private double Jitter(double period) => period * (0.8 + _rng.NextDouble() * 0.4);

        private void Move(SimulatedAircraft a, double dt)
        {
            double distNm = a.GroundSpeedKt * dt / 3600;
            (a.Lat, a.Lon) = AdsbGeo.Offset(a.Lat, a.Lon, a.TrackDeg, distNm);
            if (AdsbGeo.DistanceNm(_centerLat, _centerLon, a.Lat, a.Lon) > RadiusNm)
                a.TrackDeg = (AdsbGeo.BearingDeg(a.Lat, a.Lon, _centerLat, _centerLon) + _rng.NextDouble() * 60 - 30 + 360) % 360;
            a.AltitudeFt += a.VerticalRateFpm * dt / 60;
            if (a.AltitudeFt < 1500 && a.VerticalRateFpm < 0 || a.AltitudeFt > 41000 && a.VerticalRateFpm > 0)
                a.VerticalRateFpm = -a.VerticalRateFpm;
        }
    }
}
