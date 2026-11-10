using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;

namespace RadioSignalDesktop;

/// <summary>
/// Gets a RadioSignalUI server running at <see cref="DesktopOptions.BaseUri"/>: attaches to one that is already
/// listening (e.g. a Visual Studio debug session), otherwise launches RadioSignalUI.exe as a child process.
/// A launched server is stopped when the desktop app exits; an attached one is left alone.
/// </summary>
internal sealed class ServerHost : IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    private readonly DesktopOptions _options;
    // The probe only talks to our own loopback server, so don't require its (dev) certificate to be trusted.
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    }) { Timeout = TimeSpan.FromSeconds(2) };
    private readonly object _logLock = new();
    private Process? _process;
    private JobObject? _job;
    private StreamWriter? _log;

    public ServerHost(DesktopOptions options) => _options = options;

    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "Desktop");

    public static string LogPath { get; } = Path.Combine(DataDirectory, "server.log");

    /// <summary>True when this app launched the server (false when it attached to an existing one).</summary>
    public bool Launched => _process is not null;

    public async Task StartAsync(IProgress<string> status, CancellationToken ct)
    {
        status.Report($"Looking for a RadioSignal server on port {_options.HttpsPort}…");
        switch (await ProbeAsync(ct))
        {
            case ProbeResult.RadioSignal:
                return; // attach
            case ProbeResult.SomethingElse:
                throw new InvalidOperationException(
                    $"Port {_options.HttpsPort} is in use by something that isn't RadioSignal. " +
                    "Stop it, or start the desktop app with --https-port <other port> (and --port).");
        }

        string exe = ResolveServerExe();
        status.Report("Starting RadioSignal server…");
        Launch(exe);

        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process!.HasExited)
                throw new InvalidOperationException(
                    $"The RadioSignal server exited during startup (code {_process.ExitCode}). See {LogPath}");
            if (await ProbeAsync(ct) == ProbeResult.RadioSignal)
                return;
            await Task.Delay(250, ct);
        }
        throw new TimeoutException($"The RadioSignal server didn't respond within {StartupTimeout.TotalSeconds:0}s. See {LogPath}");
    }

    private enum ProbeResult { NothingListening, RadioSignal, SomethingElse }

    private async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        // Cheap TCP check first so the "nothing running" case is instant.
        try
        {
            using var tcp = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await tcp.ConnectAsync("localhost", _options.HttpsPort, connectCts.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ProbeResult.NothingListening;
        }

        try
        {
            string html = await _http.GetStringAsync(_options.BaseUri, ct);
            return html.Contains("_framework/blazor.web.js", StringComparison.Ordinal) &&
                   html.Contains("telecommandStudio", StringComparison.OrdinalIgnoreCase) // app-specific script tag
                ? ProbeResult.RadioSignal
                : ProbeResult.SomethingElse;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Listening but not answering HTTP yet (Kestrel still starting) or not an HTTP server.
            return Launched ? ProbeResult.NothingListening : ProbeResult.SomethingElse;
        }
    }

    private string ResolveServerExe()
    {
        if (!string.IsNullOrWhiteSpace(_options.ServerExe))
            return File.Exists(_options.ServerExe)
                ? Path.GetFullPath(_options.ServerExe)
                : throw new FileNotFoundException($"--server-exe not found: {_options.ServerExe}");

        // Published layout: server alongside the desktop app.
        foreach (var candidate in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "server", "RadioSignalUI.exe"),
                     Path.Combine(AppContext.BaseDirectory, "RadioSignalUI.exe"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }

        // Development layout: the RadioSignalUI project's own bin folder (built via the project reference).
        string? projectDir = GetMetadata("RadioSignalUIProjectDir");
        string configuration = GetMetadata("RadioSignalUIConfiguration") ?? "Debug";
        if (projectDir is not null && Directory.Exists(Path.Combine(projectDir, "bin")))
        {
            var found = Directory.EnumerateFiles(Path.Combine(projectDir, "bin"), "RadioSignalUI.exe", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f))
                .Where(f => f.FullName.Contains($"{Path.DirectorySeparatorChar}{configuration}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (found is not null) return found.FullName;
        }

        throw new FileNotFoundException(
            "Couldn't find RadioSignalUI.exe. Build the RadioSignalUI project, or pass --server-exe <path>.");
    }

    private void Launch(string exe)
    {
        Directory.CreateDirectory(DataDirectory);
        _log = new StreamWriter(LogPath, append: false) { AutoFlush = true };
        WriteLog($"[desktop] Launching {exe} on {_options.ListenUrls}");

        // In development, run from the project folder (like `dotnet run`) so the dev static-web-assets manifest,
        // appsettings.Development.json etc. resolve the same way. A published server runs from its own folder.
        string? projectDir = GetMetadata("RadioSignalUIProjectDir");
        bool devLayout = projectDir is not null && exe.StartsWith(projectDir, StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo(exe, ["--urls", _options.ListenUrls])
        {
            WorkingDirectory = devLayout ? projectDir! : Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (devLayout) psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["AppWindow"] = "false"; // this app is the window; don't also pop a Chrome --app window

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        try
        {
            _job = new JobObject();
            _job.Assign(_process);
        }
        catch (Exception ex)
        {
            WriteLog($"[desktop] Warning: couldn't tie server lifetime to this app: {ex.Message}");
        }

        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) WriteLog(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) WriteLog(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private void WriteLog(string line)
    {
        lock (_logLock) _log?.WriteLine(line);
    }

    private static string? GetMetadata(string key) =>
        typeof(ServerHost).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value;

    public void Dispose()
    {
        if (_process is { HasExited: false })
        {
            WriteLog("[desktop] Stopping server");
            try { _process.Kill(entireProcessTree: true); _process.WaitForExit(5000); } catch { /* already gone */ }
        }
        _job?.Dispose();
        _process?.Dispose();
        _http.Dispose();
        lock (_logLock) { _log?.Dispose(); _log = null; }
    }
}
