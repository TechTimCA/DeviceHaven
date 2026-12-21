using System.Text.RegularExpressions;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;

namespace DeviceHaven.Server.Endpoints;

public sealed record BackupRequest(string? Password, bool IncludePackages);

public sealed record BackupScheduleRequest(bool Enabled, string? Folder, int Hour, int Keep, bool IncludePackages, string? Password);

public sealed record BackupTestRequest(string? Password);

/// <summary>Backups you download, scheduled backups to a folder, and restoring one.</summary>
public static partial class BackupEndpoints
{
    public const string PasswordHeader = "X-Backup-Password";

    public static void MapBackupAdmin(RouteGroupBuilder admin)
    {
        // Download a backup now. The password encrypts the file; it isn't kept.
        admin.MapPost("/backup", (BackupRequest request, BackupService backups, Store store) =>
        {
            if (!BackupService.IsStrongEnough(request.Password))
                return AgentEndpoints.Error(400, "weak_password", "Backup passwords need at least 12 characters.");
            var name = $"DeviceHaven-{store.Time.GetLocalNow():yyyy-MM-dd-HHmm}{BackupService.Extension}";
            store.Audit(AdminEndpoints.Actor, "backup.downloaded", name, request.IncludePackages ? "with packages" : "without packages");
            return Results.Stream(output => backups.CreateAsync(output, request.Password!, request.IncludePackages, CancellationToken.None),
                "application/octet-stream", name);
        });

        admin.MapGet("/backup/schedule", (BackupService backups) =>
        {
            var schedule = backups.GetSchedule();
            return Results.Ok(new { schedule, hasPassword = backups.HasSavedPassword, folder = backups.FolderFor(schedule), files = SafeList(backups, schedule), lastTest = backups.LastTest });
        });

        admin.MapPut("/backup/schedule", (BackupScheduleRequest request, BackupService backups, IDataProtectionProvider protection, Store store) =>
        {
            if (request.Password is { Length: > 0 } && !BackupService.IsStrongEnough(request.Password))
                return AgentEndpoints.Error(400, "weak_password", "Backup passwords need at least 12 characters.");
            if (request.Enabled && !backups.HasSavedPassword && request.Password is not { Length: > 0 })
                return AgentEndpoints.Error(400, "password_needed", "Choose a password for scheduled backups.");
            var folder = string.IsNullOrWhiteSpace(request.Folder) ? null : request.Folder.Trim();
            if (folder is not null && (!Path.IsPathFullyQualified(folder) || folder.Length > 260 || folder.Any(char.IsControl)))
                return AgentEndpoints.Error(400, "bad_folder", "Give the full path of a folder on the server, like D:\\Backups or /mnt/backups.");
            var protectedPassword = request.Password is { Length: > 0 } p ? protection.CreateProtector(BackupScheduler.Purpose).Protect(p) : null;
            var schedule = new BackupSchedule(request.Enabled, folder, request.Hour, request.Keep, request.IncludePackages);
            backups.SaveSchedule(schedule, protectedPassword);
            store.Audit(AdminEndpoints.Actor, "backup.schedule_changed", null,
                request.Enabled ? $"daily at {schedule.Hour}:00 to {backups.FolderFor(schedule)}, keep {schedule.Keep}" : "off");
            return Results.NoContent();
        });

        // Run the scheduled backup now (uses the saved password).
        admin.MapPost("/backup/run", async (BackupService backups, IDataProtectionProvider protection, Store store, CancellationToken ct) =>
        {
            if (backups.GetProtectedPassword() is not { } secret)
                return AgentEndpoints.Error(409, "password_needed", "Set up scheduled backups (with a password) first.");
            var schedule = backups.GetSchedule();
            try
            {
                var file = await backups.RunScheduledAsync(schedule, protection.CreateProtector(BackupScheduler.Purpose).Unprotect(secret), ct);
                store.Audit(AdminEndpoints.Actor, "backup.created", file.Name, backups.FolderFor(schedule));
                return Results.Ok(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return AgentEndpoints.Error(500, "backup_failed", $"Couldn't write to {backups.FolderFor(schedule)}: {ex.Message}");
            }
        });

        admin.MapGet("/backup/files/{name}", (string name, BackupService backups, Store store) =>
        {
            if (!FileName().IsMatch(name)) return Results.NotFound();
            var path = Path.Combine(backups.FolderFor(backups.GetSchedule()), name);
            if (!File.Exists(path)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "backup.downloaded", name, "saved backup");
            return Results.File(path, "application/octet-stream", name);
        });

        // Test a saved backup: opens it apart from this server, to prove it can be restored. A password is only
        // needed when it isn't the saved one (the backup is from before the password changed).
        admin.MapPost("/backup/files/{name}/test", async (string name, BackupTestRequest? request, BackupService backups, IDataProtectionProvider protection, Store store, CancellationToken ct) =>
        {
            if (!FileName().IsMatch(name)) return Results.NotFound();
            var path = Path.Combine(backups.FolderFor(backups.GetSchedule()), name);
            if (!File.Exists(path)) return Results.NotFound();
            var password = request?.Password is { Length: > 0 } given ? given
                : backups.GetProtectedPassword() is { } secret ? protection.CreateProtector(BackupScheduler.Purpose).Unprotect(secret) : null;
            if (password is null) return AgentEndpoints.Error(409, "password_needed", "Enter the backup's password.");
            await using var file = File.OpenRead(path);
            var test = await backups.TestAsync(file, name, password, ct);
            store.Audit(AdminEndpoints.Actor, test.Ok ? "backup.tested" : "backup.test_failed", name, test.Message);
            return Results.Ok(test);
        });

        // Restore: the backup file is the request body, its password in a header. The server restarts to finish.
        admin.MapPost("/backup/restore", async (HttpContext http, BackupService backups, Store store, IHostEnvironment env, IHostApplicationLifetime lifetime) =>
        {
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = 64L * 1024 * 1024 * 1024;
            var password = http.Request.Headers[PasswordHeader].ToString();
            if (password.Length == 0) return AgentEndpoints.Error(400, "password_needed", "Enter the backup's password.");
            BackupManifest manifest;
            try { manifest = await backups.StageRestoreAsync(http.Request.Body, password, http.RequestAborted); }
            catch (BackupException ex) { return AgentEndpoints.Error(400, "bad_backup", ex.Message); }

            store.Audit(AdminEndpoints.Actor, "backup.restore_started", manifest.Machine,
                $"Backup from {manifest.CreatedAt:u} (version {manifest.ServerVersion}, {manifest.Devices} PCs); the server restarts to finish");
            if (!env.IsEnvironment("Testing")) Restart(lifetime);
            return Results.Ok(manifest);
        });
    }

    /// <summary>
    /// Restarts the server so the restore is applied before anything opens the files. Windows: a
    /// separate cmd stops and starts the service (a service that stops itself isn't restarted).
    /// Linux: systemd starts it again (Restart=always).
    /// </summary>
    private static void Restart(IHostApplicationLifetime lifetime)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cmd,
                "/c ping -n 4 127.0.0.1 >nul & net stop DeviceHavenServer & net start DeviceHavenServer")
            { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            lifetime.StopApplication();
        });
    }

    private static IReadOnlyList<BackupFile> SafeList(BackupService backups, BackupSchedule schedule)
    {
        try { return backups.List(schedule); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // The date and time, and "-before-0.13.150" on the ones made before a server update.
    [GeneratedRegex(@"^DeviceHaven-[0-9-]{10,20}(-before-[0-9]{1,6}(\.[0-9]{1,6}){1,3})?\.dhbackup$")]
    private static partial Regex FileName();
}
