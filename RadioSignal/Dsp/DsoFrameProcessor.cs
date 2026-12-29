using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading.Tasks;
using RadioSignal.Models;
using RadioSignal.Protocols;

namespace RadioSignal.Dsp
{
    public sealed class DsoSettings
    {
        private double _centerFrequencyMHz = 315.0;
        public double CenterFrequencyMHz
        {
            get => _centerFrequencyMHz;
            set => _centerFrequencyMHz = Math.Clamp(value, 1.0, 6000.0);
        }

        private double _sampleRateMHz = 8.0;
        public double SampleRateMHz
        {
            get => _sampleRateMHz;
            set => _sampleRateMHz = Math.Clamp(value, 0.01, 20.0);
        }

        public bool EnableNarrowbandFirFilter { get; set; } = false;

        private double _channelBandwidthKHz = 500.0;
        public double ChannelBandwidthKHz
        {
            get => _channelBandwidthKHz;
            set => _channelBandwidthKHz = Math.Clamp(value, 1.0, 20000.0);
        }

        public double FrequencyOffsetKHz { get; set; } = 0.0;

        /// <summary>
        /// Subtract the median I/Q (the HackRF's ADC DC offset) before processing. On for anything straight off the
        /// radio. Off for a capture saved as what the scope showed (a channel snapshot): its DC offset was already
        /// removed, and its signal sits near 0 Hz, where the median would eat the carrier. A property of the file
        /// being viewed, set from its sidecar; live frames always use true.
        /// </summary>
        public bool RemoveDcOffset { get; set; } = true;

        /// <summary>
        /// Set when the samples are a channel that was already filtered to this bandwidth (a snapshot or filtered channel
        /// recording, centred, at its decimated rate). While the bandwidth is at least this wide, with no offset or
        /// decimation, the FIR passes the samples through untouched rather than filtering them a second time; a narrower
        /// bandwidth filters further as usual. A property of the file being viewed, set from its sidecar; null live.
        /// </summary>
        public double? PrefilteredBandwidthKHz { get; set; }

        /// <summary>True when the channel filter would only repeat filtering the samples already had (see <see cref="PrefilteredBandwidthKHz"/>).</summary>
        public bool ChannelAlreadyFiltered =>
            PrefilteredBandwidthKHz is double pre &&
            ChannelBandwidthKHz >= pre - 1e-6 &&
            Math.Abs(FrequencyOffsetKHz) < 1e-3 &&
            DecimationFactor <= 1;

        private int _decimationFactor = 16;
        public int DecimationFactor
        {
            get => _decimationFactor;
            set => _decimationFactor = Math.Clamp(value, 1, 500);
        }

        /// <summary>Decimated rate that <see cref="AutoDecimation"/> aims for: 500 kSPS (2 µs), M = 16 at 8 MSPS.</summary>
        public const double AutoDecimatedRateKHz = 500.0;

        /// <summary>
        /// When true (the default), live streaming picks <see cref="DecimationFactor"/> from the sample rate so the
        /// decimated rate stays near <see cref="AutoDecimatedRateKHz"/> (M = 16 at 8 MSPS, 40 at 20 MSPS). DSP cost after
        /// the FIR scales with the decimated rate, so this keeps high sample rates within the real-time budget.
        /// Entering a factor by hand turns it off.
        /// </summary>
        public bool AutoDecimation { get; set; } = true;

        /// <summary>Decimation factor that brings <paramref name="sampleRateMHz"/> to ~<see cref="AutoDecimatedRateKHz"/>.</summary>
        public static int AutoDecimationFor(double sampleRateMHz) =>
            Math.Clamp((int)Math.Round(sampleRateMHz * 1000.0 / AutoDecimatedRateKHz), 1, 500);

        /// <summary>Sets <see cref="DecimationFactor"/> from the sample rate when <see cref="AutoDecimation"/> is on.</summary>
        public void ApplyAutoDecimation()
        {
            if (AutoDecimation)
                DecimationFactor = AutoDecimationFor(SampleRateMHz);
        }

