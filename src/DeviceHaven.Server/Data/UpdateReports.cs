using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>The fixes "PCs behind and why" offers.</summary>
public static class UpdateFixes
{
    /// <summary>Free disk space, then try the failed updates again.</summary>
    public const string Disk = "disk";
    /// <summary>Reset Windows Update, then try the failed updates again.</summary>
    public const string Repair = "repair";
    /// <summary>Try the failed updates again.</summary>
    public const string Retry = "retry";
    /// <summary>Remind the person that a restart is waiting.</summary>
    public const string Remind = "remind";
    /// <summary>Turn the PC on.</summary>
    public const string Wake = "wake";
    /// <summary>Ask the PC to look for updates.</summary>
    public const string Check = "check";
    /// <summary>Waiting for the admin: the console opens the approvals.</summary>
    public const string Approve = "approve";

    public static readonly IReadOnlyList<string> All = [Disk, Repair, Retry, Remind, Wake, Check];

    public static string Describe(string fix) => fix switch
    {
        Disk => "Clean up the disk and try again",
        Repair => "Repair Windows Update and try again",
        Retry => "Try failed updates again",
        Remind => "Restart reminder",
        Wake => "Wake-up",
        _ => "Check for updates",
    };
}

/// <summary>Windows Update's error codes in plain words, with the fix that usually works.</summary>
public static partial class UpdateErrors
{
    public sealed record Meaning(string Why, string Detail, string Fix);

    private static readonly Dictionary<string, Meaning> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0x80070070"] = new("Not enough disk space", "Windows ran out of room while installing.", UpdateFixes.Disk),
        ["0x80240036"] = new("Not enough disk space", "Windows ran out of room while installing.", UpdateFixes.Disk),
        ["0x8024001F"] = new("No internet connection", "The PC couldn't reach Windows Update.", UpdateFixes.Retry),
        ["0x80072EE2"] = new("Windows Update didn't answer", "The connection to Microsoft timed out. A firewall or DNS filter can cause this.", UpdateFixes.Retry),
        ["0x80072EE7"] = new("No internet connection", "The PC couldn't look up Microsoft's address. Check its DNS.", UpdateFixes.Retry),
        ["0x80072EFD"] = new("Windows Update can't be reached", "Something blocks the connection to Microsoft, such as a firewall or proxy.", UpdateFixes.Retry),
        ["0x80072EFE"] = new("The connection was cut off", "The download stopped part way.", UpdateFixes.Retry),
        ["0x80072F8F"] = new("The PC's clock is wrong", "Windows Update's secure connection failed, which usually means the wrong date or time.", UpdateFixes.Retry),
        ["0x80240022"] = new("Windows Update is broken", "None of the updates would install.", UpdateFixes.Repair),
        ["0x80240034"] = new("The download failed", "Windows couldn't download the update.", UpdateFixes.Repair),
        ["0x80246007"] = new("The download failed", "The update isn't downloaded, though Windows thinks it is.", UpdateFixes.Repair),
        ["0x80070002"] = new("Windows Update is broken", "Files are missing from its download cache.", UpdateFixes.Repair),
        ["0x80070003"] = new("Windows Update is broken", "A folder it needs is missing.", UpdateFixes.Repair),
        ["0x8007000D"] = new("Windows Update is broken", "Its downloaded files are damaged.", UpdateFixes.Repair),
        ["0x800F0922"] = new("Windows couldn't finish the update", "Often the small system partition is full, or a VPN got in the way.", UpdateFixes.Repair),
        ["0x800F081F"] = new("Windows system files are damaged", "Run Repair Windows system files from the script library if this keeps happening.", UpdateFixes.Repair),
        ["0x800F0831"] = new("An earlier update is missing", "Windows needs an update that didn't install before this one.", UpdateFixes.Repair),
        ["0x80073712"] = new("Windows system files are damaged", "Run Repair Windows system files from the script library if this keeps happening.", UpdateFixes.Repair),
        ["0x80070020"] = new("A file was in use", "Another program, often antivirus, held a file the update needs.", UpdateFixes.Retry),
        ["0x80240016"] = new("Another install was running", "Windows was already installing something.", UpdateFixes.Retry),
        ["0x80070652"] = new("Another install was running", "Windows was already installing something.", UpdateFixes.Retry),
        ["0x80070BC2"] = new("Waiting for a restart", "An earlier update needs a restart first.", UpdateFixes.Remind),
        ["0x80242014"] = new("Waiting for a restart", "An earlier update needs a restart first.", UpdateFixes.Remind),
        ["0x80240009"] = new("Another install was running", "Windows Update was busy with something else.", UpdateFixes.Retry),
        ["0x80070422"] = new("Windows Update is turned off", "The Windows Update service is disabled on this PC.", UpdateFixes.Repair),
        ["0x80070005"] = new("Windows refused the change", "Access was denied, often by antivirus.", UpdateFixes.Repair),
    };

    [GeneratedRegex("0x[0-9A-Fa-f]{8}")]
    private static partial Regex Code();

    public static string? CodeIn(string? message) => message is not null && Code().Match(message) is { Success: true } m ? m.Value : null;

    /// <summary>What a failure message means; an unknown code still offers another try.</summary>
    public static Meaning Explain(string? message)
    {
        var code = CodeIn(message);
        if (code is not null && Known.TryGetValue(code, out var known)) return known with { Detail = $"{known.Detail.TrimEnd('.')} (error {code})." };
        return new("Install failed", code is null ? message is { Length: > 0 } ? message.TrimEnd('.') + "." : "Windows didn't say why." : $"Windows reported error {code}.", UpdateFixes.Retry);
    }
}

