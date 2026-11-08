using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RadioSignal.Dsp;

namespace RadioSignal.Protocols
{
    /// <summary>
    /// Manages the Hot/Cold Protocol &amp; Dissector Repository:
    /// - Hot File (protocols.json): Contains ONLY the active version of each protocol for fast startup &amp; real-time decoding.
    /// - Cold Archive (Protocols/History/&lt;slug&gt;/v&lt;N&gt;.json): Lazy-loaded version snapshots with automatic retention pruning.
    /// - Golden Test Vectors (Protocols/Tests/&lt;slug&gt;.json): Regression test cases to verify edits before saving.
    /// </summary>
    public sealed class ProtocolRepository
    {
        public const int DefaultMaxUnpinnedVersions = 20;

        private readonly string _baseDirectory;
        private readonly string _activeJsonPath;
        private readonly string _historyRootDir;
        private readonly string _testsRootDir;
        private readonly bool _usesDefaultDirectory;
        private readonly object _ioLock = new();

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        public int MaxUnpinnedVersions { get; set; } = DefaultMaxUnpinnedVersions;

        public event Action? OnProtocolsChanged;

        public ProtocolRepository(string? customBaseDirectory = null)
        {
            _usesDefaultDirectory = string.IsNullOrWhiteSpace(customBaseDirectory);
            _baseDirectory = _usesDefaultDirectory
                ? ResolveDefaultProtocolsDirectory()
                : customBaseDirectory;

            Directory.CreateDirectory(_baseDirectory);
            _activeJsonPath = Path.Combine(_baseDirectory, "protocols.json");
            _historyRootDir = Path.Combine(_baseDirectory, "History");
            _testsRootDir = Path.Combine(_baseDirectory, "Tests");

            InitializeFromDisk();
        }

