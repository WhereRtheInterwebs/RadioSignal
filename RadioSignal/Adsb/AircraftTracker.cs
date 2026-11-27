using System;
using System.Collections.Generic;

namespace RadioSignal.Adsb
{
    /// <summary>A point on an aircraft's trail.</summary>
    public readonly record struct TrackPoint(double Lat, double Lon, int? AltitudeFt, double TimeSeconds);

    /// <summary>Everything known about one aircraft, merged from all its messages.</summary>
    public sealed class Aircraft
    {
        internal Aircraft(uint key, uint address, AdsbAddressType type, double now)
        {
            Key = key;
            Address = address;
            AddressType = type;
            FirstSeen = LastSeen = now;
        }

        /// <summary>
        /// The tracker's key. This is the address, with bit 24 set for a non-ICAO address so it cannot collide with
        /// an ICAO one.
        /// </summary>
        public uint Key { get; }
        /// <summary>The 24-bit address.</summary>
        public uint Address { get; }
        /// <summary>ICAO, anonymous, or rebroadcast by a ground station.</summary>
        public AdsbAddressType AddressType { get; internal set; }
        /// <summary>Address as six hex digits.</summary>
        public string Hex => Address.ToString("X6");

        /// <summary>Flight number or registration.</summary>
        public string? Callsign { get; internal set; }
        /// <summary>Emitter category ("A3").</summary>
        public string? Category { get; internal set; }
        /// <summary>Squawk (four octal digits).</summary>
        public int? Squawk { get; internal set; }
        /// <summary>Barometric altitude, ft.</summary>
        public int? AltitudeFt { get; internal set; }
        /// <summary>GNSS height, ft.</summary>
        public int? GnssAltitudeFt { get; internal set; }
        /// <summary>Ground speed, kt.</summary>
        public double? GroundSpeedKt { get; internal set; }
        /// <summary>Track, degrees true.</summary>
        public double? TrackDeg { get; internal set; }
        /// <summary>Heading, degrees.</summary>
        public double? HeadingDeg { get; internal set; }
        /// <summary>Airspeed, kt.</summary>
        public double? AirspeedKt { get; internal set; }
        /// <summary>Vertical rate, ft/min.</summary>
        public int? VerticalRateFpm { get; internal set; }
        /// <summary>On the ground.</summary>
        public bool? OnGround { get; internal set; }
        /// <summary>Emergency state (type code 28), 0 for none.</summary>
        public int? Emergency { get; internal set; }
        /// <summary>The last flight status or surveillance status flagged an alert.</summary>
        public bool Alert { get; internal set; }
        /// <summary>ADS-B version, once an operational status message has said.</summary>
        public int? AdsbVersion { get; internal set; }

        /// <summary>Latitude of the last good position.</summary>
        public double? Lat { get; internal set; }
        /// <summary>Longitude of the last good position.</summary>
        public double? Lon { get; internal set; }
        /// <summary>When the position was last updated (stream seconds).</summary>
        public double? PositionTime { get; internal set; }
        /// <summary>Where it has been, oldest first.</summary>
        public List<TrackPoint> Trail { get; } = new();

        /// <summary>First message (stream seconds).</summary>
        public double FirstSeen { get; }
        /// <summary>Last message (stream seconds).</summary>
        public double LastSeen { get; internal set; }
        /// <summary>Messages taken from it.</summary>
        public long Messages { get; internal set; }
        /// <summary>Smoothed signal level, dBFS.</summary>
        public double SignalDb { get; internal set; } = double.NegativeInfinity;
        /// <summary>It has sent ADS-B (DF17/18); otherwise it is only known from Mode S replies.</summary>
        public bool HasAdsb { get; internal set; }
        /// <summary>Positions rejected as implausible (a jump no aircraft could make).</summary>
        public int RejectedPositions { get; internal set; }

        /// <summary>The links it has been heard on.</summary>
        public AdsbLinks Links { get; internal set; }

        /// <summary>The tracker's <see cref="AircraftTracker.Version"/> when this last changed.</summary>
        public long Version { get; internal set; }

