using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

public static class AutoModes
{
    public const string Off = "off";
    public const string Security = "security";  // Windows: security, critical and Defender definition updates
    public const string Listed = "listed";      // Apps: only the apps on the group's list
    public const string All = "all";
}

/// <summary>
/// How a group's PCs get updates. Rings come from <see cref="WindowsDelayDays"/>
/// and <see cref="AppDelayDays"/>: a "Test" group with 0 days gets an update as
/// soon as it appears, "Everyone" with 3 days gets it three days later, once
/// the test PCs have had it.
/// </summary>
public sealed record UpdatePolicy(
    string WindowsAuto = AutoModes.Off,
    int WindowsDelayDays = 0,
    bool SkipDrivers = true,
    string AppsAuto = AutoModes.Off,
    IReadOnlyList<string>? AppAllowList = null,
    int AppDelayDays = 0,
    MaintenanceWindow? Window = null,
    bool RemoteUnattended = false,
    bool RemoteAtSignIn = false,
    AdminPasswordPolicy? AdminPassword = null,
    IReadOnlyList<string>? Settings = null,
    IReadOnlyList<RegistryValue>? Registry = null,
    IReadOnlyList<PrinterSetting>? Printers = null,
    IReadOnlyList<WifiNetwork>? Wifi = null,
    IReadOnlyList<CertificateSetting>? Certificates = null,
    IReadOnlyList<string>? BlockedApps = null,
    bool WindowsManaged = false,
    BrowserPolicy? Browser = null,
    AdminRightsPolicy? AdminRights = null,
    string? Stamp = null)   // configurations and their revisions, when the settings are a PC's (never stored)
{
    public static UpdatePolicy Default { get; } = new();

    public UpdatePolicy Normalize() => this with
    {
        WindowsAuto = WindowsAuto is AutoModes.Security or AutoModes.All ? WindowsAuto : AutoModes.Off,
        AppsAuto = AppsAuto is AutoModes.Listed or AutoModes.All ? AppsAuto : AutoModes.Off,
        WindowsDelayDays = Math.Clamp(WindowsDelayDays, 0, 60),
        AppDelayDays = Math.Clamp(AppDelayDays, 0, 60),
        AppAllowList = (AppAllowList ?? []).Select(a => a.Trim()).Where(a => a.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList(),
        AdminPassword = AdminPassword is { Enabled: true } a ? a.Normalize() : null,
        Settings = (Settings ?? []).Select(Imaging.PolicyCatalog.Normalize).OfType<string>()
            .DistinctBy(e => e.Split('=')[0], StringComparer.Ordinal).ToList(),
        Registry = (Registry ?? []).Where(ImageRules.IsValid).Take(100).ToList(),
        Printers = (Printers ?? [])
            .Select(p => p with { Name = p.Name?.Trim() ?? "", Address = p.Address?.Trim() ?? "", Driver = DeployRules.IsShared(p.Address?.Trim() ?? "") ? null : string.IsNullOrWhiteSpace(p.Driver) ? DeployRules.DefaultDriver : p.Driver.Trim() })
            .Where(p => DeployRules.IsPrinterName(p.Name) && DeployRules.IsPrinterAddress(p.Address) && (p.Driver is null || DeployRules.IsDriverName(p.Driver)))
            .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(DeployRules.MaxPrinters).ToList(),
        Wifi = (Wifi ?? [])
            .Select(w => w with { Security = DeployRules.Security.All.Contains(w.Security) ? w.Security : DeployRules.Security.Wpa2 })
            .Where(w => DeployRules.IsSsid(w.Ssid))
            .DistinctBy(w => w.Ssid, StringComparer.Ordinal).Take(DeployRules.MaxWifi).ToList(),
        Browser = Browser?.Normalize() is { IsEmpty: false } browser ? browser : null,
        AdminRights = AdminRights is { Enabled: true } rights ? rights.Normalize() : null,
        Stamp = null,
        BlockedApps = (BlockedApps ?? []).Select(AppBlocking.Normalize).Where(a => AppBlocking.IsFileName(a) && !AppBlocking.IsProtected(a))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(AppBlocking.MaxApps).ToList(),
        Certificates = (Certificates ?? []).Select(DeviceHaven.Server.Security.Certificates.Read).OfType<CertificateSetting>()
            .DistinctBy(c => (c.Store, c.Thumbprint)).Take(DeployRules.MaxCertificates).ToList(),
        Window = Window is { Days.Count: > 0 } w
            ? new MaintenanceWindow(w.Days.Where(d => d is >= 0 and <= 6).Distinct().Order().ToList(), Math.Clamp(w.StartHour, 0, 23), Math.Clamp(w.EndHour, 0, 23))
            : null,
    };
}

/// <summary>
/// A Wi-Fi network as the server keeps it. The console sends <see cref="Password"/> only when it
/// changes; the server keeps it encrypted in <see cref="Secret"/> and never sends either back,
/// only <see cref="HasPassword"/>.
/// </summary>
public sealed record WifiNetwork(string Ssid, string Security = DeployRules.Security.Wpa2, bool Hidden = false, bool AutoConnect = true,
    string? Password = null, string? Secret = null, bool HasPassword = false);

/// <summary>
/// A unique, random password on one local admin account per PC, kept (encrypted) on your server and
/// changed every <see cref="RotateDays"/> days, and again <see cref="AfterRevealHours"/> hours after someone looks at it.
/// </summary>
/// <summary>Only these accounts (and DeviceHaven's own admin-password account) may be local administrators.</summary>
public sealed record AdminRightsPolicy(bool Enabled = false, IReadOnlyList<string>? Allowed = null, bool KeepEntraRoles = true)
{
    public AdminRightsPolicy Normalize() => this with
    {
        Allowed = (Allowed ?? []).Select(a => a.Trim()).Where(AdminRules.IsEntry).Distinct(StringComparer.OrdinalIgnoreCase).Take(AdminRules.MaxAllowed).ToList(),
    };
}

public sealed record AdminPasswordPolicy(bool Enabled = false, string Account = AdminPasswords.DefaultAccount, int Length = 20, int RotateDays = 30, int AfterRevealHours = 8)
{
    public AdminPasswordPolicy Normalize() => this with
    {
        Account = AdminPasswords.IsAccountName(Account?.Trim() ?? "") ? Account!.Trim() : AdminPasswords.DefaultAccount,
        Length = Math.Clamp(Length, 14, 64),
        RotateDays = Math.Clamp(RotateDays, 1, 365),
        AfterRevealHours = Math.Clamp(AfterRevealHours, 1, 720),
    };
}

public sealed record GroupInfo(long Id, string Name, int DeviceCount, UpdatePolicy Policy, bool IsDefault, string? WindowText);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdatePolicy))]
internal sealed partial class GroupJson : JsonSerializerContext;