        /// <summary>
        /// Hydrates ProtocolDecoderEngine with the latest saved versions from disk.
        /// Loads the active repository protocols.json and verifies every protocol history directory to ensure
        /// the highest saved version is active in the engine.
        /// </summary>
        public void InitializeFromDisk()
        {
            lock (_ioLock)
            {
                try
                {
                    if (File.Exists(_activeJsonPath))
                    {
                        ProtocolDecoderEngine.LoadSignaturesFromJson(_activeJsonPath);
                    }

                    if (Directory.Exists(_historyRootDir))
                    {
                        foreach (var dir in Directory.GetDirectories(_historyRootDir))
                        {
                            var history = LoadVersionHistoryInternal(dir);
                            var latest = history.OrderByDescending(v => v.Version).FirstOrDefault();
                            if (latest?.Signature != null)
                            {
                                var current = ProtocolDecoderEngine.FindSignature(latest.Signature.Name);
                                if (current == null || current.Version < latest.Signature.Version)
                                {
                                    ProtocolDecoderEngine.RegisterSignature(latest.Signature);
                                }
                            }
                        }
                    }

                    PersistActiveProtocolsJsonInternal();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ProtocolRepository] Warning during InitializeFromDisk: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Retrieves the latest active signature for a protocol, checking version history for the newest snapshot.
        /// </summary>
        public ProtocolSignature? GetLatestSignature(string protocolName)
        {
            if (string.IsNullOrWhiteSpace(protocolName)) return null;

            lock (_ioLock)
            {
                var history = GetVersionHistory(protocolName);
                var latestSnap = history.OrderByDescending(v => v.Version).FirstOrDefault();
                if (latestSnap?.Signature != null)
                {
                    return latestSnap.Signature;
                }

                return ProtocolDecoderEngine.FindSignature(protocolName);
            }
        }

        public string ActiveJsonPath => _activeJsonPath;
        public string HistoryRootDirectory => _historyRootDir;
        public string TestsRootDirectory => _testsRootDir;

        public IReadOnlyList<ProtocolSignature> GetActiveProtocols()
        {
            return ProtocolDecoderEngine.KnownSignatures;
        }

        /// <summary>
        /// Saves a new or updated ProtocolSignature as a new version, archives the snapshot in the Cold History directory,
        /// updates the active Hot protocols.json file, and enforces the retention policy.
        /// </summary>
        public ProtocolVersionSnapshot SaveProtocolVersion(
            ProtocolSignature updatedSignature,
            string authorNote = "Updated via Protocol Studio",
            bool pinVersion = false)
        {
            if (updatedSignature == null)
                throw new ArgumentNullException(nameof(updatedSignature));
            if (string.IsNullOrWhiteSpace(updatedSignature.Name))
                throw new ArgumentException("Protocol name cannot be empty.", nameof(updatedSignature));

            string slug = ToSafeSlug(updatedSignature.Name);
            string protocolHistoryDir = Path.Combine(_historyRootDir, slug);

            lock (_ioLock)
            {
                Directory.CreateDirectory(protocolHistoryDir);

                var existingHistory = LoadVersionHistoryInternal(protocolHistoryDir);
                var currentActive = ProtocolDecoderEngine.FindSignature(updatedSignature.Name);

                // If there was a prior active signature and no v1 snapshot exists yet on disk, archive v1 first!
                if (currentActive != null && existingHistory.Count == 0)
                {
                    var initialSnap = new ProtocolVersionSnapshot
                    {
                        ProtocolSlug = slug,
                        Version = Math.Max(1, currentActive.Version),
                        SavedAtUtc = DateTime.UtcNow.AddSeconds(-1),
                        AuthorNote = "Baseline built-in version",
                        IsPinned = true,
                        Signature = currentActive
                    };
                    WriteSnapshotFile(protocolHistoryDir, initialSnap);
                    existingHistory.Add(initialSnap);
                }

                int nextVersion = existingHistory.Count > 0
                    ? existingHistory.Max(v => v.Version) + 1
                    : Math.Max(1, updatedSignature.Version);

                var versionedSig = updatedSignature with { Version = nextVersion };
                var snapshot = new ProtocolVersionSnapshot
                {
                    ProtocolSlug = slug,
                    Version = nextVersion,
                    SavedAtUtc = DateTime.UtcNow,
                    AuthorNote = string.IsNullOrWhiteSpace(authorNote) ? $"Version {nextVersion}" : authorNote.Trim(),
                    IsPinned = pinVersion,
                    Signature = versionedSig
                };

                WriteSnapshotFile(protocolHistoryDir, snapshot);
                PruneOldUnpinnedVersions(protocolHistoryDir);

                // Register in Hot Engine and persist lean active protocols.json
                ProtocolDecoderEngine.RegisterSignature(versionedSig);
                PersistActiveProtocolsJsonInternal();

                OnProtocolsChanged?.Invoke();
                return snapshot;
            }
        }

        /// <summary>
        /// Lazy-loads the version history for a specific protocol from the Cold Archive directory.
        /// </summary>
        public IReadOnlyList<ProtocolVersionSnapshot> GetVersionHistory(string protocolName)
        {
            if (string.IsNullOrWhiteSpace(protocolName))
                return Array.Empty<ProtocolVersionSnapshot>();

            string slug = ToSafeSlug(protocolName);
            string protocolHistoryDir = Path.Combine(_historyRootDir, slug);

            lock (_ioLock)
            {
                var list = LoadVersionHistoryInternal(protocolHistoryDir);
                if (list.Count == 0)
                {
                    var current = ProtocolDecoderEngine.FindSignature(protocolName);
                    if (current != null)
                    {
                        list.Add(new ProtocolVersionSnapshot
                        {
                            ProtocolSlug = slug,
                            Version = Math.Max(1, current.Version),
                            SavedAtUtc = DateTime.UtcNow,
                            AuthorNote = "Active baseline version",
                            IsPinned = true,
                            Signature = current
                        });
                    }
                }
                return list.OrderByDescending(v => v.Version).ToList();
            }
        }

        /// <summary>
        /// Toggles the pin status of a historical version so it is protected from retention pruning.
        /// </summary>
        public bool SetVersionPinned(string protocolName, int version, bool isPinned)
        {
            string slug = ToSafeSlug(protocolName);
            string protocolHistoryDir = Path.Combine(_historyRootDir, slug);

            lock (_ioLock)
            {
                string filePath = Path.Combine(protocolHistoryDir, $"v{version}.json");
                if (!File.Exists(filePath))
                    return false;

                try
                {
                    var snap = JsonSerializer.Deserialize<ProtocolVersionSnapshot>(File.ReadAllText(filePath), JsonOptions);
                    if (snap == null) return false;
                    snap.IsPinned = isPinned;
                    WriteSnapshotFile(protocolHistoryDir, snap);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Rolls back a protocol to a specific historical version and makes it the active version in the hot engine.
        /// </summary>
        public ProtocolVersionSnapshot? RollbackToVersion(string protocolName, int targetVersion)
        {
            var history = GetVersionHistory(protocolName);
            var target = history.FirstOrDefault(v => v.Version == targetVersion);
            if (target == null)
                return null;

            return SaveProtocolVersion(
                target.Signature,
                authorNote: $"Rolled back to v{targetVersion} ({target.AuthorNote})",
                pinVersion: false);
        }

        /// <summary>
        /// Lazy-loads golden test vectors for a protocol from disk (or generates a default golden vector if known).
        /// </summary>
        public IReadOnlyList<GoldenTestVector> GetGoldenTestVectors(string protocolName)
        {
            if (string.IsNullOrWhiteSpace(protocolName))
                return Array.Empty<GoldenTestVector>();

            string slug = ToSafeSlug(protocolName);
            string filePath = Path.Combine(_testsRootDir, $"{slug}.json");

            lock (_ioLock)
            {
                if (File.Exists(filePath))
                {
                    try
                    {
                        var loaded = JsonSerializer.Deserialize<List<GoldenTestVector>>(File.ReadAllText(filePath), JsonOptions);
                        if (loaded != null && loaded.Count > 0)
                            return loaded;
                    }
                    catch
                    {
                    }
                }
            }

            return GetBuiltInGoldenVectors(protocolName);
        }

        /// <summary>
        /// Saves golden test vectors for a protocol to the Cold Tests directory.
        /// </summary>
        public void SaveGoldenTestVectors(string protocolName, IEnumerable<GoldenTestVector> vectors)
        {
            if (string.IsNullOrWhiteSpace(protocolName))
                return;

            string slug = ToSafeSlug(protocolName);
            lock (_ioLock)
            {
                Directory.CreateDirectory(_testsRootDir);
                string filePath = Path.Combine(_testsRootDir, $"{slug}.json");
                string json = JsonSerializer.Serialize(vectors.ToList(), JsonOptions);
                File.WriteAllText(filePath, json);
            }
        }

        /// <summary>
        /// Validates a candidate ProtocolSignature against a set of Golden Test Vectors to catch breaking changes
        /// before committing a new version.
        /// </summary>
        public IReadOnlyList<GoldenVectorValidationResult> ValidateCandidate(
            ProtocolSignature candidate,
            IReadOnlyList<GoldenTestVector>? vectors = null)
        {
            vectors ??= GetGoldenTestVectors(candidate.Name);
            var results = new List<GoldenVectorValidationResult>(vectors.Count);

            foreach (var vec in vectors)
            {
                int[] timings = vec.AlternatingTimingsUs;
                if ((timings == null || timings.Length == 0) && !string.IsNullOrWhiteSpace(vec.ExpectedBinary))
                {
                    timings = PacketDissectorEngine.SynthesizeTimingsForSignature(candidate, vec.ExpectedBinary, repeats: 1);
                }

                if (timings == null || timings.Length == 0)
                {
                    results.Add(new GoldenVectorValidationResult
                    {
                        VectorName = vec.Name,
                        Passed = false,
                        Message = "Golden vector has no timings or binary payload."
                    });
                    continue;
                }

                var pulses = ConvertTimingsToPulseSymbols(timings);
                var prevSig = ProtocolDecoderEngine.FindSignature(candidate.Name);
                try
                {
                    ProtocolDecoderEngine.RegisterSignature(candidate);
                    var engine = new ProtocolDecoderEngine { DraftSignatureOverride = candidate };
                    var analysis = engine.Analyze(pulses);
                    var matched = analysis.DecodedPackets.FirstOrDefault(p =>
                        p.ProtocolName.StartsWith(candidate.Name, StringComparison.OrdinalIgnoreCase));

                    if (matched == null)
                    {
                        // Distinguish a vector recorded with the opposite mark polarity from a genuine timing mismatch.
                        var invertedPulses = pulses.Select(p => p with { IsHigh = !p.IsHigh }).ToArray();
                        bool decodesInverted = engine.Analyze(invertedPulses).DecodedPackets.Any(p =>
                            p.ProtocolName.StartsWith(candidate.Name, StringComparison.OrdinalIgnoreCase));

                        results.Add(new GoldenVectorValidationResult
                        {
                            VectorName = vec.Name,
                            Passed = false,
                            Message = decodesInverted
                                ? $"'{vec.Name}' only decodes with HIGH/LOW swapped: it was recorded with the opposite polarity setting (e.g. 'Marks are LOW'). Delete it and re-add the vector from the current packet."
                                : $"Candidate failed to decode pulses for '{vec.Name}' (expected {vec.ExpectedHex})."
                        });
                        continue;
                    }

                    var dissection = PacketDissectorEngine.Dissect(matched, candidate);
                    bool hexMatch = string.IsNullOrWhiteSpace(vec.ExpectedHex) ||
                                    string.Equals(matched.Hex, vec.ExpectedHex, StringComparison.OrdinalIgnoreCase);
                    bool binMatch = string.IsNullOrWhiteSpace(vec.ExpectedBinary) ||
                                    string.Equals(matched.Binary, vec.ExpectedBinary, StringComparison.OrdinalIgnoreCase);

                    bool fieldsMatch = true;
                    string fieldMismatchMsg = string.Empty;
                    if (vec.ExpectedFields != null && vec.ExpectedFields.Count > 0)
                    {
                        foreach (var kvp in vec.ExpectedFields)
                        {
                            var field = dissection.Fields.FirstOrDefault(f =>
                                string.Equals(f.Name, kvp.Key, StringComparison.OrdinalIgnoreCase));
                            if (field == null ||
                                (!field.FormattedValue.Contains(kvp.Value, StringComparison.OrdinalIgnoreCase) &&
                                 !string.Equals(field.EditableValue, kvp.Value, StringComparison.OrdinalIgnoreCase)))
                            {
                                fieldsMatch = false;
                                fieldMismatchMsg = $"Field '{kvp.Key}' expected '{kvp.Value}', got '{field?.FormattedValue ?? "missing"}'";
                                break;
                            }
                        }
                    }

                    bool passed = hexMatch && binMatch && dissection.ChecksumValid && fieldsMatch;
                    string msg = passed
                        ? $"Decoded {matched.Hex} ({matched.BitCount}b) cleanly; Checksum {(dissection.HasChecksum ? "Valid ✓" : "N/A")}."
                        : (!dissection.ChecksumValid
                            ? $"Checksum validation failed (got {dissection.ActualChecksumHex}, expected {dissection.ExpectedChecksumHex})."
                            : (!hexMatch ? $"Decoded hex {matched.Hex} did not match expected {vec.ExpectedHex}." : fieldMismatchMsg));

                    results.Add(new GoldenVectorValidationResult
                    {
                        VectorName = vec.Name,
                        Passed = passed,
                        DecodedHex = matched.Hex,
                        ChecksumValid = dissection.ChecksumValid,
                        Message = msg
                    });
                }
                finally
                {
                    if (prevSig != null)
                        ProtocolDecoderEngine.RegisterSignature(prevSig);
                }
            }

            return results;
        }

        public static PulseSymbol[] ConvertTimingsToPulseSymbols(ReadOnlySpan<int> alternatingTimingsUs)
        {
            var pulses = new List<PulseSymbol>(alternatingTimingsUs.Length + 2);
            double currentMs = 5.0;
            bool isHigh = false; // Alternating convention starts with OFF space

            for (int i = 0; i < alternatingTimingsUs.Length; i++)
            {
                int t = alternatingTimingsUs[i];
                if (t <= 0)
                {
                    isHigh = !isHigh;
                    continue;
                }

                double durUs = t;
                double endMs = currentMs + (durUs / 1000.0);
                pulses.Add(new PulseSymbol(
                    IsHigh: isHigh,
                    DurationUs: durUs,
                    StartTimeMs: currentMs,
                    EndTimeMs: endMs,
                    SampleCount: Math.Max(1, (int)(durUs * 0.5))));
                currentMs = endMs;
                isHigh = !isHigh;
            }

            if (pulses.Count > 0 && pulses[^1].IsHigh)
            {
                pulses.Add(new PulseSymbol(false, 12000.0, currentMs, currentMs + 12.0, 6000));
            }

            return pulses.ToArray();
        }

        private List<ProtocolVersionSnapshot> LoadVersionHistoryInternal(string protocolHistoryDir)
        {
            var list = new List<ProtocolVersionSnapshot>();
            if (!Directory.Exists(protocolHistoryDir))
                return list;

            foreach (var file in Directory.GetFiles(protocolHistoryDir, "v*.json"))
            {
                try
                {
                    var snap = JsonSerializer.Deserialize<ProtocolVersionSnapshot>(File.ReadAllText(file), JsonOptions);
                    if (snap != null)
                        list.Add(snap);
                }
                catch
                {
                }
            }

            return list.OrderBy(v => v.Version).ToList();
        }

        private static void WriteSnapshotFile(string protocolHistoryDir, ProtocolVersionSnapshot snapshot)
        {
            string filePath = Path.Combine(protocolHistoryDir, $"v{snapshot.Version}.json");
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(filePath, json);
        }

        private void PruneOldUnpinnedVersions(string protocolHistoryDir)
        {
            var all = LoadVersionHistoryInternal(protocolHistoryDir);
            var unpinned = all.Where(v => !v.IsPinned).OrderByDescending(v => v.Version).ToList();
            if (unpinned.Count <= MaxUnpinnedVersions)
                return;

            foreach (var old in unpinned.Skip(MaxUnpinnedVersions))
            {
                string filePath = Path.Combine(protocolHistoryDir, $"v{old.Version}.json");
                try
                {
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                }
                catch
                {
                }
            }
        }

        private void PersistActiveProtocolsJsonInternal()
        {
            try
            {
                var active = ProtocolDecoderEngine.KnownSignatures;
                string json = JsonSerializer.Serialize(active, JsonOptions);
                File.WriteAllText(_activeJsonPath, json);

                // Keep root protocols.json in sync if it exists in the base output directory.
                // Only the default repository owns that file; a custom-directory repository must not touch it.
                string rootJson = Path.Combine(AppContext.BaseDirectory, "protocols.json");
                if (_usesDefaultDirectory && File.Exists(rootJson) && !string.Equals(rootJson, _activeJsonPath, StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(rootJson, json);
                }
            }
            catch
            {
            }
        }

        private static IReadOnlyList<GoldenTestVector> GetBuiltInGoldenVectors(string protocolName)
        {
            if (string.Equals(protocolName, "AcuRite 606TX", StringComparison.OrdinalIgnoreCase))
            {
                return new List<GoldenTestVector>
                {
                    new()
                    {
                        Id = "acurite-3e80771d",
                        Name = "AcuRite 606TX Sensor 0x3E (-38.1°C, Ch A, Batt OK)",
                        ExpectedHex = "0x3E80771D",
                        ExpectedBinary = "00111110100000000111011100011101",
                        AlternatingTimingsUs = Timings.GenerateAcurite606RawTimings(0x3E80771DUL).ToArray(),
                        ExpectedFields = new Dictionary<string, string>
                        {
                            ["Sensor ID"] = "0x3E",
                            ["Battery"] = "OK",
                            ["Channel"] = "A",
                            ["Temperature"] = "-38.1"
                        }
                    }
                };
            }

            if (string.Equals(protocolName, "CAME", StringComparison.OrdinalIgnoreCase))
            {
                return new List<GoldenTestVector>
                {
                    new()
                    {
                        Id = "came-bb8",
                        Name = "CAME 12-bit 0xBB8 Remote Frame",
                        ExpectedHex = "0xBB8",
                        ExpectedBinary = "101110111000",
                        AlternatingTimingsUs = Timings.GenerateCameTimings(0xBB8).ToArray()
                    }
                };
            }

            if (protocolName.StartsWith("Princeton", StringComparison.OrdinalIgnoreCase))
            {
                return new List<GoldenTestVector>
                {
                    new()
                    {
                        Id = "princeton-cc24c1",
                        Name = "Princeton 24-bit 0xCC24C1 Keyfob",
                        ExpectedHex = "0xCC24C1",
                        ExpectedBinary = "110011000010010011000001",
                        AlternatingTimingsUs = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray()
                    }
                };
            }

            return Array.Empty<GoldenTestVector>();
        }

        public static string ToSafeSlug(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "protocol";

            var sb = new StringBuilder(name.Length);
            foreach (char c in name.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(c);
                else if (sb.Length > 0 && sb[^1] != '_')
                    sb.Append('_');
            }

            string slug = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(slug) ? "protocol" : slug;
        }

        private static string ResolveDefaultProtocolsDirectory()
        {
            string baseDir = AppContext.BaseDirectory;
            string candidate = Path.Combine(baseDir, "Protocols");
            if (Directory.Exists(candidate))
                return candidate;

            return Path.Combine(baseDir, "Protocols");
        }
    }
}
