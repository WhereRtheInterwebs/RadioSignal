using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using Xunit;

namespace RadioSignal.Tests;

public class ProtocolTimingIngestionTests
{
    [Fact]
    public void TestFromRtl433Flex_StandardPwm()
    {
        string flexStr = "-X 'n=Intertechno,m=OOK_PWM,s=380,l=1140,r=9000,g=1000,bits=24'";
        var sig = ProtocolSignature.FromRtl433Flex(flexStr);

        Assert.Equal("Intertechno", sig.Name);
        Assert.Equal(380.0, sig.TeShortUs);
        Assert.Equal(1140.0, sig.TeLongUs);
        Assert.Equal(6300.0, sig.SyncMinUs);
        Assert.Equal(19800.0, sig.SyncMaxUs);
        Assert.Equal(new[] { 24 }, sig.ValidBitLengths);
        Assert.False(sig.HasPilotPulseAfterSync);
        Assert.True(sig.LongHighIsOne);
    }

    [Fact]
    public void TestFromRtl433Flex_InvertedAndMultiBit()
    {
        string flexStr = "-X \"n=InvertedDevice,s=310,l=930,r=8500,bits=12,24,inv=1,tol=0.42\"";
        var sig = ProtocolSignature.FromRtl433Flex(flexStr);

        Assert.Equal("InvertedDevice", sig.Name);
        Assert.Equal(310.0, sig.TeShortUs);
        Assert.Equal(930.0, sig.TeLongUs);
        Assert.Equal(new[] { 12, 24 }, sig.ValidBitLengths);
        Assert.False(sig.LongHighIsOne);
        Assert.Equal(0.42, sig.ToleranceRatio);
    }

    [Fact]
    public void TestFromRcSwitch_Protocol1()
    {
        // rc-switch protocol 1: { 350, { 1, 31 }, { 1, 3 }, { 3, 1 }, false }
        var sig = ProtocolSignature.FromRcSwitch("rc-switch-p1", 350, (1, 31), (1, 3), (3, 1), false);

        Assert.Equal("rc-switch-p1", sig.Name);
        Assert.Equal(350.0, sig.TeShortUs);
        Assert.Equal(1050.0, sig.TeLongUs);
        Assert.Equal(7595.0, sig.SyncMinUs); // 350 * 31 * 0.70
        Assert.True(sig.LongHighIsOne);
    }

    [Fact]
    public void TestFromRcSwitch_Protocol6_Inverted()
    {
        // rc-switch protocol 6 (HT6P20B): { 450, { 23, 1 }, { 1, 2 }, { 2, 1 }, true }
        var sig = ProtocolSignature.FromRcSwitch("HT6P20B", 450, (23, 1), (1, 2), (2, 1), true);

        Assert.Equal("HT6P20B", sig.Name);
        Assert.Equal(450.0, sig.TeShortUs);
        Assert.Equal(900.0, sig.TeLongUs);
        Assert.False(sig.LongHighIsOne);
    }

    [Fact]
    public void TestJsonRoundTripAndDynamicLoading()
    {
        string json = @"
        [
          {
            ""name"": ""TestCustomRemote"",
            ""teShortUs"": 260,
            ""teLongUs"": 780,
            ""syncMinUs"": 7000,
            ""syncMaxUs"": 16000,
            ""validBitLengths"": [ 24 ],
            ""hasPilotPulseAfterSync"": false,
            ""longHighIsOne"": true,
            ""toleranceRatio"": 0.35
          }
        ]";

        int loadedCount = ProtocolDecoderEngine.LoadSignaturesFromJson(json);
        Assert.True(loadedCount >= 1);

        var registered = ProtocolDecoderEngine.KnownSignatures.FirstOrDefault(s => s.Name == "TestCustomRemote");
        Assert.NotNull(registered);
        Assert.Equal(260.0, registered.TeShortUs);
        Assert.Equal(780.0, registered.TeLongUs);

        // Test Export
        string exportedJson = ProtocolDecoderEngine.ExportSignaturesToJson();
        Assert.Contains("TestCustomRemote", exportedJson);

        // Clean up
        ProtocolDecoderEngine.RemoveSignature("TestCustomRemote");
        Assert.Null(ProtocolDecoderEngine.KnownSignatures.FirstOrDefault(s => s.Name == "TestCustomRemote"));
    }

