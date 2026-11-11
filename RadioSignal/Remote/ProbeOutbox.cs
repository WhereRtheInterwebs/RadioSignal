using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Capture;

namespace RadioSignal.Remote
{
    /// <summary>A recording staged on the phone, waiting to reach the desktop's Captures.</summary>
    public sealed record OutboxItem(string Id, string RequestedName, double CenterFrequencyMHz, double SampleRateMHz,
        long SizeBytes, long DroppedBytes, DateTime RecordedAtUtc, string? EndReason, string? Sha256 = null);

    /// <summary>Upload status: how much of a recording the desktop has.</summary>
    public sealed record ProbeUploadStatus(long Received, string? FileName = null);

    /// <summary>The last step of an upload: the whole file's hash and its sidecar.</summary>
    public sealed record ProbeUploadComplete(string Sha256, long Size, string RequestedName, string Sidecar);

    /// <summary>The desktop filed the recording in Captures under <see cref="FileName"/>.</summary>
    public sealed record ProbeUploadDone(string FileName);

    /// <summary>
    /// The phone's outbox: full-rate recordings the desktop asked for, which the probe link can't carry live (8 MSPS
    /// is 128 Mbit/s), staged on the phone and uploaded to the desktop's Captures when it isn't streaming from the
    /// phone. The phone only holds captures in transit: each is deleted once the desktop has confirmed it (whole file
    /// and SHA-256), so the desktop stays the one library.
    /// <para>
    /// Files: <c>{id}.cs8</c> (the HackRF's 8-bit samples, losslessly) with the recorder's <c>{id}.cs8.json</c>
    /// sidecar, and <c>{id}.outbox.json</c> (<see cref="OutboxItem"/>), written when the recording is complete.
    /// Uploads go in 8 MB chunks (under Cloudflare's 100 MB request limit) and resume where they stopped.
    /// </para>
    /// </summary>
    public sealed class ProbeOutbox
    {
        public const int ChunkBytes = 8 * 1024 * 1024;
        private const string ItemSuffix = ".outbox.json";

        private readonly object _gate = new();
        private readonly Action<string> _log;
        private RawCaptureRecorder? _recorder;
        private ActiveRecording? _active;
        private int _uploading;
        private long _uploadedBytes, _uploadTotalBytes;

        /// <param name="directory">Where recordings are staged (the app's private storage on the phone).</param>
        public ProbeOutbox(string directory, Action<string>? log = null)
        {
            Directory = directory;
            System.IO.Directory.CreateDirectory(directory);
            _log = log ?? (m => Console.WriteLine($"[ProbeOutbox] {m}"));
            CapBytes = () => HalfTheFreeSpace(directory) + StagedBytes;
            RecoverInterrupted();
        }

        public string Directory { get; }

        /// <summary>
        /// The most the outbox may hold, staged recordings plus the one in progress, read when a recording starts.
        /// The default is half the space that's free, on top of what's already staged.
        /// </summary>
        public Func<long> CapBytes { get; set; }

        /// <summary>Raised (on any thread) when a recording starts or ends, or an upload makes progress or finishes.</summary>
        public event Action? Changed;

        public bool IsRecording
        {
            get { lock (_gate) return _active != null; }
        }

        public bool IsUploading => Volatile.Read(ref _uploading) != 0;

        /// <summary>Bytes the desktop has of the recording being uploaded, and its size.</summary>
        public (long Done, long Total) UploadProgress => (Interlocked.Read(ref _uploadedBytes), Interlocked.Read(ref _uploadTotalBytes));

        /// <summary>The recordings waiting for upload, oldest first.</summary>
        public IReadOnlyList<OutboxItem> Items
        {
            get
            {
                var items = new List<OutboxItem>();
                foreach (string path in System.IO.Directory.EnumerateFiles(Directory, "*" + ItemSuffix))
                {
                    try
                    {
                        if (JsonSerializer.Deserialize(File.ReadAllText(path), ProbeJsonContext.Default.OutboxItem) is { } item &&
                            File.Exists(CapturePath(item.Id)))
                            items.Add(item);
                    }
                    catch (Exception ex) when (ex is IOException or JsonException)
                    {
                        // A damaged entry: skip it rather than block the queue
                    }
                }
                return items.OrderBy(i => i.RecordedAtUtc).ToList();
            }
        }

