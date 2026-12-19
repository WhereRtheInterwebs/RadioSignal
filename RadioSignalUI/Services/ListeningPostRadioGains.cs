using System.Collections.Concurrent;
using RadioSignal.Radios;

namespace RadioSignalUI.Services;

/// <summary>
/// A radio's gains while the Listening Post listens on it. A HackRF has an LNA (0–40 dB, 8 dB steps), a VGA (0–62 dB,
/// 2 dB steps) and a +14 dB amplifier; an RTL-SDR has one tuner gain (0–49.6 dB), kept in <see cref="LnaDb"/> with
/// <see cref="VgaDb"/> 0, since the device sums the two onto its gain table.
/// </summary>
public sealed record ListeningPostGain(double LnaDb, double VgaDb, bool Amp)
{
    /// <summary>What the Listening Post used before each radio had its own: the radio pipeline's own defaults.</summary>
    public static ListeningPostGain Default { get; } = new(40, 0, false);

    /// <summary>The highest tuner gain of an RTL-SDR (R820T family).</summary>
    public const double RtlMaxDb = 49.6;

    /// <summary>The gains kept within what a radio of <paramref name="kind"/> takes, on its steps.</summary>
    public ListeningPostGain For(RadioKind kind) => kind == RadioKind.RtlSdr
        ? new ListeningPostGain(Math.Clamp(Math.Round(LnaDb + VgaDb, 1), 0, RtlMaxDb), 0, false)
        : new ListeningPostGain(Math.Clamp(Math.Round(LnaDb / 8) * 8, 0, 40), Math.Clamp(Math.Round(VgaDb / 2) * 2, 0, 62), Amp);
}

/// <summary>
/// Each radio's Listening Post gains, by radio id. They belong to the radio, not to a band, so a radio moved to another
/// band keeps them. They are applied to the Listening Post's own stream only (<see cref="RadioSignal.RadioPipeline.RawRxLease.SetGains"/>),
/// never to the radio's pipeline, so the Oscilloscope's gains are left as they were.
/// </summary>
public sealed class ListeningPostRadioGains
{
    private readonly ConcurrentDictionary<string, ListeningPostGain> _byRadio = new(StringComparer.Ordinal);

    /// <summary>The gains of radio <paramref name="radioId"/>, a radio of <paramref name="kind"/>.</summary>
    public ListeningPostGain Get(string radioId, RadioKind kind) =>
        _byRadio.TryGetValue(radioId, out var gain) ? gain.For(kind) : ListeningPostGain.Default.For(kind);

    /// <summary>Keeps <paramref name="gain"/> (already within the radio's range) for radio <paramref name="radioId"/>.</summary>
    public void Set(string radioId, ListeningPostGain gain) => _byRadio[radioId] = gain;
}
