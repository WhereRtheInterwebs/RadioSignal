using RadioSignal;

Program3.Main(args);

//using nethackrf;
//using System.Collections;
//using static nethackrf.NetHackrf;

//var devices = NetHackrf.HackrfDeviceList();

//using NetHackrf device = devices[0].OpenDevice(); // connect to a first hackrf in the list

////Console.WriteLine(device.HackrfVersion);
////Console.WriteLine(device.UsbApiVersion);
////device.CarrierFrequencyMHz = 434; // set carrier frequency
////device.SampleFrequencyMHz = 2; // set sample frequency
////device.FilterBandwidthMHz = 0.5;
////device.TXVGAGainDb = 50; // set TX amplifier gain
////byte[] buf = new byte[20000000];
////double phase = 0;
////for (int i = 0; i < buf.Length; i += 2) // calculate NFM test signal
////{
////    double signal = 50.0 * Math.Sin((double)i / 4000.0 * Math.PI * 2.0);
////    phase += signal * 0.0001;
////    buf[i] = (byte)((sbyte)(Math.Sin(phase) * 120.0));
////    buf[i + 1] = (byte)((sbyte)(Math.Cos(phase) * 120.0));
////}
////using var writer = device.StartTX(); // start tx stream
////for (int i = 0; i < 10; i++)
////{
////    writer.Write(buf, 0, 2000000); // send NFM signal to hackrf
////    Console.WriteLine($"Writing block #{i}...");
////}



///// <summary>
///// Generates I/Q samples for an On-Off Keyed (AM) signal.
///// </summary>
///// <param name="code">An array of 1s (pulse) and 0s (gap).</param>
///// <param name="pulseLengthSamples">How many samples long each pulse or gap should be.</param>
///// <param name="repeatCount">How many times to repeat the entire code sequence.</param>
///// <returns>A byte array of I/Q samples ready for transmission.</returns>
///// 
//static byte[] GenerateOOKSignal(int[] code, int pulseLengthSamples, int repeatCount)
//{
//    // Each sample is 2 bytes (I and Q).
//    var pulseBuffer = new List<byte>(code.Length * pulseLengthSamples * 2 * repeatCount);

//    // Pre-calculate the "On" sample (full amplitude carrier)
//    // I = 127, Q = 0. This creates a DC offset which the HackRF mixer turns into the carrier.
//    byte[] onSample = { 127, 0 };
//    // Pre-calculate the "Off" sample (silence)
//    byte[] offSample = { 0, 0 };

//    for (int r = 0; r < repeatCount; r++)
//    {
//        foreach (int bit in code)
//        {
//            // Choose the sample based on whether the bit is 1 or 0
//            byte[] sampleToUse = (bit == 1) ? onSample : offSample;

//            // Add the chosen sample for the duration of the pulse/gap
//            for (int i = 0; i < pulseLengthSamples; i++)
//            {
//                pulseBuffer.AddRange(sampleToUse);
//            }
//        }
//    }
//    return pulseBuffer.ToArray();
//}


////// --- 2. Generate AM (On-Off Keying) Signal ---
////Console.WriteLine("\n--- Generating AM Signal ---");

////// Define your door code here. 1 = pulse, 0 = gap.
////// This is just an example pattern.
////int[] doorCode = { 1, 1, 0, 1, 0, 1, 0, 1, 1, 0, 0, 0 };

////// Define the duration of each pulse/gap in samples.
////// This determines the "baud rate". You may need to experiment with this value.
////const int pulseDuration = 8000; // 8000 samples per bit

////// Repeat the code multiple times to ensure the receiver picks it up.
////const int repeats = 1000;

////Console.WriteLine($"  - Code: {string.Join("", doorCode)}");
////Console.WriteLine($"  - Pulse/Gap duration: {pulseDuration} samples");
////Console.WriteLine($"  - Repeating {repeats} times.");

////// Generate the full I/Q buffer for the signal
////byte[] iqBuffer = GenerateOOKSignal(doorCode, pulseDuration, repeats);
////Console.WriteLine($"  - Generated signal buffer with {iqBuffer.Length} bytes.");


////// --- 3. Transmit (TX) Samples ---
////Console.WriteLine("\n--- Preparing for Transmission (TX) ---");

////// Set device parameters
////device.CarrierFrequencyMHz = 434;
////device.SampleFrequencyMHz = 20;
////device.TXVGAGainDb = 50;
////device.AMPEnable = true; // Enable the amplifier

////Console.WriteLine("Starting TX...");
////// The StartTX() method returns a stream that we can write I/Q data to
////using (var txStream = device.StartTX())
////{
////    // Write the entire generated buffer to the transmit stream
////    txStream.Write(iqBuffer, 0, iqBuffer.Length);
////} // The 'using' statement automatically calls Dispose() on the stream, which stops the TX process.

////Console.WriteLine("TX finished.");


