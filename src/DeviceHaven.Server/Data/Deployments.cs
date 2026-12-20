using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// One step a PC installed from an image goes through after it enrols, in order, like an SCCM task sequence.
/// Kind: package (Ref = package id), app (catalog id), script (saved script id), library (ready-made script id),
/// capability (a Windows capability name, such as OpenSSH.Server~~~~0.0.1.0) or restart.
/// </summary>
public sealed record DeployStep(string Kind, string? Ref = null, bool ContinueOnError = false, StepCondition? When = null);

/// <summary>
/// Which PCs a step is for; none means every PC. Kind: laptop (has a battery), desktop (no battery), tpm (has a TPM),
/// model (the model contains one of the comma-separated Value) or name (the PC's name starts with one of them).
/// </summary>
public sealed record StepCondition(string Kind, string? Value = null);

public static class StepConditions
{
    public const string Laptop = "laptop", Desktop = "desktop", Tpm = "tpm", Model = "model", Name = "name";
    public static readonly IReadOnlyList<string> All = [Laptop, Desktop, Tpm, Model, Name];

    /// <summary>The condition in words, as the console and a skipped step show it.</summary>
    public static string Text(StepCondition? c) => c?.Kind switch
    {
        null => "Every PC",
        Laptop => "Laptops only",
        Desktop => "Desktops only",
        Tpm => "Has a TPM",
        Model => $"Model is {Parts(c.Value).DefaultIfEmpty("?").Aggregate((a, b) => $"{a} or {b}")}",
        Name => $"Name starts with {Parts(c.Value).DefaultIfEmpty("?").Aggregate((a, b) => $"{a} or {b}")}",
        _ => c.Kind,
    };

