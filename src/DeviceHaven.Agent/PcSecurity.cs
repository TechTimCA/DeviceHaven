using System.Runtime.Versioning;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>BitLocker keys, group settings and the managed admin account: the parts that touch Windows security.</summary>
public interface IPcSecurity
{
    /// <summary>How often the group's settings are checked and put back if someone changed them.</summary>
    static readonly TimeSpan PolicyRecheck = TimeSpan.FromMinutes(15);

    IReadOnlyList<RecoveryKey> ReadRecoveryKeys();
    PolicyReport ApplyPolicy(PolicyPayload policy);

    /// <summary>Puts the PC's device policy on it and reports each setting. Null: this PC can't take device policies.</summary>
    DevicePolicyReport? ApplyDevicePolicy(DevicePolicyPayload policy) => null;

    /// <summary>Makes sure the account exists and is an administrator, and sets its password. Null when done, else what went wrong.</summary>
    string? SetAdminPassword(string account, string password);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPcSecurity(AgentStore store, ILogger<WindowsPcSecurity> log) : IPcSecurity
{
    private readonly PolicyEngine _policy = new(store, log);
    private readonly DevicePolicyEngine _devicePolicy = new(store, new WindowsPolicyHost(log), log);

    public IReadOnlyList<RecoveryKey> ReadRecoveryKeys() => BitLockerKeys.Read(log);
    public PolicyReport ApplyPolicy(PolicyPayload policy) => _policy.Apply(policy);
    public DevicePolicyReport? ApplyDevicePolicy(DevicePolicyPayload policy) => _devicePolicy.Apply(policy);
    public string? SetAdminPassword(string account, string password) => Interop.NetApi.SetAdminPassword(account, password);
}
