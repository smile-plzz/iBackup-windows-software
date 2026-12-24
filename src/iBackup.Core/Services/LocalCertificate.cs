namespace iBackup.Core.Services;

using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windows.Security.Cryptography.DataProtection;

/// <summary>
/// Makes and keeps the self-signed certificate for one-tap saving. It never enters a Windows certificate store.
/// </summary>
internal static class LocalCertificate
{
    internal const string FileName = "wifi-certificate.bin";

    // Apple refuses certificates that are valid for longer than 825 days, and 398 for public ones.
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(397);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    /// <summary>
    /// Returns the kept certificate, or a new one when the address changed, it nears expiry, or it cannot be read.
    /// </summary>
    /// <param name="folder">The app data folder.</param>
    /// <param name="address">The address that the phone opens.</param>
    /// <param name="now">The current time.</param>
    public static async Task<X509Certificate2> GetAsync(string folder, IPAddress address, DateTimeOffset now)
    {
        string path = Path.Combine(folder, FileName);
        if (await LoadAsync(path) is { } kept)
        {
            if (kept.MatchesHostname(address.ToString(), allowWildcards: false, allowCommonName: false)
                && kept.NotBefore <= now.LocalDateTime
                && kept.NotAfter - RenewBefore > now.LocalDateTime)
            {
                return kept;
            }

            kept.Dispose();
        }

        byte[] data = Create(address, now);
        Directory.CreateDirectory(folder);

        // Only this Windows user can decrypt the file, so a copied data folder does not give away the key.
        var secret = await new DataProtectionProvider("LOCAL=user").ProtectAsync(data.AsBuffer());
        await File.WriteAllBytesAsync(path, secret.ToArray());
        return Open(data);
    }

    private static async Task<X509Certificate2?> LoadAsync(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var secret = await File.ReadAllBytesAsync(path);
            return Open((await new DataProtectionProvider().UnprotectAsync(secret.AsBuffer())).ToArray());
        }
        catch (Exception)
        {
            // Damaged, or made by another Windows user. A new certificate only costs one more warning in Safari.
            return null;
        }
    }

    private static byte[] Create(IPAddress address, DateTimeOffset now)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=iBackup", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        // A day of slack covers a phone whose clock is behind.
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(-1) + Lifetime);
        return certificate.Export(X509ContentType.Pfx);
    }

    // Windows TLS cannot use keys that exist only in memory. This key file is removed when the certificate is disposed.
    private static X509Certificate2 Open(byte[] data) => new(data, (string?)null, X509KeyStorageFlags.UserKeySet);
}
