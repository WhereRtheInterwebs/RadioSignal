using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Hardware;

namespace RadioSignal.Radios
{
    /// <summary>How one radio kept up in a <see cref="BandwidthTest"/>.</summary>
    public sealed record BandwidthResult(string RadioId, string RadioName, double SampleRateMHz, double ExpectedMBps,
        double ReceivedMBps, long DroppedTransfers, string? Error)
    {
        /// <summary>Received everything, within 3 %, and dropped nothing.</summary>
        public bool KeptUp => Error == null && DroppedTransfers == 0 && ReceivedMBps >= ExpectedMBps * 0.97;
    }

    /// <summary>
    /// Runs local radios together at their full rate (a HackRF at 20 MSPS, an RTL-SDR at 2.4) for a few seconds and
    /// counts what arrives and what is dropped: the real answer to whether the USB links, the controllers and this
    /// computer keep up with them all at once. The radios are taken from the scheduler for the test (background
    /// listening pauses), and each gets its sample rate back after.
    /// </summary>
    public static class BandwidthTest
    {
        /// <summary>The rate a radio is tested at: the most it does reliably.</summary>
        public static double TestRateMHz(RadioHost host) =>
            host.HardwareKind == RadioKind.RtlSdr ? Math.Min(2.4, host.Capabilities.MaxSampleRateMHz) : host.Capabilities.MaxSampleRateMHz;

        public static async Task<IReadOnlyList<BandwidthResult>> RunAsync(RadioScheduler scheduler, IReadOnlyList<RadioHost> radios,
            TimeSpan duration, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(scheduler);
            ArgumentNullException.ThrowIfNull(radios);
            var local = radios.Where(h => !h.IsRemote).ToList();
            if (local.Count == 0)
                return Array.Empty<BandwidthResult>();
            var requests = local.Select(h => new RadioRequest
            {
                Owner = "Bandwidth test",
                Priority = RadioPriority.Interactive,
                RadioId = h.Id,
                MinSampleRateMHz = TestRateMHz(h),
            }).ToList();
            var leases = await scheduler.AcquireAllAsync(requests, cancellationToken).ConfigureAwait(false);
            try
            {
                // All at once, as the tools would run them
                var runs = local.Select(h => Task.Factory.StartNew(() => Measure(h, duration, cancellationToken),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToList();
                return await Task.WhenAll(runs).ConfigureAwait(false);
            }
            finally
            {
                foreach (var lease in leases)
                    lease.Dispose();
            }
        }

        private static BandwidthResult Measure(RadioHost host, TimeSpan duration, CancellationToken cancellationToken)
        {
            var device = host.Device;
            double rate = TestRateMHz(host);
            double expected = rate * 2; // interleaved 8-bit I/Q
            double before = double.NaN;
            try
            {
                before = device.SampleFrequencyMHz;
                device.SampleFrequencyMHz = rate;
                using var stream = device.StartRx(enableAmp: false);
                var buffer = new byte[1 << 20];
                long drops0 = stream.DroppedTransfers;
                // Let the stream settle before counting
                stream.Read(buffer);
                drops0 = stream.DroppedTransfers;
                long bytes = 0;
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < duration && !cancellationToken.IsCancellationRequested)
                {
                    stream.Read(buffer);
                    bytes += buffer.Length;
                }
                double seconds = clock.Elapsed.TotalSeconds;
                long drops = stream.DroppedTransfers - drops0;
                return new BandwidthResult(host.Id, host.DisplayName, rate, expected, bytes / seconds / 1e6, drops, null);
            }
            catch (Exception ex)
            {
                return new BandwidthResult(host.Id, host.DisplayName, rate, expected, 0, 0, ex.Message);
            }
            finally
            {
                try { device.AMPEnable = false; } catch { }
                if (double.IsFinite(before))
                {
                    try { device.SampleFrequencyMHz = before; } catch { }
                }
            }
        }
    }
}
