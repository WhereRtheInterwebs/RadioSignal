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

        private int _decimationFactor = 16;
        public int DecimationFactor
        {
            get => _decimationFactor;
            set => _decimationFactor = Math.Clamp(value, 1, 500);
        }

        public TriggerMode TriggerMode { get; set; } = TriggerMode.Auto;
        public bool UseManualTrigger { get; set; } = false;

        private double _manualTriggerDb = 35.0;
        public double ManualTriggerDb
        {
            get => _manualTriggerDb;
            set => _manualTriggerDb = Math.Clamp(value, 0.0, 100.0);
        }

        private double _hysteresisDb = 3.0;
        public double HysteresisDb
        {
            get => _hysteresisDb;
            set => _hysteresisDb = Math.Clamp(value, 0.5, 20.0);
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
            set => _zoomWindowMs = Math.Clamp(value, 1.0, 500.0);
        }

        public bool FftPeakHold { get; set; } = true;
        public int ChartPointCount { get; set; } = 600;
        public bool CaptureDecodedPacketRawWindow { get; set; } = true;

        public double EffectiveDecimatedSampleRateKHz =>
            Math.Round((SampleRateMHz * 1000.0) / Math.Max(1, DecimationFactor), 2);

        public double SampleResolutionUs =>
            Math.Round(1000.0 / Math.Max(0.001, EffectiveDecimatedSampleRateKHz), 2);
    }

    public sealed class DsoFrameResult
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public string SourceLabel { get; init; } = "Live HackRF";
        public int RawSampleCount { get; init; }
        public int DecimatedSampleCount { get; init; }
        public double CaptureDurationMs { get; init; }
        public double ProcessingTimeMs { get; init; }
        public ChartData[] WidebandSpectrum { get; init; } = Array.Empty<ChartData>();
        public ChartData[] FilteredSpectrum { get; init; } = Array.Empty<ChartData>();
        public byte[] DecimatedIqBytes { get; init; } = Array.Empty<byte>();
        public SlicerResult Slicer { get; init; } = new();
        public BurstAnalysisSummary Analysis { get; init; } = new();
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
        private readonly ProtocolDecoderEngine _decoder = new();

        public void ResetPeakHold()
        {
            _widebandFft.ResetPeakHold();
            _channelFft.ResetPeakHold();
        }

        public DsoFrameResult ProcessFrame(
            ReadOnlySpan<byte> rawIqBytes,
            DsoSettings settings,
            string sourceLabel = "Live HackRF",
            bool captureDecimatedIq = false)
        {
            var sw = Stopwatch.StartNew();
            int sampleCount = rawIqBytes.Length / 2;
            if (sampleCount == 0)
            {
                return new DsoFrameResult { SourceLabel = sourceLabel };
            }

            int decimation = Math.Clamp(settings.DecimationFactor, 1, 500);
            int maxDecimatedCount = Math.Max(1, sampleCount / decimation);

            var rawComplex = ArrayPool<ComplexF>.Shared.Rent(sampleCount);
            var decimatedComplex = ArrayPool<ComplexF>.Shared.Rent(maxDecimatedCount);
            var envelopeDb = ArrayPool<float>.Shared.Rent(maxDecimatedCount);

            try
            {
                // 1. Convert raw HackRF sbyte I/Q to ComplexF and remove quiescent ADC DC offset (median)
                int actualSamples = ComplexF.ConvertFromHackRfBytes(rawIqBytes, rawComplex.AsSpan(0, sampleCount), removeDc: true);
                var rawSpan = rawComplex.AsSpan(0, actualSamples);

                // 2. Compute Wideband FFT Spectrum across the capture buffer
                var widebandSpectrum = _widebandFft.ComputeSpectrum(
                    rawSpan,
                    settings.CenterFrequencyMHz,
                    settings.SampleRateMHz,
                    fftSize: 512,
                    maxSegments: 16,
                    usePeakHold: settings.FftPeakHold);

                double inputRateHz = settings.SampleRateMHz * 1_000_000.0;
                double bwHz = settings.ChannelBandwidthKHz * 1_000.0;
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
                    Parallel.For(0, decimatedCount, outIdx =>
                    {
                        int baseIdx = outIdx * decimation;
                        float sumPower = 0f;
                        for (int j = 0; j < decimation; j++)
                        {
                            sumPower += rawComplex[baseIdx + j].MagnitudeSquared;
                        }
                        float meanPower = sumPower / decimation;
                        envelopeDb[outIdx] = 10f * MathF.Log10(meanPower + 1e-6f) + 20f;
                    });
                }

                // 6. Run High-Resolution Envelope Slicer (Schmitt trigger + Burst Window Isolation)
                var slicerResult = _slicer.ProcessEnvelopeDb(
                    envelopeDb.AsSpan(0, decimatedCount),
                    effectiveRateHz,
                    manualTriggerDb: settings.UseManualTrigger ? settings.ManualTriggerDb : null,
                    hysteresisDb: settings.HysteresisDb,
                    minPulseUs: settings.MinPulseWidthUs,
                    preTriggerMs: 1.5,
                    zoomWindowMs: settings.ZoomWindowMs,
                    chartPoints: settings.ChartPointCount);

                // 7. Run Known Signature + Universal Histogram Protocol Decoder on the full-resolution PulseSymbols
                var analysis = slicerResult.Pulses.Length >= 8
                    ? _decoder.Analyze(slicerResult.Pulses)
                    : new BurstAnalysisSummary { TotalPulses = slicerResult.Pulses.Length, EncodingGuess = "Waiting for signal..." };

                if (analysis.DecodedPackets.Count > 0)
                {
                    byte[]? sharedWindow = null;
                    int validByteLen = actualSamples * 2;
                    var validRawBytes = rawIqBytes.Slice(0, validByteLen);
                    int targetFrameSamples = Math.Clamp((int)Math.Round(inputRateHz * 0.0625), 65_536, 1_200_000);

                    foreach (var pkt in analysis.DecodedPackets)
                    {
                        pkt.CaptureCenterFrequencyMHz = settings.CenterFrequencyMHz;
                        pkt.CaptureSampleRateMHz = settings.SampleRateMHz;
                        pkt.CaptureSnrDb = slicerResult.SnrDb;

                        if (settings.CaptureDecodedPacketRawWindow)
                        {
                            if (actualSamples <= targetFrameSamples && analysis.DecodedPackets.Count == 1)
                            {
                                sharedWindow ??= validRawBytes.ToArray();
                                pkt.RawIqWindowBytes = sharedWindow;
                            }
                            else
                            {
                                pkt.RawIqWindowBytes = ExtractPacketRawWindow(validRawBytes, pkt, inputRateHz, targetFrameSamples);
                            }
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

        private static byte[] ExtractPacketRawWindow(
            ReadOnlySpan<byte> rawIqBytes,
            DecodedPacket pkt,
            double inputRateHz,
            int targetFrameSamples)
        {
            int totalSamples = rawIqBytes.Length / 2;
            if (totalSamples == 0)
                return Array.Empty<byte>();

            if (totalSamples <= targetFrameSamples)
                return rawIqBytes.ToArray();

            double samplesPerMs = inputRateHz / 1000.0;
            int minWindowSamples = Math.Min(totalSamples, targetFrameSamples);
            int maxWindowSamples = Math.Min(totalSamples, 1_200_000);

            int startSample = Math.Max(0, (int)Math.Floor((pkt.BurstStartTimeMs - 2.5) * samplesPerMs));
            int endSample = Math.Min(totalSamples, (int)Math.Ceiling((pkt.BurstEndTimeMs + 10.0) * samplesPerMs));

            int windowSamples = endSample - startSample;
            if (windowSamples < minWindowSamples)
            {
                endSample = Math.Min(totalSamples, startSample + minWindowSamples);
                startSample = Math.Max(0, endSample - minWindowSamples);
            }
            else if (windowSamples > maxWindowSamples)
            {
                endSample = Math.Min(totalSamples, startSample + maxWindowSamples);
            }

            int byteOffset = startSample * 2;
            int byteCount = Math.Max(0, (endSample - startSample) * 2);
            return rawIqBytes.Slice(byteOffset, byteCount).ToArray();
        }
    }
}
