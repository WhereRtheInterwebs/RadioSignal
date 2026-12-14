using System.Diagnostics;
using System.Text.RegularExpressions;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <summary>
/// The Wi-Fi regulatory country. The service can't set it itself (that takes root), so it writes the country to
/// <c>wifi-country</c> in its data folder, and a root helper applies it: <c>radiosignal-probe-country.path</c> starts
/// <c>radiosignal-probe-radios.service</c> when the file changes, and that service applies it again at every boot
/// (see linux/radiosignal-probe-radios.sh). Reading it needs no privilege (<c>iw reg get</c>).
/// </summary>
internal sealed partial class WifiCountry
{
    public const string FileName = "wifi-country";

    private readonly string _path;
    private readonly Action<string> _log;

    public WifiCountry(string dataDirectory, Action<string> log)
    {
        _path = Path.Combine(dataDirectory, FileName);
        _log = log;
    }

    [GeneratedRegex("^[A-Z]{2}$")]
    private static partial Regex CodePattern();

    /// <summary>"US", or null for none ("00", the world domain) or when <c>iw</c> isn't there.</summary>
    public async Task<string?> CurrentAsync(CancellationToken cancellationToken)
    {
        try
        {
            string output = await IwAsync(cancellationToken, "reg", "get");
            // "global\ncountry US: DFS-FCC\n..." (the first country line is the global one)
            var match = Regex.Match(output, @"^country ([A-Z0-9]{2}):", RegexOptions.Multiline);
            return match.Success && CodePattern().IsMatch(match.Groups[1].Value) ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the country for the root helper and waits a few seconds for it to take effect. Doesn't fail when the
    /// helper isn't installed (a probe run by hand): it logs that instead.
    /// </summary>
    public async Task SetAsync(string country, CancellationToken cancellationToken)
    {
        country = country.Trim().ToUpperInvariant();
        if (!CodePattern().IsMatch(country) || country == "00")
            throw new ProbeSetupException($"\"{country}\" isn't a country code (two letters, like US or GB).");
        if (await CurrentAsync(cancellationToken) == country && File.Exists(_path) && File.ReadAllText(_path).Trim() == country)
            return;

        File.WriteAllText(_path, country + "\n");
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(250, cancellationToken);
            if (await CurrentAsync(cancellationToken) == country)
            {
                _log($"Wi-Fi: country set to {country}");
                return;
            }
        }
        _log($"Wi-Fi: saved country {country}, but it isn't in force yet (is radiosignal-probe-country.path installed?)");
    }

    private static async Task<string> IwAsync(CancellationToken cancellationToken, params string[] args)
    {
        var start = new ProcessStartInfo("iw")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("iw didn't start.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        _ = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return await stdout;
    }
}
