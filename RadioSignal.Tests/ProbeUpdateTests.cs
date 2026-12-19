using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using RadioSignal.Remote;
using Xunit;
using ToneRadio = RadioSignal.Tests.RemoteProbeTests.ToneRadio;

namespace RadioSignal.Tests;

/// <summary>
/// Updating a probe's software from its paired desktop over the LAN: the update link (its own LAN hello, the same LAN
/// key), the bundle staged on the probe, and the desktop's signature.
/// </summary>
public class ProbeUpdateTests
{
    private const string ServerId = "desktop-a";
    private static readonly string Key = ProbeLanSecurity.NewKey();

    /// <summary>A probe's update side that keeps what it's sent in memory.</summary>
    internal sealed class MemoryTarget : IProbeUpdateTarget
    {
        public string Version { get; init; } = "2026.1201.0900+aaaaaaa";
        public string? RefuseWith { get; init; }
        public ProbeUpdateOffer? Offer;
        public byte[]? Staged;
        public int Aborted;

        public ProbeUpdateInfo Info() => new(Version, "linux-arm64", true);

        public IProbeUpdateStaging Begin(ProbeUpdateOffer offer)
        {
            if (RefuseWith != null)
                throw new InvalidOperationException(RefuseWith);
            if (ProbeUpdateSigner.Verify(offer, offer.SignerKey) is { } bad)
                throw new InvalidOperationException(bad);
            Offer = offer;
            return new Staging(this);
        }

        private sealed class Staging(MemoryTarget owner) : IProbeUpdateStaging
        {
            private readonly MemoryStream _data = new();
            private bool _done;

            public void Write(ReadOnlySpan<byte> data) => _data.Write(data);

            public string Commit()
            {
                byte[] all = _data.ToArray();
                if (Convert.ToHexString(SHA256.HashData(all)).ToLowerInvariant() != owner.Offer!.Sha256)
                    throw new InvalidOperationException("damaged");
                owner.Staged = all;
                _done = true;
                return "staged";
            }

            public void Dispose()
            {
                if (!_done)
                    Interlocked.Increment(ref owner.Aborted);
            }
        }
    }

    internal static (ProbeUpdateOffer Offer, byte[] Bundle) SignedBundle(ProbeUpdateSigner signer, int size = 700_000, string version = "2026.1214.1530+bbbbbbb")
    {
        byte[] bundle = new byte[size];
        new Random(5).NextBytes(bundle);
        string sha = Convert.ToHexString(SHA256.HashData(bundle)).ToLowerInvariant();
        return (signer.Sign(version, "linux-arm64", bundle.Length, sha), bundle);
    }

    private static string Push(int port, ProbeUpdateOffer offer, byte[] bundle, string serverId = ServerId, string? key = null, List<long>? progress = null) =>
        ProbeUpdateClient.Push("127.0.0.1", port, serverId, id => id == "phone-1" ? key ?? Key : null, "phone-1", offer, new MemoryStream(bundle),
            sent => progress?.Add(sent));

