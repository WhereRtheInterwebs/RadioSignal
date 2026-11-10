using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Dsp;
using RadioSignal.Hardware;

namespace RadioSignal.Remote
{
    /// <summary>
    /// Serves a local radio (the HackRF on the phone) to one desktop over TCP, as a remote probe. The desktop tunes
    /// it through <see cref="ProbeProtocol"/> requests; while receiving, the probe channelizes on its own CPU
    /// (<see cref="StreamingChannelizer"/>) and sends only the filtered channel plus a wideband spectrum
    /// (<see cref="FftProcessor"/>) every ~100 ms, so the network never carries the full sample rate.
    /// <para>
    /// One desktop at a time: a new connection replaces the current one (a desktop that restarted reconnects
    /// without waiting for a timeout). The RF amplifier is off whenever no stream is running, and a lost connection
    /// stops the stream. There is no authentication: run it on a network you trust.
    /// </para>
    /// </summary>
    public sealed class ProbeServer : IDisposable
    {
        /// <summary>Samples the probe channelizes per block: ~50 ms of signal, in whole 256 KB USB transfers.</summary>
        private const double BlockSeconds = 0.05;
        private const int TransferBytes = 256 * 1024;
        private const int SpectrumIntervalMs = 100;
        private const int SpectrumFftSize = 512;

        private readonly IRadioDevice _radio;
        private readonly Action<string> _log;
        private readonly object _sessionGate = new();
        private TcpListener? _listener;
        private Session? _session;
        private volatile bool _disposed;

        public ProbeServer(IRadioDevice radio, int port = ProbeProtocol.DefaultPort, Action<string>? log = null)
        {
            _radio = radio ?? throw new ArgumentNullException(nameof(radio));
            Port = port;
            _log = log ?? (m => Console.WriteLine($"[ProbeServer] {m}"));
        }

        /// <summary>The TCP port (after <see cref="Start"/>, the bound one, also when 0 asked for any free port).</summary>
        public int Port { get; private set; }

        /// <summary>The desktop currently connected, or null.</summary>
        public string? ClientEndPoint => _session?.Connection.RemoteEndPoint;

        public bool IsStreaming => _session?.IsStreaming ?? false;

        /// <summary>Bytes sent to the current desktop so far (0 when none is connected): what the network carried.</summary>
        public long BytesSent => _session?.Connection.BytesSent ?? 0;

        /// <summary>Raw sample bytes read from the radio in the current session: what full-bandwidth streaming would have sent.</summary>
        public long RadioBytesRead => _session?.RadioBytesRead ?? 0;

        /// <summary>Starts listening on every interface.</summary>
        public void Start()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _log($"Listening on port {Port}");
            _ = Task.Factory.StartNew(AcceptLoop, TaskCreationOptions.LongRunning);
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                Socket socket;
                try
                {
                    socket = _listener!.AcceptSocket();
                }
                catch when (_disposed)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log($"Accept failed: {ex.Message}");
                    continue;
                }

