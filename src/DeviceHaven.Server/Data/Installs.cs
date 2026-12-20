using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;
using DeviceHaven.Server.Imaging;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>
/// One moment in an install, as its timeline shows it. State: done, running, failed or waiting. Stage is where
/// the install is along the eight stages (<see cref="InstallStages"/>).
/// </summary>
public sealed record InstallEvent(DateTimeOffset At, int Stage, string Title, string? Text, string State);

/// <summary>
/// One PC's install, from its first network start (or, from a USB drive, its enrolment) to its last step.
/// How: network or usb. Status: waiting (for you to approve), installing, failed (stopped on a step),
/// stalled (the PC went quiet), done, stopped (by you) or cancelled (not approved).
/// </summary>
public sealed record Install(Guid Id, string How, string Status, int Stage, string? Detail, int Percent, string? Ip,
    string? Manufacturer, string? Model, string? Serial, string? Disk, Guid? ImageId, string? ImageName, int? ImageVersion,
    string? Prestaged, string? ApprovedBy, Guid? DeviceId, string? Hostname, Guid? LogsCommand,
    IReadOnlyList<InstallEvent> Events, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, DateTimeOffset? FinishedAt);

public static class InstallStages
{
    public const int NetworkStart = 0, WindowsPe = 1, Disk = 2, CopyImage = 3, Drivers = 4, WindowsSetup = 5, Enrol = 6, Steps = 7;
    public static readonly IReadOnlyList<string> Names = ["Network start", "Windows PE", "Disk", "Copy image", "Drivers", "Windows setup", "Enrol", "Apps and steps"];

    /// <summary>Which stage the installer in Windows PE is at, from the step it reports. Null: no change.</summary>
    public static int? FromStep(string? step) => step switch
    {
        null => null,
        _ when step.StartsWith("Preparing the disk", StringComparison.Ordinal) => Disk,
        _ when step.StartsWith("Downloading the image", StringComparison.Ordinal) || step.StartsWith("Checking the download", StringComparison.Ordinal)
            || step.StartsWith("Installing Windows", StringComparison.Ordinal) => CopyImage,
        _ when step.StartsWith("Downloading drivers", StringComparison.Ordinal) || step.StartsWith("Adding drivers", StringComparison.Ordinal)
            || step.StartsWith("Making the disk start Windows", StringComparison.Ordinal) => Drivers,
        _ when step.StartsWith("Restarting into Windows", StringComparison.Ordinal) => WindowsSetup,
        _ => null,
    };

    /// <summary>What the timeline calls the start of a stage.</summary>
    public static string Title(int stage) => stage switch
    {
        Disk => "Preparing the disk",
        CopyImage => "Copying the image",
        Drivers => "Adding drivers",
        WindowsSetup => "Windows setup",
        _ => Names[stage],
    };
}

public static class InstallStatus
{
    public const string Waiting = "waiting", Installing = "installing", Failed = "failed", Stalled = "stalled", Done = "done", Stopped = "stopped", Cancelled = "cancelled";
    public static bool Finished(string status) => status is Done or Stopped or Cancelled;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<InstallEvent>))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class InstallJson : JsonSerializerContext;

public sealed partial class Store
{
    /// <summary>A PC copying the image that hasn't been heard from in this long has stopped.</summary>
    private static readonly TimeSpan InstallQuiet = TimeSpan.FromMinutes(30);
    /// <summary>A PC that restarted into Windows setup and hasn't enrolled in this long most likely stopped at a setup screen.</summary>
    private static readonly TimeSpan SetupQuiet = TimeSpan.FromHours(3);
    /// <summary>A PC waiting at network start for longer than the server keeps its session can't be approved any more.</summary>
    private static readonly TimeSpan WaitingQuiet = TimeSpan.FromHours(4);
    private static readonly TimeSpan KeepInstalls = TimeSpan.FromDays(180);

    private const string InstallColumns = """
        i.id, i.how, i.status, i.stage, i.detail, i.percent, i.ip, i.manufacturer, i.model, i.serial, i.disk, i.image_id, i.image_name, i.image_version,
        i.prestaged, i.approved_by, i.device_id, COALESCE(d.display_name, d.hostname, i.hostname), i.logs_command, i.events, i.started_at, i.updated_at, i.finished_at
        """;

