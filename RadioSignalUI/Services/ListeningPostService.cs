using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using RadioSignal;
using RadioSignal.ListeningPost;

namespace RadioSignalUI.Services;

/// <summary>
/// Runs the <see cref="ListeningPostEngine"/> for the whole server: on the radio (leased from
/// <see cref="RadioPipeline"/> for as long as it runs) or on simulated air, and hands its output to the browsers.
/// Pages get one packed <see cref="FrameReady"/> per 50 ms block (spectrum plus each station's waveform peaks);
/// audio sockets get the PCM of the stations they asked for.
/// <para>
/// The engine holds the radio, so nothing else can receive or transmit while it runs. Until radio access goes
/// through a priority service it therefore only runs while a Listening Post page is open
/// (<see cref="AddViewer"/> / <see cref="RemoveViewer"/>).
/// </para>
/// </summary>
public sealed class ListeningPostService : IDisposable
{
    /// <summary>Spectrum points sent to the browser (the engine's bins, reduced by taking the peak of each group).</summary>
    public const int SpectrumPoints = 1024;

    /// <summary>Waveform columns (a minimum and a maximum each) per station per block: 100 a second.</summary>
    public const int PeakColumnsPerBlock = 5;

    /// <summary>The spectrum is sent as one byte per point: dB = value / 3 − 40.</summary>
    public const float SpectrumByteOffsetDb = 40f, SpectrumByteScale = 3f;

    private const int BlockSamples = 1_000_000; // 50 ms at 20 MSPS

    /// <summary>One browser's audio connection: the stations it listens to and its outgoing frames.</summary>
    public sealed class AudioClient
    {
        private readonly ConcurrentDictionary<int, byte> _wanted = new();

        internal AudioClient()
        {
            // About a second of frames for a handful of stations; a stalled socket loses the oldest
            Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
        }

        internal Channel<byte[]> Frames { get; }

        /// <summary>Frames to send: a little-endian int32 station frequency in kHz, then 16-bit mono PCM at 48 kHz.</summary>
        public ChannelReader<byte[]> Reader => Frames.Reader;

        public void Listen(int frequencyKHz) => _wanted[frequencyKHz] = 1;

        public void Mute(int frequencyKHz) => _wanted.TryRemove(frequencyKHz, out _);

        internal bool Wants(int frequencyKHz) => _wanted.ContainsKey(frequencyKHz);

        internal bool WantsAny => !_wanted.IsEmpty;
    }

    private readonly RadioPipeline _radio;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<AudioClient, byte> _audioClients = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private RadioPipeline.RawRxLease? _lease;
    private int _viewers;
    private long _sequence;
    private double _simulatedLoad;
    private bool _simulated;

    // The frame being packed for the current block (engine thread only)
    private readonly MemoryStream _frame = new();
    private byte[] _spectrumBytes = Array.Empty<byte>();
    private int _frameStations;

    public ListeningPostService(RadioPipeline radio) => _radio = radio;

    public ListeningPostEngine? Engine { get; private set; }

    public bool IsRunning => _worker is { IsCompleted: false };

    /// <summary>Where the samples come from, for display: the radio's name or "Simulated air".</summary>
    public string SourceLabel { get; private set; } = "";

    /// <summary>What the service is doing or why it stopped, for display. Empty while all is well.</summary>
    public string Status { get; private set; } = "";

    /// <summary>Processing time as a fraction of air time: above 1.0 the engine cannot keep up.</summary>
    public double Load => _simulated ? Volatile.Read(ref _simulatedLoad) : Engine?.Load ?? 0;

    public long DroppedTransfers => Engine?.DroppedTransfers ?? 0;

    /// <summary>Raised (on any thread) when the running state, the status or the station list changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised on the engine thread once per block with the packed frame for <c>listeningPost.frame</c>: a version byte,
    /// uint16 point count and the spectrum bytes, then uint16 station count and per station uint32 kHz, a byte that
    /// is 1 while active, a byte column count and that many (min, max) signed-byte pairs.
    /// </summary>
    public event Action<byte[]>? FrameReady;

    public void AddViewer() => Interlocked.Increment(ref _viewers);

    /// <summary>The last page leaving stops the engine and frees the radio.</summary>
    public void RemoveViewer()
    {
        if (Interlocked.Decrement(ref _viewers) <= 0)
            _ = StopAsync();
    }

