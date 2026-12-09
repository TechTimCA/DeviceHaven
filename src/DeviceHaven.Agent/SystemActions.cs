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
    public DateTimeOffset BootTime => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public bool SomeoneSignedIn => OperatingSystem.IsWindows() && TrayLauncher.AnyoneSignedIn();

    public void Shutdown(TimeSpan delay, string message) => Run("/s", delay, message, "p:0:0");   // planned: other

    public void Restart(TimeSpan delay, string message) => Run("/r", delay, message, "p:2:17");  // planned: operating system hot fix

    private void Run(string what, TimeSpan delay, string message, string reason)
    {
        if (!OperatingSystem.IsWindows())
        {
            log.LogWarning("Restart or shutdown requested, but they're only supported on Windows.");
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