        internal CprFrame? EvenFrame, OddFrame;
        internal double EvenTime, OddTime;
        internal int ConsecutiveRejects;
    }

    /// <summary>Settings for <see cref="AircraftTracker"/>.</summary>
    public sealed class AircraftTrackerOptions
    {
        /// <summary>An aircraft not heard for this long is dropped, seconds.</summary>
        public double ExpireSeconds { get; set; } = 60;
        /// <summary>An even/odd pair further apart than this is not resolved globally, seconds.</summary>
        public double CprPairSeconds { get; set; } = 10;
        /// <summary>A position this old no longer serves as the reference for local decoding, seconds.</summary>
        public double LocalReferenceSeconds { get; set; } = 120;
        /// <summary>The fastest an aircraft is believed to move, kt; a faster jump is rejected.</summary>
        public double MaxSpeedKt { get; set; } = 1200;
        /// <summary>The furthest from the receiver a position is believed, NM (radio horizon from 45,000 ft, plus some).</summary>
        public double MaxRangeNm { get; set; } = 400;
        /// <summary>Seconds between trail points.</summary>
        public double TrailIntervalSeconds { get; set; } = 2;
        /// <summary>Trail points kept per aircraft.</summary>
        public int MaxTrailPoints { get; set; } = 600;
        /// <summary>
        /// An address seen only in messages that could be noise (DF11, or a corrected DF17) needs this many hits
        /// within <see cref="ConfirmSeconds"/> before it becomes an aircraft.
        /// </summary>
        public int ConfirmHits { get; set; } = 2;
        /// <summary>Window for <see cref="ConfirmHits"/>, seconds.</summary>
        public double ConfirmSeconds { get; set; } = 30;
    }

    /// <summary>
    /// Merges messages into aircraft. It pairs even/odd positions and checks each fix for plausibility. It keeps
    /// noise from inventing aircraft, and it supplies the set of known addresses that lets the demodulator accept
    /// address/parity replies.
    /// <para>
    /// Without a receiver position, the tracker works one out from the first aircraft it resolves globally. That
    /// mean is well within the 180 NM a local decode needs, so single frames resolve from then on.
    /// </para>
    /// <para>Not thread-safe: one thread feeds it, and readers take a snapshot under the caller's lock.</para>
    /// </summary>
    public sealed class AircraftTracker
    {
        private readonly Dictionary<uint, Aircraft> _aircraft = new();
        private readonly Dictionary<uint, Pending> _pending = new();
        private readonly AircraftTrackerOptions _options;
        private double _refLatSum, _refLonSum;
        private int _refCount;

        private sealed class Pending
        {
            public double First;
            public int Hits;
            public readonly List<ModeSMessage> Messages = new();
        }

        /// <param name="options">Settings; defaults if null.</param>
        public AircraftTracker(AircraftTrackerOptions? options = null) => _options = options ?? new AircraftTrackerOptions();

        /// <summary>Settings.</summary>
        public AircraftTrackerOptions Options => _options;

        /// <summary>The receiver's position, or the tracker's estimate of it; null until either is known.</summary>
        public (double Lat, double Lon)? Reference { get; private set; }

        /// <summary>The reference is the tracker's estimate rather than a set position.</summary>
        public bool ReferenceIsEstimated { get; private set; }

        /// <summary>Sets the receiver position (null to let the tracker estimate it).</summary>
        public void SetReference(double? lat, double? lon)
        {
            if (lat is { } la && lon is { } lo) { Reference = (la, lo); ReferenceIsEstimated = false; }
            else { Reference = null; ReferenceIsEstimated = true; _refCount = 0; _refLatSum = _refLonSum = 0; }
        }

        /// <summary>Goes up on every change; each aircraft records the version it last changed at.</summary>
        public long Version { get; private set; }

        /// <summary>The aircraft being tracked.</summary>
        public IReadOnlyCollection<Aircraft> Aircraft => _aircraft.Values;

        /// <summary>The aircraft with this key, if tracked.</summary>
        public Aircraft? Find(uint key) => _aircraft.TryGetValue(key, out var a) ? a : null;

