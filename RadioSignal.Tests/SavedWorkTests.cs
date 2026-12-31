using RadioSignal;
using RadioSignal.Capture;
using RadioSignal.Protocols;
using RadioSignalUI.Services;

namespace RadioSignal.Tests;

public sealed class SavedWorkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"SavedWork_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void EveryFolderIsUnderTheRoot_NotBesideTheProgram()
    {
        string[] folders =
        [
            CaptureManager.DefaultCaptureDirectory, AudioLibrary.DefaultDirectory, RemoteFileManager.DefaultRemoteDirectory,
            DeviceFileManager.DefaultDeviceDirectory, FloorPlanLibrary.DefaultDirectory,
        ];
        Assert.All(folders, f => Assert.StartsWith(SavedWork.Root, f));
        Assert.Equal(folders.Length, folders.Distinct().Count());
        Assert.DoesNotContain(folders, f => f.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AShippedProtocol_ReplacesTheSavedCopyOfTheSameVersion_ButNotAnEditedOne()
    {
        string name = "SavedWorkTest_" + Guid.NewGuid().ToString("N")[..8];
        var shipped = ProtocolDecoderEngine.FindSignature("CAME")! with { Name = name, Version = 1, ToleranceRatio = 0.30 };
        try
        {
            ProtocolDecoderEngine.RegisterSignature(shipped);
            string dir = Path.Combine(_dir, "protocols");
            _ = new ProtocolRepository(dir); // writes the list, with this one at version 1

            // The next version of the app fixes it without a new version number
            ProtocolDecoderEngine.RegisterSignature(shipped with { ToleranceRatio = 0.35 });
            var repo = new ProtocolRepository(dir);
            Assert.Equal(0.35, ProtocolDecoderEngine.FindSignature(name)!.ToleranceRatio);

            // The user's own edit is a newer version, and wins over what ships
            repo.SaveProtocolVersion(ProtocolDecoderEngine.FindSignature(name)! with { ToleranceRatio = 0.25 });
            ProtocolDecoderEngine.RegisterSignature(shipped);
            _ = new ProtocolRepository(dir);
            Assert.Equal(0.25, ProtocolDecoderEngine.FindSignature(name)!.ToleranceRatio);
        }
        finally
        {
            ProtocolDecoderEngine.RemoveSignature(name);
        }
    }
}
