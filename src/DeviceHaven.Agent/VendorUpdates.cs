using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using DeviceHaven.Agent.Updates;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

public interface IVendorUpdates
{
    Task<DriverTools.Outcome> RunAsync(DriverUpdatePayload what, CancellationToken ct);

    /// <summary>Installs the maker's tool if it isn't there, so scans list its updates. Installs no updates.</summary>
    Task<DriverTools.Outcome> PrepareAsync(CancellationToken ct);
}

/// <summary>
/// Driver, BIOS and firmware updates with the PC maker's own tool. The tool is installed with winget the
/// first time it's needed. BitLocker is suspended for one restart by Dell's tool; HP and Lenovo handle it themselves.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VendorUpdates(IUpdateService updates, AgentStore store, ILogger<VendorUpdates> log) : IVendorUpdates
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(90);

    public async Task<DriverTools.Outcome> PrepareAsync(CancellationToken ct)
    {
        VendorTool.ForgetScan();
        if (DriverTools.MakerOf(VendorTool.ReadManufacturer()) == DriverTools.Maker.Lenovo)
            return new(false, false, false, "Lenovo System Update can't list its updates, only install them. Windows Update's Lenovo drivers are listed as usual.");
        var (_, _, problem) = await FindOrInstallAsync(ct).ConfigureAwait(false);
        return problem ?? new(true, false, false, "The maker's update tool is ready");
    }

    private async Task<(DriverTools.Tool? Tool, string? Exe, DriverTools.Outcome? Problem)> FindOrInstallAsync(CancellationToken ct)
    {
        var manufacturer = VendorTool.ReadManufacturer();
        if (DriverTools.ToolFor(DriverTools.MakerOf(manufacturer)) is not { } tool)
            return (null, null, new(false, false, false, $"Only Dell, HP and Lenovo PCs have a maker's update tool ({manufacturer ?? "unknown maker"}). Windows Update still offers their drivers."));

        var exe = VendorTool.Find(tool);
        if (exe is null)
        {
            log.LogInformation("Installing {Tool} with winget", tool.Name);
            var installed = await updates.InstallPackagesAsync([tool.Winget], ct).ConfigureAwait(false);
            exe = VendorTool.Find(tool);
            if (exe is null)
                return (tool, null, new(false, false, false, $"Couldn't install {tool.Name}: {installed.FirstOrDefault()?.Message ?? "winget didn't find it"}. Install it on this PC, then try again."));
        }
        return (tool, exe, null);
    }

    public async Task<DriverTools.Outcome> RunAsync(DriverUpdatePayload what, CancellationToken ct)
    {
        var (tool, exe, problem) = await FindOrInstallAsync(ct).ConfigureAwait(false);
        if (problem is not null) return problem;
        var maker = tool!.Maker;

        var work = Path.Combine(store.DataDirectory, "vendor-updates");
        Directory.CreateDirectory(work);
        var args = DriverTools.Arguments(maker, what, work);
        log.LogInformation("Running {Tool}: {Args}", exe!, string.Join(' ', args));
        var (code, output) = await VendorTool.RunAsync(exe!, args, Limit, ct).ConfigureAwait(false);
        VendorTool.ForgetScan();
        var outcome = DriverTools.Explain(maker, code);
        if (!outcome.Success)
            log.LogWarning("{Tool} exit code {Code}: {Tail}", tool.Name, code, string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(5)));
        return outcome with { Message = $"{tool.Name}: {outcome.Message}" };
    }

}

/// <summary>Finds and runs the PC maker's update tool: listing what it offers, and installing the ones that were approved.</summary>
[SupportedOSPlatform("windows")]
internal static class VendorTool
{
    private static readonly TimeSpan ScanLimit = TimeSpan.FromMinutes(15), InstallLimit = TimeSpan.FromMinutes(60);

    // The tools take minutes to look, and makers release rarely: look twice a day at most, or after an install.
    private static readonly TimeSpan KeepScan = TimeSpan.FromHours(11);
    private static (DateTimeOffset At, IReadOnlyList<DriverTools.Item> Items)? _last;

    public static void ForgetScan() => _last = null;

