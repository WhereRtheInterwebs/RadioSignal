using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>A saved Telecommand remote that refers to a capture file.</summary>
public sealed record CaptureRemoteReference(string RemoteName, string RemoteFilePath, int ActionCount, int ButtonCount);

/// <summary>
/// Finds and updates the capture files that saved Telecommand remotes (.remote.json) refer to, so captures can be
/// renamed without leaving remote buttons pointing at a missing file.
/// </summary>
public static class CaptureReferenceService
{
    public static List<CaptureRemoteReference> FindRemotesReferencing(string capturePath, string? remoteDirectory = null)
    {
        var results = new List<CaptureRemoteReference>();
        foreach (var info in RemoteFileManager.ListSavedRemotes(remoteDirectory))
        {
            var remote = RemoteFileManager.LoadRemote(info.FilePath);
            if (remote == null)
                continue;

            int actions = 0, buttons = 0;
            foreach (var button in AllButtons(remote))
            {
                int matches = button.Actions.Count(a => RefersTo(FileReference(a), capturePath));
                actions += matches;
                if (matches > 0)
                    buttons++;
            }
            if (actions > 0)
                results.Add(new CaptureRemoteReference(info.Name, info.FilePath, actions, buttons));
        }
        return results.OrderBy(r => r.RemoteName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads every saved remote once and maps each referenced capture file name (case-insensitive) to the names of
    /// the remotes that use it, sorted. Used to flag captures in a list without rescanning remotes per file.
    /// </summary>
    public static Dictionary<string, List<string>> MapRemotesByCaptureFileName(string? remoteDirectory = null)
    {
        var map = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in RemoteFileManager.ListSavedRemotes(remoteDirectory))
        {
            var remote = RemoteFileManager.LoadRemote(info.FilePath);
            if (remote == null)
                continue;

            foreach (var action in AllButtons(remote).SelectMany(b => b.Actions))
            {
                string? reference = FileReference(action);
                if (string.IsNullOrWhiteSpace(reference))
                    continue;
                string name = Path.GetFileName(reference.Trim().Replace('/', Path.DirectorySeparatorChar));
                if (!map.TryGetValue(name, out var remotes))
                    map[name] = remotes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                remotes.Add(info.Name);
            }
        }
        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Points every saved remote reference to oldPath at newPath, keeping the form it was stored in (a bare file name
    /// stays a bare file name, a full path stays a full path). Returns how many remote files were rewritten.
    /// </summary>
    public static int UpdateReferencesOnRename(string oldPath, string newPath, string? remoteDirectory = null)
    {
        int updatedRemotes = 0;
        foreach (var info in RemoteFileManager.ListSavedRemotes(remoteDirectory))
        {
            var remote = RemoteFileManager.LoadRemote(info.FilePath);
            if (remote == null)
                continue;

            if (RetargetReferences(remote, oldPath, newPath) > 0)
            {
                RemoteFileManager.SaveRemote(remote, info.FilePath);
                updatedRemotes++;
            }
        }
        return updatedRemotes;
    }

    /// <summary>
    /// Points the actions in one remote (in memory) that refer to oldPath at newPath, keeping the form each reference
    /// was stored in, and relabels them with the new file name. Returns how many actions changed.
    /// </summary>
    public static int RetargetReferences(VirtualRemote remote, string oldPath, string newPath)
    {
        int changed = 0;
        string newFileName = Path.GetFileName(newPath);
        foreach (var action in AllButtons(remote).SelectMany(b => b.Actions))
        {
            string? reference = FileReference(action);
            if (!RefersTo(reference, oldPath))
                continue;
            string retargeted = IsBareFileName(reference!)
                ? newFileName
                : ReplaceFileName(reference!, newFileName);

            if (action.IsDeviceSignal)
            {
                action.DeviceFile = retargeted;
                // Device step labels read "<device name>" or "<device name>: <button value>"
                string oldName = Path.GetFileNameWithoutExtension(oldPath);
                string newName = Path.GetFileNameWithoutExtension(newPath);
                if (string.Equals(action.Label, oldName, StringComparison.OrdinalIgnoreCase))
                    action.Label = newName;
                else if (action.Label != null && action.Label.StartsWith(oldName + ": ", StringComparison.OrdinalIgnoreCase))
                    action.Label = newName + action.Label[oldName.Length..];
            }
            else
            {
                action.SourceFilePath = retargeted;
                if (string.Equals(action.Label, Path.GetFileName(oldPath), StringComparison.OrdinalIgnoreCase))
                    action.Label = newFileName;
            }
            changed++;
        }
        return changed;
    }

    /// <summary>The file a step plays: its device for a device step, else its capture.</summary>
    private static string? FileReference(RemoteActionBlock action) =>
        action.IsDeviceSignal ? action.DeviceFile : action.SourceFilePath;

    private static IEnumerable<VirtualRemoteButton> AllButtons(VirtualRemote remote) =>
        remote.Buttons.Concat(remote.Groups.SelectMany(g => g.Buttons));

    /// <summary>
    /// A reference matches when it names the same file. Remotes store either a bare file name (resolved against the
    /// capture folder) or a path; captures live in a single folder, so the file name decides the match.
    /// Devices live in their own folder, and their .device extension keeps them from matching a capture.
    /// </summary>
    private static bool RefersTo(string? reference, string capturePath)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return false;
        string refName = Path.GetFileName(reference.Trim().Replace('/', Path.DirectorySeparatorChar));
        return string.Equals(refName, Path.GetFileName(capturePath), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBareFileName(string reference) =>
        reference.IndexOfAny(new[] { '/', '\\' }) < 0;

    private static string ReplaceFileName(string reference, string newFileName)
    {
        int sep = reference.LastIndexOfAny(new[] { '/', '\\' });
        return reference[..(sep + 1)] + newFileName;
    }
}
