using RadioSignal.Remote;

namespace RadioSignalUI.Services;

/// <summary>
/// This desktop's probe update key (<c>Probe:UpdateKeyFile</c>, default <see cref="ProbeUpdateSigner.DefaultPath"/>),
/// made on first use. Pairing hands probes its public half (<see cref="PublicKey"/>), and they take updates signed by it
/// only (<see cref="ProbeUpdateService"/>).
/// </summary>
public sealed class ProbeUpdateKey
{
    private readonly Lazy<ProbeUpdateSigner> _signer;

    public ProbeUpdateKey(IConfiguration configuration, ILogger<ProbeUpdateKey> logger)
    {
        Path = configuration["Probe:UpdateKeyFile"] is { Length: > 0 } key ? key : ProbeUpdateSigner.DefaultPath;
        _logger = logger;
        // Not cached when it fails: a later pairing tries again
        _signer = new Lazy<ProbeUpdateSigner>(() => ProbeUpdateSigner.LoadOrCreate(Path), LazyThreadSafetyMode.PublicationOnly);
    }

    private readonly ILogger<ProbeUpdateKey> _logger;

    /// <summary>The private key file.</summary>
    public string Path { get; }

    /// <summary>The public half's PEM file, beside the key.</summary>
    public string PublicPath => ProbeUpdateSigner.PublicPathFor(Path);

    public ProbeUpdateSigner Signer => _signer.Value;

    /// <summary>
    /// The public key (SPKI, base64) for a pairing, or null when the key file can't be read or made: the probe then
    /// pairs without one, and takes no updates until it pairs again.
    /// </summary>
    public string? PublicKey
    {
        get
        {
            try
            {
                return _signer.Value.PublicKey;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                _logger.LogWarning("The probe update key ({Path}) can't be used, so this pairing comes without it: {Message}", Path, ex.Message);
                return null;
            }
        }
    }
}
