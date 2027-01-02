using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.Protocols;

namespace RadioSignal.TelemetryHub
{
    /// <summary>How one channel is doing.</summary>
    public readonly record struct WatchChannelState(WatchChannel Channel, double NoiseDbfs, bool IsBusy, bool IsDeaf);

    /// <summary>
    /// One radio's stream to packet events: splits it into the segment's channels, finds the bursts on each, decodes
    /// them and groups the copies. Between bursts the decoder does nothing, so the steady cost is the splitting.
    /// <para>
    /// The caller's thread splits and finds bursts. Decoding runs on a thread of its own (unless
    /// <c>decodeInline</c>), so a slow burst never makes the radio lose samples; <see cref="PacketEventGrouper"/>'s
    /// callbacks come from there.
    /// </para>
    /// </summary>
    public sealed class TelemetryHubReceiver : IDisposable
    {
        public const int FftSize = 4096;

        /// <summary>Bursts that may wait for the decoder. More than that and the new ones are dropped.</summary>
        private const int MaxWaiting = 64;

        private const double MaxHoldSeconds = 0.25;

        /// <summary>Something this strong on this many channels at once, this far apart, is interference and not a packet.</summary>
        private const int InterferenceChannels = 10;

        private const double InterferenceMHz = 1;

        /// <summary>How long after the last interference it is still reported.</summary>
        private const double InterferenceShownSeconds = 10;

        private readonly WatchSegment _segment;
        private readonly double _rate;
        private readonly FftChannelBank _bank;
        private readonly FftChannelBank.Channel[] _bankChannels;
        private readonly BurstFinder[] _finders;
        private readonly IReadOnlySet<string>?[] _accepted;
        private readonly BurstDecoder _decoder = new();
        private readonly bool _inline;
        private readonly BlockingCollection<Work>? _queue;
        private readonly Thread? _worker;
        private int _waiting;

        private ComplexF[] _converted = Array.Empty<ComplexF>();
        private long _samples;
        private DateTime? _anchorUtc;
        private double _anchorCorrection;
        private readonly int[] _skipWhileBusy;
        private readonly double[] _noise;
        private readonly bool[] _busy, _deaf;
        private long _bursts, _dropped, _clipped, _counted;
        private int _gainChanged;
        private readonly List<Heard> _heard = new();
        private double _interferenceAt = double.NegativeInfinity;
        private bool _interference;

        /// <summary>A burst without its samples, to compare the channels with each other. Powers are relative to the channel's noise.</summary>
        private readonly record struct Heard(int Channel, double Start, double End, double Peak, double Excess);

        private sealed record Work(IReadOnlyList<SignalBurst> Bursts, double NowSeconds, double?[] OpenSince, double SettledSeconds,
            DateTime AnchorUtc);

        /// <param name="watches">The watches the segment's channels belong to (for the protocols they accept).</param>
        /// <param name="decodeInline">Decode on the caller's thread, so results are there when a call returns (tests).</param>
        public TelemetryHubReceiver(WatchSegment segment, double sampleRateMHz, IEnumerable<WatchSpec> watches, bool decodeInline = false)
        {
            _segment = segment;
            _rate = sampleRateMHz * 1e6;
            _inline = decodeInline;
            _bank = new FftChannelBank(_rate, FftSize) { Parallelism = SplitPieces(sampleRateMHz, Environment.ProcessorCount) };
            _bankChannels = segment.Channels
                .Select(c => _bank.AddChannel((c.CenterMHz - segment.CenterMHz) * 1e6, c.WidthKHz * 1e3))
                .ToArray();

            var byId = watches.ToDictionary(w => w.Id);
            _accepted = segment.Channels.Select(c => byId.TryGetValue(c.WatchId, out var w) && w.Protocols.Count > 0
                ? w.Protocols.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null).ToArray();
            _finders = segment.Channels
                .Select((_, i) => new BurstFinder(i, _bankChannels[i].OutputSampleRateHz, LongestGapSeconds(_accepted[i]),
                    quantizationPower: 1.0 / 6 * segment.Channels[i].WidthKHz * 1e3 / _rate))
                .ToArray();
            _skipWhileBusy = new int[_finders.Length];
            _noise = new double[_finders.Length];
            _busy = new bool[_finders.Length];
            _deaf = new bool[_finders.Length];

            if (!decodeInline)
            {
                _queue = new BlockingCollection<Work>();
                _worker = new Thread(DecodeLoop) { IsBackground = true, Name = "Telemetry Hub decoder", Priority = ThreadPriority.BelowNormal };
                _worker.Start();
            }
        }

