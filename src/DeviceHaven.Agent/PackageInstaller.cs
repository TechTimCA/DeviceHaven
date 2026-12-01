using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>A program in Windows' Programs list (the Uninstall registry keys).</summary>
public sealed record InstalledProgram(string Name, string? Version, string KeyName, bool IsMsi, string? UninstallString, string? QuietUninstallString)
{
    /// <summary>The MSI product code, when the registry key is one.</summary>
    public string? ProductCode => IsMsi && Guid.TryParse(KeyName, out _) ? KeyName : null;
}

/// <summary>Finds programs by name in Windows' Programs list.</summary>
public interface IInstalledPrograms
{
    InstalledProgram? Find(string name);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsInstalledPrograms : IInstalledPrograms
{
    public InstalledProgram? Find(string name)
    {
        var all = new List<InstalledProgram>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;
            foreach (var keyName in uninstall.GetSubKeyNames())
            {
                using var key = uninstall.OpenSubKey(keyName);
                if (key?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display)) continue;
                all.Add(new InstalledProgram(display.Trim(), key.GetValue("DisplayVersion") as string, keyName,
                    key.GetValue("WindowsInstaller") is int wi && wi == 1,
                    key.GetValue("UninstallString") as string, key.GetValue("QuietUninstallString") as string));
            }
        }
        return all.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Runs an installer and waits for it, killing it if it runs past its time limit. Returns the exit code.</summary>
public delegate Task<int> RunProcess(ProcessStartInfo start, TimeSpan limit, CancellationToken ct);

/// <summary>
/// Installs and removes your own MSI/EXE packages. The file comes only from your server,
/// over the pinned connection, and must match the exact size and SHA-256 the server sent
/// with the job. Refused on PCs installed with ALLOWSCRIPTS=0, because an uploaded
/// installer can run anything.
/// </summary>
public sealed class PackageInstaller(AgentStore store, IInstalledPrograms programs, Func<ServerClient> client, ILogger log, RunProcess? run = null)
{
    public const long MaxBytes = 8L * 1024 * 1024 * 1024;
    private readonly RunProcess _run = run ?? RunAsync;

    public sealed record Outcome(bool Success, string Message, bool RestartNeeded = false);

    public async Task<Outcome> InstallAsync(PackagePayload p, CancellationToken ct)
    {
        if (Check(p) is { } problem) return problem;
        if (p.DetectName is { } detect && programs.Find(detect) is { } existing && SameOrNewer(existing.Version, p.Version))
            return new Outcome(true, $"Already installed ({existing.Name} {existing.Version})");

        var file = await DownloadAsync(p, ct).ConfigureAwait(false);
        if (file.Problem is not null) return new Outcome(false, file.Problem);
        try
        {
            var start = p.Kind == "msi"
                ? Msiexec($"/i {Quote(file.Path!)} {p.InstallArgs ?? "/qn /norestart"} /l*v {Quote(file.Path + ".log")}")
                : new ProcessStartInfo(file.Path!, p.InstallArgs ?? "") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(file.Path)! };
            var outcome = await RunAndExplainAsync(start, p, install: true, ct).ConfigureAwait(false);
            if (outcome.Success && p.DetectName is { } name && programs.Find(name) is null)
                outcome = outcome with { Message = outcome.Message + $" (but \"{name}\" isn't in the Programs list yet)" };
            return outcome;
        }
        finally
        {
            Tidy(p);
        }
    }

