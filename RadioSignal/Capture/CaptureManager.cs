using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;

namespace RadioSignal.Capture
{
    public sealed class TcGeneratorMetadata
    {
        public string PresetId { get; set; } = "Princeton";
        public double FrequencyMHz { get; set; } = 433.92;
        public bool IsFsk { get; set; }
        public double FskDeviationKHz { get; set; } = 30.0;
        /// <summary>
        /// The generator's invert toggle, used only when Edit reloads the signal into the Signal Generator.
        /// The saved timings already contain the inversion, so playback and analysis must ignore this flag.
        /// </summary>
        public bool InvertFsk { get; set; } = false;

        // Custom timing matrix parameters (µs)
        public int PreambleRepeats { get; set; }
        public int PreambleMarkUs { get; set; } = 500;
        public int PreambleSpaceUs { get; set; } = 500;
        public int SyncMarkUs { get; set; } = 400;
        public int SyncSpaceUs { get; set; } = 12000;
        public int Bit0MarkUs { get; set; } = 350;
        public int Bit0SpaceUs { get; set; } = 1050;
        public int Bit1MarkUs { get; set; } = 1050;
        public int Bit1SpaceUs { get; set; } = 350;
        public int TrailingGapUs { get; set; }
        public int PilotMarkUs { get; set; }
        public int PilotSpaceUs { get; set; }

        // Payload configuration
        public string CodeFormat { get; set; } = "HEX";
        public string CodeInput { get; set; } = "0xCC24C1";
        public int BitLength { get; set; } = 24;
        public string CustomFileName { get; set; } = string.Empty;

        /// <summary>Frames written into the file. Sidecars saved before this existed describe a single frame.</summary>
        public int Repeats { get; set; } = 1;
    }

    public sealed class CaptureMetadata
    {
        public string FileName { get; set; } = string.Empty;
        public double CenterFrequencyMHz { get; set; } = 315.0;
        public double SampleRateMHz { get; set; } = 8.0;
        public int SampleCount { get; set; }
        private double? _durationMs;
        public double DurationMs
        {
            get => _durationMs ?? (SampleRateMHz > 0 ? Math.Round(SampleCount / (SampleRateMHz * 1000.0), 2) : 0);
            set => _durationMs = value;
        }
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
        public string Description { get; set; } = string.Empty;
        public TcGeneratorMetadata? GeneratorOptions { get; set; }

        /// <summary>Scope settings to open this capture with. Null (older sidecars, plain recordings): open with defaults.</summary>
        public CaptureDsoSettings? Tuning { get; set; }

        /// <summary>Set on snapshots: what they were cut from.</summary>
        public CaptureSnapshotSource? Source { get; set; }

        /// <summary>
        /// Name of the field layout (one of the decoded protocol's <c>FieldLayouts</c>) the Dissector and synthesizer
        /// apply to this capture. Null: the protocol's own fields.
        /// </summary>
        public string? FieldLayout { get; set; }

        /// <summary>The frequency the capture is tuned to: the centre plus the saved channel offset.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public double TunedFrequencyMHz => CenterFrequencyMHz + (Tuning?.FrequencyOffsetKHz ?? 0.0) / 1000.0;
    }

    public sealed class FlipperSubData
    {
        public double FrequencyMHz { get; set; } = 315.0;
        public string Preset { get; set; } = "FuriHalSubGhzPresetOok650Async";
        public string Protocol { get; set; } = "RAW";
        public int BitLength { get; set; }
        public ulong? KeyValue { get; set; }
        public bool IsFsk { get; set; }
        public double FskDeviationKHz { get; set; } = 25.0;
        public bool InvertFsk { get; set; } = false;
        /// <summary>
        /// Alternating [OFF_us, ON_us, OFF_us, ON_us...] compatible with RadioPipeline.TransmitCode.
        /// </summary>
        public int[] AlternatingTimingsUs { get; set; } = Array.Empty<int>();
    }