/// <summary>A PC waiting for a restart.</summary>
public sealed record RestartRow(Guid Id, string Hostname, string? Ring, string? User, bool Online, DateTimeOffset? Since, DateTimeOffset? Planned,
    DateTimeOffset? Deadline, bool Overdue, string? Reason, IReadOnlyList<string> Installed);

/// <summary>One install of one update on one PC.</summary>
public sealed record UpdateHistoryRow(DateTimeOffset At, Guid DeviceId, string Hostname, string Kind, string Key, string Title, string? Kb, string? Version,
    bool Ok, string? Message, string? Why, string? ApprovedBy);

public sealed record UpdateHistoryView(IReadOnlyList<UpdateHistoryRow> Rows, int Total, int Installed, int Failed);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(RestartPlan))]
internal sealed partial class UpdateReportJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>Updates, Monitor: PCs behind and why, Restarts, and Update history.</summary>
public sealed partial class Store
{
    public bool CanReach(Guid deviceId) => InScope(deviceId) && DeviceHostname(deviceId) is not null;

    public void SaveRestartPlan(Guid deviceId, RestartPlan? plan) => Execute("UPDATE devices SET restart_plan = $p WHERE id = $id AND restart_plan IS NOT $p",
        ("$p", plan is null ? DBNull.Value : JsonSerializer.Serialize(plan with { Reason = Clip(plan.Reason, 200) }, UpdateReportJson.Default.RestartPlan)), ("$id", deviceId.ToString()));

