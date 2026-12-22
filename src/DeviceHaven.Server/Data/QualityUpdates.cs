using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>Who did something to one update, and when.</summary>
public sealed record UpdateMark(DateTimeOffset At, string By);

/// <summary>
/// How one update is doing in one ring. <see cref="State"/> is one of: done, failed, installing, scheduled (its wait
/// hasn't passed; <see cref="Due"/> is when it starts), gate (waiting for the ring it waits for), approve (the ring
/// waits for you), held (new Windows versions), paused, ring-paused, declined.
/// </summary>
public sealed record RingProgress(long RingId, string Ring, int Order, int Installed, int Installing, int Waiting, int Failed, int Restart,
    string State, string? Note, DateTimeOffset? Due);

/// <summary>One Windows update across every PC that needs it or has installed it, ring by ring.</summary>
public sealed record QualityUpdate(
    string Key, string Title, string? Kb, string? Severity, IReadOnlyList<string> Categories, string Classification, bool MayRestart,
    DateTimeOffset? FirstSeen, DateTimeOffset? DeclinedAt, string? DeclinedBy, UpdateMark? Paused, UpdateMark? Pushed, UpdateMark? RolledBack,
    int Installed, int Installing, int Waiting, int Failed, int Restart, IReadOnlyList<RingProgress> Rings,
    IReadOnlyList<Guid> Failing);

public sealed record RingSummary(long Id, string Name, int Order, int Pcs, bool Paused, string Quality, long? GateRingId, int GatePercent,
    int DelayDays, int? DeadlineDays, MaintenanceWindow? Window, string Drivers = DriverModes.Off, string Firmware = DriverModes.Off, int DriverDelayDays = 0);

public sealed record QualityUpdatesView(IReadOnlyList<RingSummary> Rings, IReadOnlyList<QualityUpdate> Updates);

/// <summary>
/// A PC that's behind, and why in words. <see cref="Why"/> is the reason in a few words, <see cref="Missing"/> the updates
/// it lacks, <see cref="Since"/> how long it has been behind, and <see cref="Fix"/> what the console offers to do about it
/// (one of <see cref="UpdateFixes"/>).
/// </summary>
public sealed record BehindPc(Guid Id, string Hostname, string Reason, string Detail, string? Why = null, IReadOnlyList<string>? Missing = null,
    string? Ring = null, string? User = null, DateTimeOffset? Since = null, string? Fix = null, RestartPlan? Restart = null);

public sealed record ComingUp(DateTimeOffset When, string What);

/// <summary>"Are we patched?": PCs by state, this month's update ring by ring, why PCs are behind, and what's next.</summary>
public sealed record UpdatesOverview(
    int Pcs, int UpToDate, int Restart, int Failed, int Offline, int NotScanned, int Approval, int Installing, int NotDue,
    IReadOnlyList<BehindPc> Behind, QualityUpdate? Highlight, IReadOnlyList<RingSummary> Rings, IReadOnlyList<ComingUp> ComingUp,
    DateTimeOffset NextPatchTuesday);

public static class UpdateClasses
{
    public const string Security = "Security";
    public const string Update = "Update";
    public const string Preview = "Preview";
    public const string Driver = "Driver";
    public const string Version = "Windows version";
}

/// <summary>Windows quality updates ring by ring: progress, pausing, pushing to every PC now, approving by ring and rolling back.</summary>
public sealed partial class Store
{
    private const string Paused = "paused", Pushed = "pushed", RolledBack = "rolled_back";

    internal static string Classify(string title, string? severity, IReadOnlyCollection<string> categories) =>
        IsUpgrade(categories, title) ? UpdateClasses.Version
        : IsDriver(categories) ? UpdateClasses.Driver
        : title.Contains("Preview", StringComparison.OrdinalIgnoreCase) ? UpdateClasses.Preview
        : IsSecurity(severity, categories) ? UpdateClasses.Security
        : UpdateClasses.Update;

    /// <summary>Every PC's state for every Windows update it lists or installed in the last 120 days.</summary>
    private sealed record PcUpdate(Guid Device, string Status, DateTimeOffset? ApprovedAt);   // status: waiting, installing, failed, installed

    private sealed record UpdateFacts(string Title, string? Kb, string? Severity, string[] Categories, bool MayRestart, DateTimeOffset? FirstSeen);