        /// <summary>
        /// How many cores share the splitting. 129 channels at 20 MSPS keep one core busy for 55-80% of the time, which
        /// is too near to losing samples; eight need 12%, and more than that gain little. An RTL-SDR's 2.4 MSPS are
        /// easy for one. Half the cores stay free for everything else.
        /// </summary>
        internal static int SplitPieces(double sampleRateMHz, int cores) =>
            Math.Clamp((int)Math.Round(sampleRateMHz / 2.5), 1, Math.Clamp(cores / 2, 1, 8));

        /// <summary>Its callbacks report the events. Set them before the first samples.</summary>
        public PacketEventGrouper Events { get; } = new();

        public Func<IReadOnlySet<string>>? PreferredProtocols
        {
            get => _decoder.PreferredProtocols;
            set => _decoder.PreferredProtocols = value;
        }

        public long BurstsFound => Interlocked.Read(ref _bursts);

        /// <summary>Bursts not decoded because the decoder was too far behind.</summary>
        public long BurstsDropped => Interlocked.Read(ref _dropped);

        /// <summary>
        /// Interference was heard across the band in the last seconds. It is not decoded, so a packet hidden in it is lost.
        /// </summary>
        public bool HasInterference => Volatile.Read(ref _interference);

        /// <summary>Share of recent samples at the radio's limit: above about 0.001 the gain is too high.</summary>
        public double ClippedFraction { get; private set; }

        public IReadOnlyList<WatchChannelState> Channels => _segment.Channels.Select((c, i) => new WatchChannelState(c,
            10 * Math.Log10(Math.Max(1e-9, Volatile.Read(ref _noise[i])) / (128.0 * 128.0)), Volatile.Read(ref _busy[i]), Volatile.Read(ref _deaf[i]))).ToArray();

        private static double LongestGapSeconds(IReadOnlySet<string>? accepted)
        {
            var used = ProtocolDecoderEngine.KnownSignatures.Where(s => accepted == null || accepted.Contains(s.Name));
            return used.Select(s => s.SyncMaxUs / 1e6).DefaultIfEmpty(0).Max();
        }

        /// <summary>The radio's gain was changed: clipping and noise are measured anew. From any thread.</summary>
        public void GainChanged() => Volatile.Write(ref _gainChanged, 1);

        private void StartAnewAfterGainChange()
        {
            if (Interlocked.Exchange(ref _gainChanged, 0) == 0)
                return;
            _clipped = _counted = 0;
            ClippedFraction = 0;
            foreach (var finder in _finders)
                finder.ForgetNoise();
        }

        /// <summary>Takes the radio's next samples (signed 8-bit I/Q), the last of which arrived at <paramref name="nowUtc"/>.</summary>
        public void Process(ReadOnlySpan<byte> iq, DateTime nowUtc)
        {
            StartAnewAfterGainChange();
            int count = iq.Length / 2;
            if (_converted.Length < count)
                _converted = new ComplexF[count];
            // The median that DC removal subtracts changes from block to block, which would click in every channel. The
            // centre is kept off the channels instead.
            ComplexF.ConvertFromHackRfBytes(iq, _converted.AsSpan(0, count), removeDc: false);
            CountClipping(iq);
            Process(_converted.AsSpan(0, count), nowUtc);
        }

        public void Process(ReadOnlySpan<ComplexF> samples, DateTime nowUtc)
        {
            _bank.Process(samples);
            var found = new List<SignalBurst>();
            for (int i = 0; i < _finders.Length; i++)
                _finders[i].Process(_bankChannels[i].Output, found);
            Advance(samples.Length, nowUtc, found);
        }

        /// <summary>The channels to ask a probe for that packs its band (<see cref="IPackingRadio"/>); ids are their place in the segment.</summary>
        public IReadOnlyList<PackedChannelRequest> PackedChannels => _bankChannels
            .Select((c, i) => new PackedChannelRequest(i, c.OffsetHz, c.BandwidthHz, c.Bins))
            .ToArray();

        /// <summary>Takes a block that a probe already split into <see cref="PackedChannels"/>.</summary>
        public void Process(PackedBlock block, DateTime nowUtc)
        {
            StartAnewAfterGainChange();
            var found = new List<SignalBurst>();
            foreach (var (id, samples) in block.Channels)
            {
                if ((uint)id < (uint)_finders.Length)
                    _finders[id].Process(samples, found);
            }
            Advance(block.InputSamples, nowUtc, found);
        }

