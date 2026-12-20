using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>Processes, services (systemd or OpenRC), the system log (journal) and shell scripts on a Linux computer.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed partial class LinuxRemoteTools(string dataDirectory, ILogger<LinuxRemoteTools> log) : IRemoteTools
{
    /// <summary>Stopping these would take the computer down or cut it off from the console.</summary>
    public static readonly IReadOnlySet<string> ProtectedProcesses = new HashSet<string>(StringComparer.Ordinal)
    {
        "systemd", "init", "kthreadd", "systemd-journal", "systemd-journald", "systemd-logind", "systemd-udevd", "dbus-daemon", "dbus-broker",
        "sshd", "devicehaven-agent", "DeviceHaven.Agent", "openrc", "supervise-daemon",
    };

    /// <summary>Services the console can't stop: the agent itself, remote access, logging and the network.</summary>
    public static readonly IReadOnlySet<string> ProtectedServices = new HashSet<string>(StringComparer.Ordinal)
    {
        "devicehaven-agent", "ssh", "sshd", "systemd-journald", "systemd-logind", "dbus", "dbus-broker", "networking",
        "systemd-networkd", "NetworkManager", "systemd-resolved", "network",
    };

    [GeneratedRegex(@"^[A-Za-z0-9@._:\-]{1,200}$")]
    private static partial Regex ServiceName();

    public IReadOnlyList<ProcessInfo> ListProcesses()
    {
        var users = LinuxFacts.Users(LinuxFacts.ReadText("/etc/passwd") ?? "");
        var list = new List<ProcessInfo>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                // Kernel threads have no program file: they're not something to manage from the console.
                if (p.Id != 1 && LinuxFacts.ReadText($"/proc/{p.Id}/cmdline") is null or "") continue;
                double cpu = 0;
                DateTimeOffset? started = null;
                long memory = 0;
                try { cpu = p.TotalProcessorTime.TotalSeconds; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                try { started = p.StartTime; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                try { memory = p.WorkingSet64; } catch (InvalidOperationException) { }
                string? user = null;
                if (LinuxFacts.StatusUid(LinuxFacts.ReadText($"/proc/{p.Id}/status") ?? "") is { } uid)
                    user = users.TryGetValue(uid, out var name) ? name : uid.ToString(CultureInfo.InvariantCulture);
                string processName;
                try { processName = LinuxFacts.ProcessName(p.ProcessName); } catch (InvalidOperationException) { continue; }
                list.Add(new ProcessInfo(p.Id, processName, Math.Round(cpu, 1), memory, user, started));
            }
        }
        return list.OrderByDescending(p => p.MemoryBytes).ToList();
    }

    public string StopProcess(int pid, string? expectedName)
    {
        if (pid <= 2 || pid == Environment.ProcessId) return "That process can't be stopped.";
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return $"Process {pid} isn't running any more."; }
        using (p)
        {
            var name = LinuxFacts.ProcessName(p.ProcessName);
            if (ProtectedProcesses.Contains(name))
                return $"{name} is part of Linux (or DeviceHaven, or remote access) and can't be stopped from here.";
            if (expectedName is not null && !string.Equals(name, expectedName, StringComparison.Ordinal))
                return $"Process {pid} is now {name}, not {expectedName}. Refresh the list and try again.";
            p.Kill(entireProcessTree: true);
            return $"Stopped {name} ({pid})";
        }
    }

    private static string? Systemctl => LinuxFacts.Which("systemctl") is { } s && Directory.Exists("/run/systemd/system") ? s : null;

    public IReadOnlyList<ServiceInfo> ListServices()
    {
        if (Systemctl is { } systemctl)
        {
            var units = LinuxFacts.Run(systemctl, ["list-units", "--type=service", "--all", "--no-legend", "--no-pager", "--plain"]);
            var files = LinuxFacts.Run(systemctl, ["list-unit-files", "--type=service", "--no-legend", "--no-pager"]);
            return LinuxFacts.SystemdServices(units.Output, files.Output);
        }
        if (LinuxFacts.Which("rc-status") is { } rcStatus)
            return LinuxFacts.OpenRcServices(LinuxFacts.Run(rcStatus, ["--all", "--nocolor"]).Output);
        return [];
    }

    public async Task<string> ControlServiceAsync(string name, string action, CancellationToken ct)
    {
        name = name.EndsWith(".service", StringComparison.Ordinal) ? name[..^8] : name;
        if (!ServiceName().IsMatch(name)) return "That isn't a service name.";
        if (ProtectedServices.Contains(name) && action is "stop")
            return $"{name} is needed by Linux, remote access or DeviceHaven and can't be stopped from here.";
        if (name == "devicehaven-agent") return "DeviceHaven's own agent can't be controlled from here.";

        return await Task.Run(() =>
        {
            if (Systemctl is { } systemctl)
            {
                var (code, _, error) = LinuxFacts.Run(systemctl, [action, name + ".service"], 60_000);
                var state = LinuxFacts.Run(systemctl, ["is-active", name + ".service"], 10_000).Output.Trim();
                if (code != 0 && state != "active") return $"Couldn't {action} {name}: {FirstLine(error)}";
                return $"{name} is now {(state == "active" ? "running" : state is "inactive" ? "stopped" : state)}";
            }
            if (LinuxFacts.Which("rc-service") is { } rcService)
            {
                var (code, output, error) = LinuxFacts.Run(rcService, [name, action], 60_000);
                var status = LinuxFacts.Run(rcService, [name, "status"], 10_000);
                var running = status.Output.Contains("started", StringComparison.Ordinal);
                if (code != 0 && !running) return $"Couldn't {action} {name}: {FirstLine(error.Length > 0 ? error : output)}";
                return $"{name} is now {(running ? "running" : "stopped")}";
            }
            return "No service manager (systemd or OpenRC) found.";
        }, ct).ConfigureAwait(false);
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no reason given";

    public IReadOnlyList<EventInfo> ReadEvents(EventLogPayload query)
    {
        var q = query;
        var max = Math.Clamp(q.MaxEvents, 1, 500);
        var since = DateTimeOffset.UtcNow - TimeSpan.FromHours(Math.Clamp(q.Hours, 1, 720));
        if (LinuxFacts.Which("journalctl") is { } journalctl)
        {
            var args = new List<string>
            {
                "--no-pager", "-o", "json", "-r", "-n", max.ToString(CultureInfo.InvariantCulture),
                "--since", since.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC",
            };
            if (q.ErrorsOnly) args.AddRange(["-p", "warning"]);
            var (code, output, _) = LinuxFacts.Run(journalctl, args, 30_000);
            if (code == 0) return LinuxFacts.ParseJournal(output, max);
        }
        // No journal (Alpine and other syslog systems): the newest lines of the system log file.
        foreach (var file in new[] { "/var/log/messages", "/var/log/syslog" })
        {
            if (!File.Exists(file)) continue;
            try
            {
                var lines = File.ReadLines(file).TakeLast(max * 4).Reverse();
                var list = new List<EventInfo>();
                foreach (var line in lines)
                {
                    var error = line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("fail", StringComparison.OrdinalIgnoreCase);
                    if (q.ErrorsOnly && !error) continue;
                    list.Add(new EventInfo(DateTimeOffset.UtcNow, error ? "Error" : "Information", Path.GetFileName(file), 0, line.Length > 1000 ? line[..1000] + "…" : line));
                    if (list.Count >= max) break;
                }
                return list;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "Couldn't read {File}", file); }
        }
        return [];
    }

    /// <summary>
    /// Runs a script as root from the agent's own folder, with a time limit, and returns what it printed. A script
    /// with its own first line (#!/usr/bin/env python3) runs with that; anything else runs with bash, or sh where
    /// there's no bash.
    /// </summary>
    public async Task<(int ExitCode, string Output)> RunScriptAsync(Guid id, string body, TimeSpan timeout, CancellationToken ct)
    {
        var folder = Path.Combine(dataDirectory, "scripts");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(folder, $"{id:N}.sh");
        await File.WriteAllTextAsync(path, body.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            ProcessStartInfo psi;
            if (body.StartsWith("#!", StringComparison.Ordinal)) psi = new ProcessStartInfo(path);
            else
            {
                psi = new ProcessStartInfo(LinuxFacts.Which("bash") ?? "/bin/sh");
                psi.ArgumentList.Add(path);
            }
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.UseShellExecute = false;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = folder;
            psi.Environment["HOME"] = "/root";
            psi.Environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
            psi.Environment["DEBIAN_FRONTEND"] = "noninteractive";
            psi.Environment["TERM"] = "dumb";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the shell.");
            process.StandardInput.Close();   // nothing to type: a script that asks a question gets an end of input
            var output = new StringBuilder();
            void Append(string? line)
            {
                if (line is null) return;
                lock (output) { if (output.Length < RemoteToolRules.MaxOutputChars + 1000) output.AppendLine(line); }
            }
            process.OutputDataReceived += (_, e) => Append(e.Data);
            process.ErrorDataReceived += (_, e) => Append(e.Data is null ? null : "ERROR: " + e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                Append($"Stopped: the script ran longer than {timeout.TotalSeconds:N0} seconds.");
                return (-1, RemoteToolRules.ClipOutput(output.ToString()));
            }
            process.WaitForExit();
            lock (output) return (process.ExitCode, RemoteToolRules.ClipOutput(output.ToString()));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException ex) { log.LogWarning(ex, "Could not delete script file {Path}", path); }
        }
    }
}
