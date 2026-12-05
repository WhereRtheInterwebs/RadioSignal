using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.ListeningPost
{
    /// <summary>How the stations of a band are demodulated.</summary>
    public enum ListeningPostModulation
    {
        /// <summary>Broadcast FM: 75 kHz deviation, stereo and RDS.</summary>
        WidebandFm,
        /// <summary>Two-way voice FM (marine, weather, amateur, railroad, MURS, FRS/GMRS): a few kHz of deviation, voice band only.</summary>
        NarrowbandFm,
        /// <summary>AM voice (aviation, CB) and AM broadcast (medium wave, shortwave).</summary>
        Am,
        /// <summary>Upper sideband voice (HF aviation, marine and military, amateur from 10 MHz up). The channel is its dial frequency.</summary>
        Usb,
        /// <summary>Lower sideband voice (CB SSB, amateur below 10 MHz). The channel is its dial frequency.</summary>
        Lsb,
    }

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

        /// <summary>
        /// The channels one by one, for a band without a regular raster (FRS/GMRS, say). When set it replaces
        /// <see cref="FirstChannelMHz"/>, <see cref="ChannelSpacingKHz"/> and <see cref="LastChannelMHz"/>.
        /// </summary>
        public IReadOnlyList<double>? ChannelsMHz { get; init; }

        /// <summary>How the stations are demodulated.</summary>
        public ListeningPostModulation Modulation { get; init; } = ListeningPostModulation.WidebandFm;

        /// <summary>Narrowband FM only: the deviation that is full volume.</summary>
        public double DeviationKHz { get; init; } = 5.0;

        /// <summary>
        /// Narrowband FM and AM: the top of the audio (3 kHz for voice, wider for AM broadcast). The channel must be
        /// wide enough to carry it: <see cref="ChannelBandwidthKHz"/> at least twice this.
        /// </summary>
        public double AudioBandwidthKHz { get; init; } = 3.0;

        /// <summary>
        /// SSB: channels below this frequency are lower sideband whatever <see cref="Modulation"/> says, as the
        /// amateur convention has it (LSB below 10 MHz, USB above). Null for one sideband throughout.
        /// </summary>
        public double? LsbBelowMHz { get; init; }

        /// <summary>
        /// For a raster finer than a signal is wide (SSB on 1 kHz steps): a channel becomes a station only while it is
        /// the strongest of the channels within <see cref="OccupiedWidthKHz"/> of it, so one signal is one station.
        /// </summary>
        public bool PeakChannelsOnly { get; init; }

        /// <summary>Width around each channel centre that the detector measures a station's power over.</summary>
        public double OccupiedWidthKHz { get; init; } = 150.0;

        /// <summary>
        /// Largest difference between the two halves of a channel that still looks like a station. Broadcast FM is
        /// symmetric about its carrier; a narrow voice channel is not held to it, since the radio's tuning error
        /// alone moves its carrier off centre.
        /// </summary>
        public double MaxAsymmetryDb { get; init; } = 10.0;

        /// <summary>The radio's baseband filter: a little wider than the outermost channels.</summary>
        public double FilterBandwidthMHz { get; init; } = 20.0;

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

        /// <summary>
        /// A copy with the tuning (and optionally the channels) changed and everything else as here: one radio's share of
        /// a band split over several (<see cref="CoveragePlanner"/>).
        /// </summary>
        public ListeningPostOptions With(double centerFrequencyMHz, double sampleRateMHz, int fftSize, double filterBandwidthMHz,
            IReadOnlyList<double>? channelsMHz = null) => new()
        {
            CenterFrequencyMHz = centerFrequencyMHz,
            SampleRateMHz = sampleRateMHz,
            FftSize = fftSize,
            FirstChannelMHz = FirstChannelMHz,
            ChannelSpacingKHz = ChannelSpacingKHz,
            LastChannelMHz = LastChannelMHz,
            ChannelsMHz = channelsMHz ?? ChannelsMHz,
            Modulation = Modulation,
            DeviationKHz = DeviationKHz,
            AudioBandwidthKHz = AudioBandwidthKHz,
            LsbBelowMHz = LsbBelowMHz,
            PeakChannelsOnly = PeakChannelsOnly,
            OccupiedWidthKHz = OccupiedWidthKHz,
            MaxAsymmetryDb = MaxAsymmetryDb,
            FilterBandwidthMHz = filterBandwidthMHz,
            ChannelBandwidthKHz = ChannelBandwidthKHz,
            DeemphasisMicroseconds = DeemphasisMicroseconds,
            AudioSampleRateHz = AudioSampleRateHz,
            StereoMinimumSnrDb = StereoMinimumSnrDb,
            StereoFullSnrDb = StereoFullSnrDb,
            DetectIntervalSeconds = DetectIntervalSeconds,
        };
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
            /// <summary>The station's channel in this engine's own bank; null when the channel arrives packed (<see cref="PackedSamples"/>).</summary>
            internal readonly FftChannelBank.Channel? Channel;
            /// <summary>Packed input: this block's samples of the station's channel, split on the probe.</summary>
            internal ComplexF[] PackedSamples = Array.Empty<ComplexF>();
            /// <summary>Demodulated here, from <see cref="Channel"/> or <see cref="PackedSamples"/>; null when the probe demodulates it.</summary>
            internal readonly StationDemodulator? Local;
            /// <summary>Demodulated on the probe, which sends its audio and measurements; null when demodulated here.</summary>
            internal readonly RemoteStationAudio? Remote;
            private readonly RdsDecoder _rds;
            private readonly double _deemphasisSeconds;
            internal float[] Left = Array.Empty<float>(), Right = Array.Empty<float>();
            internal double StereoMinimumSnrDb, StereoFullSnrDb;
            internal int AudioCount;

            internal Station(double frequencyMHz, StationDetector.Channel detected, FftChannelBank.Channel? channel, StationDemodulator local)
            {
                FrequencyMHz = frequencyMHz;
                _detected = detected;
                Channel = channel;
                Local = local;
                IsVoice = local.Voice != null;
                _rds = local.Rds;
                _deemphasisSeconds = local.Wfm?.DeemphasisSeconds ?? 0.0;
            }

            internal Station(double frequencyMHz, StationDetector.Channel detected, PackedAudio audio)
            {
                FrequencyMHz = frequencyMHz;
                _detected = detected;
                Remote = new RemoteStationAudio(audio);
                IsVoice = audio.Modulation != ListeningPostModulation.WidebandFm;
                _rds = new RdsDecoder(StationDemodulator.NoRdsRateHz);
                _deemphasisSeconds = IsVoice ? 0.0 : audio.DeemphasisSeconds;
            }

            public double FrequencyMHz { get; }

            /// <summary>A voice station (narrowband FM, AM, SSB): listed only once its squelch has opened.</summary>
            internal bool IsVoice { get; }

            /// <summary>What the station says about itself over RDS: its name, radio text, call letters and programme type.</summary>
            public RdsDecoder Rds => _rds;

            /// <summary>Signal above the band's noise floor, as of the last look for stations.</summary>
            public double SnrDb => _detected.SnrDb;

            /// <summary>
            /// True while the station is on the air. Its audio is silence otherwise (<see cref="AutoSquelch"/>). On a
            /// voice band this is the squelch: open only while a signal clean enough to hear is there, not merely
            /// while there is power in the channel (noise and interference have power too).
            /// </summary>
            public bool Active => Remote != null
                ? IsVoice ? Remote.Last?.SquelchOpen ?? false : _detected.Active
                : Local!.Active(_detected.Active);

            /// <summary>A voice channel's squelch has opened at least once: it is a station, not just power in the channel.</summary>
            internal bool HasOpened => Remote != null ? Remote.Last?.HasOpened ?? false : Local!.Voice?.HasOpened ?? false;

            /// <summary>In <see cref="Stations"/>: broadcast stations at once, voice channels once their squelch has opened.</summary>
            internal bool Listed;

            /// <summary>Silences the audio while the station is off the air. On by default.</summary>
            public bool AutoSquelch { get; set; } = true;

            /// <summary>
            /// A station the probe demodulates: whether its audio is wanted (someone is listening or recording). Off,
            /// the probe sends only its waveform (<see cref="ProbePeaks"/>) and measurements, sparing the phone the
            /// coding, and the station's audio here is silence. On by default; no effect on a station demodulated here.
            /// </summary>
            public bool AudioWanted { get; set; } = true;

            /// <summary>
            /// A station the probe demodulates: this block's waveform as the probe's demodulator made it
            /// (<see cref="WaveformPeaks"/>), whether or not its audio came too; null otherwise. Valid during <see cref="AudioReady"/>.
            /// </summary>
            public byte[]? ProbePeaks => Remote?.Peaks;

            /// <summary>The carrier's distance from the channel centre: the radio's tuning error at this frequency.</summary>
            public double CarrierOffsetHz => Remote != null
                ? Remote.Last?.CarrierOffsetHz ?? double.NaN
                : Local!.Wfm?.CarrierOffsetHz ?? Local.Voice!.CarrierOffsetHz;

            /// <summary>True while the station broadcasts in stereo and is strong enough for it to be decoded.</summary>
            public bool Stereo => Remote != null ? Remote.Last?.Stereo ?? false : Local!.Wfm?.IsStereo ?? false;

            /// <summary>
            /// Voice bands: how noisy the channel's signal is (<see cref="NarrowbandDemodulator.NoiseIndex"/>), about
            /// 1 / its signal-to-noise ratio. NaN for broadcast FM.
            /// </summary>
            public double NoiseIndex => Remote != null ? Remote.Last?.NoiseIndex ?? double.NaN : Local!.Voice?.NoiseIndex ?? double.NaN;

            /// <summary>
            /// How wide the stereo image is while <see cref="Stereo"/>: 1 for full separation, less for a station
            /// blended toward mono because it is too weak to carry full stereo without hiss.
            /// </summary>
            public double StereoWidth => Remote != null ? Remote.Last?.StereoWidth ?? 0.0 : Local!.Wfm?.StereoWidth ?? 0.0;

            /// <summary>Broadcast FM: the noise measured in the multiplex (<see cref="WfmDemodulator.NoiseDensity"/>). NaN for voice bands.</summary>
            public double NoiseDensity => Remote != null ? Remote.Last?.NoiseDensity ?? double.NaN : Local!.Wfm?.NoiseDensity ?? double.NaN;

            /// <summary>Broadcast FM: the de-emphasis applied to the audio, in seconds. 0 for voice bands.</summary>
            public double DeemphasisSeconds => _deemphasisSeconds;

            /// <summary>The stereo blend for a signal this far above the noise floor: 0 at the minimum, 1 from full up.</summary>
            internal static double BlendFor(double snrDb, double minimumDb, double fullDb) =>
                fullDb <= minimumDb ? 1.0 : Math.Clamp((snrDb - minimumDb) / (fullDb - minimumDb), 0.0, 1.0);

            /// <summary>What the demodulator needs from the band's search and the listener this block.</summary>
            internal StationControl Control => new(AutoSquelch, Listed, SnrDb >= StereoMinimumSnrDb,
                BlendFor(SnrDb, StereoMinimumSnrDb, StereoFullSnrDb), _detected.Active, WantAudio: AudioWanted, Peaks: true);

            internal void Demodulate()
            {
                if (Remote != null)
                {
                    AudioCount = Remote.Read(ref Left, ref Right);
                    return;
                }
                var local = Local!;
                local.Demodulate(Channel != null ? Channel.Output : PackedSamples, Control);
                Left = local.Left;
                Right = local.Right;
                AudioCount = local.AudioCount;
            }
        }

        /// <summary>
        /// Receives one station's audio for the block just processed (±1.0 at full deviation). Left and right are the
        /// same for a mono station. Valid only during the call.
        /// </summary>
        public delegate void AudioHandler(Station station, ReadOnlySpan<float> left, ReadOnlySpan<float> right);

        private readonly ListeningPostOptions _options;
        private readonly FftChannelBank _bank;
        private readonly BandPowerAccumulator _blockPower;
        private readonly StationDetector _detector;
        private readonly double[] _rasterMHz;
        private readonly Station?[] _stationOfChannel;
        private readonly float[] _detectPower;
        private int _detectPowerCount;
        private volatile PackedChannelRequest[] _packedChannels = Array.Empty<PackedChannelRequest>();
        private long _samplesSinceDetect;
        private ComplexF[] _samples = Array.Empty<ComplexF>();
        private volatile Station[] _stations = Array.Empty<Station>();
        private readonly List<Station> _candidates = new(); // voice channels found by power, not yet heard
        private volatile float[] _spectrumDb = Array.Empty<float>();
        private long _droppedTransfers;
        private double _load;

        public ListeningPostEngine(ListeningPostOptions? options = null)
        {
            _options = options ?? new ListeningPostOptions();
            double rateHz = _options.SampleRateMHz * 1e6;
            // The band split spread over the cores, in pieces of many blocks each (the output is the same as on one
            // core); the stations already demodulate in parallel
            _bank = new FftChannelBank(rateHz, _options.FftSize) { Parallelism = Environment.ProcessorCount };

            // The raster channels whose passband fits in the captured span. With the radio on 98.0 MHz at 20 MSPS the
            // outermost two (88.1 and 107.9) end exactly at the span's edges.
            double reachHz = rateHz / 2 - _options.ChannelBandwidthKHz * 1e3 / 2 + 1.0;
            var raster = new List<double>();
            var offsets = new List<double>();
            foreach (double mhz in ChannelList(_options))
            {
                // An SSB channel is looked for, and split out, on its sideband rather than its dial frequency
                double offsetHz = (mhz - _options.CenterFrequencyMHz) * 1e6 + SidebandShiftHz(ModulationAt(_options, mhz));
                if (Math.Abs(offsetHz) > reachHz)
                    continue;
                raster.Add(mhz);
                offsets.Add(offsetHz);
            }
            _rasterMHz = raster.ToArray();
            _detector = new StationDetector(rateHz, _options.FftSize, offsets, _options.OccupiedWidthKHz * 1e3)
            {
                MaxAsymmetryDb = _options.MaxAsymmetryDb,
                PeakOnlyWithinHz = _options.PeakChannelsOnly ? _options.OccupiedWidthKHz * 1e3 : 0,
            };
            if (_options.PeakChannelsOnly && IsSideband(_options.Modulation))
            {
                // Unchannelised SSB: a signal is placed by the edge of its voice, 300 Hz from its dial frequency
                var sides = _rasterMHz.Select(mhz => ModulationAt(_options, mhz) == ListeningPostModulation.Usb ? 1 : -1).ToArray();
                var edges = _rasterMHz.Select((mhz, i) => (mhz - _options.CenterFrequencyMHz) * 1e6 + sides[i] * SidebandEdgeHz).ToArray();
                _detector.PlaceBySidebandEdge(edges, sides);
            }
            _stationOfChannel = new Station?[_rasterMHz.Length];

            _blockPower = new BandPowerAccumulator(_bank);
            _detectPower = new float[_options.FftSize];
        }

        public ListeningPostOptions Options => _options;

        /// <summary>
        /// Packed input (<see cref="ProcessPacked"/>): the band is split elsewhere (on a probe), which sends the power
        /// spectrum and only the channels in <see cref="PackedChannels"/>. Set before the first block.
        /// </summary>
        public bool PackedInput { get; init; }

        /// <summary>
        /// Packed input: ask the probe to demodulate each station and send its audio (Opus) rather than its channel's
        /// samples, for about a hundredth of the link. Only when the stream can (<see cref="IPackedRxStream.SupportsAudio"/>)
        /// and the audio rate is one Opus codes; otherwise the stations come as samples, as before. Set before the first block.
        /// </summary>
        public bool PackedAudio { get; init; }

        /// <summary>True when the stations of this packed band are demodulated on the probe.</summary>
        public bool DemodulatesOnProbe => PackedInput && PackedAudio && ListeningPost.PackedAudio.IsOpusRate(_options.AudioSampleRateHz);

        private PackedAudioControl[] _sentControls = Array.Empty<PackedAudioControl>();

        /// <summary>
        /// Packed input: the channels this engine needs from the band now (every station found, and every voice
        /// channel being listened for), by raster index. A new array whenever it changes.
        /// </summary>
        public IReadOnlyList<PackedChannelRequest> PackedChannels => _packedChannels;

        /// <summary>Every channel the options name, in ascending order, whether or not it fits in the captured span.</summary>
        public static IReadOnlyList<double> ChannelList(ListeningPostOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.ChannelsMHz != null)
            {
                var named = new List<double>(options.ChannelsMHz);
                named.Sort();
                return named;
            }
            var raster = new List<double>();
            int steps = (int)Math.Round((options.LastChannelMHz - options.FirstChannelMHz) * 1e3 / options.ChannelSpacingKHz);
            for (int i = 0; i <= steps; i++)
                raster.Add(Math.Round(options.FirstChannelMHz + i * options.ChannelSpacingKHz / 1e3, 6));
            return raster;
        }

        /// <summary>How the channel on <paramref name="mhz"/> is demodulated: the band's modulation, or LSB below <see cref="ListeningPostOptions.LsbBelowMHz"/>.</summary>
        public static ListeningPostModulation ModulationAt(ListeningPostOptions options, double mhz)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.Modulation is ListeningPostModulation.Usb or ListeningPostModulation.Lsb && options.LsbBelowMHz is double below)
                return mhz < below ? ListeningPostModulation.Lsb : ListeningPostModulation.Usb;
            return options.Modulation;
        }

        /// <summary>How far from its dial frequency an SSB transmitter's voice begins: its filter passes nothing nearer.</summary>
        public const double SidebandEdgeHz = 300;

        /// <summary>True for the single-sideband modes.</summary>
        public static bool IsSideband(ListeningPostModulation modulation) => modulation is ListeningPostModulation.Usb or ListeningPostModulation.Lsb;

        /// <summary>Where a channel's signal is centred, from its dial frequency: the voice sideband for SSB, else the dial itself.</summary>
        public static double SidebandShiftHz(ListeningPostModulation modulation) => modulation switch
        {
            ListeningPostModulation.Usb => NarrowbandDemodulator.SidebandCentreHz,
            ListeningPostModulation.Lsb => -NarrowbandDemodulator.SidebandCentreHz,
            _ => 0.0,
        };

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
            if (PackedInput)
                throw new InvalidOperationException("This engine takes packed input: use ProcessPacked.");
            ComplexF.ConvertFromHackRfBytes(iq, _samples.AsSpan(0, n), removeDc: true);
            _bank.Process(_samples.AsSpan(0, n));
            FinishBlock(n);
        }

        /// <summary>
        /// Processes the next block of a band packed on a probe: its power spectrum (when the block carries one) and
        /// the samples of the channels in <see cref="PackedChannels"/>, split exactly as this engine's own bank would.
        /// A station whose channel the block lacks (asked for too recently) hears nothing this block.
        /// </summary>
        public void ProcessPacked(PackedBlock block)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (!PackedInput)
                throw new InvalidOperationException("This engine splits the band itself: use ProcessBlock.");
            if (block.PowerDb is { } power && block.PowerBlocks > 0 && power.Length == _options.FftSize)
                _blockPower.AddAverageDb(power, block.PowerBlocks);

            foreach (var station in _stationOfChannel)
            {
                if (station != null)
                {
                    station.PackedSamples = Array.Empty<ComplexF>();
                    station.Remote?.Skip();
                }
            }
            foreach (var (id, samples) in block.Channels)
            {
                if ((uint)id < (uint)_stationOfChannel.Length && _stationOfChannel[id] is { Local: not null } station)
                    station.PackedSamples = samples;
            }
            foreach (var report in block.Audio)
            {
                if ((uint)report.Id < (uint)_stationOfChannel.Length && _stationOfChannel[report.Id] is { Remote: { } remote } station)
                    remote.Accept(report, station.Rds);
            }
            FinishBlock(block.InputSamples);
        }

        /// <summary>
        /// Packed input: reads <paramref name="stream"/> block by block and processes it until
        /// <paramref name="cancellationToken"/> is cancelled or the stream ends (which throws, as
        /// <see cref="IPackedRxStream.ReadBlock"/> does), telling the stream which channels to pack whenever a station
        /// is found. Blocks the calling thread: give it one of its own.
        /// </summary>
        public void RunPacked(IPackedRxStream stream, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!PackedInput)
                throw new InvalidOperationException("This engine splits the band itself: use Run.");
            PackedChannelRequest[]? sent = null;
            long drops = stream.DroppedTransfers;
            while (!cancellationToken.IsCancellationRequested)
            {
                var wanted = _packedChannels;
                if (!ReferenceEquals(wanted, sent))
                {
                    stream.SetChannels(wanted);
                    sent = wanted;
                }
                if (DemodulatesOnProbe && ChangedControls() is { } controls)
                    stream.SetAudioControls(controls);

                PackedBlock block;
                try
                {
                    block = stream.ReadBlock();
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
                ProcessPacked(block);
                double airSeconds = block.InputSamples / (_options.SampleRateMHz * 1e6);
                if (airSeconds > 0)
                {
                    double load = Stopwatch.GetElapsedTime(started).TotalSeconds / airSeconds;
                    Volatile.Write(ref _load, _load == 0 ? load : _load + (load - _load) * 0.1);
                }
            }
        }

        /// <summary>
        /// The probe-demodulated stations' settings, when any differs from what was last sent (the stereo blend to
        /// 1/100); null when the probe already has them.
        /// </summary>
        internal PackedAudioControl[]? ChangedControls()
        {
            var controls = new List<PackedAudioControl>();
            for (int id = 0; id < _stationOfChannel.Length; id++)
            {
                if (_stationOfChannel[id] is { Remote: not null } station)
                {
                    var control = station.Control;
                    controls.Add(new PackedAudioControl(id, control with { StereoBlend = Math.Round(control.StereoBlend, 2) }));
                }
            }
            if (controls.SequenceEqual(_sentControls))
                return null;
            _sentControls = controls.ToArray();
            return _sentControls;
        }

        /// <summary>After the band's block is split (here or on a probe): the spectrum, the search for stations, and the demodulating.</summary>
        private void FinishBlock(int n)
        {
            if (_blockPower.Count > 0)
            {
                var db = new float[_options.FftSize];
                var power = _blockPower.Power;
                float scale = 1f / _blockPower.Count;
                for (int i = 0; i < db.Length; i++)
                {
                    db[i] = 10f * MathF.Log10(power[i] * scale + 1e-12f);
                    _detectPower[i] += power[i];
                }
                _detectPowerCount += _blockPower.Count;
                _blockPower.Clear();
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

            // Stations share nothing, so they demodulate in parallel (voice channels not yet heard too); the handlers
            // then run here, in order
            var stations = _stations;
            var candidates = _candidates;
            if (stations.Length + candidates.Count > 0)
            {
                Parallel.For(0, stations.Length + candidates.Count,
                    i => (i < stations.Length ? stations[i] : candidates[i - stations.Length]).Demodulate());
                if (candidates.Count > 0 && candidates.Exists(c => c.HasOpened))
                {
                    var heard = candidates.FindAll(c => c.HasOpened);
                    candidates.RemoveAll(c => c.HasOpened);
                    foreach (var station in heard)
                        List(station);
                    stations = _stations;
                }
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
            double bandwidthHz = _options.ChannelBandwidthKHz * 1e3;
            FftChannelBank.Channel? channel = null;
            double channelRateHz;
            var modulation = ModulationAt(_options, _rasterMHz[rasterIndex]);
            PackedAudio? audio = DemodulatesOnProbe ? ListeningPost.PackedAudio.For(_options, modulation) : null;
            if (PackedInput)
            {
                // Split on the probe, with the bins this engine's own bank would have picked (and demodulated there too,
                // when it can)
                int bins = FftChannelBank.DefaultBins(_bank.InputSampleRateHz, _bank.FftSize, _bank.Overlap, bandwidthHz);
                channelRateHz = bins * _bank.BinHz;
                var requests = new List<PackedChannelRequest>(_packedChannels)
                {
                    new PackedChannelRequest(rasterIndex, detected.OffsetHz, bandwidthHz, bins, audio),
                };
                _packedChannels = requests.ToArray();
            }
            else
            {
                channel = _bank.AddChannel(detected.OffsetHz, bandwidthHz);
                channelRateHz = channel.OutputSampleRateHz;
            }
            var station = audio != null
                ? new Station(_rasterMHz[rasterIndex], detected, audio)
                : new Station(_rasterMHz[rasterIndex], detected, channel, StationDemodulator.Create(modulation, channelRateHz,
                    _options.AudioSampleRateHz, _options.DeviationKHz * 1e3, _options.AudioBandwidthKHz * 1e3, _options.DeemphasisMicroseconds * 1e-6));
            station.StereoMinimumSnrDb = _options.StereoMinimumSnrDb;
            station.StereoFullSnrDb = _options.StereoFullSnrDb;
            _stationOfChannel[rasterIndex] = station;

            // A voice channel with power in it may be only noise or interference: it is listened to, but listed only
            // once its squelch opens on a signal clean enough to hear
            if (station.IsVoice)
                _candidates.Add(station);
            else
                List(station);
        }

        private void List(Station station)
        {
            station.Listed = true;
            var ordered = new List<Station>(_stations.Length + 1);
            foreach (var existing in _stationOfChannel)
            {
                if (existing is { Listed: true })
                    ordered.Add(existing);
            }
            _stations = ordered.ToArray();
            StationFound?.Invoke(station);
        }
    }
}
