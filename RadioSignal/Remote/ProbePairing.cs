using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RadioSignal.Remote
{
    // Pairing, once per phone and desktop:
    //   1. The desktop shows an invite (ProbeInvite): a QR code, or its address and a 6-digit code to type. The code
    //      lasts 5 minutes, works once, and dies after 5 wrong tries.
    //   2. The phone POSTs the code with its device id and name to /probe/pair (ProbePairingClient.PairAsync).
    //   3. The desktop (ProbeDeviceRegistry) answers with a random device token and keeps only its SHA-256.
    //   4. The phone keeps the token (in the Android Keystore) and sends it as "Authorization: Bearer" on every probe
    //      link. A revoked or unknown token gets 401 with X-RadioSignal-Probe: unpaired, and the phone stops redialing.

    /// <summary>
    /// What the desktop's QR code carries: <c>rsprobe://pair?v=1&amp;a=&lt;address&gt;&amp;c=&lt;code&gt;&amp;s=&lt;serverId&gt;&amp;n=&lt;name&gt;</c>.
    /// The address is the desktop as the phone should reach it (see <see cref="ProbeAddress.BaseUri"/>).
    /// </summary>
    public sealed record ProbeInvite(string Address, string Code, string ServerId, string ServerName, string? KeyPin = null)
    {
        public const string Scheme = "rsprobe";
        private const string Version = "1";

        /// <summary>The URI, with <c>k</c> (<see cref="ProbeTrust.KeyPin"/> of the desktop's own certificate) when the desktop has one.</summary>
        public string ToUri() =>
            $"{Scheme}://pair?v={Version}&a={Uri.EscapeDataString(Address)}&c={Uri.EscapeDataString(Code)}" +
            $"&s={Uri.EscapeDataString(ServerId)}&n={Uri.EscapeDataString(ServerName)}" +
            (string.IsNullOrEmpty(KeyPin) ? "" : $"&k={Uri.EscapeDataString(KeyPin)}");

        /// <summary>Reads a scanned invite; false for anything else (another QR code, a newer invite version).</summary>
        public static bool TryParse(string? text, out ProbeInvite invite)
        {
            invite = null!;
            if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase) || !uri.Host.Equals("pair", StringComparison.OrdinalIgnoreCase))
                return false;
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                    query[part[..eq]] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
            if (!query.TryGetValue("v", out var v) || v != Version ||
                !query.TryGetValue("a", out var address) || !query.TryGetValue("c", out var code) ||
                !query.TryGetValue("s", out var serverId))
                return false;
            try
            {
                ProbeAddress.BaseUri(address);
            }
            catch (FormatException)
            {
                return false;
            }
            invite = new ProbeInvite(address, code, serverId, query.GetValueOrDefault("n", ""),
                query.TryGetValue("k", out var pin) && pin.Length > 0 ? pin : null);
            return true;
        }
    }

    /// <summary>
    /// A desktop this phone is paired with: what the phone stores to reconnect. <see cref="KeyPin"/> is the desktop's
    /// own certificate key (for the LAN path); <see cref="IgnoreTrust"/> accepts any certificate (see <see cref="ProbeTrust"/>).
    /// </summary>
    public sealed record PairedDesktop(string Address, string ServerId, string ServerName, string DeviceId, string DeviceToken,
        string? KeyPin = null, bool IgnoreTrust = false)
    {
        /// <summary>The server certificate check for this desktop (not stored: built from <see cref="KeyPin"/> and <see cref="IgnoreTrust"/>).</summary>
        [JsonIgnore]
        public System.Net.Security.RemoteCertificateValidationCallback CertificateValidator => ProbeTrust.Validator(KeyPin, IgnoreTrust);
    }

    /// <summary>The desktop refused to pair: the message says why, ready to show.</summary>
    public sealed class ProbePairingException : Exception
    {
        public ProbePairingException(string message, Exception? inner = null) : base(message, inner)
        {
        }
    }

    public sealed record ProbePairRequest(string Code, string DeviceId, string DeviceName);

    /// <summary><see cref="KeyPin"/>: the desktop's own certificate key, so a phone paired through a proxy can later reach it directly on the LAN.</summary>
    public sealed record ProbePairResponse(string Token, string ServerId, string ServerName, string? KeyPin = null);

    public sealed record ProbePairError(string Error);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(ProbePairRequest))]
    [JsonSerializable(typeof(ProbePairResponse))]
    [JsonSerializable(typeof(ProbePairError))]
    [JsonSerializable(typeof(ProbeDeviceRegistry.StoredState))]
    [JsonSerializable(typeof(PairedDesktop))]
    [JsonSerializable(typeof(ProbeUploadStatus))]
    [JsonSerializable(typeof(ProbeUploadComplete))]
    [JsonSerializable(typeof(ProbeUploadDone))]
    [JsonSerializable(typeof(OutboxItem))]
    public sealed partial class ProbeJsonContext : JsonSerializerContext
    {
        // Source-generated: the Android app is trimmed, which turns off reflection-based JSON
    }

    /// <summary>The phone's side of pairing: HTTP calls to the desktop's pairing endpoints.</summary>
    public static class ProbePairingClient
    {
        /// <summary>Header on the desktop's 401 for a token it doesn't know, so it can't be mistaken for a proxy's refusal.</summary>
        public const string RefusalHeader = "X-RadioSignal-Probe";
        public const string UnpairedValue = "unpaired";

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        /// <summary>True for the desktop's "this token isn't paired" answer (not a proxy's or Cloudflare Access's 401/403).</summary>
        public static bool IsUnpairedResponse(int statusCode, IReadOnlyDictionary<string, IEnumerable<string>>? headers) =>
            statusCode == (int)HttpStatusCode.Unauthorized && headers != null &&
            headers.Any(h => h.Key.Equals(RefusalHeader, StringComparison.OrdinalIgnoreCase) &&
                             h.Value.Any(v => v.Equals(UnpairedValue, StringComparison.OrdinalIgnoreCase)));

        /// <summary>
        /// Pairs with the desktop at <paramref name="address"/> using the code it shows. With
        /// <paramref name="expectedServerId"/> (from a scanned invite), refuses a desktop that isn't the one that
        /// showed the QR code. Throws <see cref="ProbePairingException"/> with a message for the user.
        /// </summary>
        /// <param name="keyPin">The desktop's certificate key from the QR code (<see cref="ProbeTrust"/>); without one, only a publicly trusted certificate passes.</param>
        /// <param name="ignoreTrust">Accept any certificate (and take the desktop's key from its answer).</param>
        public static async Task<PairedDesktop> PairAsync(string address, string code, string deviceId, string deviceName,
            string? expectedServerId = null, string? keyPin = null, bool ignoreTrust = false, CancellationToken cancellationToken = default)
        {
            Uri url;
            try
            {
                url = ProbeAddress.HttpUri(address, ProbeAddress.PairPath);
            }
            catch (FormatException ex)
            {
                throw new ProbePairingException(ex.Message, ex);
            }
            using var handler = ProbeTrust.CreateHandler(keyPin, ignoreTrust);
            using var http = CreateClient(handler);
            HttpResponseMessage response;
            try
            {
                response = await http.PostAsJsonAsync(url, new ProbePairRequest(code.Trim(), deviceId, deviceName),
                    ProbeJsonContext.Default.ProbePairRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (ProbeTrust.IsCertificateFailure(ex))
                    throw new ProbePairingException(ProbeTrust.CertificateFailureHelp, ex);
                throw new ProbePairingException($"Can't reach {url.Authority}: {Innermost(ex)}", ex);
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    string reason = $"{(int)response.StatusCode} {response.ReasonPhrase}";
                    try
                    {
                        var error = await response.Content.ReadFromJsonAsync(ProbeJsonContext.Default.ProbePairError, cancellationToken).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(error?.Error))
                            reason = error.Error;
                    }
                    catch
                    {
                        // Not our JSON: a proxy's page (e.g. Cloudflare Access asking to sign in)
                        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect or HttpStatusCode.Found)
                            reason += " (is something in front of the desktop asking to sign in? Turn on WARP)";
                    }
                    throw new ProbePairingException($"Pairing refused: {reason}");
                }
                ProbePairResponse? paired;
                try
                {
                    paired = await response.Content.ReadFromJsonAsync(ProbeJsonContext.Default.ProbePairResponse, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new ProbePairingException($"{url.Authority} answered, but not like a RadioSignal desktop.", ex);
                }
                if (paired == null || string.IsNullOrEmpty(paired.Token))
                    throw new ProbePairingException($"{url.Authority} answered, but not like a RadioSignal desktop.");
                if (expectedServerId != null && paired.ServerId != expectedServerId)
                    throw new ProbePairingException($"{url.Authority} is a different desktop from the one that showed the QR code.");
                // The key to pin for the direct (LAN) path: the QR code's, else the one the desktop gave over this
                // connection, which was itself trusted (public certificate, or the user chose to ignore trust)
                string? pin = !string.IsNullOrEmpty(keyPin) ? keyPin : paired.KeyPin;
                return new PairedDesktop(address.Trim(), paired.ServerId, paired.ServerName, deviceId, paired.Token, pin, ignoreTrust);
            }
        }

        /// <summary>Tells the desktop to forget this phone. Best effort: returns false when it can't be reached.</summary>
        public static async Task<bool> UnpairAsync(PairedDesktop desktop, CancellationToken cancellationToken = default)
        {
            try
            {
                using var handler = ProbeTrust.CreateHandler(desktop.KeyPin, desktop.IgnoreTrust);
                using var http = CreateClient(handler);
                using var request = new HttpRequestMessage(HttpMethod.Post, ProbeAddress.HttpUri(desktop.Address, ProbeAddress.UnpairPath));
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", desktop.DeviceToken);
                using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return response.IsSuccessStatusCode || IsUnpairedResponse((int)response.StatusCode,
                    response.Headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
            {
                return false;
            }
        }

        private static HttpClient CreateClient(HttpMessageHandler? handler)
        {
            var http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            http.Timeout = Timeout;
            return http;
        }

        private static string Innermost(Exception ex)
        {
            while (ex.InnerException != null)
                ex = ex.InnerException;
            return ex.Message;
        }
    }

    /// <summary>A phone paired with this desktop. Only the token's SHA-256 is kept.</summary>
    public sealed record ProbeDevice(string DeviceId, string Name, string TokenHash, DateTimeOffset PairedAt, DateTimeOffset? LastSeen);

    /// <summary>A pairing code on show: valid until <see cref="ExpiresAt"/>, once. <see cref="Address"/> is the desktop address the invite gives the phone.</summary>
    public sealed record ProbePairingCode(string Code, DateTimeOffset ExpiresAt, string Address);

    /// <summary>
    /// The desktop's side of pairing: the phones it accepts (a JSON file, by default under the user's local app
    /// data so every build and checkout of the desktop shares it), the pairing code on show, and the desktop's
    /// own id. Thread-safe.
    /// </summary>
    public sealed class ProbeDeviceRegistry
    {
        public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
        public const int MaxCodeAttempts = 5;

        private readonly string _path;
        private readonly object _gate = new();
        private readonly List<ProbeDevice> _devices;
        private readonly Func<DateTimeOffset> _clock;
        private ProbePairingCode? _code;
        private int _wrongAttempts;

        public ProbeDeviceRegistry(string filePath, Func<DateTimeOffset>? clock = null)
        {
            _path = filePath;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            var state = Load(filePath);
            ServerId = state?.ServerId is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N");
            _devices = state?.Devices?.ToList() ?? new List<ProbeDevice>();
            if (state == null)
                Save();
        }

        /// <summary>%LOCALAPPDATA%\RadioSignal\probe-devices.json (or the platform's equivalent).</summary>
        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "probe-devices.json");

        /// <summary>This desktop's id, in invites: lets a phone check it paired with the desktop that showed the code.</summary>
        public string ServerId { get; }

        public string ServerName => Environment.MachineName;

        /// <summary>Raised after any change (pairing, revoking, a code shown or used); handlers run on the caller's thread.</summary>
        public event Action? Changed;

        /// <summary>Raised with the device id when a phone is revoked or unpairs: its live link should close.</summary>
        public event Action<string>? DeviceRemoved;

        public IReadOnlyList<ProbeDevice> Devices
        {
            get { lock (_gate) return _devices.ToArray(); }
        }

        /// <summary>The code on show, or null when none is (or it expired).</summary>
        public ProbePairingCode? ActiveCode
        {
            get
            {
                lock (_gate)
                    return _code != null && _code.ExpiresAt > _clock() ? _code : null;
            }
        }

        /// <summary>Shows a new pairing code for phones to reach this desktop at <paramref name="address"/>, replacing any other.</summary>
        public ProbePairingCode StartPairing(string address = "")
        {
            ProbePairingCode code;
            lock (_gate)
            {
                code = new ProbePairingCode(RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"), _clock() + CodeLifetime, address);
                _code = code;
                _wrongAttempts = 0;
            }
            Changed?.Invoke();
            return code;
        }

        public void CancelPairing()
        {
            lock (_gate)
                _code = null;
            Changed?.Invoke();
        }

        /// <summary>
        /// Pairs a phone with the code on show, and returns its new token, or throws
        /// <see cref="ProbePairingException"/> with the reason. A phone pairing again (same device id) gets a new
        /// token, and its old one stops working.
        /// </summary>
        public (string Token, ProbeDevice Device) Pair(string code, string deviceId, string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                throw new ProbePairingException("The phone sent no device id.");
            string token;
            ProbeDevice device;
            string? replaced = null;
            lock (_gate)
            {
                if (_code == null)
                    throw new ProbePairingException("No pairing code is on show. On the desktop, open Probes and choose Pair a phone.");
                if (_code.ExpiresAt <= _clock())
                {
                    _code = null;
                    throw new ProbePairingException("The pairing code has expired. Show a new one on the desktop.");
                }
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes((code ?? "").Trim()), Encoding.UTF8.GetBytes(_code.Code)))
                {
                    if (++_wrongAttempts >= MaxCodeAttempts)
                    {
                        _code = null;
                        throw new ProbePairingException("Wrong code, too many times: that code no longer works. Show a new one on the desktop.");
                    }
                    throw new ProbePairingException("Wrong pairing code.");
                }
                _code = null; // once
                token = Base64Url(RandomNumberGenerator.GetBytes(32));
                string name = string.IsNullOrWhiteSpace(deviceName) ? "Phone" : deviceName.Trim();
                if (name.Length > 64)
                    name = name[..64];
                device = new ProbeDevice(deviceId, name, Hash(token), _clock(), null);
                int existing = _devices.FindIndex(d => d.DeviceId == deviceId);
                if (existing >= 0)
                {
                    _devices[existing] = device;
                    replaced = deviceId;
                }
                else
                {
                    _devices.Add(device);
                }
                Save();
            }
            if (replaced != null)
                DeviceRemoved?.Invoke(replaced); // the old token's link, if any, closes
            Changed?.Invoke();
            return (token, device);
        }

        /// <summary>The paired phone holding <paramref name="token"/>, or null.</summary>
        public ProbeDevice? Authenticate(string? token)
        {
            if (string.IsNullOrEmpty(token))
                return null;
            byte[] hash = Encoding.ASCII.GetBytes(Hash(token));
            lock (_gate)
            {
                ProbeDevice? match = null;
                foreach (var device in _devices)
                {
                    // Compare every entry in fixed time, so timing says nothing about how close a guess was
                    if (CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(device.TokenHash)))
                        match = device;
                }
                return match;
            }
        }

        /// <summary>Records that a phone connected now.</summary>
        public void Touch(string deviceId)
        {
            lock (_gate)
            {
                int i = _devices.FindIndex(d => d.DeviceId == deviceId);
                if (i < 0)
                    return;
                _devices[i] = _devices[i] with { LastSeen = _clock() };
                Save();
            }
            Changed?.Invoke();
        }

        /// <summary>Forgets a phone: its token stops working and its live link closes. False when it wasn't paired.</summary>
        public bool Revoke(string deviceId)
        {
            lock (_gate)
            {
                if (_devices.RemoveAll(d => d.DeviceId == deviceId) == 0)
                    return false;
                Save();
            }
            DeviceRemoved?.Invoke(deviceId);
            Changed?.Invoke();
            return true;
        }

        private static string Hash(string token) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public sealed record StoredState(string ServerId, List<ProbeDevice> Devices);

        private static StoredState? Load(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                return System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(path), ProbeJsonContext.Default.StoredState);
            }
            catch (Exception ex)
            {
                // A damaged file: start over (phones pair again) rather than refuse to start
                Console.WriteLine($"[ProbeDeviceRegistry] Ignoring unreadable {path}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Writes the file (under the lock): a temp file then a rename, so a crash never leaves half a file.</summary>
        private void Save()
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(new StoredState(ServerId, _devices), ProbeJsonContext.Default.StoredState));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