    /// <summary>What the maker's tool offers, or nothing when it isn't installed or can't list.</summary>
    public static async Task<IReadOnlyList<DriverTools.Item>> ListAsync(string dataDirectory, bool fresh, CancellationToken ct)
    {
        if (!fresh && _last is { } last && DateTimeOffset.UtcNow - last.At < KeepScan) return last.Items;
        var maker = DriverTools.MakerOf(ReadManufacturer());
        if (!DriverTools.CanList(maker) || DriverTools.ToolFor(maker) is not { } tool || Find(tool) is not { } exe) return [];
        var work = CleanFolder(dataDirectory, "scan");
        var (code, _) = await RunAsync(exe, DriverTools.ListArguments(maker, work), ScanLimit, ct).ConfigureAwait(false);
        IReadOnlyList<DriverTools.Item> items;
        if (maker == DriverTools.Maker.Dell)
        {
            var report = Directory.EnumerateFiles(work, "*.xml", SearchOption.AllDirectories).FirstOrDefault();
            if (report is null && code != 500) throw new InvalidOperationException($"{tool.Name}: {DriverTools.Explain(maker, code).Message}.");
            items = report is null ? [] : DriverTools.ReadDellReport(await File.ReadAllTextAsync(report, ct).ConfigureAwait(false));
        }
        else
        {
            var reports = Directory.EnumerateFiles(work, "*.json", SearchOption.AllDirectories).ToList();
            if (reports.Count == 0 && code is not (0 or 256 or 257)) throw new InvalidOperationException($"{tool.Name}: {DriverTools.Explain(maker, code).Message}.");
            var all = new List<DriverTools.Item>();
            foreach (var file in reports)
                all.AddRange(DriverTools.ReadHpReport(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)));
            items = all.DistinctBy(i => i.Key).ToList();
        }
        _last = (DateTimeOffset.UtcNow, items);
        return items;
    }

    /// <summary>Installs the approved items. BIOS and firmware need mains power, and never restart the PC by themselves.</summary>
    public static async Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallAsync(string dataDirectory, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var results = new List<ItemResult>();
        var reboot = false;
        var maker = DriverTools.MakerOf(ReadManufacturer());
        if (DriverTools.ToolFor(maker) is not { } tool || Find(tool) is not { } exe)
            return (keys.Select(k => new ItemResult(k, false, "The PC maker's update tool isn't installed any more.")).ToList(), false);
        // Look again first: only what's still offered, exactly as it was approved, is installed.
        var offered = (await ListAsync(dataDirectory, fresh: true, ct).ConfigureAwait(false)).ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var key in keys)
            {
                if (!offered.TryGetValue(key, out var item)) { results.Add(new ItemResult(key, true, "Already installed, or replaced by a newer version")); continue; }
                if (item.IsFirmware && OnBattery()) { results.Add(new ItemResult(key, false, "The PC is on battery. BIOS and firmware install only on mains power")); continue; }
                var work = CleanFolder(dataDirectory, "install");
                IReadOnlyList<string> args = item.InstallArguments;
                if (maker == DriverTools.Maker.Hp)
                {
                    if (item.Kind == "BIOS") await SuspendBitLockerAsync(ct).ConfigureAwait(false);
                    var list = Path.Combine(work, "softpaqs.txt");
                    await File.WriteAllTextAsync(list, item.HpNumber + "\r\n", ct).ConfigureAwait(false);
                    args = DriverTools.HpInstallArguments(list, work);
                }
                var (code, _) = await RunAsync(exe, args, InstallLimit, ct).ConfigureAwait(false);
                var outcome = DriverTools.Explain(maker, code);
                reboot |= outcome is { Success: true, RestartNeeded: true };
                results.Add(new ItemResult(key, outcome.Success, outcome.Success ? "Installed" : outcome.Message));
            }
        }
        finally { ForgetScan(); }
        return (results, reboot);
    }

    /// <summary>A BIOS update changes what BitLocker measures: without this, the next start would ask for the recovery key.</summary>
    private static Task SuspendBitLockerAsync(CancellationToken ct) => RunAsync(Path.Combine(Environment.SystemDirectory, "manage-bde.exe"),
        ["-protectors", "-disable", Environment.GetEnvironmentVariable("SystemDrive") ?? "C:", "-RebootCount", "1"], TimeSpan.FromMinutes(1), ct);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PowerStatus { public byte AcLine, BatteryFlag, BatteryPercent, SystemStatus; public int LifeTime, FullLifeTime; }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetSystemPowerStatus(out PowerStatus status);

    private static bool OnBattery() => GetSystemPowerStatus(out var s) != 0 && s.AcLine == 0;

    private static string CleanFolder(string dataDirectory, string name)
    {
        var folder = Path.Combine(dataDirectory, "vendor-updates", name);
        if (Directory.Exists(folder)) try { Directory.Delete(folder, true); } catch (IOException) { }
        Directory.CreateDirectory(folder);
        return folder;
    }

    public static string? ReadManufacturer()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return key?.GetValue("SystemManufacturer") as string;
    }

    public static string? Find(DriverTools.Tool tool) =>
        tool.Paths.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);

    public static async Task<(int Code, string Output)> RunAsync(string file, IReadOnlyList<string> args, TimeSpan time, CancellationToken ct)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{Path.GetFileName(file)} didn't start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(time);
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            return (-1, "Timed out");
        }
        string output;
        try { output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)); }
        catch (OperationCanceledException) { output = ""; }
        return (process.ExitCode, output);
    }
}
