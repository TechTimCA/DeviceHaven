using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DeviceHaven.Shared;

/// <summary>A BitLocker recovery password the PC holds for one drive, sent only to your own server.</summary>
public sealed record RecoveryKey(string Volume, string ProtectorId, string Password);

/// <summary>Command payload: set a new random password on the managed local admin account.</summary>
public sealed record AdminRotatePayload(Guid RotationId, string Account, int Length);

/// <summary>Sent to the server (and confirmed by it) before the password is put on the account.</summary>
public sealed record AdminPasswordEscrow(Guid RotationId, string Account, string Password);

/// <summary>Sent after the password was set (or setting it failed).</summary>
public sealed record AdminPasswordApplied(Guid RotationId, bool Applied, string? Message);

/// <summary>The settings a PC's group wants on it. Hash identifies the set, so unchanged sets aren't sent again.</summary>
public sealed record PolicyPayload(string Hash, IReadOnlyList<RegistryValue> Values,
    IReadOnlyList<PrinterSetting>? Printers = null, IReadOnlyList<WifiSetting>? Wifi = null, IReadOnlyList<CertificateSetting>? Certificates = null,
    AdminRightsSetting? AdminRights = null);

/// <summary>How applying the group's settings went. Extras: the agent also puts on printers, Wi-Fi and certificates.</summary>
/// <summary>
/// What the agent did with the settings. <see cref="Corrected"/> lists values (Hive\Path|Name) that had been
/// changed on the PC since the last check and were put back: drift.
/// </summary>
public sealed record PolicyReport(string Hash, int Applied, int Failed, IReadOnlyList<string>? Errors, DateTimeOffset At, bool Extras = false,
    IReadOnlyList<string>? Corrected = null);

/// <summary>Security facts the agent reads with the inventory. Null means "couldn't tell".</summary>
public sealed record SecurityInfo(
    bool? SecureBoot = null,
    bool? Tpm = null,
    bool? FirewallDomain = null,
    bool? FirewallPrivate = null,
    bool? FirewallPublic = null,
    bool? UacOn = null,
    bool? Smb1On = null,
    bool? RemoteDesktopOn = null,
    bool? AutoRunOff = null,
    bool? LsaProtection = null,
    bool? GuestEnabled = null,
    IReadOnlyList<string>? LocalAdmins = null,
    int? DefenderSignatureAgeDays = null);

public static partial class RecoveryKeys
{
    /// <summary>The 48-digit form BitLocker shows: eight groups of six digits.</summary>
    public static bool IsPassword(string value) => PasswordPattern().IsMatch(value);

    public static bool IsProtectorId(string value) => IdPattern().IsMatch(value);