        public DemodulationMode DemodulationMode { get; set; } = DemodulationMode.Auto;
        public bool InvertFskPolarity { get; set; } = false;

        public TriggerMode TriggerMode { get; set; } = TriggerMode.Auto;
        public bool UseManualTrigger { get; set; } = false;

        private double _manualTriggerDb = 35.0;
        public double ManualTriggerDb
        {
            get => _manualTriggerDb;
            set => _manualTriggerDb = Math.Clamp(value, -200.0, 200.0);
        }

        private double _hysteresisDb = 3.0;
        public double HysteresisDb
        {
            get => _hysteresisDb;
            set => _hysteresisDb = Math.Clamp(value, 0.5, 50.0);
        }

        private double _minPulseWidthUs = 80.0;
        public double MinPulseWidthUs
        {
            get => _minPulseWidthUs;
            set => _minPulseWidthUs = Math.Clamp(value, 1.0, 5000.0);
        }

        private double _zoomWindowMs = 30.0;
        public double ZoomWindowMs
        {
            get => _zoomWindowMs;
            set => _zoomWindowMs = Math.Clamp(value, 1.0, MaxZoomWindowMs);
        }

        /// <summary>Upper bound for <see cref="ZoomWindowMs"/> (60 s), large enough for custom Packet Analyzer windows.</summary>
        public const double MaxZoomWindowMs = 60_000.0;

        public bool FftPeakHold { get; set; } = true;
        public int ChartPointCount { get; set; } = 600;
        public bool CaptureDecodedPacketRawWindow { get; set; } = true;
        public bool AccumulateBurst { get; set; } = false;
        public bool AutoFreezeOnPulse { get; set; } = false;

        private double _unknownCaptureWindowMs = 200.0;
        public double UnknownCaptureWindowMs
        {
            get => _unknownCaptureWindowMs;
            set => _unknownCaptureWindowMs = Math.Clamp(value, 50.0, 3000.0);
        }

        public double EffectiveDecimatedSampleRateKHz =>
            Math.Round((SampleRateMHz * 1000.0) / Math.Max(1, DecimationFactor), 2);

        public double SampleResolutionUs =>
            Math.Round(1000.0 / Math.Max(0.001, EffectiveDecimatedSampleRateKHz), 2);

        /// <summary>
        /// Independent copy of every setting. Snapshot the live settings once per frame so UI edits made while
        /// a frame is being processed never change its parameters halfway through.
        /// </summary>
        public DsoSettings Clone() => (DsoSettings)MemberwiseClone();
    }

    public sealed class DsoFrameResult
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public string SourceLabel { get; init; } = "Live HackRF";
        public double CaptureOffsetMs { get; init; }
        public int RawSampleCount { get; init; }
        public int DecimatedSampleCount { get; init; }
        public double CaptureDurationMs { get; init; }
        public double ProcessingTimeMs { get; init; }
        public ChartData[] WidebandSpectrum { get; internal set; } = Array.Empty<ChartData>();
        public ChartData[] FilteredSpectrum { get; init; } = Array.Empty<ChartData>();
        public byte[] DecimatedIqBytes { get; init; } = Array.Empty<byte>();
        public SlicerResult Slicer { get; init; } = new();
        public BurstAnalysisSummary Analysis { get; init; } = new();

        /// <summary>
        /// The raw interleaved I/Q bytes this frame was processed from. Owned by the frame and never written
        /// after it is published, so consumers can keep a reference without copying. Empty when not attached.
        /// </summary>
        public byte[] RawIqBytes { get; internal set; } = Array.Empty<byte>();

        /// <summary>Position of the frame in its stream (1, 2, 3, ...); 0 for one-off frames.</summary>
        public long Sequence { get; internal set; }

        /// <summary>
        /// True when samples were lost between the previous frame of the stream and this one (HackRF ring-buffer
        /// overrun, or the frame queue dropping a frame), so this frame is not contiguous with the one before it.
        /// </summary>
        public bool SamplesDroppedBefore { get; internal set; }

        /// <summary>The settings this frame was processed with (live frames only): its own centre frequency and channel offset.</summary>
        public DsoSettings? Settings { get; internal set; }

