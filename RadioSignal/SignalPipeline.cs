using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using nethackrf;
using RadioSignal.Models;
using MathNet.Numerics.IntegralTransforms;
using System.Numerics;
using MathNet.Numerics;

namespace RadioSignal
{
    public class SignalPipeline : IDisposable
    {
        #region Properties
        double _centerFrequencyMHz;
        double CenterFrequencyMHz
        {
            get => _centerFrequencyMHz;
            set
            {
                _centerFrequencyMHz = value;
                device.CarrierFrequencyMHz = _centerFrequencyMHz;
            }
        }

        double _sampleRateMHz;
        double SampleRateMHz
        {
            get => _sampleRateMHz;
            set
            {
                _sampleRateMHz = value;
                device.SampleFrequencyMHz = _sampleRateMHz;
            }
        }

        double _filterBandwidthMHz;
        double FilterBandwidthMHz
        {
            get => _filterBandwidthMHz;
            set
            {
                _filterBandwidthMHz = value;
                device.FilterBandwidthMHz = _filterBandwidthMHz;
            }
        }

        double _TXVGAGainDb;
        double TXVGAGainDb
        {
            get => _TXVGAGainDb;
            set
            {
                _TXVGAGainDb = value;
                device.TXVGAGainDb = _TXVGAGainDb;
            }
        }

        double _LNAGainDb;
        double LNAGainDb
        {
            get => _LNAGainDb;
            set
            {
                _LNAGainDb = value;
                device.LNAGainDb = _LNAGainDb;
            }
        }

        double _VGAGainDb;
        double VGAGainDb
        {
            get => _VGAGainDb;
            set
            {
                _VGAGainDb = value;
                device.VGAGainDb = _VGAGainDb;
            }
        }

        bool _AMPEnable;
        bool AMPEnable
        {
            get => _AMPEnable;
            set
            {
                _AMPEnable = value;
                device.AMPEnable = _AMPEnable;
            }
        }
        #endregion

        SemaphoreSlim TxRxLock = new SemaphoreSlim(1);

        NetHackrf device;

        public SignalPipeline(double StartingFreqMHz)
        {
            var devices = NetHackrf.HackrfDeviceList();

            device = devices[0].OpenDevice();

            CenterFrequencyMHz = StartingFreqMHz;
            TXVGAGainDb        = 10;
            LNAGainDb          = 40;
            VGAGainDb          = 40;
            SampleRateMHz      = 20;
        }

        public async Task<SignalPipeline> SetFrequencyAsync(double frequencyMHz)
        {
            CenterFrequencyMHz = frequencyMHz;
            return this;
        }
        public SignalPipeline SetTXVGAGainDb(double gainDb)
        {
            TXVGAGainDb = gainDb;
            return this;
        }
        public SignalPipeline SetLNAGainDb(double gainDb)
        {
            LNAGainDb = gainDb;
            return this;
        }
        public SignalPipeline SetVGAGainDb(double gainDb)
        {
            VGAGainDb = gainDb;
            return this;
        }