                var session = new Session(this, new ProbeConnection(socket));
                Session? previous;
                lock (_sessionGate)
                {
                    previous = _session;
                    _session = session;
                }
                if (previous != null)
                {
                    _log($"{session.Connection.RemoteEndPoint} replaces {previous.Connection.RemoteEndPoint}");
                    previous.Close();
                }
                _ = Task.Factory.StartNew(session.Run, TaskCreationOptions.LongRunning);
            }
        }

        private void SessionEnded(Session session)
        {
            lock (_sessionGate)
            {
                if (_session == session)
                    _session = null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _listener?.Stop(); } catch { }
            Session? session;
            lock (_sessionGate)
            {
                session = _session;
                _session = null;
            }
            session?.Close();
        }

        /// <summary>The channel the desktop asked for. Immutable: swapped whole, read by the pump once per block.</summary>
        private sealed record ChannelRequest(double OffsetHz, double BandwidthHz, int Decimation);

        private sealed class Session
        {
            private readonly ProbeServer _server;
            private readonly object _rxGate = new();
            private volatile ChannelRequest _channel = new(0, 200_000, 16);
            private double _carrierMHz;
            private IRadioRxStream? _rx;
            private Thread? _pump;
            private volatile bool _pumpStop;
            private volatile bool _closed;

            public Session(ProbeServer server, ProbeConnection connection)
            {
                _server = server;
                Connection = connection;
            }

            public ProbeConnection Connection { get; }

            public bool IsStreaming => _rx != null;

            private long _radioBytesRead;

            public long RadioBytesRead => Interlocked.Read(ref _radioBytesRead);

            private IRadioDevice Radio => _server._radio;

            public void Run()
            {
                string who = Connection.RemoteEndPoint;
                try
                {
                    if (!Handshake())
                        return;
                    _server._log($"{who} connected");
                    while (!_closed)
                    {
                        var (type, body) = Connection.Receive();
                        if (type == ProbeMessageType.Request)
                            HandleRequest(body);
                    }
                }
                catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException)
                {
                    // The desktop went away
                }
                catch (Exception ex)
                {
                    _server._log($"{who}: {ex.Message}");
                }
                finally
                {
                    Close();
                    _server.SessionEnded(this);
                    _server._log($"{who} disconnected");
                }
            }

            private bool Handshake()
            {
                var (type, body) = Connection.Receive();
                if (type != ProbeMessageType.ClientHello || body.Length < 6 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(body) != ProbeProtocol.Magic)
                {
                    _server._log($"{Connection.RemoteEndPoint}: not a RadioSignal probe client");
                    return false;
                }
                ushort version = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4));
                Connection.Send(ProbeMessageType.ServerHello, w =>
                {
                    w.Write(ProbeProtocol.Magic);
                    w.Write(ProbeProtocol.Version);
                    ProbeProtocol.WriteString(w, Radio.Name);
                    ProbeProtocol.WriteString(w, Radio.Description);
                    w.Write((byte)0); // sweep: not over the probe link yet
                    w.Write((byte)0); // transmit: not over the probe link yet
                });
                if (version != ProbeProtocol.Version)
                {
                    _server._log($"{Connection.RemoteEndPoint}: protocol version {version}, this probe speaks {ProbeProtocol.Version}");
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

                ProbeStatus status = ProbeStatus.Ok;
                string message = "";
                try
                {
                    Execute(op, a, b, c);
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

            private void Execute(ProbeOp op, double a, double b, int c)
            {
                switch (op)
                {
                    case ProbeOp.SetCarrierMHz:
                        Radio.CarrierFrequencyMHz = a;
                        Volatile.Write(ref _carrierMHz, a);
                        break;
                    case ProbeOp.SetSampleRateMHz:
                        Radio.SampleFrequencyMHz = a;
                        break;
                    case ProbeOp.SetFilterBandwidthMHz:
                        Radio.FilterBandwidthMHz = a;
                        break;
                    case ProbeOp.SetLnaDb:
                        Radio.LNAGainDb = a;
                        break;
                    case ProbeOp.SetVgaDb:
                        Radio.VGAGainDb = a;
                        break;
                    case ProbeOp.SetTxVgaDb:
                        Radio.TXVGAGainDb = a;
                        break;
                    case ProbeOp.SetAmp:
                        Radio.AMPEnable = c != 0;
                        break;
                    case ProbeOp.SetChannel:
                        if (!double.IsFinite(a) || !(b > 0) || c < 1)
                            throw new ArgumentOutOfRangeException(nameof(c), "Channel needs a finite offset, a positive bandwidth and decimation ≥ 1.");
                        _channel = new ChannelRequest(a, b, c);
                        break;
                    case ProbeOp.StartRx:
                        StartRx(c != 0);
                        break;
                    case ProbeOp.StopRx:
                        StopRx();
                        break;
                    default:
                        throw new NotSupportedException($"Unknown probe request {op}.");
                }
            }

            private void StartRx(bool enableAmp)
            {
                lock (_rxGate)
                {
                    StopRxLocked();
                    var rx = Radio.StartRx(enableAmp);
                    _rx = rx;
                    _pumpStop = false;
                    _pump = new Thread(() => Pump(rx)) { IsBackground = true, Name = "Probe RX pump", Priority = ThreadPriority.AboveNormal };
                    _pump.Start();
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
                        double rateMHz = Radio.SampleFrequencyMHz;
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
                            return;
                        }
                        if (_pumpStop)
                            break;
                        Interlocked.Add(ref _radioBytesRead, raw.Length);
                        // The HackRF's DC spike is removed here: the channel at the offset must not carry it
                        int n = ComplexF.ConvertFromHackRfBytes(raw, iq, removeDc: true);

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
                _server._log($"RX stopped: {ex.Message}");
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

            public void Close()
            {
                if (_closed)
                    return;
                _closed = true;
                StopRx();
                try { Radio.AMPEnable = false; } catch { }
                Connection.Dispose();
            }
        }
    }
}
