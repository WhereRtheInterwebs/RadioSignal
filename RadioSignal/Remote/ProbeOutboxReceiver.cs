using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal.Capture;

namespace RadioSignal.Remote
{
    /// <summary>
    /// The desktop's side of outbox uploads (<see cref="ProbeOutbox"/>): chunks arrive in order into a partial file
    /// under <c>Captures/.incoming</c>, and on completion the whole file's size and SHA-256 are checked before it
    /// moves into Captures with its sidecar. Each upload is per paired phone and per recording id; a finished one
    /// leaves a small record, so a phone that didn't hear the answer and asks again gets the same file name.
    /// </summary>
    public sealed partial class ProbeOutboxReceiver
    {
        /// <summary>Largest chunk accepted (the phone sends <see cref="ProbeOutbox.ChunkBytes"/>).</summary>
        public const int MaxChunkBytes = 16 * 1024 * 1024;

        private readonly string _capturesDirectory;
        private readonly string _incomingDirectory;
        private readonly object _gate = new();

        /// <param name="capturesDirectory">Where finished recordings go (the desktop's Captures).</param>
        public ProbeOutboxReceiver(string capturesDirectory)
        {
            _capturesDirectory = capturesDirectory;
            _incomingDirectory = Path.Combine(capturesDirectory, ".incoming");
        }

        /// <summary>Raised with the capture's full path when a recording from a phone has been filed.</summary>
        public event Action<string>? CaptureArrived;

        [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
        private static partial Regex IdPattern();

        public static bool IsValidId(string id) => IdPattern().IsMatch(id ?? "");

        private string PartPath(string deviceId, string id) => Path.Combine(_incomingDirectory, $"{Key(deviceId)}_{id}.part");

        private string DonePath(string deviceId, string id) => Path.Combine(_incomingDirectory, $"{Key(deviceId)}_{id}.done");

        /// <summary>Device ids come from pairing; hashed here so any id is safe in a file name.</summary>
        private static string Key(string deviceId) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(deviceId)))[..16];

        /// <summary>How much of the recording the desktop has, and its file name once filed.</summary>
        public ProbeUploadStatus Status(string deviceId, string id)
        {
            lock (_gate)
            {
                if (File.Exists(DonePath(deviceId, id)))
                    return new ProbeUploadStatus(0, File.ReadAllText(DonePath(deviceId, id)));
                string part = PartPath(deviceId, id);
                return new ProbeUploadStatus(File.Exists(part) ? new FileInfo(part).Length : 0);
            }
        }

        /// <summary>
        /// Appends a chunk at <paramref name="offset"/>. Returns (true, new length) when it was the next chunk, or
        /// (false, current length) when the offset doesn't match what the desktop has (the phone then carries on
        /// from there). Throws <see cref="InvalidDataException"/> for a chunk over <see cref="MaxChunkBytes"/>.
        /// </summary>
        public async Task<(bool Accepted, long Length)> AppendAsync(string deviceId, string id, long offset, Stream body, CancellationToken ct = default)
        {
            Directory.CreateDirectory(_incomingDirectory);
            string part = PartPath(deviceId, id);
            // One writer per recording: a phone retrying while its earlier request still runs waits its turn
            using var _ = await LockFile(part, ct).ConfigureAwait(false);
            long length = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (offset != length)
                return (false, length);
            await using var file = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
            byte[] buffer = new byte[1 << 16];
            long written = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                written += read;
                if (written > MaxChunkBytes)
                {
                    file.SetLength(length); // undo the partial chunk
                    throw new InvalidDataException($"An upload chunk may be at most {MaxChunkBytes / (1024 * 1024)} MB.");
                }
                await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            return (true, length + written);
        }

        /// <summary>
        /// Checks the whole file and files it in Captures, named from the desktop's requested name (or its frequency
        /// and rate) and the time. Returns the capture's file name. Throws <see cref="InvalidDataException"/> when the
        /// size or hash doesn't match (the partial file is deleted, so the phone sends it again).
        /// </summary>
        public async Task<string> CompleteAsync(string deviceId, string id, ProbeUploadComplete complete, CancellationToken ct = default)
        {
            string part = PartPath(deviceId, id), done = DonePath(deviceId, id);
            using var _ = await LockFile(part, ct).ConfigureAwait(false);
            if (File.Exists(done))
                return await File.ReadAllTextAsync(done, ct).ConfigureAwait(false);
            if (!File.Exists(part))
                throw new InvalidDataException("Nothing of this recording has arrived.");

            long size = new FileInfo(part).Length;
            string hash;
            await using (var read = File.OpenRead(part))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(read, ct).ConfigureAwait(false));
            if (size != complete.Size || !hash.Equals(complete.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidDataException($"The recording arrived damaged ({size} of {complete.Size} bytes, hash {(hash == complete.Sha256 ? "matches" : "differs")}): it will be sent again.");
            }

            CaptureMetadata meta;
            try
            {
                meta = string.IsNullOrWhiteSpace(complete.Sidecar)
                    ? new CaptureMetadata()
                    : JsonSerializer.Deserialize(complete.Sidecar, CaptureJsonContext.Default.CaptureMetadata) ?? new CaptureMetadata();
            }
            catch (JsonException)
            {
                meta = new CaptureMetadata();
            }
            string target = CaptureManager.GenerateCaptureFilePath(meta.CenterFrequencyMHz, meta.SampleRateMHz,
                string.IsNullOrWhiteSpace(complete.RequestedName) ? null : complete.RequestedName, ".cs8", _capturesDirectory);
            string stem = Path.GetFileNameWithoutExtension(target);
            for (int n = 2; File.Exists(target); n++)
                target = Path.Combine(_capturesDirectory, $"{stem}_{n}.cs8");

            File.Move(part, target);
            meta.FileName = Path.GetFileName(target);
            meta.SampleCount = (int)Math.Min(int.MaxValue, size / 2);
            if (!meta.Description.Contains("probe", StringComparison.OrdinalIgnoreCase))
                meta.Description = (meta.Description + " (recorded on the probe)").Trim();
            await File.WriteAllTextAsync(target + ".json", JsonSerializer.Serialize(meta, CaptureJsonContext.Default.CaptureMetadata), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(done, meta.FileName, ct).ConfigureAwait(false);
            try { CaptureArrived?.Invoke(target); } catch { }
            return meta.FileName;
        }

        // ---- One request at a time per recording ---------------------------------------------------------------------

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

        private async Task<IDisposable> LockFile(string path, CancellationToken ct)
        {
            var semaphore = _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new Release(semaphore);
        }

        private sealed class Release(SemaphoreSlim semaphore) : IDisposable
        {
            public void Dispose() => semaphore.Release();
        }
    }
}