        private void CountClipping(ReadOnlySpan<byte> iq)
        {
            foreach (byte b in iq)
            {
                if (b is 127 or 128 or 129)
                    _clipped++;
            }
            _counted += iq.Length;
            if (_counted >= _rate * 2)
            {
                ClippedFraction = _clipped / (double)_counted;
                _clipped = _counted = 0;
            }
        }

        private void Advance(int samples, DateTime nowUtc, List<SignalBurst> found)
        {
            _samples += samples;
            double now = _samples / _rate;
            // The radio's clock drifts against this computer's (seconds a day), and lost samples shift it
            var start = nowUtc - TimeSpan.FromSeconds(now);
            if (_anchorUtc is not DateTime anchor || (start - anchor).Duration() > TimeSpan.FromSeconds(1))
                anchor = start;
            else
            {
                _anchorCorrection += (start - anchor).TotalSeconds * 0.001;
                if (Math.Abs(_anchorCorrection) > 0.001)
                {
                    anchor += TimeSpan.FromSeconds(_anchorCorrection);
                    _anchorCorrection = 0;
                }
            }
            _anchorUtc = anchor;

            for (int i = 0; i < _finders.Length; i++)
            {
                Volatile.Write(ref _noise[i], _finders[i].NoisePower);
                Volatile.Write(ref _busy[i], _finders[i].IsBusy);
                Volatile.Write(ref _deaf[i], _finders[i].IsDeaf);
            }

            Interlocked.Add(ref _bursts, found.Count);
            found = WithoutInterference(found, now);
            int room = Math.Max(0, MaxWaiting - Volatile.Read(ref _waiting));
            if (found.Count > room)
            {
                Interlocked.Add(ref _dropped, found.Count - room);
                found = found.OrderByDescending(b => b.SnrDb).Take(room).ToList();
            }
            Interlocked.Add(ref _waiting, found.Count);
            var work = new Work(found, now, _finders.Select(f => f.OpenSinceSeconds).ToArray(),
                _finders.Min(f => f.SettledSeconds), anchor);
            if (_inline)
                Decode(work);
            else
                _queue!.Add(work);
        }

        /// <summary>
        /// Leaves out what is heard across the band at once: switching power supplies, motors, lightning, or the
        /// splatter of a signal too strong for the radio. Each such moment is a burst on every channel, which would keep
        /// the decoder from the packets. A burst that stands out from the other channels, by its peak or its mean, stays.
        /// </summary>
        private List<SignalBurst> WithoutInterference(List<SignalBurst> found, double now)
        {
            if (_finders.Length < InterferenceChannels)
                return found;
            if (found.Count > 0)
            {
                _heard.RemoveAll(h => now - h.End > 3);
                _heard.AddRange(found.Select(b => new Heard(b.Channel, b.StartSeconds, b.EndSeconds,
                    b.PeakPower / b.NoisePower, b.MeanPower / b.NoisePower - 1)));
                // The channels don't all fall silent in the same block: the first to do so are compared with the open ones
                var all = new List<Heard>(_heard);
                for (int i = 0; i < _finders.Length; i++)
                {
                    if (_finders[i].Open is { } open)
                        all.Add(new Heard(i, open.StartSeconds, _finders[i].ScannedSeconds,
                            open.PeakPower / _finders[i].NoisePower, open.MeanPower / _finders[i].NoisePower - 1));
                }
                var kept = found.Where(b => !IsInterference(b, all)).ToList();
                if (kept.Count < found.Count)
                    _interferenceAt = now;
                found = kept;
            }
            Volatile.Write(ref _interference, now - _interferenceAt < InterferenceShownSeconds);
            return found;
        }

        private bool IsInterference(SignalBurst burst, List<Heard> all)
        {
            double start = burst.StartSeconds, end = burst.EndSeconds;
            double peak = burst.PeakPower / burst.NoisePower, excess = burst.MeanPower / burst.NoisePower - 1;
            var together = all.Where(h => Math.Min(h.End, end) - Math.Max(h.Start, start) > 0.5 * Math.Min(h.End - h.Start, end - start)).ToList();
            return Widespread(together.Where(h => h.Peak >= peak / 2)) && Widespread(together.Where(h => h.Excess >= excess / 2));
        }

