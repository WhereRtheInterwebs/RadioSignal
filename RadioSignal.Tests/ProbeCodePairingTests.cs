using System;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Pairing a probe without a camera (the Windows / Linux probe) by typing the desktop's 6-digit code into it: SPAKE2
/// over the code (<see cref="ProbeCodePake"/>), then the same offer as QR pairing over the LAN.
/// </summary>
public class ProbeCodePairingTests
{
    // ---- The group and the exchange ----------------------------------------------------------------------------------

    [Fact]
    public void Group_IsTheSafePrimeOfRfc3526_AndTwoGeneratesTheOrderQSubgroup()
    {
        Assert.Equal(2048, (int)ProbeCodePake.P.GetBitLength());
        Assert.True(IsProbablePrime(ProbeCodePake.P), "p is prime");
        Assert.True(IsProbablePrime(ProbeCodePake.Q), "q = (p-1)/2 is prime");
        Assert.True(BigInteger.ModPow(ProbeCodePake.G, ProbeCodePake.Q, ProbeCodePake.P).IsOne);
        Assert.True(ProbeCodePake.InGroup(ProbeCodePake.M));
        Assert.True(ProbeCodePake.InGroup(ProbeCodePake.N));
        Assert.NotEqual(ProbeCodePake.M, ProbeCodePake.N);
    }

    [Fact]
    public void SameCode_GivesBothSidesTheSameSecret()
    {
        var desktop = ProbeCodePake.ForDesktop("525823");
        var probe = ProbeCodePake.ForProbe("525 823");

        Assert.Equal(desktop.SecretFrom(probe.Share), probe.SecretFrom(desktop.Share));
    }

    [Fact]
    public void DifferentCodes_GiveDifferentSecrets()
    {
        var desktop = ProbeCodePake.ForDesktop("525823");
        var probe = ProbeCodePake.ForProbe("525824");

        Assert.NotEqual(desktop.SecretFrom(probe.Share), probe.SecretFrom(desktop.Share));
    }

    [Fact]
    public void SharesOutsideTheGroup_AreRefused()
    {
        var probe = ProbeCodePake.ForProbe("525823");
        Assert.Throws<IOException>(() => probe.SecretFrom(ProbeCodePake.Encode(BigInteger.One)));
        Assert.Throws<IOException>(() => probe.SecretFrom(ProbeCodePake.Encode(ProbeCodePake.P - 1)));
        Assert.Throws<IOException>(() => probe.SecretFrom(new byte[ProbeCodePake.ElementBytes]));
        Assert.Throws<IOException>(() => probe.SecretFrom(new byte[10]));
    }

    // ---- Pairing over the LAN ----------------------------------------------------------------------------------------

    private sealed class Probe : IDisposable
    {
        public string? Code;
        public PairedDesktop? Stored;
        public bool? Used;
        public readonly ProbeLanResponder Responder;

        public Probe(string? code)
        {
            Code = code;
            Responder = new ProbeLanResponder("pc-1", "Attic PC", () => Stored?.ServerId, port: 0, log: _ => { })
            {
                PendingCode = () => Code,
                CodeUsed = worked => { Used = worked; Code = null; },
                StorePairing = p => Stored = p,
            };
            Responder.Start();
        }

        public void Dispose() => Responder.Dispose();
    }

    private static (string, string) PairWithCode(ProbeDeviceRegistry registry, ProbePairingCode code, int port, string typed) =>
        ProbeLanPairing.PairPhoneWithCode("127.0.0.1", port, registry.ServerId, "SEVEN", typed, (id, name) =>
        {
            var (token, device) = registry.PairOverLan(code.Secret, id, name, $"127.0.0.1:{port}");
            return new ProbeLanPairOffer(token, registry.ServerId, registry.ServerName, device.LanKey!, "pin-1", "https://192.168.5.2:5307", code.Address, "signer-1");
        }, TimeSpan.FromSeconds(10));