    private sealed record PcUpdateFacts(string Hostname, DateTimeOffset? LastSeen, DateTimeOffset? ScannedAt, bool RebootPending);

    private (Dictionary<string, UpdateFacts> Facts, Dictionary<string, List<PcUpdate>> Pcs, Dictionary<Guid, PcUpdateFacts> Devices,
        Dictionary<(string, string), UpdateMark> Marks, Dictionary<string, UpdateMark> Declines) ReadQuality()
    {
        var facts = new Dictionary<string, UpdateFacts>();
        var pcs = new Dictionary<string, List<PcUpdate>>();
        var devices = new Dictionary<Guid, PcUpdateFacts>();
        var marks = new Dictionary<(string, string), UpdateMark>();
        var declines = new Dictionary<string, UpdateMark>();
        using var c = Db.Open();

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, COALESCE(display_name, hostname), last_seen, updates_at, reboot_pending FROM devices WHERE revoked = 0";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = Guid.Parse(r.GetString(0));
                if (InScope(id)) devices[id] = new PcUpdateFacts(r.GetString(1), ParseDate(r, 2), ParseDate(r, 3), !r.IsDBNull(4) && r.GetInt64(4) != 0);
            }
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT f.key, f.title, f.kb, f.severity, COALESCE(f.categories, ''), COALESCE(f.may_restart, 0), f.first_seen_at
                FROM update_first_seen f WHERE f.kind = 'windows'
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                facts[r.GetString(0)] = new UpdateFacts(r.IsDBNull(1) ? "" : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4).Split('|', StringSplitOptions.RemoveEmptyEntries), r.GetInt64(5) != 0, ParseDate(r, 6));
        }
        var listing = new HashSet<(string, Guid)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT u.key, u.device_id, a.status, a.approved_at, u.title, u.kb, u.severity, COALESCE(u.categories, ''), u.may_restart
                FROM device_updates u
                LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
                WHERE u.kind = 'windows'
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetString(0);
                var device = Guid.Parse(r.GetString(1));
                if (!devices.ContainsKey(device)) continue;
                if (!facts.TryGetValue(key, out var f) || string.IsNullOrEmpty(f.Title))
                    facts[key] = new UpdateFacts(r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
                        r.GetString(7).Split('|', StringSplitOptions.RemoveEmptyEntries), r.GetInt64(8) != 0, f?.FirstSeen);
                var status = r.IsDBNull(2) ? "waiting" : r.GetString(2) switch { "approved" => "installing", "failed" => "failed", "installed" => "installed", _ => "waiting" };
                listing.Add((key, device));
                (pcs.TryGetValue(key, out var list) ? list : pcs[key] = []).Add(new PcUpdate(device, status, ParseDate(r, 3)));
            }
        }
        using (var cmd = c.CreateCommand())
        {
            // The latest result per PC from the last 120 days, for updates the PC no longer lists.
            cmd.CommandText = """
                SELECT h.key, h.device_id, h.status FROM update_history h
                WHERE h.kind = 'windows' AND h.at >= $since
                  AND h.rowid = (SELECT MAX(h2.rowid) FROM update_history h2 WHERE h2.device_id = h.device_id AND h2.kind = h.kind AND h2.key = h.key)
                """;
            cmd.Parameters.AddWithValue("$since", Time.GetUtcNow().AddDays(-120).ToString("O", CultureInfo.InvariantCulture));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetString(0);
                var device = Guid.Parse(r.GetString(1));
                if (!devices.ContainsKey(device) || listing.Contains((key, device)) || r.GetString(2) != "installed") continue;
                (pcs.TryGetValue(key, out var list) ? list : pcs[key] = []).Add(new PcUpdate(device, "installed", null));
            }
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT kind, key, mark, at, by FROM update_marks";
            using var r = cmd.ExecuteReader();
            while (r.Read()) marks[(r.GetString(1), r.GetString(2))] = new UpdateMark(ParseDate(r, 3)!.Value, r.GetString(4));
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT key, declined_at, declined_by FROM update_declines WHERE kind = 'windows'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) declines[r.GetString(0)] = new UpdateMark(ParseDate(r, 1)!.Value, r.GetString(2));
        }
        return (facts, pcs, devices, marks, declines);
    }

    private static RingSummary Summary(UpdateRing r) => new(r.Id, r.Name, r.Order, r.Pcs, r.Settings.Paused, r.Settings.Quality, r.Settings.GateRingId,
        r.Settings.GatePercent, r.Settings.QualityDelayDays, r.Settings.QualityDeadlineDays, r.Settings.Window,
        r.Settings.Drivers, r.Settings.Firmware, r.Settings.DriverDelayDays ?? r.Settings.QualityDelayDays);

    /// <summary>Every Windows update PCs have been offered (virus definitions left out: they always install straight away), ring by ring.</summary>
    public QualityUpdatesView ListQualityUpdates() => ListWindowsUpdates(f => !IsDriver(f.Categories) && !IsUpgrade(f.Categories, f.Title));

    private QualityUpdatesView ListWindowsUpdates(Func<UpdateFacts, bool> include)
    {
        var rings = ListRings();
        var resolver = RingResolver();
        var ringOf = RingOfEveryPc(resolver);
        var (facts, pcs, devices, marks, declines) = ReadQuality();
        var members = new Dictionary<long, IReadOnlyList<Guid>>();
        IReadOnlyList<Guid> In(long ring) => members.TryGetValue(ring, out var m) ? m : members[ring] = ringOf.Where(x => x.Value == ring).Select(x => x.Key).ToList();
        var now = Time.GetUtcNow();
        using var c = Db.Open();
        var list = new List<QualityUpdate>();
        foreach (var (key, states) in pcs)
        {
            var f = facts.GetValueOrDefault(key) ?? new UpdateFacts("", null, null, [], false, null);
            if (IsDefinition(f.Categories) || !include(f)) continue;
            var title = string.IsNullOrWhiteSpace(f.Title) ? (f.Kb is null ? "Windows update" : $"Update KB{f.Kb.TrimStart('K', 'B', 'k', 'b')}") : f.Title;
            var paused = marks.GetValueOrDefault((key, Paused));
            var pushed = marks.GetValueOrDefault((key, Pushed));
            var declined = declines.GetValueOrDefault(key);
            var age = f.FirstSeen is { } seen ? now - seen : TimeSpan.Zero;
            var progress = new List<RingProgress>();
            foreach (var ring in rings)
            {
                var mine = states.Where(s => ringOf.GetValueOrDefault(s.Device) == ring.Id).ToList();
                if (mine.Count == 0) continue;
                int installed = mine.Count(s => s.Status == "installed"), installing = mine.Count(s => s.Status == "installing"),
                    waiting = mine.Count(s => s.Status == "waiting"), failed = mine.Count(s => s.Status == "failed");
                var restart = mine.Count(s => s.Status == "installed" && devices.TryGetValue(s.Device, out var d) && d.RebootPending);
                var settings = ring.Settings;
                var delay = settings.DelayFor(f.Categories);
                string state; string? note = null; DateTimeOffset? due = null;
                if (waiting > 0)
                {
                    if (declined is not null) state = "declined";
                    else if (pushed is not null) { state = "installing"; note = "Pushed to all now"; }
                    else if (paused is not null) state = "paused";
                    else if (settings.Paused) state = "ring-paused";
                    else if (IsUpgrade(f.Categories, title) && !WindowsVersions.Mentions(title, settings.WindowsVersion)) state = "held";
                    else if (IsDriver(f.Categories) && (IsFirmware(f.Categories) ? settings.Firmware : settings.Drivers) == DriverModes.Never) state = "off";
                    else if (!RingAllows(settings with { QualityDelayDays = 0, DriverDelayDays = 0 }, f.Severity, f.Categories, TimeSpan.MaxValue, title)) state = "approve";
                    else if (age < TimeSpan.FromDays(delay))
                    {
                        state = "scheduled";
                        due = f.FirstSeen!.Value.AddDays(delay);
                    }
                    else if (settings.GateRingId is { } g && g != ring.Id && resolver.Get(g) is { } before
                             && RolloutState(c, UpdateKinds.Windows, key, null, In(before.Id), settings.GatePercent) is { Released: false } gate)
                    {
                        state = "gate";
                        note = gate.Tried == 0 ? $"Waiting for {before.Name} to try it" : $"Waiting for {before.Name}: {gate.Installed} of {gate.Tried} installed, needs {settings.GatePercent}%";
                    }
                    else state = "installing";
                    if (state == "installing" && settings.QualityDeadlineDays is { } days)
                        due = (f.FirstSeen ?? now).AddDays(delay + days);
                }
                else if (installing > 0)
                {
                    state = "installing";
                    if (pushed is not null) note = "Pushed to all now";
                    if (settings.QualityDeadlineDays is { } days && mine.Where(s => s.ApprovedAt is not null).Select(s => s.ApprovedAt!.Value).DefaultIfEmpty().Min() is { } first && first != default)
                        due = first.AddDays(days);
                }
                else state = failed > 0 ? "failed" : "done";
                progress.Add(new RingProgress(ring.Id, ring.Name, ring.Order, installed, installing, waiting, failed, restart, state, note, due));
            }
            // PCs in no ring (excluded from every ring that would include them) still count in the totals.
            list.Add(new QualityUpdate(key, title, f.Kb, f.Severity, f.Categories, Classify(title, f.Severity, f.Categories), f.MayRestart, f.FirstSeen,
                declined?.At, declined?.By, paused, pushed, marks.GetValueOrDefault((key, RolledBack)),
                states.Count(s => s.Status == "installed"), states.Count(s => s.Status == "installing"), states.Count(s => s.Status == "waiting"),
                states.Count(s => s.Status == "failed"),
                states.Count(s => s.Status == "installed" && devices.TryGetValue(s.Device, out var d) && d.RebootPending),
                progress, states.Where(s => s.Status == "failed").Select(s => s.Device).Take(50).ToList()));
        }
        var ordered = list.OrderByDescending(u => u.FirstSeen ?? DateTimeOffset.MinValue).ThenBy(u => u.Title, StringComparer.OrdinalIgnoreCase).ToList();
        return new QualityUpdatesView(rings.Select(Summary).ToList(), ordered);
    }

    /// <summary>The newest cumulative update for Windows (not a preview), else the newest security update: the one the overview follows.</summary>
    internal static QualityUpdate? Highlight(IEnumerable<QualityUpdate> updates)
    {
        var list = updates.Where(u => u.DeclinedAt is null && u.Classification != UpdateClasses.Preview).ToList();
        return list.Where(u => u.Title.Contains("Cumulative Update for Windows", StringComparison.OrdinalIgnoreCase)).MaxBy(u => u.FirstSeen ?? DateTimeOffset.MinValue)
            ?? list.Where(u => u.Classification == UpdateClasses.Security).MaxBy(u => u.FirstSeen ?? DateTimeOffset.MinValue);
    }

    /// <summary>The second Tuesday of a month, 10 am Pacific (when Microsoft releases), as local time on this server.</summary>
    internal static DateTimeOffset PatchTuesday(int year, int month)
    {
        var first = new DateTime(year, month, 1);
        var day = 1 + ((int)DayOfWeek.Tuesday - (int)first.DayOfWeek + 7) % 7 + 7;
        return new DateTimeOffset(new DateTime(year, month, day, 18, 0, 0), TimeSpan.Zero);   // 10 am Pacific, as UTC
    }

    /// <summary>When a maintenance window next opens after <paramref name="from"/> (local time), or now if it's open.</summary>
    internal static DateTime? NextWindowStart(MaintenanceWindow window, DateTime from)
    {
        if (window.Contains(from)) return from;
        var start = new DateTime(from.Year, from.Month, from.Day, Math.Clamp(window.StartHour, 0, 23), 0, 0);
        for (var i = 0; i < 8; i++)
        {
            var at = start.AddDays(i);
            if (at > from && window.Days.Contains((int)at.DayOfWeek)) return at;
        }
        return null;
    }

    public UpdatesOverview UpdatesOverview()
    {
        var view = ListQualityUpdates();
        var resolver = RingResolver();
        var ringOf = RingOfEveryPc(resolver);
        var (facts, pcs, devices, marks, declines) = ReadQuality();
        var now = Time.GetUtcNow();
        var byKey = view.Updates.ToDictionary(u => u.Key);
        var ringById = resolver.Rings.ToDictionary(r => r.Id);

        // What each PC is waiting for, among quality updates it should get (not drivers, new versions, definitions or declined ones).
        var perPc = devices.Keys.ToDictionary(d => d, _ => new List<(QualityUpdate U, string Status, string RingState)>());
        foreach (var (key, states) in pcs)
        {
            if (!byKey.TryGetValue(key, out var u) || u.DeclinedAt is not null || u.Classification is UpdateClasses.Driver or UpdateClasses.Version) continue;
            foreach (var s in states.Where(s => s.Status != "installed"))
            {
                var ringId = ringOf.GetValueOrDefault(s.Device);
                var state = ringId is { } id ? u.Rings.FirstOrDefault(r => r.RingId == id)?.State ?? "approve" : "approve";
                perPc[s.Device].Add((u, s.Status, state));
            }
        }

        var behind = new List<BehindPc>();
        int upToDate = 0, restart = 0, failed = 0, offline = 0, notScanned = 0, approval = 0, installing = 0, notDue = 0;
        var packages = ReadPackagesWaiting();
        foreach (var (id, pc) in devices)
        {
            var waits = perPc[id];
            // A Linux computer that's in touch and has packages waiting. A failed or approved one comes before a restart, as on Windows.
            if (packages.GetValueOrDefault(id) is { } linux && pc.LastSeen is { } last && now - last <= TimeSpan.FromDays(7) && !(pc.RebootPending && linux.Failed == 0))
            {
                var its = ringOf.GetValueOrDefault(id) is { } r ? ringById.GetValueOrDefault(r) : null;
                if (ExplainPackages(new BehindPc(id, pc.Hostname, "", "", Ring: its?.Name), linux, its?.Settings) is not { } why) { notDue++; continue; }
                switch (why.Reason) { case "failed": failed++; break; case "installing": installing++; break; default: approval++; break; }
                behind.Add(why with { User = GetDevice(id)?.Inventory?.LoggedOnUser });
                continue;
            }
            string? reason = null, detail = null;
            if (pc.LastSeen is null || now - pc.LastSeen > TimeSpan.FromDays(7))
            {
                if (waits.Count > 0 || pc.RebootPending) { reason = "offline"; detail = pc.LastSeen is { } seen ? $"Last seen {seen.LocalDateTime:MMM d}. It updates when it's back." : "Never checked in."; offline++; }
                else { upToDate++; continue; }
            }
            else if (waits.FirstOrDefault(w => w.Status == "failed") is { U: not null } fail)
            {
                reason = "failed"; failed++;
                detail = $"{fail.U.Title} didn't install{(waits.Count(w => w.Status == "failed") > 1 ? $", and {waits.Count(w => w.Status == "failed") - 1} more" : "")}.";
            }
            else if (pc.RebootPending) { reason = "restart"; detail = "Updates are installed; the PC needs a restart to finish."; restart++; }
            else if (waits.Any(w => w.Status == "installing")) { reason = "installing"; detail = $"{plural(waits.Count(w => w.Status == "installing"), "update")} approved, installing at its next check-in or maintenance window."; installing++; }
            else if (waits.Any(w => w.RingState is "approve" or "paused" or "ring-paused"))
            {
                reason = "approval"; approval++;
                var w = waits.First(w => w.RingState is "approve" or "paused" or "ring-paused");
                detail = w.RingState switch
                {
                    "paused" => $"{w.U.Title} is paused.",
                    "ring-paused" => "Its update ring is paused.",
                    _ => $"{plural(waits.Count(x => x.RingState == "approve"), "update")} waiting for you to approve.",
                };
            }
            else if (waits.Count > 0) { notDue++; continue; }   // its ring hasn't started yet: not behind
            else if (pc.ScannedAt is null) { reason = "notscanned"; detail = "It hasn't reported its updates yet."; notScanned++; }
            else { upToDate++; continue; }
            var pcRing = ringOf.GetValueOrDefault(id) is { } rid ? ringById.GetValueOrDefault(rid) : null;
            behind.Add(Explain(new BehindPc(id, pc.Hostname, reason!, detail!, Ring: pcRing?.Name),
                waits.Select(w => (w.U, w.Status)).ToList(), pc.LastSeen, pcRing?.Settings.QualityDelayDays ?? 0));
        }

        var highlight = Highlight(view.Updates);
        var coming = new List<ComingUp>();
        var local = Time.GetLocalNow().DateTime;
        foreach (var ring in view.Rings)
        {
            var toInstall = view.Updates.Where(u => u.DeclinedAt is null && u.Classification is not (UpdateClasses.Driver or UpdateClasses.Version))
                .SelectMany(u => u.Rings.Where(r => r.RingId == ring.Id && r.State == "installing")).Sum(r => r.Waiting + r.Installing);
            if (toInstall > 0 && ring.Window is { } window && NextWindowStart(window, local) is { } start)
                coming.Add(new ComingUp(new DateTimeOffset(start, Time.GetLocalNow().Offset),
                    $"{ring.Name}'s maintenance window: {plural(toInstall, "install")} waiting"));
        }
        if (highlight is not null)
            foreach (var r in highlight.Rings.Where(r => r.Due is { } due && due > now))
                coming.Add(new ComingUp(r.Due!.Value, r.State == "scheduled"
                    ? $"{r.Ring} starts getting {highlight.Title}"
                    : $"Deadline for {r.Ring}: PCs that haven't installed {(highlight.Kb is null ? "it" : $"KB{highlight.Kb.TrimStart('K', 'B')}")} install it at their next check-in. Restarts are never forced."));
        var next = PatchTuesday(now.Year, now.Month);
        if (next <= now) next = PatchTuesday(now.AddMonths(1).Year, now.AddMonths(1).Month);
        coming.Add(new ComingUp(next, $"{next.LocalDateTime:MMMM} updates from Microsoft (Patch Tuesday)"));

        return new UpdatesOverview(devices.Count, upToDate, restart, failed, offline, notScanned, approval, installing, notDue,
            behind.OrderBy(b => b.Reason).ThenBy(b => b.Hostname, StringComparer.OrdinalIgnoreCase).Take(500).ToList(),
            highlight, view.Rings, coming.OrderBy(x => x.When).Take(8).ToList(), next);
    }

    private static string plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    private void SetMark(string key, string mark, bool on, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = on
            ? "INSERT OR REPLACE INTO update_marks (kind, key, mark, at, by) VALUES ('windows', $key, $m, $now, $by)"
            : "DELETE FROM update_marks WHERE kind = 'windows' AND key = $key AND mark = $m";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$m", mark);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        cmd.ExecuteNonQuery();
    }

    private bool KnownWindowsUpdate(string key)
    {
        using var c = Db.Open();
        return ScalarLong(c, null, """
            SELECT (SELECT COUNT(*) FROM update_first_seen WHERE kind = 'windows' AND key = $k)
                 + (SELECT COUNT(*) FROM device_updates WHERE kind = 'windows' AND key = $k)
                 + (SELECT COUNT(*) FROM update_history WHERE kind = 'windows' AND key = $k)
            """, ("$k", key)) > 0;
    }

    /// <summary>Pauses an update everywhere: no ring approves it until it's started again. PCs already sent it keep it.</summary>
    public bool PauseUpdate(string key, bool paused, string actor)
    {
        if (!KnownWindowsUpdate(key)) return false;
        SetMark(key, Paused, paused, actor);
        if (paused) SetMark(key, Pushed, false, actor);
        return true;
    }

    /// <summary>
    /// Pushes an update to every PC now: it skips the rings' waits, gates and maintenance windows, and PCs that report
    /// it later get it straight away. Restarts are still never forced. Returns how many installs were queued.
    /// </summary>
    public int? PushUpdate(string key, string actor)
    {
        if (!KnownWindowsUpdate(key)) return null;
        Decline([new ApprovalItem(UpdateKinds.Windows, key, null)], actor, declined: false);
        SetMark(key, Paused, false, actor);
        SetMark(key, Pushed, true, actor);
        var count = Approve([new ApprovalItem(UpdateKinds.Windows, key, null)], actor);
        // PCs already approved but held for their window go now too: wake them.
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT device_id FROM update_approvals WHERE kind = 'windows' AND key = $k AND status = 'approved'";
            cmd.Parameters.AddWithValue("$k", key);
            using var r = cmd.ExecuteReader();
            var ids = new List<Guid>();
            while (r.Read()) ids.Add(Guid.Parse(r.GetString(0)));
            r.Close();
            foreach (var id in ids) RaiseQueued(id);
        }
        return count;
    }

    /// <summary>Approves an update for the PCs in some rings (null: every ring) that list it.</summary>
    public int ApproveForRings(string key, IReadOnlyList<long>? ringIds, string actor)
    {
        var resolver = RingResolver();
        var ringOf = RingOfEveryPc(resolver);
        var wanted = ringIds is { Count: > 0 } ? ringOf.Where(x => x.Value is { } r && ringIds.Contains(r)).Select(x => x.Key).ToList() : null;
        if (wanted is { Count: 0 }) return 0;
        Decline([new ApprovalItem(UpdateKinds.Windows, key, null)], actor, declined: false);
        return Approve([new ApprovalItem(UpdateKinds.Windows, key, wanted)], actor);
    }

    /// <summary>
    /// Rolls an update back: a script removes it from every PC that installed it, and it's declined so it doesn't come
    /// back. Needs the update's KB number. Returns the PCs it was sent to, or an error.
    /// </summary>
    public (int Sent, int Skipped, string? Error) RollBackUpdate(string key, string actor)
    {
        var view = ReadQuality();
        if (!view.Facts.TryGetValue(key, out var f) && !view.Pcs.ContainsKey(key)) return (0, 0, "That update isn't known here.");
        var kb = new string((f?.Kb ?? "").Where(char.IsDigit).ToArray());
        if (kb.Length is < 5 or > 8) return (0, 0, "This update has no KB number, so Windows can't be told which one to remove.");
        var cumulative = f!.Title.Contains("Cumulative Update for Windows", StringComparison.OrdinalIgnoreCase);
        var targets = view.Pcs.GetValueOrDefault(key)?.Where(s => s.Status == "installed").Select(s => s.Device).Distinct().ToList() ?? [];
        if (targets.Count == 0) return (0, 0, "No PC has this update installed.");
        Decline([new ApprovalItem(UpdateKinds.Windows, key, null)], actor);
        SetMark(key, Pushed, false, actor);
        SetMark(key, RolledBack, true, actor);
        int sent = 0, skipped = 0;
        foreach (var device in targets)
        {
            if (ScriptsAllowed(device) == false) { skipped++; continue; }
            RunScript(device, $"Remove KB{kb}", RollBackScript(kb, cumulative), 1800, actor);
            sent++;
        }
        return (sent, skipped, null);
    }

    /// <summary>Removes one Windows update with wusa, or, for a combined cumulative update wusa can't remove, with DISM.</summary>
    internal static string RollBackScript(string kb, bool cumulative) => $$"""
        $ErrorActionPreference = 'Stop'
        $kb = '{{kb}}'
        $cumulative = ${{(cumulative ? "true" : "false")}}
        if (-not (Get-HotFix -Id "KB$kb" -ErrorAction SilentlyContinue)) { "KB$kb isn't installed on this PC."; return }
        $p = Start-Process -FilePath "$env:SystemRoot\System32\wusa.exe" -ArgumentList "/uninstall /kb:$kb /quiet /norestart" -Wait -PassThru
        switch ($p.ExitCode) {
          0       { "KB$kb is removed."; return }
          3010    { "KB$kb is removed. Restart the PC to finish."; return }
          2359303 { "KB$kb isn't installed on this PC."; return }
        }
        if (-not $cumulative) { throw "Windows couldn't remove KB$kb (wusa exit code $($p.ExitCode))." }
        # Cumulative updates that include the servicing stack can only be removed with DISM: take off the newest rollup.
        $pkg = Get-WindowsPackage -Online | Where-Object { $_.PackageName -like 'Package_for_RollupFix*' -and $_.PackageState -eq 'Installed' } |
          Sort-Object InstallTime -Descending | Select-Object -First 1
        if (-not $pkg) { throw "Windows couldn't remove KB$kb (wusa exit code $($p.ExitCode)), and no cumulative update package was found." }
        Remove-WindowsPackage -Online -PackageName $pkg.PackageName -NoRestart | Out-Null
        "KB$kb ($($pkg.PackageName)) is removed. Restart the PC to finish."
        """;

    /// <summary>Asks every PC (in reach) to check for updates now. Returns how many were asked.</summary>
    public int ScanAllForUpdates(string actor)
    {
        var count = 0;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM devices WHERE revoked = 0";
        using var r = cmd.ExecuteReader();
        var ids = new List<Guid>();
        while (r.Read()) ids.Add(Guid.Parse(r.GetString(0)));
        r.Close();
        foreach (var id in ids.Where(InScope))
        {
            CreateCommand(id, CommandKinds.ScanUpdates, null, actor, expiresAt: Time.GetUtcNow().AddDays(1));
            count++;
        }
        return count;
    }
}

public sealed partial class Store
{
    /// <summary>A Windows update's title, for the audit log.</summary>
    public string? UpdateTitle(string key)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE((SELECT title FROM update_first_seen WHERE kind = 'windows' AND key = $k),
                            (SELECT title FROM device_updates WHERE kind = 'windows' AND key = $k LIMIT 1))
            """;
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }
}
