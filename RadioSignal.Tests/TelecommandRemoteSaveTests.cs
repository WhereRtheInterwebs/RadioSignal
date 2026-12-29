using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using RadioSignal.Capture;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class TelecommandRemoteSaveTests : IDisposable
{
    private readonly string _tempRemoteDir;
    private readonly string _tempCaptureDir;
    private readonly TelecommandStudioService _service;

    public TelecommandRemoteSaveTests()
    {
        _tempRemoteDir = Path.Combine(Path.GetTempPath(), "RadioSignal_Tests_Remotes_" + Guid.NewGuid().ToString("N"));
        _tempCaptureDir = Path.Combine(Path.GetTempPath(), "RadioSignal_Tests_Captures_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRemoteDir);
        Directory.CreateDirectory(_tempCaptureDir);

        _service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92, () => null));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRemoteDir)) Directory.Delete(_tempRemoteDir, true); } catch { }
        try { if (Directory.Exists(_tempCaptureDir)) Directory.Delete(_tempCaptureDir, true); } catch { }
    }

    [Fact]
    public void RemoteSerialization_DoesNotEmbedTimingsInJson()
    {
        var remote = new VirtualRemote
        {
            Name = "Test Remote No Timings"
        };

        var btn = new VirtualRemoteButton
        {
            Label = "Test Button",
            ColorAccent = "#38bdf8"
        };

        btn.Actions.Add(new RemoteActionBlock
        {
            Label = "Transmit Burst",
            SourceFilePath = "my_signal.sub",
            TimingsUs = new int[] { 350, 1050, 350, 1050, 1050, 350 },
            FrequencyMHz = 433.92,
            RepeatCount = 5
        });

        remote.Buttons.Add(btn);

        string savedPath = RemoteFileManager.SaveRemote(remote, directory: _tempRemoteDir);
        string json = File.ReadAllText(savedPath);

        // Verify that raw TimingsUs is NOT serialized into the JSON
        Assert.DoesNotContain("TimingsUs", json);
        Assert.DoesNotContain("350, 1050", json);

        // Verify that SourceFilePath is present in the JSON
        Assert.Contains("my_signal.sub", json);

        // Load it back
        var loaded = RemoteFileManager.LoadRemote(savedPath);
        Assert.NotNull(loaded);
        Assert.Equal("Test Remote No Timings", loaded.Name);
        Assert.Single(loaded.Buttons);
        Assert.Equal("my_signal.sub", loaded.Buttons[0].Actions[0].SourceFilePath);
        Assert.Empty(loaded.Buttons[0].Actions[0].TimingsUs);
    }

    [Fact]
    public void RemoteFileManager_GetNextAvailableRemoteName_IncrementsExisting()
    {
        string name1 = RemoteFileManager.GetNextAvailableRemoteName("New Virtual Remote", _tempRemoteDir);
        Assert.Equal("New Virtual Remote", name1);

        // Save a remote with that name in the directory
        var remote1 = new VirtualRemote { Name = name1 };
        RemoteFileManager.SaveRemote(remote1, directory: _tempRemoteDir);

        string name2 = RemoteFileManager.GetNextAvailableRemoteName("New Virtual Remote", _tempRemoteDir);
        Assert.Equal("New Virtual Remote 2", name2);

        var remote2 = new VirtualRemote { Name = name2 };
        RemoteFileManager.SaveRemote(remote2, directory: _tempRemoteDir);

        string name3 = RemoteFileManager.GetNextAvailableRemoteName("New Virtual Remote", _tempRemoteDir);
        Assert.Equal("New Virtual Remote 3", name3);
    }

    [Fact]
    public void RemoteFileManager_TryRenameRemote_RenamesFileOnDisk()
    {
        var remote = new VirtualRemote { Name = "Old Remote Name" };
        string savedPath = RemoteFileManager.SaveRemote(remote, directory: _tempRemoteDir);

        Assert.True(File.Exists(savedPath));

        bool renamed = RemoteFileManager.TryRenameRemote(savedPath, "New Remote Name", out string newPath, out string error);
        Assert.True(renamed, error);
        Assert.False(File.Exists(savedPath));
        Assert.True(File.Exists(newPath));
        Assert.Contains("New Remote Name.remote.json", newPath);

        var loaded = RemoteFileManager.LoadRemote(newPath);
        Assert.NotNull(loaded);
        Assert.Equal("New Remote Name", loaded.Name);
    }

    [Fact]
    public void RemoteFileManager_DeleteRemote_LeavesCapturesIntact()
    {
        // Create a dummy capture file in temp capture dir
        string dummyCapture = Path.Combine(_tempCaptureDir, "test_cap.sub");
        File.WriteAllText(dummyCapture, "Filetype: Flipped SubGhz File\nVersion: 1\n");

        var remote = new VirtualRemote { Name = "Remote To Delete" };
        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Action Button",
            Actions = { new RemoteActionBlock { SourceFilePath = dummyCapture } }
        });

        string savedRemotePath = RemoteFileManager.SaveRemote(remote, directory: _tempRemoteDir);
        Assert.True(File.Exists(savedRemotePath));
        Assert.True(File.Exists(dummyCapture));

        // Delete remote
        bool deleted = RemoteFileManager.DeleteRemote(savedRemotePath);
        Assert.True(deleted);
        Assert.False(File.Exists(savedRemotePath));

        // Capture must remain intact
        Assert.True(File.Exists(dummyCapture));
    }

    [Fact]
    public void ValidateRemoteCaptureFiles_FlagsMissingCaptureAndSetsRedAccent()
    {
        var remote = new VirtualRemote { Name = "Missing File Remote" };
        var btn = new VirtualRemoteButton
        {
            Label = "Test Button",
            ColorAccent = "#38bdf8"
        };
        btn.Actions.Add(new RemoteActionBlock
        {
            ActionType = RemoteActionType.TransmitSignal,
            SourceFilePath = "non_existent_capture_file_9999.sub"
        });
        remote.Buttons.Add(btn);

        int missing = _service.ValidateRemoteCaptureFiles(remote);

        Assert.Equal(1, missing);
        Assert.True(btn.HasMissingCapture);
        Assert.Equal("#ef4444", btn.ColorAccent); // Red
        Assert.True(btn.Actions[0].IsMissingFile);
        Assert.Contains("non_existent_capture_file_9999.sub", btn.MissingCaptureFiles);
    }

    [Fact]
    public void ValidateRemoteCaptureFiles_LoadsTimingsWhenFound()
    {
        // Create a valid .sub file
        string subFile = Path.Combine(CaptureManager.DefaultCaptureDirectory, "Unit_Test_Valid_Signal.sub");
        try
        {
            CaptureManager.ExportFlipperSubFileFromAlternating(
                new int[] { 400, 1200, 400, 1200 },
                433.92,
                repeats: 1,
                customName: "Unit_Test_Valid_Signal.sub",
                directory: CaptureManager.DefaultCaptureDirectory);

            var remote = new VirtualRemote { Name = "Valid File Remote" };
            var btn = new VirtualRemoteButton
            {
                Label = "Test Button",
                ColorAccent = "#38bdf8"
            };
            btn.Actions.Add(new RemoteActionBlock
            {
                ActionType = RemoteActionType.TransmitSignal,
                SourceFilePath = "Unit_Test_Valid_Signal.sub"
            });
            remote.Buttons.Add(btn);

            int missing = _service.ValidateRemoteCaptureFiles(remote);

            Assert.Equal(0, missing);
            Assert.False(btn.HasMissingCapture);
            Assert.False(btn.Actions[0].IsMissingFile);
            Assert.NotEmpty(btn.Actions[0].TimingsUs);
            Assert.Equal(4, btn.Actions[0].TimingsUs.Length);
        }
        finally
        {
            try { if (File.Exists(subFile)) File.Delete(subFile); } catch { }
            string meta = subFile + ".json";
            try { if (File.Exists(meta)) File.Delete(meta); } catch { }
        }
    }

    [Fact]
    public async Task HasUnsavedChanges_TracksModificationsCorrectly()
    {
        // Fresh service has no unsaved changes
        Assert.False(_service.HasUnsavedChanges);

        // Modifying remote name marks it as unsaved
        _service.ActiveRemote.Name = "Modified Name";
        _service.NotifyRemoteChanged();
        Assert.True(_service.HasUnsavedChanges);

        // Saving marks it as saved
        string tempSavePath = Path.Combine(_tempRemoteDir, "Test_Save.remote.json");
        await _service.SaveActiveRemoteAsync(tempSavePath);
        Assert.False(_service.HasUnsavedChanges);

        // Adding a button marks it as unsaved
        var newBtn = new VirtualRemoteButton { Label = "Added Button" };
        _service.AddButtonToActiveRemote(newBtn);
        Assert.True(_service.HasUnsavedChanges);

        // Loading from file marks it as saved
        _service.LoadRemoteFromFile(tempSavePath);
        Assert.False(_service.HasUnsavedChanges);

        // Modifying action repeats marks it as unsaved
        var testBtn = new VirtualRemoteButton { Label = "Action Test Button" };
        var testAction = new RemoteActionBlock { Label = "Burst", RepeatCount = 5, InterBurstGapMs = 50 };
        testBtn.Actions.Add(testAction);
        _service.AddButtonToActiveRemote(testBtn);
        await _service.SaveActiveRemoteAsync();
        Assert.False(_service.HasUnsavedChanges);

        testAction.RepeatCount = 99;
        _service.NotifyRemoteChanged();
        Assert.True(_service.HasUnsavedChanges);

        // Saving again
        await _service.SaveActiveRemoteAsync();
        Assert.False(_service.HasUnsavedChanges);

        // Modifying inter-burst gap marks it as unsaved
        testAction.InterBurstGapMs = 120;
        _service.NotifyRemoteChanged();
        Assert.True(_service.HasUnsavedChanges);

        // Saving again
        await _service.SaveActiveRemoteAsync();
        Assert.False(_service.HasUnsavedChanges);

        // Removing action marks it as unsaved
        _service.RemoveActionFromButton(testBtn, testAction);
        Assert.True(_service.HasUnsavedChanges);
    }

    [Fact]
    public void RemoteFileManager_FindSavedRemote_MatchesVariousFormats()
    {
        var remote = new VirtualRemote
        {
            Name = "Ceiling Fan Remote"
        };
        remote.Buttons.Add(new VirtualRemoteButton { Label = "Fan High" });
        string savedPath = RemoteFileManager.SaveRemote(remote, directory: _tempRemoteDir);

        // Exact match
        var match1 = RemoteFileManager.FindSavedRemote("Ceiling Fan Remote", _tempRemoteDir);
        Assert.NotNull(match1);
        Assert.Equal(savedPath, match1.FilePath);

        // Sanitized name match (Ceiling_Fan_Remote)
        var match2 = RemoteFileManager.FindSavedRemote("Ceiling_Fan_Remote", _tempRemoteDir);
        Assert.NotNull(match2);
        Assert.Equal(savedPath, match2.FilePath);

        // URL encoded match (Ceiling%20Fan%20Remote)
        var match3 = RemoteFileManager.FindSavedRemote("Ceiling%20Fan%20Remote", _tempRemoteDir);
        Assert.NotNull(match3);
        Assert.Equal(savedPath, match3.FilePath);

        // File name with extension
        var match4 = RemoteFileManager.FindSavedRemote("Ceiling_Fan_Remote.remote.json", _tempRemoteDir);
        Assert.NotNull(match4);
        Assert.Equal(savedPath, match4.FilePath);

        // Non-existent name
        var matchNone = RemoteFileManager.FindSavedRemote("NonExistentRemote", _tempRemoteDir);
        Assert.Null(matchNone);
    }

    [Fact]
    public void ValidateRemoteCaptureFiles_DetectsMissingFiles()
    {
        var remote = new VirtualRemote { Name = "Missing Capture Check" };
        var btnValid = new VirtualRemoteButton { Label = "Valid Button" };
        var btnMissing = new VirtualRemoteButton { Label = "Missing Button" };

        // Point to a non-existent file
        btnMissing.Actions.Add(new RemoteActionBlock
        {
            Label = "Test Action",
            SourceFilePath = Path.Combine(_tempCaptureDir, "does_not_exist.sub"),
            ActionType = RemoteActionType.TransmitSignal
        });

        remote.Buttons.Add(btnValid);
        remote.Buttons.Add(btnMissing);

        int missingCount = _service.ValidateRemoteCaptureFiles(remote);
        Assert.Equal(1, missingCount);
        Assert.True(btnMissing.HasMissingCapture);
        Assert.False(btnValid.HasMissingCapture);
    }
}
