using RadioSignal.Dsp;
using RadioSignal.ListeningPost;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>
/// FM stereo: the demodulator locks to the 19 kHz pilot and separates left from right, stays mono without a pilot
/// or when told to, and the engine decodes stereo only for stations strong enough to carry it.
/// </summary>
public class StereoTests
{
    private const int ChannelRate = 312_500;
    private readonly ITestOutputHelper _log;

    public StereoTests(ITestOutputHelper log) => _log = log;

    private static double ToneAmplitude(ReadOnlySpan<float> samples, double toneHz, double sampleRateHz = 48_000)
    {
        double re = 0, im = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * toneHz * i / sampleRateHz);
            re += samples[i] * cos;
            im += samples[i] * sin;
        }
        return 2 * Math.Sqrt(re * re + im * im) / samples.Length;
    }

    private static double Deemphasis(double hz) => 1 / Math.Sqrt(1 + Math.Pow(2 * Math.PI * hz * 75e-6, 2));

    /// <summary>
    /// One second of an FM channel carrying left = 0.8·sin(1 kHz) and right = 0.8·sin(3 kHz): as a standard stereo
    /// multiplex with a 10% pilot, or as their mono sum with no pilot.
    /// </summary>
    private static ComplexF[] Channel(bool stereo, double pilotPhase = 0.9)
    {
        var channel = new ComplexF[ChannelRate];
        double phase = 0;
        for (int i = 0; i < channel.Length; i++)
        {
            double t = (double)i / ChannelRate;
            double left = 0.8 * Math.Sin(2 * Math.PI * 1_000 * t), right = 0.8 * Math.Sin(2 * Math.PI * 3_000 * t);
            double pilot = 2 * Math.PI * 19_000 * t + pilotPhase;
            double multiplex = stereo
                ? 0.9 * ((left + right) / 2 + (left - right) / 2 * Math.Sin(2 * pilot)) + 0.1 * Math.Sin(pilot)
                : 0.9 * (left + right) / 2;
            phase += 2 * Math.PI * 75_000 * multiplex / ChannelRate;
            channel[i] = new ComplexF((float)(30 * Math.Cos(phase)), (float)(30 * Math.Sin(phase)));
        }
        return channel;
    }

    private static (float[] Left, float[] Right) Demodulate(WfmDemodulator demodulator, ComplexF[] channel)
    {
        var left = new List<float>();
        var right = new List<float>();
        for (int pos = 0; pos < channel.Length; pos += 15_625)
        {
            int n = Math.Min(15_625, channel.Length - pos);
            var l = new float[demodulator.MaxAudioCount(n)];
            var r = new float[l.Length];
            int got = demodulator.Process(channel.AsSpan(pos, n), l, r);
            left.AddRange(l.AsSpan(0, got).ToArray());
            right.AddRange(r.AsSpan(0, got).ToArray());
        }
        return (left.ToArray(), right.ToArray());
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(-2.4)]
    public void Stereo_SeparatesLeftFromRight(double pilotPhase)
    {
        var demodulator = new WfmDemodulator(ChannelRate);
        var (left, right) = Demodulate(demodulator, Channel(stereo: true, pilotPhase));

        Assert.True(demodulator.PilotDetected);
        Assert.True(demodulator.IsStereo);
        Assert.InRange(demodulator.PilotLevel, 0.09, 0.11);

        // The last 0.2 s, well after the loop has locked
        var l = left.AsSpan(left.Length - 9_600);
        var r = right.AsSpan(right.Length - 9_600);
        double leftOwn = ToneAmplitude(l, 1_000), leftOther = ToneAmplitude(l, 3_000);
        double rightOwn = ToneAmplitude(r, 3_000), rightOther = ToneAmplitude(r, 1_000);
        _log.WriteLine($"left: 1 kHz {leftOwn:F3}, 3 kHz {leftOther:F4} ({20 * Math.Log10(leftOther / rightOwn):F0} dB); " +
                       $"right: 3 kHz {rightOwn:F3}, 1 kHz {rightOther:F4} ({20 * Math.Log10(rightOther / leftOwn):F0} dB)");
        Assert.InRange(leftOwn, 0.72 * Deemphasis(1_000) * 0.97, 0.72 * Deemphasis(1_000) * 1.03);
        Assert.InRange(rightOwn, 0.72 * Deemphasis(3_000) * 0.97, 0.72 * Deemphasis(3_000) * 1.03);
        // At least 30 dB of separation
        Assert.True(leftOther < rightOwn * 0.03, $"3 kHz in the left channel: {leftOther}");
        Assert.True(rightOther < leftOwn * 0.03, $"1 kHz in the right channel: {rightOther}");
    }

    [Fact]
    public void NoPilot_IsMono_OnBothOutputs()
    {
        var demodulator = new WfmDemodulator(ChannelRate);
        var (left, right) = Demodulate(demodulator, Channel(stereo: false));

        Assert.False(demodulator.PilotDetected);
        Assert.False(demodulator.IsStereo);
        Assert.True(demodulator.PilotLevel < 0.02);
        Assert.Equal(left, right);
        Assert.InRange(ToneAmplitude(left.AsSpan(left.Length - 9_600), 1_000), 0.36 * Deemphasis(1_000) * 0.97, 0.36 * Deemphasis(1_000) * 1.03);
    }

    [Fact]
    public void StereoDisabled_PlaysAStereoStationInMono()
    {
        var demodulator = new WfmDemodulator(ChannelRate) { StereoEnabled = false };
        var (left, right) = Demodulate(demodulator, Channel(stereo: true));

        Assert.True(demodulator.PilotDetected);
        Assert.False(demodulator.IsStereo);
        Assert.Equal(left, right);
        // Both tones, at half level each
        var tail = left.AsSpan(left.Length - 9_600);
        Assert.InRange(ToneAmplitude(tail, 1_000), 0.36 * Deemphasis(1_000) * 0.97, 0.36 * Deemphasis(1_000) * 1.03);
        Assert.InRange(ToneAmplitude(tail, 3_000), 0.36 * Deemphasis(3_000) * 0.97, 0.36 * Deemphasis(3_000) * 1.03);
    }

    [Fact]
    public void HalfBlend_KeepsAQuarterOfTheOtherChannel()
    {
        // Left = (L+R)/2 + ½·(L−R)/2 = ¾L + ¼R, and the mirror image on the right
        var demodulator = new WfmDemodulator(ChannelRate) { StereoBlend = 0.5 };
        var (left, right) = Demodulate(demodulator, Channel(stereo: true));

        Assert.True(demodulator.IsStereo);
        Assert.Equal(0.5, demodulator.StereoWidth, 3);
        var l = left.AsSpan(left.Length - 9_600);
        var r = right.AsSpan(right.Length - 9_600);
        Assert.InRange(ToneAmplitude(l, 1_000), 0.54 * Deemphasis(1_000) * 0.97, 0.54 * Deemphasis(1_000) * 1.03);
        Assert.InRange(ToneAmplitude(l, 3_000), 0.18 * Deemphasis(3_000) * 0.97, 0.18 * Deemphasis(3_000) * 1.03);
        Assert.InRange(ToneAmplitude(r, 3_000), 0.54 * Deemphasis(3_000) * 0.97, 0.54 * Deemphasis(3_000) * 1.03);
        Assert.InRange(ToneAmplitude(r, 1_000), 0.18 * Deemphasis(1_000) * 0.97, 0.18 * Deemphasis(1_000) * 1.03);
    }

    [Fact]
    public void ZeroBlend_IsMonoWhileStillDecodingStereo()
    {
        var demodulator = new WfmDemodulator(ChannelRate) { StereoBlend = 0 };
        var (left, right) = Demodulate(demodulator, Channel(stereo: true));

        Assert.True(demodulator.IsStereo);
        Assert.Equal(0, demodulator.StereoWidth);
        Assert.Equal(left, right);
    }

    [Fact]
    public void BlendChange_IsEasedIn()
    {
        var demodulator = new WfmDemodulator(ChannelRate);
        var channel = Channel(stereo: true);
        Demodulate(demodulator, channel);
        Assert.Equal(1, demodulator.StereoWidth);

        // A 50 ms chunk after the target drops: well on the way, not there yet
        demodulator.StereoBlend = 0;
        int n = ChannelRate / 20;
        var l = new float[demodulator.MaxAudioCount(n)];
        var r = new float[l.Length];
        demodulator.Process(channel.AsSpan(0, n), l, r);
        Assert.InRange(demodulator.StereoWidth, 0.6, 0.8);   // e^(−0.05/0.15) ≈ 0.72

        // A second more and it has arrived
        Demodulate(demodulator, channel);
        Assert.Equal(0, demodulator.StereoWidth);
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(13, 0)]
    [InlineData(21.5, 0.5)]
    [InlineData(30, 1)]
    [InlineData(45, 1)]
    public void BlendFollowsSnr_BetweenMinimumAndFull(double snrDb, double blend)
    {
        Assert.Equal(blend, ListeningPostEngine.Station.BlendFor(snrDb, 13, 30), 6);
        Assert.Equal(1, ListeningPostEngine.Station.BlendFor(snrDb, 13, 13));
    }

    [Fact]
    public void MonoOverload_GivesTheSumOfAStereoStation()
    {
        var demodulator = new WfmDemodulator(ChannelRate);
        var channel = Channel(stereo: true);
        var audio = new List<float>();
        for (int pos = 0; pos < channel.Length; pos += 15_625)
        {
            var buffer = new float[demodulator.MaxAudioCount(15_625)];
            int got = demodulator.Process(channel.AsSpan(pos, 15_625), buffer);
            audio.AddRange(buffer.AsSpan(0, got).ToArray());
        }
        var tail = audio.ToArray().AsSpan(audio.Count - 9_600);
        Assert.InRange(ToneAmplitude(tail, 1_000), 0.36 * Deemphasis(1_000) * 0.97, 0.36 * Deemphasis(1_000) * 1.03);
        Assert.InRange(ToneAmplitude(tail, 3_000), 0.36 * Deemphasis(3_000) * 0.97, 0.36 * Deemphasis(3_000) * 1.03);
    }

    [Fact]
    public void Engine_DecodesStereo_OnlyForStationsStrongEnoughToCarryIt()
    {
        var air = new FmBandSynthesizer(20e6, new[]
        {
            new FmBandSynthesizer.Station(-6.9e6, 30, 1_000, 75_000, RightToneHz: 3_000),
            new FmBandSynthesizer.Station(1.1e6, 2.5, 1_000, 75_000, RightToneHz: 3_000), // stereo, but weak
            new FmBandSynthesizer.Station(5.1e6, 30, 1_000),                               // mono
        });
        var engine = new ListeningPostEngine(new ListeningPostOptions { DetectIntervalSeconds = 0.05 });
        var left = new Dictionary<double, List<float>>();
        var right = new Dictionary<double, List<float>>();
        int block = 0;
        engine.AudioReady += (station, l, r) =>
        {
            if (block < 12)
                return;
            if (!left.ContainsKey(station.FrequencyMHz))
            {
                left[station.FrequencyMHz] = new List<float>();
                right[station.FrequencyMHz] = new List<float>();
            }
            left[station.FrequencyMHz].AddRange(l.ToArray());
            right[station.FrequencyMHz].AddRange(r.ToArray());
        };
        var iq = new byte[2_000_000];
        for (; block < 16; block++)
        {
            air.Fill(iq);
            engine.ProcessBlock(iq);
        }

        var strong = engine.Stations.Single(s => s.FrequencyMHz == 91.1);
        var weak = engine.Stations.Single(s => s.FrequencyMHz == 99.1);
        var mono = engine.Stations.Single(s => s.FrequencyMHz == 103.1);
        _log.WriteLine($"91.1: {strong.SnrDb:F1} dB stereo {strong.Stereo} width {strong.StereoWidth:F2}; " +
                       $"99.1: {weak.SnrDb:F1} dB stereo {weak.Stereo} width {weak.StereoWidth:F2}; 103.1: stereo {mono.Stereo}");

        Assert.True(strong.Stereo);
        Assert.Equal(1, strong.StereoWidth);
        var l = left[91.1].ToArray();
        var r = right[91.1].ToArray();
        // Full-deviation multiplex: each channel's tone at 0.9, less de-emphasis
        Assert.InRange(ToneAmplitude(l, 1_000), 0.9 * Deemphasis(1_000) * 0.95, 0.9 * Deemphasis(1_000) * 1.05);
        Assert.InRange(ToneAmplitude(r, 3_000), 0.9 * Deemphasis(3_000) * 0.95, 0.9 * Deemphasis(3_000) * 1.05);
        Assert.True(ToneAmplitude(l, 3_000) < 0.03);
        Assert.True(ToneAmplitude(r, 1_000) < 0.03);

        // Above the stereo minimum but well short of full strength: stereo, blended most of the way to mono
        Assert.InRange(weak.SnrDb, 13, 20);
        Assert.True(weak.Stereo);
        double expected = ListeningPostEngine.Station.BlendFor(weak.SnrDb, 13, 30);
        Assert.InRange(weak.StereoWidth, expected - 0.1, expected + 0.1);
        // Each side carries much of the other's tone: (1 − width)/2 of it against (1 + width)/2 of its own
        var wl = left[99.1].ToArray();
        Assert.True(ToneAmplitude(wl, 3_000) / Deemphasis(3_000) > 0.4 * ToneAmplitude(wl, 1_000) / Deemphasis(1_000));

        Assert.False(mono.Stereo);
        Assert.Equal(left[103.1], right[103.1]);
    }
}
