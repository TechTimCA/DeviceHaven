using DeviceHaven.Agent.Linux;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// Where the install script puts the agent on a Mac, and taking it off again. The script comes from the server
/// (api/agent/install/macos.sh), so it always matches the agent the server carries.
/// </summary>
public static class MacSetup
{
    public const string Label = "com.devicehaven.agent";
    public const string InstallDirectory = "/Library/DeviceHaven";
    public const string LaunchDaemon = "/Library/LaunchDaemons/com.devicehaven.agent.plist";
    public const string LogDirectory = "/Library/Logs/DeviceHaven";
    public const string DataDirectory = "/Library/Application Support/DeviceHaven/Agent";
    public const string Link = "/usr/local/bin/devicehaven-agent";
    private const long MaxLogBytes = 5_000_000;

    /// <summary>devicehaven-agent uninstall [--keep-data]: stops the service and removes the program (and its data).</summary>
    public static int Uninstall(string[] args)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine("Run it as an administrator: sudo devicehaven-agent uninstall");
            return 1;
        }
        var keepData = args.Contains("--keep-data", StringComparer.Ordinal);
        LinuxFacts.Run("/bin/launchctl", ["bootout", $"system/{Label}"], 60_000);
        Remove(LaunchDaemon);
        MacScreenApp.Remove();
        MacAppServer.RemoveApp();
        // Only our own link: something else may have put a program there.
        if (new FileInfo(Link).LinkTarget?.StartsWith(InstallDirectory + "/", StringComparison.Ordinal) == true) Remove(Link);
        Remove(InstallDirectory);
        Remove(LogDirectory);
        if (!keepData)
        {
            Remove(DataDirectory);
            var parent = Path.GetDirectoryName(DataDirectory)!;
            Remove(Path.Combine(parent, "Branding"));
            try { if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent); }
            catch (IOException) { }
        }
        Console.WriteLine(keepData
            ? "DeviceHaven agent removed. Its enrolment was kept in " + DataDirectory + "."
            : "DeviceHaven agent removed. Remove the Mac in the console too, if you haven't.");
        return 0;
    }

    /// <summary>launchd keeps appending to the log and never clears it: start it again once it's big.</summary>
    public static void TrimLog(string path = LogDirectory + "/agent.log")
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: > MaxLogBytes })
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                file.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Remove(string path)
    {
        try
        {
            if (Directory.Exists(path) && new FileInfo(path).LinkTarget is null) Directory.Delete(path, recursive: true);
            else File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Couldn't remove {path}: {ex.Message}"); }
    }
}
