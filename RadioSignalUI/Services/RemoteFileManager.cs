using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

public sealed class SavedRemoteInfo
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int ButtonCount { get; set; }
    public DateTime LastModified { get; set; }
    public string DisplayLastModified => LastModified != default ? LastModified.ToString("yyyy-MM-dd HH:mm:ss") : string.Empty;
}

public static class RemoteFileManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultRemoteDirectory
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Remotes");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SanitizeFileName(string name)
    {
        string safe = string.IsNullOrWhiteSpace(name) ? "Virtual_Remote" : name.Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(c, '_');
        }
        return safe;
    }

    public static string GetRemoteFilePath(string remoteName, string? directory = null)
    {
        string targetDir = directory ?? DefaultRemoteDirectory;
        Directory.CreateDirectory(targetDir);
        string safeName = SanitizeFileName(remoteName);
        return Path.Combine(targetDir, $"{safeName}.remote.json");
    }

    public static string GetNextAvailableRemoteName(string baseName, string? directory = null)
    {
        string targetDir = directory ?? DefaultRemoteDirectory;
        Directory.CreateDirectory(targetDir);

        string candidateName = string.IsNullOrWhiteSpace(baseName) ? "New Virtual Remote" : baseName.Trim();
        string candidatePath = GetRemoteFilePath(candidateName, targetDir);

        if (!File.Exists(candidatePath))
            return candidateName;

        int index = 2;
        while (true)
        {
            string indexedName = $"{candidateName} {index}";
            string indexedPath = GetRemoteFilePath(indexedName, targetDir);
            if (!File.Exists(indexedPath))
                return indexedName;
            index++;
        }
    }

    public static List<SavedRemoteInfo> ListSavedRemotes(string? directory = null)
    {
        string targetDir = directory ?? DefaultRemoteDirectory;
        if (!Directory.Exists(targetDir))
            return new List<SavedRemoteInfo>();

        var results = new List<SavedRemoteInfo>();
        var files = Directory.EnumerateFiles(targetDir)
            .Where(f => f.EndsWith(".remote.json", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

        foreach (var file in files)
        {
            try
            {
                var fi = new FileInfo(file);
                string json = File.ReadAllText(file);
                var remote = JsonSerializer.Deserialize<VirtualRemote>(json, JsonOptions);
                if (remote != null)
                {
                    int btnCount = remote.Buttons.Count + remote.Groups.Sum(g => g.Buttons.Count);
                    results.Add(new SavedRemoteInfo
                    {
                        FilePath = file,
                        FileName = fi.Name,
                        Name = !string.IsNullOrWhiteSpace(remote.Name) ? remote.Name : Path.GetFileNameWithoutExtension(fi.Name),
                        ButtonCount = btnCount,
                        LastModified = fi.LastWriteTime
                    });
                }
            }
            catch
            {
                // Skip invalid JSON files
            }
        }

        return results.OrderByDescending(r => r.LastModified).ToList();
    }

    public static SavedRemoteInfo? FindSavedRemote(string nameOrFileName, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(nameOrFileName))
            return null;

        var remotes = ListSavedRemotes(directory);
        string unescaped = Uri.UnescapeDataString(nameOrFileName).Trim();
        string cleanQuery = unescaped;
        if (cleanQuery.EndsWith(".remote.json", StringComparison.OrdinalIgnoreCase))
            cleanQuery = cleanQuery[..^12];
        else if (cleanQuery.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            cleanQuery = cleanQuery[..^5];

        string normalizedQuery = cleanQuery.Replace('_', ' ');

        return remotes.FirstOrDefault(r =>
        {
            string cleanFileBase = Path.GetFileNameWithoutExtension(r.FileName).Replace(".remote", "");
            return string.Equals(r.Name, unescaped, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(r.FileName, unescaped, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(r.FileName.Replace('_', ' '), unescaped.Replace('_', ' '), StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(r.Name, cleanQuery, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(r.Name.Replace('_', ' '), normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleanFileBase, cleanQuery, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleanFileBase.Replace('_', ' '), normalizedQuery, StringComparison.OrdinalIgnoreCase);
        });
    }

    public static string SaveRemote(VirtualRemote remote, string? customFilePath = null, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(remote);

        string targetPath = !string.IsNullOrEmpty(customFilePath)
            ? customFilePath
            : GetRemoteFilePath(remote.Name, directory);

        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(remote, JsonOptions);
        File.WriteAllText(targetPath, json);

        remote.FilePath = targetPath;
        return targetPath;
    }

    public static VirtualRemote? LoadRemote(string filePath)
    {
        if (!File.Exists(filePath))
            return null;

        try
        {
            string json = File.ReadAllText(filePath);
            var remote = JsonSerializer.Deserialize<VirtualRemote>(json, JsonOptions);
            if (remote != null)
            {
                remote.FilePath = filePath;
            }
            return remote;
        }
        catch
        {
            return null;
        }
    }

    public static bool DeleteRemote(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            File.Delete(filePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRenameRemote(string filePath, string newRemoteName, out string newPath, out string error)
    {
        newPath = filePath;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "Remote file does not exist on disk.";
            return false;
        }

        string trimmedName = newRemoteName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedName))
        {
            error = "Remote name cannot be empty.";
            return false;
        }

        string dir = Path.GetDirectoryName(filePath) ?? DefaultRemoteDirectory;
        string candidatePath = GetRemoteFilePath(trimmedName, dir);

        if (string.Equals(filePath, candidatePath, StringComparison.OrdinalIgnoreCase))
        {
            newPath = filePath;
            return true;
        }

        if (File.Exists(candidatePath))
        {
            error = $"A remote named '{trimmedName}' already exists.";
            return false;
        }

        try
        {
            File.Move(filePath, candidatePath);

            // Update internal name in the renamed file if valid JSON
            try
            {
                var remote = LoadRemote(candidatePath);
                if (remote != null)
                {
                    remote.Name = trimmedName;
                    SaveRemote(remote, candidatePath);
                }
            }
            catch { }

            newPath = candidatePath;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
