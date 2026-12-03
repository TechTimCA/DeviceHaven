using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// The kinds of configuration. Each one holds only its own part of <see cref="UpdatePolicy"/>, so a PC's
/// settings are its group's own (update rules, maintenance window) plus every configuration aimed at it.
/// </summary>
public static class ConfigurationTypes
{
    public const string Policies = "policies";             // Windows settings from the catalog, and registry values
    public const string WindowsUpdate = "windows-update";  // only DeviceHaven installs Windows updates
    public const string Printers = "printers";
    public const string Wifi = "wifi";
    public const string Certificates = "certificates";
    public const string Browser = "browser";               // Chrome and Edge
    public const string AdminRights = "admin-rights";      // who may be a local administrator
    public const string ProgramsUsb = "programs-usb";      // blocked programs and USB drives
    public const string AdminPassword = "admin-password";  // a managed local admin password (like LAPS)
    public const string RemoteAccess = "remote-access";    // unattended remote screen

    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Policies] = "Windows settings",
        [WindowsUpdate] = "Windows Update control",
        [Printers] = "Printers",
        [Wifi] = "Wi-Fi",
        [Certificates] = "Certificates",
        [Browser] = "Chrome and Edge",
        [AdminRights] = "Local administrators",
        [ProgramsUsb] = "Programs and USB drives",
        [AdminPassword] = "Local admin password",
        [RemoteAccess] = "Remote access",
    };

    public static bool IsKnown(string type) => Names.ContainsKey(type);

    private static readonly HashSet<string> UsbSettings = ["usb-block", "usb-read-only"];

    /// <summary>Only the part of the settings this type owns; everything else is cleared.</summary>
    public static UpdatePolicy Keep(string type, UpdatePolicy p)
    {
        var settings = (p.Settings ?? []).ToList();
        static bool IsUsb(string s) => UsbSettings.Contains(s.Split('=')[0]);
        return type switch
        {
            Policies => new UpdatePolicy(Settings: settings.Where(s => !IsUsb(s)).ToList(), Registry: p.Registry),
            WindowsUpdate => new UpdatePolicy(WindowsManaged: true),
            Printers => new UpdatePolicy(Printers: p.Printers),
            Wifi => new UpdatePolicy(Wifi: p.Wifi),
            Certificates => new UpdatePolicy(Certificates: p.Certificates),
            Browser => new UpdatePolicy(Browser: p.Browser),
            AdminRights => new UpdatePolicy(AdminRights: p.AdminRights is { } a ? a with { Enabled = true } : new AdminRightsPolicy(true)),
            ProgramsUsb => new UpdatePolicy(Settings: settings.Where(IsUsb).ToList(), BlockedApps: p.BlockedApps),
            AdminPassword => new UpdatePolicy(AdminPassword: (p.AdminPassword ?? new AdminPasswordPolicy()) with { Enabled = true }),
            RemoteAccess => new UpdatePolicy(RemoteUnattended: p.RemoteUnattended, RemoteAtSignIn: p.RemoteAtSignIn),
            _ => UpdatePolicy.Default,
        };
    }

    /// <summary>Whether a group's settings have anything of this type (used when moving groups to configurations).</summary>
    public static bool Has(string type, UpdatePolicy p) => type switch
    {
        Policies => (p.Settings ?? []).Any(s => !UsbSettings.Contains(s.Split('=')[0])) || (p.Registry?.Count ?? 0) > 0,
        WindowsUpdate => p.WindowsManaged,
        Printers => (p.Printers?.Count ?? 0) > 0,
        Wifi => (p.Wifi?.Count ?? 0) > 0,
        Certificates => (p.Certificates?.Count ?? 0) > 0,
        Browser => p.Browser is not null,
        AdminRights => p.AdminRights is { Enabled: true },
        ProgramsUsb => (p.Settings ?? []).Any(s => UsbSettings.Contains(s.Split('=')[0])) || (p.BlockedApps?.Count ?? 0) > 0,
        AdminPassword => p.AdminPassword is { Enabled: true },
        RemoteAccess => p.RemoteUnattended || p.RemoteAtSignIn,
        _ => false,
    };

    /// <summary>The group's settings with this type's part taken out (it now lives in a configuration).</summary>
    public static UpdatePolicy Without(string type, UpdatePolicy p)
    {
        static bool IsUsb(string s) => UsbSettings.Contains(s.Split('=')[0]);
        return type switch
        {
            Policies => p with { Settings = (p.Settings ?? []).Where(IsUsb).ToList(), Registry = [] },
            WindowsUpdate => p with { WindowsManaged = false },
            Printers => p with { Printers = [] },
            Wifi => p with { Wifi = [] },
            Certificates => p with { Certificates = [] },
            Browser => p with { Browser = null },
            AdminRights => p with { AdminRights = null },
            ProgramsUsb => p with { Settings = (p.Settings ?? []).Where(s => !IsUsb(s)).ToList(), BlockedApps = [] },
            AdminPassword => p with { AdminPassword = null },
            RemoteAccess => p with { RemoteUnattended = false, RemoteAtSignIn = false },
            _ => p,
        };
    }

    /// <summary>
    /// Adds a configuration's part on top of what's there. Lists add up (a later item with the same name
    /// replaces an earlier one); switches that lock things down win; single settings take the later value.
    /// Configurations are added lowest priority first, so the highest priority has the last word.
    /// </summary>
    public static UpdatePolicy Merge(UpdatePolicy into, string type, UpdatePolicy add)
    {
        static List<T> Union<T, TKey>(IReadOnlyList<T>? a, IReadOnlyList<T>? b, Func<T, TKey> key) =>
            (a ?? []).Concat(b ?? []).GroupBy(key).Select(g => g.Last()).ToList();
        static string SettingId(string s) => s.Split('=')[0];

        return type switch
        {
            Policies or ProgramsUsb => into with
            {
                Settings = Union(into.Settings, add.Settings, SettingId),
                Registry = Union(into.Registry, add.Registry, v => (v.Hive, v.Path.ToUpperInvariant(), v.Name.ToUpperInvariant())),
                BlockedApps = Union(into.BlockedApps, add.BlockedApps, a => a),
            },
            WindowsUpdate => into with { WindowsManaged = true },
            Printers => into with { Printers = Union(into.Printers, add.Printers, p => p.Name.ToUpperInvariant()) },
            Wifi => into with { Wifi = Union(into.Wifi, add.Wifi, w => w.Ssid) },
            Certificates => into with { Certificates = Union(into.Certificates, add.Certificates, c => (c.Store, c.Thumbprint)) },
            Browser when add.Browser is { } b => into with
            {
                Browser = into.Browser is not { } a ? b : new BrowserPolicy(
                    Union(a.ChromeExtensions, b.ChromeExtensions, x => x), Union(a.EdgeExtensions, b.EdgeExtensions, x => x),
                    a.OnlyListedExtensions || b.OnlyListedExtensions, Union(a.AllowedExtensions, b.AllowedExtensions, x => x),
                    Union(a.BlockedSites, b.BlockedSites, x => x.ToUpperInvariant()), Union(a.AllowedSites, b.AllowedSites, x => x.ToUpperInvariant()),
                    a.NoPasswordManager || b.NoPasswordManager),
            },
            AdminRights when add.AdminRights is { } r => into with
            {
                AdminRights = into.AdminRights is { Enabled: true } a
                    ? new AdminRightsPolicy(true, Union(a.Allowed, r.Allowed, x => x.ToUpperInvariant()), a.KeepEntraRoles && r.KeepEntraRoles)
                    : r,
            },
            AdminPassword when add.AdminPassword is { } pw => into with { AdminPassword = pw },
            RemoteAccess => into with { RemoteUnattended = add.RemoteUnattended, RemoteAtSignIn = add.RemoteAtSignIn },
            _ => into,
        };
    }
}

