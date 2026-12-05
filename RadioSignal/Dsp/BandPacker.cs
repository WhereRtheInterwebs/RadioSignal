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
        private uint _random = 0x9E3779B9;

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

        private void OnSpectrum(ReadOnlySpan<ComplexF> spectrum, long block)
        {
            // Blocks are picked at random, not every 32nd: a fixed stride strobes against steady modulation (a test
            // tone), catching the carrier at the same point of its swing every time, so the station looks one-sided
            // to the detector.
            uint x = _random;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _random = x;
            if (x % BlockStride != 0)
                return;
            _bank.AccumulatePower(spectrum, _power);
            Count++;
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
            return refused + Math.Max(0, wanted.Count - MaxChannels);
        }

        /// <summary>Splits the next samples of the band; afterwards each channel's <see cref="OutputAt"/> holds its share.</summary>
        public void Process(ReadOnlySpan<ComplexF> input) => _bank.Process(input);
    }
}
