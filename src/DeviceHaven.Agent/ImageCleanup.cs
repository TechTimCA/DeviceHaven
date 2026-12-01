using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>
/// On a PC installed from a DeviceHaven image: once Windows Setup has completely finished,
/// delete the copies of the answer file Windows keeps (they hold the local admin password and
/// the enrolment code) and the agent installer that was inside the image.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ImageCleanup
{
    private static bool _done;

    public static void TryRun(ILogger log)
    {
        if (_done) return;
        try
        {
            using var setup = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup");
            if (setup?.GetValue("SystemSetupInProgress") is int s && s != 0) return;   // still installing: the answer file is still needed
            if (setup?.GetValue("OOBEInProgress") is int o && o != 0) return;

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (var file in new[]
            {
                Path.Combine(windows, "Panther", "unattend.xml"),
                Path.Combine(windows, "Panther", "Unattend", "unattend.xml"),
                Path.Combine(windows, "Panther", "Unattend.xml"),
            })
            {
                if (File.Exists(file) && File.ReadAllText(file).Contains("DeviceHaven agent", StringComparison.Ordinal))
                {
                    File.Delete(file);
                    log.LogInformation("Removed Windows Setup's copy of the answer file ({File})", file);
                }
            }
            var installer = Path.Combine(windows, "Setup", "DeviceHaven");
            if (Directory.Exists(installer)) Directory.Delete(installer, recursive: true);
            _done = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.LogDebug(ex, "Setup clean-up will be tried again");
        }
    }
}
