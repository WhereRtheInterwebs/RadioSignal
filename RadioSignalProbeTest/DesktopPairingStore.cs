using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using RadioSignal.Remote;

namespace RadioSignalProbeTest;

/// <summary>
/// The desktop this phone is paired with, kept in the app's private preferences and encrypted with an AES-GCM key
/// that lives in the Android Keystore (it never leaves the secure hardware, and backups are off). The device id
/// is kept apart, in clear: it stays the same when the phone forgets a desktop, so pairing again replaces the
/// desktop's old entry for this phone instead of adding a second one.
/// </summary>
internal sealed class DesktopPairingStore
{
    private const string KeyAlias = "radiosignal-paired-desktop";
    private const string PrefsName = "pairing";
    private const string DesktopKey = "desktop";
    private const string IvKey = "desktop_iv";
    private const string DeviceIdKey = "device_id";
    private const int GcmTagBits = 128;

    private readonly ISharedPreferences _prefs;

    public DesktopPairingStore(Context context)
    {
        _prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
    }

    /// <summary>This phone's id as desktops know it: created once, on first use.</summary>
    public string DeviceId
    {
        get
        {
            string? id = _prefs.GetString(DeviceIdKey, null);
            if (string.IsNullOrEmpty(id))
            {
                id = Guid.NewGuid().ToString("N");
                _prefs.Edit()!.PutString(DeviceIdKey, id)!.Commit();
            }
            return id;
        }
    }

    /// <summary>The paired desktop, or null when there is none (or the stored one can't be decrypted any more).</summary>
    public PairedDesktop? Load()
    {
        string? data = _prefs.GetString(DesktopKey, null), iv = _prefs.GetString(IvKey, null);
        if (data == null || iv == null)
            return null;
        try
        {
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(CipherMode.DecryptMode, GetOrCreateKey(), new GCMParameterSpec(GcmTagBits, Convert.FromBase64String(iv)));
            byte[] plain = cipher.DoFinal(Convert.FromBase64String(data))!;
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(plain), ProbeJsonContext.Default.PairedDesktop);
        }
        catch (Exception ex)
        {
            // The key was lost (e.g. the user cleared credentials): the pairing is gone, pair again
            Android.Util.Log.Warn("RSProbe", $"Stored pairing unreadable: {ex.Message}");
            Clear();
            return null;
        }
    }

    public void Save(PairedDesktop desktop)
    {
        var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(CipherMode.EncryptMode, GetOrCreateKey());
        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(desktop, ProbeJsonContext.Default.PairedDesktop));
        byte[] sealedData = cipher.DoFinal(plain)!;
        _prefs.Edit()!
            .PutString(DesktopKey, Convert.ToBase64String(sealedData))!
            .PutString(IvKey, Convert.ToBase64String(cipher.GetIV()!))!
            .Commit();
    }

    public void Clear()
    {
        _prefs.Edit()!.Remove(DesktopKey)!.Remove(IvKey)!.Commit();
    }

    private static IKey GetOrCreateKey()
    {
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.GetKey(KeyAlias, null) is IKey existing)
            return existing;
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        generator.Init(new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .Build());
        return generator.GenerateKey()!;
    }
}