        /// <summary>
        /// Following a hopper: the centre frequency or channel offset differs from the previous frame's, so its samples do not
        /// continue the previous frame's channel.
        /// </summary>
        public bool TuningChangedBefore { get; internal set; }

        /// <summary>Air time of the frame's last sample, when known (live frames while a hopper is tracked).</summary>
        public DateTime? SampleEndUtc { get; internal set; }

        /// <summary>The live stream was following a hopper (retuning with it) when this frame was received.</summary>
        public bool FollowingHopper { get; internal set; }

        /// <summary>While following: the hopper channel this frame was filtered on (null between hops, when the user's own filter applies).</summary>
        public double? FollowChannelMHz { get; internal set; }
    }

    /// <summary>
    /// High-speed, zero-LOH-allocation Digital Storage Oscilloscope (DSO) frame pipeline.
    /// </summary>
    public sealed class DsoFrameProcessor
    {
        private readonly DecimatingFirFilter _firDecimator = new();
        private readonly FftProcessor _widebandFft = new(512);
        private readonly FftProcessor _channelFft = new(512);
        private readonly EnvelopeSlicer _slicer = new();
        private readonly FmDemodulator _fmDemodulator = new();
        private readonly ProtocolDecoderEngine _decoder = new();

        /// <summary>Draft signature decoded in place of its saved namesake (Protocol Studio live preview).</summary>
        public ProtocolSignature? DraftSignatureOverride
        {
            get => _decoder.DraftSignatureOverride;
            set => _decoder.DraftSignatureOverride = value;
        }

        /// <inheritdoc cref="ProtocolDecoderEngine.RegisteredProtocolsOnly"/>
        public bool RegisteredProtocolsOnly
        {
            get => _decoder.RegisteredProtocolsOnly;
            set => _decoder.RegisteredProtocolsOnly = value;
        }

        /// <inheritdoc cref="ProtocolDecoderEngine.AcceptedProtocols"/>
        public IReadOnlySet<string>? AcceptedProtocols
        {
            get => _decoder.AcceptedProtocols;
            set => _decoder.AcceptedProtocols = value;
        }

        // The FIR tap cache, FFT peak-hold state and decoder are per-instance, so frames are processed one at a time.
        // Work that must run concurrently (the live RX reader vs. offline/DVR processing) uses separate instances.
        private readonly object _gate = new();

        public void ResetPeakHold()
        {
            lock (_gate)
            {
                _widebandFft.ResetPeakHold();
                _channelFft.ResetPeakHold();
            }
        }

        /// <summary>
        /// Runs one raw I/Q buffer through the DSP + slicer + decoder pipeline. Thread-safe: concurrent callers on
        /// the same instance are serialized.
        /// </summary>
        public DsoFrameResult ProcessFrame(
            ReadOnlySpan<byte> rawIqBytes,
            DsoSettings settings,
            string sourceLabel = "Live HackRF",
            bool captureDecimatedIq = false,
            double captureOffsetMs = 0.0)
        {
            lock (_gate)
            {
                return ProcessFrameCore(rawIqBytes, ReadOnlySpan<ComplexF>.Empty, settings, sourceLabel, captureDecimatedIq, captureOffsetMs);
            }
        }

        /// <summary>
        /// Like <see cref="ProcessFrame(ReadOnlySpan{byte}, DsoSettings, string, bool, double)"/> for samples that are
        /// already floating point (a channel filtered by a remote probe, sent at 16 bits), so they are processed at full
        /// precision rather than squeezed back into 8 bits first. <paramref name="cs8Rendition"/> is the same samples as
        /// interleaved signed 8-bit bytes, used only where bytes are kept (decoded packets' raw windows), as a filtered
        /// recording keeps them. DC removal does not apply: the samples are taken as they are.
        /// </summary>
        public DsoFrameResult ProcessFrame(
            ReadOnlySpan<ComplexF> samples,
            ReadOnlySpan<byte> cs8Rendition,
            DsoSettings settings,
            string sourceLabel,
            bool captureDecimatedIq = false,
            double captureOffsetMs = 0.0)
        {
            if (cs8Rendition.Length < samples.Length * 2)
                throw new ArgumentException("The 8-bit rendition must hold every sample.", nameof(cs8Rendition));
            lock (_gate)
            {
                return ProcessFrameCore(cs8Rendition, samples, settings, sourceLabel, captureDecimatedIq, captureOffsetMs);
            }
        }

        private DsoFrameResult ProcessFrameCore(
            ReadOnlySpan<byte> rawIqBytes,
            ReadOnlySpan<ComplexF> floatSamples,
            DsoSettings settings,
            string sourceLabel,
            bool captureDecimatedIq,
            double captureOffsetMs)
        {
            var sw = Stopwatch.StartNew();
            int sampleCount = floatSamples.IsEmpty ? rawIqBytes.Length / 2 : floatSamples.Length;
            if (sampleCount == 0)
            {
                return new DsoFrameResult { SourceLabel = sourceLabel, CaptureOffsetMs = Math.Round(captureOffsetMs, 2) };
            }

            int decimation = Math.Clamp(settings.DecimationFactor, 1, 500);
            int maxDecimatedCount = Math.Max(1, sampleCount / decimation);

            var rawComplex = ArrayPool<ComplexF>.Shared.Rent(sampleCount);
            var decimatedComplex = ArrayPool<ComplexF>.Shared.Rent(maxDecimatedCount);
            var envelopeDb = ArrayPool<float>.Shared.Rent(maxDecimatedCount);

            try
            {
                // 1. Convert raw HackRF sbyte I/Q to ComplexF and remove quiescent ADC DC offset (median),
                //    or take floating-point samples as they are
                int actualSamples;
                if (floatSamples.IsEmpty)
                {
                    actualSamples = ComplexF.ConvertFromHackRfBytes(rawIqBytes, rawComplex.AsSpan(0, sampleCount), removeDc: settings.RemoveDcOffset);
                }
                else
                {
                    floatSamples.CopyTo(rawComplex);
                    actualSamples = sampleCount;
                }
                var rawSpan = rawComplex.AsSpan(0, actualSamples);

                // 2. Compute Wideband FFT Spectrum across the capture buffer
                var widebandSpectrum = _widebandFft.ComputeSpectrum(
                    rawSpan,
                    settings.CenterFrequencyMHz,
                    settings.SampleRateMHz,
                    fftSize: 512,
                    maxSegments: 16,
                    usePeakHold: false);

                double inputRateHz = settings.SampleRateMHz * 1_000_000.0;
                // Already filtered to this bandwidth: a full-span bandwidth makes the FIR a straight copy
                double bwHz = settings.ChannelAlreadyFiltered ? inputRateHz : settings.ChannelBandwidthKHz * 1_000.0;
                double offsetHz = settings.FrequencyOffsetKHz * 1_000.0;

                // 3. Run Polyphase Frequency-Translating FIR Filter for Channel Spectrum (and envelope if Narrowband Filter enabled)
                int decimatedCount = _firDecimator.Process(
                    rawComplex,
                    actualSamples,
                    decimatedComplex,
                    inputRateHz,
                    bwHz,
                    decimation,
                    offsetHz);

                var decimatedSpan = decimatedComplex.AsSpan(0, decimatedCount);
                double effectiveRateHz = inputRateHz / decimation;
                double effectiveRateMHz = effectiveRateHz / 1_000_000.0;
                double tunedFreqMHz = settings.CenterFrequencyMHz + (settings.FrequencyOffsetKHz / 1000.0);

                // 4. Compute Filtered Channel FFT Spectrum
                var filteredSpectrum = _channelFft.ComputeSpectrum(
                    decimatedSpan,
                    tunedFreqMHz,
                    effectiveRateMHz,
                    fftSize: 512,
                    maxSegments: 16,
                    usePeakHold: false);

                // 5. Compute High-Resolution Decimated Envelope Power (dB)
                if (settings.EnableNarrowbandFirFilter)
                {
                    // Use narrowband FIR-filtered complex samples
                    for (int i = 0; i < decimatedCount; i++)
                    {
                        float magSq = decimatedComplex[i].MagnitudeSquared;
                        envelopeDb[i] = 10f * MathF.Log10(magSq + 1e-6f) + 20f;
                    }
                }
                else
                {
                    // Wideband Incoherent Power Boxcar Decimation:
                    // Averages (I^2 + Q^2) over each M-sample block so carrier frequency offsets never cause phase cancellation!
                    // Blocks of outputs per task: one task per output point spent more time scheduling than summing.
                    const int EnvelopeBlock = 512;
                    int blocks = (decimatedCount + EnvelopeBlock - 1) / EnvelopeBlock;
                    Parallel.For(0, blocks, block =>
                    {
                        int end = Math.Min(decimatedCount, (block + 1) * EnvelopeBlock);
                        for (int outIdx = block * EnvelopeBlock; outIdx < end; outIdx++)
                        {
                            float sumPower = SimdKernels.SumMagnitudeSquared(rawComplex.AsSpan(outIdx * decimation, decimation));
                            float meanPower = sumPower / decimation;
                            envelopeDb[outIdx] = 10f * MathF.Log10(meanPower + 1e-6f) + 20f;
                        }
                    });
                }

                // 6. Run Slicer & Protocol Decoder according to DemodulationMode (AmOok, FmFsk, or Auto)
                SlicerResult slicerResult;
                BurstAnalysisSummary analysis;

                if (settings.DemodulationMode == DemodulationMode.FmFsk)
                {
                    (slicerResult, analysis) = RunFskPipeline(decimatedSpan, envelopeDb.AsSpan(0, decimatedCount), effectiveRateHz, settings);
                }
                else if (settings.DemodulationMode == DemodulationMode.AmOok)
                {
                    slicerResult = _slicer.ProcessEnvelopeDb(
                        envelopeDb.AsSpan(0, decimatedCount),
                        effectiveRateHz,
                        manualTriggerDb: settings.UseManualTrigger ? settings.ManualTriggerDb : null,
                        hysteresisDb: settings.HysteresisDb,
                        minPulseUs: settings.MinPulseWidthUs,
                        preTriggerMs: 1.5,
                        zoomWindowMs: settings.ZoomWindowMs,
                        chartPoints: settings.ChartPointCount);

                    analysis = slicerResult.Pulses.Length >= 8
                        ? SafeAnalyze(slicerResult.Pulses, isFsk: false)
                        : new BurstAnalysisSummary { TotalPulses = slicerResult.Pulses.Length, EncodingGuess = "Waiting for signal..." };
                }
                else
                {
                    // Auto Mode: Run AM/OOK Slicer & Decoder first
                    var ookSlicer = _slicer.ProcessEnvelopeDb(
                        envelopeDb.AsSpan(0, decimatedCount),
                        effectiveRateHz,
                        manualTriggerDb: settings.UseManualTrigger ? settings.ManualTriggerDb : null,
                        hysteresisDb: settings.HysteresisDb,
                        minPulseUs: settings.MinPulseWidthUs,
                        preTriggerMs: 1.5,
                        zoomWindowMs: settings.ZoomWindowMs,
                        chartPoints: settings.ChartPointCount);

                    var ookAnalysis = ookSlicer.Pulses.Length >= 8
                        ? SafeAnalyze(ookSlicer.Pulses, isFsk: false)
                        : new BurstAnalysisSummary { TotalPulses = ookSlicer.Pulses.Length, EncodingGuess = "Waiting for signal..." };

                    slicerResult = ookSlicer;
                    analysis = ookAnalysis;

                    // If OOK did not decode any valid packet and a strong RF carrier is present, probe FM/FSK demodulation
                    if (ookAnalysis.DecodedPackets.Count == 0 && (ookSlicer.SnrDb >= 5.0 || ookSlicer.PeakPowerDb >= 32.0))
                    {
                        var (fskSlicer, fskAnalysis) = RunFskPipeline(decimatedSpan, envelopeDb.AsSpan(0, decimatedCount), effectiveRateHz, settings);
                        if (fskAnalysis.DecodedPackets.Count > 0 || (fskSlicer.Triggered && !ookSlicer.Triggered))
                        {
                            slicerResult = fskSlicer;
                            analysis = fskAnalysis;
                        }
                    }
                }

                if (analysis.DecodedPackets.Count > 0)
                {
                    int validByteLen = actualSamples * 2;
                    var validRawBytes = rawIqBytes.Slice(0, validByteLen);

                    foreach (var pkt in analysis.DecodedPackets)
                    {
                        pkt.CaptureCenterFrequencyMHz = settings.CenterFrequencyMHz;
                        pkt.CaptureSampleRateMHz = settings.SampleRateMHz;
                        pkt.CaptureSnrDb = slicerResult.SnrDb;

                        if (settings.CaptureDecodedPacketRawWindow)
                        {
                            pkt.CaptureTuning = RadioSignal.Capture.CaptureDsoSettings.FromSettings(settings);
                            pkt.RawIqWindowBytes = ExtractPacketRawWindow(validRawBytes, pkt, inputRateHz);
                        }
                    }
                }

                // 8. Convert Decimated Complex Channel to interleaved signed 8-bit I/Q bytes (only when requested for recording)
                byte[] decimatedIqBytes = Array.Empty<byte>();
                if (captureDecimatedIq && decimatedCount > 0)
                {
                    decimatedIqBytes = new byte[decimatedCount * 2];
                    for (int i = 0; i < decimatedCount; i++)
                    {
                        float r = decimatedComplex[i].Real;
                        float im = decimatedComplex[i].Imag;
                        int ir = (int)(r >= 0 ? r + 0.5f : r - 0.5f);
                        int ii = (int)(im >= 0 ? im + 0.5f : im - 0.5f);
                        decimatedIqBytes[2 * i] = unchecked((byte)(sbyte)Math.Clamp(ir, -127, 127));
                        decimatedIqBytes[2 * i + 1] = unchecked((byte)(sbyte)Math.Clamp(ii, -127, 127));
                    }
                }

                sw.Stop();
                return new DsoFrameResult
                {
                    Timestamp = DateTime.Now,
                    SourceLabel = sourceLabel,
                    CaptureOffsetMs = Math.Round(captureOffsetMs, 2),
                    RawSampleCount = actualSamples,
                    DecimatedSampleCount = decimatedCount,
                    CaptureDurationMs = Math.Round(actualSamples * 1000.0 / inputRateHz, 2),
                    ProcessingTimeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    WidebandSpectrum = widebandSpectrum,
                    FilteredSpectrum = filteredSpectrum,
                    DecimatedIqBytes = decimatedIqBytes,
                    Slicer = slicerResult,
                    Analysis = analysis
                };
            }
            finally
            {
                ArrayPool<ComplexF>.Shared.Return(rawComplex);
                ArrayPool<ComplexF>.Shared.Return(decimatedComplex);
                ArrayPool<float>.Shared.Return(envelopeDb);
            }
        }

        private (SlicerResult Slicer, BurstAnalysisSummary Analysis) RunFskPipeline(
            ReadOnlySpan<ComplexF> decimatedSpan,
            ReadOnlySpan<float> envelopeDbSpan,
            double effectiveRateHz,
            DsoSettings settings)
        {
            double? manualTrigKHz = (settings.UseManualTrigger && settings.DemodulationMode == DemodulationMode.FmFsk)
                ? settings.ManualTriggerDb
                : null;

            var fskSlicer = _fmDemodulator.ProcessFsk(
                decimatedSpan,
                envelopeDbSpan,
                effectiveRateHz,
                invertPolarity: settings.InvertFskPolarity,
                manualTriggerKHz: manualTrigKHz,
                hysteresisKHz: settings.HysteresisDb,
                minPulseUs: settings.MinPulseWidthUs,
                preTriggerMs: 1.5,
                zoomWindowMs: settings.ZoomWindowMs,
                chartPoints: settings.ChartPointCount);

            var fskAnalysis = fskSlicer.Pulses.Length >= 8
                ? SafeAnalyze(fskSlicer.Pulses, isFsk: true, fskDeviationKHz: fskSlicer.FskDeviationKHz)
                : new BurstAnalysisSummary { TotalPulses = fskSlicer.Pulses.Length, EncodingGuess = "Waiting for FSK signal..." };

            // In Auto mode, if primary Mark/Space polarity produced no decoded packets, check inverted Mark/Space polarity
            if (fskAnalysis.DecodedPackets.Count == 0 && !settings.InvertFskPolarity && fskSlicer.FskDeviationKHz >= 1.5)
            {
                var invSlicer = _fmDemodulator.ProcessFsk(
                    decimatedSpan,
                    envelopeDbSpan,
                    effectiveRateHz,
                    invertPolarity: true,
                    manualTriggerKHz: manualTrigKHz,
                    hysteresisKHz: settings.HysteresisDb,
                    minPulseUs: settings.MinPulseWidthUs,
                    preTriggerMs: 1.5,
                    zoomWindowMs: settings.ZoomWindowMs,
                    chartPoints: settings.ChartPointCount);

                if (invSlicer.Pulses.Length >= 8)
                {
                    var invAnalysis = SafeAnalyze(invSlicer.Pulses, isFsk: true, fskDeviationKHz: invSlicer.FskDeviationKHz);
                    if (invAnalysis.DecodedPackets.Count > 0)
                    {
                        return (invSlicer, invAnalysis);
                    }
                }
            }

            return (fskSlicer, fskAnalysis);
        }

        /// <summary>
        /// Runs the protocol decoder on one frame's pulses. The pulse timings come straight from the air, so a decoder
        /// bug triggered by a crafted (or just unusual) transmission must only lose that frame: letting the exception
        /// escape would fault the live reader and disconnect the radio, and re-sending the frame would do it again.
        /// </summary>
        private BurstAnalysisSummary SafeAnalyze(ReadOnlySpan<PulseSymbol> pulses, bool isFsk, double fskDeviationKHz = 0.0)
        {
            try
            {
                return _decoder.Analyze(pulses, isFsk, fskDeviationKHz);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"[DsoFrameProcessor] Decoder failed on a {pulses.Length}-pulse frame: {ex}");
                return new BurstAnalysisSummary
                {
                    TotalPulses = pulses.Length,
                    EncodingGuess = $"Decoder error: {ex.GetType().Name}"
                };
            }
        }

        internal static byte[] ExtractPacketRawWindow(
            ReadOnlySpan<byte> rawIqBytes,
            double burstStartMs,
            double burstEndMs,
            double inputRateHz)
        {
            int totalSamples = rawIqBytes.Length / 2;
            if (totalSamples == 0)
                return Array.Empty<byte>();

            double samplesPerMs = inputRateHz / 1000.0;
            double burstDurationMs = Math.Max(5.0, burstEndMs - burstStartMs);
            double windowDurationMs = burstDurationMs + 8.0; // 2.5 ms lead-in + 5.5 ms lead-out

            int startSample = Math.Max(0, (int)Math.Floor((burstStartMs - 2.5) * samplesPerMs));
            int endSample = Math.Min(totalSamples, (int)Math.Ceiling((burstStartMs - 2.5 + windowDurationMs) * samplesPerMs));

            int windowSamples = endSample - startSample;
            int minWindowSamples = Math.Min(totalSamples, 2048);
            if (windowSamples < minWindowSamples)
            {
                endSample = Math.Min(totalSamples, startSample + minWindowSamples);
                if (endSample - startSample < minWindowSamples)
                {
                    startSample = Math.Max(0, endSample - minWindowSamples);
                }
            }

            int byteOffset = startSample * 2;
            int byteCount = Math.Max(0, (endSample - startSample) * 2);
            return rawIqBytes.Slice(byteOffset, byteCount).ToArray();
        }

        internal static byte[] ExtractPacketRawWindow(
            ReadOnlySpan<byte> rawIqBytes,
            DecodedPacket pkt,
            double inputRateHz)
        {
            return ExtractPacketRawWindow(rawIqBytes, pkt.BurstStartTimeMs, pkt.BurstEndTimeMs, inputRateHz);
        }
    }
}
