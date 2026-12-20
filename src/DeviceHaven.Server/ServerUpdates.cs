using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server;

/// <summary>A DeviceHaven release on GitHub.</summary>
public sealed record ServerRelease(string Version, string Name, string Notes, DateTimeOffset PublishedAt, string Url, IReadOnlyList<ReleaseAsset> Assets);

public sealed record ReleaseAsset(string Name, string Url, long Size);

/// <summary>How this server was installed, and so how it updates.</summary>
/// <param name="Method">deb (the Linux package), msi (the Windows installer) or other.</param>
/// <param name="OneClick">Whether the console can update it.</param>
/// <param name="Reason">Why it can't, in words, when it can't.</param>
/// <param name="Steps">How to update it by hand: (what, command) pairs.</param>
public sealed record UpdateInstall(string Method, bool OneClick, string? Reason, IReadOnlyList<UpdateStep> Steps);

public sealed record UpdateStep(string Label, string? Command);

/// <summary>An update asked for in the console, from the backup to the outcome.</summary>
/// <param name="Step">backup, requested, downloading, checking, installing, restarting, rolling-back, done, rolled-back or failed.</param>
/// <param name="Ok">Null while it runs; then whether it worked.</param>
public sealed record ServerUpdateRun(string Version, string From, string Actor, DateTimeOffset StartedAt, string Step, string Message,
    bool? Ok = null, DateTimeOffset? FinishedAt = null, string? Backup = null, bool Reported = false);

public sealed record ServerUpdateStatus(string Current, string? Latest, bool UpdateAvailable, int ReleasesBehind, ServerRelease? Release,
    DateTimeOffset? CheckedAt, string? CheckError, UpdateInstall Install, ServerUpdateRun? Run, bool BackupPasswordSaved, string ReleasesUrl);

/// <summary>What the root helper (devicehaven-update) writes as it works.</summary>
public sealed record HelperStatus(string? Version, string? From, string? Step, string? Message, bool? Ok, DateTimeOffset? At);

internal sealed record UpdateCache(DateTimeOffset? CheckedAt, string? Error, IReadOnlyList<ServerRelease> Releases);

