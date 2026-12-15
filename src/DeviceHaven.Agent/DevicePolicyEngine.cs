using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>A registry to read and write policy values in: the computer's (HKLM) or one signed-in person's (HKCU).</summary>
public interface IPolicyRegistry : IDisposable
{
    string Name { get; }
    /// <summary>The value's type (DWORD or SZ, or another type's name) and data, or null when it isn't there.</summary>
    (string Type, string Data)? Read(string key, string name);
    void Write(PolicyValue value);
    void Delete(string key, string name);
}

/// <summary>The parts of Windows the policy engine works with, so the engine itself can be tested anywhere.</summary>
public interface IPolicyHost
{
    IPolicyRegistry OpenMachine();
    /// <summary>The settings of everyone signed in now.</summary>
    IReadOnlyList<IPolicyRegistry> OpenUsers();
    /// <summary>Makes DeviceHaven's entries in Machine or User\Registry.pol exactly these. True when the file changed.</summary>
    bool UpdateGroupPolicy(bool machine, IReadOnlyList<PolEntry> ours, ISet<string> previouslyOurs);
    /// <summary>Asks Windows to apply the computer's policy now (gpupdate).</summary>
    void RefreshGroupPolicy();
}

/// <summary>
/// Puts a PC's device policy on it and proves it's there. Every value goes into the PC's local Group Policy
/// (so Windows treats it as policy: greyed out, in gpresult, reapplied by Windows itself) and straight into
/// the registry (so it works now, without waiting for a refresh or a sign-in). Then each value is read back.
/// Run again every few minutes: anything changed on the PC is put back and reported as corrected.
/// Values DeviceHaven wrote that are no longer wanted are removed, so the PC goes back to normal.
/// </summary>
public sealed class DevicePolicyEngine(AgentStore store, IPolicyHost host, ILogger log)
{
    public const string RefusedText = "The server sent a value that isn't a Windows policy, so the agent refused it.";
    public const string CorrectedText = "Something on this PC had changed it. DeviceHaven put it back.";
    public const string AtSignInText = "Takes effect when someone signs in.";

    public DevicePolicyReport Apply(DevicePolicyPayload payload)
    {
        var state = store.ReadState();
        var recheck = state.DevicePolicyResult is { } last && last.Hash == payload.Hash;
        var before = recheck ? state.DevicePolicyResult!.Results.ToDictionary(r => r.Id, r => r.State, StringComparer.Ordinal) : [];

        var results = new Dictionary<string, PolicySettingResult>(StringComparer.Ordinal);
        var settings = new List<PolicySettingPayload>();
        foreach (var s in payload.Settings.Take(PolicyValueRules.MaxSettings))
        {
            if (s.Values.Count is 0 or > PolicyValueRules.MaxValuesPerSetting || !s.Values.All(PolicyValueRules.IsValid))
                results[s.Id] = new PolicySettingResult(s.Id, PolicyStates.Failed, RefusedText);
            else settings.Add(s);
        }
        // Two settings may share a value (both deadlines set SetComplianceDeadline): one write each.
        var values = settings.SelectMany(s => s.Values).GroupBy(v => v.Id, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        var wanted = values.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);

        // 1. Local Group Policy.
        string? gpoProblem = null;
        var refresh = false;
        try
        {
            var machine = values.Where(v => !v.User).Select(ToPol).ToList();
            var user = values.Where(v => v.User).Select(ToPol).ToList();
            refresh |= host.UpdateGroupPolicy(true, machine, state.DevicePolicyGpoMachine.ToHashSet(StringComparer.OrdinalIgnoreCase));
            refresh |= host.UpdateGroupPolicy(false, user, state.DevicePolicyGpoUser.ToHashSet(StringComparer.OrdinalIgnoreCase));
            store.Update(s =>
            {
                s.DevicePolicyGpoMachine = machine.Select(e => e.Id).ToList();
                s.DevicePolicyGpoUser = user.Select(e => e.Id).ToList();
            });
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidDataException)
        {
            gpoProblem = $"The PC's local Group Policy couldn't be written: {ex.Message}";
            log.LogError(ex, "Couldn't write local Group Policy for the device policy");
        }

        // 2. The registry, now; then read back.
        var rewritten = new HashSet<string>(StringComparer.Ordinal);
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        var users = SafeOpenUsers();
        try
        {
            using var machine = host.OpenMachine();
            foreach (var v in values)
            {
                IReadOnlyList<IPolicyRegistry> where = v.User ? users : [machine];
                foreach (var reg in where)
                {
                    try
                    {
                        if (Matches(reg.Read(v.Key, v.Name), v)) continue;
                        reg.Write(v);
                        rewritten.Add(v.Id);
                        if (!Matches(reg.Read(v.Key, v.Name), v))
                            problems.TryAdd(v.Id, "Windows didn't keep the value. Something else on this PC may be setting it.");
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
                    {
                        problems.TryAdd(v.Id, $"Couldn't set {v.Name}: {ex.Message}");
                    }
                }
            }

            // 3. What DeviceHaven wrote before and no longer wants comes off.
            foreach (var id in state.DevicePolicyLive.Where(id => !wanted.Contains(id)))
            {
                if (Split(id) is not { } gone) continue;
                IReadOnlyList<IPolicyRegistry> where = gone.User ? users : [machine];
                foreach (var reg in where)
                {
                    try { reg.Delete(gone.Key, gone.Name); refresh = true; }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException)
                    {
                        log.LogWarning(ex, "Couldn't remove {Value} from {Registry}", gone.Name, reg.Name);
                    }
                }
            }
        }
        finally
        {
            foreach (var u in users) u.Dispose();
        }
        store.Update(s => s.DevicePolicyLive = [.. wanted]);
        if (refresh || rewritten.Count > 0) host.RefreshGroupPolicy();

        // 4. Setting by setting.
        foreach (var s in settings)
        {
            var problem = gpoProblem ?? s.Values.Select(v => problems.GetValueOrDefault(v.Id)).FirstOrDefault(p => p is not null);
            results[s.Id] = problem is not null
                ? new PolicySettingResult(s.Id, PolicyStates.Failed, problem)
                : before.TryGetValue(s.Id, out var was) && was != PolicyStates.Failed && s.Values.Any(v => rewritten.Contains(v.Id))
                    ? new PolicySettingResult(s.Id, PolicyStates.Corrected, CorrectedText)
                    : new PolicySettingResult(s.Id, PolicyStates.Applied, users.Count == 0 && s.Values.All(v => v.User) ? AtSignInText : null);
        }

        var ordered = payload.Settings.Select(s => results.GetValueOrDefault(s.Id)).OfType<PolicySettingResult>().ToList();
        var failed = ordered.Count(r => r.State == PolicyStates.Failed);
        var corrected = ordered.Count(r => r.State == PolicyStates.Corrected);
        if (failed > 0) log.LogWarning("Device policy: {Failed} setting(s) couldn't be applied", failed);
        if (corrected > 0) log.LogWarning("Device policy: {Count} setting(s) had been changed on this PC and were put back", corrected);
        return new DevicePolicyReport(payload.Hash, ordered, DateTimeOffset.UtcNow);
    }

