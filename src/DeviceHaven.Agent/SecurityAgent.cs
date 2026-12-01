using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Interop;
using DeviceHaven.Shared;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeviceHaven.Agent;

/// <summary>What a setting was before a policy changed it, so removing the policy can put it back.</summary>
public sealed class PolicyBackup
{
    public bool Existed { get; set; }
    public string? Kind { get; set; }
    public string? Data { get; set; }
}

/// <summary>Reads the PC's BitLocker recovery passwords with manage-bde (part of Windows).</summary>
[SupportedOSPlatform("windows")]
public static class BitLockerKeys
{
    public static IReadOnlyList<RecoveryKey> Read(ILogger log)
    {
        var tool = Path.Combine(Environment.SystemDirectory, "manage-bde.exe");
        if (!File.Exists(tool)) return [];
        var keys = new List<RecoveryKey>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var letter = drive.Name.TrimEnd('\\');
            try
            {
                var start = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { "-protectors", "-get", letter, "-Type", "RecoveryPassword" }) start.ArgumentList.Add(a);
                using var p = Process.Start(start)!;
                var output = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } continue; }
                if (p.ExitCode != 0) continue;   // not encrypted, or no recovery password
                foreach (var (id, password) in RecoveryKeys.ParseManageBde(output.Result))
                    keys.Add(new RecoveryKey(letter, id, password));
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                log.LogDebug(ex, "Couldn't read BitLocker keys for {Drive}", letter);
            }
        }
        return keys;
    }
}

