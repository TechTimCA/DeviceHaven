using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>
/// Updates for installed packages with the distribution's own package manager. It keeps settings files people changed,
/// never answers questions, and never removes a package to make an update fit: that is left for someone to do by hand.
/// </summary>
public sealed class LinuxPackageManager(ILogger log)
{
    public const string Apt = "apt", Dnf = "dnf", Zypper = "zypper", Apk = "apk";

    private static readonly TimeSpan ScanTime = TimeSpan.FromMinutes(5), InstallTime = TimeSpan.FromMinutes(90);

    /// <summary>The package manager here, or null. dnf and zypper can both be installed as extras on Debian: apt goes first where dpkg is in charge.</summary>
    public static string? Find() =>
        LinuxFacts.Which("apt-get") is not null && File.Exists("/var/lib/dpkg/status") ? Apt
        : LinuxFacts.Which("zypper") is not null ? Zypper
        : LinuxFacts.Which("dnf") is not null || LinuxFacts.Which("yum") is not null ? Dnf
        : LinuxFacts.Which("apk") is not null ? Apk
        : null;

    /// <summary>Refreshes the package lists and says what's waiting. Throws with the reason when it can't.</summary>
    public IReadOnlyList<PackageUpdate> Scan() => List(refresh: true);

    private List<PackageUpdate> List(bool refresh)
    {
        switch (Find())
        {
            case Apt:
            {
                if (refresh)
                {
                    var update = Run("apt-get", ["-q", "-o", "DPkg::Lock::Timeout=120", "-o", "Acquire::Retries=2", "update"], ScanTime);
                    // One repository that fails (a Proxmox enterprise one without a subscription) doesn't stop the others.
                    if (update.Code != 0) log.LogWarning("apt-get update: {Reason}", LinuxPackages.Reason(update.Output, update.Error));
                }
                var plan = Run("apt-get", ["-s", "-q", "-o", "Debug::NoLocking=true", "dist-upgrade"], ScanTime);
                if (plan.Code != 0) throw new InvalidOperationException(LinuxPackages.Reason(plan.Output, plan.Error));
                return LinuxPackages.ParseApt(plan.Output);
            }
            case Dnf:
            {
                var dnf = DnfName();
                var check = Run(dnf, refresh ? ["-q", "--refresh", "check-update"] : ["-q", "check-update"], ScanTime);
                if (check.Code is not (0 or 100)) // yum and old dnf don't know --refresh
                    check = Run(dnf, ["-q", "check-update"], ScanTime);
                if (check.Code is not (0 or 100)) throw new InvalidOperationException(LinuxPackages.Reason(check.Output, check.Error));
                if (check.Code == 0) return [];
                var notices = Run(dnf, ["-q", "updateinfo", "list", "--security", "--updates"], ScanTime);
                if (notices.Code != 0) notices = Run(dnf, ["-q", "updateinfo", "list", "security"], ScanTime);
                var installed = LinuxPackages.ParseRpm(Run("rpm", ["-qa", "--qf", "%{NAME}\\t%{EPOCHNUM}:%{VERSION}-%{RELEASE}\\n"], ScanTime).Output);
                return LinuxPackages.ParseDnf(check.Output, notices.Code == 0 ? notices.Output : "", installed);
            }
            case Zypper:
            {
                if (refresh) Run("zypper", ["--non-interactive", "--quiet", "refresh"], ScanTime);
                var updates = Run("zypper", ["--non-interactive", "--quiet", "--no-refresh", "list-updates"], ScanTime);
                if (updates.Code != 0) throw new InvalidOperationException(LinuxPackages.Reason(updates.Output, updates.Error));
                var patch = Run("zypper", ["--non-interactive", "--no-refresh", "patch", "--category", "security", "--dry-run"], ScanTime);
                return LinuxPackages.ParseZypper(updates.Output, patch.Output);
            }
            case Apk:
            {
                if (refresh) Run("apk", ["update", "--quiet"], ScanTime);
                var versions = Run("apk", ["version", "-l", "<"], ScanTime);
                if (versions.Code != 0) throw new InvalidOperationException(LinuxPackages.Reason(versions.Output, versions.Error));
                return LinuxPackages.ParseApk(versions.Output);
            }
            default: return [];
        }
    }

