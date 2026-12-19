using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.Radios;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Starting the Listening Post while radios are busy or disabled.</summary>
public class ListeningPostStartTests
{
    private sealed class QuietRadio : IRadioDevice
    {
        public QuietRadio(RadioKind kind, string serial, double maxRateMHz)
        {
            Kind = kind;
            Serial = serial;
            Capabilities = new RadioCapabilities
            {
                Receive = new FrequencyRange(24, 1766),
                MinSampleRateMHz = 0.25,
                MaxSampleRateMHz = maxRateMHz,
                UsableBandwidthFraction = 0.85,
            };
        }
        public RadioKind Kind { get; }
        public string? Serial { get; }
        public RadioCapabilities Capabilities { get; }
        public string Name => Kind.ToString();
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; } = 2.4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => new QuietStream(SampleFrequencyMHz);
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class QuietStream : IRadioRxStream
    {
        private readonly double _rateMHz;
        private volatile bool _disposed;
        public QuietStream(double rateMHz) => _rateMHz = rateMHz;
        public void Read(byte[] buffer)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(QuietStream));
            Array.Clear(buffer);
            Thread.Sleep((int)(buffer.Length / 2 / (_rateMHz * 1e6) * 1000));
            if (_disposed)
                throw new ObjectDisposedException(nameof(QuietStream));
        }
        public long DroppedTransfers => 0;
        public double RingFill => 0;
        public RxTransferLog? TransferLog => null;
        public void Dispose() => _disposed = true;
    }

    [Fact]
    public async Task ASecondStart_WhileTheFirstWaitsForARadio_IsRefused_AndStopFreesEveryRadio()
    {
        using var registry = new RadioRegistry();
        using var scheduler = new RadioScheduler(registry);
        registry.Add(new QuietRadio(RadioKind.RtlSdr, "rtl1", 3.2));
        var second = registry.Add(new QuietRadio(RadioKind.RtlSdr, "rtl2", 3.2));
        var primary = new RadioPipeline(98.0, registry, scheduler, () => null);
        using var pipelines = new RadioPipelines(primary);
        var post = new ListeningPostService(pipelines, recoverRecordings: false);
        // Something more urgent holds the second RTL, so the start waits for it with the first RTL already taken
        var blocker = await scheduler.AcquireAsync(new RadioRequest
        {
            Owner = "Oscilloscope",
            Priority = RadioPriority.Interactive,
            Match = h => h.Id == second.Id,
        });
        try
        {
            var first = post.StartAsync(simulate: false);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!post.IsStarting && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.True(post.IsStarting);

            var again = post.StartAsync(simulate: false); // a refreshed page asking again
            Assert.True(again.IsCompleted);

            await post.StopAsync();
            blocker.Dispose();
            await Task.WhenAll(first, again).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(300);

            Assert.False(post.IsRunning);
            Assert.False(post.IsStarting);
            Assert.DoesNotContain(scheduler.Leases, l => l.Request.Owner == "Listening Post");
        }
        finally
        {
            blocker.Dispose();
            await post.StopAsync();
            post.Dispose();
        }
    }

    [Fact]
    public void ADisabledRadio_FoundAtStart_IsListedButNotTheMainRadio_AndAnEnabledOneIsTakenInstead()
    {
        var profiles = new RadioProfileStore(null);
        string hackrfId = RadioRegistry.IdFor(RadioKind.HackRf, "hrf1");
        profiles.Save(profiles.Get(hackrfId) with { Enabled = false });
        using var registry = new RadioRegistry(profiles);
        using var scheduler = new RadioScheduler(registry);
        var hackrf = new QuietRadio(RadioKind.HackRf, "hrf1", 20);
        bool opened = false;
        var primary = new RadioPipeline(98.0, registry, scheduler, () =>
        {
            if (opened)
                return null;
            opened = true;
            return hackrf;
        });
        try
        {
            Assert.False(primary.IsHardwareConnected);
            var host = registry.Find(hackrfId);
            Assert.NotNull(host);
            Assert.True(host!.IsIdle);

            var rtl = registry.Add(new QuietRadio(RadioKind.RtlSdr, "rtl1", 3.2));
            Assert.True(primary.TryConnectHardware());
            Assert.Equal(rtl.Id, primary.RadioIdInUse);
        }
        finally
        {
            primary.Dispose();
        }
    }
}
