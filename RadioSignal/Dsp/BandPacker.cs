using System;
using System.Collections.Generic;

namespace RadioSignal.Dsp
{
    /// <summary>
    /// One channel a <see cref="BandPacker"/> cuts out of the band: <paramref name="OffsetHz"/> from the band's centre,
    /// a flat passband of <paramref name="BandwidthHz"/>, and <paramref name="Bins"/> FFT bins (a power of two), which
    /// set its output rate to <paramref name="Bins"/> × the bank's bin spacing. <paramref name="Id"/> names it on both
    /// ends of the link. With <paramref name="Audio"/> the probe demodulates the channel itself and sends its audio
    /// (<see cref="RadioSignal.ListeningPost.PackedAudioEncoder"/>) instead of its samples.
    /// </summary>
    public sealed record PackedChannelRequest(int Id, double OffsetHz, double BandwidthHz, int Bins,
        RadioSignal.ListeningPost.PackedAudio? Audio = null);

    /// <summary>One block of a <see cref="BandPacker"/>, copied out: the channels asked for, their samples, and the spectrum if it rides along.</summary>
    public sealed class PackedSnapshot
    {
        private PackedChannelRequest[] _requests = Array.Empty<PackedChannelRequest>();
        private ComplexF[][] _samples = Array.Empty<ComplexF[]>();
        private int[] _counts = Array.Empty<int>();
        private float[]? _power;

        public double InputSampleRateHz { get; internal set; }

        public int FftSize { get; internal set; }

        public int ChannelCount { get; private set; }

        public PackedChannelRequest RequestAt(int index) => _requests[index];

        public ReadOnlySpan<ComplexF> OutputAt(int index) => _samples[index].AsSpan(0, _counts[index]);

        /// <summary>The average power per block in dB, bins from −rate/2 to +rate/2; null when this block carries none.</summary>
        public float[]? PowerDb { get; internal set; }

        public int PowerBlocks { get; internal set; }

        internal void SetChannels(int count)
        {
            if (_requests.Length < count)
            {
                Array.Resize(ref _requests, count);
                Array.Resize(ref _samples, count);
                Array.Resize(ref _counts, count);
            }
            ChannelCount = count;
        }

        internal void Copy(int index, PackedChannelRequest request, ReadOnlySpan<ComplexF> samples)
        {
            _requests[index] = request;
            if (_samples[index] == null || _samples[index].Length < samples.Length)
                _samples[index] = new ComplexF[samples.Length];
            samples.CopyTo(_samples[index]);
            _counts[index] = samples.Length;
        }

        internal float[] PowerBuffer(int size) => _power is { } power && power.Length == size ? power : _power = new float[size];
    }

    /// <summary>
    /// The band's power spectrum as the Listening Post displays and searches it: one block of an
    /// <see cref="FftChannelBank"/> in about <see cref="BlockStride"/>, picked at random, summed into
    /// <see cref="Power"/> (Hann-windowed, bins from −rate/2 to +rate/2). The same on a probe as on the desktop, so a
    /// band packed on the phone is searched exactly as if the desktop had the whole band.
    /// </summary>
    public sealed class BandPowerAccumulator
    {
        /// <summary>One block of the channel bank in this many goes into the spectrum (about 300 a second at 20 MSPS).</summary>
        public const int BlockStride = 32;

        private readonly FftChannelBank _bank;
        private readonly float[] _power;
        private readonly object _gate = new();

        /// <summary>Starts taking <paramref name="bank"/>'s block spectra (it becomes the bank's <see cref="FftChannelBank.SpectrumReady"/>).</summary>
        public BandPowerAccumulator(FftChannelBank bank)
        {
            _bank = bank;
            _power = new float[bank.FftSize];
            bank.SpectrumReady = OnSpectrum;
        }

        /// <summary>The summed power of <see cref="Count"/> blocks, bins from −rate/2 to +rate/2.</summary>
        public float[] Power => _power;

        /// <summary>Blocks summed into <see cref="Power"/> since the last <see cref="Clear"/>.</summary>
        public int Count { get; private set; }

