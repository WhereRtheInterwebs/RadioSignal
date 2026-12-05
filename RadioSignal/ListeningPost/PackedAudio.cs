using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using Concentus;
using Concentus.Enums;
using RadioSignal.Dsp;

namespace RadioSignal.ListeningPost
{
    /// <summary>
    /// A packed channel the probe demodulates itself and sends as Opus audio, not as I/Q: how to demodulate it and how
    /// many bits a second to spend on it. Broadcast FM goes as stereo at 128 kbit/s against ~10 Mbit/s of channel I/Q.
    /// </summary>
    public sealed record PackedAudio(ListeningPostModulation Modulation, int AudioRateHz, double DeviationHz, double AudioBandwidthHz,
        double DeemphasisSeconds, int BitrateBps)
    {
        /// <summary>Broadcast FM, stereo: transparent for FM's 15 kHz audio, so recordings made from it lose nothing audible.</summary>
        public const int BroadcastBitrateBps = 128_000;

        /// <summary>Voice and AM, mono.</summary>
        public const int VoiceBitrateBps = 32_000;

        /// <summary>Two channels for broadcast FM, one for the voice modes.</summary>
        public int Channels => Modulation == ListeningPostModulation.WidebandFm ? 2 : 1;

        /// <summary>The rates Opus codes: anything else is sent as I/Q.</summary>
        public static bool IsOpusRate(int hz) => hz is 8_000 or 12_000 or 16_000 or 24_000 or 48_000;

        /// <summary>The spec for a station of a band demodulated as <paramref name="modulation"/>.</summary>
        public static PackedAudio For(ListeningPostOptions options, ListeningPostModulation modulation) => new(
            modulation,
            options.AudioSampleRateHz,
            options.DeviationKHz * 1e3,
            options.AudioBandwidthKHz * 1e3,
            options.DeemphasisMicroseconds * 1e-6,
            modulation == ListeningPostModulation.WidebandFm ? BroadcastBitrateBps : VoiceBitrateBps);

        private static readonly (ListeningPostModulation Mode, char Code)[] Codes =
        {
            (ListeningPostModulation.WidebandFm, 'W'),
            (ListeningPostModulation.NarrowbandFm, 'N'),
            (ListeningPostModulation.Am, 'A'),
            (ListeningPostModulation.Usb, 'U'),
            (ListeningPostModulation.Lsb, 'L'),
        };

        /// <summary>"mode/rate/deviation/audioBandwidth/deemphasis/bitrate", for a channel list's text.</summary>
        public string Format()
        {
            char code = Array.Find(Codes, c => c.Mode == Modulation).Code;
            var invariant = CultureInfo.InvariantCulture;
            return string.Join('/', code.ToString(), AudioRateHz.ToString(invariant), DeviationHz.ToString("R", invariant),
                AudioBandwidthHz.ToString("R", invariant), DeemphasisSeconds.ToString("R", invariant), BitrateBps.ToString(invariant));
        }

        /// <summary>Reads <see cref="Format"/>'s text; null when it doesn't parse or names something Opus can't code.</summary>
        public static PackedAudio? Parse(string text)
        {
            var parts = (text ?? "").Split('/');
            if (parts.Length != 6 || parts[0].Length != 1)
                return null;
            int at = Array.FindIndex(Codes, c => c.Code == parts[0][0]);
            var invariant = CultureInfo.InvariantCulture;
            if (at < 0 ||
                !int.TryParse(parts[1], NumberStyles.Integer, invariant, out int rate) || !IsOpusRate(rate) ||
                !double.TryParse(parts[2], NumberStyles.Float, invariant, out double deviation) || !(deviation > 0) ||
                !double.TryParse(parts[3], NumberStyles.Float, invariant, out double audioBandwidth) || !(audioBandwidth > 0) ||
                !double.TryParse(parts[4], NumberStyles.Float, invariant, out double deemphasis) || !(deemphasis >= 0) || deemphasis > 1e-3 ||
                !int.TryParse(parts[5], NumberStyles.Integer, invariant, out int bitrate) || bitrate is < 6_000 or > 510_000)
            {
                return null;
            }
            return new PackedAudio(Codes[at].Mode, rate, deviation, audioBandwidth, deemphasis, bitrate);
        }
    }

