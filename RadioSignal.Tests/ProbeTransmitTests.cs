using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.Remote;
using RadioSignal.Transmit;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Transmitting through a remote probe: the desktop's pipeline drives a <see cref="RemoteProbeRadio"/>, the samples
/// cross a loopback TCP link (deflated), and a <see cref="ProbeServer"/> feeds them to a radio that "radiates" them
/// in real time. What the phone's radio sends must be exactly what a local radio would have sent. Run alone
/// (<see cref="RealTimeCollection"/>): they stream 16 MB/s in real time and check for underruns.
/// </summary>
[Collection(nameof(RealTimeCollection))]
public class ProbeTransmitTests
{
    /// <summary>A radio whose TX stream drains its queue at the real sample rate, recording what went out at which carrier.</summary>
    internal sealed class PacedTxRadio : IRadioDevice
    {
        private double _carrierMHz;
        public bool CanTransmit { get; init; } = true;
        public PacedTxStream? Tx { get; private set; }
        public int TxStarts { get; private set; }
        public bool? TxStartedWithAmp { get; private set; }
        public List<bool> AmpWrites { get; } = new();

        public double CarrierMHz => Volatile.Read(ref _carrierMHz);

        public string Name => "Paced HackRF";
        public string Description => "Paced HackRF (test)";
        public bool SupportsSweep => false;
        public bool SupportsTransmit => CanTransmit;
        public double CarrierFrequencyMHz { set => Volatile.Write(ref _carrierMHz, value); }
        public double SampleFrequencyMHz { get; set; } = 8.0;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { lock (AmpWrites) AmpWrites.Add(value); } }
        public bool IsStreaming => Tx is { Disposed: false };

        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException("TX-only test radio");
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();

        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz)
        {
            if (!CanTransmit)
                throw new NotSupportedException("no TX");
            TxStarts++;
            TxStartedWithAmp = enableAmp;
            return Tx = new PacedTxStream(this, sampleRateMHz);
        }

        public void Dispose() { }
    }

    internal sealed class PacedTxStream : IRadioTxStream
    {
        private readonly PacedTxRadio _radio;
        private readonly object _gate = new();
        // Whole blocks, so the fake itself keeps up with 16 MB/s on a loaded machine
        private readonly Queue<byte[]> _ring = new();
        private int _headOffset;
        private long _ringBytes;
        private readonly MemoryStream _radiated = new();
        private readonly Dictionary<double, long> _nonZeroAt = new();
        private readonly List<(long, long)> _underruns = new();
        private Thread? _drain;
        private volatile bool _stop;

        public PacedTxStream(PacedTxRadio radio, double sampleRateMHz)
        {
            _radio = radio;
            SampleRateMHz = sampleRateMHz;
        }

        public double SampleRateMHz { get; }
        public bool Disposed { get; private set; }
        public bool IdleExpected { get; set; }
        public long QueuedBytes { get { lock (_gate) return _ringBytes; } }
        public long UnderrunBytes { get; private set; }

        public byte[] Radiated { get { lock (_gate) return _radiated.ToArray(); } }

        /// <summary>Non-zero sample bytes radiated at each carrier frequency.</summary>
        public Dictionary<double, long> NonZeroBytesAt { get { lock (_gate) return new(_nonZeroAt); } }

        public void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            while (true)
            {
                lock (_gate)
                {
                    if (_ringBytes < 8 * 1024 * 1024)
                    {
                        _ring.Enqueue(buffer.AsSpan(offset, count).ToArray());
                        _ringBytes += count;
                        break;
                    }
                }
                Thread.Sleep(2);
            }
            if (_drain == null)
            {
                _drain = new Thread(Drain) { IsBackground = true };
                _drain.Start();
            }
        }

        private void Drain()
        {
            double bytesPerSecond = SampleRateMHz * 2e6;
            var clock = Stopwatch.StartNew();
            long consumed = 0;
            while (!_stop)
            {
                long due = (long)(clock.Elapsed.TotalSeconds * bytesPerSecond) - consumed;
                if (due > 0)
                {
                    lock (_gate)
                    {
                        long take = Math.Min(due, _ringBytes);
                        double carrier = _radio.CarrierMHz;
                        for (long left = take; left > 0;)
                        {
                            byte[] head = _ring.Peek();
                            int n = (int)Math.Min(left, head.Length - _headOffset);
                            var piece = head.AsSpan(_headOffset, n);
                            _radiated.Write(piece);
                            long nonZero = n - piece.Count((byte)0);
                            if (nonZero > 0)
                                _nonZeroAt[carrier] = _nonZeroAt.GetValueOrDefault(carrier) + nonZero;
                            _headOffset += n;
                            left -= n;
                            if (_headOffset == head.Length)
                            {
                                _ring.Dequeue();
                                _headOffset = 0;
                            }
                        }
                        _ringBytes -= take;
                        if (take < due && !IdleExpected)
                        {
                            _underruns.Add((consumed + take, due - take));
                            UnderrunBytes += due - take;
                        }
                    }
                    consumed += due;
                }
                Thread.Sleep(2);
            }
        }

        public IReadOnlyList<(long AtByte, long Bytes)> TakeUnderruns()
        {
            lock (_gate)
            {
                var list = _underruns.ToList();
                _underruns.Clear();
                return list;
            }
        }

        public void Dispose()
        {
            if (Disposed)
                return;
            // Like a HackRF's TX flush: what is queued goes out first
            var sw = Stopwatch.StartNew();
            while (_drain != null && QueuedBytes > 0 && sw.ElapsedMilliseconds < 5000)
                Thread.Sleep(5);
            _stop = true;
            _drain?.Join(1000);
            Disposed = true;
            lock (_radio.AmpWrites)
                _radio.AmpWrites.Add(false);
        }
    }

    private static readonly int[] Timings = RadioSignal.Timings.GeneratePrincetonTimings(0xCC24C1).ToArray();

    [Fact]
    public void Handshake_OffersTransmit_OnlyWhenThePhonesRadioCanTransmit()
    {
        using (var server = new ProbeServer(new PacedTxRadio(), port: 0, log: _ => { }))
        {
            server.Start();
            using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
            Assert.True(remote.SupportsTransmit);
        }

        using (var server = new ProbeServer(new PacedTxRadio { CanTransmit = false }, port: 0, log: _ => { }))
        {
            server.Start();
            using var remote = RemoteProbeRadio.Connect("127.0.0.1", server.Port);
            Assert.False(remote.SupportsTransmit);
            Assert.Throws<NotSupportedException>(() => remote.StartTx(false, 8.0));
        }
    }

    [Fact]
    public async Task Transmit_GoesOutOnThePhonesRadio_ByteForByte_AndCompressed()
    {
        // Reference: the same transmission on a local radio
        var local = new PacedTxRadio();
        var localPipeline = new RadioPipeline(433.92, () => local) { TxUseHardware = true };
        await localPipeline.TransmitCode(Timings, FrequencyMHz: 433.92, repeats: 5, interBurstGapMs: 10);
        byte[] expected = local.Tx!.Radiated;

        var phone = new PacedTxRadio();
        using var server = new ProbeServer(phone, port: 0, log: _ => { });
        server.Start();
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = true };
        Assert.True(pipeline.IsProbeConnected);
        Assert.False(pipeline.TxIsLoopback);
        Assert.Equal(TxOutputMode.HackRf, pipeline.ResolveTxOutputMode());

        long linkBefore = LinkBytes(pipeline);
        await pipeline.TransmitCode(Timings, FrequencyMHz: 433.92, repeats: 5, interBurstGapMs: 10);
        long linkBytes = LinkBytes(pipeline) - linkBefore;

        Assert.NotNull(phone.Tx);
        Assert.True(phone.Tx!.Disposed); // StopTx waited for the phone's radio to finish
        Assert.Equal(1, phone.TxStarts);
        Assert.False(phone.TxStartedWithAmp);
        Assert.Equal(433.92, phone.CarrierMHz);
        byte[] radiated = phone.Tx.Radiated;
        Assert.Equal(expected.Length, radiated.Length);
        Assert.True(expected.AsSpan().SequenceEqual(radiated), "the phone radiated different samples than a local radio would");
        Assert.Equal(0, phone.Tx.UnderrunBytes); // the phone buffered before keying up
        // An OOK burst is mostly silence and a steady carrier: far less than the raw samples cross the link
        Assert.True(linkBytes * 10 < radiated.Length, $"link carried {linkBytes} bytes for {radiated.Length} radiated");
        Assert.Null(pipeline.LastTxSession?.Error);
        Assert.Empty(pipeline.LastTxSession!.Stats.Underruns);
    }

    [Fact]
    public async Task Transmit_OverAPairedLanLink_IsSealedAndStillByteForByte()
    {
        var local = new PacedTxRadio();
        var localPipeline = new RadioPipeline(433.92, () => local) { TxUseHardware = true };
        await localPipeline.TransmitCode(Timings, FrequencyMHz: 433.92, repeats: 3, interBurstGapMs: 10);

        const string serverId = "desktop-a";
        string key = ProbeLanSecurity.NewKey();
        var phone = new PacedTxRadio();
        using var server = new ProbeServer(phone, port: 0, log: _ => { })
        {
            Identity = new ProbeLanIdentity("phone-1", "Test phone", serverId, key),
        };
        server.Start();
        var pipeline = new RadioPipeline(433.92, () =>
            RemoteProbeRadio.ConnectLan("127.0.0.1", server.Port, serverId, id => id == "phone-1" ? key : null, TimeSpan.FromSeconds(5)))
        { TxUseHardware = true };
        Assert.True(pipeline.IsProbeConnected, pipeline.HardwareStatusMessage);

        await pipeline.TransmitCode(Timings, FrequencyMHz: 433.92, repeats: 3, interBurstGapMs: 10);

        Assert.True(phone.Tx!.Disposed);
        Assert.True(local.Tx!.Radiated.AsSpan().SequenceEqual(phone.Tx.Radiated), "the sealed link changed the samples");
        Assert.Null(pipeline.LastTxSession?.Error);
    }

    [Fact]
    public async Task AMultiFrequencySequence_RetunesThePhonesRadio_OnlyOnceTheAirIsQuiet()
    {
        var phone = new PacedTxRadio();
        using var server = new ProbeServer(phone, port: 0, log: _ => { });
        server.Start();
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = true };

        var steps = new[]
        {
            new TxSequenceStep { StepType = TxSequenceStepType.Signal, TimingsUs = Timings, Repeats = 3, FrequencyMHz = 433.92 },
            new TxSequenceStep { StepType = TxSequenceStepType.Signal, TimingsUs = Timings, Repeats = 3, FrequencyMHz = 315.0 },
        };
        await pipeline.TransmitSequence(steps, enableAmp: true);

        var byCarrier = phone.Tx!.NonZeroBytesAt;
        Assert.Equal(new[] { 315.0, 433.92 }, byCarrier.Keys.OrderBy(k => k));
        // Both segments went out in full, each at its own carrier (none spilled across the retune)
        Assert.Equal(byCarrier[433.92], byCarrier[315.0]);
        Assert.True(phone.TxStartedWithAmp);
        lock (phone.AmpWrites)
            Assert.False(phone.AmpWrites.Last()); // amplifier off afterwards
    }

    [Fact]
    public async Task CancellingAContinuousTransmission_StopsThePhonesRadioPromptly()
    {
        var phone = new PacedTxRadio();
        using var server = new ProbeServer(phone, port: 0, log: _ => { });
        server.Start();
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = true };

        using var cts = new CancellationTokenSource();
        var step = new TxSequenceStep { StepType = TxSequenceStepType.Signal, TimingsUs = Timings, Repeats = 1, FrequencyMHz = 433.92 };
        var tx = pipeline.TransmitSequence(new[] { step }, cancellationToken: cts.Token, loopUntilCancelled: true);

        await WaitUntil(() => phone.Tx is { } t && t.Radiated.Length > 0, TimeSpan.FromSeconds(10));
        await Task.Delay(1000);
        var released = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx);

        // What was queued (≈ the high water mark, half a second) goes out, then the radio stops
        Assert.True(phone.Tx!.Disposed);
        Assert.True(released.Elapsed < TimeSpan.FromSeconds(3), $"took {released.Elapsed.TotalSeconds:0.0} s to stop");
        Assert.Equal(0, phone.Tx.UnderrunBytes);
        Assert.True(pipeline.IsHardwareConnected);
        Assert.False(pipeline.LastTxSession!.Error != null);
    }

    [Fact]
    public async Task LosingTheLinkMidTransmission_StopsThePhonesRadio()
    {
        var phone = new PacedTxRadio();
        var server = new ProbeServer(phone, port: 0, log: _ => { });
        server.Start();
        var pipeline = new RadioPipeline(433.92, () => RemoteProbeRadio.Connect("127.0.0.1", server.Port)) { TxUseHardware = true };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var step = new TxSequenceStep { StepType = TxSequenceStepType.Signal, TimingsUs = Timings, Repeats = 1, FrequencyMHz = 433.92 };
        var tx = pipeline.TransmitSequence(new[] { step }, cancellationToken: cts.Token, loopUntilCancelled: true);

        await WaitUntil(() => phone.Tx is { } t && t.Radiated.Length > 0, TimeSpan.FromSeconds(10));
        server.Dispose(); // the phone goes away mid-transmission

        await WaitUntil(() => phone.Tx!.Disposed, TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => tx); // the desktop's transmission fails rather than hang
        Assert.False(cts.IsCancellationRequested);
    }

    private static long LinkBytes(RadioPipeline pipeline) =>
        pipeline.CurrentDevice is RemoteProbeRadio remote ? remote.LinkBytesSent : throw new InvalidOperationException("no probe");

    private static async Task WaitUntil(Func<bool> condition, TimeSpan limit)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > limit)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }
}
