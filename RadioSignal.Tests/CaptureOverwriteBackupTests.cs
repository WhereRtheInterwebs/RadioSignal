using System;
using System.IO;
using RadioSignal.Capture;
using Xunit;

namespace RadioSignal.Tests;

public class CaptureOverwriteBackupTests : IDisposable
{
    private readonly string _testDir;

    public CaptureOverwriteBackupTests()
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

    private string CreateSub(string name, double frequencyMHz, int[] timings, TcGeneratorMetadata? generatorOptions = null) =>
        CaptureManager.ExportFlipperSubFileFromAlternating(
            timings,
            frequencyMHz,
            repeats: 1,
            customName: name,
            directory: _testDir,
            generatorOptions: generatorOptions);

    private static void Overwrite(string path, double frequencyMHz, int[] timings, int repeats = 1) =>
        CaptureManager.OverwriteFlipperSubFromAlternating(path, timings, frequencyMHz, repeats);

    private static double FrequencyOf(string path) => CaptureManager.ImportFlipperSubFile(path).FrequencyMHz;

    [Fact]
    public void Overwrite_FirstTime_CreatesOriginalAndPrevious()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000, 500, 1000 });

        Overwrite(sub, 433.95, new[] { 400, 800 });

        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.Equal(Path.Combine(_testDir, CaptureManager.BackupDirectoryName, "remote.original.sub"), original);
        Assert.Equal(Path.Combine(_testDir, CaptureManager.BackupDirectoryName, "remote.prev.sub"), previous);
        Assert.Equal(433.92, FrequencyOf(original));
        Assert.Equal(433.92, FrequencyOf(previous));
        Assert.Equal(433.95, FrequencyOf(sub));
    }

    [Fact]
    public void Overwrite_SecondTime_ReplacesPreviousButKeepsOriginal()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });

        Overwrite(sub, 433.95, new[] { 500, 1000 });
        Overwrite(sub, 434.00, new[] { 500, 1000 });

        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.Equal(433.92, FrequencyOf(original));
        Assert.Equal(433.95, FrequencyOf(previous));
        Assert.Equal(434.00, FrequencyOf(sub));
    }

    [Fact]
    public void Overwrite_BakesInRepeatCount()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000, 500, 1000, 500, 1000 });

        Overwrite(sub, 433.92, new[] { 500, 1000 }, repeats: 4);

        Assert.Equal(8, CaptureManager.ImportFlipperSubFile(sub).AlternatingTimingsUs.Length);
    }

    [Fact]
    public void Overwrite_DropsStaleSidecarAndKeepsItInBackups()
    {
        var generator = new TcGeneratorMetadata { PresetId = "Princeton", CodeInput = "0xCC24C1" };
        string sub = CreateSub("generated", 433.92, new[] { 350, 1050 }, generator);
        Assert.True(File.Exists(sub + ".json"));

        Overwrite(sub, 433.92, new[] { 400, 900 });

        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.False(File.Exists(sub + ".json"));
        Assert.True(File.Exists(original + ".json"));
        Assert.True(File.Exists(previous + ".json"));
    }

    [Fact]
    public void Overwrite_RejectsNonSubFiles()
    {
        string cs8 = Path.Combine(_testDir, "raw.cs8");
        File.WriteAllBytes(cs8, new byte[100]);

        Assert.Throws<ArgumentException>(() => Overwrite(cs8, 433.92, new[] { 500, 1000 }));
    }

    [Fact]
    public void Undo_SwapsWithPrevious_AndSecondUndoRedoes()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });
        Overwrite(sub, 433.95, new[] { 500, 1000 });

        Assert.True(CaptureManager.TryUndoLastOverwrite(sub, out _));
        Assert.Equal(433.92, FrequencyOf(sub));
        Assert.Equal(433.95, FrequencyOf(CaptureManager.GetBackupPaths(sub).PreviousPath));

        Assert.True(CaptureManager.TryUndoLastOverwrite(sub, out _));
        Assert.Equal(433.95, FrequencyOf(sub));

        Assert.False(File.Exists(Path.Combine(_testDir, CaptureManager.BackupDirectoryName, "remote.swap.sub")));
    }

    [Fact]
    public void Undo_RestoresSidecarAlongWithFile()
    {
        var generator = new TcGeneratorMetadata { PresetId = "Princeton", CodeInput = "0xCC24C1" };
        string sub = CreateSub("generated", 433.92, new[] { 350, 1050 }, generator);
        Overwrite(sub, 433.92, new[] { 400, 900 });

        Assert.True(CaptureManager.TryUndoLastOverwrite(sub, out _));

        Assert.True(File.Exists(sub + ".json"));
        Assert.False(File.Exists(CaptureManager.GetBackupPaths(sub).PreviousPath + ".json"));
    }

    [Fact]
    public void Undo_WithoutBackup_Fails()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });

        Assert.False(CaptureManager.TryUndoLastOverwrite(sub, out string error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void RestoreOriginal_KeepsOriginalAndMovesReplacedVersionToPrevious()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });
        Overwrite(sub, 433.95, new[] { 500, 1000 });
        Overwrite(sub, 434.00, new[] { 500, 1000 });

        Assert.True(CaptureManager.TryRestoreOriginal(sub, out _));

        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.Equal(433.92, FrequencyOf(sub));
        Assert.Equal(433.92, FrequencyOf(original));
        Assert.Equal(434.00, FrequencyOf(previous));

        // The restore itself can be undone
        Assert.True(CaptureManager.TryUndoLastOverwrite(sub, out _));
        Assert.Equal(434.00, FrequencyOf(sub));
    }

    [Fact]
    public void Rename_MovesBackups()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });
        Overwrite(sub, 433.95, new[] { 500, 1000 });

        Assert.True(CaptureManager.TryRenameCapture(sub, "garage", out string newPath, out _));

        var (oldOriginal, oldPrevious) = CaptureManager.GetBackupPaths(sub);
        var (newOriginal, newPrevious) = CaptureManager.GetBackupPaths(newPath);
        Assert.False(File.Exists(oldOriginal));
        Assert.False(File.Exists(oldPrevious));
        Assert.Equal(433.92, FrequencyOf(newOriginal));
        Assert.Equal(433.92, FrequencyOf(newPrevious));
    }

    [Fact]
    public void Rename_WithoutBackups_StillSucceeds()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });

        Assert.True(CaptureManager.TryRenameCapture(sub, "garage", out string newPath, out _));
        Assert.True(File.Exists(newPath));
    }

    [Fact]
    public void Delete_RemovesBackups()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });
        Overwrite(sub, 433.95, new[] { 500, 1000 });

        Assert.True(CaptureManager.DeleteCapture(sub));

        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.False(File.Exists(sub));
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(previous));
    }

    [Fact]
    public void BackupFolder_IsHiddenFromCaptureListing()
    {
        string sub = CreateSub("remote", 433.92, new[] { 500, 1000 });
        Overwrite(sub, 433.95, new[] { 500, 1000 });

        var listed = CaptureManager.ListSavedCapturesDetailed(_testDir);

        Assert.Single(listed);
    }

    [Fact]
    public void SaveAsNaming_PicksNextVersionWhenNameIsTaken()
    {
        CreateSub("Princeton_CC24C1", 433.92, new[] { 500, 1000 });

        string next = CaptureManager.GetNextVersionedFilePath(string.Empty, "Princeton_CC24C1.sub", _testDir);

        Assert.EndsWith("Princeton_CC24C1_v2.sub", next);
    }

    [Fact]
    public void Overwrite_WithGeneratorOptions_WritesFreshSidecar()
    {
        string sub = CreateSub("recipe", 433.92, new[] { 500, 1000 },
            new TcGeneratorMetadata { PresetId = "Custom", CodeInput = "0x1" });

        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.92, repeats: 3,
            generatorOptions: new TcGeneratorMetadata { PresetId = "Acurite606", CodeInput = "0x3E80771D", Repeats = 3 });

        var opts = CaptureManager.TryLoadMetadata(sub)?.GeneratorOptions;
        Assert.NotNull(opts);
        Assert.Equal("Acurite606", opts!.PresetId);
        Assert.Equal(3, opts.Repeats);

        // Undo brings back the Signal Generator's own recipe
        Assert.True(CaptureManager.TryUndoLastOverwrite(sub, out _));
        Assert.Equal("Custom", CaptureManager.TryLoadMetadata(sub)?.GeneratorOptions?.PresetId);
    }

    [Fact]
    public void GeneratorMetadata_WithoutRepeats_DescribesOneFrame()
    {
        var opts = System.Text.Json.JsonSerializer.Deserialize<TcGeneratorMetadata>("{\"PresetId\":\"Princeton\"}");
        Assert.Equal(1, opts!.Repeats);
    }
}
