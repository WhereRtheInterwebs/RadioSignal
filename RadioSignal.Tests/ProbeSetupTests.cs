using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Setting up a headless probe over Bluetooth: the setup-code exchange, owner mode, sealed requests, the guess limit,
/// and the GATT piecing (<see cref="ProbeSetupServer"/>, <see cref="ProbeSetupClient"/>, <see cref="ProbeSetupAssembler"/>).
/// </summary>
public class ProbeSetupTests
{
    private const string Code = "12345678";
    internal const string ServerId = "desktop-1";
    internal const string LanKey = "lan-key-abcdefghijklmnopqrstuvwxyz";

    internal sealed class FakeProbe : IProbeSetupHandler
    {
        public bool Paired;
        public string? Code = ProbeSetupTests.Code;
        public List<ProbeSetupRequest> Requests = new();
        public List<bool> OwnerFlags = new();

        public ProbeSetupAbout About() => new("probe-1", "Attic Pi", Paired, Paired ? ServerId : null, Paired ? "DESKTOP" : null,
            !Paired && Code != null, 0, "test", Open: !Paired && Code == null);

        public string? SetupCode => Paired ? null : Code;

        public string? OwnerKey(string serverId) => Paired && serverId == ServerId ? LanKey : null;

        public Task<ProbeSetupReply> HandleAsync(ProbeSetupRequest request, bool owner, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            OwnerFlags.Add(owner);
            return Task.FromResult(request.Op switch
            {
                "scan" => new ProbeSetupReply(true, Networks: Enumerable.Range(0, 40).Select(i => new ProbeWifiNetwork($"Network number {i}", 100 - i, true, false)).ToList()),
                _ => new ProbeSetupReply(true, Status: new ProbeSetupStatus("probe-1", "Attic Pi", null, null, null, "192.168.1.40:5317", new() { "wlan0 192.168.1.40" }, null)),
            });
        }
    }

    private static (ProbeSetupServer Server, ProbeSetupClient Client, Func<DateTime> Now, Action<TimeSpan> Advance) Pair(FakeProbe probe)
    {
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var server = new ProbeSetupServer(probe, () => now);
        // Through the GATT pieces and back, as over the air
        var client = new ProbeSetupClient(async (request, token) =>
        {
            var assembler = new ProbeSetupAssembler();
            (byte Seq, byte[] Message)? whole = null;
            foreach (byte[] piece in ProbeSetupGatt.Piece(7, request))
                whole = assembler.Write(piece, 0);
            Assert.NotNull(whole);
            byte[] reply = await server.HandleAsync(whole!.Value.Message, token);
            Assert.True(reply.Length <= ProbeSetupGatt.MaxReply, $"reply of {reply.Length} bytes");
            return reply;
        });
        return (server, client, () => now, d => now += d);
    }

    [Fact]
    public async Task RightSetupCode_OpensASession_AndRequestsGoThrough()
    {
        var probe = new FakeProbe();
        var (server, client, _, _) = Pair(probe);

        var about = await client.AboutAsync();
        Assert.True(about.SetupCode);
        await client.AuthenticateAsync(about.DeviceId, "1234-5678", null);
        var reply = await client.CallAsync(new ProbeSetupRequest("wifi-add", Ssid: "Home", Password: "secret pass"));

        Assert.True(reply.Ok);
        Assert.True(server.HasSession);
        Assert.False(client.IsOwner);
        Assert.Equal("secret pass", Assert.Single(probe.Requests).Password);
        Assert.False(probe.OwnerFlags[0]);
    }