        /// <summary>Bytes on disk: the staged recordings and the one in progress.</summary>
        public long StagedBytes
        {
            get
            {
                long total = 0;
                foreach (string path in System.IO.Directory.EnumerateFiles(Directory, "*.cs8"))
                {
                    try { total += new FileInfo(path).Length; } catch (IOException) { }
                }
                return total;
            }
        }

        /// <summary>Half of the free space on the volume that holds <paramref name="directory"/>.</summary>
        public static long HalfTheFreeSpace(string directory)
        {
            try
            {
                return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace / 2;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private string CapturePath(string id) => Path.Combine(Directory, id + ".cs8");

        private string ItemPath(string id) => Path.Combine(Directory, id + ItemSuffix);

        private sealed record ActiveRecording(string Id, string RequestedName, double CenterMHz, double RateMHz, long RoomBytes);

        // ---- Recording (the probe session) -------------------------------------------------------------------------

        /// <summary>
        /// Starts recording the full-rate band at <paramref name="centerMHz"/> / <paramref name="rateMHz"/>. Returns its
        /// id. Throws <see cref="IOException"/> when the outbox is already at its cap, and
        /// <see cref="InvalidOperationException"/> when a recording is already running.
        /// </summary>
        internal string StartRecording(string requestedName, double centerMHz, double rateMHz)
        {
            string startedId;
            lock (_gate)
            {
                if (_active != null)
                    throw new InvalidOperationException("The probe is already recording.");
                long cap = CapBytes();
                long room = cap - StagedBytes;
                // At least a second of samples, or it isn't worth starting
                if (room < (long)(rateMHz * 2e6))
                    throw new IOException($"The phone's outbox is full ({StagedBytes / 1e9:0.0} GB staged, cap {cap / 1e9:0.0} GB). " +
                                          "Let it upload, or raise the cap in the probe app.");
                string id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
                var recorder = new RawCaptureRecorder();
                recorder.StartRecordingAsync(CapturePath(id), CaptureRecordingMode.FullRaw, centerMHz, rateMHz,
                    description: $"{centerMHz:F3} MHz @ {rateMHz:F2} MSPS (full rate, recorded on the probe)").GetAwaiter().GetResult();
                Interlocked.Exchange(ref _accepted, 0);
                _recorder = recorder;
                _active = new ActiveRecording(id, requestedName ?? "", centerMHz, rateMHz, room);
                _log($"Recording {id}: {centerMHz:F3} MHz at {rateMHz:0.##} MSPS, room for {room / 1e9:0.0} GB");
                startedId = id;
            }
            RaiseChanged();
            return startedId;
        }

        /// <summary>
        /// Adds the raw block; false when it doesn't fit the recording's room (the block isn't written: stop the
        /// recording then). Counts what was handed to the recorder, not what reached the disk, so the cap holds
        /// exactly however far the disk lags.
        /// </summary>
        internal bool Write(ReadOnlySpan<byte> raw)
        {
            var recorder = _recorder;
            var active = _active;
            if (recorder == null || active == null)
                return true;
            if (Interlocked.Read(ref _accepted) + raw.Length > active.RoomBytes)
                return false;
            recorder.WriteChunk(raw);
            Interlocked.Add(ref _accepted, raw.Length);
            return true;
        }

        private long _accepted;

        /// <summary>"bytes;droppedBytes;roomBytes" of the recording in progress, or "" when none.</summary>
        internal string Status
        {
            get
            {
                lock (_gate)
                    return _recorder != null && _active != null ? $"{_recorder.BytesRecorded};{_recorder.BytesDropped};{_active.RoomBytes}" : "";
            }
        }

        /// <summary>Ends the recording: staged for upload, or deleted with <paramref name="discard"/>. Returns (bytes, dropped).</summary>
        internal (long Bytes, long Dropped) StopRecording(bool discard, string? reason = null)
        {
            RawCaptureRecorder? recorder;
            ActiveRecording? active;
            lock (_gate)
            {
                recorder = _recorder;
                active = _active;
                _recorder = null;
                _active = null;
            }
            if (recorder == null || active == null)
                return (0, 0);
            long dropped = recorder.BytesDropped;
            if (discard)
            {
                recorder.CancelAndDiscardAsync().GetAwaiter().GetResult();
                _log($"Recording {active.Id} discarded");
                RaiseChanged();
                return (0, dropped);
            }
            var meta = recorder.StopRecordingAsync().GetAwaiter().GetResult();
            long bytes = new FileInfo(CapturePath(active.Id)).Length;
            var item = new OutboxItem(active.Id, active.RequestedName, active.CenterMHz, active.RateMHz, bytes, dropped,
                meta.CapturedAtUtc, reason);
            WriteItem(item);
            _log($"Recording {active.Id} staged: {bytes / 1e6:0} MB" + (dropped > 0 ? $", {dropped / 1e6:0.0} MB dropped (disk too slow)" : "") +
                 (reason != null ? $" ({reason})" : ""));
            RaiseChanged();
            return (bytes, dropped);
        }

        private void WriteItem(OutboxItem item)
        {
            string temp = ItemPath(item.Id) + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(item, ProbeJsonContext.Default.OutboxItem));
            File.Move(temp, ItemPath(item.Id), overwrite: true);
        }

        /// <summary>
        /// A recording cut off by the app dying has its samples but no entry: stage what's there (its sidecar may be
        /// missing too), so nothing recorded is lost.
        /// </summary>
        private void RecoverInterrupted()
        {
            foreach (string capture in System.IO.Directory.EnumerateFiles(Directory, "*.cs8"))
            {
                string id = Path.GetFileNameWithoutExtension(capture);
                if (File.Exists(ItemPath(id)))
                    continue;
                long bytes = new FileInfo(capture).Length;
                if (bytes == 0)
                {
                    File.Delete(capture);
                    continue;
                }
                var meta = CaptureManager.TryLoadMetadata(capture);
                double center = meta?.CenterFrequencyMHz ?? 0, rate = meta?.SampleRateMHz ?? 0;
                if (meta == null)
                {
                    // Without a sidecar the tuning is unknown; the desktop shows it as 0 MHz rather than guess
                    _log($"Recording {id} was interrupted before its sidecar was written");
                }
                WriteItem(new OutboxItem(id, "", center, rate, bytes, 0, File.GetLastWriteTimeUtc(capture), "interrupted (the app stopped)"));
            }
        }

        // ---- Uploading -----------------------------------------------------------------------------------------------

        /// <summary>
        /// Uploads staged recordings, oldest first, to <paramref name="desktop"/>, and deletes each once the desktop has
        /// confirmed it. Checks <paramref name="mayUpload"/> before every chunk (false while the desktop streams from
        /// the phone, so the live link keeps the bandwidth) and stops there; the next call resumes. Returns how many
        /// recordings were filed. Throws for an unreachable desktop or a refused upload, leaving the files in place.
        /// </summary>
        public async Task<int> UploadAsync(PairedDesktop desktop, Func<bool> mayUpload, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _uploading, 1) != 0)
                return 0;
            int filed = 0;
            try
            {
                using var handler = ProbeTrust.CreateHandler(desktop.KeyPin, desktop.IgnoreTrust);
                using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", desktop.DeviceToken);
                foreach (var listed in Items)
                {
                    if (!mayUpload() || cancellationToken.IsCancellationRequested)
                        break;
                    if (await UploadOneAsync(http, desktop, listed, mayUpload, cancellationToken).ConfigureAwait(false))
                        filed++;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _uploadedBytes, 0);
                Interlocked.Exchange(ref _uploadTotalBytes, 0);
                Volatile.Write(ref _uploading, 0);
                RaiseChanged();
            }
            return filed;
        }

