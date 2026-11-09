using System;
using System.IO;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Oscilloscope saves never overwrite an existing capture: a taken name gets _v2, _v3...</summary>
public class OscilloscopeSaveVersioningTests : IDisposable
{
    private readonly string _testDir;

    public OscilloscopeSaveVersioningTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "RadioSignal_SaveVersionTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }
        catch { }
    }

    private string SaveCs8(string name, byte fill)
    {
        var bytes = new byte[2000];
        Array.Fill(bytes, fill);
        return CaptureExportHelper.SaveRawCs8Capture(bytes, 433.92, 2.0, name, directory: _testDir);
    }

    [Fact]
    public void SaveRawCs8Capture_ExistingName_SavesNextVersionAndKeepsOriginal()
    {
        string first = SaveCs8("garage", 1);
        string second = SaveCs8("garage", 2);
        string third = SaveCs8("garage.cs8", 3);

        Assert.Equal("garage.cs8", Path.GetFileName(first));
        Assert.Equal("garage_v2.cs8", Path.GetFileName(second));
        Assert.Equal("garage_v3.cs8", Path.GetFileName(third));
        Assert.Equal(1, File.ReadAllBytes(first)[0]);
        Assert.Equal(2, File.ReadAllBytes(second)[0]);
        Assert.True(File.Exists(second + ".json"));
    }

    [Fact]
    public void SaveRawCs8Capture_NameOfExistingVersion_SavesNextFreeVersion()
    {
        SaveCs8("garage", 1);
        SaveCs8("garage", 2);

        string saved = SaveCs8("garage_v2", 3);

        Assert.Equal("garage_v3.cs8", Path.GetFileName(saved));
    }

    [Fact]
    public void ExportCurrentFlipperSub_ExistingName_SavesNextVersion()
    {
        var frame = new DsoFrameResult
        {
            Slicer = new SlicerResult
            {
                ActiveDemodulation = DemodulationMode.AmOok,
                Pulses = new[]
                {
                    new PulseSymbol(IsHigh: true, DurationUs: 500.0, StartTimeMs: 0.0, EndTimeMs: 0.5, SampleCount: 50),
                    new PulseSymbol(IsHigh: false, DurationUs: 1000.0, StartTimeMs: 0.5, EndTimeMs: 1.5, SampleCount: 100),
                }
            }
        };

        var first = CaptureExportHelper.ExportCurrentFlipperSubDetailed(frame, 433.92, "fan", directory: _testDir);
        var second = CaptureExportHelper.ExportCurrentFlipperSubDetailed(frame, 433.92, "fan", directory: _testDir);

        Assert.Equal("fan.sub", Path.GetFileName(first.SubPath));
        Assert.Equal("fan_v2.sub", Path.GetFileName(second.SubPath));
        Assert.True(File.Exists(first.SubPath));
    }

    [Fact]
    public void Snapshot_ExistingName_SavesNextVersionAndKeepsOriginal()
    {
        var raw = new byte[4000];
        Array.Fill(raw, (byte)3);
        var view = new DsoSettings { CenterFrequencyMHz = 433.92, SampleRateMHz = 2.0 };

        string first = SaveCs8("garage", 1);
        var snap = RadioSignal.Capture.CaptureSnapshot.Save(raw, view, null, null, "garage", directory: _testDir)!;

        Assert.Equal("garage_v2.cs8", Path.GetFileName(snap.FilePath));
        Assert.Equal(1, File.ReadAllBytes(first)[0]);
    }

    [Fact]
    public void UniqueCaptureName_DifferentExtensionDoesNotCollide()
    {
        SaveCs8("remote", 1);

        Assert.Equal("remote", CaptureExportHelper.UniqueCaptureName("remote", ".sub", _testDir));
        Assert.Equal("remote_v2", CaptureExportHelper.UniqueCaptureName("remote", ".cs8", _testDir));
        Assert.Equal(string.Empty, CaptureExportHelper.UniqueCaptureName("  ", ".cs8", _testDir));
    }
}