    [Fact]
    public async Task WrongSetupCode_IsRefused_AndNoRequestGetsThrough()
    {
        var probe = new FakeProbe();
        var (server, client, _, _) = Pair(probe);

        var ex = await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", "87654321", null));
        Assert.Contains("Wrong setup code", ex.Message);
        Assert.False(server.HasSession);
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.CallAsync(new ProbeSetupRequest("status")));
        Assert.Empty(probe.Requests);
    }

    [Fact]
    public async Task AfterFreeGuesses_EachNextGuessWaits_AndTheRightCodeResetsTheCount()
    {
        var probe = new FakeProbe();
        var (server, client, _, advance) = Pair(probe);

        for (int i = 0; i < ProbeSetupServer.FreeGuesses; i++)
            await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", "00000000", null));
        Assert.Equal(30, server.WaitSeconds);
        // Even the right code waits now
        var waiting = await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", Code, null));
        Assert.Equal(30, waiting.WaitSeconds);
        Assert.Equal(30, (await client.AboutAsync()).WaitSeconds);

        advance(TimeSpan.FromSeconds(31));
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", "00000000", null));
        Assert.Equal(60, server.WaitSeconds); // doubled

        advance(TimeSpan.FromSeconds(61));
        await client.AuthenticateAsync("probe-1", Code, null);
        Assert.Equal(0, server.WaitSeconds);
    }

    [Fact]
    public async Task HelloWithoutConfirm_StillCountsAsAGuess()
    {
        // Someone who checks the probe's confirmation and never confirms still used up a guess
        var probe = new FakeProbe();
        var server = new ProbeSetupServer(probe);
        for (int i = 0; i < ProbeSetupServer.FreeGuesses; i++)
        {
            var pake = ProbeCodePake.ForDesktop(ProbeCodePake.PasswordScalar("whatever", "x"));
            byte[] hello = new byte[2 + ProbeCodePake.ElementBytes];
            hello[0] = 0x01;
            pake.Share.CopyTo(hello, 2);
            await server.HandleAsync(hello);
        }
        Assert.True(server.WaitSeconds > 0);
    }

    [Fact]
    public async Task PairedProbe_RefusesTheSetupCode_ButTakesItsDesktopsLanKey()
    {
        var probe = new FakeProbe { Paired = true };
        var (_, client, _, _) = Pair(probe);

        var about = await client.AboutAsync();
        Assert.False(about.SetupCode);
        var refused = await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", Code, null));
        Assert.Contains("only that desktop", refused.Message);
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", LanKey, "another-desktop"));
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateAsync("probe-1", "a-wrong-key", ServerId));

        await client.AuthenticateAsync("probe-1", LanKey, ServerId);
        Assert.True(client.IsOwner);
        Assert.True((await client.CallAsync(new ProbeSetupRequest("unpair"))).Ok);
        Assert.True(probe.OwnerFlags.Single());
    }

    [Fact]
    public async Task Unpair_NeedsOwnerMode()
    {
        var probe = new FakeProbe();
        var (_, client, _, _) = Pair(probe);
        await client.AuthenticateAsync("probe-1", Code, null);

        var reply = await client.CallAsync(new ProbeSetupRequest("unpair"));

        Assert.False(reply.Ok);
        Assert.Empty(probe.Requests);
    }

    [Fact]
    public async Task ALongScan_IsCutToFitOneRead()
    {
        var probe = new FakeProbe();
        var (_, client, _, _) = Pair(probe);
        await client.AuthenticateAsync("probe-1", Code, null);

        var reply = await client.CallAsync(new ProbeSetupRequest("scan"));

        Assert.True(reply.Ok);
        Assert.True(reply.Truncated);
        Assert.InRange(reply.Networks!.Count, 3, 39);
        Assert.Equal("Network number 0", reply.Networks[0].Ssid); // the strongest kept
    }

    [Fact]
    public async Task ASessionIdleTooLong_Ends()
    {
        var probe = new FakeProbe();
        var (_, client, _, advance) = Pair(probe);
        await client.AuthenticateAsync("probe-1", Code, null);

        advance(ProbeSetupServer.SessionIdle + TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<ProbeSetupException>(() => client.CallAsync(new ProbeSetupRequest("status")));
        Assert.Contains("connect again", ex.Message);
    }

    [Fact]
    public async Task AReplayedRequest_DoesNotOpen()
    {
        var probe = new FakeProbe();
        var server = new ProbeSetupServer(probe);
        byte[]? lastRequest = null;
        var client = new ProbeSetupClient(async (request, token) =>
        {
            lastRequest = request;
            return await server.HandleAsync(request, token);
        });
        await client.AuthenticateAsync("probe-1", Code, null);
        await client.CallAsync(new ProbeSetupRequest("wifi-add", Ssid: "Home"));

        byte[] reply = await server.HandleAsync(lastRequest!);

        Assert.Equal(0x8F, reply[0]);
        Assert.Single(probe.Requests);
        Assert.False(server.HasSession);
    }

    // ---- Open setup: no code on the probe ----------------------------------------------------------------------------

    [Fact]
    public async Task ProbeWithoutACode_IsOpen_AndSealsRequestsAnyway()
    {
        var probe = new FakeProbe { Code = null };
        var server = new ProbeSetupServer(probe);
        var frames = new List<byte[]>();
        var client = new ProbeSetupClient(async (request, token) =>
        {
            frames.Add(request);
            return await server.HandleAsync(request, token);
        });

        var about = await client.AboutAsync();
        Assert.True(about.Open);
        Assert.False(about.SetupCode);
        await client.AuthenticateOpenAsync(about.DeviceId);
        Assert.True((await client.CallAsync(new ProbeSetupRequest("wifi-add", Ssid: "Home", Password: "secret pass"))).Ok);

        Assert.Equal("secret pass", probe.Requests.Single().Password);
        Assert.DoesNotContain(frames, f => System.Text.Encoding.UTF8.GetString(f).Contains("secret pass"));
        Assert.Equal(0, server.WaitSeconds); // open hellos aren't guesses
    }

    [Fact]
    public async Task OpenSetup_IsRefusedWhenTheProbeHasACode_OrIsPaired()
    {
        var withCode = new FakeProbe();
        var (_, client, _, _) = Pair(withCode);
        var ex = await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateOpenAsync("probe-1"));
        Assert.Contains("setup code", ex.Message);

        var paired = new FakeProbe { Code = null, Paired = true };
        (_, client, _, _) = Pair(paired);
        await Assert.ThrowsAsync<ProbeSetupException>(() => client.AuthenticateOpenAsync("probe-1"));
        Assert.Empty(paired.Requests);
    }

    [Fact]
    public async Task OpenSession_CantUnpair()
    {
        var probe = new FakeProbe { Code = null };
        var (_, client, _, _) = Pair(probe);
        await client.AuthenticateOpenAsync("probe-1");

        Assert.False((await client.CallAsync(new ProbeSetupRequest("unpair"))).Ok);
        Assert.False(client.IsOwner);
    }

    [Fact]
    public void Registry_KeepsARevokedProbesLanKey_UntilItPairsAgainOrForgets()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"probe-registry-{Guid.NewGuid():N}.json");
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            var code = registry.StartPairing("https://desktop.example");
            var (_, device) = registry.Pair(code.Code, "pi-1", "Attic Pi");
            Assert.Null(registry.RevokedLanKey("pi-1"));

            Assert.True(registry.Revoke("pi-1"));
            Assert.Equal(device.LanKey, registry.RevokedLanKey("pi-1"));
            Assert.Equal(device.LanKey, new ProbeDeviceRegistry(path).RevokedLanKey("pi-1")); // kept in the file

            code = registry.StartPairing("https://desktop.example");
            registry.Pair(code.Code, "pi-1", "Attic Pi");
            Assert.Null(registry.RevokedLanKey("pi-1"));

            registry.Revoke("pi-1");
            registry.ForgetRevoked("pi-1");
            Assert.Null(registry.RevokedLanKey("pi-1"));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void Assembler_TakesPiecesSplitAcrossPreparedWrites()
    {
        byte[] message = Enumerable.Range(0, 700).Select(i => (byte)i).ToArray();
        var assembler = new ProbeSetupAssembler();
        (byte Seq, byte[] Message)? whole = null;
        foreach (byte[] piece in ProbeSetupGatt.Piece(3, message))
        {
            // As a long write on a 23-byte MTU: 18-byte blobs at increasing offsets
            for (int offset = 0; offset < piece.Length; offset += 18)
            {
                var result = assembler.Write(piece.AsSpan(offset, Math.Min(18, piece.Length - offset)), offset);
                if (result != null)
                    whole = result;
            }
        }

        Assert.NotNull(whole);
        Assert.Equal(3, whole!.Value.Seq);
        Assert.Equal(message, whole.Value.Message);
    }

    [Fact]
    public void Assembler_StartsOverOnANewSeq()
    {
        var assembler = new ProbeSetupAssembler();
        var first = ProbeSetupGatt.Piece(1, new byte[400]);
        Assert.Null(assembler.Write(first[0], 0)); // abandoned halfway

        var second = ProbeSetupGatt.Piece(2, new byte[] { 1, 2, 3 });
        var whole = assembler.Write(second[0], 0);

        Assert.Equal(new byte[] { 1, 2, 3 }, whole!.Value.Message);
    }
}