        public void Clear()
        {
            Array.Clear(_power);
            Count = 0;
        }

        /// <summary>Adds power summed elsewhere (a probe's): <paramref name="averageDb"/> per block, over <paramref name="blocks"/> blocks.</summary>
        public void AddAverageDb(ReadOnlySpan<float> averageDb, int blocks)
        {
            if (averageDb.Length != _power.Length)
                throw new ArgumentException($"Expected {_power.Length} bins, got {averageDb.Length}.", nameof(averageDb));
            if (blocks <= 0)
                return;
            for (int i = 0; i < _power.Length; i++)
                _power[i] += MathF.Pow(10f, averageDb[i] / 10f) * blocks;
            Count += blocks;
        }

        // Which blocks go into the spectrum: one random draw per block, in block order, remembered for the last
        // PickWindow blocks so blocks transformed out of order on several threads get the same answer as in order
        private const int PickWindow = 1 << 16;
        private readonly bool[] _picks = new bool[PickWindow];
        private uint _random = 0x9E3779B9;
        private long _drawn;

        /// <summary>
        /// True for the blocks that go into the spectrum: about one in <see cref="BlockStride"/>, picked at random. Not
        /// every 32nd: a fixed stride strobes against steady modulation (a test tone), catching the carrier at the same
        /// point of its swing every time, so the station looks one-sided to the detector. The draws follow the block
        /// numbers, so the same blocks are picked whatever thread transforms them, and a band split on a probe is
        /// searched exactly as the same band split here.
        /// </summary>
        private bool Picks(long block)
        {
            lock (_picks)
            {
                while (_drawn <= block)
                {
                    uint x = _random;
                    x ^= x << 13;
                    x ^= x >> 17;
                    x ^= x << 5;
                    _random = x;
                    _picks[(int)(_drawn % PickWindow)] = x % BlockStride == 0;
                    _drawn++;
                }
                // A block from before the window (the bank was reset): not picked
                return block > _drawn - PickWindow && _picks[(int)(block % PickWindow)];
            }
        }

        private void OnSpectrum(ReadOnlySpan<ComplexF> spectrum, long block)
        {
            if (!Picks(block))
                return;
            // The bank may transform blocks on several threads at once (FftChannelBank.Parallelism)
            lock (_gate)
            {
                _bank.AccumulatePower(spectrum, _power);
                Count++;
            }
        }
    }

    /// <summary>
    /// Packs a wide band down to the channels that are wanted: one <see cref="FftChannelBank"/> splits the band, and
    /// only the channels asked for (<see cref="SetChannels"/>) come out, each at its own low rate, plus the band's
    /// power spectrum (<see cref="Power"/>). A probe runs this on the phone so that only the stations worth hearing
    /// cross the network; the receiving end demodulates each channel as if it had split the whole band itself.
    /// <para>
    /// Not thread-safe: one thread calls <see cref="SetChannels"/> and <see cref="Process"/>.
    /// </para>
    /// </summary>
    public sealed class BandPacker
    {
        /// <summary>The most channels one packer carries (a guard against a hostile or broken request).</summary>
        public const int MaxChannels = 512;

        private readonly FftChannelBank _bank;
        private readonly List<(PackedChannelRequest Request, FftChannelBank.Channel Channel)> _channels = new();

        public BandPacker(double inputSampleRateHz, int fftSize)
        {
            _bank = new FftChannelBank(inputSampleRateHz, fftSize);
            Power = new BandPowerAccumulator(_bank);
        }

        /// <summary>
        /// How many pieces each block is split into on the thread pool (<see cref="FftChannelBank.Parallelism"/>).
        /// Setting it fixes it, and stops <see cref="PickParallelism"/> choosing.
        /// </summary>
        public int Parallelism
        {
            get => _bank.Parallelism;
            set
            {
                _maxPieces = 0;
                _bank.Parallelism = value;
            }
        }