    public async Task<Outcome> UninstallAsync(PackagePayload p, CancellationToken ct)
    {
        if (Check(p) is { } problem) return problem;
        var installed = programs.Find(p.DetectName ?? p.Name);
        ProcessStartInfo start;
        if (installed?.ProductCode is { } code)
        {
            start = Msiexec($"/x {code} {p.UninstallArgs ?? "/qn /norestart"}");
        }
        else if (installed is not null && (installed.QuietUninstallString ?? installed.UninstallString) is { } command)
        {
            var (exe, args) = SplitCommand(command);
            if (installed.QuietUninstallString is null && p.UninstallArgs is { } extra) args = $"{args} {extra}".Trim();
            start = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true };
        }
        else if (installed is null && p.Kind == "msi")
        {
            // Not found by name: let Windows Installer work it out from the package itself.
            var file = await DownloadAsync(p, ct).ConfigureAwait(false);
            if (file.Problem is not null) return new Outcome(false, file.Problem);
            try { return await RunAndExplainAsync(Msiexec($"/x {Quote(file.Path!)} {p.UninstallArgs ?? "/qn /norestart"}"), p, install: false, ct).ConfigureAwait(false); }
            finally { Tidy(p); }
        }
        else
        {
            return new Outcome(true, installed is null ? "Not installed" : $"{installed.Name} has no uninstaller registered");
        }
        return await RunAndExplainAsync(start, p, install: false, ct).ConfigureAwait(false);
    }

    private Outcome? Check(PackagePayload p)
    {
        if (!store.LoadConfig().ScriptsAllowed)
            return new Outcome(false, "Your own packages are switched off on this PC (installed with ALLOWSCRIPTS=0).");
        var ext = Path.GetExtension(p.FileName).ToLowerInvariant();
        if (p.Kind is not ("msi" or "exe") || ext != "." + p.Kind || Path.GetFileName(p.FileName) != p.FileName
            || p.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Sha256.Length != 64 || p.SizeBytes is <= 0 or > MaxBytes)
            return new Outcome(false, "The package details from the server aren't valid.");
        return null;
    }

    private string FolderFor(PackagePayload p) => Path.Combine(store.DataDirectory, "packages", p.PackageId.ToString("N"));

    private async Task<(string? Path, string? Problem)> DownloadAsync(PackagePayload p, CancellationToken ct)
    {
        var folder = FolderFor(p);
        Tidy(p);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, p.FileName);
        try
        {
            using var server = client();
            log.LogInformation("Downloading package {Name} {Version} ({Size:N0} bytes)", p.Name, p.Version, p.SizeBytes);
            var size = await server.DownloadAsync($"api/agent/packages/{p.PackageId}/file", store.LoadToken()!, path, p.SizeBytes, ct).ConfigureAwait(false);
            string hash;
            await using (var stream = File.OpenRead(path)) hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            if (size != p.SizeBytes || !string.Equals(hash, p.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Tidy(p);
                log.LogError("Package {Name} didn't match what the server described (size {Size}, SHA-256 {Hash})", p.Name, size, hash);
                return (null, "The downloaded file didn't match the package's fingerprint, so it wasn't run.");
            }
            return (path, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or ServerRejectedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Tidy(p);
            log.LogWarning(ex, "Download of package {Name} failed", p.Name);
            return (null, $"Download failed: {ex.Message}");
        }
    }

    private async Task<Outcome> RunAndExplainAsync(ProcessStartInfo start, PackagePayload p, bool install, CancellationToken ct)
    {
        var limit = TimeSpan.FromMinutes(Math.Clamp(p.TimeoutMinutes, 5, 240));
        log.LogInformation("{Action} {Name} {Version}: {File} {Args}", install ? "Installing" : "Removing", p.Name, p.Version, start.FileName, start.Arguments);
        int code;
        try { code = await _run(start, limit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return new Outcome(false, $"Stopped after {limit.TotalMinutes:N0} minutes: the installer didn't finish. It may be waiting for someone to click, so check its silent switches."); }
        catch (System.ComponentModel.Win32Exception ex) { return new Outcome(false, $"Couldn't start the installer: {ex.Message}"); }

        var verb = install ? "Installed" : "Removed";
        return code switch
        {
            0 => new Outcome(true, verb),
            3010 or 1641 => new Outcome(true, $"{verb}; restart needed", RestartNeeded: true),
            1605 when !install => new Outcome(true, "Not installed"),
            1618 => new Outcome(false, "Another installation is already running on this PC. Try again later."),
            1602 or 1223 => new Outcome(false, "The installer was cancelled."),
            1603 => new Outcome(false, "The installer failed (exit code 1603, a general Windows Installer error)."),
            _ => new Outcome(false, $"The installer ended with exit code {code.ToString(CultureInfo.InvariantCulture)}."),
        };
    }

    private void Tidy(PackagePayload p)
    {
        try { if (Directory.Exists(FolderFor(p))) Directory.Delete(FolderFor(p), recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "Couldn't tidy package folder"); }
    }

    private static ProcessStartInfo Msiexec(string arguments) =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true };

    private static string Quote(string path) => $"\"{path}\"";

    /// <summary>True when the installed version is the package's version or newer.</summary>
    public static bool SameOrNewer(string? installed, string wanted)
    {
        if (installed is null) return false;
        if (Version.TryParse(installed, out var a) && Version.TryParse(wanted, out var b)) return a >= b;
        return string.Equals(installed.Trim(), wanted.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Splits an uninstall command line into the program and its arguments.</summary>
    public static (string File, string Args) SplitCommand(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end > 0) return (command[1..end], command[(end + 1)..].Trim());
        }
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return (command[..(exe + 4)], command[(exe + 4)..].Trim());
        var space = command.IndexOf(' ');
        return space > 0 ? (command[..space], command[(space + 1)..].Trim()) : (command, "");
    }

    private static async Task<int> RunAsync(ProcessStartInfo start, TimeSpan limit, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new System.ComponentModel.Win32Exception("The installer didn't start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException();
        }
    }
}