    private static Install ReadInstall(SqliteDataReader r)
    {
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        Guid? G(int i) => r.IsDBNull(i) ? null : Guid.Parse(r.GetString(i));
        return new Install(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt32(3), S(4), r.GetInt32(5), S(6), S(7), S(8), S(9), S(10),
            G(11), S(12), r.IsDBNull(13) ? null : r.GetInt32(13), S(14), S(15), G(16), S(17), G(18),
            JsonSerializer.Deserialize(r.GetString(19), InstallJson.Default.ListInstallEvent) ?? [],
            ParseDate(r, 20)!.Value, ParseDate(r, 21)!.Value, ParseDate(r, 22));
    }

    /// <summary>Newest first. Technicians limited to some groups see only the installs of PCs in them.</summary>
    public IReadOnlyList<Install> ListInstalls(int take = 300)
    {
        MarkQuietInstalls();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {InstallColumns} FROM installs i LEFT JOIN devices d ON d.id = i.device_id ORDER BY i.started_at DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$take", take);
        using var r = cmd.ExecuteReader();
        var list = new List<Install>();
        while (r.Read())
        {
            var install = ReadInstall(r);
            if (Scope is not null && (install.DeviceId is not { } device || !InScope(device))) continue;
            list.Add(install);
        }
        return list;
    }

    public Install? GetInstall(Guid id)
    {
        MarkQuietInstalls();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {InstallColumns} FROM installs i LEFT JOIN devices d ON d.id = i.device_id WHERE i.id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var install = ReadInstall(r);
        return Scope is not null && (install.DeviceId is not { } device || !InScope(device)) ? null : install;
    }

    /// <summary>The newest install of this PC (since it enrolled).</summary>
    public Install? InstallOfDevice(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {InstallColumns} FROM installs i LEFT JOIN devices d ON d.id = i.device_id WHERE i.device_id = $d ORDER BY i.started_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadInstall(r) : null;
    }

    private void SaveInstall(Install i) => Execute("""
        INSERT OR REPLACE INTO installs (id, how, status, stage, detail, percent, ip, manufacturer, model, serial, macs, disk, image_id, image_name, image_version,
            prestaged, approved_by, device_id, hostname, logs_command, events, started_at, updated_at, finished_at)
        VALUES ($id, $how, $st, $stage, $detail, $pct, $ip, $man, $model, $serial, (SELECT macs FROM installs WHERE id = $id), $disk, $img, $imgn, $imgv,
            $pre, $by, $dev, $host, $logs, $ev, $start, $now, $fin)
        """,
        ("$id", i.Id.ToString()), ("$how", i.How), ("$st", i.Status), ("$stage", i.Stage), ("$detail", N(Clip(i.Detail, 300))), ("$pct", i.Percent),
        ("$ip", N(i.Ip)), ("$man", N(i.Manufacturer)), ("$model", N(i.Model)), ("$serial", N(i.Serial)), ("$disk", N(i.Disk)),
        ("$img", N(i.ImageId?.ToString())), ("$imgn", N(i.ImageName)), ("$imgv", (object?)i.ImageVersion ?? DBNull.Value),
        ("$pre", N(i.Prestaged)), ("$by", N(i.ApprovedBy)), ("$dev", N(i.DeviceId?.ToString())), ("$host", N(i.Hostname)), ("$logs", N(i.LogsCommand?.ToString())),
        ("$ev", JsonSerializer.Serialize(i.Events.TakeLast(60).ToList(), InstallJson.Default.ListInstallEvent)),
        ("$start", i.StartedAt.ToString("O", CultureInfo.InvariantCulture)), ("$now", Now),
        ("$fin", N(i.FinishedAt?.ToString("O", CultureInfo.InvariantCulture))));

    private static object N(string? value) => string.IsNullOrEmpty(value) ? DBNull.Value : value;

    /// <summary>Adds a moment to the timeline. What was running before it is now done (or failed, when this one is).</summary>
    private static List<InstallEvent> Then(Install i, InstallEvent next) =>
        [.. i.Events.Select(e => e.State == "running" || (e.State == "waiting" && next.State != "waiting") ? e with { State = "done" } : e), next];

    private Install? GetInstallRaw(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {InstallColumns} FROM installs i LEFT JOIN devices d ON d.id = i.device_id WHERE i.id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadInstall(r) : null;
    }