    [Fact]
    public void Update_ReachesARunningProbe_BesideItsSession()
    {
        var target = new MemoryTarget();
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
            UpdateTarget = target,
        };
        phone.Start();
        using var session = RemoteProbeRadio.ConnectLan("127.0.0.1", phone.Port, ServerId, id => id == "phone-1" ? Key : null, TimeSpan.FromSeconds(5));
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);
        var progress = new List<long>();

        string reply = Push(phone.Port, offer, bundle, progress: progress);

        Assert.Equal("staged", reply);
        Assert.Equal(bundle, target.Staged);
        Assert.Equal(offer, target.Offer);
        Assert.Equal(bundle.Length, progress.Last());
        // The probe session wasn't replaced: it still answers
        Assert.NotNull(phone.ClientEndPoint);
        session.CarrierFrequencyMHz = 433.92;
    }

    [Fact]
    public void QueryInfo_SaysWhatTheProbeRuns()
    {
        var target = new MemoryTarget { Version = "1.2.3+abc" };
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
            UpdateTarget = target,
        };
        phone.Start();

        var info = ProbeUpdateClient.QueryInfo("127.0.0.1", phone.Port, ServerId, _ => Key, "phone-1", TimeSpan.FromSeconds(5));

        Assert.Equal("1.2.3+abc", info.Version);
        Assert.Equal("linux-arm64", info.Runtime);
        Assert.True(info.CanUpdate);
    }

    [Fact]
    public void Update_ReachesAProbeWithNoRadio_ThroughTheResponder()
    {
        var target = new MemoryTarget();
        var identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key);
        using var responder = new ProbeLanResponder("phone-1", "Test phone", () => ServerId, port: 0, log: _ => { })
        {
            Identity = () => identity,
            UpdateTarget = target,
        };
        responder.Start();
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);

        Assert.Equal("staged", Push(responder.Port, offer, bundle));
        Assert.Equal(bundle, target.Staged);
    }

    [Fact]
    public void Update_FromAnotherDesktop_IsRefused()
    {
        var target = new MemoryTarget();
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
            UpdateTarget = target,
        };
        phone.Start();
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);

        Assert.Throws<ProbeLanException>(() => Push(phone.Port, offer, bundle, serverId: "desktop-b"));
        Assert.ThrowsAny<IOException>(() => Push(phone.Port, offer, bundle, key: ProbeLanSecurity.NewKey()));
        Assert.Null(target.Staged);
    }

    [Fact]
    public void Update_TheProbeRefuses_SaysWhy()
    {
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
            UpdateTarget = new MemoryTarget { RefuseWith = "Not enough room on the probe" },
        };
        phone.Start();
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);

        var ex = Assert.Throws<IOException>(() => Push(phone.Port, offer, bundle));
        Assert.Contains("Not enough room", ex.Message);
    }

    [Fact]
    public void Update_ToAProbeThatCantUpdate_IsRefused()
    {
        using var phone = new ProbeServer(new ToneRadio(), port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", ServerId, Key),
        };
        phone.Start();

        Assert.ThrowsAny<IOException>(() => ProbeUpdateClient.QueryInfo("127.0.0.1", phone.Port, ServerId, _ => Key, "phone-1", TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Signature_CoversTheBundle_AndTheKey()
    {
        using var desktop = ProbeUpdateSigner.CreateEphemeral();
        using var other = ProbeUpdateSigner.CreateEphemeral();
        var (offer, _) = SignedBundle(desktop);

        Assert.Null(ProbeUpdateSigner.Verify(offer, desktop.PublicKey));
        Assert.NotNull(ProbeUpdateSigner.Verify(offer, other.PublicKey));
        Assert.NotNull(ProbeUpdateSigner.Verify(offer with { Version = "9999.0101.0000+evil" }, desktop.PublicKey));
        Assert.NotNull(ProbeUpdateSigner.Verify(offer with { Sha256 = new string('0', 64) }, desktop.PublicKey));
        Assert.NotNull(ProbeUpdateSigner.Verify(offer with { Size = offer.Size + 1 }, desktop.PublicKey));
        // The pin file round-trips
        Assert.Equal(desktop.PublicKey, ProbeUpdateSigner.PublicKeyFromPem(ProbeUpdateSigner.PemFromPublicKey(desktop.PublicKey)));
    }

    [Fact]
    public void Signer_IsKeptAcrossRuns_WithItsPublicHalfBeside()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rs-update-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "probe-update-key.pem");
            string first;
            using (var signer = ProbeUpdateSigner.LoadOrCreate(path))
                first = signer.PublicKey;
            using var again = ProbeUpdateSigner.LoadOrCreate(path);

            Assert.Equal(first, again.PublicKey);
            Assert.Equal(first, ProbeUpdateSigner.PublicKeyFromPem(File.ReadAllText(ProbeUpdateSigner.PublicPathFor(path))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("2026.1214.1530+e553d35", true)]
    [InlineData("2026.1214.1530+e553d35-dirty", true)]
    [InlineData("1.0.0", true)]
    [InlineData("", false)]
    [InlineData("1.0; rm -rf /", false)]
    [InlineData("$(reboot)", false)]
    [InlineData("../x", false)]
    public void Versions_AreSafeForTheShellHelper(string version, bool safe) =>
        Assert.Equal(safe, ProbeUpdateSigner.IsSafeVersion(version));

    // ---- Over the probe's own link: however it runs, beside what it streams ----------------------------------------

    private static readonly ProbeAbout UpdatablePi = new(ProbeAbout.Linux, "1.0.0", "linux-arm64", "Raspberry Pi", CanUpdate: true);

    [Fact]
    public void AnUpdate_GoesOverTheProbeLink_WhileItStreams()
    {
        var target = new MemoryTarget();
        using var server = new ProbeServer(new ToneRadio(), port: 0, log: _ => { }) { About = () => UpdatablePi, UpdateTarget = target };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.True(remote.CanUpdateOverLink);
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer, size: 1_500_000);

        using var rx = remote.StartRx(false);
        var buffer = new byte[16384];
        rx.Read(buffer);

        var info = ProbeUpdateClient.QueryInfo(remote);
        Assert.Equal(target.Version, info.Version);
        long progress = 0;
        Assert.Equal("staged", ProbeUpdateClient.Push(remote, offer, new MemoryStream(bundle), sent => progress = sent));
        Assert.Equal(bundle, target.Staged);
        Assert.Equal(bundle.Length, progress);

        // The stream kept going through it
        rx.Read(buffer);
        Assert.True(remote.CanUpdateOverLink);
    }

    [Fact]
    public void AnUpdate_GoesOverALinkWithNoRadioBehindIt()
    {
        var target = new MemoryTarget();
        using var server = new ProbeServer(new ProbeNoRadio(), port: 0, log: _ => { }) { About = () => UpdatablePi, UpdateTarget = target };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        Assert.False(remote.HasRadio);
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);

        Assert.Equal("staged", ProbeUpdateClient.Push(remote, offer, new MemoryStream(bundle)));
        Assert.Equal(bundle, target.Staged);
    }

    [Fact]
    public void ARefusedUpdate_OverTheLink_SaysWhy_AndTheLinkStays()
    {
        var target = new MemoryTarget { RefuseWith = "An update is being installed now." };
        using var server = new ProbeServer(new ToneRadio(), port: 0, log: _ => { }) { About = () => UpdatablePi, UpdateTarget = target };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer);

        var refused = Assert.ThrowsAny<IOException>(() => ProbeUpdateClient.Push(remote, offer, new MemoryStream(bundle)));
        Assert.Contains("being installed", refused.Message);
        Assert.True(remote.CanUpdateOverLink);
        Assert.Equal(target.Version, ProbeUpdateClient.QueryInfo(remote).Version);
    }

    [Fact]
    public void ACancelledUpdate_OverTheLink_IsThrownAway_AndTheLinkStays()
    {
        var target = new MemoryTarget();
        using var server = new ProbeServer(new ToneRadio(), port: 0, log: _ => { }) { About = () => UpdatablePi, UpdateTarget = target };
        server.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
        using var signer = ProbeUpdateSigner.CreateEphemeral();
        var (offer, bundle) = SignedBundle(signer, size: 3_000_000);

        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProbeUpdateClient.Push(remote, offer, new MemoryStream(bundle), sent => { if (sent >= ProbeUpdateClient.ChunkBytes * 2) cts.Cancel(); }, cts.Token));

        // The probe drops what arrived; the next query gets a fresh answer, not the stale one
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref target.Aborted) == 0 && clock.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(20);
        Assert.Equal(1, target.Aborted);
        Assert.Null(target.Staged);
        Assert.Equal(target.Version, ProbeUpdateClient.QueryInfo(remote).Version);
        Assert.Equal("staged", ProbeUpdateClient.Push(remote, offer, new MemoryStream(bundle)));
    }

    [Fact]
    public void AProbeThatDoesntSaySo_IsNotUpdatedOverItsLink()
    {
        // An older probe (no about in its hello), or a phone: the desktop dials the LAN, or doesn't update it
        using var old = new ProbeServer(new ToneRadio(), port: 0, log: _ => { }) { UpdateTarget = new MemoryTarget() };
        old.Start();
        using var remote = RemoteProbeRadio.Connect("127.0.0.1", old.Port);
        Assert.False(remote.CanUpdateOverLink);
        Assert.ThrowsAny<IOException>(() => ProbeUpdateClient.QueryInfo(remote));

        var phone = new ProbeAbout(ProbeAbout.Android, "0.1");
        using var phoneServer = new ProbeServer(new ToneRadio(), port: 0, log: _ => { }) { About = () => phone };
        phoneServer.Start();
        using var phoneLink = RemoteProbeRadio.Connect("127.0.0.1", phoneServer.Port);
        Assert.False(phoneLink.CanUpdateOverLink);
    }
}
