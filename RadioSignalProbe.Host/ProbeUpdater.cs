using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <summary>
/// The probe's side of a LAN software update (<see cref="IProbeUpdateTarget"/>): stages the bundle the paired desktop
/// sends in <c>{data}/update</c>, then asks the root helper to install it. The service runs unprivileged with
/// ProtectSystem=strict, so it can't replace <c>/opt/radiosignal-probe</c> itself: <c>radiosignal-probe-update.path</c>
/// sees the <c>request</c> file and starts <c>radiosignal-probe-update.service</c> (linux/radiosignal-probe-update.sh,
/// as root), which checks the signature against the paired desktop's update key (<see cref="TrustedSigner"/>), swaps the install, restarts this service, waits for
/// <see cref="MarkRunning"/>, and rolls back if it doesn't come. Its report is <c>result.json</c>.
/// </summary>
internal sealed class ProbeUpdater : IProbeUpdateTarget
{
    /// <summary>Installed with the helper (install-pi.sh, the probe image): without it nothing would install a staged bundle.</summary>
    public const string HelperUnit = "/etc/systemd/system/radiosignal-probe-update.path";

    /// <summary>The biggest bundle taken (a linux-arm64 probe is ~35 MB compressed).</summary>
    private const long MaxBundleBytes = 400L * 1024 * 1024;

    /// <summary>A key the image fixes for every board (build-pi-image --update-signer): it wins over the pairing's.</summary>
    public const string ImageSignerPath = "/etc/radiosignal-probe/update-signer.pem";

    private readonly string _directory;
    private readonly Func<PairedDesktop?> _pairing;
    private readonly Action<string> _log;
    private int _staging;

    public ProbeUpdater(string dataDirectory, Func<PairedDesktop?> pairing, Action<string> log)
    {
        _directory = Path.Combine(dataDirectory, "update");
        _pairing = pairing;
        _log = log;
    }

    public string Directory => _directory;

    private string BundlePath => Path.Combine(_directory, "bundle.tar.gz");
    private string PartPath => BundlePath + ".part";
    private string OfferPath => Path.Combine(_directory, "update.json");
    private string RequestPath => Path.Combine(_directory, "request");
    private string TakenPath => Path.Combine(_directory, "request.taken");
    private string ResultPath => Path.Combine(_directory, "result.json");
    private string RunningPath => Path.Combine(_directory, "running");

    /// <summary>This build's version: the informational version the build stamped (build-probe-update.ps1 puts a date and commit in it).</summary>
    public static string Version =>
        typeof(ProbeUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ProbeUpdater).Assembly.GetName().Version?.ToString() ?? "unknown";

    public static string Runtime => RuntimeInformation.RuntimeIdentifier;

    public ProbeUpdateInfo Info()
    {
        string? reason = !OperatingSystem.IsLinux()
            ? "Only Linux probes update over the LAN (Windows: copy the new build over the old one)."
            : !File.Exists(HelperUnit)
                ? "This probe has no update helper: install it once with linux/install-pi.sh, or flash the current probe image."
                : TrustedSigner(_pairing(), ImageSignerPath, out string? why) == null ? why : null;
        bool busy = Volatile.Read(ref _staging) != 0 || File.Exists(RequestPath) || File.Exists(TakenPath);
        return new ProbeUpdateInfo(Version, Runtime, reason == null, reason, busy, LastResult());
    }

    /// <summary>The helper's report on the last update, or null.</summary>
    public ProbeUpdateResult? LastResult()
    {
        try
        {
            return File.Exists(ResultPath) ? JsonSerializer.Deserialize(File.ReadAllText(ResultPath), ProbeJsonContext.Default.ProbeUpdateResult) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Says this version started: the helper waits for this file, with its version, before it calls an update good.
    /// Also logs how the last update went.
    /// </summary>
    public void MarkRunning()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            File.WriteAllText(RunningPath + ".tmp", Version + "\n");
            File.Move(RunningPath + ".tmp", RunningPath, overwrite: true);
            if (LastResult() is { } last)
                _log($"Last update: {last.Outcome} {last.Version}{(last.At is { } at ? $" at {at:yyyy-MM-dd HH:mm} UTC" : "")}: {last.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Can't write {RunningPath}: {ex.Message}");
        }
    }

