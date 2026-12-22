using System.Globalization;
using System.Text.RegularExpressions;
using DeviceHaven.Server.Vulnerabilities;

namespace DeviceHaven.Server.Data;

/// <summary>A Windows version: its build, and when Microsoft stops its security updates (Home and Pro, then Enterprise and Education).</summary>
public sealed record WindowsRelease(string Product, string Version, int Build, DateOnly? EndsPro, DateOnly? EndsEnterprise, bool Pickable = true)
{
    public string Name => $"{Product} {Version}";
}

public static partial class WindowsVersions
{
    /// <summary>Newest first. Dates are from Microsoft's Windows release information.</summary>
    public static readonly IReadOnlyList<WindowsRelease> All =
    [
        new("Windows 11", "26H2", 26300, new(2028, 10, 10), new(2029, 10, 9)),
        // Only comes with some new PCs: other PCs can't be moved to it.
        new("Windows 11", "26H1", 28000, null, null, Pickable: false),
        new("Windows 11", "25H2", 26200, new(2027, 10, 12), new(2028, 10, 10)),
        new("Windows 11", "24H2", 26100, new(2026, 10, 13), new(2027, 10, 12)),
        new("Windows 11", "23H2", 22631, new(2025, 11, 11), new(2026, 11, 10)),
        new("Windows 11", "22H2", 22621, new(2024, 10, 8), new(2025, 10, 14)),
        new("Windows 11", "21H2", 22000, new(2023, 10, 10), new(2024, 10, 8)),
        new("Windows 10", "22H2", 19045, new(2025, 10, 14), new(2025, 10, 14)),
        new("Windows 10", "21H2", 19044, new(2023, 6, 13), new(2024, 6, 11)),
    ];