    /// <summary>True when the report has news for the server: anything different from last time, or anything put back.</summary>
    public static bool IsNews(DevicePolicyReport? previous, DevicePolicyReport report) =>
        previous is null || previous.Hash != report.Hash || report.Results.Any(r => r.State == PolicyStates.Corrected)
        || !previous.Results.SequenceEqual(report.Results);

    private IReadOnlyList<IPolicyRegistry> SafeOpenUsers()
    {
        try { return host.OpenUsers(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.LogWarning(ex, "Couldn't open the signed-in people's settings");
            return [];
        }
    }

    private static bool Matches((string Type, string Data)? current, PolicyValue v) =>
        current is { } c && c.Type == v.Type && string.Equals(c.Data, v.Data, StringComparison.Ordinal);

    internal static PolEntry ToPol(PolicyValue v) => v.Type == "DWORD"
        ? new PolEntry(v.Key, v.Name, PolEntry.RegDword, BitConverter.GetBytes(uint.Parse(v.Data, CultureInfo.InvariantCulture)))
        : new PolEntry(v.Key, v.Name, PolEntry.RegSz, Encoding.Unicode.GetBytes(v.Data + "\0"));

    /// <summary>"M|KEY|NAME" back into its parts (keys never hold a |).</summary>
    internal static (bool User, string Key, string Name)? Split(string id)
    {
        if (id.Length < 5 || id[1] != '|' || id[0] is not ('M' or 'U')) return null;
        var bar = id.IndexOf('|', 2);
        return bar < 0 ? null : (id[0] == 'U', id[2..bar], id[(bar + 1)..]);
    }
}

/// <summary>The real registry and local Group Policy.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsPolicyHost(ILogger log) : IPolicyHost
{
    private readonly LocalGpo _gpo = new(log);

    public IPolicyRegistry OpenMachine() => new WindowsRegistry("computer", RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64));

    public IReadOnlyList<IPolicyRegistry> OpenUsers()
    {
        var list = new List<IPolicyRegistry>();
        using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        foreach (var sid in users.GetSubKeyNames().Where(n => UserSid().IsMatch(n)))
        {
            try
            {
                if (users.OpenSubKey(sid, writable: true) is { } key) list.Add(new WindowsRegistry(sid, key));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { log.LogDebug(ex, "Can't open {Sid}", sid); }
        }
        return list;
    }

    public bool UpdateGroupPolicy(bool machine, IReadOnlyList<PolEntry> ours, ISet<string> previouslyOurs) => _gpo.Update(machine, ours, previouslyOurs);

    public void RefreshGroupPolicy() => _gpo.Refresh();

    [GeneratedRegex(@"^S-1-5-21-[\d-]+$")]
    private static partial Regex UserSid();

    private sealed class WindowsRegistry(string name, RegistryKey root) : IPolicyRegistry
    {
        public string Name => name;

        public (string Type, string Data)? Read(string key, string valueName)
        {
            using var k = root.OpenSubKey(key);
            if (k?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value) return null;
            return k.GetValueKind(valueName) switch
            {
                RegistryValueKind.DWord => ("DWORD", unchecked((uint)(int)value).ToString(CultureInfo.InvariantCulture)),
                RegistryValueKind.String => ("SZ", (string)value),
                var other => (other.ToString(), Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
            };
        }

        public void Write(PolicyValue v)
        {
            using var k = root.CreateSubKey(v.Key, writable: true);
            if (v.Type == "DWORD") k.SetValue(v.Name, unchecked((int)uint.Parse(v.Data, CultureInfo.InvariantCulture)), RegistryValueKind.DWord);
            else k.SetValue(v.Name, v.Data, RegistryValueKind.String);
        }

        public void Delete(string key, string valueName)
        {
            using var k = root.OpenSubKey(key, writable: true);
            k?.DeleteValue(valueName, throwOnMissingValue: false);
        }

        public void Dispose() => root.Dispose();
    }
}