    [Fact]
    public void TestDynamicRegistrationAndRealDecode()
    {
        // Register a distinct custom protocol: 220µs short, 660µs long, 24-bit
        var customSig = new ProtocolSignature(
            Name: "UnitRadio-220",
            TeShortUs: 220,
            TeLongUs: 660,
            SyncMinUs: 5000,
            SyncMaxUs: 15000,
            ValidBitLengths: new[] { 24 },
            HasPilotPulseAfterSync: false,
            LongHighIsOne: true,
            ToleranceRatio: 0.35);

        ProtocolDecoderEngine.RegisterSignature(customSig);

        // Synthesize a 24-bit packet (0xAAAAAA = alternating 1s and 0s)
        // Bit '1': 660µs HIGH, 220µs LOW
        // Bit '0': 220µs HIGH, 660µs LOW
        string bitStr = "101010101010101010101010"; // 24 bits
        var pulseList = new List<PulseSymbol>();
        double currentMs = 10.0;

        void AddPulse(bool isHigh, double durUs)
        {
            double endMs = currentMs + (durUs / 1000.0);
            pulseList.Add(new PulseSymbol(
                IsHigh: isHigh,
                DurationUs: durUs,
                StartTimeMs: currentMs,
                EndTimeMs: endMs,
                SampleCount: (int)(durUs * 2)));
            currentMs = endMs;
        }

        // Leading sync gap
        AddPulse(false, 8000.0);

        // 24 bit pairs
        foreach (char b in bitStr)
        {
            if (b == '1')
            {
                AddPulse(true, 660.0);
                AddPulse(false, 220.0);
            }
            else
            {
                AddPulse(true, 220.0);
                AddPulse(false, 660.0);
            }
        }

        // Trailing sync gap
        AddPulse(false, 8000.0);

        var engine = new ProtocolDecoderEngine();
        var analysis = engine.Analyze(pulseList.ToArray());

        Assert.NotEmpty(analysis.DecodedPackets);
        var matched = analysis.DecodedPackets.FirstOrDefault(p => p.ProtocolName.StartsWith("UnitRadio-220"));
        Assert.NotNull(matched);
        Assert.Equal(24, matched.BitCount);
        Assert.Equal(bitStr, matched.Binary);
        Assert.Equal("0xAAAAAA", matched.Hex);

        // Clean up
        ProtocolDecoderEngine.RemoveSignature("UnitRadio-220");
    }

    [Fact]
    public void TestProtocolsJson_LoadsAllStandardProtocols()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Protocols", "protocols.json");
        if (!File.Exists(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "protocols.json");
        }

        Assert.True(File.Exists(path), $"protocols.json must exist at {path}");
        int count = ProtocolDecoderEngine.LoadSignaturesFromJson(path);
        Assert.True(count >= 40, $"Expected at least 40 protocols loaded from protocols.json, got {count}");

