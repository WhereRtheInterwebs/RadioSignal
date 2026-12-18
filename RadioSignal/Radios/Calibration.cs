using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MathNet.Numerics.IntegralTransforms;

namespace RadioSignal.Radios
{
    /// <summary>What a <see cref="Calibration"/> found.</summary>
    public sealed record CalibrationResult(
        string TargetId,
        string TargetName,
        string ReferenceName,
        double FrequencyMHz,
        double MeasuredPpm,
        double ToneOffsetHz,
        double SnrDb,
        bool ReferenceWasCalibrated,
        FrequencyCorrection? Saved);

    /// <summary>
    /// Measures one radio's frequency error against another's: the reference radio transmits a plain, weak carrier (an
    /// unmodulated tone, minimum TX gain, the amplifier off) at a frequency both antennas may use, and the target listens
    /// 100 kHz above it and measures exactly where the tone lands (a long FFT, its peak interpolated). The result is the
    /// target's error relative to the reference. With the reference's own correction applied to its transmission (learned
    /// on FM broadcast, say) it is the target's true error, saved to its profile as a calibration.
    /// </summary>
    public static class Calibration
    {
        /// <summary>How far above the tone the target tunes, so the tone stays off its DC spike.</summary>
        public const double ListenOffsetMHz = 0.1;

        /// <summary>Samples the target captures for the measurement (2^20: a bin of about 2 Hz at 2.4 MSPS).</summary>
        public const int CaptureSamples = 1 << 20;

        /// <summary>The weakest tone, over the median of the band searched, that counts as found.</summary>
        public const double MinSnrDb = 20;

