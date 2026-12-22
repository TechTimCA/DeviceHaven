using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Updates;

/// <summary>Finds and installs app and Windows updates. Swapped for a fake in tests.</summary>
public interface IUpdateService
{
    Task<UpdateReport> ScanAsync(CancellationToken ct);
    Task<IReadOnlyList<ItemResult>> InstallAppsAsync(IReadOnlyList<string> ids, CancellationToken ct);
    /// <summary>Which of these apps somebody has open. With <paramref name="close"/> they're closed, and only the ones that wouldn't close come back.</summary>
    IReadOnlyList<string> FindOpen(IReadOnlyList<AppUpdate> apps, bool close) => [];
    Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallWindowsAsync(IReadOnlyList<string> updateIds, CancellationToken ct);

    /// <summary>Updates Linux packages with the distribution's package manager.</summary>
    Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallLinuxAsync(IReadOnlyList<string> names, CancellationToken ct) =>
        Task.FromResult<(IReadOnlyList<ItemResult>, bool)>((names.Select(n => new ItemResult(n, false, "This computer isn't running Linux.")).ToList(), false));

    /// <summary>Installs apps that aren't on the PC yet (winget install).</summary>
    Task<IReadOnlyList<ItemResult>> InstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct);

    Task<IReadOnlyList<ItemResult>> UninstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct);
}

public sealed class UpdateService(ILogger<UpdateService> log, AgentStore? store = null) : IUpdateService
{
    private readonly WingetClient _winget = new(log);

    public async Task<UpdateReport> ScanAsync(CancellationToken ct)
    {
        IReadOnlyList<AppUpdate> apps = [];
        IReadOnlyList<WindowsUpdate> windows = [];
        string? appError = null, windowsError = null;
        var reboot = false;
        IReadOnlyList<VersionHold>? holds = null;

        if (OperatingSystem.IsLinux()) return await Task.Run(ScanLinux, ct).ConfigureAwait(false);
        // Mac updates arrive in a later step.
        if (!OperatingSystem.IsWindows()) return new UpdateReport(apps, windows, DateTimeOffset.UtcNow, false);
        try { apps = await _winget.ListUpgradesAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            appError = $"App updates: {ex.Message}";
            log.LogWarning(ex, "App update scan failed");
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                // The Windows Update Agent is slow and blocking; keep it off the check-in path.
                windows = await Task.Run(() => OperatingSystem.IsWindows() ? new WindowsUpdateClient(log).Search() : [], ct).ConfigureAwait(false);
                reboot = WindowsUpdateClient.IsRebootPending();
                holds = WindowsUpdateClient.ReadHolds();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                windowsError = $"Windows Update: {ex.Message}";
                log.LogWarning(ex, "Windows Update scan failed");
            }
            if (store is not null)
            {
                try { windows = [.. windows, .. (await VendorTool.ListAsync(store.DataDirectory, fresh: false, ct).ConfigureAwait(false)).Select(i => i.ToUpdate())]; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    windowsError = $"{windowsError} {ex.Message}".Trim();
                    log.LogWarning(ex, "The PC maker's update tool couldn't list updates");
                }
            }
        }
        else
        {
            windowsError = "Windows Update: not available on this operating system.";
        }

        return new UpdateReport(apps, windows, DateTimeOffset.UtcNow, reboot, appError, windowsError, holds);
    }

    private static DateTimeOffset Boot => SystemActions.LastStart();

    private UpdateReport ScanLinux()
    {
        IReadOnlyList<PackageUpdate> packages = [];
        string? error = null;
        try { packages = new Linux.LinuxPackageManager(log).Scan(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error = $"Packages: {ex.Message}";
            log.LogWarning(ex, "Package update scan failed");
        }
        return new UpdateReport([], [], DateTimeOffset.UtcNow, Linux.LinuxPackageManager.RestartNeeded(Boot), error, Packages: packages);
    }

    public Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallLinuxAsync(IReadOnlyList<string> names, CancellationToken ct) => Task.Run(() =>
        (new Linux.LinuxPackageManager(log).Install(names), Linux.LinuxPackageManager.RestartNeeded(Boot)), ct);

    public Task<IReadOnlyList<ItemResult>> InstallAppsAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        EachAsync(ids, _winget.UpgradeAsync, ct);

    public IReadOnlyList<string> FindOpen(IReadOnlyList<AppUpdate> apps, bool close) => OpenApps.Find(apps, close);

    public Task<IReadOnlyList<ItemResult>> InstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        EachAsync(ids, _winget.InstallAsync, ct);

    public Task<IReadOnlyList<ItemResult>> UninstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        EachAsync(ids, _winget.UninstallAsync, ct);

    private static async Task<IReadOnlyList<ItemResult>> EachAsync(
        IReadOnlyList<string> ids, Func<string, CancellationToken, Task<ItemResult>> action, CancellationToken ct)
    {
        var results = new List<ItemResult>();
        foreach (var id in ids)
        {
            try { results.Add(await action(id, ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { results.Add(new ItemResult(id, false, ex.Message)); }
        }
        return results;
    }

    public async Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallWindowsAsync(IReadOnlyList<string> updateIds, CancellationToken ct)
    {
        var maker = updateIds.Where(DriverTools.IsVendorKey).ToList();
        if (maker.Count == 0 || store is null || !OperatingSystem.IsWindows()) return await WindowsUpdateAsync(updateIds, ct).ConfigureAwait(false);
        var results = new List<ItemResult>();
        var reboot = false;
        var windows = updateIds.Except(maker).ToList();
        if (windows.Count > 0)
        {
            var (fromWindows, restart) = await WindowsUpdateAsync(windows, ct).ConfigureAwait(false);
            results.AddRange(fromWindows);
            reboot = restart;
        }
        try
        {
            var (made, needsRestart) = await VendorTool.InstallAsync(store.DataDirectory, maker, ct).ConfigureAwait(false);
            results.AddRange(made);
            reboot |= needsRestart;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { results.AddRange(maker.Select(k => new ItemResult(k, false, ex.Message))); }
        return (results, reboot);
    }

    private Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> WindowsUpdateAsync(IReadOnlyList<string> updateIds, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<(IReadOnlyList<ItemResult>, bool)>(
                (updateIds.Select(id => new ItemResult(id, false, "Windows Update is not available here.")).ToList(), false));
        return Task.Run(() => OperatingSystem.IsWindows()
            ? new WindowsUpdateClient(log).Install(updateIds)
            : ((IReadOnlyList<ItemResult>)[], false), ct);
    }
}