    [GeneratedRegex(@"^\d{2}H[12]$", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    public static bool IsVersion(string? text) => text is not null && Pattern().IsMatch(text);

    /// <summary>Is this update's title about moving to exactly this version?</summary>
    public static bool Mentions(string? title, string? version) =>
        title is not null && version is not null && Regex.IsMatch(title, $@"\b{Regex.Escape(version)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static WindowsRelease? Of(string? osBuild) => VulnCatalog.WindowsBuild(osBuild) is { } b ? All.FirstOrDefault(v => v.Build == b.Build) : null;

    public static bool IsEnterprise(string? osName) => osName is not null
        && (osName.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) || osName.Contains("Education", StringComparison.OrdinalIgnoreCase))
        && !osName.Contains("Pro Education", StringComparison.OrdinalIgnoreCase);
}

/// <summary>How many PCs are on a version, and how long it's supported there. <see cref="State"/>: ok, ending (within 90 days), ended or unknown.</summary>
public sealed record VersionCount(string Name, int Pcs, DateOnly? Ends, string State);

/// <summary>One PC against its ring's version. <see cref="State"/> is one of the <see cref="ReadyStates"/>; <see cref="Fix"/> one of the <see cref="UpdateFixes"/>.</summary>
public sealed record VersionPc(Guid Id, string Hostname, string? Ring, string Windows, string? Target, string State, string Why, string? Detail, string? Fix, double? DiskFreeGb);

public sealed record VersionRing(long Id, string Name, string? Version, int Pcs, int There, long? GateRingId);

public sealed record FeatureUpdatesView(IReadOnlyList<VersionCount> Versions, IReadOnlyList<string> Choices, IReadOnlyList<VersionRing> Rings, IReadOnlyList<VersionPc> Pcs);

public static class ReadyStates
{
    public const string There = "there", Ready = "ready", Installing = "installing", Restart = "restart", Failed = "failed", Disk = "disk",
        Held = "held", Hardware = "hardware", Offline = "offline", Waiting = "waiting", NoTarget = "none";
}

/// <summary>Updates, Feature updates: the Windows version each ring keeps its PCs on, and which PCs can move.</summary>
public sealed partial class Store
{
    /// <summary>What a new Windows version needs free on the system drive.</summary>
    public const int UpgradeDiskGb = 20;

    public FeatureUpdatesView ListFeatureUpdates()
    {
        var now = Time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var resolver = RingResolver();
        var facts = ListDeviceFacts().ToDictionary(f => f.Id);
        var offers = UpgradeRows().ToLookup(u => u.Device);
        var holds = new Dictionary<Guid, string>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, version_holds FROM devices WHERE revoked = 0 AND version_holds IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read()) holds[Guid.Parse(r.GetString(0))] = r.GetString(1);
        }

        var pcs = new List<VersionPc>();
        var versions = new Dictionary<string, (WindowsRelease? Release, bool Enterprise, int Count)>();
        var ringPcs = new Dictionary<long, (int All, int There)>();
        foreach (var d in ListDevices().Where(d => !d.Revoked && d.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase) && !d.OsName.Contains("Server", StringComparison.OrdinalIgnoreCase)))
        {
            var f = facts.GetValueOrDefault(d.Id);
            var release = WindowsVersions.Of(f?.OsBuild) ?? WindowsVersions.Of(d.OsVersion + ".0");
            var enterprise = WindowsVersions.IsEnterprise(d.OsName);
            var name = release?.Name ?? (f?.OsBuild is { } b ? $"Windows build {b}" : "Windows, version not known yet");
            var bucket = name + (enterprise ? " Enterprise" : "");
            versions[bucket] = (release, enterprise, versions.GetValueOrDefault(bucket).Count + 1);

            var ring = resolver.For(d.Id, DeviceGroupId(d.Id)).Ring;
            var target = ring?.Settings.WindowsVersion;
            var (state, why, detail, fix) = Readiness(d.LastSeen, now, release, target, f, offers[d.Id].FirstOrDefault(o => WindowsVersions.Mentions(o.Title, target)), holds.GetValueOrDefault(d.Id), ring?.Settings.Paused == true);
            if (ring is not null)
            {
                var (all, there) = ringPcs.GetValueOrDefault(ring.Id);
                ringPcs[ring.Id] = (all + 1, there + (state == ReadyStates.There ? 1 : 0));
            }
            pcs.Add(new VersionPc(d.Id, d.DisplayName ?? d.Hostname, ring?.Name, name, target is null ? null : $"Windows 11 {target}", state, why, detail, fix, f?.DiskFreeGb));
        }

