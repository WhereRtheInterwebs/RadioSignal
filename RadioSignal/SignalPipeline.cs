using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using nethackrf;

namespace RadioSignal
{
    public class SignalPipeline : IDisposable
    {
        #region Properties
        double _centerFrequencyMHz;
        double centerFrequencyMHz
        {
            get => _centerFrequencyMHz;
            set
            {
                _centerFrequencyMHz = value;
                device.CarrierFrequencyMHz = _centerFrequencyMHz;
            }
        }

        double _sampleRateMHz;
        double sampleRateMHz
        {
            get => _sampleRateMHz;
            set
            {
                _sampleRateMHz = value;
                device.SampleFrequencyMHz = _sampleRateMHz;
            }
        }

        double _filterBandwidthMHz;
        double filterBandwidthMHz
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

        SemaphoreSlim transmitLock = new SemaphoreSlim(1);
        SemaphoreSlim frequencyLock = new SemaphoreSlim(1);

        NetHackrf.hackrf_device_info[] devices;

        NetHackrf device;

        public SignalPipeline(double StartingFreqMHz)
        {
            devices = NetHackrf.HackrfDeviceList();

            device = devices[0].OpenDevice();

            centerFrequencyMHz = StartingFreqMHz;
        }

        public SignalPipeline SetFrequency(double frequencyMHz)
        {
            centerFrequencyMHz = frequencyMHz;
            return this;
        }

        public Task<SignalPipeline> TransmitCode(IEnumerable<int> timings) => TransmitCode(timings.ToArray());
        public async Task<SignalPipeline> TransmitCode(int[] timings)
        {
            try
            {
                await frequencyLock.WaitAsync();
                await transmitLock.WaitAsync();

                sampleRateMHz      = 8;
                filterBandwidthMHz = 1.75;
                TXVGAGainDb        = 10;
                AMPEnable          = true;

                var sampleRate = sampleRateMHz * 1_000_000;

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

                using var txStream = device.StartTX();

                Console.WriteLine("Transmitting... Press Enter to stop.");

                var cts = new CancellationTokenSource();
                var task = Task.Run(() =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        // Continuously write the same buffer to repeat the code
                        txStream.Write(txBuffer, 0, txBuffer.Length);
                    }
                }, cts.Token);

                Console.ReadLine(); // Wait for user to press Enter
                cts.Cancel();
                await task;

                Console.WriteLine("Transmission stopped.");
            }
            finally
            {
                frequencyLock.Release();
                transmitLock.Release();
            }
            return this;
        }

        public void Dispose() => device.Dispose();
    }
}
