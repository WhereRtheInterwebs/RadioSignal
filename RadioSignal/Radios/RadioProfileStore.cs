using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RadioSignal.Radios
{
    /// <summary>
    /// Keeps each radio's <see cref="RadioProfile"/> on disk (radios.json), by radio id, so the user's names, pins,
    /// antennas and frequency corrections survive restarts. Thread-safe. Without a path it only keeps them in memory.
    /// </summary>
    public sealed class RadioProfileStore
    {
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private readonly object _gate = new();
        private readonly string? _path;
        private readonly Dictionary<string, RadioProfile> _profiles = new(StringComparer.Ordinal);

        /// <summary>The default file: %LOCALAPPDATA%\RadioSignal\radios.json.</summary>
        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "radios.json");

        /// <param name="path">The file to keep the profiles in, or null to keep them in memory only.</param>
        public RadioProfileStore(string? path)
        {
            _path = path;
            if (path == null)
                return;
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<List<RadioProfile>>(File.ReadAllText(path), Json) is { } saved)
                {
                    foreach (var profile in saved.Where(p => !string.IsNullOrEmpty(p.Id)))
                        _profiles[profile.Id] = profile;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.WriteLine($"[Radios] Could not read the radio profiles: {ex.Message}");
            }
        }

        /// <summary>Raised after a profile changes.</summary>
        public event Action<RadioProfile>? Changed;

        public IReadOnlyList<RadioProfile> All
        {
            get { lock (_gate) return _profiles.Values.ToList(); }
        }

        /// <summary>The saved profile of radio <paramref name="id"/>, or a default one (not saved until <see cref="Save"/>).</summary>
        public RadioProfile Get(string id)
        {
            lock (_gate)
                return _profiles.TryGetValue(id, out var profile) ? profile : new RadioProfile { Id = id };
        }

        /// <summary>Saves <paramref name="profile"/>, replacing any earlier one of the same id.</summary>
        public void Save(RadioProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (string.IsNullOrEmpty(profile.Id))
                throw new ArgumentException("A radio profile needs the radio's id.", nameof(profile));
            List<RadioProfile> snapshot;
            lock (_gate)
            {
                _profiles[profile.Id] = profile;
                snapshot = _profiles.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
                Write(snapshot);
            }
            Changed?.Invoke(profile);
        }

        private void Write(List<RadioProfile> profiles)
        {
            if (_path == null)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(profiles, Json));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[Radios] Could not save the radio profiles: {ex.Message}");
            }
        }
    }
}
