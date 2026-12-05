namespace RadioSignalProbe.Host;

/// <summary>
/// What the probe service is doing, for the Bluetooth setup's status: set by <see cref="ProbeHostService"/>, read by
/// <see cref="ProbeSetupHandler"/>. Thread-safe (single fields, replaced whole).
/// </summary>
internal sealed class ProbeHostState
{
    private volatile string? _pairing;
    private volatile string? _radio;

    /// <summary>What pairing is doing right now ("Dialing DESKTOP at https://…"), or null.</summary>
    public string? Pairing
    {
        get => _pairing;
        set => _pairing = value;
    }

    /// <summary>The radio the probe has open ("HackRF 0000…c8"), or why there is none.</summary>
    public string? Radio
    {
        get => _radio;
        set => _radio = value;
    }

    /// <summary>Raised when a Bluetooth request changed something the service loop should act on at once (an invite).</summary>
    public event Action? Poke;

    public void PokeService() => Poke?.Invoke();
}
