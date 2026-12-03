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
}

/// <summary>
/// Driver, BIOS and firmware updates with the PC maker's own tool. The tool is installed with winget the
/// first time it's needed. BitLocker is suspended for one restart by Dell's tool; HP and Lenovo handle it themselves.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VendorUpdates(IUpdateService updates, AgentStore store, ILogger<VendorUpdates> log) : IVendorUpdates
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(90);

    public async Task<DriverTools.Outcome> RunAsync(DriverUpdatePayload what, CancellationToken ct)
    {
        var manufacturer = ReadManufacturer();
        var maker = DriverTools.MakerOf(manufacturer);
        if (DriverTools.ToolFor(maker) is not { } tool)
            return new(false, false, false, $"Only Dell, HP and Lenovo PCs have a maker's update tool ({manufacturer ?? "unknown maker"}). Windows Update still offers their drivers.");

        var exe = Find(tool);
        if (exe is null)
        {
            log.LogInformation("Installing {Tool} with winget", tool.Name);
            var installed = await updates.InstallPackagesAsync([tool.Winget], ct).ConfigureAwait(false);
            exe = Find(tool);
            if (exe is null)
                return new(false, false, false, $"Couldn't install {tool.Name}: {installed.FirstOrDefault()?.Message ?? "winget didn't find it"}. Install it on this PC, then try again.");
        }

        var work = Path.Combine(store.DataDirectory, "vendor-updates");
        Directory.CreateDirectory(work);
        var args = DriverTools.Arguments(maker, what, work);
        log.LogInformation("Running {Tool}: {Args}", exe, string.Join(' ', args));
        var (code, output) = await RunAsync(exe, args, ct).ConfigureAwait(false);
        var outcome = DriverTools.Explain(maker, code);
        if (!outcome.Success)
            log.LogWarning("{Tool} exit code {Code}: {Tail}", tool.Name, code, string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(5)));
        return outcome with { Message = $"{tool.Name}: {outcome.Message}" };
    }

    private static string? ReadManufacturer()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return key?.GetValue("SystemManufacturer") as string;
    }

    private static string? Find(DriverTools.Tool tool) =>
        tool.Paths.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);

    private static async Task<(int Code, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{Path.GetFileName(file)} didn't start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            return (-1, "Timed out after 90 minutes");
        }
        string output;
        try { output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)); }
        catch (OperationCanceledException) { output = ""; }
        return (process.ExitCode, output);
    }
}
