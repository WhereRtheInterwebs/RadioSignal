using System;
using System.Collections.Generic;
using System.Linq;
using RadioSignal.ListeningPost;
using Xunit;
using Xunit.Abstractions;

namespace RadioSignal.Tests;

/// <summary>A station heard through an RTL-SDR's share of a split band sounds as it does on a radio that takes the band whole.</summary>
public class ListeningPostRtlAudioTests
{
    private readonly ITestOutputHelper _out;
    public ListeningPostRtlAudioTests(ITestOutputHelper output) => _out = output;

    private (double PeakHz, double Rms, int Samples) Listen(ListeningPostOptions options, double stationMHz, double toneHz)
    {
        double rateHz = options.SampleRateMHz * 1e6;
        var air = new FmBandSynthesizer(rateHz, new[]
        {
            new FmBandSynthesizer.Station((stationMHz - options.CenterFrequencyMHz) * 1e6, 20, toneHz),
        });
        var engine = new ListeningPostEngine(options);
        var audio = new List<float>();
        engine.AudioReady += (station, left, right) =>
        {
            if (Math.Abs(station.FrequencyMHz - stationMHz) < 1e-6)
                audio.AddRange(left.ToArray());
        };
        int blockSamples = (int)(rateHz / 50);
        var block = new byte[blockSamples * 2];
        for (int i = 0; i < 150; i++) // 3 s of air
        {
            air.Fill(block);
            engine.ProcessBlock(block);
        }
        var tail = audio.Skip(audio.Count / 2).ToArray();
        return (PeakFrequency(tail, options.AudioSampleRateHz), tail.Length == 0 ? 0 : Math.Sqrt(tail.Average(x => (double)x * x)), audio.Count);
    }

    private static double PeakFrequency(float[] x, int rate)
    {
        if (x.Length < 1024)
            return double.NaN;
        double best = 0, bestHz = 0;
        for (double f = 50; f < 12_000; f += 10)
        {
            double re = 0, im = 0;
            for (int n = 0; n < x.Length; n++)
            {
                double a = 2 * Math.PI * f * n / rate;
                re += x[n] * Math.Cos(a);
                im += x[n] * Math.Sin(a);
            }
            double p = re * re + im * im;
            if (p > best)
            {
                best = p;
                bestHz = f;
            }
        }
        return bestHz;
    }

    [Fact]
    public void AToneOnFm_SoundsTheSame_OnARtlSegment_AsOnTheWholeBand()
    {
        var band = ListeningPostBand.FmBroadcast.Options;
        var whole = Listen(band, 89.1, 1000);
        var plan = CoveragePlanner.Plan(band, new[] { new CoverageRadio("rtl:a", "RTL a", 2.4, 0.8), new CoverageRadio("rtl:b", "RTL b", 2.4, 0.8) });
        var seg = plan.Segments.First(s => s.Covers.Contains(89.1));
        _out.WriteLine($"segment: centre {seg.Options.CenterFrequencyMHz} rate {seg.Options.SampleRateMHz} fft {seg.Options.FftSize} filter {seg.Options.FilterBandwidthMHz} channels {string.Join(",", seg.Options.ChannelsMHz ?? Array.Empty<double>())}");
        var split = Listen(seg.Options, 89.1, 1000);
        _out.WriteLine($"whole band: peak {whole.PeakHz} Hz rms {whole.Rms:0.000} samples {whole.Samples}");
        _out.WriteLine($"rtl segment: peak {split.PeakHz} Hz rms {split.Rms:0.000} samples {split.Samples}");
        Assert.InRange(whole.PeakHz, 990, 1010);
        Assert.InRange(split.PeakHz, 990, 1010);
    }
}
