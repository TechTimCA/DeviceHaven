using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceHaven.Agent.Interop;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent.Updates;

/// <summary>
/// Talks to the Windows Update Agent built into Windows (the same engine
/// Settings → Windows Update uses), through its COM interface (late-bound, so it works in the natively compiled agent).
/// Only updates the admin approved are ever downloaded or installed.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateClient(ILogger log)
{
    private const string Software = "IsInstalled=0 and IsHidden=0 and Type='Software'";
    private const string Drivers = "IsInstalled=0 and IsHidden=0 and Type='Driver'";

    private static readonly Guid UpdateSessionClsid = new("4CB43D7F-7EEE-4906-8698-60DA1C38F2FE");
    private static readonly Guid UpdateCollectionClsid = new("13639463-00DB-4646-803D-528026140D88");

    public IReadOnlyList<WindowsUpdate> Search()
    {
        using var com = Com.Enter();
        using var session = CreateSession();
        using var searcher = session.CallObject("CreateUpdateSearcher");
        searcher.Set("Online", true);
        var list = Search(searcher, Software, driver: false);
        // A driver search that fails must not hide the security updates.
        try { list.AddRange(Search(searcher, Drivers, driver: true)); }
        catch (COMException ex) { log.LogWarning(ex, "Windows Update couldn't list drivers"); }
        return list;
    }

    private static List<WindowsUpdate> Search(Dispatch searcher, string criteria, bool driver)
    {
        using var result = searcher.CallObject("Search", criteria);
        using var updates = result.GetObject("Updates");

        var list = new List<WindowsUpdate>();
        var count = updates.Int("Count");
        for (var i = 0; i < count; i++)
        {
            using var u = updates.GetObject("Item", i);
            var kbs = Strings(u, "KBArticleIDs").Select(k => "KB" + k).ToList();

            var categories = new List<string>();
            using (var cats = u.GetObject("Categories"))
            {
                var n = cats.Int("Count");
                for (var c = 0; c < n; c++)
                {
                    using var cat = cats.GetObject("Item", c);
                    if (cat.Text("Name") is { } name) categories.Add(name);
                }
            }

            if (driver)
            {
                if (!categories.Any(c => c.Contains("Driver", StringComparison.OrdinalIgnoreCase))) categories.Add(DriverCategories.Drivers);
                string? kind = null;
                try { kind = u.Text("DriverClass"); } catch (COMException) { }
                if (string.Equals(kind, "Firmware", StringComparison.OrdinalIgnoreCase)) categories.Add(DriverCategories.Firmware);
            }

            long? size = null;
            try { size = Convert.ToInt64(u.Get("MaxDownloadSize"), CultureInfo.InvariantCulture); } catch (Exception ex) when (ex is COMException or FormatException or InvalidCastException) { }

            var rebootBehavior = 0;
            try { using var behavior = u.GetObject("InstallationBehavior"); rebootBehavior = behavior.Int("RebootBehavior"); }
            catch (COMException) { }

            using var identity = u.GetObject("Identity");
            var severity = u.Text("MsrcSeverity");
            list.Add(new WindowsUpdate(
                UpdateId: identity.Text("UpdateID") ?? "",
                Title: u.Text("Title") ?? "",
                Kb: kbs.FirstOrDefault(),
                Severity: string.IsNullOrWhiteSpace(severity) ? null : severity,
                Categories: categories,
                SizeBytes: size,
                MayRequireRestart: rebootBehavior != 0));
        }
        return list;
    }

    /// <summary>Downloads and installs the approved updates. Returns one result per update id asked for.</summary>
    public (IReadOnlyList<ItemResult> Results, bool RebootRequired) Install(IReadOnlyList<string> updateIds)
    {
        using var com = Com.Enter();
        using var session = CreateSession();
        using var searcher = session.CallObject("CreateUpdateSearcher");
        using var collection = Dispatch.Create(UpdateCollectionClsid);

        var wanted = new HashSet<string>(updateIds, StringComparer.OrdinalIgnoreCase);
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var criteria in new[] { Software, Drivers })
        {
            if (titles.Count == wanted.Count) break;   // found them all: no need to ask about drivers
            using var found = searcher.CallObject("Search", criteria);
            using var updates = found.GetObject("Updates");
            var count = updates.Int("Count");
            for (var i = 0; i < count; i++)
            {
                using var u = updates.GetObject("Item", i);
                using var identity = u.GetObject("Identity");
                var id = identity.Text("UpdateID") ?? "";
                if (!wanted.Contains(id)) continue;
                if (u.Get("EulaAccepted") is not true) u.Call("AcceptEula");
                collection.Call("Add", u);
                titles[id] = u.Text("Title") ?? id;
            }
        }

        var results = new List<ItemResult>();
        foreach (var id in wanted.Where(id => !titles.ContainsKey(id)))
            results.Add(new ItemResult(id, true, "Already installed or no longer needed"));
        if (collection.Int("Count") == 0) return (results, false);

        using (var downloader = session.CallObject("CreateUpdateDownloader"))
        {
            downloader.Set("Updates", collection);
            downloader.Call("Download");
        }

        using var installer = session.CallObject("CreateUpdateInstaller");
        installer.Set("Updates", collection);
        using var outcome = installer.CallObject("Install");

        var n = collection.Int("Count");
        for (var i = 0; i < n; i++)
        {
            using var u = collection.GetObject("Item", i);
            using var identity = u.GetObject("Identity");
            var id = identity.Text("UpdateID") ?? "";
            using var itemResult = outcome.CallObject("GetUpdateResult", i);
            var code = itemResult.Int("ResultCode");   // 2 = succeeded, 3 = succeeded with errors
            var error = 0;
            try { error = itemResult.Int("HResult"); } catch (Exception ex) when (ex is COMException or InvalidCastException or OverflowException) { }
            var why = error == 0 ? "" : $" (0x{error:X8})";   // the server explains the code in words
            results.Add(new ItemResult(id, code is 2 or 3, code switch
            {
                2 => "Installed",
                3 => "Installed with errors",
                4 => "Failed" + why,
                5 => "Cancelled" + why,
                _ => $"Result code {code}{why}",
            }));
        }
        var reboot = outcome.Get("RebootRequired") is true;
        log.LogInformation("Installed {Count} Windows update(s); restart needed: {Reboot}", n, reboot);
        return (results, reboot);
    }

    private static List<string> Strings(Dispatch owner, string name)
    {
        using var list = owner.GetObject(name);
        var n = list.Int("Count");
        var values = new List<string>(n);
        for (var i = 0; i < n; i++)
            if (list.Get("Item", i)?.ToString() is { } v) values.Add(v);
        return values;
    }

    /// <summary>Windows says a restart is waiting (from any update, not just ours).</summary>
    public static bool IsRebootPending()
    {
        using var lm = Registry.LocalMachine;
        return lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") is not null
            || lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") is not null;
    }

    /// <summary>
    /// The Windows versions Microsoft holds back from this PC because of a known problem with its hardware or apps.
    /// Windows' compatibility check writes them here; GStatus 2 means no hold is in effect.
    /// </summary>
    public static IReadOnlyList<VersionHold>? ReadHolds()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\TargetVersionUpgradeExperienceIndicators");
            if (root is null) return null;
            var holds = new List<VersionHold>();
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                var id = key?.GetValue("GatedBlockId") switch { string s => s, string[] many => string.Join(", ", many), int n => n.ToString(CultureInfo.InvariantCulture), _ => null };
                if (string.IsNullOrWhiteSpace(id) || id.Equals("None", StringComparison.OrdinalIgnoreCase) || id == "0") continue;
                if (Convert.ToString(key!.GetValue("GStatus"), CultureInfo.InvariantCulture) == "2") continue;
                holds.Add(new VersionHold(name, id.Length > 100 ? id[..100] : id));
            }
            return holds.Count == 0 ? null : holds;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static Dispatch CreateSession()
    {
        var session = Dispatch.Create(UpdateSessionClsid);
        session.Set("ClientApplicationID", "DeviceHaven");
        return session;
    }
}
