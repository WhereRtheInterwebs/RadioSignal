namespace RadioSignalDesktop;

internal static class Program
{
    /// <summary>
    /// Usage: RadioSignalDesktop.exe [--port 5206] [--https-port 7028] [--host "[::]"] [--server-exe path\to\RadioSignalUI.exe]
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new DesktopAppContext(DesktopOptions.Parse(args)));
    }
}

internal sealed record DesktopOptions(int Port, int HttpsPort, string Host, string? ServerExe)
{
    // Same as RadioSignalUI's "https" launch profile, so a VS debug session gets attached to.
    public const int DefaultPort = 5206;
    public const int DefaultHttpsPort = 7028;

    /// <summary>What the window browses to: HTTPS on loopback (other apps/machines can use any address of this PC).</summary>
    public Uri BaseUri => new($"https://localhost:{HttpsPort}/");

    /// <summary>What a launched server listens on. Host [::] = all interfaces (IPv4 and IPv6); use localhost to keep it local-only.</summary>
    public string ListenUrls => $"http://{Host}:{Port};https://{Host}:{HttpsPort}";

    public static DesktopOptions Parse(string[] args)
    {
        int port = DefaultPort, httpsPort = DefaultHttpsPort;
        string host = "[::]"; // dual-stack: all IPv4 + IPv6 addresses ("localhost" may resolve to ::1)
        string? serverExe = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    port = p; i++; break;
                case "--https-port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var sp):
                    httpsPort = sp; i++; break;
                case "--host" when i + 1 < args.Length:
                    host = args[++i]; break;
                case "--server-exe" when i + 1 < args.Length:
                    serverExe = args[++i]; break;
            }
        }
        return new DesktopOptions(port, httpsPort, host, serverExe);
    }
}
