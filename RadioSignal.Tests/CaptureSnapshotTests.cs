using System;
using System.IO;
using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Snapshots save what the scope shows, and captures open with their own settings (or defaults), never the last file's.
/// </summary>
public class CaptureSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RadioSignal_SnapshotTests_" + Guid.NewGuid().ToString("N"));

    public CaptureSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // A CAME burst 1 MHz above a 315 MHz centre, with noise like a real HackRF capture at working gain (a 315 MHz capture
    // here measured ~3,160 power across 8 MSPS, i.e. ~40 LSB per component).
    private static byte[] OffsetBurst(double offsetKHz = 1000.0) =>
        CaptureManager.SynthesizeRawIqBurst(Timings.GenerateCameTimings(0xBB8).ToArray(), 8.0, offsetKHz, 120, 40.0, 3, leadInMs: 4, leadOutMs: 4);

    private static DsoSettings FilteredView() => new()
    {
        CenterFrequencyMHz = 315.0,
        SampleRateMHz = 8.0,
        EnableNarrowbandFirFilter = true,
        ChannelBandwidthKHz = 200.0,
        FrequencyOffsetKHz = 1000.0,
        DecimationFactor = 16,
        DemodulationMode = DemodulationMode.AmOok,
        UseManualTrigger = true,
        ManualTriggerDb = 45.5,
        HysteresisDb = 4.0,
        MinPulseWidthUs = 120.0,
    };

    /// <summary>Opens a saved capture the way the scope does: centre and rate from the sidecar, then its tuning.</summary>
    private static DsoFrameResult Reopen(string path, out CaptureMetadata meta, DsoSettings? leftover = null)
    {
        meta = CaptureManager.TryLoadMetadata(path)!;
        var s = leftover ?? new DsoSettings();
        s.CenterFrequencyMHz = meta.CenterFrequencyMHz;
        s.SampleRateMHz = meta.SampleRateMHz;
        CaptureFileLoader.ApplyFileTuning(s, meta, meta.SampleRateMHz);
        return new DsoFrameProcessor().ProcessFrame(File.ReadAllBytes(path), s, "reopened");
    }

    private static void AssertSameView(DsoFrameResult seen, DsoFrameResult reopened, double toleranceUs)
    {
        Assert.Equal(seen.Analysis.DecodedPackets.Select(p => p.Hex), reopened.Analysis.DecodedPackets.Select(p => p.Hex));
        Assert.Equal(seen.Slicer.Pulses.Length, reopened.Slicer.Pulses.Length);
        for (int i = 0; i < seen.Slicer.Pulses.Length; i++)
        {
            Assert.Equal(seen.Slicer.Pulses[i].IsHigh, reopened.Slicer.Pulses[i].IsHigh);
            Assert.InRange(reopened.Slicer.Pulses[i].DurationUs - seen.Slicer.Pulses[i].DurationUs, -toleranceUs, toleranceUs);
        }
        Assert.InRange(reopened.Slicer.PeakPowerDb - seen.Slicer.PeakPowerDb, -0.2, 0.2);
        // A channel saved as 8-bit loses resolution in the quietest noise samples (some round to 0), which the slicer's
        // dB statistics feel: the noise floor reading moves by up to a couple of dB, never the pulses or the peak.
        Assert.InRange(reopened.Slicer.NoiseFloorDb - seen.Slicer.NoiseFloorDb, -2.5, 2.5);
    }

    [Fact]
    public void FilteredSnapshot_IsTheChannelAtTheTunedFrequency_AndReopensLookingTheSame()
    {
        byte[] raw = OffsetBurst();
        var view = FilteredView();
        var seen = new DsoFrameProcessor().ProcessFrame(raw, view, "seen");
        Assert.NotEmpty(seen.Analysis.DecodedPackets);

        var saved = CaptureSnapshot.Save(raw, view, null, null, "snap", directory: _dir)!;

        Assert.True(saved.IsChannelized);
        Assert.Equal(316.0, saved.TunedFrequencyMHz);
        Assert.Equal(0.5, saved.SampleRateMHz);
        Assert.Equal(raw.Length / 2 / 16, saved.SampleCount); // 16x smaller

        var reopened = Reopen(saved.FilePath, out var meta);
        Assert.Equal(316.0, meta.CenterFrequencyMHz);
        Assert.Equal(316.0, meta.TunedFrequencyMHz);
        Assert.Equal(0.5, meta.SampleRateMHz);
        Assert.NotNull(meta.Tuning);
        Assert.Equal(0.0, meta.Tuning!.FrequencyOffsetKHz); // already shifted: applying the offset again would land on 317 MHz
        Assert.Equal(1, meta.Tuning.DecimationFactor);
        Assert.False(meta.Tuning.RemoveDcOffset);
        Assert.Equal(200.0, meta.Tuning.ChannelBandwidthKHz); // shows the filter it was saved with...
        Assert.Equal(200.0, meta.Tuning.PrefilteredBandwidthKHz); // ...already applied, so not applied twice
        Assert.True(meta.Tuning.UseManualTrigger);
        Assert.Equal(45.5, meta.Tuning.ManualTriggerDb);
        Assert.Equal(DemodulationMode.AmOok, meta.Tuning.DemodulationMode);
        Assert.Equal(1000.0, meta.Source!.SourceFrequencyOffsetKHz);
        Assert.Equal(200.0, meta.Source.SourceChannelBandwidthKHz);

        Assert.Equal(seen.Slicer.EffectiveSampleRateHz, reopened.Slicer.EffectiveSampleRateHz);
        AssertSameView(seen, reopened, toleranceUs: 4.0); // at most one 2 µs sample (500 kSPS) at each edge
    }

    [Fact]
    public void FilteredSnapshot_OfTheVisibleWindow_KeepsOnlyThatWindow()
    {
        byte[] raw = OffsetBurst();
        var view = FilteredView();
        double totalMs = raw.Length / 2 / 8000.0;

        var saved = CaptureSnapshot.Save(raw, view, 2.0, totalMs - 2.0, null, directory: _dir)!;

        Assert.StartsWith("snapshot_316.000MHz_", Path.GetFileName(saved.FilePath));
        Assert.InRange(saved.DurationMs, totalMs - 4.0 - 0.01, totalMs - 4.0 + 0.01);
        Assert.NotEmpty(Reopen(saved.FilePath, out _).Analysis.DecodedPackets);
    }

    [Fact]
    public void FilteredSnapshot_OfAnOnCarrierBurst_IsNotEatenByDcRemoval()
    {
        // Tuned dead on the carrier, a window that is mostly burst: the saved channel sits at 0 Hz, where removing the
        // median I/Q on reopening would subtract the carrier itself
        byte[] raw = CaptureManager.SynthesizeRawIqBurst(Timings.GenerateCameTimings(0xFFF).ToArray(), 8.0, 1000.0, 90, 20.0, 1);
        var view = FilteredView();
        var seen = new DsoFrameProcessor().ProcessFrame(raw, view, "seen");

        var saved = CaptureSnapshot.Save(raw, view, null, null, "oncarrier", directory: _dir)!;
        var reopened = Reopen(saved.FilePath, out _);

        Assert.InRange(reopened.Slicer.PeakPowerDb - seen.Slicer.PeakPowerDb, -0.2, 0.2);
        Assert.Equal(seen.Slicer.Pulses.Length, reopened.Slicer.Pulses.Length);
    }

    [Fact]
    public void WidebandSnapshot_KeepsEveryRawSample_AndTheOffsetInTheSidecar()
    {
        byte[] raw = OffsetBurst();
        var view = FilteredView();
        view.EnableNarrowbandFirFilter = false; // the envelope is the wideband power of every sample
        var seen = new DsoFrameProcessor().ProcessFrame(raw, view, "seen");

        var saved = CaptureSnapshot.Save(raw, view, null, null, "wide", directory: _dir)!;

        Assert.False(saved.IsChannelized);
        Assert.Equal(316.0, saved.TunedFrequencyMHz);
        Assert.Equal(raw.Length / 2, saved.SampleCount);

        var reopened = Reopen(saved.FilePath, out var meta);
        Assert.Equal(315.0, meta.CenterFrequencyMHz);
        Assert.Equal(316.0, meta.TunedFrequencyMHz);
        Assert.Equal(1000.0, meta.Tuning!.FrequencyOffsetKHz);
        Assert.False(meta.Tuning.EnableNarrowbandFirFilter);
        Assert.Equal(16, meta.Tuning.DecimationFactor);

        // DC removal was baked in exactly, so the reopened view is the same samples, not just close
        Assert.Equal(seen.Analysis.DecodedPackets.Select(p => p.Hex), reopened.Analysis.DecodedPackets.Select(p => p.Hex));
        Assert.Equal(seen.Slicer.Pulses.Select(p => p.DurationUs), reopened.Slicer.Pulses.Select(p => p.DurationUs));
        Assert.Equal(seen.Slicer.PeakPowerDb, reopened.Slicer.PeakPowerDb, 3);
    }

    [Fact]
    public void RawWindowSave_IsUntouched_ButOpensWithTheTuningItWasViewedWith()
    {
        byte[] raw = OffsetBurst();
        var view = FilteredView();

        string path = CaptureExportHelper.SaveRawCs8Capture(raw, 315.0, 8.0, "rawwin", directory: _dir, viewSettings: view);

        Assert.Equal(raw, File.ReadAllBytes(path));
        // Opened after looking at something else entirely: the file's own settings win
        var reopened = Reopen(path, out var meta, leftover: new DsoSettings { FrequencyOffsetKHz = -250, ChannelBandwidthKHz = 50 });
        Assert.Equal(316.0, meta.TunedFrequencyMHz);
        AssertSameView(new DsoFrameProcessor().ProcessFrame(raw, view, "seen"), reopened, toleranceUs: 0.01);
    }

    [Fact]
    public void CaptureWithoutTuning_OpensWithDefaults_NotThePreviousCapturesSettings()
    {
        string path = CaptureManager.SaveRawIqCapture(OffsetBurst(), 315.0, 8.0, "plain", directory: _dir);
        var leftover = FilteredView();
        leftover.RemoveDcOffset = false;

        CaptureFileLoader.ApplyFileTuning(leftover, CaptureManager.TryLoadMetadata(path), 8.0);

        Assert.Equal(0.0, leftover.FrequencyOffsetKHz);
        Assert.False(leftover.EnableNarrowbandFirFilter);
        Assert.Equal(500.0, leftover.ChannelBandwidthKHz);
        Assert.Equal(16, leftover.DecimationFactor);
        Assert.Equal(DemodulationMode.Auto, leftover.DemodulationMode);
        Assert.False(leftover.UseManualTrigger);
        Assert.Equal(3.0, leftover.HysteresisDb);
        Assert.Equal(80.0, leftover.MinPulseWidthUs);
        Assert.True(leftover.RemoveDcOffset);
        Assert.Null(leftover.PrefilteredBandwidthKHz);
    }

    [Fact]
    public void ReopenedSnapshot_PassesThroughAtItsBandwidth_AndFiltersFurtherWhenNarrowed()
    {
        var saved = CaptureSnapshot.Save(OffsetBurst(), FilteredView(), null, null, "narrow", directory: _dir)!;
        byte[] bytes = File.ReadAllBytes(saved.FilePath);
        var meta = CaptureManager.TryLoadMetadata(saved.FilePath)!;
        var s = new DsoSettings { CenterFrequencyMHz = meta.CenterFrequencyMHz, SampleRateMHz = meta.SampleRateMHz };
        CaptureFileLoader.ApplyFileTuning(s, meta, meta.SampleRateMHz);

        // At the saved 200 kHz: the samples come through exactly as stored
        Assert.True(s.ChannelAlreadyFiltered);
        var atSaved = new DsoFrameProcessor().ProcessFrame(bytes, s, "200", captureDecimatedIq: true);
        Assert.Equal(bytes, atSaved.DecimatedIqBytes);

        // Narrowed to 50 kHz: a real filter on top, so the samples change
        s.ChannelBandwidthKHz = 50.0;
        Assert.False(s.ChannelAlreadyFiltered);
        var narrowed = new DsoFrameProcessor().ProcessFrame(bytes, s, "50", captureDecimatedIq: true);
        Assert.NotEqual(bytes, narrowed.DecimatedIqBytes);

        // An offset is a new shift too, so it filters
        s.ChannelBandwidthKHz = 200.0;
        s.FrequencyOffsetKHz = 20.0;
        Assert.False(s.ChannelAlreadyFiltered);
    }

    [Fact]
    public void SnapshotOfASnapshot_KeepsTheOriginalFilterWidth()
    {
        var first = CaptureSnapshot.Save(OffsetBurst(), FilteredView(), null, null, "first", directory: _dir)!;
        var meta = CaptureManager.TryLoadMetadata(first.FilePath)!;
        var s = new DsoSettings { CenterFrequencyMHz = meta.CenterFrequencyMHz, SampleRateMHz = meta.SampleRateMHz };
        CaptureFileLoader.ApplyFileTuning(s, meta, meta.SampleRateMHz);

        var second = CaptureSnapshot.Save(File.ReadAllBytes(first.FilePath), s, null, null, "second", directory: _dir)!;

        var tuning = CaptureManager.TryLoadMetadata(second.FilePath)!.Tuning!;
        Assert.Equal(200.0, tuning.ChannelBandwidthKHz);
        Assert.Equal(200.0, tuning.PrefilteredBandwidthKHz);
        Assert.Equal(File.ReadAllBytes(first.FilePath), File.ReadAllBytes(second.FilePath)); // passed through, not refiltered
    }

    [Fact]
    public void CropAndCut_KeepTheTuning()
    {
        var saved = CaptureSnapshot.Save(OffsetBurst(), FilteredView(), null, null, "tocrop", directory: _dir)!;

        string cropped = CaptureManager.CropRawIqCapture(saved.FilePath, 1.0, 20.0, "cropped", _dir);
        string cut = CaptureManager.DeleteRawIqCaptureSection(saved.FilePath, 1.0, 5.0, "cut", _dir);

        foreach (var p in new[] { cropped, cut })
        {
            var meta = CaptureManager.TryLoadMetadata(p)!;
            Assert.Equal(316.0, meta.CenterFrequencyMHz);
            Assert.False(meta.Tuning!.RemoveDcOffset);
            Assert.Equal(45.5, meta.Tuning.ManualTriggerDb);
        }
    }

    [Theory]
    [InlineData("garage_315.5", "garage_315.5.cs8")]
    [InlineData("garage_315.5.cs8", "garage_315.5.cs8")]
    [InlineData("plain", "plain.cs8")]
    public void CustomNamesKeepTheirDots(string name, string expectedFile)
    {
        string path = CaptureManager.SaveRawIqCapture(new byte[256], 315.0, 8.0, name, directory: _dir);
        Assert.Equal(expectedFile, Path.GetFileName(path));
    }

    [Fact]
    public void FilteredChannelRecordingTuning_DescribesAChannelAlreadyAtZeroHz()
    {
        var tuning = CaptureSnapshot.ChannelizedTuning(FilteredView(), 0.5);

        Assert.Equal(0.0, tuning.FrequencyOffsetKHz);
        Assert.Equal(1, tuning.DecimationFactor);
        Assert.Equal(200.0, tuning.ChannelBandwidthKHz);
        Assert.Equal(200.0, tuning.PrefilteredBandwidthKHz);
        Assert.False(tuning.RemoveDcOffset);

        // A bandwidth wider than the channel rate was cut to the rate by decimation
        var wide = FilteredView();
        wide.ChannelBandwidthKHz = 1500.0;
        Assert.Equal(500.0, CaptureSnapshot.ChannelizedTuning(wide, 0.5).PrefilteredBandwidthKHz);
    }
}