    private static void WithRegistry(Action<ProbeDeviceRegistry, ProbePairingCode> test)
    {
        string path = Path.Combine(Path.GetTempPath(), $"probe-devices-{Guid.NewGuid():N}.json");
        try
        {
            var registry = new ProbeDeviceRegistry(path);
            test(registry, registry.StartPairing("https://radio.example.com"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ProbeWithTheCodeTypedIn_TellsThePollingDesktop_ThenPairsByTheCode() => WithRegistry((registry, code) =>
    {
        using var probe = new Probe(code.Code);

        // The desktop's usual poll (the QR code's secret) learns that a code is typed in
        var waiting = Assert.Throws<ProbeLanException>(() => ProbeLanPairing.PairPhone("127.0.0.1", probe.Responder.Port, registry.ServerId, "SEVEN",
            code.Secret, (_, _) => throw new InvalidOperationException("must not be reached"), TimeSpan.FromSeconds(5)));
        Assert.Equal(ProbeLanRefusal.AwaitingCode, waiting.Refusal);

        var (deviceId, name) = PairWithCode(registry, code, probe.Responder.Port, code.Code);

        Assert.Equal(("pc-1", "Attic PC"), (deviceId, name));
        WaitUntil(() => probe.Used == true); // the probe notes it after it answers
        var stored = Assert.IsType<PairedDesktop>(probe.Stored);
        var device = registry.Find("pc-1")!;
        Assert.Equal(device.LanKey, stored.LanKey);
        Assert.Equal("https://radio.example.com", stored.Address); // from the offer: no QR code to take it from
        Assert.Equal("pin-1", stored.KeyPin);
        Assert.Equal("https://192.168.5.2:5307", stored.LanAddress);
        Assert.Equal("signer-1", stored.UpdateSigner); // the key its updates must be signed with
        Assert.Equal("pc-1", registry.Authenticate(stored.DeviceToken)?.DeviceId);
        Assert.Null(registry.ActiveCode); // works once
    });

    [Fact]
    public void WrongCodeTypedIn_FailsOnBothSides_AndTheProbeDropsIt() => WithRegistry((registry, code) =>
    {
        string wrong = code.Code == "000000" ? "111111" : "000000";
        using var probe = new Probe(wrong);

        var ex = Assert.Throws<ProbeLanException>(() => PairWithCode(registry, code, probe.Responder.Port, code.Code));

        Assert.Equal(ProbeLanRefusal.WrongCode, ex.Refusal);
        Assert.Equal("pc-1", ex.DeviceId);
        Assert.Null(probe.Stored);
        Assert.Null(registry.Find("pc-1"));
        Assert.NotNull(registry.ActiveCode); // a wrong try, not the end of the code
        WaitUntil(() => probe.Used == false);
        Assert.Null(probe.Code);

        // Dropped: the next poll finds no code typed in
        var again = Assert.Throws<ProbeLanException>(() => PairWithCode(registry, code, probe.Responder.Port, code.Code));
        Assert.Equal(ProbeLanRefusal.NotPaired, again.Refusal);
    });

    [Fact]
    public void DesktopWithAnotherCode_CannotPairAProbeWaitingForACode() => WithRegistry((registry, code) =>
    {
        using var probe = new Probe(code.Code);

        // An impostor on the LAN guessing: one guess, and the code is gone
        var ex = Assert.Throws<ProbeLanException>(() => ProbeLanPairing.PairPhoneWithCode("127.0.0.1", probe.Responder.Port, registry.ServerId, "SEVEN",
            code.Code == "123456" ? "654321" : "123456", (_, _) => throw new InvalidOperationException("must not be reached"), TimeSpan.FromSeconds(10)));

        Assert.Equal(ProbeLanRefusal.WrongCode, ex.Refusal);
        WaitUntil(() => probe.Code == null);
        Assert.Null(probe.Stored);
    });

    [Fact]
    public void ProbeWithoutACode_AnswersAsBefore() => WithRegistry((registry, code) =>
    {
        using var probe = new Probe(null);

        var ex = Assert.Throws<ProbeLanException>(() => ProbeLanPairing.PairPhone("127.0.0.1", probe.Responder.Port, registry.ServerId, "SEVEN",
            code.Secret, (_, _) => throw new InvalidOperationException("must not be reached"), TimeSpan.FromSeconds(5)));
        Assert.Equal(ProbeLanRefusal.NotPaired, ex.Refusal);

        var byCode = Assert.Throws<ProbeLanException>(() => PairWithCode(registry, code, probe.Responder.Port, code.Code));
        Assert.Equal(ProbeLanRefusal.NotPaired, byCode.Refusal);
    });

    [Fact]
    public void WrongCodes_CountAgainstTheDesktopsCode() => WithRegistry((registry, _) =>
    {
        for (int i = 1; i < ProbeDeviceRegistry.MaxCodeAttempts; i++)
            Assert.True(registry.WrongCodeTyped());
        Assert.False(registry.WrongCodeTyped());
        Assert.Null(registry.ActiveCode);
    });

    private static void WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                Assert.Fail("timed out");
            System.Threading.Thread.Sleep(10);
        }
    }

    private static bool IsProbablePrime(BigInteger n)
    {
        BigInteger d = n - 1;
        int r = 0;
        while (d.IsEven)
        {
            d >>= 1;
            r++;
        }
        for (int i = 0; i < 16; i++)
        {
            var a = new BigInteger(RandomNumberGenerator.GetBytes(260), isUnsigned: true) % (n - 3) + 2;
            var x = BigInteger.ModPow(a, d, n);
            if (x.IsOne || x == n - 1)
                continue;
            bool composite = true;
            for (int j = 1; j < r; j++)
            {
                x = BigInteger.ModPow(x, 2, n);
                if (x == n - 1)
                {
                    composite = false;
                    break;
                }
            }
            if (composite)
                return false;
        }
        return true;
    }
}
