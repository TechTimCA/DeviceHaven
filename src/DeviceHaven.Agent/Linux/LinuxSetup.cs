namespace DeviceHaven.Agent.Linux;

/// <summary>
/// Where the install script puts the agent on Linux, and taking it off again. The script itself comes from the
/// server (api/agent/install/linux.sh), so it always matches the agent the server carries.
/// </summary>
public static class LinuxSetup
{
    public const string ServiceName = "devicehaven-agent";
    public const string InstallDirectory = "/opt/devicehaven/agent";
    public const string SystemdUnit = "/etc/systemd/system/devicehaven-agent.service";
    public const string OpenRcScript = "/etc/init.d/devicehaven-agent";
    public const string NeedRestartRule = "/etc/needrestart/conf.d/devicehaven.conf";
    public const string Link = "/usr/local/bin/devicehaven-agent";

    /// <summary>devicehaven-agent uninstall [--keep-data]: stops the service and removes the program (and its data).</summary>
    public static int Uninstall(string[] args)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine("Run it as root: sudo devicehaven-agent uninstall");
            return 1;
        }
        var keepData = args.Contains("--keep-data", StringComparer.Ordinal);

        if (LinuxFacts.Which("systemctl") is { } systemctl && File.Exists(SystemdUnit))
        {
            LinuxFacts.Run(systemctl, ["disable", "--now", ServiceName + ".service"], 60_000);
            TryDelete(SystemdUnit);
            LinuxFacts.Run(systemctl, ["daemon-reload"], 30_000);
        }
        if (File.Exists(OpenRcScript))
        {
            if (LinuxFacts.Which("rc-service") is { } rcService) LinuxFacts.Run(rcService, [ServiceName, "stop"], 60_000);
            if (LinuxFacts.Which("rc-update") is { } rcUpdate) LinuxFacts.Run(rcUpdate, ["del", ServiceName, "default"], 30_000);
            TryDelete(OpenRcScript);
        }
        if (File.Exists(NeedRestartRule)) TryDelete(NeedRestartRule);
        if (File.ResolveLinkTarget(Link, returnFinalTarget: false) is not null || File.Exists(Link)) TryDelete(Link);
        try { if (Directory.Exists(InstallDirectory)) Directory.Delete(InstallDirectory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Couldn't remove {InstallDirectory}: {ex.Message}"); }
        // /opt/devicehaven may hold the DeviceHaven server too: only remove it when it's empty.
        try { if (Directory.Exists("/opt/devicehaven") && !Directory.EnumerateFileSystemEntries("/opt/devicehaven").Any()) Directory.Delete("/opt/devicehaven"); }
        catch (IOException) { }
        if (!keepData)
        {
            try { if (Directory.Exists(AgentStore.LinuxDataDirectory)) Directory.Delete(AgentStore.LinuxDataDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Couldn't remove {AgentStore.LinuxDataDirectory}: {ex.Message}"); }
        }
        Console.WriteLine(keepData
            ? "DeviceHaven agent removed. Its enrolment was kept in " + AgentStore.LinuxDataDirectory + "."
            : "DeviceHaven agent removed. Remove the computer in the console too, if you haven't.");
        return 0;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Couldn't remove {path}: {ex.Message}"); }
    }
}
