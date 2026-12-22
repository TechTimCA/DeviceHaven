using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>A PC an update is for, and where it is with it: waiting, installing, installed or failed.</summary>
public sealed record DriverPc(Guid Id, string Hostname, string Status, string? Model);

/// <summary>A driver, BIOS or firmware update. <see cref="Kind"/> is Driver, BIOS or Firmware; <see cref="Source"/> who offers it.</summary>
public sealed record DriverUpdate(QualityUpdate Update, string Kind, string Source, string? Urgency, IReadOnlyList<DriverPc> Pcs);

/// <summary>A Dell, HP or Lenovo PC, and whether its maker's tool is there to list BIOS and firmware updates.</summary>
public sealed record MakerPc(Guid Id, string Hostname, string Maker, string Tool, bool HasTool, bool CanList);

public sealed record DriverUpdatesView(IReadOnlyList<RingSummary> Rings, IReadOnlyList<DriverUpdate> Updates, IReadOnlyList<MakerPc> MakerPcs);

/// <summary>Updates, Drivers and firmware: Windows Update's drivers and the PC makers' own updates in one list.</summary>
public sealed partial class Store
{
    public DriverUpdatesView ListDriverUpdates()
    {
        var view = ListWindowsUpdates(f => IsDriver(f.Categories));
        var (_, pcs, devices, _, _) = ReadQuality();
        var facts = ListDeviceFacts().ToDictionary(f => f.Id);
        var list = view.Updates.Select(u => new DriverUpdate(u,
            u.Categories.Contains(DriverCategories.Bios, StringComparer.OrdinalIgnoreCase) ? "BIOS" : IsFirmware(u.Categories) ? "Firmware" : "Driver",
            u.Key.StartsWith(DriverTools.DellPrefix, StringComparison.OrdinalIgnoreCase) ? DriverTools.ToolFor(DriverTools.Maker.Dell)!.Name
                : u.Key.StartsWith(DriverTools.HpPrefix, StringComparison.OrdinalIgnoreCase) ? DriverTools.ToolFor(DriverTools.Maker.Hp)!.Name : "Windows Update",
            u.Categories.FirstOrDefault(c => c.StartsWith(DriverCategories.UrgencyPrefix, StringComparison.Ordinal))?[DriverCategories.UrgencyPrefix.Length..],
            (pcs.GetValueOrDefault(u.Key) ?? []).Select(p => new DriverPc(p.Device, devices[p.Device].Hostname, p.Status, facts.GetValueOrDefault(p.Device)?.Model))
                .OrderBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase).ToList())).ToList();
        return new DriverUpdatesView(view.Rings, list, MakerPcs(facts.Values));
    }

    private List<MakerPc> MakerPcs(IEnumerable<DeviceFacts> facts)
    {
        var result = new List<MakerPc>();
        foreach (var f in facts)
        {
            if (DriverTools.ToolFor(DriverTools.MakerOf(f.Manufacturer)) is not { } tool || GetDevice(f.Id) is not { Inventory: { } inventory } detail) continue;
            if (detail.Device.Platform is not (null or AgentPlatforms.Windows) || (f.Model ?? "").Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new MakerPc(f.Id, detail.Device.DisplayName ?? detail.Device.Hostname, tool.Maker.ToString(), tool.Name,
                inventory.Apps.Any(a => a.Name.Contains(tool.Name, StringComparison.OrdinalIgnoreCase) || (tool.Maker == DriverTools.Maker.Dell && a.Name.Contains("Dell Command", StringComparison.OrdinalIgnoreCase) && a.Name.Contains("Update", StringComparison.OrdinalIgnoreCase))),
                DriverTools.CanList(tool.Maker)));
        }
        return result.OrderBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Asks every Dell and HP PC in reach to list what its maker's tool offers (the tool is installed if it isn't there). Installs no updates.</summary>
    public int ScanMakerTools(string actor)
    {
        var pcs = MakerPcs(ListDeviceFacts()).Where(p => p.CanList).ToList();
        foreach (var pc in pcs) CreateCommand(pc.Id, CommandKinds.ScanVendorUpdates, null, actor, expiresAt: Time.GetUtcNow().AddDays(7));
        return pcs.Count;
    }
}