/// <summary>Device groups, their update policies, and the auto-approval rules.</summary>
public sealed partial class Store
{
    public const long DefaultGroupId = 1;

    public IReadOnlyList<GroupInfo> ListGroups()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT g.id, g.name, g.policy, (SELECT COUNT(*) FROM devices d WHERE COALESCE(d.group_id, 1) = g.id AND d.revoked = 0)
            FROM device_groups g ORDER BY g.id = 1 DESC, g.name COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<GroupInfo>();
        while (r.Read())
        {
            var policy = ReadPolicy(r.IsDBNull(2) ? null : r.GetString(2));
            list.Add(new GroupInfo(r.GetInt64(0), r.GetString(1), r.GetInt32(3), policy, r.GetInt64(0) == DefaultGroupId, policy.Window?.Describe()));
        }
        return list;
    }

    public long? CreateGroup(string name)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO device_groups (name, policy, created_at) VALUES ($n, $p, $now) ON CONFLICT(name) DO NOTHING RETURNING id";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(UpdatePolicy.Default, GroupJson.Default.UpdatePolicy));
        cmd.Parameters.AddWithValue("$now", Now);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    public bool UpdateGroup(long id, string name, UpdatePolicy policy)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE device_groups SET name = $n, policy = $p WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(policy.Normalize(), GroupJson.Default.UpdatePolicy));
        try { return cmd.ExecuteNonQuery() == 1; }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { return false; } // name taken
    }

    /// <summary>Deletes a group; its PCs move to the default group. The default group can't be deleted.</summary>
    public bool DeleteGroup(long id)
    {
        if (id == DefaultGroupId) return false;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET group_id = 1 WHERE group_id = $id; DELETE FROM device_groups WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetDeviceGroup(Guid deviceId, long groupId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET group_id = $g WHERE id = $d AND EXISTS (SELECT 1 FROM device_groups WHERE id = $g)";
        cmd.Parameters.AddWithValue("$g", groupId);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteNonQuery() == 1;
    }

    public (long Id, string Name, UpdatePolicy Policy) GetDeviceGroup(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT g.id, g.name, g.policy FROM devices d
            JOIN device_groups g ON g.id = COALESCE(d.group_id, 1) WHERE d.id = $d
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (DefaultGroupId, "Everyone", EffectivePolicy(deviceId, DefaultGroupId, UpdatePolicy.Default));
        var groupId = r.GetInt64(0);
        // The group's own settings, plus every configuration aimed at this PC.
        return (groupId, r.GetString(1), EffectivePolicy(deviceId, groupId, ReadPolicy(r.IsDBNull(2) ? null : r.GetString(2))));
    }

    /// <summary>The agent settings this PC should use: the global ones plus its group's maintenance window.</summary>
    public AgentSettings GetAgentSettingsFor(Guid deviceId) =>
        GetAgentSettings() with { Maintenance = GetDeviceGroup(deviceId).Policy.Window };

    private static UpdatePolicy ReadPolicy(string? json) =>
        (json is null ? null : JsonSerializer.Deserialize(json, GroupJson.Default.UpdatePolicy))?.Normalize() ?? UpdatePolicy.Default;

    /// <summary>
    /// Applies the PC's group policy: approves every waiting update that the
    /// rules allow and whose delay has passed. Updates you've already decided
    /// on (approved, installed, or failed) are left alone. Returns how many
    /// were approved.
    /// </summary>
    public int AutoApprove(Guid deviceId)
    {
        var (_, groupName, policy) = GetDeviceGroup(deviceId);
        if (policy.WindowsAuto == AutoModes.Off && policy.AppsAuto == AutoModes.Off && !policy.WindowsManaged) return 0;

        var now = Time.GetUtcNow();
        var items = new List<ApprovalItem>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT u.kind, u.key, u.severity, COALESCE(u.categories, ''), f.first_seen_at
                FROM device_updates u
                LEFT JOIN update_first_seen f ON f.kind = u.kind AND f.key = u.key
                WHERE u.device_id = $d
                  AND NOT EXISTS (SELECT 1 FROM update_approvals a WHERE a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key)
                  AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = u.kind AND x.key = u.key)
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var kind = r.GetString(0);
                var key = r.GetString(1);
                var severity = r.IsDBNull(2) ? null : r.GetString(2);
                var categories = r.GetString(3).Split('|', StringSplitOptions.RemoveEmptyEntries);
                var firstSeen = r.IsDBNull(4) ? now : DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var age = now - firstSeen;

                if (kind == UpdateKinds.Windows && Allows(policy, severity, categories, age))
                    items.Add(new ApprovalItem(kind, key, [deviceId]));
                else if (kind == UpdateKinds.App && AllowsApp(policy, key, age))
                    items.Add(new ApprovalItem(kind, key, [deviceId]));
            }
        }

        if (items.Count == 0) return 0;
        var count = Approve(items, $"auto-approve ({groupName})");
        if (count > 0)
            Audit($"auto-approve ({groupName})", "updates.auto_approved", deviceId.ToString(),
                string.Join(", ", items.Take(20).Select(i => $"{i.Kind}:{i.Key}")));
        return count;
    }

    internal static bool IsDriver(IEnumerable<string> categories) =>
        categories.Any(c => c.Contains("Driver", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSecurity(string? severity, IEnumerable<string> categories) =>
        !string.IsNullOrWhiteSpace(severity)
        || categories.Any(c => c.Contains("Security", StringComparison.OrdinalIgnoreCase)
                            || c.Contains("Critical", StringComparison.OrdinalIgnoreCase)
                            || c.Contains("Definition", StringComparison.OrdinalIgnoreCase));

    private static bool Allows(UpdatePolicy policy, string? severity, string[] categories, TimeSpan age)
    {
        // When only DeviceHaven installs updates, Windows no longer fetches virus definitions on its own schedule
        // through Windows Update, so they're approved as they arrive (Defender also updates them itself).
        if (policy.WindowsManaged && categories.Any(c => c.Contains("Definition", StringComparison.OrdinalIgnoreCase))) return true;
        if (policy.WindowsAuto == AutoModes.Off) return false;
        if (policy.SkipDrivers && IsDriver(categories)) return false;
        if (policy.WindowsAuto == AutoModes.Security && !IsSecurity(severity, categories)) return false;
        // Defender definitions come out several times a day; holding them back helps no one.
        var definitions = categories.Any(c => c.Contains("Definition", StringComparison.OrdinalIgnoreCase));
        return definitions || age >= TimeSpan.FromDays(policy.WindowsDelayDays);
    }

    private static bool AllowsApp(UpdatePolicy policy, string wingetId, TimeSpan age) =>
        policy.AppsAuto switch
        {
            AutoModes.All => true,
            AutoModes.Listed => (policy.AppAllowList ?? []).Contains(wingetId, StringComparer.OrdinalIgnoreCase),
            _ => false,
        } && age >= TimeSpan.FromDays(policy.AppDelayDays);

    /// <summary>Is the PC's maintenance window open now? (No window means any time.)</summary>
    public bool InMaintenanceWindow(Guid deviceId)
    {
        var window = GetDeviceGroup(deviceId).Policy.Window;
        return window is null || window.Contains(Time.GetLocalNow().DateTime);
    }
}
