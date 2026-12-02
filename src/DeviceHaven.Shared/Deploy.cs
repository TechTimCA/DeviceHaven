using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DeviceHaven.Shared;

/// <summary>
/// A printer a group puts on its PCs, for everyone who signs in: a network printer by IP address
/// or name (<see cref="Address"/> like 192.168.1.40), or a shared printer on a print server
/// (<see cref="Address"/> like \\printsrv\Office).
/// </summary>
public sealed record PrinterSetting(string Name, string Address, string? Driver = null);

/// <summary>A Wi-Fi network a group's PCs know, for every user. Password travels only to the PCs, over the pinned connection.</summary>
public sealed record WifiSetting(string Ssid, string Security, string? Password = null, bool Hidden = false, bool AutoConnect = true);

/// <summary>A public certificate a group's PCs trust (a company root CA, say). <see cref="Data"/> is the DER file in base64.</summary>
public sealed record CertificateSetting(string Store, string Thumbprint, string Subject, DateTimeOffset NotAfter, string Data);

public static partial class DeployRules
{
    public const int MaxPrinters = 20;
    public const int MaxWifi = 10;
    public const int MaxCertificates = 20;

    /// <summary>Works with most office laser printers; ships with Windows 10 and 11.</summary>
    public const string DefaultDriver = "Microsoft PCL6 Class Driver";

    /// <summary>Drivers that ship with Windows; any driver already on the PC (put there by a package, say) works too.</summary>
    public static readonly IReadOnlyList<string> WindowsDrivers =
        [DefaultDriver, "Microsoft PS Class Driver", "Microsoft IPP Class Driver", "Generic / Text Only"];

    public static class Security
    {
        public const string Wpa2 = "wpa2";
        public const string Wpa3 = "wpa3";
        public const string Open = "open";
        public static readonly IReadOnlyList<string> All = [Wpa2, Wpa3, Open];
    }

    /// <summary>Certificate stores on the PC (local machine): store name and what to call it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Stores = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Root"] = "Trusted root certificates",
        ["CA"] = "Intermediate certificates",
        ["TrustedPublisher"] = "Trusted publishers",
        ["TrustedPeople"] = "Trusted people",
    };

    public static bool IsShared(string address) => address.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>Windows printer names can't hold \ or , and the spooler limits them to 220 characters.</summary>
    public static bool IsPrinterName(string? name) =>
        name is { Length: > 0 and <= 100 } && name.Trim() == name && !name.Any(c => char.IsControl(c) || c is '\\' or ',' or '"');

    public static bool IsPrinterAddress(string? address)
    {
        if (address is null || address.Length is 0 or > 260) return false;
        if (IsShared(address)) return SharedPattern().IsMatch(address);
        return IPAddress.TryParse(address, out _) || HostPattern().IsMatch(address);
    }

    public static bool IsDriverName(string? driver) =>
        driver is { Length: > 0 and <= 200 } && driver.Trim() == driver && !driver.Any(c => char.IsControl(c) || c == '"');

    /// <summary>1 to 32 bytes, as Wi-Fi allows; no quotes, which netsh can't take.</summary>
    public static bool IsSsid(string? ssid) =>
        ssid is { Length: > 0 } && Encoding.UTF8.GetByteCount(ssid) <= 32 && !ssid.Any(c => char.IsControl(c) || c == '"');

    /// <summary>WPA passphrases are 8 to 63 printable characters, or a 64-digit hex key. Open networks have none.</summary>
    public static bool IsWifiPassword(string security, string? password) => security == Security.Open
        ? string.IsNullOrEmpty(password)
        : password is { Length: >= 8 and <= 63 } && password.All(c => c is >= ' ' and <= '~') || password is { Length: 64 } && password.All(char.IsAsciiHexDigit);

    /// <summary>Identifies a printer's set-up, so the PC only redoes it when something changed.</summary>
    public static string Fingerprint(PrinterSetting p) => Hash($"{p.Name}|{p.Address}|{p.Driver}");

    /// <summary>Identifies a network's set-up, password included (hashed, never stored as it is).</summary>
    public static string Fingerprint(WifiSetting w) => Hash($"{w.Ssid}|{w.Security}|{w.Password}|{w.Hidden}|{w.AutoConnect}");

    public static string PortName(string address) => "DH_" + address;

    /// <summary>The key Windows keeps a per-machine printer connection under (\\server\printer becomes ,,server,printer).</summary>
    public static string ConnectionKey(string address) => address.Replace('\\', ',');

    /// <summary>A Windows Wi-Fi profile (as netsh wlan add profile takes) for a personal or open network.</summary>
    public static string WifiProfileXml(WifiSetting w)
    {
        XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";
        var (authentication, encryption) = w.Security switch
        {
            Security.Wpa3 => ("WPA3SAE", "AES"),
            Security.Open => ("open", "none"),
            _ => ("WPA2PSK", "AES"),
        };
        var security = new XElement(ns + "security",
            new XElement(ns + "authEncryption",
                new XElement(ns + "authentication", authentication),
                new XElement(ns + "encryption", encryption),
                new XElement(ns + "useOneX", "false")));
        if (w.Security != Security.Open)
            security.Add(new XElement(ns + "sharedKey",
                new XElement(ns + "keyType", w.Password is { Length: 64 } ? "networkKey" : "passPhrase"),
                new XElement(ns + "protected", "false"),
                new XElement(ns + "keyMaterial", w.Password)));
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "WLANProfile",
                new XElement(ns + "name", w.Ssid),
                new XElement(ns + "SSIDConfig",
                    new XElement(ns + "SSID",
                        new XElement(ns + "hex", Convert.ToHexString(Encoding.UTF8.GetBytes(w.Ssid))),
                        new XElement(ns + "name", w.Ssid)),
                    new XElement(ns + "nonBroadcast", w.Hidden ? "true" : "false")),
                new XElement(ns + "connectionType", "ESS"),
                new XElement(ns + "connectionMode", w.AutoConnect ? "auto" : "manual"),
                new XElement(ns + "MSM", security)));
        return doc.Declaration + "\r\n" + doc.ToString();
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];

    [GeneratedRegex(@"^\\\\[A-Za-z0-9][A-Za-z0-9.-]{0,252}\\[^\\/:*?""<>|,]{1,200}$")]
    private static partial Regex SharedPattern();

    [GeneratedRegex(@"^(?=.{1,253}$)[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9]([A-Za-z0-9-]{0,62}))*$")]
    private static partial Regex HostPattern();
}
