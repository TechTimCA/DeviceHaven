using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceHaven.Shared;

/// <summary>
/// One registry value a policy setting puts on a PC. <see cref="User"/>: a per-user policy (HKCU, the PC's
/// User\Registry.pol), else a computer policy (HKLM, Machine\Registry.pol). <see cref="Type"/> is DWORD or SZ.
/// </summary>
public sealed record PolicyValue(bool User, string Key, string Name, string Type, string Data)
{
    public string Id => $"{(User ? "U" : "M")}|{Key}|{Name}".ToUpperInvariant();
}

/// <summary>One setting of a PC's policy, and the values that make it.</summary>
public sealed record PolicySettingPayload(string Id, string Title, IReadOnlyList<PolicyValue> Values);

/// <summary>Every policy setting a PC should have. Hash identifies the set, so an unchanged set isn't sent again.</summary>
public sealed record DevicePolicyPayload(string Hash, IReadOnlyList<PolicySettingPayload> Settings);

public static class PolicyStates
{
    /// <summary>Windows has the setting.</summary>
    public const string Applied = "applied";
    /// <summary>Something on the PC had changed it; the agent put it back.</summary>
    public const string Corrected = "corrected";
    /// <summary>Couldn't be put on the PC.</summary>
    public const string Failed = "failed";
}

/// <summary>How one setting stands on the PC.</summary>
public sealed record PolicySettingResult(string Id, string State, string? Detail = null);

/// <summary>What the agent found after putting the policy on the PC, setting by setting.</summary>
public sealed record DevicePolicyReport(string Hash, IReadOnlyList<PolicySettingResult> Results, DateTimeOffset At);

/// <summary>
/// The only registry values a policy may write: values under Windows' policy keys, which is what makes
/// Windows treat them as policy (greyed out, "managed by your organization"). Anything else is refused,
/// by the server when it builds a policy and again by the agent before it writes.
/// </summary>
public static partial class PolicyValueRules
{
    public const int MaxSettings = 250;
    public const int MaxValuesPerSetting = 40;   // a template setting with a list (allowed sites, extensions) writes one value per entry

    public static bool IsValid(PolicyValue v) =>
        v is not null
        && v.Key is { Length: > 0 and <= 255 } && KeyShape().IsMatch(v.Key) && IsPolicyKey(v.Key)
        && v.Name is { Length: > 0 and <= 128 } && !v.Name.Any(char.IsControl)
        && v.Type switch
        {
            "DWORD" => uint.TryParse(v.Data, NumberStyles.None, CultureInfo.InvariantCulture, out _),
            "SZ" => v.Data is { Length: <= 1024 } && !v.Data.Any(char.IsControl),
            _ => false,
        };

    /// <summary>A key under SOFTWARE\Policies or ...\CurrentVersion\Policies (HKLM or HKCU alike).</summary>
    public static bool IsPolicyKey(string key) =>
        key.StartsWith(@"SOFTWARE\Policies\", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\", StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(DevicePolicyPayload p) =>
        p.Hash is { Length: > 0 and <= 64 } && p.Settings.Count <= MaxSettings
        && p.Settings.All(s => s.Id is { Length: > 0 and <= 64 } && s.Values.Count is > 0 and <= MaxValuesPerSetting && s.Values.All(IsValid));

    [GeneratedRegex(@"^[A-Za-z0-9 _.\-{}()]+(\\[A-Za-z0-9 _.\-{}()]+)*$")]
    private static partial Regex KeyShape();
}