        /// <summary>
        /// The test the demodulator uses for address/parity replies. Only ICAO addresses of confirmed aircraft pass:
        /// a reply's address is only as good as the aircraft it matches.
        /// </summary>
        public bool IsKnownAddress(uint address) => _aircraft.ContainsKey(address & 0xFFFFFF);

        /// <summary>Takes one message; returns the aircraft it updated, or null if it was held back or ignored.</summary>
        public Aircraft? Process(ModeSMessage m)
        {
            uint key = m.AddressType == AdsbAddressType.Icao ? m.Address : m.Address | 0x1000000;
            if (!_aircraft.TryGetValue(key, out var a))
            {
                if (m.AddressFromParity) return null;
                // A clean extended squitter, or a UAT frame (whose Reed–Solomon check noise does not pass), is enough
                bool trusted = (m.Df is 17 or 18 && m.CorrectedBits == 0) || m.Link == AdsbLinks.Uat978;
                if (!trusted)
                {
                    if (!_pending.TryGetValue(key, out var p) || m.TimeSeconds - p.First > _options.ConfirmSeconds)
                        _pending[key] = p = new Pending { First = m.TimeSeconds };
                    p.Hits++;
                    if (p.Messages.Count < 8) p.Messages.Add(m);
                    if (p.Hits < _options.ConfirmHits) return null;
                    _pending.Remove(key);
                    a = Create(key, m);
                    foreach (var earlier in p.Messages)
                        if (!ReferenceEquals(earlier, m)) Apply(a, earlier);
                }
                else
                {
                    _pending.Remove(key);
                    a = Create(key, m);
                }
            }
            Apply(a, m);
            return a;
        }

        private Aircraft Create(uint key, ModeSMessage m)
        {
            var a = new Aircraft(key, m.Address, m.AddressType, m.TimeSeconds);
            _aircraft[key] = a;
            return a;
        }

        /// <summary>Drops aircraft and pending addresses gone quiet; returns the keys of the aircraft dropped.</summary>
        public List<uint> Expire(double nowSeconds)
        {
            var gone = new List<uint>();
            foreach (var (key, a) in _aircraft)
                if (nowSeconds - a.LastSeen > _options.ExpireSeconds) gone.Add(key);
            foreach (var key in gone) _aircraft.Remove(key);
            if (gone.Count > 0) Version++;

            List<uint>? stale = null;
            foreach (var (key, p) in _pending)
                if (nowSeconds - p.First > _options.ConfirmSeconds) (stale ??= new()).Add(key);
            if (stale is not null) foreach (var key in stale) _pending.Remove(key);
            return gone;
        }

        private void Apply(Aircraft a, ModeSMessage m)
        {
            Version++;
            a.Version = Version;
            a.Messages++;
            if (m.TimeSeconds > a.LastSeen) a.LastSeen = m.TimeSeconds;
            a.SignalDb = double.IsNegativeInfinity(a.SignalDb) ? m.SignalDb : a.SignalDb * 0.8 + m.SignalDb * 0.2;
            a.Links |= m.Link;
            if (m.Df is 17 or 18 || m.Link == AdsbLinks.Uat978) { a.HasAdsb = true; a.AddressType = m.AddressType; }

            if (m.Callsign is { Length: > 0 } cs) a.Callsign = cs;
            if (m.Category is not null) a.Category = m.Category;
            if (m.Squawk is { } sq) a.Squawk = sq;
            if (m.AltitudeFt is { } alt)
            {
                if (m.AltitudeIsGnss) a.GnssAltitudeFt = alt; else a.AltitudeFt = alt;
            }
            if (m.OnGround is { } g) a.OnGround = g;
            if (m.GroundSpeedKt is { } gs) a.GroundSpeedKt = gs;
            if (m.TrackDeg is { } trk) a.TrackDeg = trk;
            if (m.HeadingDeg is { } hdg) a.HeadingDeg = hdg;
            if (m.AirspeedKt is { } asp) a.AirspeedKt = asp;
            if (m.VerticalRateFpm is { } vr) a.VerticalRateFpm = vr;
            if (m.Emergency is { } em) a.Emergency = em;
            if (m.AdsbVersion is { } ver) a.AdsbVersion = ver;
            if (m.Df is 4 or 5 or 20 or 21 or 17 or 18 || m.Link == AdsbLinks.Uat978) a.Alert = m.Alert;

            if (m.Cpr is { } f) ApplyPosition(a, f, m.TimeSeconds);
            else if (m.Position is { } at) CommitPosition(a, at.Lat, at.Lon, m.TimeSeconds, absolute: true, frame: null);
        }

