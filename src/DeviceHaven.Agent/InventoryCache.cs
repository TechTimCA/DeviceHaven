using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// The last inventory the agent read, kept in memory so the DeviceHaven app's My PC
/// page can show it without reading Windows again.
/// </summary>
public static class InventoryCache
{
    private static InventorySnapshot? _latest;

    public static InventorySnapshot? Latest => Volatile.Read(ref _latest);

    public static void Set(InventorySnapshot snapshot) => Volatile.Write(ref _latest, snapshot);

    /// <summary>This PC as the app shows it (no app list, no admin details).</summary>
    public static PortalDevice? ForPortal() => Latest is { } s ? ForPortal(s) : null;

    public static PortalDevice ForPortal(InventorySnapshot s)
    {
        var firewall = s.Security is { } sec && (sec.FirewallDomain is not null || sec.FirewallPrivate is not null || sec.FirewallPublic is not null)
            ? sec.FirewallDomain != false && sec.FirewallPrivate != false && sec.FirewallPublic != false
            : s.Mac?.FirewallOn;
        return new PortalDevice(s.Manufacturer, s.Model, s.SerialNumber, s.OsName, s.OsVersion, s.OsBuild, s.LoggedOnUser,
            s.CpuCores, s.CpuName, s.TotalMemoryBytes, s.Disks, s.Batteries ?? [], s.Networks ?? [],
            s.DefenderRealTimeOn, s.Security?.DefenderSignatureAgeDays, firewall, s.Security?.SecureBoot, s.Security?.Tpm, s.CollectedAt, s.Mac);
    }
}