public sealed class ServerUpdateException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// Knows when a newer DeviceHaven is out (from the project's GitHub releases, checked every 6 hours) and updates
/// this server when an admin asks. The server runs as its own unprivileged account, so it can't install anything
/// itself: on Linux it makes a backup, then writes the version it wants to its data folder, where the .deb's root
/// helper (devicehaven-update, started by a systemd .path unit) picks it up. The helper trusts nothing but that
/// version number: it downloads the release itself, checks it against SHA256SUMS, installs it only if it's newer,
/// and puts the old version back if the server doesn't come back healthy. Its progress is read back from
/// /var/lib/devicehaven-update/status.json, and the outcome is recorded when the server starts again.
/// </summary>
public sealed class ServerUpdates(string dataDirectory, Store store, BackupService backups, IDataProtectionProvider protection,
    IHttpClientFactory http, TimeProvider time, ILogger<ServerUpdates> log)
{
    public const string HttpClientName = "server-updates";
    public const string Repository = "TechTimCA/DeviceHaven";
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromHours(1);
    /// <summary>How long the helper has to pick a request up before the console says it didn't.</summary>
    public static readonly TimeSpan HelperPickUp = TimeSpan.FromMinutes(3);
    /// <summary>The longest an update may take (a slow download included) before it counts as stuck.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(40);
    private const string CacheKey = "server.updates.cache";
    private const string RunKey = "server.updates.run";
    private const string ProxmoxCommand = "bash -c \"$(curl -fsSL https://raw.githubusercontent.com/TechTimCA/DeviceHaven/main/installer/Linux/proxmox-devicehaven.sh)\"";

    private readonly Lock _lock = new();
    private UpdateCache? _cache;
    private Task? _checking;

    /// <summary>Tests point the release check at a fake GitHub.</summary>
    public HttpMessageHandler? HandlerOverride { get; set; }

    /// <summary>This server's version (tests set it).</summary>
    public string CurrentVersion { get; set; } = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Tests say how the server was installed.</summary>
    public UpdateInstall? InstallOverride { get; set; }

    /// <summary>Where the root helper writes its progress.</summary>
    public string HelperStatusPath { get; set; } = "/var/lib/devicehaven-update/status.json";

    /// <summary>Where the server asks the helper for an update. Its folder is the server's own.</summary>
    public string RequestPath => Path.Combine(dataDirectory, "update", "request");

    public static string ReleasesUrl => $"https://github.com/{Repository}/releases";

    // ---------- Versions ----------

    /// <summary>"v0.13.150" or "0.13.150" as a version with three parts; null for anything else.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        return Version.TryParse(t, out var v) && v.Build >= 0 && v.Revision < 0 && v.Major < 10000 ? v : null;
    }

    public static bool IsNewer(string? candidate, string? current) =>
        ParseVersion(candidate) is { } a && (ParseVersion(current) is not { } b || a > b);

    // ---------- How it was installed ----------

    public UpdateInstall Install => InstallOverride ?? Detect(Environment.ProcessPath);

    public static UpdateInstall Detect(string? processPath)
    {
        if (OperatingSystem.IsLinux())
        {
            var deb = File.Exists("/var/lib/dpkg/info/devicehaven-server.list");
            var helper = File.Exists("/usr/lib/devicehaven/devicehaven-update")
                && (File.Exists("/lib/systemd/system/devicehaven-update.path") || File.Exists("/usr/lib/systemd/system/devicehaven-update.path"));
            var fromPackage = processPath?.StartsWith("/opt/devicehaven/server/", StringComparison.Ordinal) == true;
            if (deb && fromPackage && helper) return new("deb", true, null, DebSteps());
            if (deb && fromPackage)
                return new("deb", false, "This server was installed before updates from the console were added. Update it once the usual way below; after that, the Update button works.", DebSteps());
        }
        if (OperatingSystem.IsWindows() && processPath is not null
            && processPath.Contains(@"\DeviceHaven\Server\", StringComparison.OrdinalIgnoreCase)
            && processPath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase))
            return MsiInstall();
        return OtherInstall();
    }

    public static UpdateInstall MsiInstall() => new("msi", false,
        "On Windows, update by running the new server installer on this server. It keeps your data, certificate and settings, and PCs keep trusting the server.",
        [new("Download DeviceHaven-Server.msi from the release below, then run it, or from an administrator prompt:", "msiexec /i DeviceHaven-Server.msi /qn")]);

    public static UpdateInstall OtherInstall() => new("other", false,
        "This copy of the server wasn't installed from the Linux package or the Windows installer (for example a development copy or a container), so it can't update itself. Update it the way you installed it.",
        [new("Get the new version from the release below and install it the same way as before.", null)]);

    private static List<UpdateStep> DebSteps() =>
    [
        new("In a Proxmox container made by the install script: run it again on the Proxmox host. It finds the container and upgrades it.", ProxmoxCommand),
        new("Anywhere else: download the .deb from the release below and install it.", "sudo apt install ./devicehaven-server_<version>_amd64.deb"),
    ];

    // ---------- Checking for releases ----------

    private UpdateCache Cache
    {
        get
        {
            lock (_lock)
            {
                if (_cache is null)
                {
                    try { _cache = store.GetSettingJson(CacheKey) is { } json ? JsonSerializer.Deserialize(json, ServerUpdateJson.Default.UpdateCache) : null; }
                    catch (JsonException) { _cache = null; }
                    _cache ??= new UpdateCache(null, null, []);
                }
                return _cache;
            }
        }
        set
        {
            lock (_lock) _cache = value;
            store.SetSettingJson(CacheKey, JsonSerializer.Serialize(value, ServerUpdateJson.Default.UpdateCache));
        }
    }

    /// <summary>Whether it's time to look for a new release (every 6 hours; an hour after a failed look).</summary>
    public bool CheckDue
    {
        get
        {
            var cache = Cache;
            if (cache.CheckedAt is not { } at) return true;
            var age = time.GetUtcNow() - at;
            return age >= CheckEvery || (cache.Error is not null && age >= RetryAfterError);
        }
    }

    public Task RefreshIfDueAsync(CancellationToken ct) => CheckDue ? CheckAsync(ct) : Task.CompletedTask;

    /// <summary>Looks at the releases page now. Two checks at once share one request.</summary>
    public Task CheckAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_checking is { IsCompleted: false } running) return running;
            return _checking = FetchAsync(ct);
        }
    }

    private async Task FetchAsync(CancellationToken ct)
    {
        try
        {
            using var client = HandlerOverride is { } h ? new HttpClient(h, disposeHandler: false) : http.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases?per_page=30");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("DeviceHaven/" + CurrentVersion);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            var releases = ParseReleases(doc.RootElement);
            Cache = new UpdateCache(time.GetUtcNow(), null, releases);
            if (releases.FirstOrDefault() is { } latest && IsNewer(latest.Version, CurrentVersion))
                log.LogInformation("DeviceHaven {Latest} is out (this server runs {Current})", latest.Version, CurrentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Couldn't check for a new DeviceHaven: {Error}", ex.Message);
            var old = Cache;
            Cache = old with { CheckedAt = time.GetUtcNow(), Error = ex is TaskCanceledException ? "GitHub didn't answer in time." : ex.Message };
        }
    }

    /// <summary>Releases newest first, drafts left out. Every DeviceHaven release is a preview, so those count.</summary>
    public static List<ServerRelease> ParseReleases(JsonElement root)
    {
        var list = new List<ServerRelease>();
        if (root.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in root.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var tag = Str(r, "tag_name");
            if (ParseVersion(tag) is not { } version) continue;
            var assets = new List<ReleaseAsset>();
            if (r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var asset in a.EnumerateArray())
                    if (Str(asset, "name") is { } name && Str(asset, "browser_download_url") is { } url && url.StartsWith("https://", StringComparison.Ordinal))
                        assets.Add(new ReleaseAsset(name, url, asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0));
            var notes = Str(r, "body") ?? "";
            if (notes.Length > 20_000) notes = notes[..20_000] + "…";
            var published = r.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.MinValue;
            var page = Str(r, "html_url") is { } u && u.StartsWith("https://github.com/", StringComparison.Ordinal) ? u : $"{ReleasesUrl}/tag/{tag}";
            list.Add(new ServerRelease(version.ToString(3), Str(r, "name") ?? $"DeviceHaven {version.ToString(3)}", notes, published, page, assets));
        }
        return list.OrderByDescending(x => ParseVersion(x.Version)).ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------- Status ----------

    public ServerUpdateStatus Status()
    {
        var cache = Cache;
        var latest = cache.Releases.FirstOrDefault();
        var behind = cache.Releases.Count(r => IsNewer(r.Version, CurrentVersion));
        return new ServerUpdateStatus(CurrentVersion, latest?.Version, latest is not null && IsNewer(latest.Version, CurrentVersion), behind,
            latest, cache.CheckedAt, cache.Error, Install, Reconcile(), backups.HasSavedPassword, ReleasesUrl);
    }

    // ---------- Updating ----------

    private ServerUpdateRun? LoadRun()
    {
        try { return store.GetSettingJson(RunKey) is { } json ? JsonSerializer.Deserialize(json, ServerUpdateJson.Default.ServerUpdateRun) : null; }
        catch (JsonException) { return null; }
    }

    private void SaveRun(ServerUpdateRun run) => store.SetSettingJson(RunKey, JsonSerializer.Serialize(run, ServerUpdateJson.Default.ServerUpdateRun));

    private HelperStatus? ReadHelper()
    {
        try
        {
            var info = new FileInfo(HelperStatusPath);
            if (!info.Exists || info.Length > 64 * 1024) return null;
            return JsonSerializer.Deserialize(File.ReadAllText(info.FullName), ServerUpdateJson.Default.HelperStatus);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// The update in progress or the last one, brought up to date from the helper's progress. When it has
    /// finished (often while this server was restarting into the new version), the outcome goes in the audit log once.
    /// </summary>
    public ServerUpdateRun? Reconcile()
    {
        lock (_lock)
        {
            if (LoadRun() is not { } run) return null;
            if (run.Ok is null)
            {
                var now = time.GetUtcNow();
                if (ReadHelper() is { Version: { } v, Step: { } step } h && v == run.Version && h.At is { } at && at >= run.StartedAt.AddMinutes(-1))
                {
                    run = run with { Step = step, Message = h.Message ?? run.Message, Ok = h.Ok, FinishedAt = h.Ok is null ? null : at };
                    // "done" means installed and answering; the new server running it is the proof.
                    if (h.Ok == true && v != CurrentVersion && step == "done") run = run with { Ok = null, Step = "restarting", FinishedAt = null };
                }
                else if (run.Step == "requested" && now - run.StartedAt > HelperPickUp && File.Exists(RequestPath))
                {
                    try { File.Delete(RequestPath); } catch (IOException) { }
                    run = run with
                    {
                        Step = "failed", Ok = false, FinishedAt = now,
                        Message = "The update helper didn't pick the request up. On the server, run: sudo systemctl enable --now devicehaven-update.path, then try again.",
                    };
                }
                if (run.Ok is null && CurrentVersion == run.Version)
                    run = run with { Step = "done", Ok = true, FinishedAt = now, Message = $"Updated from {run.From} to {run.Version}." };
                else if (run.Ok is null && now - run.StartedAt > GiveUpAfter)
                    run = run with { Step = "failed", Ok = false, FinishedAt = now, Message = "The update didn't finish. Check the server, and the backup made before it in Backup and restore." };
            }
            if (run.Ok is not null && !run.Reported)
            {
                run = run with { Reported = true };
                store.Audit(run.Actor, run.Ok == true ? "server.updated" : "server.update_failed", run.Version, run.Message);
            }
            SaveRun(run);
            return run;
        }
    }

    /// <summary>
    /// Starts an update to the newest release: a backup first, then the request to the helper. Returns at once;
    /// the console follows it in <see cref="Status"/>.
    /// </summary>
    public ServerUpdateRun Start(string actor, string? backupPassword)
    {
        var install = Install;
        if (!install.OneClick)
            throw new ServerUpdateException(409, "not_supported", install.Reason ?? "This server can't update itself.");
        var cache = Cache;
        if (cache.Releases.FirstOrDefault() is not { } latest || !IsNewer(latest.Version, CurrentVersion))
            throw new ServerUpdateException(409, "up_to_date", "This server already runs the newest version.");
        if (!latest.Assets.Any(a => a.Name == $"devicehaven-server_{latest.Version}_amd64.deb") || !latest.Assets.Any(a => a.Name == "SHA256SUMS"))
            throw new ServerUpdateException(409, "no_package", $"Release {latest.Version} doesn't have the Linux package and its SHA256SUMS. Wait for the next one, or install it by hand.");

        string password;
        if (backupPassword is { Length: > 0 })
        {
            if (!BackupService.IsStrongEnough(backupPassword))
                throw new ServerUpdateException(400, "weak_password", "Backup passwords need at least 12 characters.");
            password = backupPassword;
        }
        else if (backups.GetProtectedPassword() is { } secret)
            password = protection.CreateProtector(BackupScheduler.Purpose).Unprotect(secret);
        else
            throw new ServerUpdateException(400, "password_needed", "Choose a password for the backup made before the update.");

        ServerUpdateRun run;
        lock (_lock)
        {
            if (Reconcile() is { Ok: null } busy)
                throw new ServerUpdateException(409, "running", $"An update to {busy.Version} is already under way.");
            run = new ServerUpdateRun(latest.Version, CurrentVersion, actor, time.GetUtcNow(), "backup", "Making a backup of this server first.");
            SaveRun(run);
        }
        store.Audit(actor, "server.update_started", latest.Version, $"From {CurrentVersion}; a backup is made first");
        _ = Task.Run(() => RunAsync(run, password));
        return run;
    }

    private async Task RunAsync(ServerUpdateRun run, string password)
    {
        try
        {
            var file = await backups.CreateBeforeUpdateAsync(run.Version, password, CancellationToken.None);
            var folder = Path.GetDirectoryName(RequestPath)!;
            Directory.CreateDirectory(folder);
            var tmp = RequestPath + ".tmp";
            await File.WriteAllTextAsync(tmp, run.Version + "\n");
            File.Move(tmp, RequestPath, overwrite: true);
            lock (_lock)
                SaveRun(run with { Step = "requested", Backup = file.Name, Message = $"Backup {file.Name} made. Asked the update helper to install {run.Version}." });
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Server update to {Version} stopped", run.Version);
            lock (_lock)
                SaveRun(run with
                {
                    Step = "failed", Ok = false, FinishedAt = time.GetUtcNow(),
                    Message = $"The backup before the update failed, so nothing was changed: {ex.Message}",
                });
            Reconcile();
        }
    }
}

/// <summary>Checks for a new release every few hours, and records how an update went when the server starts.</summary>
public sealed class ServerUpdateChecker(ServerUpdates updates, IOptions<ServerOptions> options, TimeProvider time, ILogger<ServerUpdateChecker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { updates.Reconcile(); }
        catch (Exception ex) { log.LogWarning(ex, "Couldn't read how the last server update went"); }
        if (!options.Value.UpdateChecks) return;
        try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await updates.RefreshIfDueAsync(stoppingToken);
                updates.Reconcile();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Update check failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(10), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdateCache))]
[JsonSerializable(typeof(ServerUpdateRun))]
[JsonSerializable(typeof(HelperStatus))]
internal sealed partial class ServerUpdateJson : JsonSerializerContext;