        private void ApplyPosition(Aircraft a, CprFrame f, double t)
        {
            // A switch between surface and airborne frames makes the stored pair meaningless
            if (f.Odd) { a.OddFrame = f; a.OddTime = t; } else { a.EvenFrame = f; a.EvenTime = t; }

            double lat, lon;
            bool global = false;
            if (!f.Surface && a.EvenFrame is { Surface: false } even && a.OddFrame is { Surface: false } odd
                && Math.Abs(a.EvenTime - a.OddTime) <= _options.CprPairSeconds
                && Cpr.TryGlobalAirborne(even, odd, f.Odd, out lat, out lon))
            {
                global = true;
            }
            else if (a.Lat is { } la && a.Lon is { } lo && a.PositionTime is { } pt && t - pt <= _options.LocalReferenceSeconds)
            {
                Cpr.Local(f, la, lo, out lat, out lon);
            }
            else if (Reference is { } r)
            {
                Cpr.Local(f, r.Lat, r.Lon, out lat, out lon);
                // Unambiguous only within half a zone of the reference
                if (AdsbGeo.DistanceNm(r.Lat, r.Lon, lat, lon) > (f.Surface ? 45 : 180)) return;
            }
            else return;

            CommitPosition(a, lat, lon, t, global, f);
        }

        /// <summary>
        /// Takes a resolved position if it is plausible. <paramref name="absolute"/> means it needed no reference (a
        /// global CPR decode, or a UAT position), so it can also seed the receiver estimate.
        /// </summary>
        private void CommitPosition(Aircraft a, double lat, double lon, double t, bool absolute, CprFrame? frame)
        {
            bool global = absolute;
            if (!Plausible(a, lat, lon, t))
            {
                a.RejectedPositions++;
                // One of the two frames is bad; drop the older so the next pair starts clean
                if (frame is { } f) { if (f.Odd) a.EvenFrame = null; else a.OddFrame = null; }
                // Several rejects in a row mean the position held is the bad one: forget it and start again
                if (++a.ConsecutiveRejects >= 3)
                {
                    a.Lat = a.Lon = null;
                    a.PositionTime = null;
                    a.ConsecutiveRejects = 0;
                }
                return;
            }
            a.ConsecutiveRejects = 0;

            bool firstFix = a.Lat is null;
            a.Lat = lat;
            a.Lon = lon;
            a.PositionTime = t;
            if (a.Trail.Count == 0 || t - a.Trail[^1].TimeSeconds >= _options.TrailIntervalSeconds)
            {
                a.Trail.Add(new TrackPoint(lat, lon, a.AltitudeFt ?? a.GnssAltitudeFt, t));
                if (a.Trail.Count > _options.MaxTrailPoints) a.Trail.RemoveRange(0, a.Trail.Count - _options.MaxTrailPoints);
            }

            if (global && firstFix && (Reference is null || ReferenceIsEstimated) && _refCount < 50)
            {
                _refLatSum += lat;
                _refLonSum += lon;
                _refCount++;
                Reference = (_refLatSum / _refCount, _refLonSum / _refCount);
                ReferenceIsEstimated = true;
            }
        }

        private bool Plausible(Aircraft a, double lat, double lon, double t)
        {
            if (Reference is { } r && !ReferenceIsEstimated && AdsbGeo.DistanceNm(r.Lat, r.Lon, lat, lon) > _options.MaxRangeNm)
                return false;
            if (a.Lat is { } la && a.Lon is { } lo && a.PositionTime is { } pt)
            {
                double dt = Math.Abs(t - pt);
                double limit = _options.MaxSpeedKt * dt / 3600 + 2;
                if (AdsbGeo.DistanceNm(la, lo, lat, lon) > limit) return false;
            }
            return true;
        }
    }
}
