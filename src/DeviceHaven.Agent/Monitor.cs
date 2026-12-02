using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>Performance samples waiting to be sent, and Defender's state.</summary>
public interface IMonitor
{
    /// <summary>The minutes not yet sent (oldest first, at most a day's worth).</summary>
    IReadOnlyList<PerfSample> PendingSamples();

    /// <summary>The server has the samples up to and including this minute.</summary>
    void Sent(DateTimeOffset upTo);

    /// <summary>Defender's protection, definitions, scans and detections, or null where there's no Defender to ask.</summary>
    DefenderReport? ReadDefender();

    /// <summary>Runs a Defender action (scan, definition update, removing threats). Returns success and a short result.</summary>
    Task<(bool Ok, string Result)> RunDefenderAsync(string action, CancellationToken ct);
}

/// <summary>
/// Samples CPU, memory, the system drive and network traffic every 10 seconds and keeps one
/// summary per minute until the server has it. Light: a few system calls, no performance counters.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsMonitor(ILogger<WindowsMonitor> log) : BackgroundService, IMonitor
{
    public static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(10);
    private const int MaxMinutes = 24 * 60;
    private readonly ConcurrentQueue<PerfSample> _minutes = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cpu = new List<double>();
        var memory = new List<double>();
        (ulong Idle, ulong Total)? lastCpu = null;
        (long In, long Out, long Ticks)? lastNet = null;
        long netIn = 0, netOut = 0, netTicks = 0;
        var minute = Minute(DateTimeOffset.UtcNow);
        using var timer = new PeriodicTimer(SampleEvery);
        do
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (Minute(now) != minute)
                {
                    if (cpu.Count > 0) Add(minute, cpu, memory, netIn, netOut, netTicks);
                    cpu.Clear(); memory.Clear(); netIn = netOut = netTicks = 0;
                    minute = Minute(now);
                }

                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    var total = kernel + user;   // kernel time includes idle time
                    if (lastCpu is { } p && total > p.Total)
                        cpu.Add(Math.Clamp(100.0 * (1 - (double)(idle - p.Idle) / (total - p.Total)), 0, 100));
                    lastCpu = (idle, total);
                }
                var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref status)) memory.Add(status.MemoryLoad);

                var (rx, tx) = NetworkBytes();
                var ticks = Stopwatch.GetTimestamp();
                if (lastNet is { } n && rx >= n.In && tx >= n.Out)
                {
                    netIn += rx - n.In;
                    netOut += tx - n.Out;
                    netTicks += ticks - n.Ticks;
                }
                lastNet = (rx, tx, ticks);
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
            {
                log.LogDebug(ex, "Performance sample skipped");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private static DateTimeOffset Minute(DateTimeOffset t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero);

    private void Add(DateTimeOffset minute, List<double> cpu, List<double> memory, long netIn, long netOut, long netTicks)
    {
        var seconds = netTicks > 0 ? (double)netTicks / Stopwatch.Frequency : 0;
        double diskFree = 0;
        try
        {
            var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            diskFree = system.TotalSize > 0 ? 100.0 * system.AvailableFreeSpace / system.TotalSize : 0;
        }
        catch (IOException) { }
        _minutes.Enqueue(new PerfSample(minute, Math.Round(cpu.Average(), 1), Math.Round(cpu.Max(), 1),
            memory.Count > 0 ? Math.Round(memory.Average(), 1) : 0, Math.Round(diskFree, 1),
            seconds > 0 ? (long)(netIn / seconds) : 0, seconds > 0 ? (long)(netOut / seconds) : 0));
        while (_minutes.Count > MaxMinutes) _minutes.TryDequeue(out _);
    }

    /// <summary>Bytes in and out on every connected adapter except loopback and tunnels.</summary>
    private static (long In, long Out) NetworkBytes()
    {
        long rx = 0, tx = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var stats = nic.GetIPStatistics();
            rx += stats.BytesReceived;
            tx += stats.BytesSent;
        }
        return (rx, tx);
    }

    /// <summary>One quick reading (for checks): CPU busy over a short moment, and memory in use.</summary>
    public static (double Cpu, uint Memory, long NetIn) Probe()
    {
        GetSystemTimes(out var idle1, out var kernel1, out var user1);
        Thread.Sleep(250);
        GetSystemTimes(out var idle2, out var kernel2, out var user2);
        var total = (kernel2 + user2) - (kernel1 + user1);
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref status);
        return (total == 0 ? 0 : 100.0 * (1 - (double)(idle2 - idle1) / total), status.MemoryLoad, NetworkBytes().In);
    }

    public IReadOnlyList<PerfSample> PendingSamples() => _minutes.ToArray();

    public void Sent(DateTimeOffset upTo)
    {
        while (_minutes.TryPeek(out var s) && s.At <= upTo) _minutes.TryDequeue(out _);
    }

    // ---------- Defender ----------

    /// <summary>Read through PowerShell's Defender module: it knows the threat names, which WMI alone doesn't give in one go.</summary>
    private const string DefenderScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        $s = Get-MpComputerStatus
        $threats = @{}
        try { Get-MpThreat | ForEach-Object { $threats[[string]$_.ThreatID] = $_ } } catch { }
        $since = (Get-Date).AddDays(-30)
        $d = @(try { Get-MpThreatDetection | Where-Object { $_.InitialDetectionTime -gt $since } | Sort-Object InitialDetectionTime -Descending | Select-Object -First 50 } catch { })
        $sev = @{ 0 = 'Unknown'; 1 = 'Low'; 2 = 'Moderate'; 4 = 'High'; 5 = 'Severe' }
        $status = @{ 0 = 'Unknown'; 1 = 'Detected'; 2 = 'Cleaned'; 3 = 'Quarantined'; 4 = 'Removed'; 5 = 'Allowed'; 6 = 'Blocked'; 102 = 'Clean failed'; 103 = 'Quarantine failed'; 104 = 'Remove failed'; 105 = 'Allow failed'; 106 = 'Abandoned'; 107 = 'Block failed' }
        function Iso($t) { if ($t -and $t.Year -gt 2000) { $t.ToUniversalTime().ToString('o') } else { $null } }
        [pscustomobject]@{
          Antivirus = [bool]$s.AntivirusEnabled
          RealTime = [bool]$s.RealTimeProtectionEnabled
          Tamper = [bool]$s.IsTamperProtected
          Mode = [string]$s.AMRunningMode
          SigVersion = [string]$s.AntivirusSignatureVersion
          SigUpdated = Iso $s.AntivirusSignatureLastUpdated
          SigAge = [int]$s.AntivirusSignatureAge
          Quick = Iso $s.QuickScanEndTime
          Full = Iso $s.FullScanEndTime
          Engine = [string]$s.AMEngineVersion
          Detections = @($d | ForEach-Object {
            $t = $threats[[string]$_.ThreatID]
            [pscustomobject]@{
              Id = [string]$_.DetectionID
              Threat = if ($t) { [string]$t.ThreatName } else { "Threat $($_.ThreatID)" }
              Severity = if ($t) { $sev[[int]$t.SeverityID] } else { 'Unknown' }
              Category = if ($t) { [string]$t.CategoryID } else { '' }
              Status = $status[[int]$_.ThreatStatusID]
              Active = [bool]($t -and $t.IsActive) -or -not $_.ActionSuccess
              At = Iso $_.InitialDetectionTime
              Resource = [string](@($_.Resources) | Select-Object -First 1)
              Process = [string]$_.ProcessName
              User = [string]$_.DomainUser
            }
          })
        } | ConvertTo-Json -Depth 4 -Compress
        """;

    public DefenderReport? ReadDefender()
    {
        var (exit, output) = RunPowerShell(DefenderScript, TimeSpan.FromSeconds(60));
        if (exit != 0 || !output.TrimStart().StartsWith('{'))
        {
            // No Defender (another antivirus product) or it's switched off: say so rather than nothing.
            log.LogDebug("Defender status not read: {Output}", output);
            return new DefenderReport(null, null, null, null, null, null, null, null, null, null, [],
                output.Length == 0 ? "Defender didn't answer." : FirstLine(output));
        }
        try
        {
            using var doc = JsonDocument.Parse(output);
            var r = doc.RootElement;
            var detections = new List<DefenderDetection>();
            if (r.TryGetProperty("Detections", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in list.EnumerateArray())
                {
                    detections.Add(new DefenderDetection(Str(d, "Id") ?? "", Str(d, "Threat") ?? "Unknown threat", Str(d, "Severity") ?? "Unknown",
                        Category(Str(d, "Category")), Str(d, "Status") ?? "Unknown", d.TryGetProperty("Active", out var a) && a.ValueKind == JsonValueKind.True,
                        Date(d, "At") ?? DateTimeOffset.UtcNow, Clip(Str(d, "Resource"), 300), Clip(Str(d, "Process"), 300), Clip(Str(d, "User"), 120)));
                }
            }
            return new DefenderReport(Bool(r, "Antivirus"), Bool(r, "RealTime"), Bool(r, "Tamper"), Str(r, "Mode"), Str(r, "SigVersion"), Date(r, "SigUpdated"),
                r.TryGetProperty("SigAge", out var age) && age.TryGetInt32(out var days) && days < 10000 ? days : null,
                Date(r, "Quick"), Date(r, "Full"), Str(r, "Engine"), detections);
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "Defender status couldn't be read");
            return null;
        }
    }

    public async Task<(bool Ok, string Result)> RunDefenderAsync(string action, CancellationToken ct)
    {
        var (script, timeout, done) = action switch
        {
            DefenderPayload.QuickScan => ("Start-MpScan -ScanType QuickScan", TimeSpan.FromHours(2), "Quick scan finished"),
            DefenderPayload.FullScan => ("Start-MpScan -ScanType FullScan", TimeSpan.FromHours(12), "Full scan finished"),
            DefenderPayload.UpdateDefinitions => ("Update-MpSignature", TimeSpan.FromMinutes(30), "Definitions updated"),
            DefenderPayload.RemoveThreats => ("Remove-MpThreat", TimeSpan.FromMinutes(30), "Threats removed"),
            _ => (null, TimeSpan.Zero, ""),
        };
        if (script is null) return (false, $"Unknown Defender action '{action}'");
        var (exit, output) = await Task.Run(() => RunPowerShell("$ErrorActionPreference = 'Stop'\n" + script, timeout), ct).ConfigureAwait(false);
        return exit == 0 ? (true, done) : (false, FirstLine(output) is { Length: > 0 } why ? why : $"Defender returned {exit}");
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    private static bool? Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private static string? Clip(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;
    private static string FirstLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string Category(string? id) => id switch
    {
        "0" => "Invalid", "1" => "Adware", "2" => "Spyware", "3" => "Password stealer", "4" => "Trojan downloader", "5" => "Worm",
        "6" => "Backdoor", "8" => "Trojan", "9" => "Email flooder", "10" => "Keylogger", "11" => "Dialer", "12" => "Monitoring software",
        "13" => "Browser modifier", "19" => "Joke program", "21" => "Tool", "22" => "Trojan FTP", "23" => "Potentially unwanted app",
        "27" => "Exploit", "30" => "Ransomware", "32" => "Trojan", "34" => "Hacking tool", "37" => "Trojan", "40" => "Behaviour",
        "42" => "Vulnerability", "43" => "Policy", "46" => "Ransomware", "49" => "Potentially unwanted app",
        null or "" => "Unknown", _ => "Other",
    };

    /// <summary>Runs a fixed PowerShell script (UTF-8 output), returning its exit code and output.</summary>
    internal static (int Exit, string Output) RunPowerShell(string script, TimeSpan timeout)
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
        };
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'\n" + script));
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded }) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi);
        if (process is null) return (-1, "PowerShell didn't start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, $"Stopped after {timeout.TotalMinutes:N0} minutes.");
        }
        var text = output.GetAwaiter().GetResult();
        var err = errors.GetAwaiter().GetResult();
        return (process.ExitCode, process.ExitCode == 0 ? text.Trim() : (err.Length > 0 ? err : text).Trim());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
