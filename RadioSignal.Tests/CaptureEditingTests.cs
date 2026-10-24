using System;
using System.IO;
using System.Text.Json;
using RadioSignal.Capture;
using Xunit;

namespace RadioSignal.Tests;

public class CaptureEditingTests : IDisposable
{
    private readonly string _testDir;

    public CaptureEditingTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "RadioSignal_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void GetNextVersionedFilePath_NoCustomName_AppendsV2ThenIncrements()
    {
        string source = Path.Combine(_testDir, "test_capture.cs8");
        File.WriteAllBytes(source, new byte[100]);

        string v2 = CaptureManager.GetNextVersionedFilePath(source, customName: null, targetDirectory: _testDir);
        Assert.EndsWith("test_capture_v2.cs8", v2);

        // Now simulate test_capture_v2.cs8 existing
        File.WriteAllBytes(v2, new byte[100]);
        string v3 = CaptureManager.GetNextVersionedFilePath(source, customName: null, targetDirectory: _testDir);
        Assert.EndsWith("test_capture_v3.cs8", v3);

        // And if source is test_capture_v2.cs8, it should produce v3
        string v3FromV2 = CaptureManager.GetNextVersionedFilePath(v2, customName: null, targetDirectory: _testDir);
        Assert.EndsWith("test_capture_v3.cs8", v3FromV2);
    }

    [Fact]
    public void GetNextVersionedFilePath_CustomName_UsesNameOrAppendsV2OnCollision()
    {
        string source = Path.Combine(_testDir, "source.cs8");
        File.WriteAllBytes(source, new byte[100]);

        string custom = CaptureManager.GetNextVersionedFilePath(source, customName: "my_trimmed_burst", targetDirectory: _testDir);
        Assert.EndsWith("my_trimmed_burst.cs8", custom);

        // Simulate collision
        File.WriteAllBytes(custom, new byte[100]);
        string customV2 = CaptureManager.GetNextVersionedFilePath(source, customName: "my_trimmed_burst", targetDirectory: _testDir);
        Assert.EndsWith("my_trimmed_burst_v2.cs8", customV2);
    }

    [Fact]
    public void CropRawIqCapture_ExtractsExactTimeRangeAndPreservesEvenByteCount()
    {
        // 1 ms at 1 MSPS = 1,000 samples = 2,000 bytes
        // Create 10 ms capture = 20,000 bytes
        string source = Path.Combine(_testDir, "ten_ms.cs8");
        byte[] data = new byte[20_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 128);
        }
        File.WriteAllBytes(source, data);

        // Metadata: 1.0 MSPS, 315.0 MHz
        var meta = new CaptureMetadata
        {
            FileName = "ten_ms.cs8",
            CenterFrequencyMHz = 315.0,
            SampleRateMHz = 1.0,
            SampleCount = 10_000
        };
        File.WriteAllText(source + ".json", JsonSerializer.Serialize(meta));

        // Crop [2.0 ms .. 5.0 ms] = 3.0 ms = 3,000 samples = 6,000 bytes
        string croppedPath = CaptureManager.CropRawIqCapture(source, startTimeMs: 2.0, endTimeMs: 5.0, directory: _testDir);
        Assert.True(File.Exists(croppedPath));
        Assert.True(File.Exists(croppedPath + ".json"));

        byte[] croppedBytes = File.ReadAllBytes(croppedPath);
        Assert.Equal(6_000, croppedBytes.Length);
        Assert.True(croppedBytes.Length % 2 == 0, "Must be even byte count for I/Q pairs");

        // Verify content matches offset 2.0 ms = 4,000 bytes in original
        for (int i = 0; i < croppedBytes.Length; i++)
        {
            Assert.Equal(data[4000 + i], croppedBytes[i]);
        }