    public sealed class SavedCaptureInfo
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public string DisplaySize { get; set; } = string.Empty;
        public string DisplayText { get; set; } = string.Empty;
        public CaptureMetadata? Metadata { get; set; }
        public DateTime CreatedAt { get; set; }
        public string DisplayCreatedAt => CreatedAt != default ? CreatedAt.ToString("yyyy-MM-dd HH:mm:ss") : string.Empty;
    }

    /// <summary>A sidecar file that sits beside a capture (its .json metadata, in either naming form).</summary>
    public sealed record CaptureSidecarInfo(string FilePath, string Kind, long SizeBytes, DateTime LastModified)
    {
        public string FileName => Path.GetFileName(FilePath);
    }

    public enum CaptureBackupKind
    {
        Original,
        Previous
    }

    /// <summary>One of the overwrite backups kept in the .backup folder beside a capture.</summary>
    public sealed class CaptureBackupVersion
    {
        public CaptureBackupKind Kind { get; init; }
        public string FilePath { get; init; } = string.Empty;
        public bool Exists { get; init; }
        public long SizeBytes { get; init; }
        public DateTime LastModified { get; init; }
        public CaptureMetadata? Metadata { get; init; }
        public IReadOnlyList<CaptureSidecarInfo> Sidecars { get; init; } = Array.Empty<CaptureSidecarInfo>();
        /// <summary>Short description of the content (for .sub: protocol, frequency and pulse count).</summary>
        public string Summary { get; init; } = string.Empty;
    }

    public sealed class CaptureBackupInfo
    {
        public CaptureBackupVersion Original { get; init; } = new();
        public CaptureBackupVersion Previous { get; init; } = new();
        public bool HasAny => Original.Exists || Previous.Exists;
    }

    public readonly record struct CaptureTimelineBucket(
        double TimeMs,
        float PeakDb,
        float NoiseFloorDb,
        bool Triggered,
        float FreqDevKHz = 0f);

    public sealed class CaptureTimelineMarker
    {
        public double TimeMs { get; set; }
        public double DurationMs { get; set; }
        public string Label { get; set; } = string.Empty;
        public string? ProtocolHex { get; set; }
        public bool IsDecoded { get; set; }
        public double PeakDb { get; set; }
    }

    public sealed class CaptureTimelineOverview
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public double CenterFrequencyMHz { get; set; } = 315.0;
        public double SampleRateMHz { get; set; } = 8.0;
        public long TotalSamples { get; set; }
        public double TotalDurationMs { get; set; }
        public double BaselineNoiseFloorDb { get; set; } = 15.0;
        public double MaxPeakDb { get; set; } = 60.0;
        public double SuggestedTriggerDb { get; set; } = 35.0;
        public double MaxFreqDevKHz { get; set; } = 0.0;
        public bool HasFskActivity { get; set; } = false;
        public CaptureTimelineBucket[] Buckets { get; set; } = Array.Empty<CaptureTimelineBucket>();
        public List<CaptureTimelineMarker> Markers { get; set; } = new();
    }

    /// <summary>
    /// Handles saving/loading raw HackRF I/Q captures (.cs8), importing/exporting Flipper Zero (.sub) files,
    /// and synthesizing realistic RF I/Q bursts (with AWGN noise and carrier frequency offset) for testing and replay.
    /// </summary>
    public static class CaptureManager
    {
        public static string DefaultCaptureDirectory
        {
            get
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "Captures");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        /// <summary>
        /// The file name to save under for a user-given name: any folder dropped, and a capture extension (.cs8, .iq, .sub,
        /// .json) removed. Other dots are part of the name: "garage_315.5" or "snapshot_316.000MHz" stay whole.
        /// </summary>
        internal static string StripCaptureExtension(string name)
        {
            string fileName = Path.GetFileName(name.Trim());
            string ext = Path.GetExtension(fileName);
            return ext.Equals(".cs8", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".iq", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sub", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^ext.Length]
                : fileName;
        }

        public static string GenerateCaptureFilePath(
            double centerFrequencyMHz,
            double sampleRateMHz,
            string? customName = null,
            string extension = ".cs8",
            string? directory = null)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            string safeName = string.IsNullOrWhiteSpace(customName)
                ? $"capture_{centerFrequencyMHz:F2}MHz_{sampleRateMHz:F1}MSPS_{DateTime.Now:yyyyMMdd_HHmmss}"
                : StripCaptureExtension(customName) + $"_{DateTime.Now:yyyyMMdd_HHmmss}";

            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            if (!extension.StartsWith('.')) extension = "." + extension;
            return Path.Combine(targetDir, safeName + extension);
        }

        public static bool DeleteCapture(string filePath)
        {
            bool deleted = DeleteCaptureFiles(filePath);
            DeleteBackups(filePath);
            return deleted;
        }

        /// <summary>
        /// Renames a capture file (and its .json metadata sidecar and overwrite backups) within its current directory.
        /// The original extension is preserved if the new name omits one.
        /// </summary>
        public static bool TryRenameCapture(string filePath, string newName, out string newPath, out string error)
        {
            newPath = filePath;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(newName))
            {
                error = "Name cannot be empty.";
                return false;
            }
            if (!File.Exists(filePath))
            {
                error = "File no longer exists.";
                return false;
            }

            string trimmed = newName.Trim();
            string oldExt = Path.GetExtension(filePath);
            string newExt = Path.GetExtension(trimmed);
            if (!string.Equals(newExt, oldExt, StringComparison.OrdinalIgnoreCase))
                trimmed += oldExt;

            if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                error = "Name contains invalid characters.";
                return false;
            }

            string dir = Path.GetDirectoryName(filePath) ?? DefaultCaptureDirectory;
            string target = Path.Combine(dir, trimmed);
            if (string.Equals(target, filePath, StringComparison.OrdinalIgnoreCase))
            {
                newPath = filePath;
                return true;
            }
            if (File.Exists(target))
            {
                error = $"A file named '{trimmed}' already exists.";
                return false;
            }
            foreach (var (src, dst) in SidecarPairs(filePath, target))
            {
                if (File.Exists(src) && File.Exists(dst))
                {
                    error = $"A sidecar named '{Path.GetFileName(dst)}' already exists.";
                    return false;
                }
            }

            try
            {
                File.Move(filePath, target);
                string oldMeta = filePath + ".json";
                if (File.Exists(oldMeta))
                {
                    string newMeta = target + ".json";
                    File.Move(oldMeta, newMeta);
                    try
                    {
                        var meta = JsonSerializer.Deserialize(File.ReadAllText(newMeta), CaptureJsonContext.Default.CaptureMetadata);
                        if (meta != null)
                        {
                            meta.FileName = trimmed;
                            if (meta.GeneratorOptions != null)
                            {
                                meta.GeneratorOptions.CustomFileName = Path.GetFileNameWithoutExtension(trimmed);
                            }
                            File.WriteAllText(newMeta, JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata));
                        }
                    }
                    catch { }
                }
                string altOldMeta = Path.ChangeExtension(filePath, ".json");
                if (!string.Equals(oldMeta, altOldMeta, StringComparison.OrdinalIgnoreCase) && File.Exists(altOldMeta))
                {
                    string altNewMeta = Path.ChangeExtension(target, ".json");
                    try { File.Move(altOldMeta, altNewMeta); } catch { }
                }
                try { MoveBackups(filePath, target); } catch { }

                newPath = target;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static CaptureMetadata? TryLoadMetadata(string filePath)
        {
            string metaPath = filePath + ".json";
            if (File.Exists(metaPath))
            {
                try
                {
                    return JsonSerializer.Deserialize(File.ReadAllText(metaPath), CaptureJsonContext.Default.CaptureMetadata);
                }
                catch { }
            }
            return null;
        }

        /// <summary>
        /// Generates a unique target file path for an edited capture.
        /// If customName is provided, it uses it (appending _v2, _v3 if it already exists).
        /// If customName is empty, it derives from sourceFilePath by appending or incrementing _v2, _v3, etc.
        /// </summary>
        public static string GetNextVersionedFilePath(string sourceFilePath, string? customName = null, string? targetDirectory = null)
        {
            string targetDir = targetDirectory ?? (!string.IsNullOrEmpty(sourceFilePath) && File.Exists(sourceFilePath) ? Path.GetDirectoryName(sourceFilePath)! : DefaultCaptureDirectory);
            if (string.IsNullOrEmpty(targetDir))
                targetDir = DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            string defaultExt = !string.IsNullOrEmpty(sourceFilePath) ? Path.GetExtension(sourceFilePath) : ".cs8";
            if (string.IsNullOrEmpty(defaultExt))
                defaultExt = ".cs8";

            if (!string.IsNullOrWhiteSpace(customName))
            {
                string safeCustom = customName.Trim();
                string ext = Path.GetExtension(safeCustom);
                if (string.IsNullOrEmpty(ext))
                {
                    ext = defaultExt;
                    safeCustom += ext;
                }
                string baseName = Path.GetFileNameWithoutExtension(safeCustom);
                foreach (char c in Path.GetInvalidFileNameChars())
                    baseName = baseName.Replace(c, '_');

                string directCandidate = Path.Combine(targetDir, baseName + ext);
                if (!File.Exists(directCandidate))
                    return directCandidate;

                var match = System.Text.RegularExpressions.Regex.Match(baseName, @"^(.*?)(_v(\d+))?$");
                string root = match.Groups[1].Value;
                int version = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 1;

                while (true)
                {
                    version++;
                    string candidate = Path.Combine(targetDir, $"{root}_v{version}{ext}");
                    if (!File.Exists(candidate))
                        return candidate;
                }
            }
            else
            {
                string ext = defaultExt;
                string sourceBase = !string.IsNullOrEmpty(sourceFilePath) ? Path.GetFileNameWithoutExtension(sourceFilePath) : $"capture_{DateTime.Now:yyyyMMdd_HHmmss}";

                var match = System.Text.RegularExpressions.Regex.Match(sourceBase, @"^(.*?)(_v(\d+))?$");
                string root = match.Groups[1].Value;
                int version = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 1;

                while (true)
                {
                    version++;
                    string candidate = Path.Combine(targetDir, $"{root}_v{version}{ext}");
                    if (!File.Exists(candidate))
                        return candidate;
                }
            }
        }

        /// <summary>
        /// Crops a raw .cs8 capture to the specified time window [startTimeMs, endTimeMs]
        /// and saves it non-destructively to a new versioned file.
        /// </summary>
        public static string CropRawIqCapture(
            string sourceFilePath,
            double startTimeMs,
            double endTimeMs,
            string? customName = null,
            string? directory = null)
        {
            if (!File.Exists(sourceFilePath))
                throw new FileNotFoundException("Source capture file not found", sourceFilePath);

            if (startTimeMs > endTimeMs)
                (startTimeMs, endTimeMs) = (endTimeMs, startTimeMs);

            var meta = TryLoadMetadata(sourceFilePath);
            double sampleRateMHz = meta?.SampleRateMHz > 0 ? meta.SampleRateMHz : 8.0;
            double centerFreqMHz = meta?.CenterFrequencyMHz > 0 ? meta.CenterFrequencyMHz : 315.0;
            double samplesPerMs = sampleRateMHz * 1000.0;

            var fi = new FileInfo(sourceFilePath);
            long fileLength = fi.Length & ~1L;
            long totalSamples = fileLength / 2;

            long startSample = (long)Math.Clamp(Math.Round(Math.Max(0.0, startTimeMs) * samplesPerMs), 0, totalSamples);
            long endSample = (long)Math.Clamp(Math.Round(Math.Max(0.0, endTimeMs) * samplesPerMs), startSample, totalSamples);

            long startByte = (startSample * 2) & ~1L;
            long byteCount = ((endSample - startSample) * 2) & ~1L;

            if (byteCount <= 0)
                throw new InvalidOperationException("Crop range produces an empty capture.");

            string newPath = GetNextVersionedFilePath(sourceFilePath, customName, directory);
            string metaPath = newPath + ".json";

            const int chunkSize = 64 * 1024;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                using var readStream = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var writeStream = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None);

                readStream.Seek(startByte, SeekOrigin.Begin);
                long bytesRemaining = byteCount;

                while (bytesRemaining > 0)
                {
                    int toRead = (int)Math.Min(chunkSize, bytesRemaining);
                    int read = readStream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    writeStream.Write(buffer, 0, read);
                    bytesRemaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var newMeta = new CaptureMetadata
            {
                FileName = Path.GetFileName(newPath),
                CenterFrequencyMHz = centerFreqMHz,
                SampleRateMHz = sampleRateMHz,
                SampleCount = (int)Math.Min(int.MaxValue, byteCount / 2),
                CapturedAtUtc = DateTime.UtcNow,
                Description = $"Cropped {startTimeMs:F1}ms..{endTimeMs:F1}ms from {Path.GetFileName(sourceFilePath)}",
                Tuning = meta?.Tuning,
                Source = meta?.Source,
                FieldLayout = meta?.FieldLayout
            };

            File.WriteAllText(metaPath, JsonSerializer.Serialize(newMeta, CaptureJsonContext.Default.CaptureMetadata));
            return newPath;
        }

        /// <summary>
        /// Deletes the time section [deleteStartMs, deleteEndMs] from a raw .cs8 capture,
        /// concatenating the parts before and after, and saves to a new versioned file.
        /// </summary>
        public static string DeleteRawIqCaptureSection(
            string sourceFilePath,
            double deleteStartMs,
            double deleteEndMs,
            string? customName = null,
            string? directory = null)
        {
            if (!File.Exists(sourceFilePath))
                throw new FileNotFoundException("Source capture file not found", sourceFilePath);

            if (deleteStartMs > deleteEndMs)
                (deleteStartMs, deleteEndMs) = (deleteEndMs, deleteStartMs);

            var meta = TryLoadMetadata(sourceFilePath);
            double sampleRateMHz = meta?.SampleRateMHz > 0 ? meta.SampleRateMHz : 8.0;
            double centerFreqMHz = meta?.CenterFrequencyMHz > 0 ? meta.CenterFrequencyMHz : 315.0;
            double samplesPerMs = sampleRateMHz * 1000.0;

            var fi = new FileInfo(sourceFilePath);
            long fileLength = fi.Length & ~1L;
            long totalSamples = fileLength / 2;

            long startCutSample = (long)Math.Clamp(Math.Round(Math.Max(0.0, deleteStartMs) * samplesPerMs), 0, totalSamples);
            long endCutSample = (long)Math.Clamp(Math.Round(Math.Max(0.0, deleteEndMs) * samplesPerMs), startCutSample, totalSamples);

            long cutStartByte = (startCutSample * 2) & ~1L;
            long cutEndByte = (endCutSample * 2) & ~1L;

            long part1Bytes = cutStartByte;
            long part2Bytes = Math.Max(0, fileLength - cutEndByte);
            long totalRemainingBytes = part1Bytes + part2Bytes;

            if (totalRemainingBytes <= 0)
                throw new InvalidOperationException("Deleting the selected section would leave an empty capture.");

            string newPath = GetNextVersionedFilePath(sourceFilePath, customName, directory);
            string metaPath = newPath + ".json";

            const int chunkSize = 64 * 1024;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                using var readStream = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var writeStream = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None);

                // Part 1: [0 .. cutStartByte]
                long bytesRemaining = part1Bytes;
                while (bytesRemaining > 0)
                {
                    int toRead = (int)Math.Min(chunkSize, bytesRemaining);
                    int read = readStream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    writeStream.Write(buffer, 0, read);
                    bytesRemaining -= read;
                }

                // Part 2: [cutEndByte .. fileLength]
                readStream.Seek(cutEndByte, SeekOrigin.Begin);
                bytesRemaining = part2Bytes;
                while (bytesRemaining > 0)
                {
                    int toRead = (int)Math.Min(chunkSize, bytesRemaining);
                    int read = readStream.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    writeStream.Write(buffer, 0, read);
                    bytesRemaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var newMeta = new CaptureMetadata
            {
                FileName = Path.GetFileName(newPath),
                CenterFrequencyMHz = centerFreqMHz,
                SampleRateMHz = sampleRateMHz,
                SampleCount = (int)Math.Min(int.MaxValue, totalRemainingBytes / 2),
                CapturedAtUtc = DateTime.UtcNow,
                Description = $"Cut {deleteStartMs:F1}ms..{deleteEndMs:F1}ms from {Path.GetFileName(sourceFilePath)}",
                Tuning = meta?.Tuning,
                Source = meta?.Source,
                FieldLayout = meta?.FieldLayout
            };

            File.WriteAllText(metaPath, JsonSerializer.Serialize(newMeta, CaptureJsonContext.Default.CaptureMetadata));
            return newPath;
        }

        /// <summary>
        /// Crops a Flipper Zero .sub file to the specified time range [startTimeMs, endTimeMs].
        /// </summary>
        public static string CropFlipperSub(
            string sourceFilePath,
            double startTimeMs,
            double endTimeMs,
            string? customName = null,
            string? directory = null)
        {
            var sub = ImportFlipperSubFile(sourceFilePath);
            if (startTimeMs > endTimeMs)
                (startTimeMs, endTimeMs) = (endTimeMs, startTimeMs);

            double startUs = Math.Max(0.0, startTimeMs * 1000.0);
            double endUs = Math.Max(startUs, endTimeMs * 1000.0);

            var croppedAlternating = new List<int>();
            double currentUs = 0;
            for (int i = 0; i < sub.AlternatingTimingsUs.Length; i++)
            {
                int dur = sub.AlternatingTimingsUs[i];
                double pulseStart = currentUs;
                double pulseEnd = currentUs + dur;
                currentUs = pulseEnd;

                if (pulseEnd <= startUs || pulseStart >= endUs)
                    continue;

                double overlapStart = Math.Max(pulseStart, startUs);
                double overlapEnd = Math.Min(pulseEnd, endUs);
                int clampedDur = (int)Math.Round(overlapEnd - overlapStart);
                if (clampedDur > 0)
                {
                    croppedAlternating.Add(clampedDur);
                }
            }

            if (croppedAlternating.Count == 0)
                throw new InvalidOperationException("Crop range produces no pulses.");

            string newPath = GetNextVersionedFilePath(sourceFilePath, customName, directory);
            string baseName = Path.GetFileNameWithoutExtension(newPath);

            return ExportFlipperSubFileFromAlternating(
                croppedAlternating,
                sub.FrequencyMHz,
                repeats: 1,
                customName: baseName,
                directory: Path.GetDirectoryName(newPath),
                isFsk: sub.IsFsk,
                fskDeviationKHz: sub.FskDeviationKHz,
                invertFsk: sub.InvertFsk);
        }

        /// <summary>
        /// Deletes a time range [deleteStartMs, deleteEndMs] from a Flipper Zero .sub file.
        /// </summary>
        public static string DeleteFlipperSubSection(
            string sourceFilePath,
            double deleteStartMs,
            double deleteEndMs,
            string? customName = null,
            string? directory = null)
        {
            var sub = ImportFlipperSubFile(sourceFilePath);
            if (deleteStartMs > deleteEndMs)
                (deleteStartMs, deleteEndMs) = (deleteEndMs, deleteStartMs);

            double cutStartUs = Math.Max(0.0, deleteStartMs * 1000.0);
            double cutEndUs = Math.Max(cutStartUs, deleteEndMs * 1000.0);

            var remainingAlternating = new List<int>();
            double currentUs = 0;
            for (int i = 0; i < sub.AlternatingTimingsUs.Length; i++)
            {
                int dur = sub.AlternatingTimingsUs[i];
                double pulseStart = currentUs;
                double pulseEnd = currentUs + dur;
                currentUs = pulseEnd;

                if (pulseEnd <= cutStartUs || pulseStart >= cutEndUs)
                {
                    remainingAlternating.Add(dur);
                }
                else
                {
                    if (pulseStart < cutStartUs)
                    {
                        int beforeDur = (int)Math.Round(cutStartUs - pulseStart);
                        if (beforeDur > 0) remainingAlternating.Add(beforeDur);
                    }
                    if (pulseEnd > cutEndUs)
                    {
                        int afterDur = (int)Math.Round(pulseEnd - cutEndUs);
                        if (afterDur > 0) remainingAlternating.Add(afterDur);
                    }
                }
            }

            if (remainingAlternating.Count == 0)
                throw new InvalidOperationException("Deleting this section leaves no pulses.");

            string newPath = GetNextVersionedFilePath(sourceFilePath, customName, directory);
            string baseName = Path.GetFileNameWithoutExtension(newPath);

            return ExportFlipperSubFileFromAlternating(
                remainingAlternating,
                sub.FrequencyMHz,
                repeats: 1,
                customName: baseName,
                directory: Path.GetDirectoryName(newPath),
                isFsk: sub.IsFsk,
                fskDeviationKHz: sub.FskDeviationKHz,
                invertFsk: sub.InvertFsk);
        }

        /// <summary>
        /// Saves raw interleaved signed 8-bit I/Q bytes (.cs8) and a JSON metadata sidecar.
        /// </summary>
        public static string SaveRawIqCapture(
            ReadOnlySpan<byte> rawIqBytes,
            double centerFrequencyMHz,
            double sampleRateMHz,
            string? customName = null,
            string? directory = null,
            CaptureDsoSettings? tuning = null,
            CaptureSnapshotSource? source = null,
            string? description = null)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            double tunedMHz = centerFrequencyMHz + (tuning?.FrequencyOffsetKHz ?? 0.0) / 1000.0;
            string safeName = string.IsNullOrWhiteSpace(customName)
                ? $"capture_{tunedMHz:F2}MHz_{sampleRateMHz:F1}MSPS_{DateTime.Now:yyyyMMdd_HHmmss}"
                : StripCaptureExtension(customName);

            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            string cs8Path = Path.Combine(targetDir, safeName + ".cs8");
            string metaPath = cs8Path + ".json";

            using (var fs = new FileStream(cs8Path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(rawIqBytes);
            }

            var meta = new CaptureMetadata
            {
                FileName = Path.GetFileName(cs8Path),
                CenterFrequencyMHz = centerFrequencyMHz,
                SampleRateMHz = sampleRateMHz,
                SampleCount = rawIqBytes.Length / 2,
                CapturedAtUtc = DateTime.UtcNow,
                Description = description ?? $"{centerFrequencyMHz:F3} MHz @ {sampleRateMHz:F2} MSPS",
                Tuning = tuning,
                Source = source
            };

            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata));
            return cs8Path;
        }

        /// <summary>
        /// Loads a raw HackRF I/Q (.cs8 / .iq) capture file and its metadata sidecar if available.
        /// By default loads the entire capture buffer so all bursts across the file are processed and decoded.
        /// </summary>
        public static (byte[] RawIqBytes, CaptureMetadata Metadata) LoadRawIqCapture(string filePath, int? maxSamples = null)
        {
            var meta = TryLoadMetadata(filePath);
            byte[] rawBytes;

            var fi = new FileInfo(filePath);
            long fileLength = fi.Exists ? fi.Length : 0;

            if (maxSamples.HasValue && maxSamples.Value > 0 && fileLength > (maxSamples.Value * 2L))
            {
                int bytesToRead = maxSamples.Value * 2;
                rawBytes = new byte[bytesToRead];
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    int read = fs.Read(rawBytes, totalRead, bytesToRead - totalRead);
                    if (read <= 0) break;
                    totalRead += read;
                }
            }
            else
            {
                rawBytes = File.ReadAllBytes(filePath);
            }

            meta ??= new CaptureMetadata
            {
                FileName = Path.GetFileName(filePath),
                CenterFrequencyMHz = 315.0,
                SampleRateMHz = 8.0,
                SampleCount = (int)(fileLength / 2)
            };

            return (rawBytes, meta);
        }

        /// <summary>
        /// Reads a random-access time slice [startTimeMs .. startTimeMs + durationMs] from a .cs8 / .iq file.
        /// Uses FileShare.ReadWrite so it works even while RawCaptureRecorder is actively writing to the file.
        /// </summary>
        /// <summary>Default largest slice <see cref="ReadRawIqSlice"/> reads (1 s at 8 MSPS).</summary>
        public const long DefaultMaxSliceSamples = 8_000_000;

        public static byte[] ReadRawIqSlice(
            string filePath,
            double startTimeMs,
            double durationMs,
            double fallbackCenterFreqMHz,
            double fallbackSampleRateMHz,
            out CaptureMetadata metadata,
            out double actualStartTimeMs,
            out double totalFileDurationMs,
            long maxWindowSamples = DefaultMaxSliceSamples)
        {
            var meta = TryLoadMetadata(filePath);
            var fi = new FileInfo(filePath);
            long fileLength = fi.Exists ? (fi.Length & ~1L) : 0; // Align to 2-byte I/Q pair boundary
            long totalSamples = fileLength / 2;

            double sampleRateMHz = meta?.SampleRateMHz > 0 ? meta.SampleRateMHz : (fallbackSampleRateMHz > 0 ? fallbackSampleRateMHz : 8.0);
            double centerFreqMHz = meta?.CenterFrequencyMHz > 0 ? meta.CenterFrequencyMHz : (fallbackCenterFreqMHz > 0 ? fallbackCenterFreqMHz : 315.0);
            double samplesPerMs = sampleRateMHz * 1000.0;

            totalFileDurationMs = samplesPerMs > 0 ? Math.Round(totalSamples / samplesPerMs, 2) : 0;

            metadata = meta ?? new CaptureMetadata
            {
                FileName = Path.GetFileName(filePath),
                CenterFrequencyMHz = centerFreqMHz,
                SampleRateMHz = sampleRateMHz,
                SampleCount = (int)Math.Min(int.MaxValue, totalSamples)
            };

            if (totalSamples <= 0 || !fi.Exists)
            {
                actualStartTimeMs = 0;
                return Array.Empty<byte>();
            }

            long requestedWindowSamples = (long)Math.Clamp(Math.Round(Math.Max(1.0, durationMs) * samplesPerMs), 1024, Math.Max(1024, maxWindowSamples));
            long actualWindowSamples = Math.Min(totalSamples, requestedWindowSamples);

            long maxStartSample = Math.Max(0, totalSamples - actualWindowSamples);
            long startSample = (long)Math.Clamp(Math.Round(Math.Max(0.0, startTimeMs) * samplesPerMs), 0, maxStartSample);

            actualStartTimeMs = samplesPerMs > 0 ? Math.Round(startSample / samplesPerMs, 2) : 0;

            int bytesToRead = (int)(actualWindowSamples * 2);
            long byteOffset = startSample * 2;

            byte[] buffer = new byte[bytesToRead];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (byteOffset > 0 && byteOffset < fs.Length)
            {
                fs.Seek(byteOffset, SeekOrigin.Begin);
            }

            int totalRead = 0;
            while (totalRead < bytesToRead)
            {
                int read = fs.Read(buffer, totalRead, bytesToRead - totalRead);
                if (read <= 0) break;
                totalRead += read;
            }

            totalRead &= ~1; // Ensure even byte count (complete I/Q pairs)
            if (totalRead < bytesToRead)
            {
                return buffer[..totalRead];
            }

            return buffer;
        }

        /// <summary>
        /// Builds a fast Audacity-style low-resolution RF envelope activity time series across an entire .cs8 / .iq capture.
        /// Computes both Peak dB (using 32-sample micro-windows so narrow OOK pulses stand out clearly) and Noise Floor dB per bucket,
        /// and automatically identifies high-SNR burst activity markers.
        /// </summary>
        public static Task<CaptureTimelineOverview> BuildTimelineOverviewAsync(
            string filePath,
            int bucketCount = 600,
            double? fallbackCenterFreqMHz = null,
            double? fallbackSampleRateMHz = null,
            double? triggerThresholdDb = null,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                var meta = TryLoadMetadata(filePath);
                var fi = new FileInfo(filePath);
                long fileLength = fi.Exists ? (fi.Length & ~1L) : 0;
                long totalSamples = fileLength / 2;

                double sampleRateMHz = meta?.SampleRateMHz > 0
                    ? meta.SampleRateMHz
                    : (fallbackSampleRateMHz > 0 ? fallbackSampleRateMHz.Value : 8.0);
                double centerFreqMHz = meta?.CenterFrequencyMHz > 0
                    ? meta.CenterFrequencyMHz
                    : (fallbackCenterFreqMHz > 0 ? fallbackCenterFreqMHz.Value : 315.0);

                double samplesPerMs = sampleRateMHz * 1000.0;
                double totalDurationMs = samplesPerMs > 0 ? Math.Round(totalSamples / samplesPerMs, 2) : 0;

                var overview = new CaptureTimelineOverview
                {
                    FilePath = filePath,
                    FileName = Path.GetFileName(filePath),
                    CenterFrequencyMHz = centerFreqMHz,
                    SampleRateMHz = sampleRateMHz,
                    TotalSamples = totalSamples,
                    TotalDurationMs = totalDurationMs
                };

                if (totalSamples <= 0 || !fi.Exists)
                {
                    return overview;
                }

                int actualBuckets = (int)Math.Clamp(totalSamples / 32, 16, Math.Clamp(bucketCount, 64, 1200));
                var buckets = new CaptureTimelineBucket[actualBuckets];
                var rawPeakDb = new float[actualBuckets];
                var rawNoiseDb = new float[actualBuckets];
                var minWinDb = new float[actualBuckets];
                var sumWinDb = new float[actualBuckets];
                var winCount = new int[actualBuckets];
                var bucketFreqs = new List<float>[actualBuckets];
                var rawFreqDevKHz = new float[actualBuckets];

                for (int i = 0; i < actualBuckets; i++)
                {
                    rawPeakDb[i] = -20f;
                    minWinDb[i] = 120f;
                    bucketFreqs[i] = new List<float>(16);
                }

                const int chunkSize = 256 * 1024;
                byte[] rentedBytes = ArrayPool<byte>.Shared.Rent(chunkSize);

                // Evaluate 32-sample micro-windows (~4 µs at 8 MSPS) across the entire capture buffer.
                // Step stride adapts to file size so even 500MB captures scan in <150 ms while
                // guaranteeing every RF pulse (typically 300+ µs = 2400+ samples) is caught with full peak power.
                const int microWin = 32;
                int sampleStride = Math.Clamp((int)(totalSamples / (actualBuckets * 128)), microWin, 128);

                try
                {
                    using var fs = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: chunkSize,
                        FileOptions.SequentialScan);

                    long totalSamplesRead = 0;
                    int readBytes;
                    while ((readBytes = fs.Read(rentedBytes, 0, chunkSize)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int samplesInChunk = readBytes / 2;
                        if (samplesInChunk < microWin) break;

                        // Quick block mean for DC offset removal
                        long sumI = 0, sumQ = 0;
                        int dcStep = Math.Max(1, samplesInChunk / 1024);
                        int dcCount = 0;
                        for (int s = 0; s < samplesInChunk; s += dcStep)
                        {
                            sumI += (sbyte)rentedBytes[2 * s];
                            sumQ += (sbyte)rentedBytes[2 * s + 1];
                            dcCount++;
                        }
                        float meanI = dcCount > 0 ? (float)sumI / dcCount : 0f;
                        float meanQ = dcCount > 0 ? (float)sumQ / dcCount : 0f;

                        int limit = samplesInChunk - microWin;
                        for (int s = 0; s <= limit; s += sampleStride)
                        {
                            long globalSample = totalSamplesRead + s;
                            int b = (int)Math.Clamp((globalSample * actualBuckets) / totalSamples, 0, actualBuckets - 1);

                            float sumPower = 0f;
                            float sumRe = 0f;
                            float sumIm = 0f;
                            float prevDi = (sbyte)rentedBytes[2 * s] - meanI;
                            float prevDq = (sbyte)rentedBytes[2 * s + 1] - meanQ;
                            sumPower += (prevDi * prevDi) + (prevDq * prevDq);

                            for (int j = 1; j < microWin; j++)
                            {
                                int idx = s + j;
                                float di = (sbyte)rentedBytes[2 * idx] - meanI;
                                float dq = (sbyte)rentedBytes[2 * idx + 1] - meanQ;
                                sumPower += (di * di) + (dq * dq);

                                sumRe += (di * prevDi) + (dq * prevDq);
                                sumIm += (dq * prevDi) - (di * prevDq);

                                prevDi = di;
                                prevDq = dq;
                            }
                            float meanPower = sumPower / microWin;
                            float db = 10f * MathF.Log10(meanPower + 1e-6f) + 20f;

                            if (db > rawPeakDb[b]) rawPeakDb[b] = db;
                            if (db < minWinDb[b]) minWinDb[b] = db;
                            sumWinDb[b] += db;
                            winCount[b]++;

                            // Instantaneous frequency discriminator for coherent RF carrier windows
                            float dotMag = MathF.Sqrt((sumRe * sumRe) + (sumIm * sumIm));
                            float coherence = dotMag / (sumPower + 1e-6f);
                            if (coherence >= 0.70f && db >= 12.0f)
                            {
                                float phaseDiff = MathF.Atan2(sumIm, sumRe);
                                float instFreqKHz = (phaseDiff / (2.0f * MathF.PI)) * (float)(sampleRateMHz * 1000.0);
                                if (MathF.Abs(instFreqKHz) <= (float)(sampleRateMHz * 250.0))
                                {
                                    bucketFreqs[b].Add(instFreqKHz);
                                }
                            }
                        }

                        totalSamplesRead += samplesInChunk;
                    }

                    for (int b = 0; b < actualBuckets; b++)
                    {
                        if (winCount[b] > 0)
                        {
                            float avgDb = sumWinDb[b] / winCount[b];
                            float estNoiseDb = (minWinDb[b] * 0.45f) + (avgDb * 0.55f);
                            rawPeakDb[b] = MathF.Round(Math.Clamp(rawPeakDb[b], 0f, 95f), 1);
                            rawNoiseDb[b] = MathF.Round(Math.Clamp(estNoiseDb, 0f, rawPeakDb[b]), 1);

                            if (bucketFreqs[b].Count >= 4)
                            {
                                var freqs = bucketFreqs[b];
                                freqs.Sort();
                                float fLow = freqs[(int)(freqs.Count * 0.20)];
                                float fHigh = freqs[(int)(freqs.Count * 0.80)];
                                float dev = (fHigh - fLow) * 0.5f;
                                if (dev >= 8.0f && dev <= (float)(sampleRateMHz * 150.0))
                                {
                                    rawFreqDevKHz[b] = MathF.Round(dev, 1);
                                }
                            }
                        }
                        else
                        {
                            rawPeakDb[b] = 10f;
                            rawNoiseDb[b] = 10f;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedBytes);
                }

                // Compute global baseline noise floor (20th percentile to prevent long bursts from elevating baseline) and peak
                var sortedNoise = (float[])rawNoiseDb.Clone();
                Array.Sort(sortedNoise);
                int noiseIdx = Math.Clamp(sortedNoise.Length / 5, 0, sortedNoise.Length - 1);
                double baselineNoiseDb = Math.Round(sortedNoise[noiseIdx], 1);
                double maxPeakDb = Math.Round(rawPeakDb.Max(), 1);

                double dynamicRange = Math.Max(0, maxPeakDb - baselineNoiseDb);
                double autoTriggerDb = dynamicRange >= 8.0
                    ? Math.Round(baselineNoiseDb + Math.Max(7.5, dynamicRange * 0.42), 1)
                    : Math.Round(baselineNoiseDb + Math.Max(1.6, dynamicRange * 0.45), 1);

                double effectiveTriggerDb = triggerThresholdDb ?? autoTriggerDb;

                float maxDevFound = rawFreqDevKHz.Length > 0 ? rawFreqDevKHz.Max() : 0f;
                bool hasFskActivity = maxDevFound >= 16.0f;

                overview.BaselineNoiseFloorDb = baselineNoiseDb;
                overview.MaxPeakDb = Math.Max(baselineNoiseDb + (dynamicRange > 3.0 ? dynamicRange : 10.0), maxPeakDb);
                overview.SuggestedTriggerDb = effectiveTriggerDb;
                overview.MaxFreqDevKHz = Math.Round(maxDevFound, 1);
                overview.HasFskActivity = hasFskActivity;

                double bucketDurationMs = actualBuckets > 0 ? totalDurationMs / actualBuckets : 1.0;

                for (int b = 0; b < actualBuckets; b++)
                {
                    double tMs = Math.Round(b * bucketDurationMs, 2);
                    bool trigPower = rawPeakDb[b] >= effectiveTriggerDb && (rawPeakDb[b] - baselineNoiseDb) >= Math.Min(6.5, Math.Max(1.6, dynamicRange * 0.40));
                    bool trigFsk = rawFreqDevKHz[b] >= 8.0f && (rawPeakDb[b] - baselineNoiseDb) >= 0.8;
                    bool trig = trigPower || trigFsk;
                    buckets[b] = new CaptureTimelineBucket(tMs, rawPeakDb[b], rawNoiseDb[b], trig, rawFreqDevKHz[b]);
                }

                overview.Buckets = buckets;

                // Group triggered buckets into contiguous activity markers (merging gaps <= 25 ms)
                double mergeGapMs = Math.Max(25.0, bucketDurationMs * 2.5);
                CaptureTimelineMarker? activeMarker = null;

                for (int b = 0; b < actualBuckets; b++)
                {
                    if (!buckets[b].Triggered)
                        continue;

                    double bStartMs = buckets[b].TimeMs;
                    double bEndMs = bStartMs + bucketDurationMs;

                    if (activeMarker != null && (bStartMs - (activeMarker.TimeMs + activeMarker.DurationMs)) <= mergeGapMs)
                    {
                        activeMarker.DurationMs = Math.Round(bEndMs - activeMarker.TimeMs, 1);
                        if (buckets[b].PeakDb > activeMarker.PeakDb)
                        {
                            activeMarker.PeakDb = buckets[b].PeakDb;
                        }
                        if (buckets[b].FreqDevKHz >= 8.0f && !activeMarker.Label.Contains("FSK", StringComparison.OrdinalIgnoreCase))
                        {
                            activeMarker.Label = $"FSK Activity (±{buckets[b].FreqDevKHz:F0} kHz)";
                        }
                    }
                    else
                    {
                        bool isFskBurst = buckets[b].FreqDevKHz >= 8.0f;
                        activeMarker = new CaptureTimelineMarker
                        {
                            TimeMs = Math.Round(bStartMs, 1),
                            DurationMs = Math.Round(bucketDurationMs, 1),
                            PeakDb = buckets[b].PeakDb,
                            IsDecoded = false,
                            Label = isFskBurst
                                ? $"FSK Activity (±{buckets[b].FreqDevKHz:F0} kHz)"
                                : $"RF Activity ({buckets[b].PeakDb:F0} dB)"
                        };
                        overview.Markers.Add(activeMarker);
                    }
                }

                return overview;
            }, ct);
        }

        public static string FormatFileSize(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";
            if (bytes < 1024 * 1024)
                return $"{(bytes / 1024.0):F1} KB";
            if (bytes < 1024L * 1024 * 1024)
                return $"{(bytes / (1024.0 * 1024.0)):F1} MB";
            return $"{(bytes / (1024.0 * 1024.0 * 1024.0)):F2} GB";
        }

        /// <summary>
        /// Lists all saved .cs8/.iq and .sub files in the Captures directory with file sizes and display info.
        /// </summary>
        public static List<SavedCaptureInfo> ListSavedCapturesDetailed(string? directory = null)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            if (!Directory.Exists(targetDir))
                return new List<SavedCaptureInfo>();

            var list = new List<SavedCaptureInfo>();
            var files = Directory.EnumerateFiles(targetDir)
                .Where(f => f.EndsWith(".cs8", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".iq", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc);

            foreach (var file in files)
            {
                var fi = new FileInfo(file);
                long bytes = fi.Exists ? fi.Length : 0;
                string displaySize = FormatFileSize(bytes);
                string fileName = Path.GetFileName(file);
                var meta = TryLoadMetadata(file);

                string extra = "";
                if (meta != null && meta.DurationMs > 0)
                {
                    extra = $" ~{meta.DurationMs:F0}ms";
                }

                DateTime createdAt = (meta != null && meta.CapturedAtUtc != default)
                    ? meta.CapturedAtUtc.ToLocalTime()
                    : (fi.Exists ? (fi.CreationTime != default ? fi.CreationTime : fi.LastWriteTime) : DateTime.Now);

                list.Add(new SavedCaptureInfo
                {
                    FilePath = file,
                    FileName = fileName,
                    FileSizeBytes = bytes,
                    DisplaySize = displaySize,
                    DisplayText = $"{fileName} ({displaySize}{extra})",
                    Metadata = meta,
                    CreatedAt = createdAt
                });
            }

            return list;
        }

        /// <summary>
        /// Lists all saved .cs8/.iq and .sub file paths in the Captures directory.
        /// </summary>
        public static List<string> ListSavedCaptures(string? directory = null) =>
            ListSavedCapturesDetailed(directory).Select(c => c.FilePath).ToList();

        /// <summary>
        /// Exports pulse timings or a decoded packet to a Flipper Zero .sub file.
        /// Flipper Zero RAW_Data uses positive integers for HIGH (ON) durations in µs and negative integers for LOW (OFF) durations in µs.
        /// </summary>
        public static string ExportFlipperSubFile(
            ReadOnlySpan<PulseSymbol> pulses,
            double frequencyMHz,
            string? customName = null,
            string? directory = null,
            bool isFsk = false,
            double fskDeviationKHz = 0.0)
        {
            var signedTimings = new List<int>(pulses.Length);
            for (int i = 0; i < pulses.Length; i++)
            {
                int us = Math.Max(1, (int)Math.Round(pulses[i].DurationUs));
                signedTimings.Add(pulses[i].IsHigh ? us : -us);
            }
            return WriteFlipperSubFile(signedTimings, frequencyMHz, customName, directory, isFsk, fskDeviationKHz);
        }

        /// <summary>
        /// Saves or updates a JSON metadata sidecar for a Flipper Zero .sub file.
        /// </summary>
        public static string SaveSubMetadata(
            string subFilePath,
            double frequencyMHz,
            TcGeneratorMetadata generatorOptions,
            IReadOnlyList<int>? alternatingTimingsUs = null,
            string? description = null)
        {
            string metaPath = subFilePath + ".json";
            double durationMs = 0;
            int count = 0;
            if (alternatingTimingsUs != null)
            {
                long totalUs = 0;
                foreach (var t in alternatingTimingsUs) totalUs += t;
                durationMs = Math.Round(totalUs / 1000.0, 2);
                count = alternatingTimingsUs.Count;
            }

            var meta = new CaptureMetadata
            {
                FileName = Path.GetFileName(subFilePath),
                CenterFrequencyMHz = frequencyMHz,
                SampleRateMHz = 0,
                SampleCount = count,
                DurationMs = durationMs,
                CapturedAtUtc = DateTime.UtcNow,
                Description = description ?? (!string.IsNullOrEmpty(generatorOptions.PresetId) ? $"Generated {generatorOptions.PresetId} signal ({generatorOptions.CodeInput})" : "Exported sub signal"),
                GeneratorOptions = generatorOptions,
                // Overwriting a capture keeps the field layout it was tagged with
                FieldLayout = TryLoadMetadata(subFilePath)?.FieldLayout
            };

            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata));
            return metaPath;
        }

        /// <summary>
        /// Tags a capture with a protocol field layout name (null or blank clears it), creating a minimal sidecar
        /// when the capture has none. Returns false when the capture file does not exist or the sidecar can't be written.
        /// </summary>
        public static bool SetFieldLayout(string capturePath, string? layoutName)
        {
            if (string.IsNullOrWhiteSpace(capturePath) || !File.Exists(capturePath)) return false;
            try
            {
                var meta = TryLoadMetadata(capturePath);
                if (meta == null)
                {
                    meta = new CaptureMetadata
                    {
                        FileName = Path.GetFileName(capturePath),
                        CapturedAtUtc = File.GetCreationTimeUtc(capturePath)
                    };
                    if (capturePath.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                    {
                        var sub = ImportFlipperSubFile(capturePath);
                        meta.CenterFrequencyMHz = sub.FrequencyMHz;
                        meta.SampleRateMHz = 0; // as SaveSubMetadata: a .sub has no sample rate
                    }
                }
                meta.FieldLayout = string.IsNullOrWhiteSpace(layoutName) ? null : layoutName.Trim();
                File.WriteAllText(capturePath + ".json", JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata));
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Exports alternating [OFF_us, ON_us, OFF_us, ON_us...] timings (from Timings.cs or DecodedPacket.ReplayTimingsUs) to a Flipper Zero .sub file.
        /// Optionally writes a JSON metadata sidecar when generatorOptions is provided.
        /// </summary>
        public static string ExportFlipperSubFileFromAlternating(
            IReadOnlyList<int> alternatingTimingsUs,
            double frequencyMHz,
            int repeats = 3,
            string? customName = null,
            string? directory = null,
            bool isFsk = false,
            double fskDeviationKHz = 0.0,
            bool invertFsk = false,
            TcGeneratorMetadata? generatorOptions = null,
            string? description = null)
        {
            var signedTimings = BuildSignedSubTimings(alternatingTimingsUs, repeats, isFsk, invertFsk);
            string subPath = WriteFlipperSubFile(signedTimings, frequencyMHz, customName, directory, isFsk, fskDeviationKHz);
            if (generatorOptions != null)
            {
                // Inversion is baked into the saved timings, which are the source of truth everywhere else.
                // GeneratorOptions.InvertFsk is only the Signal Generator's recipe for rebuilding the signal in Edit.
                SaveSubMetadata(subPath, frequencyMHz, generatorOptions, alternatingTimingsUs, description);
            }
            return subPath;
        }

        private static string WriteFlipperSubFile(
            List<int> signedTimings,
            double frequencyMHz,
            string? customName,
            string? directory,
            bool isFsk = false,
            double fskDeviationKHz = 0.0)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            string safeName = string.IsNullOrWhiteSpace(customName)
                ? $"flipper_{frequencyMHz:F2}MHz_{DateTime.Now:yyyyMMdd_HHmmss}"
                : StripCaptureExtension(customName);

            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            string subPath = Path.Combine(targetDir, safeName + ".sub");
            long freqHz = (long)Math.Round(frequencyMHz * 1_000_000.0);

            string preset = "FuriHalSubGhzPresetOok650Async";
            if (isFsk)
            {
                preset = (fskDeviationKHz > 0 && fskDeviationKHz <= 12.0)
                    ? "FuriHalSubGhzPreset2FSKDev238Async"
                    : "FuriHalSubGhzPreset2FSKDev476Async";
            }

            var sb = new StringBuilder();
            sb.AppendLine("Filetype: Flipper SubGhz RAW File");
            sb.AppendLine("Version: 1");
            sb.AppendLine($"Frequency: {freqHz}");
            sb.AppendLine($"Preset: {preset}");
            sb.AppendLine("Protocol: RAW");

            // Flipper Zero conventions: up to 512 space-separated values per RAW_Data line
            const int maxPerLine = 512;
            for (int i = 0; i < signedTimings.Count; i += maxPerLine)
            {
                var chunk = signedTimings.Skip(i).Take(maxPerLine);
                sb.Append("RAW_Data: ");
                sb.AppendLine(string.Join(" ", chunk));
            }

            File.WriteAllText(subPath, sb.ToString());
            return subPath;
        }

        private static List<int> BuildSignedSubTimings(IReadOnlyList<int> alternatingTimingsUs, int repeats, bool isFsk, bool invertFsk)
        {
            var signedTimings = new List<int>(alternatingTimingsUs.Count * Math.Max(1, repeats));
            int total = Math.Max(1, repeats);
            // Between repeated frames keep one gap (the larger of trailing/leading), not both
            IReadOnlyList<int> repeatTimings = total > 1
                ? RadioSignal.Transmit.TxModulator.TrimTrailingGapForRepeat(alternatingTimingsUs.ToArray())
                : alternatingTimingsUs;
            for (int r = 0; r < total; r++)
            {
                var frame = r < total - 1 ? repeatTimings : alternatingTimingsUs;
                bool isOn = false;
                for (int i = 0; i < frame.Count; i++)
                {
                    int dur = frame[i];
                    if (dur > 0)
                    {
                        bool effectiveOn = isOn ^ (isFsk && invertFsk);
                        signedTimings.Add(effectiveOn ? dur : -dur);
                    }
                    isOn = !isOn;
                }
            }
            return signedTimings;
        }

        // --- Overwrite backups -------------------------------------------------------------------
        // Overwriting a capture keeps at most two backups in a .backup folder beside it:
        //   <name>.original<ext>  the capture before its first overwrite, kept for good
        //   <name>.prev<ext>      the version before the latest overwrite, used for a single undo
        // ListSavedCapturesDetailed only scans the top level, so backups never show in the library.

        public const string BackupDirectoryName = ".backup";

        public static (string OriginalPath, string PreviousPath) GetBackupPaths(string capturePath)
        {
            string dir = Path.Combine(Path.GetDirectoryName(capturePath) ?? DefaultCaptureDirectory, BackupDirectoryName);
            string baseName = Path.GetFileNameWithoutExtension(capturePath);
            string ext = Path.GetExtension(capturePath);
            return (Path.Combine(dir, $"{baseName}.original{ext}"), Path.Combine(dir, $"{baseName}.prev{ext}"));
        }

        public static bool HasOriginalBackup(string capturePath) => File.Exists(GetBackupPaths(capturePath).OriginalPath);

        public static bool HasPreviousBackup(string capturePath) => File.Exists(GetBackupPaths(capturePath).PreviousPath);

        /// <summary>
        /// Replaces an existing .sub file's timings in place, backing up the version it replaces.
        /// The old metadata sidecar is dropped because its Signal Generator recipe no longer describes the file;
        /// a new one is written when generatorOptions describes the new timings.
        /// </summary>
        public static string OverwriteFlipperSubFromAlternating(
            string subFilePath,
            IReadOnlyList<int> alternatingTimingsUs,
            double frequencyMHz,
            int repeats = 3,
            bool isFsk = false,
            double fskDeviationKHz = 0.0,
            bool invertFsk = false,
            TcGeneratorMetadata? generatorOptions = null,
            string? description = null)
        {
            if (!subFilePath.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only .sub files can be overwritten with synthesized timings.", nameof(subFilePath));
            if (!File.Exists(subFilePath))
                throw new FileNotFoundException("Capture file not found.", subFilePath);

            var (originalPath, previousPath) = GetBackupPaths(subFilePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            if (!File.Exists(originalPath))
                CopyCaptureWithSidecars(subFilePath, originalPath);
            CopyCaptureWithSidecars(subFilePath, previousPath);
            DeleteSidecars(subFilePath);

            var signedTimings = BuildSignedSubTimings(alternatingTimingsUs, repeats, isFsk, invertFsk);
            string subPath = WriteFlipperSubFile(signedTimings, frequencyMHz, Path.GetFileName(subFilePath), Path.GetDirectoryName(subFilePath), isFsk, fskDeviationKHz);
            if (generatorOptions != null)
            {
                SaveSubMetadata(subPath, frequencyMHz, generatorOptions, alternatingTimingsUs, description);
            }
            return subPath;
        }

        /// <summary>
        /// Swaps a capture with its .prev backup, so undoing twice puts the overwrite back.
        /// </summary>
        public static bool TryUndoLastOverwrite(string capturePath, out string error)
        {
            error = string.Empty;
            var (_, previousPath) = GetBackupPaths(capturePath);
            if (!File.Exists(capturePath) || !File.Exists(previousPath))
            {
                error = "No previous version to restore.";
                return false;
            }

            string swapPath = Path.Combine(Path.GetDirectoryName(previousPath)!,
                $"{Path.GetFileNameWithoutExtension(capturePath)}.swap{Path.GetExtension(capturePath)}");
            try
            {
                CopyCaptureWithSidecars(capturePath, swapPath);
                CopyCaptureWithSidecars(previousPath, capturePath);
                CopyCaptureWithSidecars(swapPath, previousPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                DeleteCaptureFiles(swapPath);
            }
        }

        /// <summary>
        /// Puts the capture back to how it was before its first overwrite. The replaced version goes to .prev,
        /// so the restore itself can be undone, and the .original backup is kept.
        /// </summary>
        public static bool TryRestoreOriginal(string capturePath, out string error)
        {
            error = string.Empty;
            var (originalPath, previousPath) = GetBackupPaths(capturePath);
            if (!File.Exists(originalPath))
            {
                error = "No original version is preserved for this capture.";
                return false;
            }

            try
            {
                if (File.Exists(capturePath))
                    CopyCaptureWithSidecars(capturePath, previousPath);
                CopyCaptureWithSidecars(originalPath, capturePath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Swaps a capture with its .prev backup. Restoring the previous version again swaps it back.
        /// </summary>
        public static bool TryRestorePrevious(string capturePath, out string error) => TryUndoLastOverwrite(capturePath, out error);

        /// <summary>Deletes one overwrite backup (and its sidecars) of a capture. Returns whether the backup existed.</summary>
        public static bool DeleteBackup(string capturePath, CaptureBackupKind kind)
        {
            var (originalPath, previousPath) = GetBackupPaths(capturePath);
            return DeleteCaptureFiles(kind == CaptureBackupKind.Original ? originalPath : previousPath);
        }

        /// <summary>Lists the sidecar files that exist beside a capture.</summary>
        public static IReadOnlyList<CaptureSidecarInfo> GetSidecars(string capturePath)
        {
            var list = new List<CaptureSidecarInfo>();
            bool first = true;
            foreach (var (sidecar, _) in SidecarPairs(capturePath, capturePath))
            {
                var fi = new FileInfo(sidecar);
                if (fi.Exists)
                    list.Add(new CaptureSidecarInfo(sidecar, first ? "Metadata" : "Legacy metadata", fi.Length, fi.LastWriteTime));
                first = false;
            }
            return list;
        }

        /// <summary>Every file that belongs to a capture: the capture, its sidecars, and its backups with their sidecars.</summary>
        public static IReadOnlyList<string> GetAllCaptureFiles(string capturePath)
        {
            var files = new List<string>();
            if (File.Exists(capturePath))
                files.Add(capturePath);
            files.AddRange(GetSidecars(capturePath).Select(s => s.FilePath));
            var (originalPath, previousPath) = GetBackupPaths(capturePath);
            foreach (var backup in new[] { originalPath, previousPath })
            {
                if (File.Exists(backup))
                    files.Add(backup);
                files.AddRange(GetSidecars(backup).Select(s => s.FilePath));
            }
            return files;
        }

        /// <summary>Describes the .original and .prev backups of a capture, so a restore can be chosen knowingly.</summary>
        public static CaptureBackupInfo GetBackupInfo(string capturePath)
        {
            var (originalPath, previousPath) = GetBackupPaths(capturePath);
            return new CaptureBackupInfo
            {
                Original = DescribeBackup(CaptureBackupKind.Original, originalPath),
                Previous = DescribeBackup(CaptureBackupKind.Previous, previousPath)
            };
        }

        private static CaptureBackupVersion DescribeBackup(CaptureBackupKind kind, string path)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return new CaptureBackupVersion { Kind = kind, FilePath = path };

            return new CaptureBackupVersion
            {
                Kind = kind,
                FilePath = path,
                Exists = true,
                SizeBytes = fi.Length,
                LastModified = fi.LastWriteTime,
                Metadata = TryLoadMetadata(path),
                Sidecars = GetSidecars(path),
                Summary = SummarizeCaptureContent(path)
            };
        }

        /// <summary>A one-line description of a capture's content: for .sub the protocol, frequency and pulse count.</summary>
        public static string SummarizeCaptureContent(string path)
        {
            try
            {
                if (path.EndsWith(".sub", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = ImportFlipperSubFile(path);
                    string kind = sub.IsFsk ? "FSK" : "OOK";
                    string body = sub.KeyValue.HasValue
                        ? $"key 0x{sub.KeyValue.Value:X} ({sub.BitLength} bit)"
                        : $"{sub.AlternatingTimingsUs.Length / 2:N0} pulses";
                    return $"{sub.Protocol} {kind} · {sub.FrequencyMHz:F2} MHz · {body}";
                }

                var meta = TryLoadMetadata(path);
                if (meta != null)
                    return $"{meta.CenterFrequencyMHz:F2} MHz · {meta.SampleRateMHz:0.###} MSPS · {meta.DurationMs:F0} ms";
            }
            catch
            {
                // A summary is best-effort; an unreadable file just shows no summary
            }
            return string.Empty;
        }

        private static void MoveBackups(string oldCapturePath, string newCapturePath)
        {
            var (oldOriginal, oldPrevious) = GetBackupPaths(oldCapturePath);
            var (newOriginal, newPrevious) = GetBackupPaths(newCapturePath);
            MoveCaptureWithSidecars(oldOriginal, newOriginal);
            MoveCaptureWithSidecars(oldPrevious, newPrevious);
        }

        private static void DeleteBackups(string capturePath)
        {
            var (originalPath, previousPath) = GetBackupPaths(capturePath);
            DeleteCaptureFiles(originalPath);
            DeleteCaptureFiles(previousPath);
        }

        // A capture's sidecar is either <file>.json or <name>.json; each maps to the same form on the destination.
        private static IEnumerable<(string Source, string Destination)> SidecarPairs(string sourcePath, string destinationPath)
        {
            yield return (sourcePath + ".json", destinationPath + ".json");
            string altSource = Path.ChangeExtension(sourcePath, ".json");
            if (!string.Equals(altSource, sourcePath + ".json", StringComparison.OrdinalIgnoreCase))
                yield return (altSource, Path.ChangeExtension(destinationPath, ".json"));
        }

        private static void CopyCaptureWithSidecars(string sourcePath, string destinationPath)
        {
            File.Copy(sourcePath, destinationPath, overwrite: true);
            foreach (var (src, dst) in SidecarPairs(sourcePath, destinationPath))
            {
                if (File.Exists(src))
                    File.Copy(src, dst, overwrite: true);
                else if (File.Exists(dst))
                    File.Delete(dst);
            }
        }

        private static void MoveCaptureWithSidecars(string sourcePath, string destinationPath)
        {
            if (!File.Exists(sourcePath))
                return;
            DeleteCaptureFiles(destinationPath);
            File.Move(sourcePath, destinationPath);
            foreach (var (src, dst) in SidecarPairs(sourcePath, destinationPath))
            {
                if (File.Exists(src))
                    File.Move(src, dst);
            }
        }

        private static void DeleteSidecars(string capturePath)
        {
            foreach (var (sidecar, _) in SidecarPairs(capturePath, capturePath))
            {
                if (File.Exists(sidecar))
                    File.Delete(sidecar);
            }
        }

        private static bool DeleteCaptureFiles(string capturePath)
        {
            bool deleted = false;
            if (File.Exists(capturePath))
            {
                try { File.Delete(capturePath); deleted = true; } catch { }
            }
            foreach (var (sidecar, _) in SidecarPairs(capturePath, capturePath))
            {
                if (File.Exists(sidecar))
                {
                    try { File.Delete(sidecar); } catch { }
                }
            }
            return deleted;
        }

        /// <summary>
        /// Parses a Flipper Zero .sub file (supports both Protocol: RAW with RAW_Data lines and Protocol: CAME/Princeton/Nice FLO with Key lines).
        /// </summary>
        public static FlipperSubData ImportFlipperSubFile(string filePath)
        {
            string[] lines = File.ReadAllLines(filePath);
            var result = ParseFlipperSubContent(lines);

            // Flipper presets only encode 2.38 or 47.6 kHz deviation, so a file saved by the Signal Generator
            // at any other deviation would come back wrong. Prefer the exact value from its metadata sidecar.
            if (result.IsFsk && TryLoadMetadata(filePath)?.GeneratorOptions is { IsFsk: true, FskDeviationKHz: > 0 } opts)
            {
                result.FskDeviationKHz = opts.FskDeviationKHz;
            }

            return result;
        }

        public static FlipperSubData ParseFlipperSubContent(IEnumerable<string> lines)
        {
            var result = new FlipperSubData();
            var signedRaw = new List<int>();

            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string key = line[..colonIdx].Trim();
                string val = line[(colonIdx + 1)..].Trim();

                if (key.Equals("Frequency", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long freqHz))
                {
                    result.FrequencyMHz = freqHz / 1_000_000.0;
                }
                else if (key.Equals("Preset", StringComparison.OrdinalIgnoreCase))
                {
                    result.Preset = val;
                    if (val.Contains("2FSK", StringComparison.OrdinalIgnoreCase) ||
                        val.Contains("FSK", StringComparison.OrdinalIgnoreCase))
                    {
                        result.IsFsk = true;
                        if (val.Contains("238", StringComparison.OrdinalIgnoreCase))
                            result.FskDeviationKHz = 12.0; // Use >= 12 kHz for crisp synthetic visualization at 500 kSPS decimated rate
                        else if (val.Contains("476", StringComparison.OrdinalIgnoreCase))
                            result.FskDeviationKHz = 47.6;
                        else
                            result.FskDeviationKHz = 25.0;
                    }
                }
                else if (key.Equals("Protocol", StringComparison.OrdinalIgnoreCase))
                {
                    result.Protocol = val;
                }
                else if (key.Equals("Bit", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits))
                {
                    result.BitLength = bits;
                }
                else if (key.Equals("Key", StringComparison.OrdinalIgnoreCase))
                {
                    string hexClean = val.Replace(" ", "").Replace("0x", "", StringComparison.OrdinalIgnoreCase);
                    if (ulong.TryParse(hexClean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong keyVal))
                    {
                        result.KeyValue = keyVal;
                    }
                }
                else if (key.Equals("RAW_Data", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = val.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var p in parts)
                    {
                        if (int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dur) && dur != 0)
                        {
                            signedRaw.Add(dur);
                        }
                    }
                }
            }

            if (signedRaw.Count > 0)
            {
                // Convert signed Flipper timings (+ON, -OFF) to alternating [OFF, ON, OFF, ON...]
                var alt = new List<int>(signedRaw.Count + 2);
                bool expectingOn = false;

                foreach (int v in signedRaw)
                {
                    bool isOn = v > 0;
                    int absDur = Math.Abs(v);
                    if (isOn == expectingOn)
                    {
                        alt.Add(absDur);
                        expectingOn = !expectingOn;
                    }
                    else if (alt.Count == 0 && isOn)
                    {
                        // Starts with ON pulse -> insert leading 0us silence first so index 0 is OFF
                        alt.Add(0);
                        alt.Add(absDur);
                        expectingOn = false;
                    }
                    else if (alt.Count > 0)
                    {
                        // Two consecutive pulses of the same polarity -> merge them
                        alt[^1] += absDur;
                    }
                }

                result.AlternatingTimingsUs = alt.ToArray();
            }
            else if (result.KeyValue.HasValue)
            {
                // Synthesize timings from Flipper Key file
                int code = (int)(result.KeyValue.Value & 0xFFFFFFFF);
                if (result.Protocol.Contains("CAME", StringComparison.OrdinalIgnoreCase))
                {
                    result.AlternatingTimingsUs = Timings.GenerateCameTimings(code).ToArray();
                }
                else if (result.Protocol.Contains("Princeton", StringComparison.OrdinalIgnoreCase))
                {
                    result.AlternatingTimingsUs = Timings.GeneratePrincetonTimings(code).ToArray();
                }
                else if (result.Protocol.Contains("Nice", StringComparison.OrdinalIgnoreCase))
                {
                    result.AlternatingTimingsUs = Timings.GenerateNiceFloTimings(code, result.BitLength > 0 ? result.BitLength : 12).ToArray();
                }
                else
                {
                    result.AlternatingTimingsUs = Timings.GenerateCameTimings(code).ToArray();
                }
            }

            return result;
        }

        /// <summary>
        /// Synthesizes a realistic HackRF signed 8-bit I/Q buffer from alternating [OFF_us, ON_us, OFF_us, ON_us...] pulse timings.
        /// Includes configurable RF carrier offset, repeat count, lead-in/out silence, and AWGN thermal noise floor.
        /// </summary>
        public static byte[] SynthesizeRawIqBurst(
            IReadOnlyList<int> alternatingTimingsUs,
            double sampleRateMHz = 8.0,
            double carrierOffsetKHz = 25.0,
            double signalAmplitude = 95.0,
            double noiseStdDev = 2.5,
            int repeats = 3,
            double leadInMs = 0.0,
            double leadOutMs = 0.0)
        {
            double sampleRateHz = sampleRateMHz * 1_000_000.0;
            long singleFrameUs = 0;
            for (int i = 0; i < alternatingTimingsUs.Count; i++)
                singleFrameUs += Math.Max(0, alternatingTimingsUs[i]);

            double totalDurationSec = (leadInMs + leadOutMs) * 1e-3 + (singleFrameUs * Math.Max(1, repeats)) * 1e-6;
            // Clamp synthetic buffer to reasonable size (e.g. max 8M samples / 1 second at 8 MSPS)
            int totalSamples = (int)Math.Clamp(Math.Round(totalDurationSec * sampleRateHz), 16384, 8_000_000);
            var rawBytes = new byte[totalSamples * 2];

            // Build boolean ON/OFF mask per sample
            var onMask = new bool[totalSamples];
            int currentSample = (int)Math.Round((leadInMs * 1e-3) * sampleRateHz);

            for (int r = 0; r < Math.Max(1, repeats); r++)
            {
                bool isOn = false;
                for (int i = 0; i < alternatingTimingsUs.Count; i++)
                {
                    int pulseSamples = (int)Math.Round((alternatingTimingsUs[i] * 1e-6) * sampleRateHz);
                    if (isOn && pulseSamples > 0)
                    {
                        int end = Math.Min(totalSamples, currentSample + pulseSamples);
                        for (int s = Math.Max(0, currentSample); s < end; s++)
                            onMask[s] = true;
                    }
                    currentSample += pulseSamples;
                    isOn = !isOn;
                }
            }

            double omega = 2.0 * Math.PI * (carrierOffsetKHz * 1000.0) / sampleRateHz;
            var rng = new Random(42);

            for (int n = 0; n < totalSamples; n++)
            {
                // Box-Muller / fast uniform-sum Gaussian noise approximation
                double nI = ((rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 1.414) * noiseStdDev;
                double nQ = ((rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 1.414) * noiseStdDev;

                if (onMask[n])
                {
                    double phase = omega * n;
                    var (sin, cos) = Math.SinCos(phase);
                    nI += signalAmplitude * cos;
                    nQ += signalAmplitude * sin;
                }

                sbyte iByte = (sbyte)Math.Clamp((int)Math.Round(nI), -127, 127);
                sbyte qByte = (sbyte)Math.Clamp((int)Math.Round(nQ), -127, 127);
                rawBytes[2 * n] = unchecked((byte)iByte);
                rawBytes[2 * n + 1] = unchecked((byte)qByte);
            }

            return rawBytes;
        }

        /// <summary>
        /// Synthesizes a realistic continuous-phase 2-FSK / GFSK HackRF signed 8-bit I/Q buffer from alternating [Space_us, Mark_us, Space_us, Mark_us...] timings.
        /// The RF carrier remains at constant amplitude throughout the packet burst, shifting smoothly between (carrierOffsetKHz - fskDeviationKHz) for Space
        /// and (carrierOffsetKHz + fskDeviationKHz) for Mark, with quiet AWGN thermal noise during lead-in and lead-out.
        /// </summary>
        public static byte[] SynthesizeFskRawIqBurst(
            IReadOnlyList<int> alternatingTimingsUs,
            double sampleRateMHz = 8.0,
            double carrierOffsetKHz = 20.0,
            double fskDeviationKHz = 30.0,
            bool invertFsk = false,
            double signalAmplitude = 95.0,
            double noiseStdDev = 2.5,
            int repeats = 3,
            double leadInMs = 0.0,
            double leadOutMs = 0.0)
        {
            double sampleRateHz = sampleRateMHz * 1_000_000.0;
            long singleFrameUs = 0;
            for (int i = 0; i < alternatingTimingsUs.Count; i++)
                singleFrameUs += Math.Max(0, alternatingTimingsUs[i]);

            double totalDurationSec = (leadInMs + leadOutMs) * 1e-3 + (singleFrameUs * Math.Max(1, repeats)) * 1e-6;
            int totalSamples = (int)Math.Clamp(Math.Round(totalDurationSec * sampleRateHz), 16384, 8_000_000);
            var rawBytes = new byte[totalSamples * 2];

            var markMask = new bool[totalSamples];
            int startBurstSample = (int)Math.Round((leadInMs * 1e-3) * sampleRateHz);
            int currentSample = startBurstSample;

            for (int r = 0; r < Math.Max(1, repeats); r++)
            {
                bool isMark = false;
                for (int i = 0; i < alternatingTimingsUs.Count; i++)
                {
                    int pulseSamples = (int)Math.Round((alternatingTimingsUs[i] * 1e-6) * sampleRateHz);
                    if (isMark && pulseSamples > 0)
                    {
                        int end = Math.Min(totalSamples, currentSample + pulseSamples);
                        for (int s = Math.Max(0, currentSample); s < end; s++)
                            markMask[s] = true;
                    }
                    currentSample += pulseSamples;
                    isMark = !isMark;
                }
            }

            int endBurstSample = Math.Min(totalSamples, currentSample);

            // Carrier is active for the duration of the packet timings (startBurstSample to endBurstSample)
            int carrierOnSample = startBurstSample;

            double effDevKHz = invertFsk ? -fskDeviationKHz : fskDeviationKHz;
            double omegaMark = 2.0 * Math.PI * ((carrierOffsetKHz + effDevKHz) * 1000.0) / sampleRateHz;
            double omegaSpace = 2.0 * Math.PI * ((carrierOffsetKHz - effDevKHz) * 1000.0) / sampleRateHz;
            double phase = 0.0;
            var rng = new Random(42);

            for (int n = 0; n < totalSamples; n++)
            {
                double nI = ((rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 1.414) * noiseStdDev;
                double nQ = ((rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 1.414) * noiseStdDev;

                if (n >= carrierOnSample && n < endBurstSample)
                {
                    phase += markMask[n] ? omegaMark : omegaSpace;
                    if (phase > Math.PI * 2.0) phase -= Math.PI * 2.0;
                    else if (phase < -Math.PI * 2.0) phase += Math.PI * 2.0;

                    var (sin, cos) = Math.SinCos(phase);
                    nI += signalAmplitude * cos;
                    nQ += signalAmplitude * sin;
                }

                sbyte iByte = (sbyte)Math.Clamp((int)Math.Round(nI), -127, 127);
                sbyte qByte = (sbyte)Math.Clamp((int)Math.Round(nQ), -127, 127);
                rawBytes[2 * n] = unchecked((byte)iByte);
                rawBytes[2 * n + 1] = unchecked((byte)qByte);
            }

            return rawBytes;
        }
    }
}
