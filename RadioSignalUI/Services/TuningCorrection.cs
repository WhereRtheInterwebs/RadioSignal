using System.Text.Json;

namespace RadioSignalUI.Services;

/// <summary>
/// The radio's frequency correction for the Listening Post, in ppm, learned from broadcast FM stations
/// (<see cref="RadioSignal.ListeningPost.TuningErrorEstimator"/>) and kept on disk, so the voice bands are tuned right
/// even when FM has not run since the app started.
/// </summary>
public sealed class TuningCorrection
{
    private readonly object _gate = new();
    private readonly string _path;

    private sealed record Saved(double Ppm, DateTime LearnedUtc);

    public TuningCorrection(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "listening-post-tuning.json");
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path)) is { } saved && double.IsFinite(saved.Ppm))
            {
                Ppm = saved.Ppm;
                LearnedUtc = saved.LearnedUtc;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.WriteLine($"[ListeningPost] Could not read the tuning correction: {ex.Message}");
        }
    }

    /// <summary>How much higher to tune than asked, in ppm. 0 until learned.</summary>
    public double Ppm { get; private set; }

    /// <summary>When it was last learned; null if never.</summary>
    public DateTime? LearnedUtc { get; private set; }

    /// <summary>
    /// Takes in a measurement of the correction the radio needs (<paramref name="measuredPpm"/>: the correction it was
    /// tuned with plus the error the FM stations still show). The first is taken whole; later ones are blended in, so
    /// the correction settles instead of jumping with each reading. Saved when it moves by 0.1 ppm or more.
    /// </summary>
    public void Learn(double measuredPpm)
    {
        if (!double.IsFinite(measuredPpm) || Math.Abs(measuredPpm) > 100)
            return;
        double before;
        bool first;
        lock (_gate)
        {
            before = Ppm;
            first = LearnedUtc == null;
            Ppm = Math.Round(first ? measuredPpm : Ppm + (measuredPpm - Ppm) * 0.5, 2);
            LearnedUtc = DateTime.UtcNow;
        }
        if (!first && Math.Abs(Ppm - before) < 0.1)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(Ppm, LearnedUtc!.Value)));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[ListeningPost] Could not save the tuning correction: {ex.Message}");
        }
    }
}
