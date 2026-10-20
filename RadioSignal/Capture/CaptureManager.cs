using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RadioSignal.Dsp;

namespace RadioSignal.Capture
{
    public sealed class CaptureMetadata
    {
        public string FileName { get; set; } = string.Empty;
        public double CenterFrequencyMHz { get; set; } = 315.0;
        public double SampleRateMHz { get; set; } = 8.0;
        public int SampleCount { get; set; }
        public double DurationMs => SampleRateMHz > 0 ? Math.Round(SampleCount / (SampleRateMHz * 1000.0), 2) : 0;
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
        public string Description { get; set; } = string.Empty;
    }

    public sealed class FlipperSubData
    {
        public double FrequencyMHz { get; set; } = 315.0;
        public string Preset { get; set; } = "FuriHalSubGhzPresetOok650Async";
        public string Protocol { get; set; } = "RAW";
        public int BitLength { get; set; }
        public ulong? KeyValue { get; set; }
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
                : Path.GetFileNameWithoutExtension(customName) + $"_{DateTime.Now:yyyyMMdd_HHmmss}";

            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            if (!extension.StartsWith('.')) extension = "." + extension;
            return Path.Combine(targetDir, safeName + extension);
        }

        public static bool DeleteCapture(string filePath)
        {
            bool deleted = false;
            if (File.Exists(filePath))
            {
                try { File.Delete(filePath); deleted = true; } catch { }
            }
            string metaPath = filePath + ".json";
            if (File.Exists(metaPath))
            {
                try { File.Delete(metaPath); } catch { }
            }
            return deleted;
        }

        public static CaptureMetadata? TryLoadMetadata(string filePath)
        {
            string metaPath = filePath + ".json";
            if (File.Exists(metaPath))
            {
                try
                {
                    return JsonSerializer.Deserialize<CaptureMetadata>(File.ReadAllText(metaPath));
                }
                catch { }
            }
            return null;
        }

        /// <summary>
        /// Saves raw interleaved signed 8-bit I/Q bytes (.cs8) and a JSON metadata sidecar.
        /// </summary>
        public static string SaveRawIqCapture(
            ReadOnlySpan<byte> rawIqBytes,
            double centerFrequencyMHz,
            double sampleRateMHz,
            string? customName = null,
            string? directory = null)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            string safeName = string.IsNullOrWhiteSpace(customName)
                ? $"capture_{centerFrequencyMHz:F2}MHz_{sampleRateMHz:F1}MSPS_{DateTime.Now:yyyyMMdd_HHmmss}"
                : Path.GetFileNameWithoutExtension(customName);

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
                Description = $"{centerFrequencyMHz:F3} MHz @ {sampleRateMHz:F2} MSPS"
            };

            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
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
            string? directory = null)
        {
            var signedTimings = new List<int>(pulses.Length);
            for (int i = 0; i < pulses.Length; i++)
            {
                int us = Math.Max(1, (int)Math.Round(pulses[i].DurationUs));
                signedTimings.Add(pulses[i].IsHigh ? us : -us);
            }
            return WriteFlipperSubFile(signedTimings, frequencyMHz, customName, directory);
        }

        /// <summary>
        /// Exports alternating [OFF_us, ON_us, OFF_us, ON_us...] timings (from Timings.cs or DecodedPacket.ReplayTimingsUs) to a Flipper Zero .sub file.
        /// </summary>
        public static string ExportFlipperSubFileFromAlternating(
            IReadOnlyList<int> alternatingTimingsUs,
            double frequencyMHz,
            int repeats = 3,
            string? customName = null,
            string? directory = null)
        {
            var signedTimings = new List<int>(alternatingTimingsUs.Count * repeats);
            for (int r = 0; r < Math.Max(1, repeats); r++)
            {
                bool isOn = false;
                for (int i = 0; i < alternatingTimingsUs.Count; i++)
                {
                    int dur = alternatingTimingsUs[i];
                    if (dur > 0)
                    {
                        signedTimings.Add(isOn ? dur : -dur);
                    }
                    isOn = !isOn;
                }
            }

            return WriteFlipperSubFile(signedTimings, frequencyMHz, customName, directory);
        }

        private static string WriteFlipperSubFile(
            List<int> signedTimings,
            double frequencyMHz,
            string? customName,
            string? directory)
        {
            string targetDir = directory ?? DefaultCaptureDirectory;
            Directory.CreateDirectory(targetDir);

            string safeName = string.IsNullOrWhiteSpace(customName)
                ? $"flipper_{frequencyMHz:F2}MHz_{DateTime.Now:yyyyMMdd_HHmmss}"
                : Path.GetFileNameWithoutExtension(customName);

            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            string subPath = Path.Combine(targetDir, safeName + ".sub");
            long freqHz = (long)Math.Round(frequencyMHz * 1_000_000.0);

            var sb = new StringBuilder();
            sb.AppendLine("Filetype: Flipper SubGhz RAW File");
            sb.AppendLine("Version: 1");
            sb.AppendLine($"Frequency: {freqHz}");
            sb.AppendLine("Preset: FuriHalSubGhzPresetOok650Async");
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

        /// <summary>
        /// Parses a Flipper Zero .sub file (supports both Protocol: RAW with RAW_Data lines and Protocol: CAME/Princeton/Nice FLO with Key lines).
        /// </summary>
        public static FlipperSubData ImportFlipperSubFile(string filePath)
        {
            string[] lines = File.ReadAllLines(filePath);
            return ParseFlipperSubContent(lines);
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
                        // Starts with ON pulse -> insert leading 5000us silence first so index 0 is OFF
                        alt.Add(5000);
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
            double leadInMs = 4.0,
            double leadOutMs = 6.0)
        {
            double sampleRateHz = sampleRateMHz * 1_000_000.0;
            long singleFrameUs = 0;
            for (int i = 0; i < alternatingTimingsUs.Count; i++)
                singleFrameUs += Math.Max(0, alternatingTimingsUs[i]);

            double totalDurationSec = (leadInMs + leadOutMs) * 1e-3 + (singleFrameUs * Math.Max(1, repeats)) * 1e-6;
            // Clamp synthetic buffer to reasonable size (e.g. max 1.5M samples)
            int totalSamples = (int)Math.Clamp(Math.Round(totalDurationSec * sampleRateHz), 16384, 1_500_000);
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
    }
}
