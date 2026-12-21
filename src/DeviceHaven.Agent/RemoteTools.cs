using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>Processes, services, event logs and scripts on this PC.</summary>
public interface IRemoteTools
{
    IReadOnlyList<ProcessInfo> ListProcesses();
    string StopProcess(int pid, string? expectedName);
    IReadOnlyList<ServiceInfo> ListServices();
    Task<string> ControlServiceAsync(string name, string action, CancellationToken ct);
    IReadOnlyList<EventInfo> ReadEvents(EventLogPayload query);
    Task<(int ExitCode, string Output)> RunScriptAsync(Guid id, string body, TimeSpan timeout, CancellationToken ct);
}

public static class RemoteToolRules
{
    /// <summary>Logs the console can read. A fixed list keeps the query safe and the output useful.</summary>
    public static readonly IReadOnlyList<string> Logs =
    [
        "System", "Application", "Setup",
        "Microsoft-Windows-Windows Defender/Operational",
        "Microsoft-Windows-WindowsUpdateClient/Operational",
    ];

    /// <summary>Stopping these would crash Windows or cut the PC off from the console.</summary>
    public static readonly IReadOnlySet<string> ProtectedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso",
        "svchost", "fontdrvhost", "Memory Compression", "DeviceHaven.Agent",
    };

    public static readonly IReadOnlySet<string> ProtectedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DeviceHavenAgent", "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "EventLog", "Winmgmt", "BFE", "mpssvc",
    };

    public const int MaxOutputChars = 64_000;

    public static string ClipOutput(string output) =>
        output.Length <= MaxOutputChars ? output : output[..MaxOutputChars] + $"\n… (output cut at {MaxOutputChars:N0} characters)";
}

[SupportedOSPlatform("windows")]
public sealed class WindowsRemoteTools(string dataDirectory, ILogger<WindowsRemoteTools> log) : IRemoteTools
{
    public IReadOnlyList<ProcessInfo> ListProcesses()
    {
        var list = new List<ProcessInfo>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                double cpu = 0;
                DateTimeOffset? started = null;
                try { cpu = p.TotalProcessorTime.TotalSeconds; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                try { started = p.StartTime; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                long memory = 0;
                try { memory = p.WorkingSet64; } catch (InvalidOperationException) { }
                list.Add(new ProcessInfo(p.Id, p.ProcessName, Math.Round(cpu, 1), memory, null, started));
            }
        }
        return list.OrderByDescending(p => p.MemoryBytes).ToList();
    }

    public string StopProcess(int pid, string? expectedName)
    {
        if (pid <= 4 || pid == Environment.ProcessId) return "That process can't be stopped.";
        using var p = Process.GetProcessById(pid);
        if (RemoteToolRules.ProtectedProcesses.Contains(p.ProcessName))
            return $"{p.ProcessName} is part of Windows (or DeviceHaven) and can't be stopped from here.";
        // The PID may have been reused since the list was taken.
        if (expectedName is not null && !string.Equals(p.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
            return $"Process {pid} is now {p.ProcessName}, not {expectedName}. Refresh the list and try again.";
        p.Kill(entireProcessTree: true);
        p.WaitForExit(10_000);
        return $"Stopped {p.ProcessName} ({pid})";
    }

    public IReadOnlyList<ServiceInfo> ListServices() =>
        ServiceController.GetServices()
            .Select(s =>
            {
                using (s)
                {
                    string startType;
                    try { startType = s.StartType.ToString(); } catch (InvalidOperationException) { startType = "Unknown"; }
                    return new ServiceInfo(s.ServiceName, s.DisplayName, s.Status.ToString(), startType);
                }
            })
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public async Task<string> ControlServiceAsync(string name, string action, CancellationToken ct)
    {
        if (RemoteToolRules.ProtectedServices.Contains(name))
            return $"{name} is needed by Windows or DeviceHaven and can't be controlled from here.";
        using var s = new ServiceController(name);
        var wait = TimeSpan.FromSeconds(45);
        _ = s.Status;   // throws if the service doesn't exist
        await Task.Run(() =>
        {
            if (action is "stop" or "restart" && s.Status != ServiceControllerStatus.Stopped)
            {
                s.Stop();
                s.WaitForStatus(ServiceControllerStatus.Stopped, wait);
            }
            if (action is "start" or "restart")
            {
                s.Start();
                s.WaitForStatus(ServiceControllerStatus.Running, wait);
            }
        }, ct).ConfigureAwait(false);
        s.Refresh();
        return $"{s.DisplayName} is now {s.Status.ToString().ToLowerInvariant()}";
    }

    public IReadOnlyList<EventInfo> ReadEvents(EventLogPayload query)
    {
        var levels = query.ErrorsOnly ? "(Level=1 or Level=2 or Level=3)" : "(Level>=0)";
        var ms = (long)TimeSpan.FromHours(Math.Clamp(query.Hours, 1, 720)).TotalMilliseconds;
        var log = new EventLogQuery(query.Log, PathType.LogName, $"*[System[{levels} and TimeCreated[timediff(@SystemTime) <= {ms}]]]")
        {
            ReverseDirection = true,   // newest first
        };
        var list = new List<EventInfo>();
        using var reader = new EventLogReader(log);
        var max = Math.Clamp(query.MaxEvents, 1, 500);
        while (list.Count < max && reader.ReadEvent() is { } e)
        {
            using (e)
            {
                string message;
                try { message = e.FormatDescription() ?? ""; } catch (EventLogException) { message = ""; }
                if (message.Length > 1000) message = message[..1000] + "…";
                list.Add(new EventInfo(e.TimeCreated ?? DateTime.Now, e.LevelDisplayNameSafe(), e.ProviderName ?? "", e.Id, message.Trim()));
            }
        }
        return list;
    }

    /// <summary>
    /// Runs a PowerShell script as SYSTEM from the agent's locked-down folder,
    /// with a time limit, and returns what it printed.
    /// </summary>
    public async Task<(int ExitCode, string Output)> RunScriptAsync(Guid id, string body, TimeSpan timeout, CancellationToken ct)
    {
        var folder = Path.Combine(dataDirectory, "scripts");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{id:N}.ps1");
        // UTF-8 with a BOM so Windows PowerShell 5.1 reads non-English text correctly; UTF-8 output for the same reason.
        await File.WriteAllTextAsync(path, "[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n$ProgressPreference = 'SilentlyContinue'\r\n" + body,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct).ConfigureAwait(false);
        try
        {
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new ProcessStartInfo(powershell)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = folder,
            };
            foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path }) psi.ArgumentList.Add(a);

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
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
            process.WaitForExit();   // flush the output events
            lock (output) return (process.ExitCode, RemoteToolRules.ClipOutput(output.ToString()));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException ex) { log.LogWarning(ex, "Could not delete script file {Path}", path); }
        }
    }
}

[SupportedOSPlatform("windows")]
internal static class EventRecordExtensions
{
    public static string LevelDisplayNameSafe(this EventRecord e)
    {
        try { return e.LevelDisplayName ?? LevelName(e.Level); }
        catch (EventLogException) { return LevelName(e.Level); }
    }

    private static string LevelName(byte? level) => level switch
    {
        1 => "Critical", 2 => "Error", 3 => "Warning", 4 => "Information", 5 => "Verbose", _ => "Information",
    };
}
