using System;
using System.IO;
using System.Linq;
using RadioSignal.Capture;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>File-level operations behind the Capture Vault page: sidecars, backups and remote references.</summary>
public class CaptureVaultTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _remoteDir;

    public CaptureVaultTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "RadioSignal_Tests_" + Guid.NewGuid().ToString("N"));
        _remoteDir = Path.Combine(_testDir, "Remotes");
        Directory.CreateDirectory(_testDir);
        Directory.CreateDirectory(_remoteDir);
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

    private string CreateSub(string name, double frequencyMHz, bool withSidecar = false) =>
        CaptureManager.ExportFlipperSubFileFromAlternating(
            new[] { 500, 1000, 500, 1000 },
            frequencyMHz,
            repeats: 1,
            customName: name,
            directory: _testDir,
            generatorOptions: withSidecar ? new TcGeneratorMetadata { FrequencyMHz = frequencyMHz } : null);

    private static double FrequencyOf(string path) => CaptureManager.ImportFlipperSubFile(path).FrequencyMHz;

    [Fact]
    public void GetSidecars_FindsBothSidecarForms()
    {
        string sub = CreateSub("remote", 433.92, withSidecar: true);
        File.WriteAllText(Path.ChangeExtension(sub, ".json"), "{}");

        var sidecars = CaptureManager.GetSidecars(sub);

        Assert.Equal(2, sidecars.Count);
        Assert.Equal(sub + ".json", sidecars[0].FilePath);
        Assert.Equal("Metadata", sidecars[0].Kind);
        Assert.Equal("Legacy metadata", sidecars[1].Kind);
    }

    [Fact]
    public void GetSidecars_NoneWhenCaptureHasNoMetadata()
    {
        string sub = CreateSub("plain", 433.92);
        Assert.Empty(CaptureManager.GetSidecars(sub));
    }

    [Fact]
    public void GetBackupInfo_ReportsBothBackupsAfterOverwrite()
    {
        string sub = CreateSub("remote", 433.92);
        Assert.False(CaptureManager.GetBackupInfo(sub).HasAny);

        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.95);
        var info = CaptureManager.GetBackupInfo(sub);

        Assert.True(info.Original.Exists);
        Assert.True(info.Previous.Exists);
        Assert.Contains("433.92 MHz", info.Original.Summary);
        Assert.True(info.Original.SizeBytes > 0);
    }

    [Fact]
    public void TryRestorePrevious_SwapsAndCanBeUndone()
    {
        string sub = CreateSub("remote", 433.92);
        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.95);

        Assert.True(CaptureManager.TryRestorePrevious(sub, out _));
        Assert.Equal(433.92, FrequencyOf(sub));

        Assert.True(CaptureManager.TryRestorePrevious(sub, out _));
        Assert.Equal(433.95, FrequencyOf(sub));
    }

    [Fact]
    public void RestoreOriginal_ThenRestorePrevious_UndoesTheRestore()
    {
        string sub = CreateSub("remote", 433.92);
        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.95);
        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 434.00);

        Assert.True(CaptureManager.TryRestoreOriginal(sub, out _));
        Assert.Equal(433.92, FrequencyOf(sub));

        Assert.True(CaptureManager.TryRestorePrevious(sub, out _));
        Assert.Equal(434.00, FrequencyOf(sub));
    }

    [Fact]
    public void DeleteBackup_RemovesOnlyTheChosenBackup()
    {
        string sub = CreateSub("remote", 433.92, withSidecar: true);
        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.95);
        var (original, previous) = CaptureManager.GetBackupPaths(sub);
        Assert.True(File.Exists(previous + ".json"));

        Assert.True(CaptureManager.DeleteBackup(sub, CaptureBackupKind.Previous));

        Assert.False(File.Exists(previous));
        Assert.False(File.Exists(previous + ".json"));
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(sub));
    }

    [Fact]
    public void GetAllCaptureFiles_ListsCaptureSidecarsAndBackups()
    {
        string sub = CreateSub("remote", 433.92, withSidecar: true);
        CaptureManager.OverwriteFlipperSubFromAlternating(sub, new[] { 400, 800 }, 433.95);
        var (original, previous) = CaptureManager.GetBackupPaths(sub);

        var files = CaptureManager.GetAllCaptureFiles(sub);

        Assert.Contains(sub, files);
        Assert.Contains(original, files);
        Assert.Contains(original + ".json", files);
        Assert.Contains(previous, files);
        Assert.Contains(previous + ".json", files);
    }

    [Fact]
    public void TryRenameCapture_RefusesWhenTargetSidecarExists()
    {
        string sub = CreateSub("remote", 433.92, withSidecar: true);
        string strayTargetSidecar = Path.Combine(_testDir, "renamed.sub.json");
        File.WriteAllText(strayTargetSidecar, "{}");

        bool ok = CaptureManager.TryRenameCapture(sub, "renamed", out _, out string error);

        Assert.False(ok);
        Assert.Contains("renamed.sub.json", error);
        Assert.True(File.Exists(sub));
        Assert.True(File.Exists(sub + ".json"));
    }

    private string SaveRemote(string name, params string[] sourceFiles)
    {
        var remote = new VirtualRemote { Name = name };
        var button = new VirtualRemoteButton();
        foreach (var src in sourceFiles)
            button.Actions.Add(new RemoteActionBlock { SourceFilePath = src });
        remote.Buttons.Add(button);
        var grouped = new VirtualRemoteButton();
        grouped.Actions.Add(new RemoteActionBlock { SourceFilePath = sourceFiles[0] });
        remote.Groups.Add(new VirtualRemoteGroup { Buttons = { grouped } });
        return RemoteFileManager.SaveRemote(remote, directory: _remoteDir);
    }

    [Fact]
    public void FindRemotesReferencing_MatchesBareNamesAndPaths()
    {
        string sub = CreateSub("gate", 433.92);
        SaveRemote("Garage", "gate.sub", sub);
        SaveRemote("Other", "fan.sub");

        var refs = CaptureReferenceService.FindRemotesReferencing(sub, _remoteDir);

        var garage = Assert.Single(refs);
        Assert.Equal("Garage", garage.RemoteName);
        Assert.Equal(3, garage.ActionCount);
        Assert.Equal(2, garage.ButtonCount);
    }

    [Fact]
    public void UpdateReferencesOnRename_RewritesReferencesKeepingTheirForm()
    {
        string sub = CreateSub("gate", 433.92);
        string remotePath = SaveRemote("Garage", "gate.sub", sub, "fan.sub");
        Assert.True(CaptureManager.TryRenameCapture(sub, "gate_main", out string newPath, out _));

        int updated = CaptureReferenceService.UpdateReferencesOnRename(sub, newPath, _remoteDir);

        Assert.Equal(1, updated);
        var remote = RemoteFileManager.LoadRemote(remotePath)!;
        var sources = remote.Buttons[0].Actions.Select(a => a.SourceFilePath).ToList();
        Assert.Equal("gate_main.sub", sources[0]);
        Assert.Equal(newPath, sources[1]);
        Assert.Equal("fan.sub", sources[2]);
        Assert.Equal("gate_main.sub", remote.Groups[0].Buttons[0].Actions[0].SourceFilePath);
    }
}
