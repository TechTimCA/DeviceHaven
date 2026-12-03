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
            RemoteDesktopOn: (Dword(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services", "fDenyTSConnections")
                ?? Dword(@"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections")) is { } deny ? deny == 0 : null,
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
    private readonly LocalGpo _gpo = new(log);
    private readonly DeviceItems _items = new(store, log);

    /// <summary>A value under a Policies key: Windows treats it as policy (greyed out, "managed by your organization").</summary>
    public static bool IsPolicyPath(string path) =>
        path.StartsWith(@"Policies\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"Software\Policies\", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\CurrentVersion\Policies\", StringComparison.OrdinalIgnoreCase);

    public PolicyReport Apply(PolicyPayload policy)
    {
        var applied = 0;
        var failed = 0;
        var errors = new List<string>();
        var state = store.ReadState();
        var backups = state.PolicyBackups;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // On a recheck of the same settings, a value that has to be written again was changed by something
        // else on the PC since the last check: report it as drift.
        var recheck = state.PolicyResult is { } last && last.Hash == policy.Hash && last.Failed == 0;
        var corrected = new List<string>();
        // Values that name the agent's own folder (blocked programs run the tray's message) get it filled in here.
        var valid = policy.Values.Where(ImageRules.IsValid)
            .Select(v => v.Value.Contains(AppBlocking.AgentDirToken, StringComparison.Ordinal) ? v with { Value = v.Value.Replace(AppBlocking.AgentDirToken, AppContext.BaseDirectory, StringComparison.Ordinal) } : v)
            .ToList();

        // 1. Local Group Policy, exactly as gpedit.msc writes it: this is what makes Windows treat
        //    the settings as policy, list them in gpresult and reapply them on its own.
        try
        {
            var machine = valid.Where(v => v.Hive != "DEFAULTUSER").Select(v => PolEntry.From(MachinePath(v), v)).ToList();
            var user = valid.Where(v => v.Hive == "DEFAULTUSER").Select(v => PolEntry.From(v.Path, v)).ToList();
            var machineChanged = _gpo.Update(true, machine, state.GpoMachine.ToHashSet());
            _gpo.Update(false, user, state.GpoUser.ToHashSet());
            store.Update(s => { s.GpoMachine = machine.Select(e => e.Id).ToList(); s.GpoUser = user.Select(e => e.Id).ToList(); });
            if (machineChanged) _gpo.Refresh();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidDataException)
        {
            failed++;
            errors.Add($"Local Group Policy: {ex.Message}");
            log.LogError(ex, "Couldn't write local Group Policy");
        }

        // 2. The same values straight into the registry, so they take effect now (Group Policy
        //    reaches signed-in users only at its next refresh) and are put back between refreshes.
        var userWanted = valid.Where(v => v.Hive == "DEFAULTUSER" && IsPolicyPath(v.Path)).Select(v => $"{v.Path}|{v.Name}").ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var v in valid)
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
                    if (Write(Registry.LocalMachine, path, v, backups) && recheck && corrected.Count < 50)
                        corrected.Add($@"{v.Hive}\{v.Path}|{v.Name}");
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
        // Per-user policies taken out of the set come off every profile (as Group Policy does). Per-user
        // preferences that aren't policies are left as they are, like a GPO's.
        foreach (var gone in state.UserPolicyValues.Where(k => !userWanted.Contains(k)).ToList())
        {
            var split = gone.LastIndexOf('|');
            foreach (var (_, root) in UserHives())
                using (root)
                {
                    try { using var key = root.OpenSubKey(gone[..split], writable: true); key?.DeleteValue(gone[(split + 1)..], throwOnMissingValue: false); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { log.LogDebug(ex, "Couldn't remove {Value}", gone); }
                }
        }
        store.Update(s => { s.PolicyBackups = backups; s.UserPolicyValues = userWanted.ToList(); });

        // 3. Printers, Wi-Fi networks and certificates.
        try
        {
            var (itemsApplied, itemsFailed) = _items.Apply(policy, errors);
            applied += itemsApplied;
            failed += itemsFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            failed++;
            errors.Add($"Printers, Wi-Fi and certificates: {ex.Message}");
            log.LogError(ex, "Couldn't apply printers, Wi-Fi or certificates");
        }

        if (failed > 0) log.LogWarning("Policy: {Failed} setting(s) couldn't be applied", failed);
        if (corrected.Count > 0) log.LogWarning("Policy: {Count} setting(s) had been changed on this PC and were put back", corrected.Count);
        return new PolicyReport(policy.Hash, applied, failed, errors.Count > 0 ? errors.Take(10).ToList() : null, DateTimeOffset.UtcNow, Extras: true,
            Corrected: corrected.Count > 0 ? corrected : null);
    }

    private static string MachinePath(RegistryValue v) => v.Hive == "SYSTEM"
        ? @"SYSTEM\" + ControlSet().Replace(v.Path, "CurrentControlSet\\", 1)
        : @"SOFTWARE\" + v.Path;

    private static string BackupKey(string path, string name) => $"{path}|{name}";

    /// <summary>Sets one value if it differs. For machine values, remembers what was there first.</summary>
    /// <summary>Sets one value. True when it had to change something.</summary>
    private static bool Write(RegistryKey root, string path, RegistryValue v, Dictionary<string, PolicyBackup>? backups)
    {
        using var key = root.CreateSubKey(path, writable: true);
        var current = key.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        object value = v.Type == "DWORD"
            ? unchecked((int)(uint.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? u : (uint)int.Parse(v.Value, CultureInfo.InvariantCulture)))
            : v.Value;
        var kind = v.Type == "DWORD" ? RegistryValueKind.DWord : RegistryValueKind.String;
        if (current is not null && current.Equals(value) && key.GetValueKind(v.Name) == kind) return false;

        if (backups is not null && !backups.ContainsKey(BackupKey(path, v.Name)))
        {
            backups[BackupKey(path, v.Name)] = current is null
                ? new PolicyBackup { Existed = false }
                : new PolicyBackup { Existed = true, Kind = key.GetValueKind(v.Name).ToString(), Data = Convert.ToString(current, CultureInfo.InvariantCulture) };
        }
        key.SetValue(v.Name, value, kind);
        return true;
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
