using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.ListeningPost
{
    /// <summary>What a <see cref="ListeningPostEngine"/> listens to. The defaults are the US FM broadcast band.</summary>
    public sealed class ListeningPostOptions
    {
        /// <summary>Where the radio is tuned: the middle of the band.</summary>
        public double CenterFrequencyMHz { get; init; } = 98.0;

        public double SampleRateMHz { get; init; } = 20.0;

        /// <summary>Block length of the channel bank and bins of the spectrum.</summary>
        public int FftSize { get; init; } = 4096;

        /// <summary>The channel raster: first centre, spacing and last centre (88.1 to 107.9 MHz in 200 kHz steps in the US).</summary>
        public double FirstChannelMHz { get; init; } = 88.1;
        public double ChannelSpacingKHz { get; init; } = 200.0;
        public double LastChannelMHz { get; init; } = 107.9;

        /// <summary>Flat passband of each station's channel filter.</summary>
        public double ChannelBandwidthKHz { get; init; } = 200.0;

        /// <summary>75 µs in the Americas and South Korea, 50 µs elsewhere.</summary>
        public double DeemphasisMicroseconds { get; init; } = 75.0;

        public int AudioSampleRateHz { get; init; } = 48_000;

        /// <summary>
        /// A station weaker than this (above the band's noise floor) is played in mono even when it broadcasts in
        /// stereo, as receivers do: stereo on a weak signal is mostly hiss.
        /// </summary>
        public double StereoMinimumSnrDb { get; init; } = 13.0;

        /// <summary>
        /// A station at least this strong gets full stereo separation. Between <see cref="StereoMinimumSnrDb"/> and
        /// this the stereo image is blended toward mono in proportion (in dB), trading width for less hiss, as
        /// receivers do. Set it to <see cref="StereoMinimumSnrDb"/> or lower to switch straight between the two.
        /// </summary>
        public double StereoFullSnrDb { get; init; } = 30.0;

        /// <summary>Air time between looks for stations.</summary>
        public double DetectIntervalSeconds { get; init; } = 0.25;
    }

    /// <summary>
    /// The Listening Post receiver: takes the radio's raw wideband stream and, with no tuning by anyone, finds every
    /// station in the band and demodulates all of them at once. One <see cref="FftChannelBank"/> transform per block
    /// feeds the band spectrum, the <see cref="StationDetector"/> and a channel per station; each station has its own
    /// <see cref="WfmDemodulator"/>.
    /// <para>
    /// One thread calls <see cref="ProcessBlock"/> (or <see cref="Run"/>, which reads a radio stream and does). The
    /// events are raised on that thread. <see cref="Stations"/>, <see cref="SpectrumDb"/> and the station properties
    /// can be read from any thread; a station's audio only inside <see cref="AudioReady"/>.
    /// </para>
    /// </summary>
    public sealed class ListeningPostEngine
    {
        /// <summary>One station found in the band.</summary>
        public sealed class Station
        {
            private readonly StationDetector.Channel _detected;
            internal readonly FftChannelBank.Channel Channel;
            internal readonly WfmDemodulator Demodulator;
            internal float[] Left = Array.Empty<float>(), Right = Array.Empty<float>();
            internal double StereoMinimumSnrDb, StereoFullSnrDb;
            internal int AudioCount;

            internal Station(double frequencyMHz, StationDetector.Channel detected, FftChannelBank.Channel channel, WfmDemodulator demodulator)
            {
                FrequencyMHz = frequencyMHz;
                _detected = detected;
                Channel = channel;
                Demodulator = demodulator;
                Rds = new RdsDecoder(demodulator.ChannelSampleRateHz);
            }

            public double FrequencyMHz { get; }

            /// <summary>What the station says about itself over RDS: its name, radio text, call letters and programme type.</summary>
            public RdsDecoder Rds { get; }

            /// <summary>Signal above the band's noise floor, as of the last look for stations.</summary>
            public double SnrDb => _detected.SnrDb;

            /// <summary>True while the station is on the air. Its audio is silence otherwise (<see cref="AutoSquelch"/>).</summary>
            public bool Active => _detected.Active;

            /// <summary>Silences the audio while the station is off the air. On by default.</summary>
            public bool AutoSquelch { get; set; } = true;

            /// <summary>The carrier's distance from the channel centre: the radio's tuning error at this frequency.</summary>
            public double CarrierOffsetHz => Demodulator.CarrierOffsetHz;

            /// <summary>True while the station broadcasts in stereo and is strong enough for it to be decoded.</summary>
            public bool Stereo => Demodulator.IsStereo;

            /// <summary>
            /// How wide the stereo image is while <see cref="Stereo"/>: 1 for full separation, less for a station
            /// blended toward mono because it is too weak to carry full stereo without hiss.
            /// </summary>
            public double StereoWidth => Demodulator.StereoWidth;

            /// <summary>The stereo blend for a signal this far above the noise floor: 0 at the minimum, 1 from full up.</summary>
            internal static double BlendFor(double snrDb, double minimumDb, double fullDb) =>
                fullDb <= minimumDb ? 1.0 : Math.Clamp((snrDb - minimumDb) / (fullDb - minimumDb), 0.0, 1.0);

            internal void Demodulate()
            {
                var samples = Channel.Output;
                int capacity = Demodulator.MaxAudioCount(samples.Length);
                // Stereo only for a station strong enough to carry it: the difference signal is the noisy part of FM.
                // Between the minimum and full strength, the difference is turned down to keep its hiss in check.
                Demodulator.StereoEnabled = SnrDb >= StereoMinimumSnrDb;
                Demodulator.StereoBlend = BlendFor(SnrDb, StereoMinimumSnrDb, StereoFullSnrDb);
                if (Left.Length < capacity)
                {
                    Left = new float[capacity];
                    Right = new float[capacity];
                }
                AudioCount = Demodulator.Process(samples, Left, Right);
                if (Active)
                    Rds.Process(Demodulator.Multiplex);
                if (AutoSquelch && !Active)
                {
                    Array.Clear(Left, 0, AudioCount);
                    Array.Clear(Right, 0, AudioCount);
                }
            }
        }

        /// <summary>
        /// Receives one station's audio for the block just processed (±1.0 at full deviation). Left and right are the
        /// same for a mono station. Valid only during the call.
        /// </summary>
        public delegate void AudioHandler(Station station, ReadOnlySpan<float> left, ReadOnlySpan<float> right);

        /// <summary>One block of the channel bank in this many goes into the spectrum (about 300 a second at 20 MSPS).</summary>
        private const int SpectrumBlockStride = 32;
        private uint _spectrumRandom = 0x9E3779B9;

        private readonly ListeningPostOptions _options;
        private readonly FftChannelBank _bank;
        private readonly StationDetector _detector;
        private readonly double[] _rasterMHz;
        private readonly Station?[] _stationOfChannel;
        private readonly float[] _blockPower, _detectPower;
        private int _blockPowerCount, _detectPowerCount;
        private long _samplesSinceDetect;
        private ComplexF[] _samples = Array.Empty<ComplexF>();
        private volatile Station[] _stations = Array.Empty<Station>();
        private volatile float[] _spectrumDb = Array.Empty<float>();
        private long _droppedTransfers;
        private double _load;

        public ListeningPostEngine(ListeningPostOptions? options = null)
        {
            _options = options ?? new ListeningPostOptions();
            double rateHz = _options.SampleRateMHz * 1e6;
            _bank = new FftChannelBank(rateHz, _options.FftSize);

            // The raster channels whose passband fits in the captured span. With the radio on 98.0 MHz at 20 MSPS the
            // outermost two (88.1 and 107.9) end exactly at the span's edges.
            double reachHz = rateHz / 2 - _options.ChannelBandwidthKHz * 1e3 / 2 + 1.0;
            var raster = new List<double>();
            var offsets = new List<double>();
            int steps = (int)Math.Round((_options.LastChannelMHz - _options.FirstChannelMHz) * 1e3 / _options.ChannelSpacingKHz);
            for (int i = 0; i <= steps; i++)
            {
                double mhz = Math.Round(_options.FirstChannelMHz + i * _options.ChannelSpacingKHz / 1e3, 6);
                double offsetHz = (mhz - _options.CenterFrequencyMHz) * 1e6;
                if (Math.Abs(offsetHz) > reachHz)
                    continue;
                raster.Add(mhz);
                offsets.Add(offsetHz);
            }
            _rasterMHz = raster.ToArray();
            _detector = new StationDetector(rateHz, _options.FftSize, offsets);
            _stationOfChannel = new Station?[_rasterMHz.Length];

            _blockPower = new float[_options.FftSize];
            _detectPower = new float[_options.FftSize];
            _bank.SpectrumReady = (spectrum, block) =>
            {
                // Blocks are picked at random, not every 32nd: a fixed stride strobes against steady modulation (a
                // test tone), catching the carrier at the same point of its swing every time, so the station looks
                // one-sided to the detector.
                uint x = _spectrumRandom;
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                _spectrumRandom = x;
                if (x % SpectrumBlockStride != 0)
                    return;
                _bank.AccumulatePower(spectrum, _blockPower);
                _blockPowerCount++;
            };
        }

        public ListeningPostOptions Options => _options;

        /// <summary>The detector, for its thresholds and its view of every raster channel.</summary>
        public StationDetector Detector => _detector;

        /// <summary>The stations found so far, in frequency order. A new array whenever one is added.</summary>
        public IReadOnlyList<Station> Stations => _stations;

        /// <summary>
        /// The band's power spectrum over the last block, in dB (0 dB is an amplitude of one 8-bit step):
        /// <see cref="ListeningPostOptions.FftSize"/> bins from centre − rate/2 to centre + rate/2. A new array per block.
        /// </summary>
        public float[] SpectrumDb => _spectrumDb;

        /// <summary>USB transfers the radio dropped because <see cref="Run"/> fell behind (a running total).</summary>
        public long DroppedTransfers => Interlocked.Read(ref _droppedTransfers);

        /// <summary>Processing time as a fraction of air time (smoothed): above 1.0 the engine cannot keep up.</summary>
        public double Load => Volatile.Read(ref _load);

        /// <summary>Raised when a station is found, after it is added to <see cref="Stations"/>.</summary>
        public event Action<Station>? StationFound;

        /// <summary>Raised once per block, after <see cref="SpectrumDb"/> is replaced.</summary>
        public event Action? SpectrumUpdated;

        /// <summary>Raised once per block for every station, in frequency order.</summary>
        public event AudioHandler? AudioReady;

        /// <summary>Raised at the end of every block, after the spectrum and every station's audio.</summary>
        public event Action? BlockProcessed;

        /// <summary>
        /// Reads <paramref name="stream"/> in blocks of <paramref name="blockSamples"/> and processes them until
        /// <paramref name="cancellationToken"/> is cancelled or the stream ends (which throws, as
        /// <see cref="IRadioRxStream.Read"/> does). Blocks the calling thread: give it one of its own.
        /// </summary>
        public void Run(IRadioRxStream stream, CancellationToken cancellationToken, int blockSamples = 1_000_000)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var buffer = new byte[blockSamples * 2];
            long drops = stream.DroppedTransfers;
            double airSeconds = blockSamples / (_options.SampleRateMHz * 1e6);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    stream.Read(buffer);
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                if (cancellationToken.IsCancellationRequested)
                    break;

                long now = stream.DroppedTransfers;
                Interlocked.Add(ref _droppedTransfers, now - drops);
                drops = now;

                long started = Stopwatch.GetTimestamp();
                ProcessBlock(buffer);
                double load = Stopwatch.GetElapsedTime(started).TotalSeconds / airSeconds;
                Volatile.Write(ref _load, _load == 0 ? load : _load + (load - _load) * 0.1);
            }
        }

        /// <summary>Processes the next block of the radio's interleaved signed 8-bit I/Q.</summary>
        public void ProcessBlock(ReadOnlySpan<byte> iq)
        {
            int n = iq.Length / 2;
            if (n == 0)
                return;
            if (_samples.Length < n)
                _samples = new ComplexF[n];
            ComplexF.ConvertFromHackRfBytes(iq, _samples.AsSpan(0, n), removeDc: true);
            _bank.Process(_samples.AsSpan(0, n));

            if (_blockPowerCount > 0)
            {
                var db = new float[_blockPower.Length];
                float scale = 1f / _blockPowerCount;
                for (int i = 0; i < db.Length; i++)
                {
                    db[i] = 10f * MathF.Log10(_blockPower[i] * scale + 1e-12f);
                    _detectPower[i] += _blockPower[i];
                }
                _detectPowerCount += _blockPowerCount;
                Array.Clear(_blockPower);
                _blockPowerCount = 0;
                _spectrumDb = db;
                SpectrumUpdated?.Invoke();
            }

            _samplesSinceDetect += n;
            if (_detectPowerCount > 0 && _samplesSinceDetect >= _options.DetectIntervalSeconds * _options.SampleRateMHz * 1e6)
            {
                float scale = 1f / _detectPowerCount;
                for (int i = 0; i < _detectPower.Length; i++)
                    _detectPower[i] *= scale;
                var found = _detector.Update(_detectPower);
                Array.Clear(_detectPower);
                _detectPowerCount = 0;
                _samplesSinceDetect = 0;
                foreach (int index in found)
                    AddStation(index);
            }

            // Stations share nothing, so they demodulate in parallel; the handlers then run here, in order
            var stations = _stations;
            if (stations.Length > 0)
            {
                Parallel.For(0, stations.Length, i => stations[i].Demodulate());
                var handler = AudioReady;
                if (handler != null)
                {
                    foreach (var station in stations)
                        handler(station, station.Left.AsSpan(0, station.AudioCount), station.Right.AsSpan(0, station.AudioCount));
                }
            }
            BlockProcessed?.Invoke();
        }

        private void AddStation(int rasterIndex)
        {
            var detected = _detector.Channels[rasterIndex];
            var channel = _bank.AddChannel(detected.OffsetHz, _options.ChannelBandwidthKHz * 1e3);
            var demodulator = new WfmDemodulator(channel.OutputSampleRateHz, _options.AudioSampleRateHz,
                deemphasisSeconds: _options.DeemphasisMicroseconds * 1e-6);
            var station = new Station(_rasterMHz[rasterIndex], detected, channel, demodulator) { StereoMinimumSnrDb = _options.StereoMinimumSnrDb, StereoFullSnrDb = _options.StereoFullSnrDb };
            _stationOfChannel[rasterIndex] = station;

            var ordered = new List<Station>(_stations.Length + 1);
            foreach (var existing in _stationOfChannel)
            {
                if (existing != null)
                    ordered.Add(existing);
            }
            _stations = ordered.ToArray();
            StationFound?.Invoke(station);
        }
    }
}