        private bool Widespread(IEnumerable<Heard> heard)
        {
            var channels = heard.Select(h => h.Channel).Distinct().Select(c => _segment.Channels[c].CenterMHz).ToList();
            return channels.Count >= InterferenceChannels && channels.Max() - channels.Min() >= InterferenceMHz;
        }

        private void DecodeLoop()
        {
            foreach (var work in _queue!.GetConsumingEnumerable())
            {
                try { Decode(work); }
                catch (Exception ex) { Console.WriteLine($"[TelemetryHub] Decoding failed: {ex.Message}"); }
            }
            Finish();
        }

        // ---- On the decoder's thread ----

        private readonly List<SignalBurst> _pending = new();
        private readonly List<(SignalBurst Burst, bool Decoded)> _done = new();
        private DateTime _lastAnchor;

        private void Decode(Work work)
        {
            _lastAnchor = work.AnchorUtc;
            _pending.AddRange(work.Bursts);
            DecodePending(work.NowSeconds, work.OpenSince);
            _done.RemoveAll(d => work.NowSeconds - d.Burst.EndSeconds > 5);
            double settled = _pending.Select(p => p.StartSeconds).Append(work.SettledSeconds).Min();
            Events.Settle(work.AnchorUtc + TimeSpan.FromSeconds(settled));
        }

        /// <summary>
        /// Overlapping channels hear the same burst. The strongest is decoded first, and the others only when it gave
        /// nothing, so each waits a moment for its neighbours to finish theirs.
        /// </summary>
        private void DecodePending(double nowSeconds, double?[]? openSince)
        {
            foreach (var burst in _pending.OrderByDescending(b => b.PeakPower).ToList())
            {
                bool waited = openSince == null || nowSeconds - burst.EndSeconds > MaxHoldSeconds;
                if (!waited && Enumerable.Range(0, _finders.Length).Any(i => i != burst.Channel && Neighbours(i, burst.Channel)
                    && openSince![i] < burst.EndSeconds))
                    continue;
                if (!waited && _pending.Any(p => p != burst && p.PeakPower > burst.PeakPower && SameSignal(p, burst)))
                    continue;
                _pending.Remove(burst);
                Interlocked.Decrement(ref _waiting);
                if (_done.Any(d => d.Decoded && SameSignal(d.Burst, burst)))
                    continue;
                _done.Add((burst, DecodeOne(burst)));
            }
        }

        private bool DecodeOne(SignalBurst burst)
        {
            // Something that never stops and holds no packets: look only now and then
            ref int skip = ref _skipWhileBusy[burst.Channel];
            if (burst.WhileBusy && skip > 0)
            {
                skip--;
                return false;
            }
            var anchor = _lastAnchor;
            var copies = _decoder.Decode(burst, _segment.Channels[burst.Channel], _accepted[burst.Channel],
                seconds => anchor + TimeSpan.FromSeconds(seconds));
            skip = copies.Count == 0 ? 10 : 0;
            foreach (var copy in copies)
                Events.Add(copy);
            return copies.Count > 0;
        }

        private bool Neighbours(int a, int b)
        {
            var (x, y) = (_segment.Channels[a], _segment.Channels[b]);
            return x.WatchId == y.WatchId && Math.Abs(x.CenterMHz - y.CenterMHz) * 1000 < (x.WidthKHz + y.WidthKHz) / 2;
        }

        private bool SameSignal(SignalBurst a, SignalBurst b)
        {
            if (a.Channel == b.Channel || !Neighbours(a.Channel, b.Channel))
                return false;
            double shared = Math.Min(a.EndSeconds, b.EndSeconds) - Math.Max(a.StartSeconds, b.StartSeconds);
            return shared > 0.5 * Math.Min(a.EndSeconds - a.StartSeconds, b.EndSeconds - b.StartSeconds);
        }

        private void Finish()
        {
            try
            {
                DecodePending(double.MaxValue, null);
                Events.Finish();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TelemetryHub] Finishing failed: {ex.Message}");
            }
        }

        /// <summary>Decodes what is waiting, ends the open events and stops.</summary>
        public void Dispose()
        {
            if (_inline)
            {
                Finish();
                return;
            }
            if (_queue!.IsAddingCompleted)
                return;
            _queue.CompleteAdding();
            if (Thread.CurrentThread != _worker)
                _worker!.Join(TimeSpan.FromSeconds(5));
        }
    }
}
