using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// A release on GitHub: of the probe (tag probe-v{Version}, with a bundle and manifest per runtime and a Raspberry Pi
/// image) or of the Android probe app (tag android-probe-v{Version}, with its APK).
/// </summary>
public sealed record ProbeRelease(string Version, string Tag, string PageUrl, IReadOnlyDictionary<string, (string Url, long Size)> Assets);

/// <summary>The newest release of each, null where there's none.</summary>
public sealed record ProbeReleaseSet(ProbeRelease? Probe, ProbeRelease? Android);

/// <summary>
/// Reads the probe releases of this project's GitHub repository (the probe-release workflow publishes them), and
/// mirrors a release's bundle for one runtime into a folder laid out like a local build's (publish\probe-update):
/// radiosignal-probe-{runtime}.tar.gz with its .json manifest beside it. The bundle is checked against the
/// manifest's size and SHA-256 before it's kept; the desktop signs it with its own key when it sends it to a probe.
/// </summary>
public sealed class ProbeReleaseClient
{
    public const string TagPrefix = "probe-v";

    /// <summary>The Android app's releases (.github/workflows/android-probe-release.yml).</summary>
    public const string AndroidTagPrefix = "android-probe-v";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The largest bundle taken (a probe build is ~40 MB).</summary>
    private const long MaxBundleBytes = 256L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly string _repository;

    /// <param name="repository">"owner/name".</param>
    /// <param name="api">The GitHub API's base (https://api.github.com).</param>
    public ProbeReleaseClient(HttpClient http, string repository, Uri api)
    {
        _http = http;
        _repository = repository;
        Api = api;
    }

    public Uri Api { get; }

    public static string BundleName(string runtime) => $"radiosignal-probe-{runtime}.tar.gz";

    public static string ManifestName(string runtime) => $"radiosignal-probe-{runtime}.json";

    /// <summary>The Windows probe: a zip people unpack themselves (it doesn't update from the desktop, so no manifest).</summary>
    public const string WindowsZipName = "radiosignal-probe-win-x64.zip";

    /// <summary>The ready-to-flash Raspberry Pi image. The workflow attaches it some minutes after the bundles.</summary>
    public static string PiImageName(string version) => $"radiosignal-probe-{version}-arm64-lite.img.xz";

    public static string AndroidApkName(string version) => $"radiosignal-probe-android-{version}.apk";

    /// <summary>The newest published probe release (not a draft or pre-release), or null when there's none.</summary>
    public async Task<ProbeRelease?> LatestAsync(CancellationToken cancellationToken) =>
        (await LatestSetAsync(cancellationToken)).Probe;

    /// <summary>The newest published release of the probe and of the Android app, from one request.</summary>
    public async Task<ProbeReleaseSet> LatestSetAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Api, $"repos/{_repository}/releases?per_page=50"));
        Headers(request);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {_repository}'s releases.");
        var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(await response.Content.ReadAsStreamAsync(cancellationToken), Json, cancellationToken)
            ?? new();
        return new ProbeReleaseSet(Newest(releases, TagPrefix), Newest(releases, AndroidTagPrefix));
    }

    private static ProbeRelease? Newest(List<GitHubRelease> releases, string tagPrefix)
    {
        ProbeRelease? best = null;
        foreach (var r in releases)
        {
            if (r.Draft || r.Prerelease || r.TagName is not { } tag || !tag.StartsWith(tagPrefix, StringComparison.Ordinal))
                continue;
            string version = tag[tagPrefix.Length..];
            if (!ProbeUpdateSigner.IsSafeVersion(version) || best != null && !ProbeVersion.IsNewer(version, best.Version))
                continue;
            var assets = (r.Assets ?? new())
                .Where(a => a.Name != null && a.BrowserDownloadUrl != null)
                .GroupBy(a => a.Name!).ToDictionary(g => g.Key, g => (g.First().BrowserDownloadUrl!, g.First().Size));
            best = new ProbeRelease(version, tag, r.HtmlUrl ?? "", assets);
        }
        return best;
    }

    /// <summary>
    /// Puts <paramref name="release"/>'s bundle for <paramref name="runtime"/> in <paramref name="folder"/>, unless the
    /// same version is there already. Returns false when the release has no build for that runtime. Throws
    /// <see cref="InvalidDataException"/> when what arrived doesn't match its manifest (nothing is kept then).
    /// </summary>
    public async Task<bool> DownloadAsync(ProbeRelease release, string runtime, string folder, CancellationToken cancellationToken)
    {
        if (!release.Assets.TryGetValue(ManifestName(runtime), out var manifestAsset) ||
            !release.Assets.TryGetValue(BundleName(runtime), out var bundleAsset))
            return false;

        var manifest = await GetManifestAsync(manifestAsset.Url, cancellationToken);
        if (manifest.Version != release.Version || !string.Equals(manifest.Runtime, runtime, StringComparison.OrdinalIgnoreCase) ||
            manifest.File != BundleName(runtime) || manifest.Sha256 is not { Length: 64 } sha)
            throw new InvalidDataException($"The {runtime} manifest of {release.Tag} doesn't describe its bundle.");

        Directory.CreateDirectory(folder);
        string manifestPath = Path.Combine(folder, ManifestName(runtime));
        string bundlePath = Path.Combine(folder, BundleName(runtime));
        if (ReadManifest(manifestPath) is { } have && have.Version == release.Version && have.Sha256 == sha && File.Exists(bundlePath))
            return true;

        if (bundleAsset.Size is <= 0 or > MaxBundleBytes)
            throw new InvalidDataException($"The {runtime} bundle of {release.Tag} is {bundleAsset.Size} bytes.");
        string partial = bundlePath + ".partial";
        try
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, bundleAsset.Url))
            {
                Headers(request);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = File.Create(partial);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxBundleBytes)
                        throw new InvalidDataException($"The {runtime} bundle of {release.Tag} is larger than it said.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                string got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (got != sha)
                    throw new InvalidDataException($"The {runtime} bundle of {release.Tag} doesn't match its SHA-256: it was damaged on the way, or changed.");
            }
            // The bundle first, then the manifest that points at it: a reader never sees a manifest without its bundle
            File.Move(partial, bundlePath, overwrite: true);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, Json));
            return true;
        }
        finally
        {
            try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<BundleManifest> GetManifestAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        Headers(request);
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        // The manifest is a few hundred bytes; PowerShell may have written a BOM
        string text = (await response.Content.ReadAsStringAsync(cancellationToken)).TrimStart('\uFEFF');
        return JsonSerializer.Deserialize<BundleManifest>(text, Json) ?? throw new InvalidDataException("An empty manifest.");
    }

    private static BundleManifest? ReadManifest(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<BundleManifest>(File.ReadAllText(path).TrimStart('\uFEFF'), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Headers(HttpRequestMessage request)
    {
        // GitHub's API refuses requests without a User-Agent
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("RadioSignal-desktop", "1.0"));
    }

    public sealed record BundleManifest(string? Version, string? Runtime, string? File, string? Sha256, DateTimeOffset? BuiltAt);

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("assets")] List<GitHubAsset>? Assets);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
        [property: JsonPropertyName("size")] long Size);
}
