using System.Diagnostics;

namespace DeviceHaven.Agent;

/// <summary>Things that act on the whole PC. Swapped for a fake in tests.</summary>
public interface ISystemActions
{
    /// <summary>Restarts Windows after <paramref name="delay"/>, with a message on screen.</summary>
    void Restart(TimeSpan delay, string message);

    /// <summary>When the PC last started.</summary>
    DateTimeOffset BootTime { get; }

    /// <summary>Shuts Windows down after <paramref name="delay"/>, with a message on screen.</summary>
    void Shutdown(TimeSpan delay, string message);

    /// <summary>Whether anyone is signed in (locked or not).</summary>
    bool SomeoneSignedIn { get; }

    /// <summary>Makes the next start-up (only) use the network entry. Null when set; otherwise why not.</summary>
    string? StartFromNetworkOnce();
}

public sealed class SystemActions(ILogger<SystemActions> log) : ISystemActions
{
    public DateTimeOffset BootTime => LastStart();

    /// <summary>When this computer started. A Linux container sees its host's clock since start-up, so there it's when its first process did.</summary>
    public static DateTimeOffset LastStart()
    {
        if (OperatingSystem.IsLinux() && Linux.LinuxFacts.IsContainer())
        {
            try
            {
                using var first = Process.GetProcessById(1);
                return first.StartTime;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { }
        }
        if (OperatingSystem.IsMacOS() && Mac.MacFacts.BootTime(Linux.LinuxFacts.Run("/usr/sbin/sysctl", ["-n", "kern.boottime"], 5_000).Output) is { } started) return started;
        return DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    public bool SomeoneSignedIn => OperatingSystem.IsWindows() ? TrayLauncher.AnyoneSignedIn()
        : OperatingSystem.IsMacOS() ? Mac.MacFacts.ConsoleUser() is not null : OperatingSystem.IsLinux() && LinuxSignedIn();

    private static bool LinuxSignedIn() =>
        Linux.LinuxFacts.Which("who") is { } who && Linux.LinuxFacts.Run(who, [], 5_000) is { Code: 0 } r && r.Output.Trim().Length > 0;

    public void Shutdown(TimeSpan delay, string message) => Run("/s", delay, message, "p:0:0");   // planned: other

    public void Restart(TimeSpan delay, string message) => Run("/r", delay, message, "p:2:17");  // planned: operating system hot fix

    private void Run(string what, TimeSpan delay, string message, string reason)
    {
        if (OperatingSystem.IsLinux())
        {
            RunLinux(what == "/r", delay, message);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            RunMac(what == "/r", delay, message);
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            log.LogWarning("Restart or shutdown requested, but they aren't supported on this operating system.");
            return;
        }
        var seconds = (int)Math.Clamp(delay.TotalSeconds, 0, 3600);
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe")) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(what);
        psi.ArgumentList.Add("/t");
        psi.ArgumentList.Add(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(message.Length > 500 ? message[..500] : message);
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add(reason);
        using var p = Process.Start(psi);
        log.LogInformation("{What} scheduled in {Seconds} seconds", what == "/s" ? "Shutdown" : "Restart", seconds);
    }

    /// <summary>
    /// Linux: <c>shutdown -r +minutes "message"</c> warns anyone signed in and does it on time. Where there's no
    /// shutdown command (some containers, Alpine's BusyBox), the agent waits itself, then runs reboot or poweroff.
    /// </summary>
    private void RunLinux(bool restart, TimeSpan delay, string message)
    {
        var minutes = (int)Math.Clamp(Math.Ceiling(delay.TotalMinutes), 0, 60);
        message = message.Length > 500 ? message[..500] : message;
        if (Linux.LinuxFacts.Which("shutdown") is { } shutdown)
        {
            var (code, _, error) = Linux.LinuxFacts.Run(shutdown, [restart ? "-r" : "-h", minutes == 0 ? "now" : "+" + minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), message], 15_000);
            if (code == 0)
            {
                log.LogInformation("{What} scheduled in {Minutes} minutes", restart ? "Restart" : "Shutdown", minutes);
                return;
            }
            log.LogWarning("shutdown failed ({Error}); trying {Command}", error.Trim(), restart ? "reboot" : "poweroff");
        }
        var command = Linux.LinuxFacts.Which(restart ? "reboot" : "poweroff");
        if (command is null)
        {
            log.LogWarning("Neither shutdown nor {Command} is available here", restart ? "reboot" : "poweroff");
            return;
        }
        _ = Task.Delay(TimeSpan.FromMinutes(minutes)).ContinueWith(_ => Linux.LinuxFacts.Run(command, [], 30_000), TaskScheduler.Default);
        log.LogInformation("{What} in {Minutes} minutes", restart ? "Restart" : "Shutdown", minutes);
    }

    /// <summary>
    /// A Mac: a window tells the person, and the agent waits itself before running shutdown. (The Mac's own
    /// <c>shutdown +5</c> warns nobody but Terminal windows.)
    /// </summary>
    private void RunMac(bool restart, TimeSpan delay, string message)
    {
        var wait = delay < TimeSpan.Zero ? TimeSpan.Zero : delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay;
        if (wait > TimeSpan.FromSeconds(10)) Mac.MacNotices.Show(restart ? "Restarting soon" : "Shutting down soon", message, wait, log);
        _ = Task.Delay(wait).ContinueWith(_ => Linux.LinuxFacts.Run("/sbin/shutdown", [restart ? "-r" : "-h", "now"], 30_000), TaskScheduler.Default);
        log.LogInformation("{What} in {Minutes} minutes", restart ? "Restart" : "Shutdown", Math.Round(wait.TotalMinutes));
    }

    public string? StartFromNetworkOnce()
    {
        if (!OperatingSystem.IsWindows()) return "Starting from the network needs Windows.";
        var bcdedit = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
        var (code, output) = Bcdedit(bcdedit, "/enum", "firmware");
        if (code != 0) return $"This PC's start-up list couldn't be read ({output.Trim()}). Older PCs in BIOS (legacy) mode can't be started from the network this way: start it with F12.";
        var entries = DeviceHaven.Shared.FirmwareBoot.Parse(output);
        if (DeviceHaven.Shared.FirmwareBoot.NetworkEntry(entries) is not { } network)
            return "This PC has no network start-up option. Turn on network boot (PXE) in its UEFI settings, or start it from the network with F12.";
        (code, output) = Bcdedit(bcdedit, "/set", "{fwbootmgr}", "bootsequence", network.Id);
        if (code != 0) return $"Couldn't set the next start-up to the network: {output.Trim()}";
        log.LogInformation("Next start-up set to {Entry}", network.Description);
        return null;
    }

    private static (int Code, string Output) Bcdedit(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, output);
    }
}
