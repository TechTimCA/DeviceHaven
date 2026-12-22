using System.Diagnostics;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent.Updates;

/// <summary>
/// Works out which apps somebody has open: a program running in a person's session from the folder the app is
/// installed in. An app whose folder isn't known counts as closed, so its update isn't held up forever.
/// </summary>
public static class OpenApps
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>The ids that are open. With <paramref name="close"/> they're closed first, and only the ones that wouldn't close come back.</summary>
    public static IReadOnlyList<string> Find(IReadOnlyList<AppUpdate> apps, bool close)
    {
        if (!OperatingSystem.IsWindows() || apps.Count == 0) return [];
        var installed = ReadInstalled();
        var open = new List<string>();
        var running = Process.GetProcesses();
        try
        {
            foreach (var app in apps)
            {
                var folders = installed.Where(i => SameApp(i.Name, app.Name)).Select(i => i.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (folders.Count == 0) continue;
                var mine = running.Where(p => PathOf(p) is { } path && folders.Any(f => path.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
                if (mine.Count == 0) continue;
                if (!close || !mine.Select(Stop).ToList().All(stopped => stopped)) open.Add(app.Id);
            }
        }
        finally { foreach (var p in running) p.Dispose(); }
        return open;
    }

    /// <summary>winget cuts long names short with "…", and the installed name often ends in a version.</summary>
    public static bool SameApp(string installed, string wingetName)
    {
        var name = wingetName.TrimEnd('…', ' ');
        return name.Length >= 3 && installed.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (installed.Length == name.Length || wingetName.EndsWith('…') || !char.IsLetterOrDigit(installed[name.Length]));
    }

    /// <summary>The app's own folder, from what its installer wrote down, or null when that's missing or shared with other programs.</summary>
    public static string? FolderOf(string? installLocation, string? displayIcon)
    {
        var folder = installLocation?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(folder) && displayIcon is not null)
        {
            var icon = displayIcon.Trim();
            icon = icon.StartsWith('"') ? icon[1..].Split('"')[0] : icon.Split(',')[0];
            var cut = icon.LastIndexOf('\\');
            folder = cut > 0 && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? icon[..cut] : null;
        }
        folder = folder?.Replace('/', '\\').TrimEnd('\\');
        if (folder is null || folder.Length < 4 || folder[1] != ':') return null;
        var parts = folder.Split('\\');
        if (parts.Length < 3 || parts[1].Equals("Windows", StringComparison.OrdinalIgnoreCase)) return null;
        string[] shared = ["Common Files", "Package Cache", "Programs", "Local", "Roaming", "Desktop", "Downloads", "Installer", "Temp"];
        return parts.Contains("Package Cache", StringComparer.OrdinalIgnoreCase) || shared.Contains(parts[^1], StringComparer.OrdinalIgnoreCase)
            || (parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase) && parts.Length < 5) ? null : folder;
    }

    private static List<(string Name, string Folder)> ReadInstalled()
    {
        var list = new List<(string, string)>();
        if (!OperatingSystem.IsWindows()) return list;
        void Read(RegistryKey? key)
        {
            using (key)
            {
                if (key is null || !OperatingSystem.IsWindows()) return;
                foreach (var name in key.GetSubKeyNames())
                {
                    using var app = key.OpenSubKey(name);
                    if (app?.GetValue("DisplayName") is string display && FolderOf(app.GetValue("InstallLocation") as string, app.GetValue("DisplayIcon") as string) is { } folder)
                        list.Add((display.Trim(), folder));
                }
            }
        }
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            Read(root.OpenSubKey(Uninstall));
        }
        foreach (var user in Registry.Users.GetSubKeyNames().Where(u => u.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !u.EndsWith("_Classes", StringComparison.Ordinal)))
            Read(Registry.Users.OpenSubKey($@"{user}\{Uninstall}"));
        return list;
    }

    private static string? PathOf(Process p)
    {
        // Session 0 is services: an updater running there isn't somebody using the app.
        try { return p.SessionId == 0 ? null : p.MainModule?.FileName; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    private static bool Stop(Process p)
    {
        try
        {
            p.Kill();
            return p.WaitForExit(10_000);
        }
        catch (InvalidOperationException) { return true; }   // already gone
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