    /// <summary>Updates these packages. One that would remove or break something is refused; the others still go ahead.</summary>
    public IReadOnlyList<ItemResult> Install(IReadOnlyList<string> names)
    {
        var manager = Find();
        if (manager is null) return names.Select(n => new ItemResult(n, false, "This computer has no package manager DeviceHaven knows.")).ToList();
        var good = names.Where(LinuxPackages.IsName).ToList();
        var waiting = List(refresh: false).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var results = names.Except(good).Select(n => new ItemResult(n, false, "Not a package name.")).ToList();
        results.AddRange(good.Where(n => !waiting.Contains(n)).Select(n => new ItemResult(n, true, "Already up to date")));
        var todo = good.Where(waiting.Contains).ToList();
        if (todo.Count == 0) return results;

        KeepRunning();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Upgrade(manager, todo) is { } reason)
        {
            foreach (var n in todo) reasons[n] = reason;
            if (todo.Count > 1 && LinuxPackages.OnePackagesFault(reason))
                foreach (var n in todo)
                {
                    if (Upgrade(manager, [n]) is { } own) reasons[n] = own; else reasons.Remove(n);
                }
        }
        // What the package manager still offers wasn't installed, whatever it said.
        HashSet<string> left;
        try { left = List(refresh: false).Select(p => p.Name).ToHashSet(StringComparer.Ordinal); }
        catch (InvalidOperationException ex)
        {
            log.LogWarning(ex, "Couldn't check the updates afterwards");
            left = reasons.Keys.ToHashSet(StringComparer.Ordinal);
        }
        results.AddRange(todo.Select(n => left.Contains(n)
            ? new ItemResult(n, false, reasons.GetValueOrDefault(n, "It's still waiting: the package manager held it back.")
                .Replace("Packages need to be removed but remove is disabled.", "It would remove other packages, so it was left alone. Update it by hand in Bash if that's fine.", StringComparison.Ordinal))
            : new ItemResult(n, true, "Installed")));
        return results;
    }

    /// <summary>Null when it worked, else why not.</summary>
    private string? Upgrade(string manager, IReadOnlyList<string> names)
    {
        log.LogInformation("Updating {Count} package(s) with {Manager}", names.Count, manager);
        var (code, output, error) = manager switch
        {
            Apt => Run("apt-get", ["-y", "-q", "--only-upgrade", "--no-remove", "-o", "DPkg::Lock::Timeout=600",
                "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", "install", .. names], InstallTime),
            Dnf => Run(DnfName(), ["-y", "-q", "upgrade", .. names], InstallTime),
            Zypper => Run("zypper", ["--non-interactive", "--quiet", "update", "--auto-agree-with-licenses", "--no-force-resolution", .. names], InstallTime),
            _ => Run("apk", ["upgrade", "--wait", "600", .. names], InstallTime),
        };
        // zypper: 102 asks for a restart and 103 for zypper itself to be started again. Both mean it worked.
        return code == 0 || (manager == Zypper && code is 102 or 103) ? null : LinuxPackages.Reason(output, error);
    }

    /// <summary>
    /// needrestart (Ubuntu) restarts services after a library update. Restarting this agent would stop the update
    /// half-way, so it's told to leave the agent alone. The agent uses the new library after its own next start.
    /// </summary>
    private void KeepRunning()
    {
        const string folder = "/etc/needrestart/conf.d";
        try
        {
            if (Directory.Exists(folder) && !File.Exists(LinuxSetup.NeedRestartRule))
                File.WriteAllText(LinuxSetup.NeedRestartRule, "# DeviceHaven installs updates: restarting its agent would stop them half-way.\n$nrconf{override_rc}{qr(^devicehaven-agent)} = 0;\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "Couldn't write the needrestart rule"); }
    }

    /// <summary>Whether the updates already installed need a restart to be used.</summary>
    public static bool RestartNeeded(DateTimeOffset bootTime)
    {
        if (File.Exists("/var/run/reboot-required") || File.Exists("/run/reboot-required")) return true;
        if (LinuxFacts.IsContainer()) return false;   // it uses its host's kernel
        if (LinuxFacts.ReadText("/proc/sys/kernel/osrelease") is { } running && NewKernel("/lib/modules", running, bootTime)) return true;
        if (LinuxFacts.Which("needs-restarting") is { } tool && LinuxFacts.Run(tool, ["-r"], 60_000).Output.Contains("Reboot is required", StringComparison.OrdinalIgnoreCase)) return true;
        return Find() == Zypper && Run("zypper", ["--non-interactive", "needs-rebooting"], TimeSpan.FromMinutes(1)).Code == 102;
    }

    /// <summary>A kernel installed since this computer started, or the running one's modules replaced (Alpine keeps only the newest).</summary>
    public static bool NewKernel(string modules, string running, DateTimeOffset bootTime)
    {
        try
        {
            if (!Directory.Exists(modules)) return false;
            var installed = Directory.GetDirectories(modules).Where(d => File.Exists(Path.Combine(d, "modules.dep"))).ToList();
            if (installed.Count == 0) return false;
            return installed.All(d => Path.GetFileName(d) != running)
                || installed.Any(d => Path.GetFileName(d) != running && File.GetLastWriteTimeUtc(Path.Combine(d, "modules.dep")) > bootTime.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string DnfName() => LinuxFacts.Which("dnf") is not null ? "dnf" : "yum";

    private static (int Code, string Output, string Error) Run(string tool, IEnumerable<string> args, TimeSpan timeout) =>
        LinuxFacts.Which(tool) is { } path
            ? LinuxFacts.Run(path, args, (int)timeout.TotalMilliseconds, new() { ["DEBIAN_FRONTEND"] = "noninteractive", ["APT_LISTCHANGES_FRONTEND"] = "none" })
            : (-1, "", $"{tool} isn't installed.");
}
