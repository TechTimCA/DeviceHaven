using System.Diagnostics;
using DeviceHaven.Agent;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace DeviceHaven.Server.Tests;

/// <summary>
/// Runs only where it may change the machine's own Group Policy: on Windows, as an administrator, with
/// DEVICEHAVEN_REAL_WINDOWS_TESTS=1 (set by CI on its throwaway Windows machine), never on someone's own PC.
/// </summary>
public sealed class RealWindowsFactAttribute : FactAttribute
{
    public RealWindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("DEVICEHAVEN_REAL_WINDOWS_TESTS") != "1")
            Skip = "Changes this machine's Group Policy: runs only in CI on Windows (DEVICEHAVEN_REAL_WINDOWS_TESTS=1).";
    }
}

/// <summary>Every policy setting on a real Windows: written, kept by Windows' own Group Policy, put back, and removed.</summary>
public sealed class RealWindowsPolicyTests : IDisposable
{
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private static DevicePolicyPayload Payload(string hash, IEnumerable<PolicySettingDef> defs) =>
        new(hash, defs.Select(d => new PolicySettingPayload(d.Id, d.Title, d.Values(d.Default))).ToList());

    [RealWindowsFact]
    public void Every_setting_lands_in_windows_survives_gpupdate_is_put_back_and_comes_off()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new AgentStore(_agentDir);
        var engine = new DevicePolicyEngine(store, new WindowsPolicyHost(NullLogger.Instance), NullLogger.Instance);
        var all = Payload("all", PolicySettings.All);
        var machineValues = all.Settings.SelectMany(s => s.Values).Where(v => !v.User).GroupBy(v => v.Id).Select(g => g.Last()).ToList();
        // As the agent does: keep each report, so the next run can tell a put-back from a first apply.
        DevicePolicyReport Apply(DevicePolicyPayload payload)
        {
            var r = engine.Apply(payload);
            store.Update(s => s.DevicePolicyResult = r);
            return r;
        }
        try
        {
            // 1. On: every setting applied.
            var report = Apply(all);
            Assert.All(report.Results, r => Assert.True(r.State == PolicyStates.Applied, $"{r.Id}: {r.State} {r.Detail}"));
            foreach (var v in machineValues) Assert.Equal(v.Data, Read(v));

            // 2. In local Group Policy: Windows itself puts a value back after it's deleted.
            var pol = PolFile.Read(File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "GroupPolicy", "Machine", "Registry.pol")));
            foreach (var v in machineValues) Assert.Contains(pol, e => e.Key.Equals(v.Key, StringComparison.OrdinalIgnoreCase) && e.ValueName.Equals(v.Name, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(PolFile.Read(File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "GroupPolicy", "User", "Registry.pol"))), e => e.ValueName == "ScreenSaveActive");
            var lockAfter = machineValues.Single(v => v.Name == "InactivityTimeoutSecs");
            Settle();
            using (var key = Registry.LocalMachine.OpenSubKey(lockAfter.Key, writable: true)) key!.DeleteValue(lockAfter.Name);
            GpUpdate();
            Assert.Equal(lockAfter.Data, Read(lockAfter));

            // 3. Changed on the PC: put back and reported.
            using (var key = Registry.LocalMachine.OpenSubKey(lockAfter.Key, writable: true)) key!.SetValue(lockAfter.Name, 0, RegistryValueKind.DWord);
            report = Apply(all);
            Assert.Equal(PolicyStates.Corrected, report.Results.Single(r => r.Id == "lock-after").State);
            Assert.Equal(lockAfter.Data, Read(lockAfter));

            // 4. Fewer settings: only those stay.
            report = Apply(Payload("power", PolicySettings.All.Where(d => d.Area == PolicySettings.Power)));
            Assert.All(report.Results, r => Assert.Equal(PolicyStates.Applied, r.State));
            Settle();
            Assert.Null(Read(lockAfter));
        }
        finally
        {
            // 5. Off: nothing of DeviceHaven's is left, in the registry or in local Group Policy.
            Apply(new DevicePolicyPayload("none", []));
        }
        Settle();
        Assert.Empty(machineValues.Where(v => Read(v) is not null).Select(v => $@"HKLM\{v.Key}\{v.Name} = {Read(v)}"));
        var left = PolFile.Read(File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "GroupPolicy", "Machine", "Registry.pol")));
        Assert.DoesNotContain(left, e => machineValues.Any(v => e.Key.Equals(v.Key, StringComparison.OrdinalIgnoreCase) && e.ValueName.Equals(v.Name, StringComparison.OrdinalIgnoreCase)));
        GpUpdate();
        // Named, so a value something else on the PC puts back (another policy, the image) is easy to find.
        Assert.Empty(machineValues.Where(v => Read(v) is not null).Select(v => $@"HKLM\{v.Key}\{v.Name} = {Read(v)}"));
    }

    private static string? Read(PolicyValue v)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Registry.LocalMachine.OpenSubKey(v.Key);
        return key?.GetValue(v.Name) switch
        {
            int i => unchecked((uint)i).ToString(System.Globalization.CultureInfo.InvariantCulture),
            string s => s,
            _ => null,
        };
    }

    /// <summary>Lets the agent's own background gpupdate finish, then applies policy again and waits for it.</summary>
    private static void Settle()
    {
        var until = DateTime.UtcNow.AddMinutes(3);
        while (Process.GetProcessesByName("gpupdate").Length > 0 && DateTime.UtcNow < until) Thread.Sleep(500);
        GpUpdate();
    }

    private static void GpUpdate()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "gpupdate.exe"), "/target:computer /force")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(180_000), "gpupdate took more than 3 minutes");
        Assert.True(p.ExitCode == 0, $"gpupdate failed ({p.ExitCode}): {output}");
    }
}
