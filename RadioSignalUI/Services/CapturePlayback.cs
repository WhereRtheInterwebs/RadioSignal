using RadioSignal.Capture;
using RadioSignal.ListeningPost;

namespace RadioSignalUI.Services;

/// <summary>
/// A recorded capture (.cs8) the Listening Post plays in place of the radio: where it is, what its sidecar says,
/// the band it is heard on, and the transport (position, pause, loop). The position is moved on the engine thread;
/// seeks and pauses are asked for from any thread.
/// </summary>
public sealed class CapturePlayback
{
    internal CapturePlayback(string path, CaptureMetadata metadata, long totalSamples, CaptureBand.Result band)
    {
        Path = path;
        Metadata = metadata;
        TotalSamples = totalSamples;
        BandChoice = band;
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public CaptureMetadata Metadata { get; }
    public long TotalSamples { get; }

    /// <summary>The band it is heard on, the modulation and why it was picked.</summary>
    public CaptureBand.Result BandChoice { get; internal set; }

    private double RateHz => Metadata.SampleRateMHz * 1e6;

    public double DurationSeconds => TotalSamples / RateHz;

    internal long PositionSamples;

    /// <summary>The air time reached, in seconds from the start of the capture.</summary>
    public double PositionSeconds => Interlocked.Read(ref PositionSamples) / RateHz;

    /// <summary>A seek asked for and not yet made, in samples (−1 for none).</summary>
    internal long SeekTo = -1;

    public void Seek(double seconds)
    {
        long sample = (long)Math.Clamp(Math.Round(seconds * RateHz), 0, Math.Max(0, TotalSamples - 1));
        Interlocked.Exchange(ref SeekTo, sample);
        Interlocked.Exchange(ref PositionSamples, sample);
    }

    /// <summary>Paused: nothing is played (the engine waits). Set at the end of the capture unless it loops.</summary>
    public bool Paused { get; set; }

    /// <summary>Starts again from the beginning at the end, instead of pausing there.</summary>
    public bool Loop { get; set; }

    /// <summary>When the capture's first sample was received, as near as the sidecar tells: it is written as recording ends.</summary>
    public DateTime StartedUtc => Metadata.CapturedAtUtc - TimeSpan.FromSeconds(DurationSeconds);

    // ---- The overview spectrogram, built in the background once the capture is opened ----

    public CaptureSpectrogram? Overview { get; internal set; }

    /// <summary>The share of the overview built, 0 to 1, while it is being built.</summary>
    public double OverviewProgress { get; internal set; }

    public string? OverviewError { get; internal set; }

    internal CancellationTokenSource OverviewCts { get; } = new();
}
