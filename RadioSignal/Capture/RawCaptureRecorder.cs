using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace RadioSignal.Capture
{
    public enum CaptureRecordingMode
    {
        FullRaw,
        FilteredChannel
    }

    /// <summary>
    /// Thread-safe, zero-allocation asynchronous direct-to-disk streaming raw I/Q recorder.
    /// Uses a bounded producer-consumer channel and pooled buffers so disk writes never block
    /// real-time RF acquisition loops.
    /// </summary>
    public sealed class RawCaptureRecorder : IAsyncDisposable
    {
        private readonly record struct BufferBlock(byte[] Array, int Length);

        private Channel<BufferBlock>? _channel;
        private Task? _writeTask;
        private FileStream? _fileStream;
        private CancellationTokenSource? _cts;
        private Stopwatch _stopwatch = new();

        private long _bytesRecorded;
        private string? _currentFilePath;
        private double _centerFrequencyMHz;
        private double _sampleRateMHz;
        private string _description = string.Empty;
        private CaptureRecordingMode _mode = CaptureRecordingMode.FullRaw;
        private CaptureDsoSettings? _tuning;

        public bool IsRecording { get; private set; }
        public CaptureRecordingMode Mode => _mode;
        public string? CurrentFilePath => _currentFilePath;
        public double CenterFrequencyMHz => _centerFrequencyMHz;
        public double SampleRateMHz => _sampleRateMHz;

        public TimeSpan Elapsed => _stopwatch.Elapsed;
        public long BytesRecorded => Interlocked.Read(ref _bytesRecorded);

        /// <summary>Bytes dropped because the disk fell behind (the write queue was full): gaps in the file.</summary>
        public long BytesDropped => Interlocked.Read(ref _bytesDropped);

        private long _bytesDropped;
        public long SamplesRecorded => BytesRecorded / 2;

        public double DataRateMBps
        {
            get
            {
                double sec = _stopwatch.Elapsed.TotalSeconds;
                if (sec <= 0.05) return 0;
                return Math.Round((BytesRecorded / (1024.0 * 1024.0)) / sec, 2);
            }
        }

        public async Task StartRecordingAsync(
            string targetFilePath,
            CaptureRecordingMode mode,
            double centerFrequencyMHz,
            double sampleRateMHz,
            string? description = null,
            CaptureDsoSettings? tuning = null)
        {
            if (IsRecording)
                throw new InvalidOperationException("Recording is already in progress.");

            _tuning = tuning;

            string? dir = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _currentFilePath = targetFilePath;
            _mode = mode;
            _centerFrequencyMHz = centerFrequencyMHz;
            _sampleRateMHz = sampleRateMHz;
            _description = description ?? $"{centerFrequencyMHz:F3} MHz @ {sampleRateMHz:F2} MSPS ({mode})";
            _bytesRecorded = 0;
            _bytesDropped = 0;

            // 128KB OS write buffer with async I/O and FileShare.ReadWrite for live DVR timeshift seeking
            _fileStream = new FileStream(
                targetFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            // Bounded channel to prevent unbounded memory growth if disk slows down
            var channelOptions = new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            };
            _channel = Channel.CreateBounded<BufferBlock>(channelOptions);

            _cts = new CancellationTokenSource();
            _stopwatch.Restart();
            IsRecording = true;

            _writeTask = Task.Run(() => ProcessWriteQueueAsync(_channel.Reader, _fileStream, _cts.Token));
            await Task.CompletedTask;
        }

        /// <summary>
        /// Fast-path producer: rents a buffer, copies chunk, and posts to channel without blocking.
        /// </summary>
        public void WriteChunk(ReadOnlySpan<byte> chunk)
        {
            if (!IsRecording || _channel == null || chunk.Length == 0)
                return;

            byte[] rented = ArrayPool<byte>.Shared.Rent(chunk.Length);
            chunk.CopyTo(rented);

            var block = new BufferBlock(rented, chunk.Length);
            if (!_channel.Writer.TryWrite(block))
            {
                // Fallback to synchronous write or bounded wait if queue is full
                ValueTask<bool> vt = _channel.Writer.WaitToWriteAsync();
                if (vt.IsCompletedSuccessfully && vt.Result)
                {
                    _channel.Writer.TryWrite(block);
                }
                else
                {
                    // If buffer is saturated, drop block to protect real-time RF loop
                    ArrayPool<byte>.Shared.Return(rented);
                    Interlocked.Add(ref _bytesDropped, chunk.Length);
                }
            }
        }

        private async Task ProcessWriteQueueAsync(
            ChannelReader<BufferBlock> reader,
            FileStream stream,
            CancellationToken ct)
        {
            try
            {
                while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var block))
                    {
                        try
                        {
                            await stream.WriteAsync(block.Array.AsMemory(0, block.Length), ct).ConfigureAwait(false);
                            Interlocked.Add(ref _bytesRecorded, block.Length);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(block.Array);
                        }
                    }
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation on stop or discard
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RawCaptureRecorder Error] {ex.Message}");
            }
        }

        public async Task<CaptureMetadata> StopRecordingAsync()
        {
            if (!IsRecording)
                throw new InvalidOperationException("Not currently recording.");

            IsRecording = false;
            _stopwatch.Stop();

            if (_channel != null)
                _channel.Writer.TryComplete();

            if (_writeTask != null)
            {
                try
                {
                    await _writeTask.ConfigureAwait(false);
                }
                catch (Exception) { }
            }

            if (_fileStream != null)
            {
                await _fileStream.FlushAsync().ConfigureAwait(false);
                await _fileStream.DisposeAsync().ConfigureAwait(false);
                _fileStream = null;
            }

            _cts?.Dispose();
            _cts = null;

            string filePath = _currentFilePath ?? string.Empty;
            string metaPath = filePath + ".json";

            var meta = new CaptureMetadata
            {
                FileName = Path.GetFileName(filePath),
                CenterFrequencyMHz = _centerFrequencyMHz,
                SampleRateMHz = _sampleRateMHz,
                SampleCount = (int)(BytesRecorded / 2),
                CapturedAtUtc = DateTime.UtcNow,
                Description = _description,
                Tuning = _tuning
            };

            // Source-generated: the same JSON as reflection gives, and it also works in the trimmed Android app
            await File.WriteAllTextAsync(
                metaPath,
                JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata)).ConfigureAwait(false);

            return meta;
        }

        public async Task CancelAndDiscardAsync()
        {
            if (!IsRecording && _fileStream == null)
                return;

            IsRecording = false;
            _stopwatch.Stop();
            _cts?.Cancel();

            if (_channel != null)
                _channel.Writer.TryComplete();

            if (_writeTask != null)
            {
                try
                {
                    await _writeTask.ConfigureAwait(false);
                }
                catch (Exception) { }
            }

            if (_fileStream != null)
            {
                await _fileStream.DisposeAsync().ConfigureAwait(false);
                _fileStream = null;
            }

            _cts?.Dispose();
            _cts = null;

            if (!string.IsNullOrEmpty(_currentFilePath) && File.Exists(_currentFilePath))
            {
                try { File.Delete(_currentFilePath); } catch { }
                string meta = _currentFilePath + ".json";
                if (File.Exists(meta))
                {
                    try { File.Delete(meta); } catch { }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (IsRecording)
            {
                await CancelAndDiscardAsync().ConfigureAwait(false);
            }
        }
    }
}