    // ---------- From the network ----------

    /// <summary>
    /// A PC reached Windows PE from the network and is showing its code. <paramref name="bootedAt"/> is when it
    /// first asked for boot files, if the server saw that.
    /// </summary>
    public Guid StartNetworkInstall(BootHello hello, string ip, string code, DateTimeOffset? bootedAt)
    {
        var now = Time.GetUtcNow();
        var model = $"{hello.Manufacturer} {hello.Model}".Trim();
        var disks = hello.Disks.Where(d => d.SizeBytes is 0 or >= 20_000_000_000).ToList();
        var events = new List<InstallEvent>
        {
            new(bootedAt ?? now, InstallStages.NetworkStart, "Started from the network", $"Got its boot files from this server, at {ip}.", "done"),
            new(now, InstallStages.WindowsPe, "Windows PE started",
                $"{(model.Length > 0 ? model : "A PC")}{(hello.Serial is { Length: > 0 } s ? $", serial {s}" : "")}. " +
                (disks.Count switch { 0 => "No disk found.", 1 => $"One disk: {DiskText(disks[0])}.", _ => $"{disks.Count} disks." }) + $" Its screen shows code {code}.",
                "waiting"),
        };
        var install = new Install(Guid.NewGuid(), "network", InstallStatus.Waiting, InstallStages.WindowsPe, $"Waiting for you to approve: code {code}", 0, ip,
            Clip(hello.Manufacturer, 100), Clip(hello.Model, 100), CleanSerial(hello.Serial), null, null, null, null, null, null, null, null, null,
            events, bootedAt ?? now, now, null);
        SaveInstall(install);
        Execute("UPDATE installs SET macs = $m WHERE id = $id", ("$id", install.Id.ToString()),
            ("$m", JsonSerializer.Serialize(hello.Macs.Select(CleanMac).OfType<string>().ToList(), InstallJson.Default.ListString)));
        return install.Id;
    }

    internal static string DiskText(BootDisk d) =>
        $"{(d.SizeBytes > 0 ? $"{d.SizeBytes / 1_000_000_000:N0} GB" : "size unknown")}{(d.Name is { Length: > 0 } n ? $" {n}" : "")}";

    /// <summary>You (or the PC's pre-staged entry) let it install. Name: what Windows will call it, when known.</summary>
    public void InstallApproved(Guid id, OsImage image, BootDisk? disk, int diskNumber, string? name, string? prestaged, string actor)
    {
        if (GetInstallRaw(id) is not { } i) return;
        // Pre-staged PCs, and other PCs when the rules say to install the default image, install with nobody approving.
        var by = actor is "pre-staged" or NetworkBootRules.DefaultImageActor ? null : actor;
        var version = image.ActiveVersion > 0 ? image.ActiveVersion : image.BuiltVersion;
        var diskText = disk is null ? $"disk {diskNumber}" : DiskText(disk);
        var title = actor == NetworkBootRules.DefaultImageActor ? "Rules: installing the default image without asking"
            : by is null ? "Pre-staged: installing without asking" : $"Approved by {by}";
        var text = $"{image.Name}, build {version}, onto {diskText}{(name is null ? "" : $", named {name}")}.";
        SaveInstall(i with
        {
            Status = InstallStatus.Installing, Detail = "Starting the install", ImageId = image.Id, ImageName = image.Name, ImageVersion = version,
            Disk = diskText, Hostname = name, Prestaged = prestaged, ApprovedBy = by,
            Events = Then(i, new InstallEvent(Time.GetUtcNow(), InstallStages.WindowsPe, title, text, "done")),
        });
    }

    /// <summary>Not approved: the PC was told to stop.</summary>
    /// <summary>The PC was turned away (by someone, or by the rules) and starts from its own disk. Nothing on it changed.</summary>
    public void InstallCancelled(Guid id, string actor, string? title = null, string? text = null)
    {
        if (GetInstallRaw(id) is not { Status: InstallStatus.Waiting } i) return;
        var now = Time.GetUtcNow();
        SaveInstall(i with
        {
            Status = InstallStatus.Cancelled, Detail = title ?? $"Not approved, by {actor}", FinishedAt = now,
            Events = [.. i.Events.Select(e => e.State == "waiting" ? e with { State = "done" } : e),
                new InstallEvent(now, i.Stage, title ?? "Not approved", text ?? $"{actor} turned it away. It starts from its own disk; nothing on it was changed.", "failed")],
        });
    }