        #region Transmit
        public Task<SignalPipeline> TransmitCode(IEnumerable<int> timings, double? FrequencyMHz = null) => TransmitCode(timings.ToArray(), FrequencyMHz);
        public async Task<SignalPipeline> TransmitCode(int[] timings, double? FrequencyMHz = null)
        {
            try
            {
                await TxRxLock.WaitAsync();

                if (FrequencyMHz.HasValue)
                    CenterFrequencyMHz = FrequencyMHz.Value;
                SampleRateMHz          = 8;
                FilterBandwidthMHz     = 1.75;
                AMPEnable              = true;

                var sampleRate = SampleRateMHz * 1_000_000;

                // Calculate total duration of the pattern to generate the buffer
                long totalDurationUs = 0;
                foreach (var p in timings) totalDurationUs += p;

                // Calculate buffer size. Each sample is 2 bytes (I and Q).
                int bufferSize = (int)(totalDurationUs / 1_000_000.0 * sampleRate) * 2;
                // Ensure buffer size is a multiple of 2
                if (bufferSize % 2 != 0) bufferSize++;

                byte[] txBuffer = new byte[bufferSize];
                Console.WriteLine($"Generating {totalDurationUs / 1000.0:F2} ms signal buffer ({txBuffer.Length} bytes)...");

                long currentSampleIndex = 0;
                bool isTransmitting = false;

                for (int i = 0; i < timings.Length; i++)
                {
                    int pulseDurationUs = timings[i];
                    long numSamplesForPulse = (long)(pulseDurationUs / 1_000_000.0 * sampleRate);

                    for (int j = 0; j < numSamplesForPulse; j++)
                    {
                        // Ensure we don't write past the buffer
                        if ((currentSampleIndex * 2) >= bufferSize - 1) break;

                        if (isTransmitting)
                        {
                            // Generate carrier signal (ON) - Simplest ASK method
                            sbyte iValue = 127;
                            sbyte qValue = 0;
                            txBuffer[currentSampleIndex * 2] = (byte)iValue;
                            txBuffer[currentSampleIndex * 2 + 1] = (byte)qValue;
                        }
                        else
                        {
                            // Generate silence (OFF)
                            txBuffer[currentSampleIndex * 2] = 0;
                            txBuffer[currentSampleIndex * 2 + 1] = 0;
                        }
                        currentSampleIndex++;
                    }
                    // Alternate between transmitting and not transmitting
                    isTransmitting = !isTransmitting;
                }

                Console.WriteLine("Signal buffer generated. Starting transmission...");
                await WaitFinishStreaming();
                using var txStream = device.StartTX();

                //Console.WriteLine("Transmitting... Press Enter to stop.");

                var cts = new CancellationTokenSource();
                //var task = Task.Run(() =>
                //{
                    //while (!cts.IsCancellationRequested)
                    for (var i = 0; i < 50; i++)
                    {
                        // Continuously write the same buffer to repeat the code
                        txStream.Write(txBuffer, 0, txBuffer.Length);
                    }
                //}, cts.Token);

                //Console.ReadLine(); // Wait for user to press Enter
                cts.Cancel();
                //await task;

                Console.WriteLine("Transmission stopped.");
            }
            finally
            {
                TxRxLock.Release();
            }
            return this;
        }
        #endregion

        #region Receive
        /// <summary>
        /// Receives and decodes a CAME 12-bit signal.
        /// </summary>
        public async Task<SignalPipeline> ReceiveCode()
        {
            try
            {
                await TxRxLock.WaitAsync();

                SampleRateMHz      = 8;
                FilterBandwidthMHz = 1.75;
                AMPEnable          = false;

                double sampleRate = SampleRateMHz * 1_000_000;
                // The number of samples that correspond to our pulse timings
                int shortPulseSamples = (int)(334 / 1_000_000.0 * sampleRate);
                int longPulseSamples = (int)(667 / 1_000_000.0 * sampleRate);
                // A tolerance for matching pulses, e.g., 50% of the short pulse duration
                int toleranceSamples = (int)(shortPulseSamples * 0.5);

                // A threshold to decide if a signal is ON or OFF. This will need tuning.
                const int powerThreshold = 1500;

                Console.WriteLine("Listening for CAME signals... Press Enter to stop.");
                Console.WriteLine($"Using Power Threshold: {powerThreshold}. Adjust if needed.");

                using var rxStream = device.StartRX();
                byte[] buffer = new byte[1024 * 16];
                bool currentlyHigh = false;
                long pulseStartSample = 0;
                long totalSamplesRead = 0;
                List<Tuple<bool, long>> pulses = new List<Tuple<bool, long>>();

                while (!Console.KeyAvailable)
                {
                    int bytesRead = rxStream.Read(buffer, 0, buffer.Length);
                    if (bytesRead == 0) { Thread.Sleep(100); continue; }

                    for (int i = 0; i < bytesRead; i += 2)
                    {
                        // Calculate the power of the current IQ sample (I^2 + Q^2)
                        sbyte iVal = (sbyte)buffer[i];
                        sbyte qVal = (sbyte)buffer[i + 1];
                        int power = iVal * iVal + qVal * qVal;

                        Console.WriteLine(power);

                        bool isHigh = power > powerThreshold;

                        if (isHigh)
                            Console.WriteLine("POWER!");

                        if (isHigh != currentlyHigh)
                        {
                            // State has changed (e.g., from OFF to ON)
                            long pulseEndSample = totalSamplesRead + (i / 2);
                            long pulseDurationSamples = pulseEndSample - pulseStartSample;

                            // Add the completed pulse (the one that just ended) to our list
                            if (pulseDurationSamples > 0)
                                pulses.Add(new Tuple<bool, long>(currentlyHigh, pulseDurationSamples));

                            // Try to decode the sequence of pulses we've collected
                            DecodePulseStream(pulses, shortPulseSamples, longPulseSamples, toleranceSamples);

                            // Reset for the new pulse
                            pulseStartSample = pulseEndSample;
                            currentlyHigh = isHigh;
                        }
                    }
                    totalSamplesRead += bytesRead / 2;
                }
            }
            finally
            {
                TxRxLock.Release();
            }
            return this;
        }

