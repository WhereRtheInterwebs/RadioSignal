namespace RadioSignalDesktop;

internal static class Program
{
    /// <summary>
    /// Usage: RadioSignalDesktop.exe [--port 5206] [--server-exe path\to\RadioSignalUI.exe]
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new DesktopAppContext(DesktopOptions.Parse(args)));
    }
}

internal sealed record DesktopOptions(int Port, string? ServerExe)
{
    public const int DefaultPort = 5206; // same as RadioSignalUI's "http" profile, so a VS debug session gets attached to

    public Uri BaseUri => new($"http://localhost:{Port}/");

    public static DesktopOptions Parse(string[] args)
    {
        int port = DefaultPort;
        string? serverExe = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    port = p; i++; break;
                case "--server-exe" when i + 1 < args.Length:
                    serverExe = args[++i]; break;
            }
        }
        return new DesktopOptions(port, serverExe);
    }
}
