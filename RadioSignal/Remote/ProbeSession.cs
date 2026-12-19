using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;
using RadioSignal.ListeningPost;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The probe's side of one desktop connection, whichever side dialed (<see cref="ProbeServer"/> on the LAN,
    /// <see cref="ProbeUplink"/> to the desktop's HTTPS address). The desktop tunes the radio through
    /// <see cref="ProbeProtocol"/> requests; while receiving, the probe channelizes on its own CPU
    /// (<see cref="StreamingChannelizer"/>) and sends only the filtered channel plus a wideband spectrum
    /// (<see cref="FftProcessor"/>) every ~100 ms, so the network never carries the full sample rate.
    /// The RF amplifier is off whenever no stream is running, and a lost connection stops the stream.
    /// </summary>
    internal sealed class ProbeSession
    {
        /// <summary>Samples the probe channelizes per block: ~50 ms of signal, in whole 256 KB USB transfers.</summary>
        private const double BlockSeconds = 0.05;
        private const int TransferBytes = 256 * 1024;
        private const int SpectrumIntervalMs = 100;
        private const int SpectrumFftSize = 512;
        /// <summary>Packed band: air time between power spectra (the desktop searches the band about 4 times a second).</summary>
        private const double PackedPowerSeconds = 0.1;

        /// <summary>Packed band: air time between the pump's breakdown of where its time goes, in the phone's log.</summary>
        private const double ProfileSeconds = 5.0;

        /// <summary>
        /// Where the packed pump's time goes, as shares of air time: what it does on its own thread (the band split,
        /// packing for the wire) and the stations' stage, wall time and summed over the cores (demodulating, coding).
        /// </summary>
        private sealed class PumpProfile
        {
            public long Convert, Split, Stations, Wire;
            public double Air;

            /// <summary>The packer's forward-transform and extraction ticks when this profile started.</summary>
            public (long Forward, long Extract) StartTicks;

            public string Report(List<(PackedAudioEncoder Encoder, int Index)> jobs, (long Forward, long Extract) packerTicks)
            {
                long demod = 0, code = 0;
                int coding = 0;
                foreach (var (encoder, _) in jobs)
                {
                    var (d, c) = encoder.TakeTicks();
                    demod += d;
                    code += c;
                    if (encoder.Coding)
                        coding++;
                }
                string Share(long ticks) => (ticks / (double)Stopwatch.Frequency / Air).ToString("P0", System.Globalization.CultureInfo.InvariantCulture);
                long forward = packerTicks.Forward - StartTicks.Forward, extract = packerTicks.Extract - StartTicks.Extract;
                return $"Pump over {Air:F0} s: split {Share(Split)} on the pump thread (summed over cores: transforms {Share(forward)}," +
                    $" channel extraction {Share(extract)}); stations stage {Share(Stations + Wire)} (wire {Share(Wire)}) alongside it;" +
                    $" convert {Share(Convert)}. Stations summed over cores: demodulate {Share(demod)}, Opus {Share(code)}" +
                    $" for {coding} of {jobs.Count} coded; {Environment.ProcessorCount} cores";
            }
        }

        /// <summary>The packer's transform and extraction ticks, for the profile (the stations stage reads the pump's packer).</summary>
        private volatile Func<(long Forward, long Extract)> _packerTicks = () => (0, 0);

        /// <summary>How the packed band's split is spread (<see cref="BandPacker.ParallelismReport"/>), for the profile log.</summary>
        private volatile Func<string> _packerSplit = () => "";

        /// <summary>Packed band: wall time between <see cref="ProbeMessageType.PumpStatus"/> reports.</summary>
        private const double PumpStatusSeconds = 1.0;

        /// <summary>
        /// The radio's buffer for a packed band: ~1.6 s at 20 MSPS (the default 16 MB is 0.4 s), so a moment when the
        /// phone slows down (screen off, thermal limits) is absorbed instead of costing samples.
        /// </summary>
        private const int PackedRingBytes = 64 * 1024 * 1024;
        /// <summary>How often a sweep sends what it assembled: the desktop's display rate, give or take.</summary>
        private const int SweepUpdateIntervalMs = 100;
        /// <summary>Points in a sweep's display trace (the same as a local sweep's frame).</summary>
        private const int SweepDisplayPoints = 4096;

        private readonly IRadioDevice _radio;
        private readonly Action<string> _log;
        private readonly object _rxGate = new();
        private volatile ChannelRequest _channel = new(0, 200_000, 16);
        /// <summary>The channels the desktop wants packed (<see cref="ProbeOp.SetPackedChannels"/>). Swapped whole.</summary>
        private volatile IReadOnlyList<PackedChannelRequest> _packedChannels = Array.Empty<PackedChannelRequest>();

        /// <summary>The desktop's settings for the channels demodulated here (<see cref="ProbeOp.SetPackedAudioControls"/>). Swapped whole.</summary>
        private volatile Dictionary<int, StationControl> _audioControls = new();

        /// <summary>A channel the desktop hasn't sent settings for yet: squelched, unlisted, mono.</summary>
        private static readonly StationControl NoControl = new(AutoSquelch: true, Listed: false, StereoEnabled: false, StereoBlend: 0, DetectorActive: false);
        private double _carrierMHz;
        private IRadioRxStream? _rx;
        private Thread? _pump;
        private volatile bool _pumpStop;
        private volatile bool _closed;
        private long _radioBytesRead;

        private readonly ProbeOutbox? _outbox;
        /// <summary>This session started the outbox recording in progress (and stops it if the link ends).</summary>
        private volatile bool _recording;

        /// <summary>The transmission in progress (between StartTx and StopTx), if any.</summary>
        private volatile ProbeTransmitter? _tx;

        /// <summary>The desktop asked to clear the running sweep's max-hold: the sweep pump does it (the assembler is its own).</summary>
        private volatile bool _sweepResetRequested;

        public ProbeSession(IRadioDevice radio, ProbeConnection connection, Action<string> log, ProbeOutbox? outbox = null,
            Func<ProbeDeviceStatus?>? deviceStatus = null)
        {
            _radio = radio;
            Connection = connection;
            _log = log;
            _outbox = outbox;
            _deviceStatus = deviceStatus;
        }

        /// <summary>
        /// Called (on a pool thread, after the answer is sent) when the desktop says it revoked this probe
        /// (<see cref="ProbeOp.Revoked"/>): the owner forgets the pairing.
        /// </summary>
        public Action? Revoked { get; set; }

        /// <summary>Which of the probe's radios this session serves (0 = the first), sent in the hello.</summary>
        public int RadioIndex { get; init; }

        /// <summary>How many radios the probe serves, each on a link of its own (sent in the hello).</summary>
        public int RadioCount { get; init; } = 1;

        /// <summary>What the probe is (platform, version, what it can do), sent at the end of the hello; null sends none.</summary>
        public Func<ProbeAbout?>? About { get; init; }

        /// <summary>
        /// Where updates the desktop sends over this link go (<see cref="ProbeMessageType.UpdateQuery"/>); null on a probe
        /// that can't update (the messages are ignored).
        /// </summary>
        public IProbeUpdateTarget? UpdateTarget { get; init; }

        private ProbeUpdateHandler? _update;

        /// <summary>
        /// Answers setup frames the desktop sends over this link (<see cref="ProbeMessageType.SetupRequest"/>): the probe's
        /// <see cref="ProbeSetupServer.HandleAsync"/>. Null on a probe whose Wi-Fi can't be set (the frames are ignored).
        /// </summary>
        public Func<byte[], CancellationToken, Task<byte[]>>? Setup { get; init; }

        private async Task AnswerSetupAsync(byte[] frame)
        {
            try
            {
                byte[] reply = await Setup!(frame, CancellationToken.None).ConfigureAwait(false);
                if (!_closed)
                    Connection.Send(ProbeMessageType.SetupReply, null, reply);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // The link went while the probe worked on it (a Wi-Fi change can take it down)
            }
            catch (Exception ex)
            {
                _log($"Setup over the link: {ex.Message}");
            }
        }

        /// <summary>How often the probe's state goes to the desktop when it doesn't change.</summary>
        private static readonly TimeSpan DeviceStatusInterval = TimeSpan.FromSeconds(30);

        /// <summary>How often it is looked at, so a change (under-voltage starting) goes out within this.</summary>
        internal static TimeSpan DeviceStatusPoll { get; set; } = TimeSpan.FromSeconds(2);

        private readonly Func<ProbeDeviceStatus?>? _deviceStatus;
        private Timer? _statusTimer;
        private ProbeDeviceStatus? _statusSent;
        private DateTime _statusSentAt;
        private int _statusSending;

        /// <summary>
        /// Sends the probe's battery level and supply state when they changed or the interval is up (best effort: a
        /// failed send is the reader's business).
        /// </summary>
        private void SendDeviceStatus()
        {
            if (_closed || _deviceStatus == null || Interlocked.Exchange(ref _statusSending, 1) != 0)
                return;
            try
            {
                if (_deviceStatus() is not { } status)
                    return;
                if (_radio is ProbeRadioSlot { IsRadioPoweredDown: true } || _radio is RtlSdrDevice { IsPoweredDown: true })
                    status = status with { Power = status.Power | ProbePowerFlags.RadioPoweredDown };
                var now = DateTime.UtcNow;
                if (status == _statusSent && now - _statusSentAt < DeviceStatusInterval)
                    return;
                Connection.Send(ProbeMessageType.DeviceStatus, w => ProbeProtocol.WriteDeviceStatus(w, status, now));
                _statusSent = status;
                _statusSentAt = now;
            }
            catch
            {
                // The link is going, or the phone couldn't read its battery
            }
            finally
            {
                Volatile.Write(ref _statusSending, 0);
            }
        }

        /// <summary>The channel the desktop asked for. Immutable: swapped whole, read by the pump once per block.</summary>
        private sealed record ChannelRequest(double OffsetHz, double BandwidthHz, int Decimation);

        public ProbeConnection Connection { get; }

        public bool IsStreaming => _rx != null;

        /// <summary>Raw sample bytes read from the radio in this session: what full-bandwidth streaming would have sent.</summary>
        public long RadioBytesRead => Interlocked.Read(ref _radioBytesRead);

        /// <summary>True once the handshake succeeded (a desktop speaking this protocol version is on the other end).</summary>
        public bool HandshakeDone { get; private set; }

        /// <summary>Serves the connection until it ends; returns after closing it.</summary>
        public void Run()
        {
            string who = Connection.RemoteEndPoint;
            try
            {
                if (!Handshake())
                    return;
                HandshakeDone = true;
                _log($"{who} connected");
                if (_radio is ProbeRadioSlot slot)
                {
                    slot.Changed += OnRadioChanged;
                    // Changed between the hello and here: the desktop has the old radio
                    if (!ReferenceEquals(slot.Current, _helloRadio))
                        OnRadioChanged();
                }
                if (_deviceStatus != null)
                    _statusTimer = new Timer(_ => SendDeviceStatus(), null, TimeSpan.Zero, DeviceStatusPoll);
                while (!_closed)
                {
                    var (type, body) = Connection.Receive();
                    switch (type)
                    {
                        case ProbeMessageType.Request:
                            HandleRequest(body);
                            break;
                        case ProbeMessageType.TxData:
                            // Samples for a transmission that already ended here are dropped (the desktop got TxEnded)
                            _tx?.AcceptData(body);
                            break;
                        case ProbeMessageType.TxIdle:
                            if (body.Length >= 1)
                                _tx?.AcceptIdle(body[0] != 0);
                            break;
                        case ProbeMessageType.SetupRequest when Setup != null:
                            // Off the read loop: a Wi-Fi scan takes up to 15 s
                            _ = AnswerSetupAsync(body);
                            break;
                        case ProbeMessageType.UpdateQuery or ProbeMessageType.UpdateBegin or ProbeMessageType.UpdateData or ProbeMessageType.UpdateCommit
                            when UpdateTarget != null:
                            _update ??= new ProbeUpdateHandler(UpdateTarget, _log, who, (t, b) => Connection.Send(t, null, b));
                            try
                            {
                                _update.Handle(type, body); // out of order: it drops the bundle and says so; the link stays
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // The disk filled (a write failed): the link stays up for the radio (a lost link fails the next read)
                                _update.Abandon(ex.Message);
                            }
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException)
            {
                // The desktop went away
            }
            catch (Exception ex)
            {
                _log($"{who}: {ex.Message}");
            }
            finally
            {
                Close();
                _update?.Abandon("the link closed");
                if (HandshakeDone)
                    _log($"{who} disconnected");
            }
        }

        private bool Handshake()
        {
            var (type, body) = Connection.Receive();
            if (type != ProbeMessageType.ClientHello || body.Length < 6 ||
                BinaryPrimitives.ReadUInt32LittleEndian(body) != ProbeProtocol.Magic)
            {
                _log($"{Connection.RemoteEndPoint}: not a RadioSignal probe client");
                return false;
            }
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4));
            Connection.Send(ProbeMessageType.ServerHello, w =>
            {
                w.Write(ProbeProtocol.Magic);
                w.Write(ProbeProtocol.Version);
                ProbeProtocol.WriteString(w, _radio.Name);
                ProbeProtocol.WriteString(w, _radio.Description);
                w.Write((byte)0); // the legacy sweep flag (raw firmware blocks): desktops from before probe sweep would try and fail
                w.Write((byte)0); // the legacy transmit flag: desktops from before TX over the link would try and fail
                w.Write((byte)(_outbox != null ? 1 : 0)); // full-rate recording into the outbox
                w.Write((byte)1); // packed band (StartPackedRx)
                w.Write((byte)(_radio.SupportsTransmit ? 1 : 0)); // transmit over the link (StartTx / TxData)
                w.Write((byte)(_radio.SupportsSweep ? 1 : 0)); // sweep assembled on the probe (StartSweep / SweepUpdate)
                w.Write((byte)1); // ADS-B decoded on the probe (StartAdsbRx / AdsbBatch)
                w.Write((byte)1); // packed channels demodulated here and sent as Opus (SetPackedAudioControls)
                ProbeProtocol.WriteRadioCapabilities(w, _radio); // which radio this is, so an RTL-SDR isn't taken for a HackRF
                // Which of the probe's radios this link carries, of how many: a probe with a HackRF and an RTL-SDR runs one link each.
                // A link with no radio plugged in says "of 0", then how many links the probe has (an older desktop reads
                // that as one radio, whose streams fail)
                _helloRadio = ProbeRadioSlot.Unwrap(_radio);
                bool none = _helloRadio is ProbeNoRadio;
                w.Write((byte)Math.Clamp(RadioIndex, 0, 255));
                w.Write((byte)(none ? 0 : Math.Clamp(RadioCount, 1, 255)));
                if (none)
                    w.Write((byte)Math.Clamp(RadioCount, 1, 255));
                // What the probe is: after everything older desktops read, so they skip it
                ProbeAbout? about = null;
                try { about = About?.Invoke(); } catch (Exception ex) { _log($"About: {ex.Message}"); }
                if (about != null)
                    ProbeProtocol.WriteAbout(w, about);
            });
            if (version != ProbeProtocol.Version)
            {
                _log($"{Connection.RemoteEndPoint}: protocol version {version}, this probe speaks {ProbeProtocol.Version}");
                return false;
            }
            return true;
        }

        private void HandleRequest(byte[] body)
        {
            var span = body.AsSpan();
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(span);
            var op = (ProbeOp)span[4];
            double a = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(5));
            double b = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(13));
            int c = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(21));
            ReadOnlySpan<byte> rest = span.Slice(25);
            string text = rest.Length >= 2 ? ProbeProtocol.ReadString(ref rest) : "";

            ProbeStatus status = ProbeStatus.Ok;
            string message = "";
            try
            {
                message = Execute(op, a, b, c, text);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                status = ProbeStatus.OutOfRange;
                message = ex.Message;
            }
            catch (NotSupportedException ex)
            {
                status = ProbeStatus.Unsupported;
                message = ex.Message;
            }
            catch (Exception ex)
            {
                status = ProbeStatus.Failed;
                message = ex.Message;
            }
            Connection.Send(ProbeMessageType.Response, w =>
            {
                w.Write(id);
                w.Write((byte)status);
                ProbeProtocol.WriteString(w, message);
            });
        }

        /// <summary>Carries out a request; returns the response message (empty for most).</summary>
        private string Execute(ProbeOp op, double a, double b, int c, string text)
        {
            switch (op)
            {
                case ProbeOp.SetCarrierMHz:
                    _radio.CarrierFrequencyMHz = a;
                    Volatile.Write(ref _carrierMHz, a);
                    break;
                case ProbeOp.SetSampleRateMHz:
                    _radio.SampleFrequencyMHz = a;
                    break;
                case ProbeOp.SetFilterBandwidthMHz:
                    _radio.FilterBandwidthMHz = a;
                    break;
                case ProbeOp.SetLnaDb:
                    _radio.LNAGainDb = a;
                    break;
                case ProbeOp.SetVgaDb:
                    _radio.VGAGainDb = a;
                    break;
                case ProbeOp.SetTxVgaDb:
                    _radio.TXVGAGainDb = a;
                    break;
                case ProbeOp.SetAmp:
                    _radio.AMPEnable = c != 0;
                    break;
                case ProbeOp.SetChannel:
                    if (!double.IsFinite(a) || !(b > 0) || c < 1)
                        throw new ArgumentOutOfRangeException(nameof(c), "Channel needs a finite offset, a positive bandwidth and decimation ≥ 1.");
                    _channel = new ChannelRequest(a, b, c);
                    break;
                case ProbeOp.StartRx:
                    StartRx(c != 0, packedFftSize: 0);
                    break;
                case ProbeOp.StartPackedRx:
                {
                    int fftSize = (int)a;
                    if (fftSize < 256 || fftSize > 65536 || (fftSize & (fftSize - 1)) != 0)
                        throw new ArgumentOutOfRangeException(nameof(a), "The FFT size must be a power of two from 256 to 65536.");
                    _packedChannels = Array.Empty<PackedChannelRequest>();
                    _audioControls = new Dictionary<int, StationControl>();
                    StartRx(c != 0, fftSize);
                    break;
                }
                case ProbeOp.SetPackedChannels:
                    _packedChannels = PackedBlockCodec.ParseChannels(text);
                    break;
                case ProbeOp.SetPackedAudioControls:
                    _audioControls = PackedAudioControl.Parse(text);
                    break;
                case ProbeOp.StopRx:
                    StopRx();
                    break;
                case ProbeOp.StartRecording:
                {
                    var outbox = _outbox ?? throw new NotSupportedException("This probe has no outbox for full-rate recordings.");
                    string id = outbox.StartRecording(text, Volatile.Read(ref _carrierMHz), _radio.SampleFrequencyMHz);
                    _recording = true;
                    return id;
                }
                case ProbeOp.StopRecording:
                {
                    if (_outbox == null || !_recording)
                        return "0;0";
                    _recording = false;
                    var (bytes, dropped) = _outbox.StopRecording(discard: c != 0);
                    return $"{bytes};{dropped}";
                }
                case ProbeOp.RecordingStatus:
                    return _recording && _outbox != null ? _outbox.Status : "";
                case ProbeOp.StartTx:
                    StartTx(a, (long)b, c != 0);
                    break;
                case ProbeOp.StopTx:
                    return StopTx();
                case ProbeOp.StartSweep:
                    return StartSweep(a, b, c & 0xFFFF, (c & ProbeOpFlags.SweepAmpFlag) != 0);
                case ProbeOp.ResetSweepMaxHold:
                    _sweepResetRequested = true;
                    break;
                case ProbeOp.StartAdsbRx:
                {
                    var link = (RadioSignal.Adsb.AdsbLinks)(c & 0xFF);
                    if (link is not (RadioSignal.Adsb.AdsbLinks.Es1090 or RadioSignal.Adsb.AdsbLinks.Uat978))
                        throw new ArgumentOutOfRangeException(nameof(c), "ADS-B link must be 1090 (1) or UAT (2).");
                    bool amp = (c & ProbeOpFlags.AdsbAmpFlag) != 0;
                    lock (_rxGate)
                    {
                        StopRxLocked();
                        var rx = _radio.StartRx(amp);
                        _rx = rx;
                        _pumpStop = false;
                        _pump = new Thread(() => PumpAdsb(rx, link)) { IsBackground = true, Name = "Probe ADS-B pump", Priority = ThreadPriority.AboveNormal };
                        _pump.Start();
                    }
                    _log($"ADS-B {(link == RadioSignal.Adsb.AdsbLinks.Uat978 ? "978 UAT" : "1090")} decoding at {_radio.SampleFrequencyMHz:0.###} MSPS{(amp && _radio.Kind != RadioSignal.Radios.RadioKind.RtlSdr ? ", RF amp on" : "")}");
                    break;
                }
                case ProbeOp.Revoked:
                {
                    var revoked = Revoked ?? throw new NotSupportedException("This probe can't be unpaired over the link.");
                    _log("The desktop revoked this probe: forgetting it");
                    // After the answer goes out, so the desktop hears it before the link drops
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(200);
                        try { revoked(); } catch (Exception ex) { _log($"Forgetting the desktop failed: {ex.Message}"); }
                    });
                    break;
                }
                case ProbeOp.SetPowerDownWhenIdle:
                    if (_radio is ProbeRadioSlot powerSlot)
                        powerSlot.PowerDownWhenIdle = c != 0;
                    else if (_radio is RtlSdrDevice powerRtl)
                        powerRtl.PowerDownWhenIdle = c != 0;
                    _log($"Auto power-down {(c != 0 ? "enabled" : "disabled")} by the desktop");
                    break;
                default:
                    throw new NotSupportedException($"Unknown probe request {op}.");
            }
            return "";
        }

        /// <summary>Prepares a transmission: RX stops (one stream at a time), and samples from the desktop queue until the start threshold.</summary>
        private void StartTx(double sampleRateMHz, long startBytes, bool enableAmp)
        {
            if (!_radio.SupportsTransmit)
                throw new NotSupportedException($"{_radio.Name} can't transmit.");
            if (!(sampleRateMHz > 0))
                throw new ArgumentOutOfRangeException(nameof(sampleRateMHz), "TX needs a positive sample rate.");
            var previous = _tx;
            _tx = null;
            previous?.Abort();
            if (_recording)
                EndRecording("the desktop started a transmission");
            StopRx();
            _tx = new ProbeTransmitter(_radio, Connection, enableAmp, sampleRateMHz, startBytes, _log);
            _log($"TX started at {sampleRateMHz:0.##} MSPS{(enableAmp ? ", RF amp on" : "")}");
        }

        /// <summary>Sends what is queued and returns the radio to idle; answers once the last sample has left it.</summary>
        private string StopTx()
        {
            var tx = _tx;
            if (tx == null)
                return "0;";
            try
            {
                // At most the desktop's window (~1 s) plus the radio's ring is still to go out
                string status = tx.Finish(TimeSpan.FromSeconds(10));
                _log("TX done");
                return status;
            }
            finally
            {
                if (_tx == tx)
                    _tx = null;
            }
        }

        /// <summary>The outbox recording stops on the probe's side: keep what it has, and tell the desktop why.</summary>
        private void EndRecording(string reason)
        {
            if (_outbox == null || !_recording)
                return;
            _recording = false;
            _outbox.StopRecording(discard: false, reason);
            try { Connection.Send(ProbeMessageType.RecordingEnded, w => ProbeProtocol.WriteString(w, reason)); } catch { }
        }

        private void StartRx(bool enableAmp, int packedFftSize)
        {
            lock (_rxGate)
            {
                StopRxLocked();
                var rx = packedFftSize > 0 && ProbeRadioSlot.Unwrap(_radio) is HackRfDevice hackrf
                    ? hackrf.StartRx(enableAmp, PackedRingBytes)
                    : _radio.StartRx(enableAmp);
                _rx = rx;
                _pumpStop = false;
                ThreadStart run = packedFftSize > 0 ? () => PumpPacked(rx, packedFftSize) : () => Pump(rx);
                _pump = new Thread(run) { IsBackground = true, Name = "Probe RX pump", Priority = ThreadPriority.AboveNormal };
                _pump.Start();
            }
        }

        /// <summary>
        /// Starts the firmware sweep and a pump that assembles it here (<see cref="SweepPump"/>). Returns the range
        /// and FFT size as normalized: "startMHz;stopMHz;fftSize".
        /// </summary>
        private string StartSweep(double startMHz, double stopMHz, int fftSize, bool enableAmp)
        {
            if (!_radio.SupportsSweep)
                throw new NotSupportedException($"{_radio.Name} has no frequency sweep mode.");
            if (!double.IsFinite(startMHz) || !double.IsFinite(stopMHz) || stopMHz <= startMHz)
                throw new ArgumentOutOfRangeException(nameof(stopMHz), "The sweep needs a start below its stop.");
            var (start, stop) = SweepSpectrumAssembler.NormalizeRange(startMHz, stopMHz);
            int fft = SweepSpectrumAssembler.NormalizeFftSize(fftSize);

            // The outbox records RX samples: a sweep has none to give it
            if (_recording)
                EndRecording("the desktop started a sweep");
            lock (_rxGate)
            {
                StopRxLocked();
                _radio.SampleFrequencyMHz = SweepSpectrumAssembler.SweepSampleRateMHz;
                _radio.FilterBandwidthMHz = 15.0;
                // One block (8192 samples) per tuning, interleaved style, as hackrf_sweep does
                var config = new HackRfSweepConfig(
                    new[] { (start, stop) },
                    BytesPerTuning: SweepSpectrumAssembler.BytesPerBlock,
                    StepMHz: SweepSpectrumAssembler.TuneStepMHz,
                    OffsetMHz: SweepSpectrumAssembler.TuneOffsetMHz,
                    Interleaved: true);
                var rx = _radio.StartSweepRx(config, enableAmp);
                _rx = rx;
                _pumpStop = false;
                _sweepResetRequested = false;
                _pump = new Thread(() => SweepPump(rx, start, stop, fft)) { IsBackground = true, Name = "Probe sweep pump", Priority = ThreadPriority.AboveNormal };
                _pump.Start();
            }
            _log($"Sweep {start}-{stop} MHz, FFT {fft}{(enableAmp ? ", RF amp on" : "")}");
            return $"{start};{stop};{fft}";
        }

        /// <summary>
        /// Reads the sweep's firmware blocks and assembles them here, as the desktop would locally: FFT per block,
        /// passes, noise floor, max-hold, duty cycle and burst events. About ten times a second it sends what changed
        /// (<see cref="ProbeSweepUpdate"/>), so the link carries well under 1 Mbit/s instead of the ~105 Mbit/s of
        /// raw blocks. The hop analysis is the desktop's: only the passes' events cross the link for it.
        /// </summary>
        private void SweepPump(IRadioRxStream rx, int startMHz, int stopMHz, int fftSize)
        {
            var assembler = new SweepSpectrumAssembler(startMHz, stopMHz, fftSize, analyzeHops: false);
            var passes = new List<(long, DateTime, SweepEvent[])>();
            assembler.PassCompleted += (pass, time, events) => passes.Add((pass, time, events));
            // 16 firmware blocks = one 256 KiB libhackrf USB transfer
            var buffer = new byte[SweepSpectrumAssembler.BytesPerBlock * 16];
            var clock = Stopwatch.StartNew();

            try
            {
                while (!_pumpStop)
                {
                    try
                    {
                        rx.Read(buffer);
                    }
                    catch (Exception ex) when (!_pumpStop && !_closed)
                    {
                        RadioStreamFailed(rx, ex);
                        return;
                    }
                    if (_pumpStop)
                        break;
                    Interlocked.Add(ref _radioBytesRead, buffer.Length);
                    assembler.ProcessBuffer(buffer, DateTime.UtcNow);

                    if (_sweepResetRequested)
                    {
                        _sweepResetRequested = false;
                        assembler.ResetMaxHold();
                    }
                    if (clock.ElapsedMilliseconds < SweepUpdateIntervalMs)
                        continue;
                    var frame = assembler.TakeFrame("Probe sweep", SweepDisplayPoints);
                    if (frame == null)
                        continue;
                    clock.Restart();
                    var update = ProbeSweepUpdate.FromFrame(frame, assembler.FftSize, assembler.BinCount, SweepDisplayPoints,
                        new List<(long, DateTime, SweepEvent[])>(passes), rx.DroppedTransfers, rx.RingFill);
                    passes.Clear();
                    Connection.Send(ProbeMessageType.SweepUpdate, update.Write);
                }
            }
            catch (Exception) when (_pumpStop || _closed)
            {
                // Stopped on purpose, or the session is closing
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // Sending failed: the connection is gone, and the session's reader sees that too and closes
            }
            catch (Exception ex)
            {
                RadioStreamFailed(rx, ex);
            }
        }

        private void StopRx()
        {
            lock (_rxGate)
                StopRxLocked();
        }

        private void StopRxLocked()
        {
            var rx = _rx;
            var pump = _pump;
            _rx = null;
            _pump = null;
            if (rx == null)
                return;
            _pumpStop = true;
            // Disposing the stream ends a blocked Read and returns the radio to idle (amplifier off)
            try { rx.Dispose(); } catch { }
            if (pump != null && pump != Thread.CurrentThread)
                pump.Join(2000);
        }

        /// <summary>Reads ~50 ms blocks, channelizes them, and sends the channel plus a wideband spectrum every ~100 ms.</summary>
        private void Pump(IRadioRxStream rx)
        {
            var fft = new FftProcessor();
            StreamingChannelizer? channelizer = null;
            ChannelRequest? channelizerFor = null;
            double channelizerRateMHz = 0;
            byte[] raw = Array.Empty<byte>();
            var iq = Array.Empty<ComplexF>();
            var channel = Array.Empty<ComplexF>();
            var channelBytes = Array.Empty<byte>();
            var spectrumClock = Stopwatch.StartNew();
            bool firstSpectrum = true;

            try
            {
                while (!_pumpStop)
                {
                    if (!ReadBlock(rx, ref raw, ref iq, out int n, out double rateMHz))
                        return;

                    var request = _channel;
                    if (channelizer == null || request != channelizerFor || Math.Abs(rateMHz - channelizerRateMHz) > 1e-9)
                    {
                        if (channelizer != null && channelizerFor != null && Math.Abs(rateMHz - channelizerRateMHz) < 1e-9 &&
                            request.BandwidthHz == channelizerFor.BandwidthHz && request.Decimation == channelizerFor.Decimation)
                        {
                            channelizer.SetFrequencyOffset(request.OffsetHz); // retune keeps the filter history
                        }
                        else
                        {
                            channelizer = new StreamingChannelizer(rateMHz * 1e6, request.BandwidthHz, request.Decimation, request.OffsetHz);
                        }
                        channelizerFor = request;
                        channelizerRateMHz = rateMHz;
                    }

                    int maxOut = channelizer.MaxOutputCount(n);
                    if (channel.Length < maxOut)
                        channel = new ComplexF[maxOut];
                    int count = channelizer.Process(iq, 0, n, channel);
                    if (channelBytes.Length != count * 4)
                        channelBytes = new byte[count * 4];
                    EncodeCs16(channel.AsSpan(0, count), channelBytes);

                    double carrierMHz = Volatile.Read(ref _carrierMHz);
                    double channelRateMHz = rateMHz / request.Decimation;
                    double bandwidthKHz = Math.Min(request.BandwidthHz / 1000.0, channelRateMHz * 1000.0);
                    long dropped = rx.DroppedTransfers;
                    float fill = (float)rx.RingFill;
                    Connection.Send(ProbeMessageType.Channel, w =>
                    {
                        w.Write((byte)ProbeSampleFormat.Cs16);
                        w.Write(carrierMHz + request.OffsetHz / 1e6);
                        w.Write(channelRateMHz);
                        w.Write(bandwidthKHz);
                        w.Write(request.Decimation);
                        w.Write(dropped);
                        w.Write(fill);
                    }, channelBytes);

                    if (firstSpectrum || spectrumClock.ElapsedMilliseconds >= SpectrumIntervalMs)
                    {
                        firstSpectrum = false;
                        spectrumClock.Restart();
                        var spectrum = fft.ComputeSpectrum(iq.AsSpan(0, n), carrierMHz, rateMHz, SpectrumFftSize, maxSegments: 16);
                        Connection.Send(ProbeMessageType.Spectrum, w =>
                        {
                            w.Write(carrierMHz);
                            w.Write(rateMHz);
                            w.Write((ushort)spectrum.Length);
                            foreach (var p in spectrum)
                            {
                                w.Write((float)p.y);
                                w.Write((float)p.z);
                            }
                        });
                    }
                }
            }
            catch (Exception) when (_pumpStop || _closed)
            {
                // Stopped on purpose, or the session is closing
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // Sending failed: the connection is gone, and the session's reader sees that too and closes
            }
            catch (Exception ex)
            {
                // A DSP or configuration failure: report it like a radio failure rather than die silently
                RadioStreamFailed(rx, ex);
            }
        }

        /// <summary>
        /// Reads the next ~50 ms of the band, writes it to the outbox when recording, and converts it (DC removed).
        /// False when the pump is to stop: stopped on purpose, or the radio failed (reported).
        /// </summary>
        private bool ReadBlock(IRadioRxStream rx, ref byte[] raw, ref ComplexF[] iq, out int n, out double rateMHz) =>
            ReadBlock(rx, ref raw, ref iq, out n, out rateMHz, out _);

        /// <summary>As above; <paramref name="convertTicks"/> is the time spent converting the bytes to samples.</summary>
        private bool ReadBlock(IRadioRxStream rx, ref byte[] raw, ref ComplexF[] iq, out int n, out double rateMHz, out long convertTicks)
        {
            convertTicks = 0;
            n = 0;
            rateMHz = _radio.SampleFrequencyMHz;
            int blockBytes = Math.Max(1, (int)Math.Round(rateMHz * 1e6 * 2 * BlockSeconds / TransferBytes)) * TransferBytes;
            if (raw.Length != blockBytes)
            {
                raw = new byte[blockBytes];
                iq = new ComplexF[blockBytes / 2];
            }

            try
            {
                rx.Read(raw);
            }
            catch (Exception ex) when (!_pumpStop && !_closed)
            {
                RadioStreamFailed(rx, ex);
                return false;
            }
            if (_pumpStop)
                return false;
            Interlocked.Add(ref _radioBytesRead, raw.Length);
            // Full rate into the outbox, before anything else touches the block
            if (_recording && _outbox != null && !_outbox.Write(raw))
                EndRecording("the phone's outbox reached its storage cap");
            // The HackRF's DC spike is removed here: the channel at the offset must not carry it
            long converting = Stopwatch.GetTimestamp();
            n = ComplexF.ConvertFromHackRfBytes(raw, iq, removeDc: true);
            convertTicks = Stopwatch.GetTimestamp() - converting;
            return true;
        }

        /// <summary>
        /// After the channels change: one encoder per channel asked for as audio, kept for a channel that stayed the
        /// same (its demodulator and codec carry on without a break), and where each is in the block's list.
        /// </summary>
        internal static void UpdateEncoders(BandPacker packer, Dictionary<int, PackedAudioEncoder> encoders,
            List<(PackedAudioEncoder Encoder, int Index)> jobs) =>
            UpdateEncoders(packer.ChannelCount, packer.RequestAt, bins => packer.ChannelRateHz(bins), encoders, jobs);

        internal static void UpdateEncoders(PackedSnapshot block, Dictionary<int, PackedAudioEncoder> encoders,
            List<(PackedAudioEncoder Encoder, int Index)> jobs) =>
            UpdateEncoders(block.ChannelCount, block.RequestAt, bins => bins * block.InputSampleRateHz / block.FftSize, encoders, jobs);

        private static void UpdateEncoders(int count, Func<int, PackedChannelRequest> requestAt, Func<int, double> rateOf,
            Dictionary<int, PackedAudioEncoder> encoders, List<(PackedAudioEncoder Encoder, int Index)> jobs)
        {
            jobs.Clear();
            var kept = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var request = requestAt(i);
                if (request.Audio == null)
                    continue;
                if (!encoders.TryGetValue(request.Id, out var encoder) || encoder.Request != request)
                    encoders[request.Id] = encoder = new PackedAudioEncoder(request, rateOf(request.Bins));
                jobs.Add((encoder, i));
                kept.Add(request.Id);
            }
            foreach (int id in encoders.Keys.Where(id => !kept.Contains(id)).ToList())
                encoders.Remove(id);
        }

        /// <summary>
        /// Pieces each block's band split may be spread over (<see cref="BandPacker.PickParallelism"/> times it against one
        /// core on this machine and keeps the faster): more than the
        /// cores, so fast and slow cores (a phone has both) each take as many as they can.
        /// </summary>
        private static int SplitParallelism => Math.Max(1, Environment.ProcessorCount * 2);

        /// <summary>One block on its way from the split to the wire.</summary>
        private sealed class PumpJob
        {
            public readonly PackedSnapshot Block = new();
            public int InputSamples;
            public double RateHz;
            public long Dropped;
            public float RingFill;
            public double CarrierMHz;
            public long ReadTicks, ConvertTicks, SplitTicks;
            public bool ChannelsChanged;
        }

        /// <summary>
        /// The packed band, in two stages that overlap: this thread reads ~50 ms blocks and splits each with a
        /// <see cref="BandPacker"/> (spread over the cores), while a second thread takes the block before it, demodulates
        /// the channels asked for as audio (all at once, as Opus with their measurements, waveform and RDS groups) and
        /// queues one <see cref="ProbeMessageType.PackedBlock"/> with the band's power spectrum every ~100 ms. So the
        /// phone keeps up while either stage alone fits in real time, not only both together. Channels asked for as I/Q
        /// go as samples, demodulated on the desktop.
        /// </summary>
        private void PumpPacked(IRadioRxStream rx, int fftSize)
        {
            BandPacker? packer = null;
            IReadOnlyList<PackedChannelRequest>? applied = null;
            byte[] raw = Array.Empty<byte>();
            var iq = Array.Empty<ComplexF>();
            long samplesSincePower = 0;
            // Blocks go out on a thread of their own: a link that stalls must not stop the radio being read
            using var sender = new ProbeSendQueue(Connection);
            // Two blocks in flight: one being split here, one with the stations stage. Taking a free one waits when the
            // stations stage is behind, and the radio's buffer absorbs that.
            var free = new System.Collections.Concurrent.BlockingCollection<PumpJob>(2) { new PumpJob(), new PumpJob() };
            var ready = new System.Collections.Concurrent.BlockingCollection<PumpJob>(2);
            Exception? stageFailure = null;
            var stage = new Thread(() =>
            {
                try
                {
                    RunStationsStage(ready, free, sender);
                }
                catch (Exception ex)
                {
                    stageFailure = ex;
                    free.CompleteAdding();
                }
            }) { IsBackground = true, Name = "Probe stations", Priority = ThreadPriority.AboveNormal };
            stage.Start();
            long lastRead = Stopwatch.GetTimestamp();

            try
            {
                while (!_pumpStop)
                {
                    if (!ReadBlock(rx, ref raw, ref iq, out int n, out double rateMHz, out long convertTicks))
                        return;
                    long started = Stopwatch.GetTimestamp();
                    long readTicks = started - lastRead;

                    double rateHz = rateMHz * 1e6;
                    bool changed = false;
                    if (packer == null || Math.Abs(packer.InputSampleRateHz - rateHz) > 1e-3)
                    {
                        var created = packer = new BandPacker(rateHz, fftSize);
                        created.PickParallelism(SplitParallelism);
                        _packerTicks = () => created.Ticks;
                        _packerSplit = () => created.ParallelismReport;
                        applied = null;
                        samplesSincePower = 0;
                    }
                    var wanted = _packedChannels;
                    if (!ReferenceEquals(wanted, applied))
                    {
                        int refused = packer.SetChannels(wanted);
                        if (refused > 0)
                            _log($"Packed band: {refused} channel(s) left out (off the band's edge or malformed)");
                        applied = wanted;
                        changed = true;
                    }

                    packer.Process(iq.AsSpan(0, n));
                    samplesSincePower += n;
                    bool withPower = packer.Power.Count > 0 && samplesSincePower >= PackedPowerSeconds * rateHz;

                    PumpJob job;
                    try
                    {
                        job = free.Take();
                    }
                    catch (InvalidOperationException)
                    {
                        // The stations stage ended: a link that is gone ends the pump quietly, anything else is a failure
                        throw stageFailure is IOException or SocketException or ObjectDisposedException
                            ? new IOException("The probe link is gone.", stageFailure)
                            : new InvalidOperationException("The probe's stations stage failed.", stageFailure);
                    }
                    packer.Snapshot(withPower, job.Block);
                    if (withPower)
                    {
                        packer.Power.Clear();
                        samplesSincePower = 0;
                    }
                    job.InputSamples = n;
                    job.RateHz = rateHz;
                    job.Dropped = rx.DroppedTransfers;
                    job.RingFill = (float)rx.RingFill;
                    job.CarrierMHz = Volatile.Read(ref _carrierMHz);
                    job.ReadTicks = readTicks;
                    job.ConvertTicks = convertTicks;
                    job.ChannelsChanged = changed;
                    lastRead = Stopwatch.GetTimestamp();
                    job.SplitTicks = lastRead - started;
                    ready.Add(job);
                }
            }
            catch (Exception) when (_pumpStop || _closed)
            {
                // Stopped on purpose, or the session is closing
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // Sending failed: the connection is gone, and the session's reader sees that too and closes
            }
            catch (Exception ex)
            {
                RadioStreamFailed(rx, ex);
            }
            finally
            {
                ready.CompleteAdding();
                stage.Join(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// The second stage of <see cref="PumpPacked"/>: demodulates and codes each block's audio channels, packs the
        /// block for the wire and queues it, and reports how both stages keep up.
        /// </summary>
        private void RunStationsStage(System.Collections.Concurrent.BlockingCollection<PumpJob> ready,
            System.Collections.Concurrent.BlockingCollection<PumpJob> free, ProbeSendQueue sender)
        {
            var encoders = new Dictionary<int, PackedAudioEncoder>();
            var audioJobs = new List<(PackedAudioEncoder Encoder, int Index)>();
            PackedAudioReport[] reports = Array.Empty<PackedAudioReport>();
            byte[] body = Array.Empty<byte>();
            double load = 0, peakLoad = 0, lastRate = 0;
            bool codecLogged = false;
            var profile = new PumpProfile { StartTicks = _packerTicks() };
            long statusStarted = Stopwatch.GetTimestamp();

            foreach (var job in ready.GetConsumingEnumerable())
            {
                long started = Stopwatch.GetTimestamp();
                var block = job.Block;
                if (job.RateHz != lastRate)
                {
                    encoders.Clear();
                    lastRate = job.RateHz;
                    job.ChannelsChanged = true;
                }
                if (job.ChannelsChanged)
                {
                    UpdateEncoders(block, encoders, audioJobs);
                    reports = new PackedAudioReport[audioJobs.Count];
                    if (audioJobs.Count > 0 && !codecLogged)
                    {
                        _log($"Packed band: coding stations with {audioJobs[0].Encoder.CodecVersion}");
                        codecLogged = true;
                    }
                }
                if (audioJobs.Count > 0)
                {
                    // Stations share nothing, so they demodulate and code in parallel, as on the desktop
                    var controls = _audioControls;
                    Parallel.For(0, audioJobs.Count, j =>
                    {
                        var (encoder, index) = audioJobs[j];
                        var control = controls.TryGetValue(encoder.Request.Id, out var c) ? c : NoControl;
                        reports[j] = encoder.Process(block.OutputAt(index), control);
                    });
                }
                long wireStarted = Stopwatch.GetTimestamp();
                int length = PackedBlockCodec.Encode(block, job.Dropped, job.RingFill, job.CarrierMHz, job.InputSamples, ref body, reports);
                double airSeconds = job.InputSamples / job.RateHz;
                sender.Enqueue(ProbeMessageType.PackedBlock, body.AsSpan(0, length).ToArray(), airSeconds);
                long finished = Stopwatch.GetTimestamp();

                // The stages overlap, so the phone keeps up while the slower of the two fits in the block's air time
                double splitLoad = job.SplitTicks / (double)Stopwatch.Frequency / airSeconds;
                double stationsLoad = (finished - started) / (double)Stopwatch.Frequency / airSeconds;
                double blockLoad = Math.Max(splitLoad, stationsLoad);
                load = load == 0 ? blockLoad : load + (blockLoad - load) * 0.1;
                peakLoad = Math.Max(peakLoad, blockLoad);

                profile.Convert += job.ConvertTicks;
                profile.Split += job.SplitTicks;
                profile.Stations += wireStarted - started;
                profile.Wire += finished - wireStarted;
                profile.Air += airSeconds;
                free.Add(job);
                if (profile.Air >= ProfileSeconds)
                {
                    _log(profile.Report(audioJobs, _packerTicks()) + $"; split {_packerSplit()}");
                    profile = new PumpProfile { StartTicks = _packerTicks() };
                }

                double span = Stopwatch.GetElapsedTime(statusStarted).TotalSeconds;
                if (span >= PumpStatusSeconds)
                {
                    double busy = (double)sender.TakeBusyTicks() / Stopwatch.Frequency / span;
                    string codec = audioJobs.Count > 0 ? audioJobs[0].Encoder.CodecVersion : "";
                    var status = new ProbePumpStatus(load, peakLoad, Math.Min(1.0, busy), sender.QueuedSeconds, sender.DroppedBlocks, codec);
                    sender.Enqueue(ProbeMessageType.PumpStatus, ProbeSendQueue.EncodeStatus(status), 0);
                    peakLoad = 0;
                    statusStarted = Stopwatch.GetTimestamp();
                }
            }
        }

        /// <summary>
        /// ADS-B decoded here: reads ~50 ms blocks, runs the Mode S or UAT demodulator, and sends each block's
        /// messages (already checked and corrected) with its counts. The desktop gets what a local receiver would,
        /// minus the samples.
        /// <para>
        /// Mode S replies to radar (DF4/5/20/21) carry their address only in their parity. They are accepted here for
        /// addresses this probe heard in an all-call or extended squitter in the last minute. The desktop's tracker
        /// then keeps only those it also knows.
        /// </para>
        /// </summary>
        private void PumpAdsb(IRadioRxStream rx, RadioSignal.Adsb.AdsbLinks link)
        {
            double rateHz = _radio.SampleFrequencyMHz * 1e6;
            int blockBytes = Math.Max(1, (int)Math.Round(rateHz * 2 * BlockSeconds / TransferBytes)) * TransferBytes;
            var raw = new byte[blockBytes];
            var batch = new List<RadioSignal.Adsb.ModeSMessage>();
            var heard = new Dictionary<uint, double>();
            RadioSignal.Adsb.ModeSDemodulator? es = null;
            RadioSignal.Adsb.UatDemodulator? uat = null;
            RadioSignal.Adsb.ModeSDemodulatorStats stats;
            double now = 0;
            if (link == RadioSignal.Adsb.AdsbLinks.Uat978)
            {
                uat = new RadioSignal.Adsb.UatDemodulator(rateHz);
                stats = uat.Stats;
            }
            else
            {
                es = new RadioSignal.Adsb.ModeSDemodulator(rateHz)
                {
                    IsKnownAddress = a => heard.TryGetValue(a, out double t) && now - t < 60,
                };
                stats = es.Stats;
            }

            try
            {
                while (!_pumpStop)
                {
                    try
                    {
                        rx.Read(raw);
                    }
                    catch (Exception ex) when (!_pumpStop && !_closed)
                    {
                        RadioStreamFailed(rx, ex);
                        return;
                    }
                    if (_pumpStop)
                        break;
                    Interlocked.Add(ref _radioBytesRead, raw.Length);
                    if (_recording && _outbox != null && !_outbox.Write(raw))
                        EndRecording("the phone's outbox reached its storage cap");

                    long samples = stats.Samples, clipped = stats.ClippedSamples, syncs = stats.Preambles;
                    batch.Clear();
                    if (uat != null) uat.Process(raw, batch.Add);
                    else es!.Process(raw, batch.Add);
                    now = stats.Samples / rateHz;
                    foreach (var m in batch)
                        if (m.Df is 11 or 17 or 18 && !m.AddressFromParity)
                            heard[m.Address] = now;
                    if (heard.Count > 2000)
                    {
                        foreach (var key in new List<uint>(heard.Keys))
                            if (now - heard[key] > 60) heard.Remove(key);
                    }

                    var body = RadioSignal.Adsb.AdsbBatchCodec.Encode(new RadioSignal.Adsb.AdsbBatch(link, now, batch,
                        stats.Samples - samples, stats.ClippedSamples - clipped, stats.Preambles - syncs, stats.NoiseFloorDb, rx.DroppedTransfers));
                    Connection.Send(ProbeMessageType.AdsbBatch, null, body);
                }
            }
            catch (Exception) when (_pumpStop || _closed)
            {
                // Stopped on purpose, or the session is closing
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // Sending failed: the connection is gone, and the session's reader sees that too and closes
            }
            catch (Exception ex)
            {
                RadioStreamFailed(rx, ex);
            }
        }

        /// <summary>Channel samples as <see cref="ProbeSampleFormat.Cs16"/>: little-endian int16 pairs, 128 per 8-bit step.</summary>
        private static void EncodeCs16(ReadOnlySpan<ComplexF> samples, Span<byte> destination)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(4 * i), ToCs16(samples[i].Real));
                BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(4 * i + 2), ToCs16(samples[i].Imag));
            }
        }

        private static short ToCs16(float v) =>
            (short)Math.Clamp(MathF.Round(v * ProbeSampleScale.Cs16Scale), -short.MaxValue, short.MaxValue);

        /// <summary>The radio's stream failed (e.g. unplugged): tell the desktop and release the stream.</summary>
        private void RadioStreamFailed(IRadioRxStream rx, Exception ex)
        {
            _log($"RX stopped: {ex.Message}");
            try { Connection.Send(ProbeMessageType.RxEnded, w => ProbeProtocol.WriteString(w, ex.Message)); } catch { }
            lock (_rxGate)
            {
                if (_rx == rx)
                {
                    _rx = null;
                    _pump = null;
                    try { rx.Dispose(); } catch { }
                }
            }
        }

        /// <summary>The radio the hello described (the slot's radio at the time, for a <see cref="ProbeRadioSlot"/>).</summary>
        private IRadioDevice? _helloRadio;

        private readonly object _radioChangeGate = new();

        /// <summary>
        /// The probe's radio was unplugged, or one was plugged in, behind this link (<see cref="ProbeRadioSlot.Changed"/>):
        /// tells the desktop which radio the link carries now, then stops whatever ran on the old radio. Runs on the
        /// thread that swapped the radio, before it closes the old one.
        /// </summary>
        private void OnRadioChanged()
        {
            if (_closed || _radio is not ProbeRadioSlot slot)
                return;
            lock (_radioChangeGate)
            {
                var tx = _tx;
                _tx = null;
                tx?.Abort();
                lock (_rxGate)
                {
                    // The desktop hears first: stopping a stream on a radio that was just unplugged can take a while.
                    // Under the RX lock, so a stream the desktop starts on the new radio waits for the old one to stop.
                    var radio = slot.Current;
                    if (!ReferenceEquals(radio, _helloRadio))
                        SendRadioChanged(radio);
                    StopRxLocked();
                }
                EndRecording("the probe's radio was unplugged");
            }
        }

        /// <summary>Tells the desktop which radio the link carries now.</summary>
        private void SendRadioChanged(IRadioDevice radio)
        {
            _helloRadio = radio;
            bool none = radio is ProbeNoRadio;
            _log(none ? "The radio was unplugged: the link stays up without it" : $"{radio.Name} serves this link now");
            try
            {
                Connection.Send(ProbeMessageType.RadioChanged, w =>
                {
                    ProbeProtocol.WriteString(w, radio.Name);
                    ProbeProtocol.WriteString(w, radio.Description);
                    w.Write((byte)(radio.SupportsTransmit ? 1 : 0));
                    w.Write((byte)(radio.SupportsSweep ? 1 : 0));
                    ProbeProtocol.WriteRadioCapabilities(w, radio);
                    w.Write((byte)Math.Clamp(RadioIndex, 0, 255));
                    w.Write((byte)Math.Clamp(RadioCount, 1, 255));
                    w.Write((byte)(none ? 0 : 1));
                });
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // The link is going anyway
            }
        }

        public void Close()
        {
            if (_closed)
                return;
            _closed = true;
            if (_radio is ProbeRadioSlot slot)
                slot.Changed -= OnRadioChanged;
            _statusTimer?.Dispose();
            // The desktop is gone mid-transmission: stop at once rather than radiate what it queued
            var tx = _tx;
            _tx = null;
            tx?.Abort();
            StopRx();
            // The desktop is gone mid-recording: what was recorded is still worth uploading
            if (_recording && _outbox != null)
            {
                _recording = false;
                try { _outbox.StopRecording(discard: false, "the link to the desktop closed"); } catch (Exception ex) { _log($"Outbox: {ex.Message}"); }
            }
            try { _radio.AMPEnable = false; } catch { }
            Connection.Dispose();
        }
    }
}