    /// <summary>The desktop's word on one probe-demodulated channel (<see cref="PackedChannelRequest.Id"/>), sent whenever it changes.</summary>
    public readonly record struct PackedAudioControl(int Id, StationControl Control)
    {
        /// <summary>
        /// <see cref="PeaksFlag"/> marks a desktop that knows about waveform peaks; only from such a desktop does a
        /// missing <see cref="AudioFlag"/> mean "no audio". An older desktop sets neither and gets audio for every station.
        /// </summary>
        private const int AutoSquelchFlag = 1, ListedFlag = 2, StereoFlag = 4, ActiveFlag = 8, AudioFlag = 16, PeaksFlag = 32;

        /// <summary>"id:flags:blend" joined by ';'.</summary>
        public static string Format(IReadOnlyList<PackedAudioControl> controls)
        {
            var text = new StringBuilder();
            foreach (var (id, c) in controls)
            {
                if (text.Length > 0)
                    text.Append(';');
                int flags = (c.AutoSquelch ? AutoSquelchFlag : 0) | (c.Listed ? ListedFlag : 0) | (c.StereoEnabled ? StereoFlag : 0) |
                    (c.DetectorActive ? ActiveFlag : 0) | (c.WantAudio ? AudioFlag : 0) | (c.Peaks ? PeaksFlag : 0);
                text.Append(id.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(flags.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(c.StereoBlend.ToString("0.###", CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

        /// <summary>Reads <see cref="Format"/>'s text; entries that don't parse are skipped.</summary>
        public static Dictionary<int, StationControl> Parse(string text)
        {
            var controls = new Dictionary<int, StationControl>();
            foreach (var entry in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(':');
                if (parts.Length == 3 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id is >= 0 and <= ushort.MaxValue &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double blend) && double.IsFinite(blend))
                {
                    bool peaks = (flags & PeaksFlag) != 0;
                    controls[id] = new StationControl((flags & AutoSquelchFlag) != 0, (flags & ListedFlag) != 0, (flags & StereoFlag) != 0,
                        Math.Clamp(blend, 0.0, 1.0), (flags & ActiveFlag) != 0,
                        WantAudio: !peaks || (flags & AudioFlag) != 0, Peaks: peaks);
                }
            }
            return controls;
        }
    }

    /// <summary>
    /// One probe-demodulated channel's share of a packed block: the audio it produced (as Opus packets), what its
    /// demodulator measured, and the RDS groups it received. The desktop reads its station's state from these.
    /// </summary>
    public sealed class PackedAudioReport
    {
        public int Id { get; init; }

        /// <summary>Audio samples (per channel) the demodulator produced this block: what the desktop plays for it.</summary>
        public int AudioSamples { get; init; }

        /// <summary>A voice channel's squelch is open.</summary>
        public bool SquelchOpen { get; init; }

        /// <summary>A voice channel's squelch has opened at least once.</summary>
        public bool HasOpened { get; init; }

        /// <summary>Broadcast FM: stereo is being decoded.</summary>
        public bool Stereo { get; init; }

        public bool RdsSynced { get; init; }

        public float CarrierOffsetHz { get; init; } = float.NaN;
        public float StereoWidth { get; init; }
        public float NoiseDensity { get; init; } = float.NaN;
        public float NoiseIndex { get; init; } = float.NaN;
        public float RdsErrorRate { get; init; }

        public IReadOnlyList<RdsGroup> RdsGroups { get; init; } = Array.Empty<RdsGroup>();

        /// <summary>20 ms Opus packets, in order. A block can end with part of a packet's audio still to come.</summary>
        public IReadOnlyList<byte[]> Packets { get; init; } = Array.Empty<byte[]>();

        /// <summary>
        /// The block's waveform from the demodulator (<see cref="WaveformPeaks"/>), when the desktop asked for peaks;
        /// sent whether or not the audio is.
        /// </summary>
        public byte[]? Peaks { get; init; }
    }

    /// <summary>
    /// A block's waveform for the Listening Post's rows and meters: <see cref="Columns"/> columns, each the left and
    /// right minimum and maximum as signed bytes (±127 at full deviation). The same whether the desktop computes it from
    /// audio or a probe computes it from its demodulator, which saves the probe coding audio nobody is listening to.
    /// </summary>
    public static class WaveformPeaks
    {
        public const int Columns = 5;

        /// <summary>Bytes per block: min and max of left and right per column.</summary>
        public const int Bytes = 4 * Columns;

        /// <summary>Writes the peaks of <paramref name="left"/> and <paramref name="right"/> (the same length) into <paramref name="into"/>.</summary>
        public static void Compute(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<byte> into)
        {
            for (int c = 0; c < Columns; c++)
            {
                int from = left.Length * c / Columns, to = left.Length * (c + 1) / Columns;
                float leftMin = 0f, leftMax = 0f, rightMin = 0f, rightMax = 0f;
                for (int i = from; i < to; i++)
                {
                    leftMin = MathF.Min(leftMin, left[i]);
                    leftMax = MathF.Max(leftMax, left[i]);
                    rightMin = MathF.Min(rightMin, right[i]);
                    rightMax = MathF.Max(rightMax, right[i]);
                }
                into[4 * c] = PeakByte(leftMin);
                into[4 * c + 1] = PeakByte(leftMax);
                into[4 * c + 2] = PeakByte(rightMin);
                into[4 * c + 3] = PeakByte(rightMax);
            }
        }

        private static byte PeakByte(float value) => unchecked((byte)(sbyte)Math.Clamp(value * 127f, -127f, 127f));
    }

    /// <summary>
    /// On the probe: demodulates one packed channel (<see cref="StationDemodulator"/>, the desktop's own code) and codes
    /// its audio as Opus, 20 ms to a packet. Not thread-safe: one thread at a time calls <see cref="Process"/>.
    /// </summary>
    public sealed class PackedAudioEncoder
    {
        /// <summary>Opus packet length: 20 ms, the codec's sweet spot for music.</summary>
        public const int FrameMilliseconds = 20;

        /// <summary>The largest Opus packet.</summary>
        private const int MaxPacketBytes = 1275;

        private readonly StationDemodulator _demodulator;
        private readonly IOpusEncoder _opus;
        private readonly int _channels, _frame;
        private readonly float[] _pending;   // interleaved, one frame's room
        private int _pendingCount;           // samples per channel in _pending
        private bool _coding;                // the codec is running (the desktop wants this station's audio)
        private readonly byte[] _packet = new byte[MaxPacketBytes];
        private long _rdsCursor;
        private readonly RdsGroup[] _groups = new RdsGroup[64];

        public PackedAudioEncoder(PackedChannelRequest request, double channelRateHz)
        {
            Request = request ?? throw new ArgumentNullException(nameof(request));
            var audio = request.Audio ?? throw new ArgumentException("The channel isn't asked for as audio.", nameof(request));
            _demodulator = StationDemodulator.Create(audio.Modulation, channelRateHz, audio.AudioRateHz, audio.DeviationHz,
                audio.AudioBandwidthHz, audio.DeemphasisSeconds);
            _channels = audio.Channels;
            _frame = audio.AudioRateHz * FrameMilliseconds / 1000;
            _pending = new float[_frame * _channels];
            _opus = OpusCodecFactory.CreateEncoder(audio.AudioRateHz, _channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            _opus.Bitrate = audio.BitrateBps;
            _opus.UseVBR = true;
            // A phone codes a whole band's stations at once: mid complexity keeps that to a fraction of one core
            _opus.Complexity = 5;
            _opus.SignalType = audio.Channels == 2 ? OpusSignal.OPUS_SIGNAL_MUSIC : OpusSignal.OPUS_SIGNAL_VOICE;
        }

        public PackedChannelRequest Request { get; }

        /// <summary>
        /// The Opus encoder in use: native libopus ("libopus 1.5.2") when the platform has it, else Concentus's own C#
        /// port ("Concentus …"), which is several times slower.
        /// </summary>
        public string CodecVersion => _opus.GetVersionString();

        /// <summary>The station's demodulator (for tests and diagnostics).</summary>
        public StationDemodulator Demodulator => _demodulator;

        /// <summary>Demodulates the channel's samples from the last block and codes what audio they made.</summary>
        /// <summary>True while the codec runs (the desktop wants this station's audio).</summary>
        public bool Coding => _coding;

        private long _demodTicks, _codeTicks;

        /// <summary>Time spent demodulating and coding since the last call (Stopwatch ticks), for the probe's profile.</summary>
        public (long Demodulate, long Code) TakeTicks()
        {
            var ticks = (Interlocked.Exchange(ref _demodTicks, 0), Interlocked.Exchange(ref _codeTicks, 0));
            return ticks;
        }

        public PackedAudioReport Process(ReadOnlySpan<ComplexF> samples, in StationControl control)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                return ProcessTimed(samples, control, started);
            }
            finally
            {
                Interlocked.Add(ref _codeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - _codeFrom);
            }
        }

        private long _codeFrom;

        private PackedAudioReport ProcessTimed(ReadOnlySpan<ComplexF> samples, in StationControl control, long started)
        {
            _demodulator.Demodulate(samples, control);
            _codeFrom = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Add(ref _demodTicks, _codeFrom - started);
            int count = _demodulator.AudioCount;
            List<byte[]>? packets = null;
            var left = _demodulator.Left;
            var right = _demodulator.Right;

            byte[]? peaks = null;
            if (control.Peaks)
            {
                peaks = new byte[WaveformPeaks.Bytes];
                WaveformPeaks.Compute(left.AsSpan(0, count), right.AsSpan(0, count), peaks);
            }
            if (!control.WantAudio)
            {
                // Nobody is listening or recording: no coding, the costly part. A partial packet is dropped, and the
                // codec starts afresh when the audio is wanted again.
                _pendingCount = 0;
                _coding = false;
                count = 0;
            }
            else if (!_coding)
            {
                _opus.ResetState();
                _coding = true;
            }
            for (int i = 0; i < count; i++)
            {
                if (_channels == 2)
                {
                    _pending[_pendingCount * 2] = left[i];
                    _pending[_pendingCount * 2 + 1] = right[i];
                }
                else
                {
                    _pending[_pendingCount] = left[i];
                }
                if (++_pendingCount < _frame)
                    continue;
                int length = _opus.Encode(_pending, _frame, _packet, _packet.Length);
                (packets ??= new List<byte[]>()).Add(_packet.AsSpan(0, length).ToArray());
                _pendingCount = 0;
            }

            var rds = _demodulator.Rds;
            RdsGroup[] groups = Array.Empty<RdsGroup>();
            long total = rds.RawGroupCount;
            if (total > _rdsCursor)
            {
                int n = rds.CopyRawGroups(_rdsCursor, _groups);
                groups = _groups.AsSpan(0, n).ToArray();
                _rdsCursor = total;
            }

            var wfm = _demodulator.Wfm;
            var voice = _demodulator.Voice;
            return new PackedAudioReport
            {
                Id = Request.Id,
                // The air time the block covers, coded or not: the desktop keeps the band's timing either way
                AudioSamples = _demodulator.AudioCount,
                Peaks = peaks,
                SquelchOpen = voice?.SquelchOpen ?? false,
                HasOpened = voice?.HasOpened ?? false,
                Stereo = wfm?.IsStereo ?? false,
                RdsSynced = rds.Synced,
                RdsErrorRate = (float)rds.BlockErrorRate,
                CarrierOffsetHz = (float)(wfm?.CarrierOffsetHz ?? voice!.CarrierOffsetHz),
                StereoWidth = (float)(wfm?.StereoWidth ?? 0.0),
                NoiseDensity = (float)(wfm?.NoiseDensity ?? double.NaN),
                NoiseIndex = (float)(voice?.NoiseIndex ?? double.NaN),
                RdsGroups = groups,
                Packets = (IReadOnlyList<byte[]>?)packets ?? Array.Empty<byte[]>(),
            };
        }
    }

    /// <summary>
    /// On the desktop: a station the probe demodulates. Takes its <see cref="PackedAudioReport"/>s, decodes their Opus
    /// into a queue, and gives back each block exactly as many samples as the probe's demodulator made for it, so the
    /// station keeps the band's timing as if it were demodulated here. The queue starts one packet deep, which covers
    /// the up to 20 ms of audio a block can leave on the probe waiting for its packet to fill.
    /// </summary>
    internal sealed class RemoteStationAudio
    {
        private readonly IOpusDecoder _opus;
        private readonly int _channels, _frame, _rateHz;
        private readonly float[] _decoded;
        private float[] _left = new float[4096], _right = new float[4096];
        private int _start, _count;
        private bool _started;

        public RemoteStationAudio(PackedAudio audio)
        {
            _channels = audio.Channels;
            _rateHz = audio.AudioRateHz;
            _frame = audio.AudioRateHz * PackedAudioEncoder.FrameMilliseconds / 1000;
            _decoded = new float[_frame * 6 * _channels]; // room for the longest packet Opus makes (120 ms)
            _opus = OpusCodecFactory.CreateDecoder(audio.AudioRateHz, _channels);
        }

        /// <summary>The latest report: the station's measurements. Null before the first.</summary>
        public PackedAudioReport? Last { get; private set; }

        /// <summary>Samples to give out for the block just taken (0 when the block had nothing for this station).</summary>
        private int _due;

        /// <summary>Decoded audio waiting to be played (samples per channel).</summary>
        internal int Queued => _count;

        /// <summary>Takes this block's report: decodes its packets and feeds its RDS groups to <paramref name="rds"/>.</summary>
        public void Accept(PackedAudioReport report, RdsDecoder rds)
        {
            Last = report;
            Peaks = report.Peaks;
            _due = report.AudioSamples;
            foreach (var group in report.RdsGroups)
                rds.ProcessGroup(group);
            rds.SetReceiverState(report.RdsSynced, report.RdsErrorRate);
            foreach (var packet in report.Packets)
            {
                int n;
                try
                {
                    n = _opus.Decode(packet, _decoded, _decoded.Length / _channels, false);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
                {
                    continue; // a damaged packet: its 20 ms is lost, the rest plays on
                }
                Append(n);
            }
        }

        /// <summary>A block with nothing for this station (it was asked for too recently).</summary>
        public void Skip()
        {
            _due = 0;
            Peaks = null;
        }

        /// <summary>This block's waveform as the probe's demodulator made it; null when the probe sent none.</summary>
        public byte[]? Peaks { get; private set; }

        private void Append(int n)
        {
            if (_start + _count + n > _left.Length)
            {
                // Compact, growing when the queue itself needs the room
                int need = _count + n;
                if (need > _left.Length)
                {
                    int size = Math.Max(need, _left.Length * 2);
                    var left = new float[size];
                    var right = new float[size];
                    Array.Copy(_left, _start, left, 0, _count);
                    Array.Copy(_right, _start, right, 0, _count);
                    _left = left;
                    _right = right;
                }
                else
                {
                    Array.Copy(_left, _start, _left, 0, _count);
                    Array.Copy(_right, _start, _right, 0, _count);
                }
                _start = 0;
            }
            int at = _start + _count;
            for (int i = 0; i < n; i++)
            {
                if (_channels == 2)
                {
                    _left[at + i] = _decoded[2 * i];
                    _right[at + i] = _decoded[2 * i + 1];
                }
                else
                {
                    _left[at + i] = _right[at + i] = _decoded[i];
                }
            }
            _count += n;

            // A queue more than half a second deep has lost its timing (the reader stalled): keep only a packet's worth
            if (_count > _rateHz / 2)
            {
                int drop = _count - _frame;
                _start += drop;
                _count -= drop;
            }
        }

        /// <summary>
        /// Gives the block its audio: as many samples as the probe made for it, from the queue, into
        /// <paramref name="left"/> and <paramref name="right"/> (grown as needed). Silence until the queue first holds
        /// a block and a packet, and wherever it runs short.
        /// </summary>
        public int Read(ref float[] left, ref float[] right)
        {
            int n = _due;
            _due = 0;
            if (left.Length < n)
            {
                left = new float[n];
                right = new float[n];
            }
            if (!_started && _count >= n + _frame)
                _started = true;
            int take = _started ? Math.Min(n, _count) : 0;
            Array.Copy(_left, _start, left, 0, take);
            Array.Copy(_right, _start, right, 0, take);
            Array.Clear(left, take, n - take);
            Array.Clear(right, take, n - take);
            _start += take;
            _count -= take;
            if (_count == 0)
                _start = 0;
            // Ran short (the audio was off, or the link stalled): fill a packet's worth again before playing, rather
            // than stutter from packet to packet
            if (take < n)
                _started = false;
            return n;
        }
    }
}