    public IProbeUpdateStaging Begin(ProbeUpdateOffer offer)
    {
        var info = Info();
        if (!info.CanUpdate)
            throw new InvalidOperationException(info.Reason);
        if (File.Exists(RequestPath) || File.Exists(TakenPath))
            throw new InvalidOperationException("An update is being installed now: wait for the probe to restart.");
        if (!string.Equals(offer.Runtime, Runtime, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"This probe runs {Runtime}; the bundle is for {offer.Runtime}.");
        if (!ProbeUpdateSigner.IsSafeVersion(offer.Version))
            throw new InvalidOperationException("The update's version has characters this probe won't take.");
        if (offer.Size <= 0 || offer.Size > MaxBundleBytes)
            throw new InvalidOperationException($"A {offer.Size / 1e6:0} MB bundle is out of range.");
        if (ProbeUpdateSigner.Verify(offer, offer.SignerKey) is { } bad)
            throw new InvalidOperationException(bad);
        string trusted = TrustedSigner(_pairing(), ImageSignerPath, out string? noKey) ?? throw new InvalidOperationException(noKey);
        if (!ProbeUpdateSigner.SameKey(offer.SignerKey, trusted))
            throw new InvalidOperationException(OtherSigner(offer.SignerKey, trusted));
        if (Interlocked.CompareExchange(ref _staging, 1, 0) != 0)
            throw new InvalidOperationException("Another update is arriving now.");
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            // Room for the bundle here, and for the unpacked probe plus the previous one kept for rollback (same card)
            long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_directory)) ?? "/").AvailableFreeSpace;
            long needed = offer.Size * 6 + 50L * 1024 * 1024;
            if (free < needed)
                throw new InvalidOperationException($"Not enough room on the probe: {free / 1e6:0} MB free, {needed / 1e6:0} MB needed.");
            foreach (string stale in new[] { PartPath, BundlePath, OfferPath })
                File.Delete(stale);
            return new Staging(this, offer);
        }
        catch
        {
            Volatile.Write(ref _staging, 0);
            throw;
        }
    }

    private sealed class Staging : IProbeUpdateStaging
    {
        private readonly ProbeUpdater _owner;
        private readonly ProbeUpdateOffer _offer;
        private readonly FileStream _file;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;
        private bool _done;

        public Staging(ProbeUpdater owner, ProbeUpdateOffer offer)
        {
            _owner = owner;
            _offer = offer;
            _file = new FileStream(owner.PartPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            _file.Write(data);
            _hash.AppendData(data);
            _length += data.Length;
        }

        public string Commit()
        {
            _file.Flush(flushToDisk: true);
            _file.Dispose();
            if (_length != _offer.Size)
                throw new InvalidOperationException($"Received {_length} bytes of {_offer.Size}.");
            string sha = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(sha, _offer.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The bundle arrived damaged (its SHA-256 differs). Send it again.");

            File.Move(_owner.PartPath, _owner.BundlePath, overwrite: true);
            File.WriteAllText(_owner.OfferPath, JsonSerializer.Serialize(_offer, ProbeJsonContext.Default.ProbeUpdateOffer));
            // Last, and in one step: the path unit starts the root helper as soon as this file appears
            File.WriteAllText(_owner.RequestPath + ".tmp", _offer.Version + "\n");
            File.Move(_owner.RequestPath + ".tmp", _owner.RequestPath, overwrite: true);
            _done = true;
            _owner._log($"Update {_offer.Version} staged ({_length / 1e6:0.0} MB): installing, then restarting");
            return $"Staged {_offer.Version}: the probe installs it and restarts (about a minute on a Pi 3).";
        }

        public void Dispose()
        {
            _file.Dispose();
            _hash.Dispose();
            if (!_done)
            {
                try { File.Delete(_owner.PartPath); } catch (IOException) { }
            }
            Volatile.Write(ref _owner._staging, 0);
        }
    }

    /// <summary>
    /// The key updates must be signed with: the image's fixed key at <paramref name="imagePin"/> when it has one, else the
    /// one the paired desktop handed over when it paired (so pairing with another desktop moves updates to it, and
    /// unpairing stops them). Null, with <paramref name="why"/>, when there is none.
    /// </summary>
    public static string? TrustedSigner(PairedDesktop? pairing, string imagePin, out string? why)
    {
        why = null;
        try
        {
            if (File.Exists(imagePin))
                return ProbeUpdateSigner.PublicKeyFromPem(File.ReadAllText(imagePin));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            why = $"The image's update key ({imagePin}) can't be read: {ex.Message}";
            return null;
        }
        if (pairing == null)
            why = "This probe isn't paired, so it takes updates from no desktop.";
        else if (string.IsNullOrEmpty(pairing.UpdateSigner))
            why = $"{pairing.ServerName} paired this probe without an update key (a desktop older than LAN updates): pair it again, then update.";
        else
            return pairing.UpdateSigner;
        return null;
    }

    private static string OtherSigner(string signer, string trusted) =>
        $"Signed by another desktop's key ({ProbeUpdateSigner.FingerprintOf(signer)}) than the one this probe takes updates from ({ProbeUpdateSigner.FingerprintOf(trusted)}).";

    // ---- The root helper's check: radiosignal-probe verify-update <stage dir> <image key file> ------------------------

    /// <summary>
    /// Run by the root helper with the installed (old) binary, before it installs anything: checks the staged bundle's
    /// size, SHA-256, runtime and signature against <see cref="TrustedSigner"/> (the image's key at
    /// <paramref name="imagePin"/>, else the one in the pairing beside <paramref name="stageDirectory"/>). Prints the
    /// version on success.
    /// </summary>
    public static int VerifyStaged(string stageDirectory, string imagePin)
    {
        try
        {
            string offerPath = Path.Combine(stageDirectory, "update.json");
            string bundlePath = Path.Combine(stageDirectory, "bundle.tar.gz");
            var offer = JsonSerializer.Deserialize(File.ReadAllText(offerPath), ProbeJsonContext.Default.ProbeUpdateOffer)
                ?? throw new InvalidOperationException("update.json is empty.");
            if (!ProbeUpdateSigner.IsSafeVersion(offer.Version))
                throw new InvalidOperationException("The update's version has characters this probe won't take.");
            if (!string.Equals(offer.Runtime, Runtime, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The bundle is for {offer.Runtime}, this probe runs {Runtime}.");
            using (var bundle = File.OpenRead(bundlePath))
            {
                if (bundle.Length != offer.Size)
                    throw new InvalidOperationException($"The bundle is {bundle.Length} bytes, its offer says {offer.Size}.");
                string sha = Convert.ToHexString(SHA256.HashData(bundle)).ToLowerInvariant();
                if (!string.Equals(sha, offer.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The bundle's SHA-256 differs from its offer.");
            }

            string dataDirectory = Path.GetDirectoryName(Path.GetFullPath(stageDirectory).TrimEnd('/', '\\'))
                ?? throw new InvalidOperationException("The stage folder has no parent.");
            var pairing = File.Exists(Path.Combine(dataDirectory, ProbeHostStore.PairingFile)) ? new ProbeHostStore(dataDirectory).Load(out _) : null;
            string trusted = TrustedSigner(pairing, imagePin, out string? why) ?? throw new InvalidOperationException(why);
            if (!ProbeUpdateSigner.SameKey(offer.SignerKey, trusted))
                throw new InvalidOperationException(OtherSigner(offer.SignerKey, trusted));
            if (ProbeUpdateSigner.Verify(offer, trusted) is { } bad)
                throw new InvalidOperationException(bad);
            Console.WriteLine(offer.Version);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException or CryptographicException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
