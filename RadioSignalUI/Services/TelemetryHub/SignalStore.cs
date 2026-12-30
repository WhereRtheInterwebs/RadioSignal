using System.Security.Cryptography;
using System.Text;
using RadioSignal.Capture;
using RadioSignal.Dsp;
using RadioSignal.TelemetryHub;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>The latest burst of each unknown sender as raw I/Q, so the user can see what it was.</summary>
public sealed class SignalStore
{
    private readonly string _directory;
    private readonly object _gate = new();

    public SignalStore(string directory) => _directory = directory;

    private string BaseName(string senderKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(senderKey)))[..20].ToLowerInvariant();

    private string PathOf(string senderKey) => Path.Combine(_directory, BaseName(senderKey) + ".cs8");

    public bool Has(string senderKey) => File.Exists(PathOf(senderKey));

    /// <summary>Keeps a burst, in place of the sender's last one, and drops the oldest of all when together they are too large.</summary>
    public void Save(string senderKey, SignalBurst burst, WatchChannel channel, int maxMB)
    {
        lock (_gate)
        {
            try
            {
                // The samples are a channel, already filtered and centred: nothing may be filtered or subtracted again
                var tuning = CaptureDsoSettings.FromSettings(new DsoSettings
                {
                    AutoDecimation = false,
                    DecimationFactor = 1,
                    ChannelBandwidthKHz = channel.WidthKHz,
                    PrefilteredBandwidthKHz = channel.WidthKHz,
                    RemoveDcOffset = false,
                });
                CaptureManager.SaveRawIqCapture(BurstDecoder.ToCs8(burst), channel.CenterMHz, burst.SampleRateHz / 1e6,
                    BaseName(senderKey), _directory, tuning, description: "Heard by Telemetry Hub");
                long left = maxMB * 1024L * 1024;
                foreach (var file in new DirectoryInfo(_directory).GetFiles("*.cs8").OrderByDescending(f => f.LastWriteTimeUtc))
                {
                    left -= file.Length;
                    if (left < 0)
                        DeleteFiles(file.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"[TelemetryHub] Could not keep a signal: {ex.Message}");
            }
        }
    }

    public void Delete(string senderKey)
    {
        lock (_gate)
            DeleteFiles(PathOf(senderKey));
    }

    public void DeleteAll()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
                return;
            foreach (string file in Directory.GetFiles(_directory, "*.cs8"))
                DeleteFiles(file);
        }
    }

    private static void DeleteFiles(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(path + ".json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[TelemetryHub] Could not delete a signal: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies a sender's signal to the captures, where the Packet Analyzer opens files from, and returns the file's
    /// name; null when there is none.
    /// </summary>
    public string? CopyToCaptures(string senderKey, string protocol)
    {
        lock (_gate)
        {
            string path = PathOf(senderKey);
            if (!File.Exists(path))
                return null;
            var (bytes, meta) = CaptureManager.LoadRawIqCapture(path);
            string saved = CaptureManager.SaveRawIqCapture(bytes, meta.CenterFrequencyMHz, meta.SampleRateMHz,
                $"telemetry-hub {protocol} {File.GetLastWriteTime(path):yyyy-MM-dd HHmmss}", tuning: meta.Tuning, description: $"{protocol}, heard by Telemetry Hub");
            return Path.GetFileName(saved);
        }
    }
}