public static class TargetKinds
{
    public const string Group = "group";
    public const string Device = "device";
    public const string Smart = "smart";
}

/// <summary>Who a configuration is for: a group or one PC; Exclude takes a PC (or a whole group) back out.</summary>
public sealed record ConfigurationTarget(string Kind, string Id, bool Exclude = false);

public sealed record ConfigurationSave(
    string Name,
    string Type,
    UpdatePolicy Settings,
    IReadOnlyList<ConfigurationTarget> Targets,
    string? Description = null,
    bool Paused = false,
    int Priority = 50);

public sealed record Configuration(
    long Id,
    string Name,
    string Type,
    string? Description,
    UpdatePolicy Settings,
    IReadOnlyList<ConfigurationTarget> Targets,
    bool Paused,
    int Priority,
    int Revision,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<ConfigurationTarget>))]
internal sealed partial class ConfigurationJson : JsonSerializerContext;

public sealed partial class Store
{
    public IReadOnlyList<Configuration> ListConfigurations()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, type, description, settings, targets, paused, priority, revision, updated_at, updated_by FROM configurations ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Configuration>();
        while (r.Read())
            list.Add(new Configuration(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                ReadPolicy(r.GetString(4)), JsonSerializer.Deserialize(r.GetString(5), ConfigurationJson.Default.ListConfigurationTarget) ?? [],
                r.GetInt64(6) != 0, r.GetInt32(7), r.GetInt32(8), DateTimeOffset.Parse(r.GetString(9), CultureInfo.InvariantCulture), r.GetString(10)));
        return list;
    }

    public Configuration? GetConfiguration(long id) => ListConfigurations().FirstOrDefault(x => x.Id == id);

    /// <summary>Saves a configuration (new when id is null). Every save is a new revision, so PCs apply it again.</summary>
    public long SaveConfiguration(long? id, ConfigurationSave save, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = id is null
            ? """
              INSERT INTO configurations (name, type, description, settings, targets, paused, priority, revision, updated_at, updated_by)
              VALUES ($name, $type, $desc, $settings, $targets, $paused, $priority, 1, $now, $by) RETURNING id
              """
            : """
              UPDATE configurations SET name = $name, description = $desc, settings = $settings, targets = $targets, paused = $paused,
                     priority = $priority, revision = revision + 1, updated_at = $now, updated_by = $by
              WHERE id = $id RETURNING id
              """;
        cmd.Parameters.AddWithValue("$name", save.Name);
        cmd.Parameters.AddWithValue("$type", save.Type);
        cmd.Parameters.AddWithValue("$desc", (object?)save.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$settings", JsonSerializer.Serialize(ConfigurationTypes.Keep(save.Type, save.Settings).Normalize(), GroupJson.Default.UpdatePolicy));
        cmd.Parameters.AddWithValue("$targets", JsonSerializer.Serialize(save.Targets.ToList(), ConfigurationJson.Default.ListConfigurationTarget));
        cmd.Parameters.AddWithValue("$paused", save.Paused ? 1 : 0);
        cmd.Parameters.AddWithValue("$priority", Math.Clamp(save.Priority, 1, 100));
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        if (id is not null) cmd.Parameters.AddWithValue("$id", id.Value);
        return cmd.ExecuteScalar() is long saved ? saved : 0;
    }

    /// <summary>Pause or resume; or bump the revision so every PC applies it again ("Re-apply").</summary>
    public bool SetConfigurationState(long id, bool? paused, bool bump, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE configurations SET paused = COALESCE($paused, paused), revision = revision + $bump, updated_at = $now, updated_by = $by WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$paused", paused is { } p ? (p ? 1 : 0) : DBNull.Value);
        cmd.Parameters.AddWithValue("$bump", bump ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        return cmd.ExecuteNonQuery() == 1;
    }

    public bool DeleteConfiguration(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM configurations WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Whether a configuration is aimed at this PC: targeted by its group, a smart group it's in, or by name,
    /// and not excluded any of those ways.
    /// </summary>
    public static bool Targets(Configuration config, Guid deviceId, long groupId, IReadOnlySet<long>? smart = null)
    {
        var device = deviceId.ToString();
        var group = groupId.ToString(CultureInfo.InvariantCulture);
        bool Is(ConfigurationTarget t) => t.Kind switch
        {
            TargetKinds.Device => string.Equals(t.Id, device, StringComparison.OrdinalIgnoreCase),
            TargetKinds.Group => t.Id == group,
            TargetKinds.Smart => smart is not null && long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && smart.Contains(id),
            _ => false,
        };
        var targets = config.Targets;
        return !targets.Any(t => t.Exclude && Is(t)) && targets.Any(t => !t.Exclude && Is(t));
    }

    /// <summary>
    /// A PC's settings: its group's own, then every active configuration aimed at it, lowest priority
    /// first. The configurations' revisions go into the fingerprint, so "Re-apply" reaches every PC.
    /// </summary>
    public UpdatePolicy EffectivePolicy(Guid deviceId, long groupId, UpdatePolicy groupPolicy, IReadOnlyList<Configuration>? configurations = null)
    {
        var policy = groupPolicy;
        var stamp = new List<string>();
        configurations ??= ListConfigurations();
        var smart = configurations.Any(x => !x.Paused && x.Targets.Any(t => t.Kind == TargetKinds.Smart)) ? SmartGroupsOf(deviceId) : null;
        foreach (var config in configurations.Where(x => !x.Paused && Targets(x, deviceId, groupId, smart))
                     .OrderBy(x => x.Priority).ThenBy(x => x.Id))
        {
            policy = ConfigurationTypes.Merge(policy, config.Type, config.Settings);
            stamp.Add($"{config.Id}.{config.Revision}");
        }
        return stamp.Count == 0 ? policy : policy with { Stamp = string.Join(',', stamp) };
    }

    /// <summary>
    /// One-time move to configurations (0.12): each part of a group's settings becomes a configuration
    /// aimed at that group, and leaves the group. What PCs get stays the same.
    /// </summary>
    public int MoveGroupSettingsToConfigurations(bool evenIfDone = false)
    {
        const string key = "configurations.moved";
        if (!evenIfDone && GetSettingJson(key) is not null) return 0;
        var moved = 0;
        foreach (var group in ListGroups())
        {
            var policy = group.Policy;
            foreach (var type in ConfigurationTypes.Names.Keys.Where(t => ConfigurationTypes.Has(t, group.Policy)))
            {
                SaveConfiguration(null, new ConfigurationSave($"{group.Name}: {ConfigurationTypes.Names[type]}", type, group.Policy,
                    [new ConfigurationTarget(TargetKinds.Group, group.Id.ToString(CultureInfo.InvariantCulture))],
                    "Moved from the group's settings when DeviceHaven 0.12 was installed."), "DeviceHaven 0.12 upgrade");
                policy = ConfigurationTypes.Without(type, policy);
                moved++;
            }
            if (!ReferenceEquals(policy, group.Policy)) UpdateGroup(group.Id, group.Name, policy);
        }
        SetSettingJson(key, JsonSerializer.Serialize(Now));
        if (moved > 0) Audit("DeviceHaven 0.12 upgrade", "configurations.moved", null, $"{moved} configuration(s) made from group settings");
        return moved;
    }
}
