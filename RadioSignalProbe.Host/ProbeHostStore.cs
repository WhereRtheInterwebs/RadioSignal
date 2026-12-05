using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RadioSignal.Remote;

namespace RadioSignalProbe.Host;

/// <summary>
/// The probe's files: its device id (kept in clear, so pairing again replaces the desktop's old entry for this probe
/// instead of adding a second one), the paired desktop (it holds the device token, so it is protected), and the
/// outbox. The pairing file is encrypted with DPAPI's machine scope on Windows (so the service account and an
/// administrator's <c>pair</c> command can both read it, but a copy on another machine is useless), and readable by
/// its owner only on Linux.
/// </summary>
internal sealed class ProbeHostStore
{
    private const string PairingFile = "pairing.dat";
    private const string DeviceIdFile = "device-id";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RadioSignalProbe.Host pairing v1");

    public ProbeHostStore(string directory)
    {
        Directory = directory;
        if (OperatingSystem.IsWindows())
            System.IO.Directory.CreateDirectory(directory);
        else
            System.IO.Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public string Directory { get; }

    public string OutboxDirectory => Path.Combine(Directory, "outbox");

    private string PairingPath => Path.Combine(Directory, PairingFile);

    /// <summary>This probe's id as desktops know it: created once, on first use.</summary>
    public string DeviceId
    {
        get
        {
            string path = Path.Combine(Directory, DeviceIdFile);
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } existing)
                return existing;
            string id = Guid.NewGuid().ToString("N");
            WritePrivate(path, Encoding.UTF8.GetBytes(id));
            return id;
        }
    }

    /// <summary>When the pairing file last changed (another process paired or forgot), or null when there is none.</summary>
    public DateTime? PairingStamp => File.Exists(PairingPath) ? File.GetLastWriteTimeUtc(PairingPath) : null;

    /// <summary>The paired desktop, or null when there is none (or the file can't be read on this machine).</summary>
    public PairedDesktop? Load() => Load(out _);

    public PairedDesktop? Load(out string? problem)
    {
        problem = null;
        if (!File.Exists(PairingPath))
            return null;
        try
        {
            byte[] data = File.ReadAllBytes(PairingPath);
            if (OperatingSystem.IsWindows())
                data = ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(data), ProbeJsonContext.Default.PairedDesktop);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            problem = $"The stored pairing ({PairingPath}) can't be read: {ex.Message}";
            return null;
        }
    }

    public void Save(PairedDesktop desktop)
    {
        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(desktop, ProbeJsonContext.Default.PairedDesktop));
        if (OperatingSystem.IsWindows())
            data = ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);
        WritePrivate(PairingPath, data);
    }

    public void Clear()
    {
        try { File.Delete(PairingPath); } catch (IOException) { }
    }

    // ---- A pairing code typed in (console or the pair command), for a desktop that dials this probe on the LAN --------
    //
    // Kept in a file so the pair command can hand it to a running service. It lasts as long as the desktop's code
    // (5 minutes) and is good for one attempt: the responder drops it after any try, right or wrong.

    private string PendingCodePath => Path.Combine(Directory, "pending-code");

    /// <summary>The typed code still waiting for its desktop, or null (none, or expired).</summary>
    public string? PendingCode
    {
        get
        {
            try
            {
                if (!File.Exists(PendingCodePath))
                    return null;
                string[] lines = File.ReadAllLines(PendingCodePath);
                if (lines.Length >= 2 && DateTime.TryParse(lines[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var until) &&
                    DateTime.UtcNow < until && lines[0].Length == 6)
                    return lines[0];
                ClearPendingCode();
            }
            catch (IOException)
            {
            }
            return null;
        }
    }

    public void SetPendingCode(string code) =>
        WritePrivate(PendingCodePath, Encoding.UTF8.GetBytes($"{code}\n{DateTime.UtcNow + ProbeDeviceRegistry.CodeLifetime:O}\n"));

    public void ClearPendingCode()
    {
        try { File.Delete(PendingCodePath); } catch (IOException) { }
    }

    // ---- Bluetooth setup: the setup code, and the desktop's invite sent over Bluetooth ---------------------------------

    private string SetupCodePath => Path.Combine(Directory, "setup-code");

    /// <summary>The 8-digit code that lets a desktop set this probe up over Bluetooth, or null before one is made.</summary>
    public string? SetupCode
    {
        get
        {
            try
            {
                return File.Exists(SetupCodePath) && ProbeCodePake.Normalize(File.ReadAllText(SetupCodePath)) is { Length: 8 } code ? code : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Makes a new random setup code (replacing any other) and returns it.</summary>
    public string NewSetupCode()
    {
        string code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8");
        WritePrivate(SetupCodePath, Encoding.UTF8.GetBytes(code + "\n"));
        return code;
    }

    /// <summary>Drops the setup code: an unpaired probe can then be set up by anyone in Bluetooth range.</summary>
    public void ClearSetupCode()
    {
        try { File.Delete(SetupCodePath); } catch (IOException) { }
    }

    /// <summary>The setup code as people type it: 1234-5678.</summary>
    public static string FormatSetupCode(string code) => code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

    private string PendingInvitePath => Path.Combine(Directory, "pending-invite");

    /// <summary>
    /// A desktop's pairing invite received over Bluetooth, until it is used or expires (the desktop's code lasts
    /// 5 minutes). The probe dials the invite's address, and answers the desktop on the LAN with it.
    /// </summary>
    public ProbeInvite? PendingInvite
    {
        get
        {
            try
            {
                if (!File.Exists(PendingInvitePath))
                    return null;
                string[] lines = File.ReadAllLines(PendingInvitePath);
                if (lines.Length >= 2 && DateTime.TryParse(lines[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var until) &&
                    DateTime.UtcNow < until && ProbeInvite.TryParse(lines[0], out var invite))
                    return invite;
                ClearPendingInvite();
            }
            catch (IOException)
            {
            }
            return null;
        }
    }

    public void SetPendingInvite(ProbeInvite invite) =>
        WritePrivate(PendingInvitePath, Encoding.UTF8.GetBytes($"{invite.ToUri()}\n{DateTime.UtcNow + ProbeDeviceRegistry.CodeLifetime:O}\n"));

    public void ClearPendingInvite()
    {
        try { File.Delete(PendingInvitePath); } catch (IOException) { }
    }

    /// <summary>Writes through a temporary file (a reader never sees half a file), owner-only on Linux.</summary>
    private static void WritePrivate(string path, byte[] data)
    {
        string temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temp, options))
            stream.Write(data);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// The default data folder: RADIOSIGNAL_PROBE_DATA when set; on Windows %ProgramData%\RadioSignalProbe (shared by
    /// the service and an administrator's commands); on Linux systemd's StateDirectory, else /var/lib/radiosignal-probe
    /// when it exists, else ~/.local/share/radiosignal-probe.
    /// </summary>
    public static string DefaultDirectory()
    {
        if (Environment.GetEnvironmentVariable("RADIOSIGNAL_PROBE_DATA") is { Length: > 0 } configured)
            return configured;
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RadioSignalProbe");
        if (Environment.GetEnvironmentVariable("STATE_DIRECTORY") is { Length: > 0 } state)
            return state.Split(':')[0];
        const string system = "/var/lib/radiosignal-probe";
        if (System.IO.Directory.Exists(system))
            return system;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "radiosignal-probe");
    }
}
