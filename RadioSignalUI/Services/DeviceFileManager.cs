using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>
/// Reads and writes <see cref="RemoteDevice"/> files (<c>.device</c>, JSON). They live in their own Devices folder,
/// not in Captures, so tools that list captures (Capture Vault, Packet Analyzer) never mistake one for I/Q or a .sub.
/// Remotes refer to a device by its file name, the same way they refer to a capture.
/// </summary>
public static class DeviceFileManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultDeviceDirectory
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "Devices");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>The file name a device named <paramref name="name"/> is saved under.</summary>
    public static string GetFileName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.EndsWith(RemoteDevice.FileExtension, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^RemoteDevice.FileExtension.Length];
        return RemoteFileManager.SanitizeFileName(string.IsNullOrWhiteSpace(trimmed) ? "Device" : trimmed) + RemoteDevice.FileExtension;
    }

    public static string GetFilePath(string name, string? directory = null) =>
        Path.Combine(directory ?? DefaultDeviceDirectory, GetFileName(name));

    /// <summary>Finds a device by absolute path or by file name in the Devices folder; null when it doesn't exist.</summary>
    public static string? ResolvePath(string? fileNameOrPath, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return null;
        try
        {
            if (Path.IsPathRooted(fileNameOrPath) && File.Exists(fileNameOrPath))
                return fileNameOrPath;

            string fileName = Path.GetFileName(fileNameOrPath.Trim().Replace('/', Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(fileName))
                return null;
            string candidate = Path.Combine(directory ?? DefaultDeviceDirectory, fileName);
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Writes the device to <c>{directory}/{Name}.device</c>, overwriting one of the same name. Returns the path.</summary>
    public static string Save(RemoteDevice device, string? directory = null)
    {
        string path = GetFilePath(device.Name, directory);
        device.ModifiedAt = DateTime.Now;
        if (File.Exists(path))
        {
            // Keep the original creation time when overwriting
            var existing = Load(path);
            if (existing != null) device.CreatedAt = existing.CreatedAt;
        }
        File.WriteAllText(path, JsonSerializer.Serialize(device, JsonOptions));
        device.FilePath = path;
        return path;
    }

    public static RemoteDevice? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var device = JsonSerializer.Deserialize<RemoteDevice>(File.ReadAllText(path), JsonOptions);
            if (device == null) return null;
            // JSON rebuilds the dictionary with the default comparer; field names are case-insensitive
            device.SharedFields = new Dictionary<string, string>(device.SharedFields ?? new(), StringComparer.OrdinalIgnoreCase);
            device.FilePath = path;
            return device;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DeviceFileManager] Could not read device {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Renames a device file and the Name inside it (the name buttons show). Remotes that use it are not touched
    /// here; see <see cref="CaptureReferenceService.UpdateReferencesOnRename"/>.
    /// </summary>
    public static bool TryRename(string filePath, string newName, out string newPath, out string error)
    {
        newPath = filePath;
        error = string.Empty;

        string trimmed = (newName ?? string.Empty).Trim();
        if (trimmed.EndsWith(RemoteDevice.FileExtension, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^RemoteDevice.FileExtension.Length].Trim();
        if (trimmed.Length == 0)
        {
            error = "Name cannot be empty.";
            return false;
        }
        if ((trimmed + RemoteDevice.FileExtension).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Name contains invalid characters.";
            return false;
        }

        var device = Load(filePath);
        if (device == null)
        {
            error = File.Exists(filePath) ? "The device file couldn't be read." : "File no longer exists.";
            return false;
        }

        string dir = Path.GetDirectoryName(filePath) ?? DefaultDeviceDirectory;
        string target = Path.Combine(dir, trimmed + RemoteDevice.FileExtension);
        bool sameFile = string.Equals(Path.GetFullPath(target), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase);
        if (!sameFile && File.Exists(target))
        {
            error = $"A device named {Path.GetFileName(target)} already exists.";
            return false;
        }

        try
        {
            device.Name = trimmed;
            device.ModifiedAt = DateTime.Now;
            // Write under the new name first, so a failure never leaves the device without a file
            string temp = target + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(device, JsonOptions));
            if (!sameFile)
                File.Delete(filePath);
            File.Move(temp, target, overwrite: true);
            newPath = target;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool Delete(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
            return !File.Exists(filePath);
        }
        catch
        {
            return false;
        }
    }

    public static List<RemoteDevice> ListDevices(string? directory = null)
    {
        string dir = directory ?? DefaultDeviceDirectory;
        if (!Directory.Exists(dir))
            return new List<RemoteDevice>();

        return Directory.EnumerateFiles(dir, "*" + RemoteDevice.FileExtension)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(Load)
            .Where(d => d != null)
            .Select(d => d!)
            .ToList();
    }
}