        public static async Task<CalibrationResult> RunAsync(RadioPipelines pipelines, RadioHost reference, RadioHost target,
            double frequencyMHz, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(pipelines);
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(target);
            if (reference.Id == target.Id)
                throw new ArgumentException("The reference and the radio to calibrate must be different radios.");
            if (!reference.Capabilities.CanTransmit)
                throw new ArgumentException($"{reference.DisplayName} can't transmit, so it can't be the reference.");
            if (!double.IsFinite(frequencyMHz) || frequencyMHz <= 0)
                throw new ArgumentOutOfRangeException(nameof(frequencyMHz));

            var tone = FrequencyRange.Around(frequencyMHz, 0.025);
            var leases = await pipelines.Scheduler.AcquireAllAsync(new[]
            {
                // The scheduler checks the reference may transmit here (its antenna, pins) and the target may listen
                new RadioRequest { Owner = "Calibration", Priority = RadioPriority.Transmit, Transmit = true, RadioId = reference.Id, Span = tone },
                new RadioRequest { Owner = "Calibration", Priority = RadioPriority.Interactive, RadioId = target.Id, Span = tone },
            }, cancellationToken).ConfigureAwait(false);
            try
            {
                return await Task.Factory.StartNew(() => Measure(pipelines.Registry, reference, target, frequencyMHz, cancellationToken),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            }
            finally
            {
                foreach (var lease in leases)
                    lease.Dispose();
                pipelines.Driving(reference)?.ReapplyTuning();
                pipelines.Driving(target)?.ReapplyTuning();
            }
        }

        private static CalibrationResult Measure(RadioRegistry registry, RadioHost reference, RadioHost target, double frequencyMHz,
            CancellationToken cancellationToken)
        {
            var tx = reference.Device;
            var rx = target.Device;
            double referencePpm = reference.Profile.Correction?.Ppm ?? 0;
            double txRateMHz = Math.Max(2.0, reference.Capabilities.MinSampleRateMHz);
            double rxRateMHz = Math.Min(target.HardwareKind == RadioKind.RtlSdr ? 2.4 : 2.0, target.Capabilities.MaxSampleRateMHz);
            double listenMHz = frequencyMHz + ListenOffsetMHz;

            using var stopTx = new CancellationTokenSource();
            Task? feeder = null;
            try
            {
                // The reference: a carrier at the true frequency (its own correction applied), as weak as it goes
                tx.AMPEnable = false;
                tx.TXVGAGainDb = 0;
                tx.CarrierFrequencyMHz = frequencyMHz * (1 + referencePpm * 1e-6);
                var txStream = tx.StartTx(enableAmp: false, txRateMHz);
                feeder = Task.Run(() =>
                {
                    // Constant I/Q is a carrier at the radio's centre
                    var carrier = new byte[256 * 1024];
                    for (int i = 0; i < carrier.Length; i += 2)
                        carrier[i] = 64;
                    try
                    {
                        while (!stopTx.IsCancellationRequested)
                            txStream.Write(carrier, 0, carrier.Length);
                    }
                    finally
                    {
                        txStream.Dispose();
                    }
                });

                // The target: raw, uncorrected tuning, so the whole error shows
                rx.SampleFrequencyMHz = rxRateMHz;
                rx.CarrierFrequencyMHz = listenMHz;
                using var rxStream = rx.StartRx(enableAmp: false);
                var bytes = new byte[CaptureSamples * 2];
                // Let the transmitter start and the receiver settle, then capture
                Thread.Sleep(300);
                rxStream.Read(bytes);
                rxStream.Read(bytes);
                cancellationToken.ThrowIfCancellationRequested();

                double searchHz = frequencyMHz * 1e6 * 150e-6 + 5_000; // ±150 ppm
                var (offsetHz, snrDb) = MeasureTone(bytes, rxRateMHz * 1e6, -ListenOffsetMHz * 1e6, searchHz);
                if (snrDb < MinSnrDb)
                    throw new InvalidOperationException(
                        $"{target.DisplayName} didn't hear {reference.DisplayName}'s tone at {frequencyMHz:0.###} MHz clearly ({snrDb:0} dB over the noise; " +
                        $"needs {MinSnrDb:0}). Bring the antennas closer, or check both are connected.");
                double ppm = PpmFromOffset(offsetHz, frequencyMHz, listenMHz);
                var saved = registry.LearnCorrection(target.Id, ppm, CorrectionSource.Loopback);
                Console.WriteLine($"[Calibration] {target.DisplayName}: {ppm:+0.00;-0.00} ppm against {reference.DisplayName} at {frequencyMHz:0.###} MHz " +
                    $"(tone at {offsetHz:+0.0;-0.0} Hz, {snrDb:0} dB)");
                return new CalibrationResult(target.Id, target.DisplayName, reference.DisplayName, frequencyMHz, ppm, offsetHz, snrDb,
                    reference.Profile.Correction != null, saved);
            }
            finally
            {
                stopTx.Cancel();
                try { feeder?.Wait(TimeSpan.FromSeconds(3)); } catch { }
                try { tx.AMPEnable = false; } catch { }
            }
        }

        /// <summary>
        /// The radio's frequency error, in ppm (positive when it tunes low, as <see cref="FrequencyCorrection"/>), from
        /// where a true tone at <paramref name="toneMHz"/> landed (<paramref name="offsetHz"/> from the centre) with the
        /// radio set to <paramref name="tunedMHz"/>. The radio really sits at tuned × (1 − ppm), so the tone shows at
        /// tone − tuned × (1 − ppm).
        /// </summary>
        public static double PpmFromOffset(double offsetHz, double toneMHz, double tunedMHz) =>
            (offsetHz - (toneMHz - tunedMHz) * 1e6) / (tunedMHz * 1e6) * 1e6;

        /// <summary>
        /// Finds the strongest tone within <paramref name="searchHz"/> of <paramref name="expectedHz"/> in interleaved
        /// signed 8-bit I/Q at <paramref name="sampleRateHz"/>: its frequency (a Hann-windowed FFT, the peak bin
        /// interpolated on its neighbours), and how far it stands over the median of the bins searched, in dB.
        /// </summary>
        public static (double OffsetHz, double SnrDb) MeasureTone(byte[] iq, double sampleRateHz, double expectedHz, double searchHz)
        {
            ArgumentNullException.ThrowIfNull(iq);
            int n = 1;
            while (n * 2 <= iq.Length / 2)
                n *= 2;
            var x = new Complex[n];
            for (int i = 0; i < n; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
                x[i] = new Complex((sbyte)iq[2 * i] * w, (sbyte)iq[2 * i + 1] * w);
            }
            Fourier.Forward(x, FourierOptions.NoScaling);

            double binHz = sampleRateHz / n;
            int Bin(double hz) => (int)Math.Round(hz / binHz);
            int lo = Math.Max(-n / 2 + 1, Bin(expectedHz - searchHz));
            int hi = Math.Min(n / 2 - 2, Bin(expectedHz + searchHz));
            double Power(int k) => x[(k % n + n) % n].Magnitude is var m ? m * m : 0;

            int best = lo;
            double bestPower = -1;
            var powers = new double[hi - lo + 1];
            for (int k = lo; k <= hi; k++)
            {
                double p = Power(k);
                powers[k - lo] = p;
                if (p > bestPower)
                {
                    bestPower = p;
                    best = k;
                }
            }
            // Parabola through the log powers of the peak and its neighbours
            double a = Math.Log(Power(best - 1) + 1e-12), b = Math.Log(bestPower + 1e-12), c = Math.Log(Power(best + 1) + 1e-12);
            double denominator = a - 2 * b + c;
            double shift = Math.Abs(denominator) > 1e-12 ? 0.5 * (a - c) / denominator : 0;
            Array.Sort(powers);
            double median = powers[powers.Length / 2];
            double snr = 10 * Math.Log10((bestPower + 1e-12) / (median + 1e-12));
            return ((best + Math.Clamp(shift, -0.5, 0.5)) * binHz, snr);
        }
    }
}