    /// <summary>
    /// Reads manage-bde's list of recovery passwords. Each protector prints its ID in braces and,
    /// a line or two later, the password; both patterns are the same in every Windows language.
    /// </summary>
    public static IReadOnlyList<(string Id, string Password)> ParseManageBde(string output)
    {
        var found = new List<(string, string)>();
        string? id = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (FindId().Match(line) is { Success: true } idMatch) id = idMatch.Value.ToUpperInvariant();
            else if (id is not null && FindPassword().Match(line) is { Success: true } pw)
            {
                found.Add((id, pw.Value));
                id = null;
            }
        }
        return found;
    }

    /// <summary>A fingerprint of the keys, so the PC only sends them when they change.</summary>
    public static string Hash(IEnumerable<RecoveryKey> keys)
    {
        var text = string.Join('\n', keys.OrderBy(k => k.Volume, StringComparer.Ordinal).ThenBy(k => k.ProtectorId, StringComparer.Ordinal)
            .Select(k => $"{k.Volume}|{k.ProtectorId}|{k.Password}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    [GeneratedRegex(@"^\d{6}(-\d{6}){7}$")]
    private static partial Regex PasswordPattern();

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex FindId();

    [GeneratedRegex(@"\b\d{6}(-\d{6}){7}\b")]
    private static partial Regex FindPassword();
}

public static class AdminPasswords
{
    public const string DefaultAccount = "DHAdmin";

    /// <summary>A local account name Windows accepts.</summary>
    public static bool IsAccountName(string name) =>
        name.Length is > 0 and <= 20 && name.Trim() == name && !name.EndsWith('.')
        && !name.Any(c => char.IsControl(c) || "\"/\\[]:;|=,+*?<>@".Contains(c));

    // No look-alikes (0/O, 1/l/I), so it can be read out over the phone.
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Symbols = "!#%+-=?@^_";

    /// <summary>A random password with every character class, from the system's secure random source.</summary>
    public static string Generate(int length)
    {
        length = Math.Clamp(length, 14, 64);
        var all = Upper + Lower + Digits + Symbols;
        var chars = new char[length];
        chars[0] = Upper[RandomNumberGenerator.GetInt32(Upper.Length)];
        chars[1] = Lower[RandomNumberGenerator.GetInt32(Lower.Length)];
        chars[2] = Digits[RandomNumberGenerator.GetInt32(Digits.Length)];
        chars[3] = Symbols[RandomNumberGenerator.GetInt32(Symbols.Length)];
        for (var i = 4; i < length; i++) chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        RandomNumberGenerator.Shuffle(chars.AsSpan());
        return new string(chars);
    }
}

/// <summary>One line of a PC's security score.</summary>
public sealed record SecurityCheck(string Id, string Title, bool? Passed, int Weight, string Fix);

/// <summary>Score is null when the PC hasn't reported enough to judge (an older agent, or no inventory yet).</summary>
public sealed record SecurityScore(int? Score, IReadOnlyList<SecurityCheck> Checks);

/// <summary>
/// Scores a PC out of 100 from what it reported. Checks the PC couldn't answer
/// don't count either way, so a PC isn't marked down for something it can't tell us.
/// </summary>
public static class SecurityRules
{
    public sealed record Facts(
        InventorySnapshot? Inventory,
        bool RecoveryKeySaved,
        bool AdminPasswordManaged,
        int? PendingSecurityUpdateDays,
        bool RingInstallsSecurityUpdates = false);

    public static SecurityScore Score(Facts f)
    {
        var inv = f.Inventory;
        if (inv?.Linux is { } linux) return ScoreLinux(linux, f);
        if (inv?.Mac is { } mac) return ScoreMac(mac, f);
        var s = inv?.Security;
        var system = inv?.Disks.FirstOrDefault(d => d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
        bool? firewall = s is null || (s.FirewallDomain is null && s.FirewallPrivate is null && s.FirewallPublic is null) ? null
            : s.FirewallDomain != false && s.FirewallPrivate != false && s.FirewallPublic != false;
        bool? fewAdmins = s?.LocalAdmins is { } admins ? admins.Count <= 2 : null;
        var checks = new List<SecurityCheck>
        {
            new("bitlocker", "Main drive encrypted (BitLocker)", system?.BitLockerOn, 15,
                "Turn on BitLocker for drive C:. DeviceHaven then saves its recovery key."),
            new("recovery-key", "Recovery key saved in DeviceHaven", system?.BitLockerOn == true ? f.RecoveryKeySaved : null, 5,
                "The PC will send its key at its next inventory. If it has none, add a recovery password with manage-bde."),
            new("defender", "Virus protection on", inv?.DefenderRealTimeOn, 15,
                "Turn on real-time protection, or apply the \"Microsoft Defender protection\" policy."),
            new("defender-current", "Virus definitions up to date", s?.DefenderSignatureAgeDays is { } age ? age <= 3 : null, 5,
                "Check for updates, or let the Windows update rule install definition updates."),
            new("firewall", "Firewall on for every network type", firewall, 10,
                "Apply the \"Firewall on\" policy."),
            new("updates", "No security updates waiting over 14 days", f.PendingSecurityUpdateDays is { } d ? d <= 14 : null, 15,
                "Approve or install the waiting Windows updates."),
            new("secure-boot", "Secure Boot on", s?.SecureBoot, 5,
                "Turn on Secure Boot in the PC's firmware (UEFI) settings."),
            new("tpm", "TPM security chip ready", s?.Tpm, 5,
                "Turn on the TPM (PTT or fTPM) in the PC's firmware settings."),
            new("uac", "User Account Control on", s?.UacOn, 5,
                "Apply the \"User Account Control on\" policy."),
            new("smb1", "Old file sharing (SMBv1) off", s?.Smb1On is { } smb ? !smb : null, 5,
                "Apply the \"Turn off SMBv1 file sharing\" policy, and remove the SMB 1.0 feature if it is installed."),
            new("admin-password", "Local admin password managed", f.AdminPasswordManaged, 5,
                "Turn on local admin passwords for this PC's group."),
            new("few-admins", "Two or fewer local administrators", fewAdmins, 5,
                "Make everyday accounts standard users."),
            new("guest", "Guest account off", s?.GuestEnabled is { } g ? !g : null, 5,
                "Turn off the Guest account."),
        };
        var counted = checks.Where(c => c.Passed is not null).ToList();
        var possible = counted.Sum(c => c.Weight);
        int? score = inv is null || possible < 40 ? null : (int)Math.Round(100.0 * counted.Where(c => c.Passed == true).Sum(c => c.Weight) / possible);
        return new SecurityScore(score, checks);
    }

    /// <summary>A Linux computer: how it can be signed in to, its firewall, and its updates.</summary>
    private static SecurityScore ScoreLinux(LinuxHealth linux, Facts f)
    {
        var checks = new List<SecurityCheck>
        {
            new("updates", "No security updates waiting over 14 days", f.PendingSecurityUpdateDays is { } d ? d <= 14 : null, 15,
                "Install the waiting security updates on the Updates tab."),
            new("auto-updates", "Security updates install by themselves", f.RingInstallsSecurityUpdates || linux.AutomaticUpdates == true ? true : linux.PackageManager is null ? null : false, 10,
                "Turn on automatic security updates on the Linux tab of its update ring."),
            new("ssh-root", "root can't sign in over SSH with a password", linux.SshRoot is null ? null : linux.SshRoot != "yes", 15,
                "Set PermitRootLogin to prohibit-password in /etc/ssh/sshd_config, then reload SSH. Check first that you can sign in with a key."),
            new("ssh-passwords", "SSH accepts keys only", linux.SshPasswords is { } passwords ? !passwords : null, 10,
                "Set PasswordAuthentication and KbdInteractiveAuthentication to no in /etc/ssh/sshd_config, then reload SSH. Check first that you can sign in with a key."),
            new("firewall", "Firewall on", linux.FirewallOn, 10,
                "Turn on its firewall (ufw, firewalld, or the Proxmox firewall). Allow SSH first, so you don't lock yourself out."),
        };
        return Scored(checks);
    }

    /// <summary>A Mac: its disk, and the protections macOS has built in.</summary>
    private static SecurityScore ScoreMac(MacHealth mac, Facts f) => Scored(
    [
        new("filevault", "Disk encrypted (FileVault)", mac.FileVault, 20, "Turn on FileVault in System Settings > Privacy & Security, and keep its recovery key safe."),
        new("sip", "System Integrity Protection on", mac.Sip, 15, "Start the Mac in Recovery, open Terminal there and run: csrutil enable"),
        new("gatekeeper", "Only apps from known makers open (Gatekeeper)", mac.Gatekeeper, 10, "In System Settings > Privacy & Security, allow apps from the App Store and known developers only."),
        new("firewall", "Firewall on", mac.FirewallOn, 10, "Turn it on in System Settings > Network > Firewall."),
        new("auto-updates", "Security fixes install by themselves", mac.SecurityUpdates, 15, "Turn on macOS's own updates on the macOS tab of its update ring, or in System Settings > General > Software Update."),
        new("updates", "No security updates waiting over 14 days", f.PendingSecurityUpdateDays is { } d ? d <= 14 : null, 15, "Approve or install the waiting macOS updates."),
        new("few-admins", "Two or fewer administrators", mac.Admins is { Count: > 0 } admins ? admins.Count <= 2 : null, 5, "Make everyday accounts standard users in System Settings > Users & Groups."),
    ]);

    private static SecurityScore Scored(List<SecurityCheck> checks)
    {
        var counted = checks.Where(c => c.Passed is not null).ToList();
        var possible = counted.Sum(c => c.Weight);
        return new SecurityScore(possible < 25 ? null : (int)Math.Round(100.0 * counted.Where(c => c.Passed == true).Sum(c => c.Weight) / possible), checks);
    }
}
