using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Taking several radios for one job (<see cref="RadioScheduler.AcquireAllAsync"/>), and the bandwidth test built on it.
/// </summary>
public class BandwidthTestTests
{
    /// <summary>A radio whose stream delivers as fast as it is read, dropping a set number of transfers per read.</summary>
    private sealed class FastRadio : IRadioDevice
    {
        public FastRadio(string serial, RadioKind kind = RadioKind.HackRf, long dropsPerRead = 0)
        {
            Serial = serial;
            Kind = kind;
            DropsPerRead = dropsPerRead;
        }

        public RadioKind Kind { get; }
        public string? Serial { get; }
        public long DropsPerRead { get; }
        public RadioCapabilities Capabilities => Kind == RadioKind.RtlSdr
            ? RadioCapabilities.HackRf with { Transmit = null, MaxSampleRateMHz = 3.2, CanSweep = false }
            : RadioCapabilities.HackRf;
        public string Name => $"Fast {Serial}";
        public string Description => Name;
        public bool SupportsSweep => true;
        public bool SupportsTransmit => true;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; } = 8;
        public List<double> RatesSet { get; } = new();
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp)
        {
            RatesSet.Add(SampleFrequencyMHz);
            return new FastStream(DropsPerRead);
        }
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class FastStream : IRadioRxStream
    {
        private readonly long _dropsPerRead;
        private long _drops;
        public FastStream(long dropsPerRead) => _dropsPerRead = dropsPerRead;
        public void Read(byte[] buffer) => _drops += _dropsPerRead;
        public long DroppedTransfers => _drops;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() { }
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AcquireAll_TakesEveryRadio_OrWaits_AndGivesBackWhatItTookWhenCancelled()
    {
        using var registry = new RadioRegistry();
        registry.Add(new FastRadio("a"));
        registry.Add(new FastRadio("b"));
        using var scheduler = new RadioScheduler(registry);
        RadioRequest On(string id) => new() { Owner = "Gang", Priority = RadioPriority.Interactive, RadioId = id };

        // b is busy: the gang takes a, then waits for b
        var holder = await scheduler.AcquireAsync(new RadioRequest { Owner = "Scope", RadioId = "hackrf:b" }).WaitAsync(Wait);
        using var cts = new CancellationTokenSource();
        var gang = scheduler.AcquireAllAsync(new[] { On("hackrf:b"), On("hackrf:a") }, cts.Token);
        await Task.Delay(50);
        Assert.False(gang.IsCompleted);
        Assert.Equal("Gang", scheduler.LeaseOn("hackrf:a")!.Request.Owner);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gang);
        Assert.Null(scheduler.LeaseOn("hackrf:a"));

        holder.Dispose();
        var leases = await scheduler.AcquireAllAsync(new[] { On("hackrf:b"), On("hackrf:a") }).WaitAsync(Wait);
        Assert.Equal(new[] { "hackrf:b", "hackrf:a" }, leases.Select(l => l.Host.Id)); // in the order asked
        foreach (var lease in leases)
            lease.Dispose();
    }

    [Fact]
    public async Task TheTest_RunsEachRadioAtItsFullRate_ReportsDrops_AndRestoresTheRate()
    {
        using var registry = new RadioRegistry();
        var hackrf = new FastRadio("h");
        var rtl = new FastRadio("r", RadioKind.RtlSdr, dropsPerRead: 1);
        registry.Add(hackrf);
        registry.Add(rtl);
        using var scheduler = new RadioScheduler(registry);

        var results = await BandwidthTest.RunAsync(scheduler, registry.Hosts, TimeSpan.FromMilliseconds(200)).WaitAsync(Wait);

        var h = results.Single(r => r.RadioId == "hackrf:h");
        Assert.Equal(20, h.SampleRateMHz);
        Assert.Equal(40, h.ExpectedMBps);
        Assert.True(h.KeptUp);
        var r = results.Single(x => x.RadioId == "rtlsdr:r");
        Assert.Equal(2.4, r.SampleRateMHz);
        Assert.True(r.DroppedTransfers > 0);
        Assert.False(r.KeptUp);

        Assert.Equal(new[] { 20.0 }, hackrf.RatesSet);
        Assert.Equal(8, hackrf.SampleFrequencyMHz); // given back
        Assert.Empty(scheduler.Leases);
    }
}
