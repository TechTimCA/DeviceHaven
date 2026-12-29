using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>Processes, launchd services, crash reports and the system log, and shell scripts on a Mac.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public sealed partial class MacRemoteTools(string dataDirectory, ILogger<MacRemoteTools> log) : IRemoteTools
{
    /// <summary>Stopping these would sign the person out, crash the Mac or cut it off from the console.</summary>
    public static readonly IReadOnlySet<string> ProtectedProcesses = new HashSet<string>(StringComparer.Ordinal)
    {
        "kernel_task", "launchd", "WindowServer", "loginwindow", "opendirectoryd", "configd", "securityd", "logd", "notifyd", "diskarbitrationd",
        "powerd", "mDNSResponder", "sshd", "devicehaven-agent", "DeviceHaven.Agent",
    };

    [GeneratedRegex(@"^[A-Za-z0-9@._\-]{1,200}$")]
    private static partial Regex Label();

    public IReadOnlyList<ProcessInfo> ListProcesses() =>
        MacFacts.ParseProcesses(LinuxFacts.Run("/bin/ps", ["-axo", "pid,user,rss,time,lstart,comm"], 30_000).Output);

    public string StopProcess(int pid, string? expectedName)
    {
        if (pid <= 1 || pid == Environment.ProcessId) return "That process can't be stopped.";
        var command = LinuxFacts.Run("/bin/ps", ["-p", pid.ToString(CultureInfo.InvariantCulture), "-o", "comm="], 10_000).Output;
        if (string.IsNullOrWhiteSpace(command)) return $"Process {pid} isn't running any more.";
        var name = MacFacts.ProgramName(command);
        if (ProtectedProcesses.Contains(name)) return $"{name} is part of macOS (or DeviceHaven, or remote access) and can't be stopped from here.";
        if (expectedName is not null && !string.Equals(name, expectedName, StringComparison.Ordinal))
            return $"Process {pid} is now {name}, not {expectedName}. Refresh the list and try again.";
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            return $"Stopped {name} ({pid})";
        }
        catch (ArgumentException) { return $"Process {pid} isn't running any more."; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or AggregateException) { return $"macOS didn't let {name} be stopped."; }
    }

    public IReadOnlyList<ServiceInfo> ListServices() => MacFacts.ParseServices(
        LinuxFacts.Run("/bin/launchctl", ["list"]).Output, LinuxFacts.Run("/bin/launchctl", ["print-disabled", "system"]).Output);

    public Task<string> ControlServiceAsync(string name, string action, CancellationToken ct) => Task.Run(() => ControlService(name, action), ct);

    private static string ControlService(string name, string action)
    {
        if (!Label().IsMatch(name)) return "That isn't a service name.";
        if (name == MacSetup.Label) return "DeviceHaven's own agent can't be controlled from here.";
        if (action == "stop" && MacFacts.IsApples(name)) return $"{name} is part of macOS and can't be stopped from here.";
        var target = $"system/{name}";
        var plist = $"/Library/LaunchDaemons/{name}.plist";
        (int Code, string Output, string Error) r;
        if (action == "stop")
        {
            // Taken out of launchd until the next start-up: only ending it would have launchd start it straight again.
            r = File.Exists(plist) ? LinuxFacts.Run("/bin/launchctl", ["bootout", target], 60_000) : LinuxFacts.Run("/bin/launchctl", ["kill", "SIGTERM", target], 60_000);
        }
        else
        {
            if (LinuxFacts.Run("/bin/launchctl", ["print", target], 10_000).Code != 0 && File.Exists(plist))
                LinuxFacts.Run("/bin/launchctl", ["bootstrap", "system", plist], 60_000);
            r = LinuxFacts.Run("/bin/launchctl", action == "restart" ? ["kickstart", "-k", target] : ["kickstart", target], 60_000);
        }
        for (var i = 0; i < 10; i++)
        {
            var running = MacFacts.ParseServices(LinuxFacts.Run("/bin/launchctl", ["list"]).Output, "").FirstOrDefault(s => s.Name == name)?.Status == "Running";
            if (running == (action != "stop")) return $"{name} is now {(running ? "running" : "stopped")}";
            if (r.Code != 0) break;
            Thread.Sleep(500);
        }
        if (r.Code != 0) return $"Couldn't {action} {name}: {FirstLine(r.Error.Length > 0 ? r.Error : r.Output)}";
        return action == "stop" ? $"{name} was asked to stop, but macOS keeps it running." : $"{name} was started, ran and finished.";
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no reason given";

    /// <summary>
    /// What went wrong lately. macOS writes thousands of harmless "errors" an hour, so the useful list is what crashed
    /// (over the whole period asked for) and the faults macOS itself logged in the last hour.
    /// </summary>
    public IReadOnlyList<EventInfo> ReadEvents(EventLogPayload query)
    {
        var max = Math.Clamp(query.MaxEvents, 1, 500);
        var since = DateTimeOffset.UtcNow - TimeSpan.FromHours(Math.Clamp(query.Hours, 1, 720));
        var crashes = CrashReports(since);
        var logged = SystemLog(query.ErrorsOnly ? ["--last", "1h", "--predicate", "messageType == fault"] : ["--last", "5m"], max * 10);   // more than asked for: repeats go
        return crashes.OrderByDescending(e => e.At).Take(max / 2 + 1)
            .Concat(MacFacts.WithoutRepeats(logged)).Take(max).OrderByDescending(e => e.At).ToList();
    }

    private List<EventInfo> CrashReports(DateTimeOffset since)
    {
        var folders = new List<string> { "/Library/Logs/DiagnosticReports" };
        try { folders.AddRange(Directory.GetDirectories("/Users").Select(u => Path.Combine(u, "Library/Logs/DiagnosticReports"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var list = new List<EventInfo>();
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.ips").Where(f => f.LastWriteTimeUtc >= since.UtcDateTime).OrderByDescending(f => f.LastWriteTimeUtc).Take(300))
                {
                    using var reader = file.OpenText();
                    if (reader.ReadLine() is { Length: < 20_000 } line && MacFacts.ParseCrashReport(line, file.LastWriteTimeUtc) is { } e) list.Add(e);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "Couldn't read {Folder}", folder); }
        }
        return list;
    }

    /// <summary>The newest messages of <c>log show</c>, which prints the oldest first and can print a great many.</summary>
    private List<EventInfo> SystemLog(string[] what, int max)
    {
        var psi = new ProcessStartInfo("/usr/bin/log") { RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "show", "--style", "ndjson" }.Concat(what)) psi.ArgumentList.Add(a);
        var newest = new Queue<EventInfo>();
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return [];
            using var limit = new Timer(_ => { try { p.Kill(); } catch (InvalidOperationException) { } }, null, 40_000, Timeout.Infinite);
            while (p.StandardOutput.ReadLine() is { } line)
            {
                if (MacFacts.ParseLogLine(line) is not { } e) continue;
                newest.Enqueue(e);
                if (newest.Count > max) newest.Dequeue();
            }
            p.WaitForExit(5_000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { log.LogDebug(ex, "Couldn't read the system log"); }
        return [.. newest];
    }

    public Task<(int ExitCode, string Output)> RunScriptAsync(Guid id, string body, TimeSpan timeout, CancellationToken ct) =>
        UnixScripts.RunAsync(dataDirectory, id, body, timeout, log, ct);
}