        var counts = versions.Select(v =>
        {
            var ends = v.Value.Enterprise ? v.Value.Release?.EndsEnterprise : v.Value.Release?.EndsPro;
            return new VersionCount(v.Key, v.Value.Count, ends, ends is not { } e ? "unknown" : e < today ? "ended" : e < today.AddDays(90) ? "ending" : "ok");
        }).OrderByDescending(v => v.Pcs).ThenBy(v => v.Name, StringComparer.Ordinal).ToList();
        var choices = WindowsVersions.All.Where(v => v.Pickable && v.Product == "Windows 11" && v.EndsEnterprise >= today).Select(v => v.Version).ToList();
        return new FeatureUpdatesView(counts, choices,
            resolver.Rings.Select(r => new VersionRing(r.Id, r.Name, r.Settings.WindowsVersion, ringPcs.GetValueOrDefault(r.Id).All, ringPcs.GetValueOrDefault(r.Id).There, r.Settings.GateRingId)).ToList(),
            pcs.OrderBy(p => p.State is ReadyStates.There or ReadyStates.NoTarget).ThenBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static (string State, string Why, string? Detail, string? Fix) Readiness(DateTimeOffset? seen, DateTimeOffset now, WindowsRelease? on, string? target,
        DeviceFacts? f, (Guid Device, string Key, string Title, string? Status, string? Message) offer, string? holds, bool paused)
    {
        if (target is null) return (ReadyStates.NoTarget, "Stays on the version it has", "Its ring has no version picked.", null);
        if (on is { Product: "Windows 11" } && string.CompareOrdinal(on.Version, target) >= 0) return (ReadyStates.There, on.Version == target ? "On it" : "On a newer version", null, null);
        if (seen is null || now - seen > TimeSpan.FromDays(7))
            return (ReadyStates.Offline, "Offline", seen is { } s ? $"Last seen {s.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)}." : "Never checked in.", UpdateFixes.Wake);
        var offered = offer.Key is not null;   // the ring's own version, not another one
        if (offered && offer.Status == "installed") return (ReadyStates.Restart, "Waiting for a restart", "The new version is installed and finishes when the PC restarts.", UpdateFixes.Remind);
        if (f is { DiskFreeGb: < UpgradeDiskGb and { } free })
            return (ReadyStates.Disk, "Not enough disk space", string.Create(CultureInfo.InvariantCulture, $"Needs {UpgradeDiskGb} GB free, has {free:0.#} GB."), UpdateFixes.Disk);
        if (offered && offer.Status == "failed")
        {
            var meaning = UpdateErrors.Explain(offer.Message);
            return (ReadyStates.Failed, meaning.Why, meaning.Detail, meaning.Fix);
        }
        if (offered && offer.Status == "approved") return (ReadyStates.Installing, "Installing", "At its next check-in or maintenance window. It can take an hour or more.", null);
        if (offered) return (ReadyStates.Ready, "Ready", paused ? "Its ring is paused." : "Starts when its ring does.", null);
        if (holds?.Split('|').Select(h => h.Split('=', 2)).FirstOrDefault(h => h.Length == 2 && h[0].Contains(target, StringComparison.OrdinalIgnoreCase)) is { } hold)
            return (ReadyStates.Held, "Held by Microsoft", $"A known problem with this PC's hardware or apps (safeguard hold {hold[1]}). Windows Update offers the version when it's fixed.", null);
        if (on is { Product: "Windows 10" } && (f?.Tpm == false || f?.SecureBoot == false))
            return (ReadyStates.Hardware, "May not meet Windows 11's requirements", f.Tpm == false ? "No TPM 2.0 was found. It may only be turned off in the BIOS." : "Secure Boot is off. Turn it on in the BIOS.", null);
        return f?.RebootPending == true
            ? (ReadyStates.Restart, "Waiting for a restart", "An earlier update needs a restart first.", UpdateFixes.Remind)
            : (ReadyStates.Waiting, "Not offered yet", "Windows Update hasn't offered the version to this PC. It can take a day after picking it.", UpdateFixes.Check);
    }

    /// <summary>The new Windows versions PCs are offered (or just installed), and how each approval went.</summary>
    private List<(Guid Device, string Key, string Title, string? Status, string? Message)> UpgradeRows()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT u.device_id, u.key, u.title, a.status, a.message, COALESCE(u.categories, '') FROM device_updates u
            LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
            WHERE u.kind = 'windows' AND (u.categories LIKE '%Upgrade%' OR u.title LIKE 'Feature update to Windows%') ORDER BY u.title
            """;
        using var r = cmd.ExecuteReader();
        var rows = new List<(Guid, string, string, string?, string?)>();
        while (r.Read()) rows.Add((Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return rows;
    }

    /// <summary>Approves the ring's Windows version on these PCs now, without waiting for the ring before. Only PCs that are offered it.</summary>
    public int UpgradeNow(IReadOnlyList<Guid> devices, string actor)
    {
        var resolver = RingResolver();
        var wanted = devices.ToHashSet();
        var items = UpgradeRows().Where(u => wanted.Contains(u.Device) && InScope(u.Device)
                && WindowsVersions.Mentions(u.Title, resolver.For(u.Device, DeviceGroupId(u.Device)).Ring?.Settings.WindowsVersion))
            .Select(u => new ApprovalItem("windows", u.Key, [u.Device])).ToList();
        return items.Count == 0 ? 0 : Approve(items, actor);
    }
}