        // PickParallelism: the pieces to try against one core (0 = fixed), the calls timed so far in this round of
        // tuning (-1 = settled), calls since the last round, and the best time per input sample of each
        private int _maxPieces;
        private int _tuneCall = -1;
        private int _settledCalls;
        private double _bestSerial, _bestSpread;

        /// <summary>Process calls timed each way in a round of tuning, after one to warm up: one core first, then spread.</summary>
        private const int TuneRounds = 4;

        /// <summary>
        /// Spreading is kept only when it takes at most this share of one core's time. On a Pixel 9 the two are close
        /// and the measurement swings, so near-ties stay on one core and leave the cores to the stations; on a Pi 3
        /// spreading takes about a third.
        /// </summary>
        private const double SpreadMustTake = 0.8;

        /// <summary>Process calls between rounds of tuning (about a minute of ~50 ms blocks): the phone's cores and clocks change.</summary>
        private const int RetuneCalls = 1200;

        /// <summary>
        /// Lets the packer choose, on this machine, between splitting each block on the calling thread and spreading
        /// it over <paramref name="maxPieces"/> pieces on the thread pool. It times its first <see cref="Process"/>
        /// calls both ways (a run of each), keeps the faster (one core unless spreading saves a fifth), and tries again
        /// when the channels change and every minute or so. On a Pixel 9 one core was as fast as spreading (each
        /// transform is too quick to be worth handing over); on a Raspberry Pi 3's slow cores spreading was ~3x faster.
        /// </summary>
        public void PickParallelism(int maxPieces)
        {
            _maxPieces = Math.Max(0, maxPieces);
            _bank.Parallelism = 1;
            _tuneCall = _maxPieces > 1 ? 0 : -1;
        }

        /// <summary>The last choice of <see cref="PickParallelism"/>: the best ms per million input samples on one core and spread, null before the first.</summary>
        public (double Serial, double Spread)? LastTuning { get; private set; }

        /// <summary>A line for the log: the pieces chosen and why.</summary>
        public string ParallelismReport =>
            _maxPieces <= 1 ? $"{_bank.Parallelism} piece(s), fixed"
            : LastTuning is not { } t ? $"choosing between 1 and {_maxPieces} pieces"
            : $"{_bank.Parallelism} piece(s): one core {t.Serial:0.0} ms, {_maxPieces} pieces {t.Spread:0.0} ms per million samples";

        /// <summary>Time in the bank's forward transforms and in the channels' extraction, summed over threads (Stopwatch ticks).</summary>
        public (long Forward, long Extract) Ticks => (_bank.ForwardTicks, _bank.ExtractTicks);

        /// <summary>
        /// Copies out the block just split: every channel's samples, and with <paramref name="withPower"/> the power
        /// spectrum (as the average dB per block) when there is some; the caller clears it. <paramref name="reuse"/>'s
        /// buffers are reused when given. Lets the next block be split while this one is demodulated and sent.
        /// </summary>
        public PackedSnapshot Snapshot(bool withPower, PackedSnapshot? reuse = null)
        {
            var snapshot = reuse ?? new PackedSnapshot();
            snapshot.InputSampleRateHz = InputSampleRateHz;
            snapshot.FftSize = FftSize;
            snapshot.SetChannels(_channels.Count);
            for (int c = 0; c < _channels.Count; c++)
                snapshot.Copy(c, _channels[c].Request, _channels[c].Channel.Output);
            snapshot.PowerDb = null;
            snapshot.PowerBlocks = 0;
            if (withPower && Power.Count > 0)
            {
                snapshot.PowerBlocks = Power.Count;
                var db = snapshot.PowerBuffer(FftSize);
                float scale = 1f / Power.Count;
                for (int i = 0; i < db.Length; i++)
                    db[i] = 10f * MathF.Log10(Power.Power[i] * scale + 1e-12f);
                snapshot.PowerDb = db;
            }
            return snapshot;
        }

        public double InputSampleRateHz => _bank.InputSampleRateHz;

        public int FftSize => _bank.FftSize;

