using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

public sealed record CatalogEntry(string Id, string Name, string? Publisher, bool SelfService, DateTimeOffset AddedAt, string AddedBy, string? Detect = null)
{
    /// <summary>The computers it's for: Mac apps come from another list, with ids of their own.</summary>
    public string Platform => MacApps.PlatformOf(Id);

    /// <summary>What it's called in a computer's list of programs.</summary>
    public string ProgramName => Detect ?? Name;
}

public sealed record ScriptInfo(long Id, string Name, string? Description, string Body, int TimeoutSeconds, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>Popular apps with their winget ids, offered as one-click additions to the catalog.</summary>
public static class CatalogSuggestions
{
    public static readonly IReadOnlyList<(string Id, string Name, string Publisher)> Apps =
    [
        ("Google.Chrome", "Google Chrome", "Google"),
        ("Mozilla.Firefox", "Mozilla Firefox", "Mozilla"),
        ("Microsoft.Edge", "Microsoft Edge", "Microsoft"),
        ("7zip.7zip", "7-Zip", "Igor Pavlov"),
        ("VideoLAN.VLC", "VLC media player", "VideoLAN"),
        ("Notepad++.Notepad++", "Notepad++", "Notepad++ Team"),
        ("Adobe.Acrobat.Reader.64-bit", "Adobe Acrobat Reader", "Adobe"),
        ("TheDocumentFoundation.LibreOffice", "LibreOffice", "The Document Foundation"),
        ("Zoom.Zoom", "Zoom Workplace", "Zoom"),
        ("Microsoft.Teams", "Microsoft Teams", "Microsoft"),
        ("Microsoft.VisualStudioCode", "Visual Studio Code", "Microsoft"),
        ("Microsoft.PowerToys", "PowerToys", "Microsoft"),
        ("Microsoft.PowerShell", "PowerShell 7", "Microsoft"),
        ("Microsoft.WindowsTerminal", "Windows Terminal", "Microsoft"),
        ("Git.Git", "Git", "Git"),
        ("Python.Python.3.13", "Python 3.13", "Python Software Foundation"),
        ("Bitwarden.Bitwarden", "Bitwarden", "Bitwarden"),
        ("KeePassXCTeam.KeePassXC", "KeePassXC", "KeePassXC Team"),
        ("Greenshot.Greenshot", "Greenshot", "Greenshot"),
        ("ShareX.ShareX", "ShareX", "ShareX Team"),
        ("Valve.Steam", "Steam", "Valve"),
        ("Discord.Discord", "Discord", "Discord"),
        ("SlackTechnologies.Slack", "Slack", "Slack"),
        ("Spotify.Spotify", "Spotify", "Spotify"),
        ("Audacity.Audacity", "Audacity", "Audacity Team"),
        ("GIMP.GIMP", "GIMP", "The GIMP Team"),
        ("Inkscape.Inkscape", "Inkscape", "Inkscape"),
        ("OBSProject.OBSStudio", "OBS Studio", "OBS Project"),
        ("WinSCP.WinSCP", "WinSCP", "Martin Prikryl"),
        ("PuTTY.PuTTY", "PuTTY", "Simon Tatham"),
        ("WiresharkFoundation.Wireshark", "Wireshark", "Wireshark Foundation"),
        ("AnyDeskSoftwareGmbH.AnyDesk", "AnyDesk", "AnyDesk"),
        ("RustDesk.RustDesk", "RustDesk", "RustDesk"),
        ("TeamViewer.TeamViewer", "TeamViewer", "TeamViewer"),
        ("Ubiquiti.IdentityDesktop.Endpoint", "UniFi Endpoint", "Ubiquiti"),
        ("Dropbox.Dropbox", "Dropbox", "Dropbox"),
        ("Google.GoogleDrive", "Google Drive", "Google"),
        ("Microsoft.OneDrive", "OneDrive", "Microsoft"),
        ("CrystalDewWorld.CrystalDiskInfo", "CrystalDiskInfo", "Crystal Dew World"),
        ("CPUID.CPU-Z", "CPU-Z", "CPUID"),
        ("WinDirStat.WinDirStat", "WinDirStat", "WinDirStat"),
    ];
}

public sealed partial class Store
{
    // ---------- App catalog ----------

    public IReadOnlyList<CatalogEntry> ListCatalog()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, publisher, EXISTS (SELECT 1 FROM app_assignments a WHERE a.app_key = 'catalog/' || app_catalog.id AND a.intent = 'available'),
                   added_at, added_by, detect
            FROM app_catalog ORDER BY name COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<CatalogEntry>();
        while (r.Read())
            list.Add(new CatalogEntry(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3) != 0, ParseDate(r, 4)!.Value, r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
        return list;
    }

    public CatalogEntry? GetCatalogApp(string id) =>
        ListCatalog().FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool AddCatalogApp(string id, string name, string? publisher, bool selfService, string actor, string? detect = null)
    {
        var added = Execute("""
            INSERT INTO app_catalog (id, name, publisher, self_service, added_at, added_by, detect) VALUES ($id, $n, $p, 0, $now, $by, $det)
            ON CONFLICT(id) DO NOTHING
            """, ("$id", id), ("$n", name), ("$p", (object?)publisher ?? DBNull.Value), ("$now", Now), ("$by", actor), ("$det", (object?)detect ?? DBNull.Value)) == 1;
        if (added) RemoveAppAssignments(CatalogKey(id));   // left over from an earlier time it was in the list
        if (added && selfService) PutAppAssignment(CatalogKey(id), AppTargetKinds.Every, "", AppIntents.Available, actor);
        return added;
    }

    /// <summary>The older self-service switch: on makes it Available to every PC; off takes away every Available assignment.</summary>
    public bool SetSelfService(string id, bool on, string actor = "admin")
    {
        if (GetCatalogApp(id) is not { } app) return false;
        if (on) PutAppAssignment(CatalogKey(app.Id), AppTargetKinds.Every, "", AppIntents.Available, actor);
        else Execute("DELETE FROM app_assignments WHERE app_key = $k AND intent = 'available'", ("$k", CatalogKey(app.Id)));
        return true;
    }

    public bool RemoveCatalogApp(string id)
    {
        if (GetCatalogApp(id) is not { } app) return false;
        RemoveAppAssignments(CatalogKey(app.Id));
        return Execute("DELETE FROM app_catalog WHERE id = $id", ("$id", id)) == 1;
    }

    /// <summary>Queues an install or removal of catalog apps on each PC. Returns how many PCs got a job.</summary>
    // Windows apps only go to Windows PCs and Mac apps only to Macs, whatever was picked.
    public int QueueAppJob(string kind, IReadOnlyList<CatalogEntry> apps, IReadOnlyList<Guid> deviceIds, string actor, string? requestedBy = null) =>
        apps.GroupBy(a => a.Platform).Sum(g => QueueAppJob(kind, g.ToList(), Only(g.Key, deviceIds), actor, requestedBy));

    private int QueueAppJob(string kind, List<CatalogEntry> apps, List<Guid> devices, string actor, string? requestedBy)
    {
        var payload = JsonSerializer.Serialize(new AppsPayload(apps.Select(a => new CatalogApp(a.Id, a.Name)).ToList(), requestedBy), ProtocolJson.Default.AppsPayload);
        var count = 0;
        var action = kind == CommandKinds.UninstallApps ? "uninstall" : "install";
        foreach (var device in devices)
        {
            var commandId = CreateCommand(device, kind, payload, actor);
            foreach (var app in apps)
                Execute("""
                    INSERT INTO app_deployments (app_id, device_id, action, command_id, at) VALUES ($a, $d, $x, $c, $now)
                    ON CONFLICT (app_id, device_id) DO UPDATE SET action = $x, command_id = $c, at = $now, status = NULL, message = NULL
                    """, ("$a", app.Id), ("$d", device.ToString()), ("$x", action), ("$c", commandId.ToString()), ("$now", Now));
            count++;
        }
        return count;
    }

    /// <summary>Your own installers are for Windows, so they're never sent to a Mac or a Linux computer.</summary>
    private List<Guid> OnlyWindows(IReadOnlyList<Guid> deviceIds) => Only(AgentPlatforms.Windows, deviceIds);

    private List<Guid> Only(string platform, IReadOnlyList<Guid> deviceIds)
    {
        var others = Unscoped(ListDevices).Where(d => d.Platform != platform).Select(d => d.Id).ToHashSet();
        return deviceIds.Where(d => !others.Contains(d)).ToList();
    }

    /// <summary>
    /// Requests from the DeviceHaven app on a PC: each app must be Available (or Required) to that PC,
    /// otherwise the request is refused (and logged). Catalog apps and your own installers both work.
    /// </summary>
    public void HandleSelfService(Guid deviceId, string hostname, IReadOnlyList<SelfServiceRequest> requests)
    {
        var allowed = EffectiveAppsFor(deviceId).Where(e => e.Intent is AppIntents.Available or AppIntents.Required)
            .Select(e => e.AppKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests.Take(10))
        {
            var user = Clip(request.User, 128) ?? "someone";
            var by = $"self-service ({user})";
            if (PackageIds.IsValid(request.AppId) && PackageFromPortalId(request.AppId) is { } pid)
            {
                if (allowed.Contains(PackageKey(pid)) && GetPackage(pid) is { } package)
                {
                    QueuePackageJob(package, install: true, [deviceId], by);
                    Audit(by, "selfservice.install", hostname, $"{package.Name} {package.Version}");
                }
                else Audit(by, "selfservice.refused", hostname, Clip(request.AppId, 128));
                continue;
            }
            var app = PackageIds.IsValid(request.AppId) ? GetCatalogApp(request.AppId) : null;
            if (app is null || !allowed.Contains(CatalogKey(app.Id)))
            {
                Audit(by, "selfservice.refused", hostname, Clip(request.AppId, 128));
                continue;
            }
            QueueAppJob(CommandKinds.InstallApps, [app], [deviceId], by, user);
            Audit(by, "selfservice.install", hostname, $"{app.Name} ({app.Id})");
        }
    }

    // ---------- What each PC allows ----------

    public void SaveCapabilities(Guid deviceId, AgentCapabilities caps) =>
        Execute("UPDATE devices SET caps_scripts = $s WHERE id = $d", ("$d", deviceId.ToString()), ("$s", caps.Scripts ? 1 : 0));

    /// <summary>null = the PC's agent is too old to say (before 0.3).</summary>
    public bool? ScriptsAllowed(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT caps_scripts FROM devices WHERE id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is long v ? v != 0 : null;
    }

    // ---------- Script library ----------

    public IReadOnlyList<ScriptInfo> ListScripts()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, body, timeout, updated_at, updated_by FROM scripts ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptInfo>();
        while (r.Read())
            list.Add(new ScriptInfo(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetInt32(4), ParseDate(r, 5)!.Value, r.GetString(6)));
        return list;
    }

    public long SaveScript(long? id, string name, string? description, string body, int timeout, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = id is null
            ? "INSERT INTO scripts (name, description, body, timeout, updated_at, updated_by) VALUES ($n, $d, $b, $t, $now, $by) RETURNING id"
            : "UPDATE scripts SET name = $n, description = $d, body = $b, timeout = $t, updated_at = $now, updated_by = $by WHERE id = $id RETURNING id";
        cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$d", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$b", body);
        cmd.Parameters.AddWithValue("$t", timeout);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        return cmd.ExecuteScalar() is long saved ? saved : 0;
    }

    public bool DeleteScript(long id) => Execute("DELETE FROM scripts WHERE id = $id", ("$id", id)) == 1;

    /// <summary>Short fingerprint of a script, so the audit log shows exactly which text ran.</summary>
    public static string ScriptHash(string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..16];
}