        // Verify specific known protocols are present
        var names = ProtocolDecoderEngine.KnownSignatures.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("CAME", names);
        Assert.Contains("Princeton (PT2262)", names);
        Assert.Contains("Nice FLO", names);
        Assert.Contains("Nice FLOR-S", names);
        Assert.Contains("Somfy Telis / RTS", names);
        Assert.Contains("KeeLoq HCS301", names);
        Assert.Contains("rc-switch 1 (SC2260)", names);
        Assert.Contains("HT6P20B (rc-switch 6)", names);
        Assert.Contains("Kerui D026 / Alarm", names);
        Assert.Contains("Nexa / HomeEasy", names);
    }

    [Fact]
    public void TestSignalGeneratorHelper_PopulatesAllPresetsAndCategories()
    {
        var presets = RadioSignalUI.Services.SignalGeneratorHelper.Presets;
        Assert.True(presets.Count >= 50, $"Expected at least 50 presets, got {presets.Count}");

        var categories = presets.Select(p => p.Category).Distinct().ToList();
        Assert.Contains("Gates & Garage Remotes", categories);
        Assert.Contains("rc-switch Relays & Sockets", categories);
        Assert.Contains("Sensors & Home Automation", categories);
        Assert.Contains("Digital FSK & Weather", categories);
        Assert.Contains("Custom", categories);
    }

    [Fact]
    public void TestSignalGeneratorToDecoderRoundTrip()
    {
        // 1. Prepare signal for rc-switch 1 using the generator helper
        string testHex = "0x123456";
        var (timings, label, code, isFsk) = RadioSignalUI.Services.SignalGeneratorHelper.PrepareSignal("rc-switch 1 (SC2260)", testHex);

        Assert.NotEmpty(timings);
        Assert.False(isFsk);

        // 2. Convert alternating timings [OFF, ON, OFF, ON...] to PulseSymbols
        var pulses = new List<PulseSymbol>();
        double currentMs = 10.0;
        bool isHigh = false; // first timing is OFF space

        foreach (int t in timings)
        {
            if (t <= 0)
            {
                isHigh = !isHigh;
                continue;
            }

            double durUs = t;
            double endMs = currentMs + (durUs / 1000.0);
            pulses.Add(new PulseSymbol(
                IsHigh: isHigh,
                DurationUs: durUs,
                StartTimeMs: currentMs,
                EndTimeMs: endMs,
                SampleCount: (int)(durUs * 2)));
            currentMs = endMs;
            isHigh = !isHigh;
        }

        // Add trailing sync gap to satisfy frame boundary
        pulses.Add(new PulseSymbol(false, 12000.0, currentMs, currentMs + 12.0, 24000));

        // 3. Decode with ProtocolDecoderEngine
        var engine = new ProtocolDecoderEngine();
        var analysis = engine.Analyze(pulses.ToArray());

        Assert.NotEmpty(analysis.DecodedPackets);
        var decoded = analysis.DecodedPackets.FirstOrDefault(p =>
            p.ProtocolName.Contains("rc-switch 1", StringComparison.OrdinalIgnoreCase) ||
            p.ProtocolName.Contains("SC2260", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(decoded);
        Assert.Equal(24, decoded.BitCount);
        Assert.Equal(testHex, decoded.Hex);
    }

    [Fact]
    public void TestSignalGenerator_PulsePolarityAndAlternation()
    {
        // Verify CAME (low-first) signal structure
        var camePrep = RadioSignalUI.Services.SignalGeneratorHelper.PrepareSignal("CAME", "0xBB8");
        Assert.NotEmpty(camePrep.Timings);
        // CAME has initial sync LOW gap followed by pilot HIGH pulse
        Assert.True(camePrep.Timings[0] >= 5000); // Sync space
        Assert.True(camePrep.Timings[1] >= 50);   // Pilot mark

        // Verify Princeton (high-first) signal structure
        var princetonPrep = RadioSignalUI.Services.SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C1");
        Assert.NotEmpty(princetonPrep.Timings);
        // Princeton has 0us initial OFF followed by sync pulse or preamble
        Assert.Equal(0, princetonPrep.Timings[0]);
        Assert.True(princetonPrep.Timings[1] > 0);
    }

    [Fact]
    public void TestCompareLevel1VsCurrentTimings()
    {
        var level1Came = Timings.GenerateCameTimings(0xBB8).ToArray();
        var currentCame = RadioSignalUI.Services.SignalGeneratorHelper.PrepareSignal("CAME", "0xBB8").Timings;

        Assert.Equal(level1Came.Length, currentCame.Length);
        for (int i = 0; i < level1Came.Length; i++)
        {
            Assert.Equal(level1Came[i], currentCame[i]);
        }

        var level1Princeton = Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();
        var currentPrinceton = RadioSignalUI.Services.SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C1").Timings;

        Assert.Equal(level1Princeton.Length, currentPrinceton.Length);
        for (int i = 0; i < level1Princeton.Length; i++)
        {
            Assert.Equal(level1Princeton[i], currentPrinceton[i]);
        }
    }
}