        var croppedMeta = CaptureManager.TryLoadMetadata(croppedPath);
        Assert.NotNull(croppedMeta);
        Assert.Equal(3_000, croppedMeta.SampleCount);
        Assert.Equal(1.0, croppedMeta.SampleRateMHz);
        Assert.Equal(315.0, croppedMeta.CenterFrequencyMHz);
    }

    [Fact]
    public void DeleteRawIqCaptureSection_RemovesMiddleRangeAndStitchesRemainder()
    {
        // 10 ms capture at 1 MSPS = 20,000 bytes
        string source = Path.Combine(_testDir, "delete_test.cs8");
        byte[] data = new byte[20_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 128);
        }
        File.WriteAllBytes(source, data);

        var meta = new CaptureMetadata
        {
            FileName = "delete_test.cs8",
            CenterFrequencyMHz = 433.92,
            SampleRateMHz = 1.0,
            SampleCount = 10_000
        };
        File.WriteAllText(source + ".json", JsonSerializer.Serialize(meta));

        // Delete [2.0 ms .. 6.0 ms] = remove 4 ms (8,000 bytes). Remainder should be 6 ms = 12,000 bytes (4,000 before + 8,000 after)
        string resultPath = CaptureManager.DeleteRawIqCaptureSection(source, deleteStartMs: 2.0, deleteEndMs: 6.0, directory: _testDir);
        Assert.True(File.Exists(resultPath));

        byte[] resultBytes = File.ReadAllBytes(resultPath);
        Assert.Equal(12_000, resultBytes.Length);

        // Verify first part (0..4000)
        for (int i = 0; i < 4000; i++)
        {
            Assert.Equal(data[i], resultBytes[i]);
        }
        // Verify second part (4000..12000 in result corresponds to 12000..20000 in original)
        for (int i = 0; i < 8000; i++)
        {
            Assert.Equal(data[12000 + i], resultBytes[4000 + i]);
        }

        var resultMeta = CaptureManager.TryLoadMetadata(resultPath);
        Assert.NotNull(resultMeta);
        Assert.Equal(6_000, resultMeta.SampleCount);
    }

    [Fact]
    public void CropFlipperSub_ExtractsSubPulsesWithinTimeRange()
    {
        // 4 pulses: 500us OFF, 1000us ON, 500us OFF, 1000us ON => total 3000us = 3.0 ms
        int[] timings = new[] { 500, 1000, 500, 1000 };
        string subFile = CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz: 433.92,
            repeats: 1,
            customName: "flipper_test",
            directory: _testDir);

        Assert.True(File.Exists(subFile));

        // Crop [0.5 ms .. 2.0 ms] = [500 us .. 2000 us] (should capture the 1000us ON pulse and 500us OFF pulse)
        string croppedSub = CaptureManager.CropFlipperSub(subFile, startTimeMs: 0.5, endTimeMs: 2.0, directory: _testDir);
        Assert.True(File.Exists(croppedSub));
        Assert.EndsWith("flipper_test_v2.sub", croppedSub);

        var data = CaptureManager.ImportFlipperSubFile(croppedSub);
        Assert.Equal(433.92, data.FrequencyMHz);
        Assert.True(data.AlternatingTimingsUs.Length > 0);
    }

    [Fact]
    public void DeleteFlipperSubSection_RemovesPulsesAndPreservesRemainder()
    {
        int[] timings = new[] { 1000, 1000, 1000, 1000 }; // 4 ms total
        string subFile = CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz: 315.0,
            repeats: 1,
            customName: "flipper_delete",
            directory: _testDir);

        // Delete [1.0 ms .. 3.0 ms]
        string deletedSub = CaptureManager.DeleteFlipperSubSection(subFile, deleteStartMs: 1.0, deleteEndMs: 3.0, directory: _testDir);
        Assert.True(File.Exists(deletedSub));
        Assert.EndsWith("flipper_delete_v2.sub", deletedSub);

        var data = CaptureManager.ImportFlipperSubFile(deletedSub);
        Assert.Equal(315.0, data.FrequencyMHz);
        Assert.True(data.AlternatingTimingsUs.Length > 0);
    }

    [Fact]
    public void ExportFlipperSubFileWithMetadata_SavesSubAndSidecarJson()
    {
        int[] timings = new[] { 350, 1050, 1050, 350 };
        var generatorOptions = new TcGeneratorMetadata
        {
            PresetId = "Princeton",
            FrequencyMHz = 433.92,
            IsFsk = false,
            CodeFormat = "HEX",
            CodeInput = "0xCC24C1",
            BitLength = 24,
            CustomFileName = "princeton_key1"
        };

        string subPath = CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz: 433.92,
            repeats: 1,
            customName: "princeton_key1",
            directory: _testDir,
            generatorOptions: generatorOptions);

        Assert.True(File.Exists(subPath));
        string metaPath = subPath + ".json";
        Assert.True(File.Exists(metaPath));

        var meta = CaptureManager.TryLoadMetadata(subPath);
        Assert.NotNull(meta);
        Assert.Equal(433.92, meta.CenterFrequencyMHz);
        Assert.NotNull(meta.GeneratorOptions);
        Assert.Equal("Princeton", meta.GeneratorOptions.PresetId);
        Assert.Equal("0xCC24C1", meta.GeneratorOptions.CodeInput);
        Assert.Equal(24, meta.GeneratorOptions.BitLength);
        Assert.Equal("princeton_key1", meta.GeneratorOptions.CustomFileName);
        Assert.True(meta.DurationMs > 0);
    }

    [Fact]
    public void RenameFlipperSub_PreservesMetadataAndUpdatesFileName()
    {
        int[] timings = new[] { 500, 500 };
        var generatorOptions = new TcGeneratorMetadata
        {
            PresetId = "Custom",
            FrequencyMHz = 315.0,
            CodeInput = "0x123",
            CustomFileName = "custom_signal"
        };

        string subPath = CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz: 315.0,
            repeats: 1,
            customName: "custom_signal",
            directory: _testDir,
            generatorOptions: generatorOptions);

        Assert.True(File.Exists(subPath));
        Assert.True(File.Exists(subPath + ".json"));

        bool renamed = CaptureManager.TryRenameCapture(subPath, "custom_signal_renamed", out string newPath, out string error);
        Assert.True(renamed, $"Rename failed: {error}");
        Assert.False(File.Exists(subPath));
        Assert.False(File.Exists(subPath + ".json"));
        Assert.True(File.Exists(newPath));
        Assert.True(File.Exists(newPath + ".json"));

        var meta = CaptureManager.TryLoadMetadata(newPath);
        Assert.NotNull(meta);
        Assert.Equal("custom_signal_renamed.sub", meta.FileName);
        Assert.NotNull(meta.GeneratorOptions);
        Assert.Equal("0x123", meta.GeneratorOptions.CodeInput);
        Assert.Equal("custom_signal_renamed", meta.GeneratorOptions.CustomFileName);
    }

    [Fact]
    public void DeleteFlipperSub_CleansUpBothSubAndJsonSidecar()
    {
        int[] timings = new[] { 250, 250 };
        var generatorOptions = new TcGeneratorMetadata
        {
            PresetId = "FSK_Manchester",
            FrequencyMHz = 433.92,
            IsFsk = true,
            CodeInput = "0xA5C30F"
        };

        string subPath = CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz: 433.92,
            repeats: 1,
            customName: "fsk_to_delete",
            directory: _testDir,
            generatorOptions: generatorOptions);

        string metaPath = subPath + ".json";
        Assert.True(File.Exists(subPath));
        Assert.True(File.Exists(metaPath));

        bool deleted = CaptureManager.DeleteCapture(subPath);
        Assert.True(deleted);
        Assert.False(File.Exists(subPath));
        Assert.False(File.Exists(metaPath));
    }
}
