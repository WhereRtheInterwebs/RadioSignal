using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The parts of the RTL-SDR driver that run without a dongle (or librtlsdr): sample conversion, gain mapping,
/// identities for colliding serials, capabilities, the unsupported operations and the RX stream's ring logic.
/// </summary>
public class RtlSdrDriverTests
{
    /// <summary>R820T gain table, tenths of a dB, as librtlsdr reports it.</summary>
    private static readonly int[] R820TGains =
    {
        0, 9, 14, 27, 37, 77, 87, 125, 144, 157, 166, 197, 207, 229, 254, 280, 297, 328, 338, 364, 372, 386, 402, 421,
        434, 439, 445, 480, 496,
    };

    [Fact]
    public void ConvertU8ToS8_SubtractsMidScale()
    {
        var all = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        RtlSdrRxStream.ConvertU8ToS8(all);
        for (int i = 0; i < 256; i++)
            Assert.Equal((sbyte)(i - 128), (sbyte)all[i]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(64)]
    [InlineData(1000)]
    public void ConvertU8ToS8_VectorAndTailAgree(int length)
    {
        var rng = new Random(length);
        var data = new byte[length];
        rng.NextBytes(data);
        var expected = data.Select(b => (byte)(sbyte)(b - 128)).ToArray();
        RtlSdrRxStream.ConvertU8ToS8(data);
        Assert.Equal(expected, data);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-10, 0)]
    [InlineData(1.0, 9)]
    [InlineData(32, 328)]      // 16 + 16, the default
    [InlineData(36, 364)]
    [InlineData(37.6, 372)]    // nearer 37.2 than 38.6
    [InlineData(100, 496)]
    public void NearestGain_PicksClosestStep(double db, int expectedTenths)
    {
        Assert.Equal(expectedTenths, RtlSdrDevice.NearestGainTenthsDb(R820TGains, db));
    }

    [Fact]
    public void NearestGain_TieGoesLower_AndEmptyTableIsNull()
    {
        Assert.Equal(10, RtlSdrDevice.NearestGainTenthsDb(new[] { 20, 10 }, 1.5));
        Assert.Null(RtlSdrDevice.NearestGainTenthsDb(Array.Empty<int>(), 20));
        Assert.Equal(0, RtlSdrDevice.NearestGainTenthsDb(R820TGains, double.NaN));
    }

