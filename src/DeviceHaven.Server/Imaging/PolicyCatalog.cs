using System.Security.Cryptography;
using System.Text;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>
/// Settings a group can keep on its PCs. They're the same plain registry values the image builder
/// uses (so a setting baked into an image and the same setting as a policy match), plus security
/// settings. The agent writes them straight into the registry and puts them back if they're changed.
/// </summary>
public static class PolicyCatalog
{
    private static RegistryValue Dword(string hive, string path, string name, int value) => new(hive, path, name, "DWORD", value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private const string SystemPolicies = @"Microsoft\Windows\CurrentVersion\Policies\System";
    private const string Defender = @"Policies\Microsoft\Windows Defender";

    public static readonly IReadOnlyList<ImageTweak> Security =
    [
        new("defender-on", "Security", "Microsoft Defender protection",
            "Real-time protection, cloud protection and blocking of unwanted (PUA) apps stay on.",
            [Dword("SOFTWARE", Defender + @"\Real-Time Protection", "DisableRealtimeMonitoring", 0),
             Dword("SOFTWARE", Defender, "PUAProtection", 1),
             Dword("SOFTWARE", Defender + @"\Spynet", "SpynetReporting", 2)]),
        new("network-protection", "Security", "Block dangerous websites (network protection)",
            "Defender blocks connections to known scam and malware sites in every browser and app.",
            [Dword("SOFTWARE", Defender + @"\Windows Defender Exploit Guard\Network Protection", "EnableNetworkProtection", 1)]),
        new("firewall-on", "Security", "Firewall on",
            "Windows Firewall stays on for domain, private and public networks.",
            [Dword("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\DomainProfile", "EnableFirewall", 1),
             Dword("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\PrivateProfile", "EnableFirewall", 1),
             Dword("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\PublicProfile", "EnableFirewall", 1)]),
        new("uac-on", "Security", "User Account Control on",
            "Admin changes always ask first, on the secure desktop.",
            [Dword("SOFTWARE", SystemPolicies, "EnableLUA", 1),
             Dword("SOFTWARE", SystemPolicies, "ConsentPromptBehaviorAdmin", 5),
             Dword("SOFTWARE", SystemPolicies, "PromptOnSecureDesktop", 1)]),
        new("smb1-off", "Security", "Turn off SMBv1 file sharing",
            "The old file-sharing protocol WannaCry spread through. Nothing current needs it.",
            [Dword("SYSTEM", @"ControlSet001\Services\LanmanServer\Parameters", "SMB1", 0)]),
        new("autorun-off", "Security", "Turn off AutoRun",
            "USB sticks and discs don't start anything by themselves.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255),
             Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoAutorun", 1)]),
        new("lock-idle", "Security", "Lock after 15 minutes idle",
            "The PC locks itself when nobody has used it for 15 minutes.",
            [Dword("SOFTWARE", SystemPolicies, "InactivityTimeoutSecs", 900)]),
        new("llmnr-off", "Security", "Turn off LLMNR name lookups",
            "Stops an old way of finding PCs that attackers on the same network can abuse.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0)]),
        new("lsa-protection", "Security", "Protect saved sign-ins (LSA protection)",
            "Makes it much harder for malware to steal passwords from memory. Takes effect after a restart.",
            [Dword("SYSTEM", @"ControlSet001\Control\Lsa", "RunAsPPL", 1)]),
        new("rdp-off", "Security", "Turn off Remote Desktop",
            "Nobody can connect with Remote Desktop. DeviceHaven's remote screen still works.",
            [Dword("SYSTEM", @"ControlSet001\Control\Terminal Server", "fDenyTSConnections", 1)]),
        new("rdp-nla", "Security", "Remote Desktop needs sign-in first (NLA)",
            "If Remote Desktop is on, people must sign in before they see the PC.",
            [Dword("SYSTEM", @"ControlSet001\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication", 1)]),
        new("no-autoreboot", "Updates", "No automatic restarts while someone is signed in",
            "Windows Update waits for the person instead of restarting under them. DeviceHaven's restart prompts still work.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoRebootWithLoggedOnUsers", 1)]),
    ];

    /// <summary>Everything a policy can include: the security settings, then the image settings.</summary>
    public static readonly IReadOnlyList<ImageTweak> Items = [.. Security, .. ImageCatalog.Tweaks];

    private static readonly Dictionary<string, ImageTweak> ById = Items.ToDictionary(t => t.Id, StringComparer.Ordinal);

    public static bool IsKnown(string id) => ById.ContainsKey(id);

    /// <summary>The registry values a group's PCs should have, and a fingerprint of the set.</summary>
    public static PolicyPayload Resolve(UpdatePolicy policy)
    {
        var values = new List<RegistryValue>();
        foreach (var id in policy.Settings ?? [])
            if (ById.TryGetValue(id, out var item)) values.AddRange(item.Values);
        values.AddRange((policy.Registry ?? []).Where(ImageRules.IsValid));
        // The last one wins when two settings write the same value.
        values = values.GroupBy(v => (v.Hive, v.Path.ToUpperInvariant(), v.Name.ToUpperInvariant())).Select(g => g.Last()).ToList();
        var text = string.Join('\n', values.Select(v => $"{v.Hive}|{v.Path}|{v.Name}|{v.Type}|{v.Value}"));
        return new PolicyPayload(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32], values);
    }
}