    private static RestartPlan? ReadRestartPlan(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize(json, UpdateReportJson.Default.RestartPlan); }
        catch (JsonException) { return null; }
    }

    private RestartPlan? RestartPlanOf(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT restart_plan FROM devices WHERE id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return ReadRestartPlan(cmd.ExecuteScalar() as string);
    }

    /// <summary>When the PC last installed Windows updates, and which ones went in that day.</summary>
    private (DateTimeOffset? At, IReadOnlyList<string> Titles) LastInstalled(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT h.at, COALESCE(f.title, h.key), COALESCE(f.categories, '') FROM update_history h
            LEFT JOIN update_first_seen f ON f.kind = h.kind AND f.key = h.key
            WHERE h.device_id = $d AND h.kind IN ('windows', 'linux', 'macos') AND h.status = 'installed' ORDER BY h.at DESC LIMIT 40
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        DateTimeOffset? at = null;
        var titles = new List<string>();
        while (r.Read())
        {
            if (IsDefinition(r.GetString(2).Split('|'))) continue;
            var when = ParseDate(r, 0)!.Value;
            at ??= when;
            if (at - when > TimeSpan.FromDays(1)) break;
            titles.Add(r.GetString(1));
        }
        return (at, titles.Distinct().ToList());
    }

    /// <summary>The message of each update that failed on a PC.</summary>
    private Dictionary<string, string?> FailureMessages(Guid deviceId, string kind = UpdateKinds.Windows)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key, message FROM update_approvals WHERE device_id = $d AND kind = $k AND status = 'failed'";
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, string?>();
        while (r.Read()) map[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetString(1);
        return map;
    }

    private const long LowDiskBytes = 10L << 30;

    /// <summary>Fills in why a PC is behind, how long for, what it lacks and the fix.</summary>
    private BehindPc Explain(BehindPc pc, IReadOnlyList<(QualityUpdate U, string Status)> waits, DateTimeOffset? lastSeen, int delayDays)
    {
        var inventory = GetDevice(pc.Id)?.Inventory;
        var missing = waits.OrderByDescending(w => w.Status == "failed").Select(w => w.U.Title).Distinct().ToList();
        // Behind since its ring should have started the oldest one, not since Microsoft released it.
        var due = waits.Where(w => w.U.FirstSeen is not null).Select(w => w.U.FirstSeen!.Value.AddDays(delayDays)).DefaultIfEmpty().Min();
        DateTimeOffset? since = due == default ? null : due;
        pc = pc with { User = inventory?.LoggedOnUser, Missing = missing, Since = since };
        switch (pc.Reason)
        {
            case "failed":
            {
                var messages = FailureMessages(pc.Id);
                var failed = waits.Where(w => w.Status == "failed").Select(w => w.U).ToList();
                var meaning = failed.Select(f => UpdateErrors.Explain(messages.GetValueOrDefault(f.Key))).OrderBy(m => m.Why == "Install failed").First();
                var disk = inventory?.Disks.FirstOrDefault(d => d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
                var room = disk is null ? "" : string.Create(CultureInfo.InvariantCulture, $" {disk.FreeBytes / 1073741824.0:0.#} GB is free on C:.");
                if (meaning.Fix != UpdateFixes.Disk && disk is { FreeBytes: < LowDiskBytes } && meaning.Why is "Install failed" or "Windows couldn't finish the update")
                    meaning = new("Probably not enough disk space", meaning.Detail, UpdateFixes.Disk);
                return pc with { Why = meaning.Why, Detail = $"{meaning.Detail}{(meaning.Fix == UpdateFixes.Disk ? room : "")}", Fix = meaning.Fix };
            }
            case "restart":
            {
                var plan = RestartPlanOf(pc.Id);
                var (at, titles) = LastInstalled(pc.Id);
                var now = Time.GetUtcNow();
                var when = plan?.ScheduledFor is { } s && s > now ? $" Planned restart: {Moment(s)}{(pc.User is null ? "" : $", picked by {pc.User}")}."
                    : plan is not null ? plan.Deadline < now ? $" Overdue since {Moment(plan.Deadline)}." : $" No time picked. Deadline {Moment(plan.Deadline)}." : "";
                return pc with
                {
                    Why = "Waiting for a restart", Since = plan?.RequestedAt ?? at ?? since, Restart = plan, Fix = UpdateFixes.Remind,
                    Missing = titles.Count > 0 ? titles : missing,
                    Detail = (at is { } i ? $"Installed {i.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)}; the PC needs a restart to finish." : pc.Detail) + when,
                };
            }
            case "offline": return pc with { Why = "Offline", Since = lastSeen ?? since, Fix = UpdateFixes.Wake };
            case "installing": return pc with { Why = "Installing", Fix = null };
            case "approval": return pc with { Why = pc.Detail.Contains("paused", StringComparison.Ordinal) ? "Paused" : "Waiting for your approval", Fix = UpdateFixes.Approve };
            default: return pc with { Why = "Hasn't reported its updates", Fix = UpdateFixes.Check };
        }
    }

    /// <summary>What a Linux computer's packages, or a Mac's macOS updates, say about it. On a Mac, Security counts the ones without a restart and Other the ones with one. Null reason: its ring gets to them by itself, or there's nothing waiting.</summary>
    private sealed record PackagesWaiting(int Failed, int Approved, int Security, int Other, string? FailedMessage, IReadOnlyList<string> Names, bool Mac, string? AskedMessage);

    /// <summary>Waiting Linux packages for each computer, declined ones left out.</summary>
    private Dictionary<Guid, PackagesWaiting> ReadPackagesWaiting()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT u.device_id, SUM(COALESCE(a.status, '') = 'failed'), SUM(COALESCE(a.status, '') = 'approved'),
                   SUM(a.status IS NULL AND CASE u.kind WHEN 'macos' THEN u.may_restart = 0 ELSE COALESCE(u.severity, '') <> '' END),
                   SUM(a.status IS NULL AND CASE u.kind WHEN 'macos' THEN u.may_restart <> 0 ELSE COALESCE(u.severity, '') = '' END),
                   MAX(CASE WHEN a.status = 'failed' THEN a.message END), GROUP_CONCAT(CASE u.kind WHEN 'macos' THEN u.title ELSE u.key END, CHAR(31)), MAX(u.kind = 'macos'),
                   MAX(CASE WHEN a.status = 'approved' AND a.completed_at IS NOT NULL THEN a.message END)
            FROM device_updates u
            LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
            WHERE u.kind IN ('linux', 'macos') AND (COALESCE(u.categories, '') <> 'New macOS' OR a.status IS NOT NULL) AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = u.kind AND x.key = u.key)
            GROUP BY u.device_id
            """;
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<Guid, PackagesWaiting>();
        while (r.Read())
            map[Guid.Parse(r.GetString(0))] = new PackagesWaiting(r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6).Split('\u001f').Take(50).ToList(), r.GetInt64(7) != 0, r.IsDBNull(8) ? null : r.GetString(8));
        return map;
    }

    /// <summary>Why a Linux computer is behind on its packages, or null when it isn't: its ring gets to them, or they're only waiting for their day.</summary>
    private static BehindPc? ExplainPackages(BehindPc pc, PackagesWaiting p, RingSettings? ring)
    {
        var what = p.Mac ? "macOS update" : "package update";
        string Packages(int n) => n == 1 ? $"1 {what}" : $"{n} {what}s";
        if (p.Failed > 0)
            return pc with { Reason = "failed", Why = $"{Packages(p.Failed)} didn't install", Detail = p.FailedMessage ?? (p.Mac ? "macOS gave no reason." : "The package manager gave no reason."), Missing = p.Names, Fix = UpdateFixes.Retry };
        if (p.AskedMessage is { } asked)
            return pc with { Reason = "installing", Why = "Waiting for the person", Detail = asked, Missing = p.Names };
        if (p.Approved > 0)
            return pc with { Reason = "installing", Why = "Installing", Detail = $"{Packages(p.Approved)} approved, installing at its next check-in or maintenance window.", Missing = p.Names };
        var yours = p.Mac ? (ring is { MacQuietAuto: true, Paused: false } ? 0 : p.Security) + (ring is { MacSystemAuto: true, Paused: false } ? 0 : p.Other)
            : (ring is { LinuxSecurityAuto: true, Paused: false } ? 0 : p.Security) + (ring is { LinuxOtherAuto: true, Paused: false } ? 0 : p.Other);
        if (yours == 0) return null;
        return pc with
        {
            Reason = "approval", Why = ring?.Paused == true ? "Paused" : "Waiting for your approval", Missing = p.Names, Fix = UpdateFixes.Approve,
            Detail = $"{Packages(yours)}{(!p.Mac && p.Security > 0 && ring is not { LinuxSecurityAuto: true } ? $", {p.Security} for security," : "")} waiting for you to approve.",
        };
    }

    private static string Moment(DateTimeOffset at) => at.ToLocalTime().ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture);

    /// <summary>PCs waiting for a restart: overdue ones first, then the longest wait.</summary>
    public IReadOnlyList<RestartRow> ListRestarts()
    {
        var now = Time.GetUtcNow();
        var resolver = RingResolver();
        var rows = new List<(Guid Id, string Name, long Group, DateTimeOffset? Seen, RestartPlan? Plan)>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, COALESCE(display_name, hostname), COALESCE(group_id, 1), last_seen, restart_plan FROM devices
                WHERE revoked = 0 AND (reboot_pending = 1 OR restart_plan IS NOT NULL)
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (Guid.Parse(r.GetString(0)) is var id && InScope(id))
                    rows.Add((id, r.GetString(1), r.GetInt64(2), ParseDate(r, 3), ReadRestartPlan(r.IsDBNull(4) ? null : r.GetString(4))));
        }
        return rows.Select(x =>
        {
            var (at, titles) = LastInstalled(x.Id);
            var deadline = x.Plan?.Deadline;
            return new RestartRow(x.Id, x.Name, resolver.For(x.Id, x.Group).Ring?.Name, GetDevice(x.Id)?.Inventory?.LoggedOnUser,
                x.Seen > now.AddMinutes(-15), x.Plan?.RequestedAt ?? at, x.Plan?.ScheduledFor, deadline, deadline < now, x.Plan?.Reason, titles);
        }).OrderByDescending(x => x.Overdue).ThenBy(x => x.Since ?? now).ThenBy(x => x.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Every install of the last <paramref name="days"/> days, newest first (up to 1,000 shown; the counts cover all).</summary>
    public UpdateHistoryView UpdateHistory(int days, string? status, string? kind, string? text, Guid? device, bool definitions)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT h.at, h.device_id, COALESCE(d.display_name, d.hostname), h.kind, h.key, COALESCE(f.title, h.key), f.kb, h.version, h.status, h.message, h.approved_by,
                   COALESCE(f.categories, '')
            FROM update_history h JOIN devices d ON d.id = h.device_id AND d.revoked = 0
            LEFT JOIN update_first_seen f ON f.kind = h.kind AND f.key = h.key
            WHERE h.at >= $since AND ($d IS NULL OR h.device_id = $d) AND ($k IS NULL OR h.kind = $k)
            ORDER BY h.at DESC
            """;
        cmd.Parameters.AddWithValue("$since", Time.GetUtcNow().AddDays(-Math.Clamp(days, 1, 366)).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$d", (object?)device?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$k", string.IsNullOrEmpty(kind) ? DBNull.Value : kind);
        using var r = cmd.ExecuteReader();
        var rows = new List<UpdateHistoryRow>();
        int installed = 0, failed = 0;
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(1));
            if (!InScope(id) || (!definitions && IsDefinition(r.GetString(11).Split('|')))) continue;
            var ok = r.GetString(8) == "installed";
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            if (text is { Length: > 0 } && !new[] { r.GetString(2), r.GetString(5), S(6), r.GetString(4) }.Any(v => v?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true)) continue;
            if (ok) installed++; else failed++;
            if (status is "installed" && !ok || status is "failed" && ok || rows.Count >= 1000) continue;
            var meaning = ok || r.GetString(3) != UpdateKinds.Windows ? null : UpdateErrors.Explain(S(9));
            rows.Add(new UpdateHistoryRow(ParseDate(r, 0)!.Value, id, r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), S(6), S(7), ok, S(9),
                meaning is null ? null : $"{meaning.Why}. {meaning.Detail}", S(10)));
        }
        return new UpdateHistoryView(rows, installed + failed, installed, failed);
    }

    /// <summary>Does one fix on one PC. Returns why it couldn't, or null.</summary>
    public string? FixUpdates(Guid deviceId, string fix, string actor)
    {
        switch (fix)
        {
            case UpdateFixes.Remind:
            {
                var plan = RestartPlanOf(deviceId);
                var by = plan is not null && plan.Deadline > Time.GetUtcNow() ? $" before {Moment(plan.Deadline)}" : " when you can";
                CreateCommand(deviceId, CommandKinds.Notify, JsonSerializer.Serialize(
                    new NotifyPayload("Please restart your PC", $"Updates are installed and need a restart to finish. Pick a time in the DeviceHaven app, or restart{by}."),
                    ProtocolJson.Default.NotifyPayload), actor, expiresAt: Time.GetUtcNow().AddDays(1));
                return null;
            }
            case UpdateFixes.Check:
                CreateCommand(deviceId, CommandKinds.ScanUpdates, null, actor, expiresAt: Time.GetUtcNow().AddDays(1));
                return null;
            case UpdateFixes.Disk or UpdateFixes.Repair:
            {
                if (ScriptsAllowed(deviceId) == false) return $"{DeviceHostname(deviceId)} was installed with scripts turned off, so DeviceHaven can't fix it from here.";
                var script = ScriptLibrary.Items.First(s => s.Id == (fix == UpdateFixes.Disk ? "make-room" : "reset-windows-update"));
                RunScript(deviceId, script.Title, script.Body, script.TimeoutSeconds, actor);
                // Jobs run one after another on a PC, so this comes after the script.
                if (RetryFailed(deviceId, actor) == 0) CreateCommand(deviceId, CommandKinds.ScanUpdates, null, actor);
                return null;
            }
            case UpdateFixes.Retry:
                return RetryFailed(deviceId, actor) > 0 ? null : $"{DeviceHostname(deviceId)} has no failed updates to try again.";
            default: return "That isn't a fix DeviceHaven knows.";
        }
    }

    private int RetryFailed(Guid deviceId, string actor)
    {
        var failed = FailureMessages(deviceId).Keys.Select(k => new ApprovalItem(UpdateKinds.Windows, k, [deviceId]))
            .Concat(FailureMessages(deviceId, UpdateKinds.Linux).Keys.Select(k => new ApprovalItem(UpdateKinds.Linux, k, [deviceId])))
            .Concat(FailureMessages(deviceId, UpdateKinds.MacOS).Keys.Select(k => new ApprovalItem(UpdateKinds.MacOS, k, [deviceId]))).ToList();
        return failed.Count == 0 ? 0 : Approve(failed, actor);
    }
}