    public AudioClient AddAudioClient()
    {
        var client = new AudioClient();
        _audioClients[client] = 1;
        return client;
    }

    public void RemoveAudioClient(AudioClient client)
    {
        _audioClients.TryRemove(client, out _);
        client.Frames.Writer.TryComplete();
    }

    /// <summary>
    /// Starts listening: on the radio, or on simulated air when <paramref name="simulate"/> is set or no radio can
    /// deliver a raw stream. Does nothing while already running.
    /// </summary>
    public async Task StartAsync(bool simulate)
    {
        lock (_gate)
        {
            if (IsRunning)
                return;
            _cts = new CancellationTokenSource();
        }
        var token = _cts.Token;
        var options = new ListeningPostOptions();
        var engine = new ListeningPostEngine(options);
        engine.StationFound += _ => Changed?.Invoke();
        engine.SpectrumUpdated += () => PackSpectrum(engine);
        engine.AudioReady += OnAudio;
        engine.BlockProcessed += FinishFrame;
        Engine = engine;
        _sequence = 0;
        ResetFrame();

        RadioPipeline.RawRxLease? lease = null;
        if (!simulate)
        {
            Status = "Waiting for the radio…";
            Changed?.Invoke();
            try
            {
                // 20 MHz baseband filter: the band's edge channels sit at ±9.9 MHz
                lease = await _radio.OpenRawRxAsync(options.CenterFrequencyMHz, options.SampleRateMHz, 20.0, cancellationToken: token);
            }
            catch (OperationCanceledException)
            {
                Status = "";
                Changed?.Invoke();
                return;
            }
        }

        lock (_gate)
        {
            _lease = lease;
            _simulated = lease == null;
            SourceLabel = lease != null ? _radio.RadioName ?? "Radio" : "Simulated air";
            Status = lease != null ? "" : simulate ? "Preparing simulated air…" : "No radio available: preparing simulated air…";
            _worker = Task.Factory.StartNew(
                () =>
                {
                    if (lease != null)
                        RunRadio(engine, lease, token);
                    else
                        RunSimulated(engine, token);
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        Changed?.Invoke();
    }

    public async Task StopAsync()
    {
        Task? worker;
        lock (_gate)
        {
            _cts?.Cancel();
            worker = _worker;
            // Closing the stream is what wakes a reader blocked on the radio
            _lease?.Dispose();
            _lease = null;
        }
        if (worker != null)
        {
            try { await worker.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
        Changed?.Invoke();
    }

    private void RunRadio(ListeningPostEngine engine, RadioPipeline.RawRxLease lease, CancellationToken token)
    {
        try
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
            engine.Run(lease.Stream, token, BlockSamples);
            Status = "";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ListeningPost] Radio stream ended: {ex.Message}");
            Status = $"The radio stopped: {ex.Message}";
            if (!token.IsCancellationRequested)
                _radio.DisconnectHardware(ex.Message);
        }
        finally
        {
            lease.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_lease, lease))
                    _lease = null;
            }
            Changed?.Invoke();
        }
    }

    /// <summary>Ten stations, each holding one note, looped from one second of pre-computed air and paced to real time.</summary>
    private void RunSimulated(ListeningPostEngine engine, CancellationToken token)
    {
        try
        {
            (double MHz, double Amplitude, double ToneHz)[] plan =
            {
                (88.5, 14, 262), (90.7, 8, 294), (93.3, 22, 330), (94.9, 6, 349), (97.1, 26, 392),
                (99.5, 10, 440), (101.1, 18, 494), (103.7, 5, 523), (105.3, 12, 587), (107.9, 9, 659),
            };
            double rateHz = engine.Options.SampleRateMHz * 1e6;
            var air = new FmBandSynthesizer(rateHz, plan.Select(s =>
                new FmBandSynthesizer.Station((s.MHz - engine.Options.CenterFrequencyMHz) * 1e6, s.Amplitude, s.ToneHz)));
            // Every carrier and tone is a whole number of Hz, so one second of air loops without a seam
            int blocks = (int)Math.Round(rateHz / BlockSamples);
            var loop = new byte[blocks][];
            for (int b = 0; b < blocks && !token.IsCancellationRequested; b++)
            {
                loop[b] = new byte[BlockSamples * 2];
                air.Fill(loop[b]);
            }
            Status = "";
            Changed?.Invoke();

            double blockSeconds = BlockSamples / rateHz;
            var clock = Stopwatch.StartNew();
            long played = 0;
            while (!token.IsCancellationRequested)
            {
                double due = played * blockSeconds;
                double ahead = due - clock.Elapsed.TotalSeconds;
                if (ahead > 0.001)
                    Thread.Sleep(TimeSpan.FromSeconds(ahead));
                else if (ahead < -0.5)
                {
                    // Fell far behind (a debugger pause, a busy machine): start the clock again rather than race
                    clock.Restart();
                    played = 0;
                }

                long started = Stopwatch.GetTimestamp();
                engine.ProcessBlock(loop[played % blocks]);
                double load = Stopwatch.GetElapsedTime(started).TotalSeconds / blockSeconds;
                Volatile.Write(ref _simulatedLoad, _simulatedLoad == 0 ? load : _simulatedLoad + (load - _simulatedLoad) * 0.1);
                played++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ListeningPost] Simulated air stopped: {ex}");
            Status = $"Stopped: {ex.Message}";
        }
        finally
        {
            Changed?.Invoke();
        }
    }

