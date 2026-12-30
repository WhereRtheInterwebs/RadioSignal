using Microsoft.Data.Sqlite;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>
/// Where the Telemetry Hub keeps its settings, log and signals. It was called Packet Watch once: files under that name
/// are renamed the first time, so nothing the user set up or logged is lost.
/// </summary>
public sealed record TelemetryHubFiles(string Settings, string Log, string Signals)
{
    private const string Name = "telemetry-hub", OldName = "packet-watch";

    private static TelemetryHubFiles Named(string directory, string name) => new(Path.Combine(directory, name + ".json"),
        Path.Combine(directory, name + ".db"), Path.Combine(directory, name + "-signals"));

    public static TelemetryHubFiles In(string directory)
    {
        var files = Named(directory, Name);
        var old = Named(directory, OldName);
        if (File.Exists(files.Settings) || File.Exists(files.Log) || !(File.Exists(old.Settings) || File.Exists(old.Log)))
            return files;

        bool logMoved = false;
        try
        {
            // The log first: it is the one an app that is still running keeps open, and then nothing may move
            if (File.Exists(old.Log))
            {
                CloseWal(old.Log);
                File.Move(old.Log, files.Log);
                logMoved = true;
            }
            if (File.Exists(old.Settings))
                File.Move(old.Settings, files.Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            Console.WriteLine($"[TelemetryHub] Its files keep their old names until the next start: {ex.Message}");
            if (logMoved)
                File.Move(files.Log, old.Log);
            return old;
        }

        try
        {
            if (Directory.Exists(old.Signals) && !Directory.Exists(files.Signals))
                Directory.Move(old.Signals, files.Signals);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[TelemetryHub] The kept signals could not be renamed: {ex.Message}");
            return files with { Signals = old.Signals };
        }
        return files;
    }

    /// <summary>Takes what is still in the -wal file into the log itself, so it is one file. Fails while another app has it open.</summary>
    private static void CloseWal(string log)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = log, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        if (command.ExecuteScalar() as string != "delete")
            throw new IOException("the log is in use");
    }
}
