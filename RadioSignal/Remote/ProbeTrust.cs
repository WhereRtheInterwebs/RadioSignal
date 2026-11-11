using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RadioSignal.Remote
{
    /// <summary>
    /// How the phone decides to trust the desktop's HTTPS. The same address can lead two ways:
    /// <list type="bullet">
    /// <item>through Cloudflare (or another proxy), which presents a <b>publicly trusted certificate</b> for the
    /// hostname: normal validation passes</item>
    /// <item>straight to the desktop on the LAN, which presents its own <b>self-signed certificate</b>
    /// (<see cref="ProbeTlsCertificate"/>): no public CA vouches for it, so the phone checks its public key against
    /// the pin it got when pairing (the QR code's <c>k</c>, or the pairing answer)</item>
    /// </list>
    /// Either is accepted. <c>ignoreTrust</c> accepts any certificate: the link stays encrypted, but someone in the
    /// middle could read the device token, so the phone app warns before turning it on.
    /// </summary>
    public static class ProbeTrust
    {
        /// <summary>The pin of a certificate: base64url SHA-256 of its SubjectPublicKeyInfo (survives renewing the certificate with the same key).</summary>
        public static string KeyPin(X509Certificate certificate)
        {
            using var cert = new X509Certificate2(certificate);
            byte[] spki = cert.PublicKey.ExportSubjectPublicKeyInfo();
            return Convert.ToBase64String(SHA256.HashData(spki)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>The server certificate check for a desktop with this <paramref name="pin"/> (null: public trust only).</summary>
        public static RemoteCertificateValidationCallback Validator(string? pin, bool ignoreTrust) =>
            (_, certificate, _, errors) =>
            {
                if (ignoreTrust || errors == SslPolicyErrors.None)
                    return true;
                return !string.IsNullOrEmpty(pin) && certificate != null && KeyPin(certificate) == pin;
            };

        /// <summary>
        /// An HTTP handler that applies <see cref="Validator"/> (for pairing and unpairing). Managed sockets on every
        /// platform, so the check behaves the same on Android as on the desktop.
        /// </summary>
        public static HttpMessageHandler CreateHandler(string? pin, bool ignoreTrust) => new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = Validator(pin, ignoreTrust) },
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };

        /// <summary>True when <paramref name="ex"/> (or what it wraps) is a refused server certificate.</summary>
        public static bool IsCertificateFailure(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is AuthenticationException)
                    return true;
            }
            return false;
        }

        public const string CertificateFailureHelp =
            "The desktop's certificate isn't publicly trusted and doesn't match the key from pairing. " +
            "Pair with the desktop's QR code (it carries the key), or turn on Ignore certificate trust.";
    }

    /// <summary>
    /// The desktop's own HTTPS certificate for the LAN: self-signed, ECDSA P-256, created once and kept as a PFX in
    /// the user's local app data, so its key (and pin) stay the same across restarts and builds. Phones pin the key;
    /// browsers will warn, since no CA vouches for it, which is why the browser normally goes through Cloudflare.
    /// </summary>
    public static class ProbeTlsCertificate
    {
        /// <summary>%LOCALAPPDATA%\RadioSignal\probe-tls.pfx (or the platform's equivalent).</summary>
        public static string DefaultPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadioSignal", "probe-tls.pfx");

        /// <summary>Loads the certificate at <paramref name="path"/>, creating it first if there is none (or it has expired).</summary>
        public static X509Certificate2 LoadOrCreate(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    var existing = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.UserKeySet);
                    if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(30))
                        return existing;
                    existing.Dispose();
                }
                catch (CryptographicException ex)
                {
                    Console.WriteLine($"[ProbeTls] Replacing unreadable {path}: {ex.Message}");
                }
            }
            return Create(path);
        }

        private static X509Certificate2 Create(string path)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN=RadioSignal on {Environment.MachineName}", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(Environment.MachineName);
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            foreach (var ip in LanAddresses())
                names.AddIpAddress(ip);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // server auth
            // Long-lived: phones pin the key, so the dates matter little, and a new key would mean pairing again
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));

            byte[] pfx = created.Export(X509ContentType.Pfx);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, pfx);
            // Reloaded from the PFX: a certificate straight from CreateSelfSigned has an ephemeral key, which
            // Windows' TLS stack can't use for a server
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        }

        /// <summary>This machine's IPv4 addresses on networks that are up (not loopback): what phones on the LAN dial.</summary>
        public static IEnumerable<IPAddress> LanAddresses()
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                        yield return address.Address;
                }
            }
        }
    }
}
