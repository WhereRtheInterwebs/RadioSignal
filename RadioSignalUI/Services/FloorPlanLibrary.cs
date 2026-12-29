using System.Collections.Concurrent;
using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>What a saved floor plan holds, for lists. <see cref="Error"/> is set when the file can't be read as one.</summary>
public sealed record FloorPlanInfo(
    string FilePath, long SizeBytes, DateTime Created, DateTime Modified,
    bool HasImage, double WidthPx, double HeightPx, double? MetresPerPixel,
    int WallCount, int ReadingCount, IReadOnlyList<FloorPlanTransmitter> Transmitters, string? Error)
{
    public string FileName => Path.GetFileName(FilePath);

    /// <summary>The one frequency every transmitter is on; null when they differ or there are none.</summary>
    public double? CommonHz =>
        Transmitters.Select(t => t.Hz).Distinct().ToList() is [> 0 and var hz] ? hz : null;
}

public sealed record FloorPlanTransmitter(string Name, double Hz);

/// <summary>
/// The RF Calculator's saved floor plans (<c>.plan</c>, JSON as rfFloorPlan.js writes it, with the plan image inside).
/// They live in their own FloorPlans folder, not in Captures, so tools that list captures never mistake one for I/Q.
/// A plan's name is its file name.
/// </summary>
public static class FloorPlanLibrary
{
    public const string FileExtension = ".plan";

    /// <summary>The most a plan may take up: its image is kept as uploaded, up to 4096 pixels a side.</summary>
    public const long MaxFileBytes = 128L * 1024 * 1024;

    // Plans hold their image, so reading one for a list is only done again when the file has changed
    private static readonly ConcurrentDictionary<string, FloorPlanInfo> InfoCache = new(StringComparer.OrdinalIgnoreCase);

    public static string DefaultDirectory
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "FloorPlans");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>The file name for a name the user typed, with or without the extension; null, with why, when it can't be one.</summary>
    public static string? FileNameFor(string? name, out string error)
    {
        error = string.Empty;
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^FileExtension.Length].Trim();
        if (trimmed.Length == 0)
        {
            error = "Enter a name.";
            return null;
        }
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "The name contains characters that aren't allowed in file names.";
            return null;
        }
        return trimmed + FileExtension;
    }

    /// <summary>The path of a saved plan by its file name (any folder is dropped); null when there is none.</summary>
    public static string? ResolvePath(string? fileName, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;
        string name = Path.GetFileName(fileName.Trim());
        if (!name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
            return null;
        string path = Path.Combine(directory ?? DefaultDirectory, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The saved plans' file names, A to Z.</summary>
    public static List<string> ListNames(string? directory = null) =>
        Files(directory).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToList();

    public static List<FloorPlanInfo> List(string? directory = null) => Files(directory).Select(ReadInfo).ToList();

    private static IEnumerable<string> Files(string? directory)
    {
        string dir = directory ?? DefaultDirectory;
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*" + FileExtension) : [];
    }

    /// <summary>Saves a plan under a file name from <see cref="FileNameFor"/>, replacing one already there. Returns its path.</summary>
    /// <exception cref="InvalidDataException">The content isn't a floor plan; a plan already there is left as it was.</exception>
    public static async Task<string> SaveAsync(string fileName, Stream content, string? directory = null)
    {
        string dir = directory ?? DefaultDirectory;
        string path = Path.Combine(dir, Path.GetFileName(fileName));
        // Written beside it and checked first, so a save cut short never costs the plan it was replacing
        string temp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = File.Create(temp))
                await content.CopyToAsync(file);
            if (Read(temp).Error is { } error)
                throw new InvalidDataException(error);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public static bool TryRename(string filePath, string newName, out string newPath, out string error)
    {
        newPath = filePath;
        if (FileNameFor(newName, out error) is not { } fileName)
            return false;
        string target = Path.Combine(Path.GetDirectoryName(filePath)!, fileName);
        bool sameFile = string.Equals(Path.GetFullPath(target), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase);
        if (!sameFile && File.Exists(target))
        {
            error = $"A floor plan named {fileName} already exists.";
            return false;
        }
        try
        {
            File.Move(filePath, target);
            newPath = target;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool Delete(string filePath)
    {
        try
        {
            File.Delete(filePath);
            return !File.Exists(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The plan's JSON for reading by eye: indented, with the image's data left out.</summary>
    public static string ReadJsonWithoutImage(string filePath)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(filePath));
        if (node is System.Text.Json.Nodes.JsonObject plan && plan["image"] is System.Text.Json.Nodes.JsonValue image
            && image.TryGetValue(out string? data))
        {
            int comma = data.IndexOf(',');
            plan["image"] = $"{(comma is > 0 and < 100 ? data[..comma] : "image")}, {data.Length:N0} characters not shown";
        }
        return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "null";
    }

    private static FloorPlanInfo ReadInfo(string path)
    {
        var fi = new FileInfo(path);
        if (InfoCache.TryGetValue(path, out var known) && fi.Exists && known.SizeBytes == fi.Length
            && known.Modified == fi.LastWriteTime && known.Created == fi.CreationTime)
            return known;
        return InfoCache[path] = Read(path);
    }

    private static FloorPlanInfo Read(string path)
    {
        var fi = new FileInfo(path);
        FloorPlanInfo Unreadable(string why) => new(path, fi.Exists ? fi.Length : 0, fi.CreationTime, fi.LastWriteTime,
            false, 0, 0, null, 0, 0, [], why);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Number(root, "version") != 1)
                return Unreadable("This file is not a floor plan.");
            var transmitters = Items(root, "transmitters")
                .Select(t => new FloorPlanTransmitter(
                    t.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "",
                    Number(t, "hz") ?? 0))
                .ToList();
            return new FloorPlanInfo(path, fi.Length, fi.CreationTime, fi.LastWriteTime,
                root.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String,
                Number(root, "w") ?? 0, Number(root, "h") ?? 0, Number(root, "mpp") is > 0 and var mpp ? mpp : null,
                Items(root, "walls").Count(), Items(root, "readings").Count(), transmitters, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Unreadable($"This floor plan can't be read: {ex.Message}");
        }
    }

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object)
            : [];
}