    public static IReadOnlyList<string> Parts(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Whether the PC meets it; null when it hasn't reported enough to tell yet.</summary>
    public static bool? Met(StepCondition? c, InventorySnapshot? inventory, string hostname)
    {
        if (c is null) return true;
        if (c.Kind == Name) return Parts(c.Value).Any(p => (inventory?.Hostname ?? hostname).StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (inventory is null) return null;
        var battery = (inventory.Batteries?.Count ?? 0) > 0;
        return c.Kind switch
        {
            Laptop => battery,
            Desktop => !battery,
            Tpm => inventory.Security?.Tpm == true,
            Model => Parts(c.Value).Any(p => (inventory.Model ?? "").Contains(p, StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }
}

/// <summary>A command that runs once for each person, as them, the first time they sign in to a PC installed from the image.</summary>
public sealed record SignInCommand(string Name, string Command, StepCondition? When = null);

public static class DeployKinds
{
    public const string Package = "package";
    public const string App = "app";
    public const string Script = "script";
    public const string Library = "library";
    public const string Capability = "capability";
    public const string Restart = "restart";
    public const string BitLocker = "bitlocker";
    /// <summary>Not chosen by you: sets up the image's first sign-in commands, ahead of the other steps.</summary>
    public const string SignIn = "signin";
    public static readonly IReadOnlyList<string> All = [Package, App, Script, Library, Capability, BitLocker, Restart];
}

/// <summary>A step as the PC works through it: waiting, running, done, failed or skipped.</summary>
public sealed record DeployStepState(string Kind, string? Ref, string Title, bool ContinueOnError, string Status = "waiting",
    Guid? CommandId = null, string? Message = null, DateTimeOffset? At = null, StepCondition? When = null);

/// <summary>A PC working through its image's after-install steps.</summary>
public sealed record SetupRun(Guid DeviceId, string Hostname, Guid ImageId, string ImageName, IReadOnlyList<DeployStepState> Steps,
    int Current, string Status, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt);

/// <summary>
/// A PC you know is coming, by serial number or network address: its name, group and image, so
/// installing it needs nobody to type anything.
/// </summary>
public sealed record PrestagedPc(Guid Id, string? Serial, string? Mac, string? Name, long? GroupId, Guid? ImageId, string? Note,
    DateTimeOffset CreatedAt, Guid? UsedBy, DateTimeOffset? UsedAt, Guid? Replaces = null);

/// <summary>A reference PC being captured: prepared (Sysprep), then started from the network to send its Windows in.</summary>
public sealed record CaptureJob(Guid Id, Guid DeviceId, string Hostname, string? Serial, string? Mac, Guid BaseSourceId, string Status, string? Message,
    long Received, Guid? SourceId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<DeployStepState>))]
internal sealed partial class DeployJson : JsonSerializerContext;

public sealed partial class Store
{
    /// <summary>How long after a restart step before the next one starts, so it isn't sent to a PC that's going down.</summary>
    private static readonly TimeSpan AfterRestart = TimeSpan.FromMinutes(3);

    // ---------- Setup runs ----------

    /// <summary>Starts the image's after-install steps on a PC that just enrolled with the image's code.</summary>
    public void StartSetupRun(Guid deviceId, Guid imageId)
    {
        if (GetImage(imageId) is not { } image || SetupStepCount(image) == 0) return;
        var states = (image.Settings.AfterSteps ?? []).Select(s => new DeployStepState(s.Kind, s.Ref, StepTitle(s), s.ContinueOnError, When: s.When)).ToList();
        // First sign-in commands are put in place before anything else, so they're ready whenever someone signs in.
        if (image.Settings.FirstSignIn is { Count: > 0 } signIn)
            states.Insert(0, new DeployStepState(DeployKinds.SignIn, null, $"Set up first sign-in ({plural(signIn.Count, "command")})", true));
        Execute("""
            INSERT OR REPLACE INTO setup_runs (device_id, image_id, image_name, steps, current, status, started_at, updated_at)
            VALUES ($d, $i, $n, $s, 0, 'running', $now, $now)
            """, ("$d", deviceId.ToString()), ("$i", imageId.ToString()), ("$n", image.Name),
            ("$s", JsonSerializer.Serialize(states, DeployJson.Default.ListDeployStepState)), ("$now", Now));
    }

    /// <summary>How many steps a PC installed from the image goes through once it enrols.</summary>
    public static int SetupStepCount(OsImage image) =>
        (image.Settings.AfterSteps?.Count ?? 0) + (image.Settings.FirstSignIn is { Count: > 0 } ? 1 : 0);

    /// <summary>How long a step with a condition waits for the PC's first inventory before it's skipped.</summary>
    private static readonly TimeSpan WaitForInventory = TimeSpan.FromMinutes(30);

    public string StepTitle(DeployStep s) => s.Kind switch
    {
        DeployKinds.Package => Guid.TryParse(s.Ref, out var id) && GetPackage(id) is { } p ? $"Install {p.Name}" : "Install a deleted package",
        DeployKinds.App => $"Install {AppName(s.Ref ?? "")}",
        DeployKinds.Script => long.TryParse(s.Ref, out var sid) && ListScripts().FirstOrDefault(x => x.Id == sid) is { } sc ? $"Run {sc.Name}" : "Run a deleted script",
        DeployKinds.Library => ScriptLibrary.Find(s.Ref ?? "") is { } l ? $"Run {l.Title}" : $"Run {s.Ref}",
        DeployKinds.Capability => $"Add {Imaging.ImageCatalog.Capabilities.FirstOrDefault(c => c.Name == s.Ref)?.Title ?? $"Windows capability {s.Ref}"}",
        DeployKinds.BitLocker => "Turn on BitLocker",
        DeployKinds.Restart => "Restart",
        _ => s.Kind,
    };

    public IReadOnlyList<SetupRun> ListSetupRuns(int take = 100)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT r.device_id, COALESCE(d.hostname, '?'), r.image_id, r.image_name, r.steps, r.current, r.status, r.started_at, r.updated_at
            FROM setup_runs r LEFT JOIN devices d ON d.id = r.device_id
            ORDER BY (r.status = 'running') DESC, r.updated_at DESC LIMIT $take
            """;
        cmd.Parameters.AddWithValue("$take", take);
        using var r = cmd.ExecuteReader();
        var list = new List<SetupRun>();
        while (r.Read())
        {
            var deviceId = Guid.Parse(r.GetString(0));
            if (!InScope(deviceId)) continue;
            list.Add(new SetupRun(deviceId, r.GetString(1), Guid.Parse(r.GetString(2)), r.GetString(3),
                JsonSerializer.Deserialize(r.GetString(4), DeployJson.Default.ListDeployStepState) ?? [],
                r.GetInt32(5), r.GetString(6), ParseDate(r, 7)!.Value, ParseDate(r, 8)!.Value));
        }
        return list;
    }

    public SetupRun? GetSetupRun(Guid deviceId) => ListSetupRuns(1000).FirstOrDefault(r => r.DeviceId == deviceId);

    private void SaveSetupRun(Guid deviceId, IReadOnlyList<DeployStepState> steps, int current, string status)
    {
        Execute("UPDATE setup_runs SET steps = $s, current = $c, status = $st, updated_at = $now WHERE device_id = $d",
            ("$d", deviceId.ToString()), ("$s", JsonSerializer.Serialize(steps.ToList(), DeployJson.Default.ListDeployStepState)),
            ("$c", current), ("$st", status), ("$now", Now));
        InstallStepsChanged(deviceId, steps, current, status);
    }

    /// <summary>
    /// Moves a PC's setup along: notes how the running step went, and sends the next one. Called at each
    /// check-in (results arrive with them), so nothing needs a timer.
    /// </summary>
    public void AdvanceSetupRun(Guid deviceId)
    {
        if (GetSetupRun(deviceId) is not { Status: "running" } run) return;
        var steps = run.Steps.ToList();
        var current = run.Current;
        for (var guard = 0; guard < 50 && current < steps.Count; guard++)
        {
            var step = steps[current];
            if (step.Status == "running" && step.CommandId is { } commandId)
            {
                var command = GetCommand(commandId);
                if (command is null || command.Status is "pending" or "sent") break;   // still going
                var ok = command.Status == "done";
                steps[current] = step with { Status = ok ? "done" : "failed", Message = Clip(command.Result ?? command.Status, 300), At = Time.GetUtcNow() };
                if (!ok && !step.ContinueOnError)
                {
                    SaveSetupRun(deviceId, steps, current, "failed");
                    Audit("image setup", "imaging.setup_failed", run.Hostname, $"{step.Title}: {command.Result ?? command.Status}");
                    return;
                }
                current++;
                continue;
            }
            if (step.Status is "done" or "failed" or "skipped") { current++; continue; }

            // Give a restarting PC time to go down before sending it more.
            if (current > 0 && steps[current - 1] is { Kind: DeployKinds.Restart, Status: "done", At: { } restarted } && Time.GetUtcNow() - restarted < AfterRestart) break;

            // A step for some PCs only: decided from what the PC reported (its first inventory comes with its first check-in).
            if (step.When is { } when)
            {
                var met = StepConditions.Met(when, GetDevice(deviceId)?.Inventory, run.Hostname);
                if (met is null && Time.GetUtcNow() - run.StartedAt < WaitForInventory) break;
                if (met != true)
                {
                    steps[current] = step with
                    {
                        Status = "skipped", At = Time.GetUtcNow(),
                        Message = met is null ? $"Skipped: the PC hadn't said what it is ({StepConditions.Text(when)})." : $"Not for this PC: {StepConditions.Text(when)}.",
                    };
                    current++;
                    continue;
                }
            }

            var (sent, problem) = SendStep(deviceId, step);
            steps[current] = sent is { } id
                ? step with { Status = "running", CommandId = id, Message = null, At = Time.GetUtcNow() }
                : step with { Status = step.ContinueOnError ? "skipped" : "failed", Message = problem, At = Time.GetUtcNow() };
            if (sent is null && !step.ContinueOnError)
            {
                SaveSetupRun(deviceId, steps, current, "failed");
                Audit("image setup", "imaging.setup_failed", run.Hostname, $"{step.Title}: {problem}");
                return;
            }
            if (sent is not null) break;
            current++;
        }
        var finished = current >= steps.Count;
        SaveSetupRun(deviceId, steps, current, finished ? "done" : "running");
        if (finished && run.Status == "running") Audit("image setup", "imaging.setup_done", run.Hostname, run.ImageName);
    }

    private (Guid? CommandId, string? Problem) SendStep(Guid deviceId, DeployStepState step)
    {
        const string actor = "image setup";
        switch (step.Kind)
        {
            case DeployKinds.Package when Guid.TryParse(step.Ref, out var id) && GetPackage(id) is { } package:
                return (QueuePackageFor(package, deviceId, actor), null);
            case DeployKinds.App when PackageIds.IsValid(step.Ref):
                var apps = JsonSerializer.Serialize(new AppsPayload([new CatalogApp(step.Ref!, AppName(step.Ref!))], null), ProtocolJson.Default.AppsPayload);
                return (CreateCommand(deviceId, CommandKinds.InstallApps, apps, actor), null);
            case DeployKinds.BitLocker:
                return ScriptsAllowed(deviceId) == false ? (null, "Scripts are turned off on this PC.") : (RunScript(deviceId, "Turn on BitLocker", BitLockerScript, 600, actor), null);
            case DeployKinds.Script when long.TryParse(step.Ref, out var sid) && ListScripts().FirstOrDefault(x => x.Id == sid) is { } script:
                return ScriptsAllowed(deviceId) == false ? (null, "Scripts are turned off on this PC.") : (RunScript(deviceId, script.Name, script.Body, script.TimeoutSeconds, actor), null);
            case DeployKinds.Library when ScriptLibrary.Find(step.Ref ?? "") is { } ready:
                return ScriptsAllowed(deviceId) == false ? (null, "Scripts are turned off on this PC.") : (RunScript(deviceId, ready.Title, ready.Body, ready.TimeoutSeconds, actor), null);
            case DeployKinds.Capability when ImageRules.IsCapabilityName(step.Ref):
                return ScriptsAllowed(deviceId) == false ? (null, "Scripts are turned off on this PC.") : (RunScript(deviceId, step.Title, CapabilityScript(step.Ref!), 3600, actor), null);
            case DeployKinds.SignIn:
                if (ScriptsAllowed(deviceId) == false) return (null, "Scripts are turned off on this PC.");
                var device = GetDevice(deviceId);
                var image = device is null ? null : GetSetupRun(deviceId) is { } r ? GetImage(r.ImageId) : null;
                var commands = (image?.Settings.FirstSignIn ?? [])
                    .Where(c => StepConditions.Met(c.When, device?.Inventory, device?.Device.Hostname ?? "") == true).ToList();
                return commands.Count == 0 ? (null, "None of the first sign-in commands are for this PC.")
                    : (RunScript(deviceId, step.Title, FirstSignInScript(commands), 120, actor), null);
            case DeployKinds.Restart:
                var restart = JsonSerializer.Serialize(new RestartPayload(5, "Finishing setting up this PC"), ProtocolJson.Default.RestartPayload);
                return (CreateCommand(deviceId, CommandKinds.RequestRestart, restart, actor), null);
            default:
                return (null, "What this step uses has been deleted.");
        }
    }

    /// <summary>
    /// Puts the first sign-in commands on the PC and registers them with Active Setup, which Windows runs once for each
    /// person, as them, as they first sign in. Each command runs on its own: one that fails or doesn't parse doesn't stop
    /// the rest. What happened goes to %LOCALAPPDATA%\DeviceHaven\first-sign-in.log. No param block (it runs as a plain script).
    /// </summary>
    internal static string FirstSignInScript(IReadOnlyList<SignInCommand> commands)
    {
        static string B64(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
        var perUser = new System.Text.StringBuilder();
        perUser.AppendLine("$log = Join-Path $env:LOCALAPPDATA 'DeviceHaven\\first-sign-in.log'");
        perUser.AppendLine("New-Item -ItemType Directory -Force -Path (Split-Path $log) | Out-Null");
        perUser.AppendLine("function Run-Command($name, $b64) {");
        perUser.AppendLine(""" try { $code = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64)); & ([scriptblock]::Create($code)) *>> $log; "$(Get-Date -Format s) done: $name" >> $log }""");
        perUser.AppendLine(""" catch { "$(Get-Date -Format s) failed: $name - $_" >> $log }""");
        perUser.AppendLine("}");
        foreach (var c in commands) perUser.AppendLine($"Run-Command {Quote(c.Name)} '{B64(c.Command)}'");
        var version = DateTime.UtcNow.ToString("yyyy,MMdd,HHmm,ss", System.Globalization.CultureInfo.InvariantCulture);
        return $$"""
            $ErrorActionPreference = 'Stop'
            $dir = Join-Path $env:ProgramData 'DeviceHaven\FirstSignIn'
            New-Item -ItemType Directory -Force -Path $dir | Out-Null
            $file = Join-Path $dir 'first-sign-in.ps1'
            [IO.File]::WriteAllText($file, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{B64(perUser.ToString())}}')), (New-Object Text.UTF8Encoding $true))
            $key = 'HKLM:\SOFTWARE\Microsoft\Active Setup\Installed Components\DeviceHaven-FirstSignIn'
            New-Item -Path $key -Force | Out-Null
            Set-ItemProperty -Path $key -Name '(default)' -Value 'DeviceHaven first sign-in'
            Set-ItemProperty -Path $key -Name 'StubPath' -Value ('powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $file + '"')
            Set-ItemProperty -Path $key -Name 'Version' -Value '{{version}}'
            Set-ItemProperty -Path $key -Name 'IsInstalled' -Value 1 -Type DWord
            Write-Output "First sign-in: {{commands.Count}} command(s) run once for each person who signs in."
            """;
    }

    /// <summary>An app's name: from your catalog, the suggested apps, or its winget ID.</summary>
    public string AppName(string id) =>
        GetCatalogApp(id)?.Name ?? CatalogSuggestions.Apps.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Name ?? id;

    /// <summary>
    /// BitLocker on the Windows drive with the TPM and a recovery password; the agent sends the recovery
    /// password to the server as soon as it exists. Encrypts used space only, so it's quick on a new PC.
    /// </summary>
    internal const string BitLockerScript = """
        $ErrorActionPreference = 'Stop'
        if (-not (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue)) { throw 'BitLocker needs Windows Pro, Enterprise or Education.' }
        $drive = $env:SystemDrive
        $volume = Get-BitLockerVolume -MountPoint $drive
        if ($volume.VolumeStatus -ne 'FullyDecrypted') { "BitLocker is already $($volume.VolumeStatus) on $drive"; return }
        $tpm = Get-Tpm
        if (-not $tpm.TpmPresent -or -not $tpm.TpmReady) { throw "This PC's TPM isn't ready, so BitLocker can't use it." }
        if (-not ($volume.KeyProtector | Where-Object KeyProtectorType -eq 'RecoveryPassword')) { Add-BitLockerKeyProtector -MountPoint $drive -RecoveryPasswordProtector | Out-Null }
        Enable-BitLocker -MountPoint $drive -TpmProtector -UsedSpaceOnly -SkipHardwareTest | Out-Null
        "BitLocker is turning on for $drive; DeviceHaven keeps the recovery key."
        """;

    private Guid RunScript(Guid deviceId, string name, string body, int timeout, string actor) =>
        CreateCommand(deviceId, CommandKinds.RunScript,
            JsonSerializer.Serialize(new ScriptPayload(name.Length > 100 ? name[..100] : name, body, timeout), ProtocolJson.Default.ScriptPayload), actor);

    /// <summary>Adds a Windows capability (Features on Demand) from Windows Update; a wildcard adds every match.</summary>
    internal static string CapabilityScript(string name) => $$"""
        $ErrorActionPreference = 'Stop'
        $found = @(Get-WindowsCapability -Online -Name '{{name}}')
        if ($found.Count -eq 0) { throw "Windows has no capability called {{name}}." }
        foreach ($c in $found) {
          if ($c.State -eq 'Installed') { "$($c.Name) is already there"; continue }
          Add-WindowsCapability -Online -Name $c.Name | Out-Null
          "Added $($c.Name)"
        }
        """;

    /// <summary>Tries the step that failed again, and carries on from there.</summary>
    public bool RetrySetupStep(Guid deviceId)
    {
        if (GetSetupRun(deviceId) is not { Status: "failed" } run || run.Current >= run.Steps.Count) return false;
        var steps = run.Steps.ToList();
        steps[run.Current] = steps[run.Current] with { Status = "waiting", CommandId = null, Message = null };
        SaveSetupRun(deviceId, steps, run.Current, "running");
        AdvanceSetupRun(deviceId);
        return true;
    }

    /// <summary>Skips the step that failed (or is stuck), and carries on with the next.</summary>
    public bool SkipSetupStep(Guid deviceId)
    {
        if (GetSetupRun(deviceId) is not { Status: "failed" or "running" } run || run.Current >= run.Steps.Count) return false;
        var steps = run.Steps.ToList();
        steps[run.Current] = steps[run.Current] with { Status = "skipped", At = Time.GetUtcNow() };
        SaveSetupRun(deviceId, steps, run.Current + 1, "running");
        AdvanceSetupRun(deviceId);
        return true;
    }

    public bool StopSetupRun(Guid deviceId)
    {
        if (Execute("UPDATE setup_runs SET status = 'stopped', updated_at = $now WHERE device_id = $d AND status IN ('running', 'failed')",
            ("$d", deviceId.ToString()), ("$now", Now)) != 1) return false;
        if (GetSetupRun(deviceId) is { } run) InstallStepsChanged(deviceId, run.Steps, run.Current, run.Status);
        return true;
    }

    public void ForgetFinishedSetupRuns(TimeSpan olderThan) =>
        Execute("DELETE FROM setup_runs WHERE status IN ('done', 'stopped') AND updated_at < $before",
            ("$before", Time.GetUtcNow().Subtract(olderThan).ToString("O", CultureInfo.InvariantCulture)));

    // ---------- Capturing a reference PC ----------

    public void SaveCapture(CaptureJob c) => Execute("""
        INSERT OR REPLACE INTO captures (id, device_id, hostname, serial, mac, base_source_id, status, message, received, source_id, created_at, updated_at)
        VALUES ($id, $d, $h, $s, $m, $b, $st, $msg, $r, $src, $at, $now)
        """, ("$id", c.Id.ToString()), ("$d", c.DeviceId.ToString()), ("$h", c.Hostname), ("$s", (object?)CleanSerial(c.Serial) ?? DBNull.Value),
        ("$m", (object?)CleanMac(c.Mac) ?? DBNull.Value), ("$b", c.BaseSourceId.ToString()), ("$st", c.Status), ("$msg", (object?)Clip(c.Message, 500) ?? DBNull.Value),
        ("$r", c.Received), ("$src", (object?)c.SourceId?.ToString() ?? DBNull.Value), ("$at", c.CreatedAt.ToString("O", CultureInfo.InvariantCulture)), ("$now", Now));

    public IReadOnlyList<CaptureJob> ListCaptures()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, device_id, hostname, serial, mac, base_source_id, status, message, received, source_id, created_at, updated_at FROM captures ORDER BY created_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<CaptureJob>();
        while (r.Read())
            list.Add(new CaptureJob(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), Guid.Parse(r.GetString(5)), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetInt64(8),
                r.IsDBNull(9) ? null : Guid.Parse(r.GetString(9)), ParseDate(r, 10)!.Value, ParseDate(r, 11)!.Value));
        return list;
    }

    public bool DeleteCapture(Guid id) => Execute("DELETE FROM captures WHERE id = $id", ("$id", id.ToString())) == 1;

    /// <summary>A capture waiting for this PC to start from the network.</summary>
    public CaptureJob? FindWaitingCapture(string? serial, IEnumerable<string> macs)
    {
        var s = CleanSerial(serial);
        var m = macs.Select(CleanMac).OfType<string>().ToHashSet();
        return ListCaptures().FirstOrDefault(c => c.Status is "preparing" or "capturing" && ((s is not null && c.Serial == s) || (c.Mac is not null && m.Contains(c.Mac))));
    }

    // ---------- Pre-staged PCs ----------

    public static string? CleanSerial(string? serial) =>
        new string((serial ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray()) is { Length: > 0 } s ? s : null;

    public static string? CleanMac(string? mac) =>
        new string((mac ?? "").Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant).ToArray()) is { Length: 12 } m ? m : null;

    public void SavePrestaged(PrestagedPc pc) => Execute("""
        INSERT OR REPLACE INTO prestaged_pcs (id, serial, mac, name, group_id, image_id, note, created_at, used_by, used_at, replaces)
        VALUES ($id, $s, $m, $n, $g, $i, $note, $at, $by, $used, $rep)
        """, ("$rep", (object?)pc.Replaces?.ToString() ?? DBNull.Value), ("$id", pc.Id.ToString()), ("$s", (object?)CleanSerial(pc.Serial) ?? DBNull.Value), ("$m", (object?)CleanMac(pc.Mac) ?? DBNull.Value),
        ("$n", (object?)pc.Name ?? DBNull.Value), ("$g", (object?)pc.GroupId ?? DBNull.Value), ("$i", (object?)pc.ImageId?.ToString() ?? DBNull.Value),
        ("$note", (object?)Clip(pc.Note, 200) ?? DBNull.Value), ("$at", pc.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
        ("$by", (object?)pc.UsedBy?.ToString() ?? DBNull.Value), ("$used", (object?)pc.UsedAt?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value));

    public IReadOnlyList<PrestagedPc> ListPrestaged()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, serial, mac, name, group_id, image_id, note, created_at, used_by, used_at, replaces FROM prestaged_pcs ORDER BY created_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<PrestagedPc>();
        while (r.Read())
            list.Add(new PrestagedPc(Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : Guid.Parse(r.GetString(5)),
                r.IsDBNull(6) ? null : r.GetString(6), ParseDate(r, 7)!.Value, r.IsDBNull(8) ? null : Guid.Parse(r.GetString(8)), ParseDate(r, 9),
                r.IsDBNull(10) ? null : Guid.Parse(r.GetString(10))));
        return list;
    }

    public bool DeletePrestaged(Guid id) => Execute("DELETE FROM prestaged_pcs WHERE id = $id", ("$id", id.ToString())) == 1;

    /// <summary>The pre-staged entry for a PC with this serial or one of these network addresses (serial first).</summary>
    public PrestagedPc? FindPrestaged(string? serial, IEnumerable<string> macs)
    {
        var all = ListPrestaged();
        var s = CleanSerial(serial);
        var m = macs.Select(CleanMac).OfType<string>().ToHashSet();
        // A reinstall pushed from the console wins over an older pre-staged entry for the same PC.
        var ordered = all.OrderByDescending(p => p.Replaces is not null).ToList();
        return ordered.FirstOrDefault(p => s is not null && p.Serial == s) ?? ordered.FirstOrDefault(p => p.Mac is not null && m.Contains(p.Mac));
    }

    /// <summary>
    /// A PC's inventory: if it was pre-staged (and installed from an image, so it's new), it moves to that
    /// group. Done once per PC; installing the same PC again does it again.
    /// </summary>
    public void ApplyPrestaged(Guid deviceId, InventorySnapshot inventory, IEnumerable<string> macs)
    {
        if (FindPrestaged(inventory.SerialNumber, macs) is not { } pc || pc.UsedBy == deviceId || pc.Replaces == deviceId) return;
        if (GetSetupRun(deviceId) is null && !EnrolledFromImage(deviceId)) return;
        if (pc.GroupId is { } group && ListGroups().Any(g => g.Id == group)) SetDeviceGroup(deviceId, group);
        Audit("image setup", "imaging.prestaged_matched", inventory.Hostname, pc.Serial ?? pc.Mac);
        // A reinstall, or a new PC taking over from an old one: the new entry takes the old one's place. A one-off
        // entry made by a reinstall goes; one you added (a replacement PC) stays, showing what it was installed as.
        if (pc.Replaces is { } old && old != deviceId)
        {
            if (GetDevice(old)?.Device is { Revoked: false } before)
            {
                // A new name chosen for the reinstall replaces the old display name; otherwise it carries over.
                if (before.DisplayName is { } shown && (pc.Name is null || string.Equals(pc.Name, before.Hostname, StringComparison.OrdinalIgnoreCase)))
                    SetDisplayName(deviceId, shown);
                RevokeDevice(old);
                Audit("image setup", "device.reinstalled", inventory.Hostname, $"replaces {before.DisplayName ?? before.Hostname}, enrolled {before.EnrolledAt:yyyy-MM-dd}");
            }
            if (IsOneOffReinstall(pc)) { DeletePrestaged(pc.Id); return; }
        }
        SavePrestaged(pc with { UsedBy = deviceId, UsedAt = Time.GetUtcNow() });
    }

    /// <summary>The entry a reinstall makes for itself (from a PC's page, or approving a PC DeviceHaven knows), not one you added.</summary>
    public static bool IsOneOffReinstall(PrestagedPc pc) => pc.Replaces is not null && pc.Note?.StartsWith("Reinstall of ", StringComparison.Ordinal) == true;

    /// <summary>Whether this PC enrolled with a code made for an image (and so was just installed).</summary>
    public bool EnrolledFromImage(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM devices WHERE id = $d AND image_id IS NOT NULL";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is not null;
    }
}
