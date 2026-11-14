using System;
using System.IO;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.ListeningPost;
using Xunit;

namespace RadioSignal.Tests;

public class CapturePlaybackTests
{
    [Fact]
    public void A_capture_in_a_preset_band_uses_its_channels_and_modulation()
    {
        // 8 MSPS around the marine band's channel 16
        var result = CaptureBand.For(156.9, 8.0);
        Assert.Equal(ListeningPostBand.MarineWeather, result.Preset);
        Assert.Equal(ListeningPostModulation.NarrowbandFm, result.Modulation);
        Assert.True(result.Guessed);
        Assert.Equal(156.9, result.Band.Options.CenterFrequencyMHz);
        Assert.Equal(8.0, result.Band.Options.SampleRateMHz);
        Assert.Equal(CaptureBand.Id, result.Band.Id);
    }

    [Fact]
    public void A_capture_in_no_band_gets_a_raster_with_the_tuned_channel()
    {
        var result = CaptureBand.For(433.5, 2.0, tunedMHz: 433.92, scopeMode: DemodulationMode.FmFsk);
        Assert.Null(result.Preset);
        Assert.Equal(ListeningPostModulation.NarrowbandFm, result.Modulation);
        var channels = result.Band.Options.ChannelsMHz!;
        Assert.Contains(433.92, channels);
        // No raster channel overlaps it
        Assert.DoesNotContain(channels, mhz => mhz != 433.92 && Math.Abs(mhz - 433.92) < 0.0125 - 1e-9);
        // Every channel fits in the captured span, and none sits on its centre (the DC spike)
        Assert.All(channels, mhz => Assert.InRange(mhz, 432.5, 434.5));
        Assert.DoesNotContain(433.5, channels);
        Assert.Equal(channels.OrderBy(m => m), channels);
    }

    [Fact]
    public void The_scope_demodulation_and_the_frequency_guide_the_guess()
    {
        Assert.Equal(ListeningPostModulation.Am, CaptureBand.For(315.0, 2.0, scopeMode: DemodulationMode.AmOok).Modulation);
        Assert.Equal(ListeningPostModulation.NarrowbandFm, CaptureBand.For(315.0, 2.0).Modulation);
        Assert.Equal(ListeningPostModulation.Am, CaptureBand.For(127.0, 2.0).Modulation); // in airband: a preset
    }

    [Fact]
    public void A_modulation_asked_for_replaces_the_preset()
    {
        var result = CaptureBand.For(156.9, 8.0, modulation: ListeningPostModulation.Am);
        Assert.False(result.Guessed);
        Assert.Equal(ListeningPostModulation.Am, result.Modulation);
        Assert.Null(result.Preset);
        Assert.Equal("AM", result.Band.Mode);
    }

    [Fact]
    public void The_engine_finds_a_voice_channel_on_a_capture_band()
    {
        var result = CaptureBand.For(433.5, 2.0, tunedMHz: 433.92, modulation: ListeningPostModulation.NarrowbandFm);
        var engine = new ListeningPostEngine(result.Band.Options);
        double rateHz = 2e6;
        var air = new FmBandSynthesizer(rateHz, new[] { new FmBandSynthesizer.Station((433.92 - 433.5) * 1e6, 20, 600, 3000) });
        var block = new byte[(int)(rateHz * 0.05) * 2];
        for (int i = 0; i < 40; i++)
        {
            air.Fill(block);
            engine.ProcessBlock(block);
        }
        Assert.Contains(engine.Stations, s => Math.Abs(s.FrequencyMHz - 433.92) < 1e-6);
    }

    [Fact]
    public void The_overview_shows_a_tone_in_its_row_and_only_while_it_is_on()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lp_overview_{Guid.NewGuid():N}.cs8");
        try
        {
            // 1 s at 1 MSPS: silence (noise) for the first half, a carrier at +250 kHz for the second
            const int rate = 1_000_000;
            var bytes = new byte[rate * 2];
            var random = new Random(3);
            for (int n = 0; n < rate; n++)
            {
                double i = random.NextDouble() * 4 - 2, q = random.NextDouble() * 4 - 2;
                if (n >= rate / 2)
                {
                    double phase = 2 * Math.PI * 250_000.0 * n / rate;
                    i += 60 * Math.Cos(phase);
                    q += 60 * Math.Sin(phase);
                }
                bytes[2 * n] = unchecked((byte)(sbyte)Math.Round(i));
                bytes[2 * n + 1] = unchecked((byte)(sbyte)Math.Round(q));
            }
            File.WriteAllBytes(path, bytes);

            var overview = CaptureSpectrogram.Build(path, columns: 100, bins: 64);
            Assert.Equal(100, overview.Columns);
            Assert.Equal(64, overview.Bins);
            int toneRow = 32 + 16; // +rate/4, lowest frequency first
            byte Level(int column, int row) => overview.Levels[column * overview.Bins + row];
            Assert.True(Level(80, toneRow) > 200, $"tone {Level(80, toneRow)}");
            Assert.True(Level(20, toneRow) < 80, $"before the tone {Level(20, toneRow)}");
            Assert.True(Level(80, 10) < 80, $"another row {Level(80, 10)}");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
