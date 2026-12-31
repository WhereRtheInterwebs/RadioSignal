using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>The desktop fetching probe builds from the project's GitHub releases (a fake GitHub here).</summary>
public class ProbeReleaseTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"probe-releases-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    /// <summary>Answers by URL; counts what was asked.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<string> Asked = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            lock (Asked)
                Asked.Add(url);
            Assert.False(request.Headers.UserAgent.Count == 0, "GitHub refuses requests without a User-Agent");
            return Task.FromResult(Files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private const string Api = "https://api.example.test/";
    private const string ListUrl = Api + "repos/owner/repo/releases?per_page=50";

    private static object Release(string tag, bool draft = false, bool prerelease = false, params (string Name, long Size)[] assets) => new
    {
        tag_name = tag,
        draft,
        prerelease,
        html_url = $"https://github.example.test/owner/repo/releases/tag/{tag}",
        assets = assets.Select(a => new { name = a.Name, browser_download_url = $"https://dl.example.test/{tag}/{a.Name}", size = a.Size }),
    };

    /// <summary>A release of <paramref name="version"/> with an arm64 bundle, and the bundle's bytes.</summary>
    private static byte[] Publish(FakeGitHub github, string version, out object release, string? manifestSha = null, string runtime = "linux-arm64")
    {
        byte[] bundle = new byte[300_000];
        new Random(version.GetHashCode()).NextBytes(bundle);
        string sha = manifestSha ?? Convert.ToHexString(SHA256.HashData(bundle)).ToLowerInvariant();
        string tag = $"probe-v{version}";
        // As PowerShell writes it: a BOM, lowercase keys
        byte[] manifest = Encoding.UTF8.GetPreamble().Concat(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version, runtime, file = ProbeReleaseClient.BundleName(runtime), sha256 = sha, builtAt = DateTimeOffset.UtcNow,
        })).ToArray();
        github.Files[$"https://dl.example.test/{tag}/{ProbeReleaseClient.BundleName(runtime)}"] = bundle;
        github.Files[$"https://dl.example.test/{tag}/{ProbeReleaseClient.ManifestName(runtime)}"] = manifest;
        release = Release(tag, assets: new[] { (ProbeReleaseClient.BundleName(runtime), (long)bundle.Length), (ProbeReleaseClient.ManifestName(runtime), (long)manifest.Length) });
        return bundle;
    }

    private static void List(FakeGitHub github, params object[] releases) =>
        github.Files[ListUrl] = JsonSerializer.SerializeToUtf8Bytes(releases);

    private static ProbeReleaseClient Client(FakeGitHub github) => new(new HttpClient(github), "owner/repo", new Uri(Api));

    [Fact]
    public async Task Latest_IsTheNewestProbeRelease_NotADraft_PreRelease_OrAnotherTag()
    {
        var github = new FakeGitHub();
        Publish(github, "1.2.0", out var r120);
        Publish(github, "1.10.0", out var r1100);
        List(github,
            Release("v3.0.0"),                                 // the desktop's own tags
            Release("probe-v2.0.0", draft: true),
            Release("probe-v1.11.0", prerelease: true),
            Release("probe-v9.9.9;rm"),                          // not a version the probe takes
            r120, r1100);

        var latest = await Client(github).LatestAsync(CancellationToken.None);

        Assert.Equal("1.10.0", latest!.Version); // by version, not by text
        Assert.Equal("probe-v1.10.0", latest.Tag);
        Assert.Contains(ProbeReleaseClient.BundleName("linux-arm64"), latest.Assets.Keys);
    }

    [Fact]
    public async Task TheAndroidApp_AndTheProbe_AreFoundApart_InOneRequest()
    {
        var github = new FakeGitHub();
        List(github,
            Release("android-probe-v1.0.0", assets: (ProbeReleaseClient.AndroidApkName("1.0.0"), 5L)),
            Release("android-probe-v1.0.1", assets: (ProbeReleaseClient.AndroidApkName("1.0.1"), 7L)),
            Release("native-android-2"),
            Release("probe-v1.1.1", assets: (ProbeReleaseClient.PiImageName("1.1.1"), 9L)));

        var latest = await Client(github).LatestSetAsync(CancellationToken.None);

        Assert.Equal(("1.0.1", "1.1.1"), (latest.Android!.Version, latest.Probe!.Version));
        Assert.Equal(7, latest.Android.Assets["radiosignal-probe-android-1.0.1.apk"].Size);
        Assert.Equal(9, latest.Probe.Assets["radiosignal-probe-1.1.1-arm64-lite.img.xz"].Size);
        Assert.Single(github.Asked);
    }

    [Fact]
    public async Task NoProbeRelease_IsNull()
    {
        var github = new FakeGitHub();
        List(github, Release("v1.0.0"));
        Assert.Null(await Client(github).LatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ABundle_IsKept_LikeALocalBuild_OnceItsHashChecksOut()
    {
        var github = new FakeGitHub();
        byte[] bundle = Publish(github, "1.1.0", out var release);
        List(github, release);
        var client = Client(github);
        var latest = (await client.LatestAsync(CancellationToken.None))!;

        Assert.True(await client.DownloadAsync(latest, "linux-arm64", _folder, CancellationToken.None));

        Assert.Equal(bundle, File.ReadAllBytes(Path.Combine(_folder, "radiosignal-probe-linux-arm64.tar.gz")));
        // The manifest beside it reads the way the update service reads a local build's
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(_folder, "radiosignal-probe-linux-arm64.json")));
        var fields = manifest.RootElement.EnumerateObject().ToDictionary(p => p.Name.ToLowerInvariant(), p => p.Value.ToString());
        Assert.Equal(("1.1.0", "linux-arm64", "radiosignal-probe-linux-arm64.tar.gz"), (fields["version"], fields["runtime"], fields["file"]));
        Assert.Empty(Directory.GetFiles(_folder, "*.partial"));

        // The same version again: nothing downloaded twice
        int before = github.Asked.Count(u => u.EndsWith(".tar.gz"));
        Assert.True(await client.DownloadAsync(latest, "linux-arm64", _folder, CancellationToken.None));
        Assert.Equal(before, github.Asked.Count(u => u.EndsWith(".tar.gz")));
    }

    [Fact]
    public async Task ADamagedBundle_IsNotKept()
    {
        var github = new FakeGitHub();
        Publish(github, "1.1.0", out var release, manifestSha: new string('0', 64));
        List(github, release);
        var client = Client(github);
        var latest = (await client.LatestAsync(CancellationToken.None))!;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(latest, "linux-arm64", _folder, CancellationToken.None));
        Assert.Contains("SHA-256", ex.Message);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task AManifestForAnotherVersion_IsRefused()
    {
        var github = new FakeGitHub();
        Publish(github, "1.1.0", out _);
        // The tag says 1.2.0, its manifest 1.1.0
        github.Files["https://dl.example.test/probe-v1.2.0/radiosignal-probe-linux-arm64.json"] =
            github.Files["https://dl.example.test/probe-v1.1.0/radiosignal-probe-linux-arm64.json"];
        github.Files["https://dl.example.test/probe-v1.2.0/radiosignal-probe-linux-arm64.tar.gz"] =
            github.Files["https://dl.example.test/probe-v1.1.0/radiosignal-probe-linux-arm64.tar.gz"];
        List(github, Release("probe-v1.2.0", assets: new[] { ("radiosignal-probe-linux-arm64.tar.gz", 300_000L), ("radiosignal-probe-linux-arm64.json", 200L) }));
        var client = Client(github);
        var latest = (await client.LatestAsync(CancellationToken.None))!;

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(latest, "linux-arm64", _folder, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_folder, "radiosignal-probe-linux-arm64.tar.gz")));
    }

    [Fact]
    public async Task ARuntimeTheReleaseHasNoBuildFor_IsFalse()
    {
        var github = new FakeGitHub();
        Publish(github, "1.1.0", out var release);
        List(github, release);
        var client = Client(github);
        var latest = (await client.LatestAsync(CancellationToken.None))!;
        Assert.False(await client.DownloadAsync(latest, "linux-arm", _folder, CancellationToken.None));
    }
}
