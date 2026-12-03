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
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var wifi = Path.Combine(windows, DeviceHaven.Shared.InstallFiles.WifiProfile);
        try
        {
            // The image's Wi-Fi network: added as soon as the agent runs, so a laptop with no cable can enrol.
            // Wi-Fi can be slow to start during setup; it's tried again each check-in until setup finishes.
            if (File.Exists(wifi) && AddWifi(wifi, log)) File.Delete(wifi);

            using var setup = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup");
            if (setup?.GetValue("SystemSetupInProgress") is int s && s != 0) return;   // still installing: the answer file is still needed
            if (setup?.GetValue("OOBEInProgress") is int o && o != 0) return;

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
            // A PC with no Wi-Fi never takes the network: the password goes with the rest.
            var installer = Path.Combine(windows, "Setup", "DeviceHaven");
            if (Directory.Exists(installer)) Directory.Delete(installer, recursive: true);
            _done = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.LogDebug(ex, "Setup clean-up will be tried again");
        }
    }

    private static bool AddWifi(string file, ILogger log)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), $"wlan add profile filename=\"{file}\" user=all")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        System.Diagnostics.Process? process;
        try { process = System.Diagnostics.Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception ex) { log.LogDebug(ex, "netsh didn't start"); return false; }
        using var _ = process;
        if (process is null) return false;
        var read = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { try { process.Kill(); } catch (InvalidOperationException) { } return false; }
        var output = read.Result + error.Result;
        if (process.ExitCode == 0)
        {
            log.LogInformation("Added the image's Wi-Fi network");
            return true;
        }
        log.LogDebug("Wi-Fi network not added yet: {Output}", output.Trim());
        return false;
    }
}