        /// <summary>The output rate of a channel <paramref name="bins"/> wide.</summary>
        public double ChannelRateHz(int bins) => bins * _bank.BinHz;

        /// <summary>The band's power spectrum, summed since the caller last cleared it.</summary>
        public BandPowerAccumulator Power { get; }

        /// <summary>Channels being packed now.</summary>
        public int ChannelCount => _channels.Count;

        public PackedChannelRequest RequestAt(int index) => _channels[index].Request;

        /// <summary>The samples channel <paramref name="index"/> produced in the last <see cref="Process"/> call.</summary>
        public ReadOnlySpan<ComplexF> OutputAt(int index) => _channels[index].Channel.Output;

        /// <summary>
        /// Packs exactly <paramref name="wanted"/> from the next samples on. A channel kept from before (same id and
        /// shape) continues without a break; one that does not fit the band (off its edge, bins not a power of two)
        /// is left out. Returns how many were left out.
        /// </summary>
        public int SetChannels(IReadOnlyList<PackedChannelRequest> wanted)
        {
            int before = _channels.Count;
            var byId = new Dictionary<int, PackedChannelRequest>();
            foreach (var request in wanted)
            {
                if (byId.Count >= MaxChannels)
                    break;
                byId[request.Id] = request;
            }

            for (int i = _channels.Count - 1; i >= 0; i--)
            {
                var (request, channel) = _channels[i];
                if (!byId.TryGetValue(request.Id, out var still) || still != request)
                {
                    _bank.RemoveChannel(channel);
                    _channels.RemoveAt(i);
                }
                else
                {
                    byId.Remove(request.Id);
                }
            }

            int refused = 0;
            foreach (var request in byId.Values)
            {
                try
                {
                    var channel = _bank.AddChannel(request.OffsetHz, request.BandwidthHz, request.Bins);
                    _channels.Add((request, channel));
                }
                catch (ArgumentOutOfRangeException)
                {
                    refused++;
                }
            }
            _channels.Sort((a, b) => a.Request.Id.CompareTo(b.Request.Id));
            // More or fewer channels cost more or less extraction, so spreading may now pay or not: time it again
            if (_maxPieces > 1 && _tuneCall < 0 && _channels.Count != before)
                _tuneCall = 0;
            return refused + Math.Max(0, wanted.Count - MaxChannels);
        }

        /// <summary>Splits the next samples of the band; afterwards each channel's <see cref="OutputAt"/> holds its share.</summary>
        public void Process(ReadOnlySpan<ComplexF> input)
        {
            if (_maxPieces <= 1)
            {
                _bank.Process(input);
                return;
            }
            if (_tuneCall < 0)
            {
                _bank.Process(input);
                if (++_settledCalls >= RetuneCalls)
                    _tuneCall = 0;
                return;
            }

            int call = _tuneCall++;
            if (call == 0)
                _bestSerial = _bestSpread = double.MaxValue;
            // One way in a row, then the other: alternating call by call made one core look up to twice as slow on a
            // Pixel 9 just after a spread call (the pool's threads still spinning, or the thread moved to a slow core)
            bool spread = call > TuneRounds;
            _bank.Parallelism = spread ? _maxPieces : 1;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            _bank.Process(input);
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // The first call each way warms up (JIT, the pieces' scratch, the switch); the best of the rest stands for each
            if (call != 0 && call != TuneRounds + 1 && input.Length > 0)
            {
                double perMillion = ms * 1e6 / input.Length;
                if (spread)
                    _bestSpread = Math.Min(_bestSpread, perMillion);
                else
                    _bestSerial = Math.Min(_bestSerial, perMillion);
            }
            if (_tuneCall >= 2 + 2 * TuneRounds)
            {
                bool spreadWins = _bestSpread < _bestSerial * SpreadMustTake;
                _bank.Parallelism = spreadWins ? _maxPieces : 1;
                if (_bestSerial < double.MaxValue && _bestSpread < double.MaxValue)
                    LastTuning = (_bestSerial, _bestSpread);
                _tuneCall = -1;
                _settledCalls = 0;
            }
        }
    }
}