    // ---- Frame packing (engine thread) ----

    private void ResetFrame()
    {
        _frame.SetLength(0);
        _frameStations = 0;
    }

    private void PackSpectrum(ListeningPostEngine engine)
    {
        var db = engine.SpectrumDb;
        if (_spectrumBytes.Length != SpectrumPoints)
            _spectrumBytes = new byte[SpectrumPoints];
        int group = Math.Max(1, db.Length / SpectrumPoints);
        for (int p = 0; p < SpectrumPoints; p++)
        {
            float peak = float.NegativeInfinity;
            for (int k = p * group, end = Math.Min(db.Length, k + group); k < end; k++)
                peak = MathF.Max(peak, db[k]);
            _spectrumBytes[p] = (byte)Math.Clamp((peak + SpectrumByteOffsetDb) * SpectrumByteScale, 0f, 255f);
        }
    }

    private void OnAudio(ListeningPostEngine.Station station, ReadOnlySpan<float> audio)
    {
        int khz = (int)Math.Round(station.FrequencyMHz * 1000);

        // Waveform peaks for the page
        Span<byte> entry = stackalloc byte[6 + 2 * PeakColumnsPerBlock];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)khz);
        entry[4] = station.Active ? (byte)1 : (byte)0;
        entry[5] = PeakColumnsPerBlock;
        for (int c = 0; c < PeakColumnsPerBlock; c++)
        {
            int from = audio.Length * c / PeakColumnsPerBlock, to = audio.Length * (c + 1) / PeakColumnsPerBlock;
            float min = 0f, max = 0f;
            for (int i = from; i < to; i++)
            {
                min = MathF.Min(min, audio[i]);
                max = MathF.Max(max, audio[i]);
            }
            entry[6 + 2 * c] = unchecked((byte)(sbyte)Math.Clamp(min * 127f, -127f, 127f));
            entry[7 + 2 * c] = unchecked((byte)(sbyte)Math.Clamp(max * 127f, -127f, 127f));
        }
        _frame.Write(entry);
        _frameStations++;

        // PCM for the browsers listening to this station
        byte[]? pcm = null;
        foreach (var client in _audioClients.Keys)
        {
            if (!client.Wants(khz))
                continue;
            if (pcm == null)
            {
                pcm = new byte[4 + 2 * audio.Length];
                BinaryPrimitives.WriteInt32LittleEndian(pcm, khz);
                for (int i = 0; i < audio.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(4 + 2 * i), (short)Math.Clamp(audio[i] * 32767f, -32767f, 32767f));
            }
            client.Frames.Writer.TryWrite(pcm);
        }
    }

    private void FinishFrame()
    {
        var handler = FrameReady;
        if (handler != null && _spectrumBytes.Length == SpectrumPoints)
        {
            var payload = new byte[1 + 2 + SpectrumPoints + 2 + (int)_frame.Length];
            payload[0] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1), SpectrumPoints);
            _spectrumBytes.CopyTo(payload, 3);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(3 + SpectrumPoints), (ushort)_frameStations);
            _frame.GetBuffer().AsSpan(0, (int)_frame.Length).CopyTo(payload.AsSpan(5 + SpectrumPoints));
            _sequence++;
            handler(payload);
        }
        ResetFrame();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _lease?.Dispose();
    }
}