    /// <summary>What the installer in Windows PE says it's doing.</summary>
    public void InstallProgress(Guid id, string step, int percent, bool failed)
    {
        if (GetInstallRaw(id) is not { } i || InstallStatus.Finished(i.Status)) return;
        var now = Time.GetUtcNow();
        if (failed)
        {
            if (i.Status == InstallStatus.Failed) return;
            var why = step.StartsWith("Failed: ", StringComparison.Ordinal) ? step["Failed: ".Length..] : step;
            SaveInstall(i with
            {
                Status = InstallStatus.Failed, Detail = $"Stopped while {InstallStages.Title(i.Stage).ToLowerInvariant()}: {why}",
                Events = [.. i.Events.Select(e => e.State == "running" ? e with { State = "failed" } : e),
                    new InstallEvent(now, i.Stage, $"Stopped: {why}", "The PC shows the same message. Fix what it says and start it from the network again: a new install starts.", "failed")],
            });
            return;
        }
        var stage = InstallStages.FromStep(step) ?? i.Stage;
        var events = i.Events.ToList();
        if (stage > i.Stage)
        {
            var text = stage switch
            {
                InstallStages.Disk => i.Disk is { } d ? $"{d}: erased and partitioned for UEFI." : "Erased and partitioned for UEFI.",
                InstallStages.CopyImage => $"{i.ImageName} from this server.",
                InstallStages.Drivers => "The image's drivers, and packs for this model when the image asks for them.",
                InstallStages.WindowsSetup => "Restarted into the new Windows. It sets itself up from the answer file, with no questions, then enrols.",
                _ => null,
            };
            events = Then(i with { Events = events }, new InstallEvent(now, stage, InstallStages.Title(stage), text, "running"));
        }
        SaveInstall(i with { Stage = stage, Percent = Math.Clamp(percent, 0, 100), Detail = $"{step}", Events = events });
    }

    // ---------- Enrolment and the steps after it ----------

    /// <summary>
    /// A PC enrolled with an image's code: it's the end of a network install from the same address (or the only
    /// one waiting for Windows setup), or else it came from a USB drive.
    /// </summary>
    public void InstallEnrolled(Guid deviceId, string hostname, Guid imageId, string? ip, long? groupId, bool hasSteps)
    {
        var now = Time.GetUtcNow();
        var open = ListInstallsRaw("i.how = 'network' AND i.device_id IS NULL AND i.image_id = $img AND i.status IN ('installing', 'stalled') AND i.stage >= 4",
            ("$img", imageId.ToString())).Where(x => now - x.UpdatedAt < TimeSpan.FromHours(12)).ToList();
        static string? Plain(string? a) => a?.StartsWith("::ffff:", StringComparison.Ordinal) == true ? a[7..] : a;
        var install = open.FirstOrDefault(x => ip is not null && Plain(x.Ip) == Plain(ip)) ?? (open.Count == 1 ? open[0] : null);
        var image = GetImage(imageId);
        if (install is null)
        {
            var version = image is null ? (int?)null : image.ActiveVersion > 0 ? image.ActiveVersion : image.BuiltVersion;
            install = new Install(Guid.NewGuid(), "usb", InstallStatus.Installing, InstallStages.WindowsSetup, null, 100, ip, null, null, null, null,
                imageId, image?.Name, version, null, null, null, null, null,
                [new InstallEvent(now, InstallStages.WindowsSetup, "Installed from a USB drive",
                    "Windows was installed and set up from a DeviceHaven USB drive. DeviceHaven hears from a USB install once Windows is running.", "done")],
                now, now, null);
        }
        var group = groupId is { } g ? ListGroups().FirstOrDefault(x => x.Id == g)?.Name : null;
        var enrolled = new InstallEvent(now, InstallStages.Enrol, "Enrolled",
            $"As {hostname}{(group is null ? "" : $", in group {group}")}. Its group's policies and apps follow.", "done");
        var events = Then(install, enrolled);
        install = install with { DeviceId = deviceId, Hostname = hostname, Stage = InstallStages.Enrol, Percent = 100, Events = events };
        if (hasSteps)
        {
            var count = image is null ? 0 : SetupStepCount(image);
            install = install with
            {
                Stage = InstallStages.Steps, Detail = $"Apps and steps: 0 of {count}",
                Events = [.. events, new InstallEvent(now, InstallStages.Steps, "Apps and steps", $"{plural(count, "step")} from the image's After install tab, in order.", "running")],
            };
        }
        else install = install with { Status = InstallStatus.Done, Detail = "Installed", FinishedAt = now };
        SaveInstall(install);
    }