/// <summary>Security facts for the inventory, read from the registry, WMI and the local account list.</summary>
[SupportedOSPlatform("windows")]
public static class SecurityFacts
{
    public static SecurityInfo Read(ILogger log)
    {
        int? Dword(string path, string name)
        {
            try { return Registry.LocalMachine.OpenSubKey(path)?.GetValue(name) is int v ? v : null; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return null; }
        }
        bool KeyExists(string path)
        {
            try { using var k = Registry.LocalMachine.OpenSubKey(path); return k is not null; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return false; }
        }
        bool? Firewall(string policyName, string localName) =>
            (Dword($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{policyName}", "EnableFirewall")
             ?? Dword($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{localName}", "EnableFirewall")) is { } on ? on != 0 : null;

        bool? tpm = null;
        try
        {
            var row = Wmi.Query(@"root\CIMV2\Security\MicrosoftTpm", "SELECT IsEnabled_InitialValue, IsActivated_InitialValue FROM Win32_Tpm", TimeSpan.FromSeconds(10)).FirstOrDefault();
            tpm = row is null ? false : row.Flag("IsEnabled_InitialValue") == true && row.Flag("IsActivated_InitialValue") != false;
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException) { log.LogDebug(ex, "TPM query failed"); }

        int? signatureAge = null;
        try
        {
            var row = Wmi.Query(@"root\Microsoft\Windows\Defender", "SELECT AntivirusSignatureAge FROM MSFT_MpComputerStatus", TimeSpan.FromSeconds(10)).FirstOrDefault();
            if (row.Number("AntivirusSignatureAge") is long age and >= 0 and < 10_000) signatureAge = (int)age;
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException) { log.LogDebug(ex, "Defender query failed"); }

        var smb1Client = KeyExists(@"SYSTEM\CurrentControlSet\Services\mrxsmb10") && Dword(@"SYSTEM\CurrentControlSet\Services\mrxsmb10", "Start") != 4;
        var smb1Server = Dword(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1") == 1;
        List<NetApi.LocalUser>? users = null;
        List<string>? admins = null;
        try
        {
            users = NetApi.LocalUsers();
            admins = NetApi.LocalAdmins();
        }
        catch (Exception ex) when (ex is System.Security.Principal.IdentityNotMappedException or SystemException) { log.LogDebug(ex, "Local accounts unavailable"); }

        return new SecurityInfo(
            SecureBoot: Dword(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") is { } sb ? sb == 1 : null,
            Tpm: tpm,
            FirewallDomain: Firewall("DomainProfile", "DomainProfile"),
            FirewallPrivate: Firewall("PrivateProfile", "StandardProfile"),
            FirewallPublic: Firewall("PublicProfile", "PublicProfile"),
            UacOn: (Dword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA") ?? 1) != 0,
            Smb1On: smb1Client || smb1Server,
            RemoteDesktopOn: Dword(@"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections") is { } deny ? deny == 0 : null,
            AutoRunOff: Dword(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun") == 255,
            LsaProtection: Dword(@"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL") is 1 or 2,
            GuestEnabled: users?.FirstOrDefault(u => u.Rid == 501)?.Enabled ?? (users is null ? null : false),
            LocalAdmins: admins,
            DefenderSignatureAgeDays: signatureAge);
    }
}

/// <summary>
/// Puts the group's settings on the PC as plain registry values: machine settings straight into
/// HKLM, and per-user settings into every signed-in user's profile and the profile new users
/// start from. Run again every few minutes, so a setting someone changes back is corrected.
/// No scripts are involved.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class PolicyEngine(AgentStore store, ILogger log)
{
    public PolicyReport Apply(PolicyPayload policy)
    {
        var applied = 0;
        var failed = 0;
        var errors = new List<string>();
        var backups = store.ReadState().PolicyBackups;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in policy.Values.Where(ImageRules.IsValid))
        {
            try
            {
                if (v.Hive == "DEFAULTUSER")
                {
                    foreach (var (name, root) in UserHives())
                        using (root)
                        {
                            try { Write(root, v.Path, v, null); }
                            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                            {
                                log.LogDebug(ex, "Couldn't set {Name} for {Profile}", v.Name, name);
                            }
                        }
                }
                else
                {
                    var path = MachinePath(v);
                    wanted.Add(BackupKey(path, v.Name));
                    Write(Registry.LocalMachine, path, v, backups);
                }
                applied++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
            {
                failed++;
                if (errors.Count < 10) errors.Add($"{v.Hive}\\{v.Path}\\{v.Name}: {ex.Message}");
            }
        }

        // Settings taken out of the policy go back to how they were before DeviceHaven changed them.
        foreach (var key in backups.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            try
            {
                Restore(key, backups[key]);
                backups.Remove(key);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
            {
                log.LogWarning(ex, "Couldn't put back {Setting}", key);
            }
        }
        store.Update(s => s.PolicyBackups = backups);

        if (failed > 0) log.LogWarning("Policy: {Failed} setting(s) couldn't be applied", failed);
        return new PolicyReport(policy.Hash, applied, failed, errors.Count > 0 ? errors : null, DateTimeOffset.UtcNow);
    }

    private static string MachinePath(RegistryValue v) => v.Hive == "SYSTEM"
        ? @"SYSTEM\" + ControlSet().Replace(v.Path, "CurrentControlSet\\", 1)
        : @"SOFTWARE\" + v.Path;

    private static string BackupKey(string path, string name) => $"{path}|{name}";

    /// <summary>Sets one value if it differs. For machine values, remembers what was there first.</summary>
    private static void Write(RegistryKey root, string path, RegistryValue v, Dictionary<string, PolicyBackup>? backups)
    {
        using var key = root.CreateSubKey(path, writable: true);
        var current = key.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        object value = v.Type == "DWORD"
            ? unchecked((int)(uint.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? u : (uint)int.Parse(v.Value, CultureInfo.InvariantCulture)))
            : v.Value;
        var kind = v.Type == "DWORD" ? RegistryValueKind.DWord : RegistryValueKind.String;
        if (current is not null && current.Equals(value) && key.GetValueKind(v.Name) == kind) return;

        if (backups is not null && !backups.ContainsKey(BackupKey(path, v.Name)))
        {
            backups[BackupKey(path, v.Name)] = current is null
                ? new PolicyBackup { Existed = false }
                : new PolicyBackup { Existed = true, Kind = key.GetValueKind(v.Name).ToString(), Data = Convert.ToString(current, CultureInfo.InvariantCulture) };
        }
        key.SetValue(v.Name, value, kind);
    }

    private static void Restore(string backupKey, PolicyBackup backup)
    {
        var split = backupKey.LastIndexOf('|');
        var (path, name) = (backupKey[..split], backupKey[(split + 1)..]);
        using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
        if (key is null) return;
        if (!backup.Existed) { key.DeleteValue(name, throwOnMissingValue: false); return; }
        if (backup.Kind == nameof(RegistryValueKind.DWord) && int.TryParse(backup.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
            key.SetValue(name, d, RegistryValueKind.DWord);
        else if (backup.Kind is nameof(RegistryValueKind.String) or nameof(RegistryValueKind.ExpandString))
            key.SetValue(name, backup.Data ?? "", Enum.Parse<RegistryValueKind>(backup.Kind));
    }

    /// <summary>Every signed-in user's settings, and the default profile new users are made from.</summary>
    private IEnumerable<(string Name, RegistryKey Key)> UserHives()
    {
        foreach (var sid in Registry.Users.GetSubKeyNames().Where(n => UserSid().IsMatch(n)))
        {
            RegistryKey? key = null;
            try { key = Registry.Users.OpenSubKey(sid, writable: true); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { log.LogDebug(ex, "Can't open {Sid}", sid); }
            if (key is not null) yield return (sid, key);
        }

        var defaultProfile = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList")?.GetValue("Default") as string;
        var hive = defaultProfile is null ? null : Path.Combine(Environment.ExpandEnvironmentVariables(defaultProfile), "NTUSER.DAT");
        if (hive is not null && File.Exists(hive) && RegLoadAppKeyW(hive, out var handle, 0xF003F /* KEY_ALL_ACCESS */, 0, 0) == 0)
            yield return ("Default", RegistryKey.FromHandle(new SafeRegistryHandle(handle, ownsHandle: true)));
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegLoadAppKeyW(string file, out nint key, uint access, uint options, uint reserved);

    [GeneratedRegex(@"^S-1-5-21-[\d-]+$")]
    private static partial Regex UserSid();

    [GeneratedRegex(@"^ControlSet00\d\\", RegexOptions.IgnoreCase)]
    private static partial Regex ControlSet();
}
