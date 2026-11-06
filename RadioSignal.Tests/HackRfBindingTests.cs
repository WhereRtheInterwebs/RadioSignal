using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// The parts of the direct libhackrf binding that run without a radio: the SPSC ring, and the RX/TX stream
/// logic the USB callbacks run (drop / pad / end-of-stream). Streams are built without a device (test seam).
/// </summary>
public unsafe class HackRfBindingTests
{
    private static byte[] Pattern(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed)).ToArray();

    private static void Write(SpscByteRing ring, byte[] data)
    {
        fixed (byte* p = data) ring.Write(p, data.Length);
    }

    private static byte[] Read(SpscByteRing ring, int max)
    {
        var buf = new byte[max];
        int n;
        fixed (byte* p = buf) n = ring.Read(p, max);
        return buf[..n];
    }

    [Fact]
    public void Ring_PreservesOrder_AcrossWrap()
    {
        var ring = new SpscByteRing(10);
        Write(ring, new byte[] { 1, 2, 3, 4, 5, 6, 7 });
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, Read(ring, 5));
        Write(ring, new byte[] { 8, 9, 10, 11, 12, 13, 14 }); // wraps past the end
        Assert.Equal(9, ring.Count);
        Assert.Equal(1, ring.Free);
        Assert.Equal(new byte[] { 6, 7, 8, 9, 10, 11, 12, 13, 14 }, Read(ring, 100));
        Assert.Equal(0, ring.Count);
        Assert.Empty(Read(ring, 4));
    }

    [Fact]
    public void Ring_ConcurrentProducerAndConsumer_StayInOrder()
    {
        const int total = 20_000_000;
        var ring = new SpscByteRing(64 * 1024 + 13); // odd size exercises every wrap offset
        var producer = Task.Run(() =>
        {
            var rng = new Random(1);
            var chunk = new byte[8192];
            int sent = 0;
            while (sent < total)
            {
                int n = Math.Min(rng.Next(1, chunk.Length), total - sent);
                if (n > ring.Free) { Thread.SpinWait(20); continue; }
                for (int i = 0; i < n; i++) chunk[i] = (byte)(sent + i);
                fixed (byte* p = chunk) ring.Write(p, n);
                sent += n;
            }
        });

        var rngRead = new Random(2);
        var buf = new byte[10_000];
        int received = 0;
        while (received < total)
        {
            int n;
            fixed (byte* p = buf) n = ring.Read(p, rngRead.Next(1, buf.Length));
            for (int i = 0; i < n; i++)
            {
                if (buf[i] != (byte)(received + i))
                    Assert.Fail($"byte {received + i} out of order");
            }
            received += n;
        }
        producer.Wait();
        Assert.Equal(total, ring.TotalRead);
    }

    [Fact]
    public void RxStream_DropsWholeTransferWhenFull_KeepsQueuedSamples()
    {
        using var stream = new HackRfRxStream(device: null, ringBytes: 1000);
        var a = Pattern(600, 1);
        var b = Pattern(600, 2);
        var c = Pattern(600, 3);

        fixed (byte* p = a) stream.Accept(p, a.Length);
        fixed (byte* p = b) stream.Accept(p, b.Length); // only 400 free: dropped whole, nothing overwritten

        Assert.Equal(1, stream.DroppedTransfers);
        Assert.Equal(600, stream.DroppedBytes);
        Assert.Equal(0.6, stream.RingFill, 3);

        var got = new byte[600];
        stream.Read(got);
        Assert.Equal(a, got);

        fixed (byte* p = c) stream.Accept(p, c.Length);
        stream.Read(got);
        Assert.Equal(c, got);
        Assert.Equal(1, stream.DroppedTransfers);
    }

    [Fact]
    public void RxStream_Dispose_UnblocksPendingRead()
    {
        var stream = new HackRfRxStream(device: null, ringBytes: 1000);
        var reader = Task.Run(() => stream.Read(new byte[100]));
        Thread.Sleep(100);
        Assert.False(reader.IsCompleted);

        stream.Dispose();

        var ex = Assert.Throws<AggregateException>(() => reader.Wait(TimeSpan.FromSeconds(2)));
        Assert.IsType<ObjectDisposedException>(ex.InnerException);
    }

    private static (int Result, int Valid, byte[] Data) Fill(HackRfTxStream stream, int length)
    {
        var buffer = Enumerable.Repeat((byte)0xEE, length).ToArray();
        fixed (byte* p = buffer)
        {
            var transfer = new LibHackrf.HackrfTransfer { Buffer = p, BufferLength = length, ValidLength = length };
            int result = stream.Fill(&transfer);
            return (result, transfer.ValidLength, buffer);
        }
    }

    [Fact]
    public void TxStream_RunsDry_PadsWithSilence_AndRecordsUnderrun()
    {
        using var stream = new HackRfTxStream(device: null, enableAmp: false, sampleRateMHz: 8.0, ringBytes: 8192);
        var signal = Pattern(1000, 5);
        stream.Write(signal);
        Assert.True(stream.IsStarted);

        var (result, valid, data) = Fill(stream, 4096);

        Assert.Equal(0, result);                    // keep streaming: never stop on a dry ring
        Assert.Equal(4096, valid);
        Assert.Equal(signal, data[..1000]);
        Assert.All(data[1000..], b => Assert.Equal(0, b)); // zeros = no RF output
        Assert.Equal(new[] { (1000L, 3096L) }, stream.TakeUnderruns());
        Assert.Equal(3096, stream.PaddedBytes);
    }

    [Fact]
    public void TxStream_IdleExpected_PadsWithoutCountingUnderrun()
    {
        using var stream = new HackRfTxStream(device: null, enableAmp: false, sampleRateMHz: 8.0, ringBytes: 8192);
        stream.Write(Pattern(100, 1));
        stream.IdleExpected = true; // drained to silence on purpose

        var (result, valid, data) = Fill(stream, 2048);

        Assert.Equal(0, result);
        Assert.Equal(2048, valid);
        Assert.All(data[100..], b => Assert.Equal(0, b));
        Assert.Empty(stream.TakeUnderruns());
    }

    [Fact]
    public void TxStream_Ending_SendsRemainder_ThenEndsTransferStream()
    {
        using var stream = new HackRfTxStream(device: null, enableAmp: false, sampleRateMHz: 8.0, ringBytes: 8192);
        var tail = Pattern(300, 9);
        stream.Write(tail);
        stream.RequestEnd();

        var (result, valid, data) = Fill(stream, 4096);
        Assert.Equal(0, result);
        Assert.Equal(300, valid);                   // only real samples, no padding at the end
        Assert.Equal(tail, data[..300]);

        var (endResult, _, _) = Fill(stream, 4096);
        Assert.Equal(-1, endResult);                // nonzero: libhackrf stops and submits the flush transfer
        Assert.Empty(stream.TakeUnderruns());
    }

    [Fact]
    public void TxStream_WriteLargerThanRing_StartsAndBlocksUntilDrained()
    {
        using var stream = new HackRfTxStream(device: null, enableAmp: false, sampleRateMHz: 8.0, ringBytes: 4096);
        var big = Pattern(10_000, 3);
        var writer = Task.Run(() => stream.Write(big));

        var received = new System.Collections.Generic.List<byte>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (received.Count < big.Length && sw.ElapsedMilliseconds < 5000)
        {
            long paddedBefore = stream.PaddedBytes;
            var (_, _, data) = Fill(stream, 1024);
            int real = 1024 - (int)(stream.PaddedBytes - paddedBefore); // the writer may not have refilled yet
            received.AddRange(data[..real]);
            Thread.Sleep(1);
        }

        Assert.True(writer.Wait(2000));
        Assert.True(stream.IsStarted);
        Assert.Equal(big, received.ToArray());
    }
}
