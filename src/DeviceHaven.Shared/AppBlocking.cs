using System.Text.RegularExpressions;

namespace DeviceHaven.Shared;

/// <summary>
/// Programs a group blocks, by file name (steam.exe). Windows runs DeviceHaven's "blocked" message
/// instead of the program, for every user, whichever folder it's in (Image File Execution Options).
/// It stops people casually; renaming the file or an administrator can get round it.
/// </summary>
public static partial class AppBlocking
{
    public const int MaxApps = 100;

    /// <summary>Stands for the agent's folder; the agent fills it in, since the server doesn't know where it's installed.</summary>
    public const string AgentDirToken = "{agentdir}";

    public const string RegistryPath = @"Microsoft\Windows NT\CurrentVersion\Image File Execution Options\";

    /// <summary>Part of Windows, or what DeviceHaven itself runs: blocking them would break the PC or DeviceHaven.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "svchost.exe", "winlogon.exe", "wininit.exe", "csrss.exe", "lsass.exe", "services.exe", "smss.exe", "dwm.exe",
        "logonui.exe", "userinit.exe", "sihost.exe", "ctfmon.exe", "fontdrvhost.exe", "taskhostw.exe", "runtimebroker.exe", "searchhost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "consent.exe", "conhost.exe", "dllhost.exe", "wmiprvse.exe", "spoolsv.exe",
        "msmpeng.exe", "securityhealthservice.exe", "trustedinstaller.exe", "tiworker.exe", "wuauclt.exe", "usoclient.exe", "musnotification.exe",
        "powershell.exe", "pwsh.exe", "cmd.exe", "netsh.exe", "msiexec.exe", "rundll32.exe", "manage-bde.exe", "dism.exe", "winget.exe",
        "sc.exe", "reg.exe", "schtasks.exe", "wusa.exe", "gpupdate.exe", "w32tm.exe", "shutdown.exe", "bcdedit.exe", "reagentc.exe",
        "sfc.exe", "printui.exe", "mpcmdrun.exe",
    };

    public static string Normalize(string name) => name.Trim().ToLowerInvariant();

    public static bool IsFileName(string name) => FileName().IsMatch(name);

    public static bool IsProtected(string name) =>
        Protected.Contains(name) || name.StartsWith("devicehaven", StringComparison.OrdinalIgnoreCase);

    /// <summary>The registry value that blocks one program.</summary>
    public static RegistryValue Value(string exe) =>
        new("SOFTWARE", RegistryPath + exe, "Debugger", "SZ", $"\"{AgentDirToken}DeviceHaven.Tray.exe\" --blocked");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _.()+\-]{0,95}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex FileName();
}
