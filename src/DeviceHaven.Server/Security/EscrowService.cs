using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;

namespace DeviceHaven.Server.Security;

/// <summary>
/// BitLocker recovery keys and local admin passwords. They're encrypted with Data Protection
/// before they reach the database, and decrypted only when an admin asks to see one (which is audited).
/// </summary>
public sealed class EscrowService(Store store, IDataProtectionProvider protection, ILogger<EscrowService> log)
{
    private readonly IDataProtector _keys = protection.CreateProtector("DeviceHaven.RecoveryKeys.v1");
    private readonly IDataProtector _passwords = protection.CreateProtector("DeviceHaven.AdminPasswords.v1");

    public void SaveRecoveryKeys(Guid deviceId, IReadOnlyList<RecoveryKey> keys, string? hash)
    {
        var valid = keys.Where(k => RecoveryKeys.IsPassword(k.Password) && RecoveryKeys.IsProtectorId(k.ProtectorId)
                && k.Volume.Length is > 0 and <= 64 && !k.Volume.Any(char.IsControl))
            .DistinctBy(k => k.ProtectorId, StringComparer.OrdinalIgnoreCase).Take(32)
            .Select(k => (k with { ProtectorId = k.ProtectorId.ToUpperInvariant() }, _keys.Protect(k.Password))).ToList();
        store.SaveRecoveryKeys(deviceId, valid, hash);
        log.LogInformation("Saved {Count} BitLocker recovery key(s) for {Device}", valid.Count, deviceId);
    }

    public string? RevealRecoveryKey(Guid deviceId, string protectorId) =>
        store.GetRecoveryKeySecret(deviceId, protectorId.ToUpperInvariant()) is { } secret ? _keys.Unprotect(secret) : null;

    public bool StageAdminPassword(Guid deviceId, AdminPasswordEscrow escrow) =>
        escrow.Password.Length is >= 14 and <= 64 && !escrow.Password.Any(char.IsControl) && AdminPasswords.IsAccountName(escrow.Account)
        && store.StageAdminPassword(deviceId, escrow.RotationId, escrow.Account, _passwords.Protect(escrow.Password));

    public (string Account, string Password, DateTimeOffset SetAt)? RevealAdminPassword(Guid deviceId) =>
        store.GetCurrentAdminPassword(deviceId) is { } current ? (current.Account, _passwords.Unprotect(current.Secret), current.AppliedAt) : null;

    /// <summary>Queues new passwords for PCs that are due one. Called by the scheduler every 30 seconds.</summary>
    public int QueueDueRotations()
    {
        var queued = 0;
        foreach (var (deviceId, policy) in store.AdminRotationsDue())
            if (store.RequestAdminRotation(deviceId, policy, "admin passwords") is not null) queued++;
        return queued;
    }
}