    /// <summary>The PC's first inventory: fills in its model and serial (a USB install doesn't know them before).</summary>
    public void InstallInventory(Guid deviceId, InventorySnapshot inventory)
    {
        if (InstallOfDevice(deviceId) is not { } i || (i.Model is not null && i.Serial is not null)) return;
        SaveInstall(i with { Manufacturer = i.Manufacturer ?? Clip(inventory.Manufacturer, 100), Model = i.Model ?? Clip(inventory.Model, 100), Serial = i.Serial ?? CleanSerial(inventory.SerialNumber) });
    }

    /// <summary>The PC's after-install steps moved along: the install says where they are.</summary>
    private void InstallStepsChanged(Guid deviceId, IReadOnlyList<DeployStepState> steps, int current, string status, DateTimeOffset? at = null)
    {
        if (InstallOfDevice(deviceId) is not { } i || i.Stage < InstallStages.Enrol) return;
        var now = at ?? Time.GetUtcNow();
        var finished = steps.Count(s => s.Status is "done" or "skipped" or "failed");
        var skipped = steps.Count(s => s.Status == "skipped");
        var step = current < steps.Count ? steps[current] : null;
        var (newStatus, detail, title, state) = status switch
        {
            "done" => (InstallStatus.Done, skipped > 0 ? $"Done, {plural(skipped, "step")} skipped" : "Installed", "Apps and steps", "done"),
            "failed" => (InstallStatus.Failed, $"Stopped on step {current + 1}: {step?.Title}{(step?.Message is { Length: > 0 } m ? $" ({m})" : "")}",
                $"Apps and steps: stopped on step {current + 1} of {steps.Count}", "failed"),
            "stopped" => (InstallStatus.Stopped, $"Stopped at step {current + 1} of {steps.Count}", "Apps and steps: stopped", "failed"),
            _ => (InstallStatus.Installing, $"Apps and steps: {finished} of {steps.Count}{(step is null ? "" : $" · {step.Title}")}", "Apps and steps", "running"),
        };
        var text = status switch
        {
            "done" => $"{plural(steps.Count - skipped, "step")} done{(skipped > 0 ? $", {skipped} skipped" : "")}.",
            "failed" => "Waiting for you. The PC carries on as it is until you decide.",
            "stopped" => "Stopped in the console. What already ran stays.",
            _ => $"{plural(steps.Count, "step")} from the image's After install tab, in order.",
        };
        var events = i.Events.ToList();
        var index = events.FindLastIndex(e => e.Stage == InstallStages.Steps);
        var evt = new InstallEvent(index >= 0 && state == "running" ? events[index].At : now, InstallStages.Steps, title, text, state);
        if (index >= 0) events[index] = evt; else events.Add(evt);
        SaveInstall(i with
        {
            Status = newStatus, Stage = InstallStages.Steps, Detail = detail, Events = events,
            FinishedAt = InstallStatus.Finished(newStatus) ? now : null,
        });
    }

    /// <summary>Asks the PC for Windows setup's logs; they arrive with its next check-in. Null when asked.</summary>
    public string? RequestInstallLogs(Guid id, string actor)
    {
        if (GetInstall(id) is not { DeviceId: { } deviceId } i) return "This PC hasn't enrolled yet, so DeviceHaven can't ask it. Its setup logs are in C:\\Windows\\Panther on the PC.";
        if (ScriptsAllowed(deviceId) == false) return "Scripts are turned off on this PC, so its logs can't be read from here.";
        var command = RunScript(deviceId, "Read Windows setup logs", SetupLogsScript, 120, actor);
        SaveInstall(i with { LogsCommand = command });
        return null;
    }

