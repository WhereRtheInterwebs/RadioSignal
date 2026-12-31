using System.Runtime.CompilerServices;
using RadioSignal;

namespace RadioSignal.Tests;

/// <summary>Keeps the tests out of the user's own captures, remotes and protocols: each run saves to a folder of its own.</summary>
internal static class TestSavedWork
{
    [ModuleInitializer]
    internal static void UseTemporaryFolder()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"RadioSignal_Tests_{Guid.NewGuid():N}");
        SavedWork.Root = dir;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}
