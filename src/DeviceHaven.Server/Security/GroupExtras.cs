using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;

namespace DeviceHaven.Server.Security;

/// <summary>Public certificates a group's PCs trust. Everything about one comes from the file itself, never from what the console says.</summary>
public static class Certificates
{
    /// <summary>The certificate in a .cer/.crt/.pem file (DER bytes or PEM text), or why it can't be used.</summary>
    public static (CertificateSetting? Certificate, string? Error) FromFile(string store, byte[] file)
    {
        if (!DeployRules.Stores.ContainsKey(store)) return (null, "Choose where the certificate goes.");
        if (file.Length is 0 or > 64 * 1024) return (null, "That's not a certificate file (they're a few kilobytes).");
        var der = file;
        var text = Encoding.ASCII.GetString(file);
        if (text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            if (text.Contains("PRIVATE KEY", StringComparison.Ordinal)) return (null, "That file holds a private key. Use the public certificate only (.cer or .crt).");
            var start = text.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal);
            if (start < 0) return (null, "That file doesn't hold a certificate.");
            var body = text[(start + 27)..];
            var end = body.IndexOf("-----END CERTIFICATE-----", StringComparison.Ordinal);
            if (end < 0) return (null, "That certificate file is cut short.");
            try { der = Convert.FromBase64String(body[..end]); }
            catch (FormatException) { return (null, "That certificate file is damaged."); }
        }
        return Read(store, der) is { } c ? (c, null) : (null, "That file isn't a certificate Windows can use. Export the public certificate as .cer (DER or Base-64).");
    }

    /// <summary>Re-reads a stored certificate from its own bytes; null if they aren't one.</summary>
    public static CertificateSetting? Read(CertificateSetting c)
    {
        if (!DeployRules.Stores.ContainsKey(c.Store)) return null;
        try { return Read(c.Store, Convert.FromBase64String(c.Data)); }
        catch (FormatException) { return null; }
    }

    private static CertificateSetting? Read(string store, byte[] der)
    {
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(der);
            if (cert.HasPrivateKey) return null;
            return new CertificateSetting(store, cert.Thumbprint.ToUpperInvariant(), cert.GetNameInfo(X509NameType.SimpleName, false) is { Length: > 0 } n ? n : cert.Subject,
                new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero), Convert.ToBase64String(cert.RawData));
        }
        catch (CryptographicException) { return null; }
    }
}

/// <summary>Keeps Wi-Fi passwords encrypted at rest; the console never gets them back.</summary>
public sealed class WifiSecrets(IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("DeviceHaven.Wifi.v1");

    /// <summary>
    /// What the console sent, ready to store: a new password is encrypted, and a blank one keeps
    /// the password already stored for that network. Error when a secured network has no password.
    /// </summary>
    public (UpdatePolicy Policy, string? Error) Seal(UpdatePolicy incoming, UpdatePolicy existing)
    {
        var stored = (existing.Wifi ?? []).Where(w => w.Secret is not null).ToDictionary(w => w.Ssid, w => w, StringComparer.Ordinal);
        var sealedList = new List<WifiNetwork>();
        foreach (var w in incoming.Wifi ?? [])
        {
            if (!DeployRules.IsSsid(w.Ssid)) return (incoming, $"\"{w.Ssid}\" isn't a Wi-Fi name Windows can use (up to 32 characters, no quotes).");
            var security = DeployRules.Security.All.Contains(w.Security) ? w.Security : DeployRules.Security.Wpa2;
            string? secret = null;
            if (security != DeployRules.Security.Open)
            {
                if (!string.IsNullOrEmpty(w.Password))
                {
                    if (!DeployRules.IsWifiPassword(security, w.Password)) return (incoming, $"The password for {w.Ssid} needs 8 to 63 characters.");
                    secret = _protector.Protect(w.Password);
                }
                else if (stored.TryGetValue(w.Ssid, out var kept)) secret = kept.Secret;
                else return (incoming, $"Enter the password for {w.Ssid}.");
            }
            sealedList.Add(new WifiNetwork(w.Ssid, security, w.Hidden, w.AutoConnect, Secret: secret));
        }
        return (incoming with { Wifi = sealedList }, null);
    }

    /// <summary>For the console: no passwords, encrypted or not.</summary>
    public static UpdatePolicy ForConsole(UpdatePolicy policy) => policy with
    {
        Wifi = (policy.Wifi ?? []).Select(w => w with { Password = null, Secret = null, HasPassword = w.Secret is not null }).ToList(),
    };

    public string? Open(WifiNetwork network)
    {
        if (network.Secret is null) return null;
        try { return _protector.Unprotect(network.Secret); }
        catch (CryptographicException) { return null; }   // keys lost (restored without them): the network is left out until re-entered
    }
}