    [Fact]
    public void Identities_UseSerialWhenUnique_IndexWhenShared()
    {
        var ids = RtlSdrDevice.AssignIdentities(new[] { "00000001", "LP-UHF", "00000001", "" });
        Assert.Equal(new[] { "00000001#0", "LP-UHF", "00000001#2", "rtl#3" }, ids);
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void Capabilities_DescribeAReceiveOnlyRtl()
    {
        using var device = RtlSdrDevice.CreateDetachedForTests();
        IRadioDevice radio = device;
        var caps = radio.Capabilities;

        Assert.Equal(RadioKind.RtlSdr, radio.Kind);
        Assert.Equal("00000001", radio.Serial);
        Assert.Equal(24, caps.Receive.LowMHz);
        Assert.Equal(1766, caps.Receive.HighMHz);
        Assert.Null(caps.Transmit);
        Assert.False(caps.CanTransmit);
        Assert.False(caps.CanSweep);
        Assert.Equal(0.25, caps.MinSampleRateMHz);
        Assert.Equal(3.2, caps.MaxSampleRateMHz);
        Assert.Equal(0.85, caps.UsableBandwidthFraction, 3);
        Assert.True(caps.DcKeepOutKHz > 0);
        Assert.True(RtlSdrDevice.StableMaxSampleRateMHz <= caps.MaxSampleRateMHz);
        Assert.False(radio.SupportsSweep);
        Assert.False(radio.SupportsTransmit);
    }

    [Fact]
    public void UnsupportedOperations_Throw_AndAmpIsANoOp()
    {
        using var device = RtlSdrDevice.CreateDetachedForTests();
        IRadioDevice radio = device;
        var sweep = new HackRfSweepConfig(new[] { (400, 500) }, 16384, 10, 5, false);
        Assert.Throws<NotSupportedException>(() => radio.StartSweepRx(sweep, false));
        Assert.Throws<NotSupportedException>(() => radio.StartTx(false, 2));

        radio.AMPEnable = true; // no amplifier: ignored, never reaches the (absent) radio
        Assert.False(device.AMPEnable);
        radio.TXVGAGainDb = 30;
        Assert.False(radio.IsStreaming);
    }

    [Fact]
    public void Setters_RejectValuesTheDongleCannotTake()
    {
        using var device = RtlSdrDevice.CreateDetachedForTests();
        IRadioDevice radio = device;
        Assert.Throws<ArgumentOutOfRangeException>(() => radio.CarrierFrequencyMHz = 10);
        Assert.Throws<ArgumentOutOfRangeException>(() => radio.CarrierFrequencyMHz = 2400);
        Assert.Throws<ArgumentOutOfRangeException>(() => radio.SampleFrequencyMHz = 0.5);
        Assert.Throws<ArgumentOutOfRangeException>(() => radio.SampleFrequencyMHz = 8);
        // In range with no native device: remembered, as for a dongle powered down while idle
        radio.CarrierFrequencyMHz = 433.92;
        radio.SampleFrequencyMHz = 2.0;
        Assert.Equal(2.0, radio.SampleFrequencyMHz);
        // Once disposed it fails like a closed radio
        device.Dispose();
        Assert.Throws<ObjectDisposedException>(() => radio.CarrierFrequencyMHz = 433.92);

        Assert.True(RtlSdrDevice.IsValidSampleRate(0.25));
        Assert.True(RtlSdrDevice.IsValidSampleRate(2.4));
        Assert.True(RtlSdrDevice.IsValidSampleRate(3.2));
        Assert.False(RtlSdrDevice.IsValidSampleRate(0.6));
    }

    [Fact]
    public void PowerDown_IsOffByDefault_AndTuningWhileDownIsOnlyRemembered()
    {
        using var device = RtlSdrDevice.CreateDetachedForTests();
        Assert.False(device.PowerDownWhenIdle);
        Assert.Equal(RtlSdrDevice.DefaultPowerDownDelay, device.PowerDownDelay);
        Assert.True(device.IsPoweredDown); // no native device: as if powered down

        device.PowerDownWhenIdle = true;
        device.PowerDownDelay = TimeSpan.FromMilliseconds(1);
        device.LNAGainDb = 30;
        device.FrequencyCorrectionPpm = 3;
        device.FilterBandwidthMHz = 1.5;
        Assert.True(device.PowerDownWhenIdle);
        Assert.False(device.IsStreaming);
        Assert.True(double.IsNaN(device.AppliedGainDb)); // nothing reached a dongle

        device.Dispose();
        Assert.False(device.IsPoweredDown);
        Assert.Throws<ObjectDisposedException>(() => device.StartRx(false));
    }

    private static unsafe void Accept(RtlSdrRxStream stream, byte[] data)
    {
        fixed (byte* p = data) stream.Accept(p, data.Length);
    }

    [Fact]
    public void Stream_DropsWholeBuffersWhenFull_AndKeepsQueuedSamples()
    {
        using var stream = new RtlSdrRxStream(null, 10);
        Accept(stream, new byte[] { 1, 2, 3, 4, 5, 6 });
        Accept(stream, new byte[] { 7, 8, 9, 10, 11 }); // does not fit: dropped whole
        Assert.Equal(1, stream.DroppedTransfers);
        Assert.Equal(0.6, stream.RingFill, 3);

        var buffer = new byte[6];
        stream.Read(buffer);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, buffer);
        Assert.Equal(0, stream.RingFill);
    }

    [Fact]
    public void Stream_ReadThrowsIOException_WhenTheAsyncReadEnds()
    {
        using var stream = new RtlSdrRxStream(null, 64);
        Accept(stream, new byte[] { 1, 2 });
        stream.MarkEnded();
        var buffer = new byte[4];
        Assert.Throws<IOException>(() => stream.Read(buffer));
    }

    [Fact]
    public async Task Stream_DisposeWakesABlockedRead()
    {
        var stream = new RtlSdrRxStream(null, 64);
        var reader = Task.Run(() => stream.Read(new byte[4]));
        await Task.Delay(100);
        stream.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