public sealed partial class Store
{
    private const string InternetUrlKey = "server.internet_url";

    public string? GetInternetUrl()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", InternetUrlKey);
        return cmd.ExecuteScalar() as string is { Length: > 0 } url ? url : null;
    }

    public string? GetSettingJson(string key)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSettingJson(string key, string value) =>
        Execute("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    public void SetInternetUrl(string? url)
    {
        if (url is null) Execute("DELETE FROM settings WHERE key = $k", ("$k", InternetUrlKey));
        else Execute("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", InternetUrlKey), ("$v", url));
    }
}

public sealed partial class Store
{
    private const string AgentUpdateModeKey = "agent.update_mode";

    public string GetAgentUpdateMode()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", AgentUpdateModeKey);
        return cmd.ExecuteScalar() is string and (AgentUpdateModes.Manual or AgentUpdateModes.Staged) and var mode ? mode : AgentUpdateModes.Automatic;
    }

    public void SetAgentUpdateMode(string mode) =>
        Execute("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", AgentUpdateModeKey), ("$v", mode is AgentUpdateModes.Manual or AgentUpdateModes.Staged ? mode : AgentUpdateModes.Automatic));

    public bool AgentUpdateRequested(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT agent_update_requested FROM devices WHERE id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is long v && v != 0;
    }

    public bool RequestAgentUpdate(Guid deviceId, bool requested) =>
        Execute("UPDATE devices SET agent_update_requested = $r WHERE id = $d AND revoked = 0",
            ("$d", deviceId.ToString()), ("$r", requested ? 1 : 0)) == 1;
}