    /// <summary>Windows setup's error log in full and the end of its main log, from both places setup writes them.</summary>
    internal const string SetupLogsScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        $panther = Join-Path $env:SystemRoot 'Panther'
        $logs = @(
          @{ Path = (Join-Path $panther 'setuperr.log'); Lines = 300 },
          @{ Path = (Join-Path $panther 'UnattendGC\setuperr.log'); Lines = 300 },
          @{ Path = (Join-Path $panther 'setupact.log'); Lines = 250 },
          @{ Path = (Join-Path $panther 'UnattendGC\setupact.log'); Lines = 250 }
        )
        foreach ($log in $logs) {
          if (-not (Test-Path $log.Path)) { continue }
          "===== $($log.Path) (last $($log.Lines) lines) ====="
          Get-Content -Path $log.Path -Tail $log.Lines
          ''
        }
        """;

    private List<Install> ListInstallsRaw(string where, params (string Name, object Value)[] args)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {InstallColumns} FROM installs i LEFT JOIN devices d ON d.id = i.device_id WHERE {where} ORDER BY i.started_at DESC";
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        var list = new List<Install>();
        while (r.Read()) list.Add(ReadInstall(r));
        return list;
    }

    /// <summary>
    /// Installs that went quiet: a network PC that stopped talking to the server, a PC that never came back
    /// from Windows setup, or one left waiting longer than the server keeps its session. Old ones go.
    /// </summary>
    private void MarkQuietInstalls()
    {
        var now = Time.GetUtcNow();
        foreach (var i in ListInstallsRaw("i.status IN ('waiting', 'installing') AND i.device_id IS NULL"))
        {
            var quiet = now - i.UpdatedAt;
            var (stalled, why, text) = i switch
            {
                { Status: InstallStatus.Waiting } when quiet > WaitingQuiet =>
                    (true, "Nobody approved it in time", "The server forgets a waiting PC after four hours. Start it from the network again to install it."),
                { Status: InstallStatus.Installing, Stage: InstallStages.WindowsSetup } when quiet > SetupQuiet =>
                    (true, "Never enrolled after Windows setup", "Windows setup may have stopped on a screen. Look at the PC; its setup logs are in C:\\Windows\\Panther."),
                { Status: InstallStatus.Installing, Stage: < InstallStages.WindowsSetup } when quiet > InstallQuiet =>
                    (true, "The PC stopped talking to the server", "It may have lost its network or been turned off. Start it from the network again: a new install starts."),
                _ => (false, "", ""),
            };
            if (!stalled) continue;
            SaveInstall(i with
            {
                Status = InstallStatus.Stalled, Detail = why,
                Events = [.. i.Events.Select(e => e.State is "running" or "waiting" ? e with { State = "failed" } : e), new InstallEvent(now, i.Stage, why, text, "failed")],
            });
        }
        Execute("DELETE FROM installs WHERE started_at < $before", ("$before", now.Subtract(KeepInstalls).ToString("O", CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// PCs set up from an image before installs were kept: one record each, from their setup run, so the
    /// Installs list isn't empty after an upgrade.
    /// </summary>
    public void RecordEarlierInstalls()
    {
        foreach (var run in ListSetupRuns(500))
        {
            if (InstallOfDevice(run.DeviceId) is not null) continue;
            var events = new List<InstallEvent>
            {
                new(run.StartedAt, InstallStages.Enrol, "Enrolled", $"As {run.Hostname}. Installed before DeviceHaven kept a timeline of each install.", "done"),
                new(run.StartedAt, InstallStages.Steps, "Apps and steps", null, run.Status == "running" ? "running" : run.Status == "done" ? "done" : "failed"),
            };
            var status = run.Status switch { "done" => InstallStatus.Done, "failed" => InstallStatus.Failed, "stopped" => InstallStatus.Stopped, _ => InstallStatus.Installing };
            SaveInstall(new Install(Guid.NewGuid(), "earlier", status, InstallStages.Steps, null, 100, null, null, null, null, null, run.ImageId, run.ImageName, null,
                null, null, run.DeviceId, run.Hostname, null, events, run.StartedAt, run.UpdatedAt, InstallStatus.Finished(status) ? run.UpdatedAt : null));
            InstallStepsChanged(run.DeviceId, run.Steps, run.Current, run.Status, run.UpdatedAt);
        }
    }
}