        public async IAsyncEnumerable<Complex[]> GetRawIqStreamAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                await TxRxLock.WaitAsync(cancellationToken);

                int bufferSize = 512 * 2;
                var buffer = new byte[bufferSize];
                await WaitFinishStreaming();
                using var rxStream = device.StartRX();

                while (!cancellationToken.IsCancellationRequested)
                {
                    await rxStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);

                    yield return ConvertToIQ(buffer);
                }
            }
            finally
            {
                TxRxLock.Release();
            }
        }

        public FftDataPoint[] ComputeFft(Complex[] iqSamples)
        {
            int n = iqSamples.Length;

            // Perform the FFT in place
            Fourier.Forward(iqSamples, FourierOptions.Matlab);
            // Convert to magnitude and frequency bins
            FftDataPoint[] fftDataPoints = new FftDataPoint[n];
            for (int i = 0; i < iqSamples.Length; i++)
            {
                double frequency = i * n;
                double magnitude = iqSamples[i].Magnitude;
                double powerDb = 10 * Math.Log10(magnitude * magnitude + 1e-12); // Avoid log(0)
                fftDataPoints[i] = new FftDataPoint
                {
                    Frequency = frequency,
                    Magnitude = magnitude
                };
            }

            //return fftDataPoints;
            return FftShift(fftDataPoints, n);
        }

        public FftDataPoint[] FftShift(FftDataPoint[] fftData, int n)
        {
            var shiftedData = new FftDataPoint[n];
            int h = n / 2;

            Array.Copy(fftData, h, shiftedData, 0, n - h);
            Array.Copy(fftData, 0, shiftedData, n - h, h);

            double freqResolution = SampleRateMHz * 1_000_000 / n;
            for (int i = 0; i < n; i++)
            {
                shiftedData[i].Frequency = (i - h) * freqResolution;
            }

            return shiftedData;
        }
        #endregion

        /// <summary>
        /// Attempts to decode a list of captured pulses into a CAME 12-bit code.
        /// </summary>
        private static void DecodePulseStream(List<Tuple<bool, long>> pulses, int shortPulse, int longPulse, int tolerance)
        {
            // We need at least 24 pulses (12 ON, 12 OFF) to form a 12-bit code
            if (pulses.Count < 24) return;

            int decodedData = 0;
            int bitCount = 0;

            // Iterate through the pulses in pairs (ON, OFF)
            for (int i = 0; i < pulses.Count - 1; i += 2)
            {
                bool onState = pulses[i].Item1;
                long onDuration = pulses[i].Item2;
                long offDuration = pulses[i + 1].Item2;

                // We only care about ON pulses followed by OFF pulses
                if (!onState) continue;

                // Check for a '0' bit (short ON, long OFF)
                if (Math.Abs(onDuration - shortPulse) < tolerance && Math.Abs(offDuration - longPulse) < tolerance)
                {
                    decodedData <<= 1; // Shift left and add 0
                    bitCount++;
                }
                // Check for a '1' bit (long ON, short OFF)
                else if (Math.Abs(onDuration - longPulse) < tolerance && Math.Abs(offDuration - shortPulse) < tolerance)
                {
                    decodedData = (decodedData << 1) | 1; // Shift left and add 1
                    bitCount++;
                }
                else
                {
                    // Mismatched pulse, reset decoding
                    bitCount = 0;
                    decodedData = 0;
                }

                // If we have successfully decoded 12 bits, we have a valid code
                if (bitCount == 12)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"\n--- CAME Code Received! ---");
                    Console.WriteLine($"  Decimal: {decodedData}");
                    Console.WriteLine($"  Binary:  {Convert.ToString(decodedData, 2).PadLeft(12, '0')}");
                    Console.ResetColor();

                    // Clear the pulse buffer and reset to avoid re-decoding the same signal
                    pulses.Clear();
                    bitCount = 0;
                    decodedData = 0;
                    return; // Exit after finding a code
                }
            }

            // If we have a lot of pulses but no match, clear the buffer to start fresh
            if (pulses.Count > 50)
            {
                pulses.Clear();
            }
        }

        static Complex[] ConvertToIQ(byte[] buffer)
        {
            Complex[] ret = new Complex[buffer.Length / 2];
            for (int i = 0; i < ret.Length; i++)
            {
                ret[i] = new Complex((sbyte)(buffer[2 * i]), (sbyte)(buffer[2 * i + 1]));
            }
            return ret;
        }

        async Task WaitFinishStreaming()
        {
            while (device.IsStreaming)
            {
                await Task.Delay(100);
            }
        }

        public void Dispose() => device.Dispose();
    }
}
