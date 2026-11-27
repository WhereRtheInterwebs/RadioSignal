using System;

namespace RadioSignal.Adsb
{
    /// <summary>Where a message's 24-bit address comes from.</summary>
    public enum AdsbAddressType
    {
        /// <summary>The aircraft's ICAO address (DF17, DF18 CF0, and every Mode S reply).</summary>
        Icao,
        /// <summary>DF18 CF1: an ADS-B transmitter with a self-assigned (anonymous) address.</summary>
        NonIcao,
        /// <summary>DF18 CF2/3/5: a ground station rebroadcasting a radar track (TIS-B).</summary>
        TisB,
        /// <summary>DF18 CF6: a ground station rebroadcasting another link, such as 978 MHz UAT (ADS-R).</summary>
        AdsR,
        /// <summary>A DF18 control field the decoder does not read.</summary>
        Unknown,
    }

    /// <summary>The data link a message came over.</summary>
    [Flags]
    public enum AdsbLinks
    {
        None = 0,
        /// <summary>1090 MHz extended squitter and Mode S replies.</summary>
        Es1090 = 1,
        /// <summary>978 MHz Universal Access Transceiver (US general aviation below 18,000 ft).</summary>
        Uat978 = 2,
    }

    /// <summary>One CPR-encoded position: 17-bit fractions of a latitude/longitude zone.</summary>
    /// <param name="Odd">Odd (F = 1) or even format.</param>
    /// <param name="Lat">Latitude, 0..131071.</param>
    /// <param name="Lon">Longitude, 0..131071.</param>
    /// <param name="Surface">A surface position (zones are 90° instead of 360°).</param>
    public readonly record struct CprFrame(bool Odd, int Lat, int Lon, bool Surface);

    /// <summary>
    /// A Mode S downlink whose parity checked (after any correction), with what it says decoded. Properties a
    /// format does not carry stay null.
    /// </summary>
    public sealed class ModeSMessage
    {
        /// <summary>The 7 or 14 bytes, corrected.</summary>
        public required byte[] Bytes { get; init; }

        /// <summary>Downlink format, 0..24 (−1 for a UAT message, which has none).</summary>
        public int Df { get; init; }

        /// <summary>The link it came over.</summary>
        public AdsbLinks Link { get; init; } = AdsbLinks.Es1090;

        /// <summary>Which receiver heard it (set by whoever runs the receivers; 0 when there is one).</summary>
        public int Receiver { get; set; }

        /// <summary>A position sent outright, as UAT does (1090 sends <see cref="Cpr"/> instead).</summary>
        public (double Lat, double Lon)? Position { get; internal set; }

        /// <summary>The 24-bit address.</summary>
        public uint Address { get; init; }

        /// <summary>What kind of address it is.</summary>
        public AdsbAddressType AddressType { get; internal set; } = AdsbAddressType.Icao;

        /// <summary>
        /// The address came out of the parity (DF0/4/5/16/20/21), so it only means something because that address was
        /// already being tracked: a damaged reply would just look like another address.
        /// </summary>
        public bool AddressFromParity { get; init; }

        /// <summary>Bits the CRC corrected (0 for a clean message).</summary>
        public int CorrectedBits { get; init; }

        /// <summary>DF11: the interrogator code the parity was XORed with (0 for a spontaneous squitter).</summary>
        public int Iid { get; init; }

        /// <summary>Sample index of the preamble's first pulse, with sub-sample precision.</summary>
        public double SampleTime { get; internal set; }

        /// <summary>When it arrived on the stream's clock, in seconds.</summary>
        public double TimeSeconds { get; internal set; }

        /// <summary>Mean pulse magnitude, dB relative to a full-scale 8-bit sample.</summary>
        public float SignalDb { get; internal set; }

        /// <summary>DF11/17 capability, DF18 control field, or DF4/5/20/21 flight status (bits 6–8).</summary>
        public int Capability { get; internal set; }

        /// <summary>On the ground (from CA, FS, VS or a surface position), when the message says.</summary>
        public bool? OnGround { get; internal set; }

        /// <summary>The flight status flags an alert (squawk changed, or an emergency code).</summary>
        public bool Alert { get; internal set; }

        /// <summary>The pilot pressed IDENT (special position identification).</summary>
        public bool Spi { get; internal set; }

        /// <summary>DF17/18 ME type code, 0..31.</summary>
        public int? TypeCode { get; internal set; }

        /// <summary>Flight number or registration, from identification or Comm-B register 2,0.</summary>
        public string? Callsign { get; internal set; }

        /// <summary>Emitter category, e.g. "A3" (large aircraft) or "B2" (balloon).</summary>
        public string? Category { get; internal set; }

        /// <summary>Altitude in feet: barometric, or GNSS height when <see cref="AltitudeIsGnss"/>.</summary>
        public int? AltitudeFt { get; internal set; }

        /// <summary>The altitude is GNSS (type codes 20–22), not barometric.</summary>
        public bool AltitudeIsGnss { get; internal set; }

        /// <summary>Squawk as four octal digits read in decimal (7700).</summary>
        public int? Squawk { get; internal set; }

        /// <summary>Emergency state from type code 28 (1 general, 2 medical, 3 fuel, 4 comms, 5 unlawful, 6 downed).</summary>
        public int? Emergency { get; internal set; }

        /// <summary>The encoded position, for the tracker to pair or resolve.</summary>
        public CprFrame? Cpr { get; internal set; }

        /// <summary>Ground speed in knots.</summary>
        public double? GroundSpeedKt { get; internal set; }

        /// <summary>Track over the ground, degrees true.</summary>
        public double? TrackDeg { get; internal set; }

        /// <summary>Heading, degrees (velocity subtypes 3/4).</summary>
        public double? HeadingDeg { get; internal set; }

        /// <summary>Airspeed in knots (velocity subtypes 3/4).</summary>
        public double? AirspeedKt { get; internal set; }

        /// <summary>The airspeed is true, not indicated.</summary>
        public bool AirspeedIsTrue { get; internal set; }

        /// <summary>Vertical rate, feet per minute (positive climbing).</summary>
        public int? VerticalRateFpm { get; internal set; }

        /// <summary>ADS-B version from an operational status message (0, 1 or 2).</summary>
        public int? AdsbVersion { get; internal set; }

        /// <summary>The message as hex.</summary>
        public string Hex => Convert.ToHexString(Bytes);

        /// <inheritdoc />
        public override string ToString() => $"DF{Df} {Address:X6} {Hex}";
    }
}