        private async Task<bool> UploadOneAsync(HttpClient http, PairedDesktop desktop, OutboxItem item, Func<bool> mayUpload, CancellationToken ct)
        {
            string capture = CapturePath(item.Id);
            long size = new FileInfo(capture).Length;
            if (item.Sha256 == null)
            {
                // Hashed once (about a second per GB on a phone) and kept with the entry
                await using (var read = File.OpenRead(capture))
                    item = item with { Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(read, ct).ConfigureAwait(false)) };
                WriteItem(item);
            }
            Uri baseUri = ProbeAddress.HttpUri(desktop.Address, $"{ProbeAddress.OutboxPath}/{item.Id}");

            var status = await ReadStatusAsync(await http.GetAsync(baseUri, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            long received = status.Received;
            Interlocked.Exchange(ref _uploadTotalBytes, size);
            Interlocked.Exchange(ref _uploadedBytes, received);
            RaiseChanged();

            if (status.FileName == null)
            {
                byte[] chunk = new byte[ChunkBytes];
                await using var file = new FileStream(capture, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                while (received < size)
                {
                    if (!mayUpload() || ct.IsCancellationRequested)
                        return false;
                    file.Position = received;
                    int count = await file.ReadAsync(chunk.AsMemory(0, (int)Math.Min(ChunkBytes, size - received)), ct).ConfigureAwait(false);
                    using var content = new ByteArrayContent(chunk, 0, count);
                    using var put = await http.PutAsync(new Uri($"{baseUri}?offset={received}"), content, ct).ConfigureAwait(false);
                    // 409: the desktop has a different amount (an earlier attempt got further than we knew): carry on from there
                    if (put.StatusCode != HttpStatusCode.Conflict)
                        EnsureOk(put);
                    received = (await put.Content.ReadFromJsonAsync(ProbeJsonContext.Default.ProbeUploadStatus, ct).ConfigureAwait(false))!.Received;
                    Interlocked.Exchange(ref _uploadedBytes, received);
                    RaiseChanged();
                }

                string sidecarPath = capture + ".json";
                string sidecar = File.Exists(sidecarPath) ? await File.ReadAllTextAsync(sidecarPath, ct).ConfigureAwait(false) : "";
                using var complete = await http.PostAsJsonAsync(new Uri($"{baseUri}/complete"),
                    new ProbeUploadComplete(item.Sha256!, size, item.RequestedName, sidecar), ProbeJsonContext.Default.ProbeUploadComplete, ct).ConfigureAwait(false);
                EnsureOk(complete);
                var done = await complete.Content.ReadFromJsonAsync(ProbeJsonContext.Default.ProbeUploadDone, ct).ConfigureAwait(false);
                status = new ProbeUploadStatus(size, done?.FileName);
            }

            // The desktop has the whole file, checked: the phone's copy is no longer needed
            foreach (string path in new[] { capture, capture + ".json", ItemPath(item.Id) })
            {
                try { File.Delete(path); } catch (IOException) { }
            }
            _log($"Recording {item.Id} is in the desktop's Captures as {status.FileName}");
            RaiseChanged();
            return true;
        }

        private static async Task<ProbeUploadStatus> ReadStatusAsync(HttpResponseMessage response, CancellationToken ct)
        {
            using (response)
            {
                EnsureOk(response);
                return (await response.Content.ReadFromJsonAsync(ProbeJsonContext.Default.ProbeUploadStatus, ct).ConfigureAwait(false))!;
            }
        }

        private static void EnsureOk(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode)
                return;
            if (ProbePairingClient.IsUnpairedResponse((int)response.StatusCode, response.Headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase)))
                throw new ProbePairingException("The desktop no longer accepts this phone. Pair it again to upload the outbox.");
            throw new HttpRequestException($"The desktop refused the upload: HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch (Exception ex) { _log($"Changed handler: {ex.Message}"); }
        }
    }
}
