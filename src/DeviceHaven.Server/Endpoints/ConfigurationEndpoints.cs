using System.Globalization;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record ConfigurationRequest(
    string? Name, string? Type, string? Description, UpdatePolicy? Settings, IReadOnlyList<ConfigurationTarget>? Targets, bool Paused = false, int Priority = 50);

/// <summary>How one configuration stands on one PC.</summary>
public sealed record ConfigurationDeviceStatus(Guid Id, string Hostname, string Group, DateTimeOffset? LastSeen, string Status, string? Message);

/// <summary>Configurations: settings built once and deployed to any groups and PCs, with each PC's status.</summary>
public static class ConfigurationEndpoints
{
    public static class States
    {
        public const string Applied = "applied";
        public const string Pending = "pending";   // waiting for the PC to check in and apply it
        public const string Failed = "failed";
        public const string OldAgent = "old-agent";
    }

    public static void MapConfigurationAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/configuration-types", () => ConfigurationTypes.Names.Select(t => new { id = t.Key, name = t.Value }));

        admin.MapGet("/configurations", (Store store) =>
        {
            var statuses = Statuses(store);
            // Limited to some groups: only configurations that reach those groups or their PCs.
            return store.ListConfigurations().Where(c => Store.Scope is null || statuses.GetValueOrDefault(c.Id) is { Count: > 0 } || c.Targets.Any(t => !t.Exclude
                && (t.Kind == TargetKinds.Group ? long.TryParse(t.Id, out var g) && Store.GroupInScope(g) : Guid.TryParse(t.Id, out var d) && Store.InScope(d))))
                .Select(c =>
            {
                var mine = statuses.GetValueOrDefault(c.Id) ?? [];
                return new
                {
                    c.Id, c.Name, c.Type, TypeName = ConfigurationTypes.Names[c.Type], c.Description, Settings = WifiSecrets.ForConsole(c.Settings),
                    c.Targets, c.Paused, c.Priority, c.Revision, c.UpdatedAt, c.UpdatedBy,
                    Counts = new
                    {
                        Total = mine.Count,
                        Applied = mine.Count(s => s.Status == States.Applied),
                        Pending = mine.Count(s => s.Status == States.Pending),
                        Failed = mine.Count(s => s.Status is States.Failed or States.OldAgent),
                    },
                };
            }).ToList();   // inside the request, while its group limits apply
        });

        admin.MapGet("/configurations/{id:long}", (long id, Store store) =>
            store.GetConfiguration(id) is { } c
                ? Results.Ok(new { c.Id, c.Name, c.Type, TypeName = ConfigurationTypes.Names[c.Type], c.Description, Settings = WifiSecrets.ForConsole(c.Settings),
                    c.Targets, c.Paused, c.Priority, c.Revision, c.UpdatedAt, c.UpdatedBy, Devices = Statuses(store).GetValueOrDefault(id) ?? [] })
                : Results.NotFound());

        // Which configurations reach one PC, and how each stands there.
        admin.MapGet("/devices/{id:guid}/configurations", (Guid id, Store store) =>
        {
            var statuses = Statuses(store, id);
            return store.ListConfigurations().Where(c => statuses.ContainsKey(c.Id)).Select(c =>
            {
                var s = statuses[c.Id][0];
                return new { c.Id, c.Name, c.Type, TypeName = ConfigurationTypes.Names[c.Type], c.Paused, c.Priority, s.Status, s.Message };
            });
        });

        admin.MapPost("/configurations", (ConfigurationRequest request, Store store, WifiSecrets wifi) => Save(null, request, store, wifi));
        admin.MapPut("/configurations/{id:long}", (long id, ConfigurationRequest request, Store store, WifiSecrets wifi) =>
            store.GetConfiguration(id) is null ? Results.NotFound() : Save(id, request, store, wifi));

        // Deploys a configuration to the PCs picked in the device list (or leaves them out), keeping its other targets.
        admin.MapPost("/configurations/{id:long}/devices", (long id, AddDevicesRequest request, Store store) =>
        {
            if (store.GetConfiguration(id) is not { } c) return Results.NotFound();
            var known = store.ListDevices().Where(d => !d.Revoked).Select(d => d.Id).ToHashSet();
            var ids = (request.DeviceIds ?? []).Distinct().Where(known.Contains).ToList();
            if (ids.Count == 0) return AgentEndpoints.Error(400, "no_devices", "Pick at least one PC.");
            var picked = ids.Select(x => x.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = c.Targets.Where(t => t.Kind != TargetKinds.Device || !picked.Contains(t.Id))
                .Concat(ids.Select(x => new ConfigurationTarget(TargetKinds.Device, x.ToString(), request.Exclude)))
                .ToList();
            store.SaveConfiguration(id, new ConfigurationSave(c.Name, c.Type, c.Settings, targets, c.Description, c.Paused, c.Priority), AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, request.Exclude ? "configuration.excluded" : "configuration.deployed", c.Name,
                $"{ids.Count} PC{(ids.Count == 1 ? "" : "s")}");
            return Results.Ok(new { devices = ids.Count });
        });

        admin.MapPost("/configurations/{id:long}/{action}", (long id, string action, Store store) =>
        {
            if (store.GetConfiguration(id) is not { } c) return Results.NotFound();
            var done = action switch
            {
                "pause" => store.SetConfigurationState(id, true, true, AdminEndpoints.Actor!),
                "resume" => store.SetConfigurationState(id, false, true, AdminEndpoints.Actor!),
                "reapply" => store.SetConfigurationState(id, null, true, AdminEndpoints.Actor!),
                _ => (bool?)null,
            };
            if (done is null) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, $"configuration.{action}", c.Name);
            return Results.NoContent();
        });

        // PCs where Windows still downloads and installs updates by itself, so approvals here don't decide what installs.
        admin.MapGet("/updates/control", (Store store) =>
            new { selfInstalling = SelfInstalling(store).Select(d => new { d.Id, d.Hostname, Group = d.GroupName ?? "Everyone" }).ToList() });

        // "Make DeviceHaven the only one": deploys Windows Update control to the groups of those PCs (adding them to an
        // existing Windows Update control configuration if there is one). PCs left out of it on purpose stay left out.
        admin.MapPost("/updates/control", (Store store) => Results.Ok(new { devices = TakeOverUpdates(store) }));

        // A one-time question for admins: who installs Windows updates? (null until answered)
        // First run: a new server asks how it should be reached before anything else. A server whose addresses
        // were already set counts as set up, so upgrading doesn't ask again.
        admin.MapGet("/setup/server", (Store store) =>
        {
            var n = store.GetNetworkSettings();
            var done = store.GetSettingJson(ServerSetupKey) is not null || n.HomeUrl is not null || n.ConsoleNetworks is not null
                || n.TrustedProxies is not null || store.GetInternetUrl() is not null || store.ListDevices().Count > 0;
            return new { done };
        });
        admin.MapPut("/setup/server", (Store store) =>
        {
            store.SetSettingJson(ServerSetupKey, "done");
            store.Audit(AdminEndpoints.Actor, "setup.server_done", null, null);
            return Results.NoContent();
        });

        admin.MapGet("/setup/updates-choice", (Store store) => new { choice = store.GetSettingJson(UpdatesChoiceKey) });
        admin.MapPut("/setup/updates-choice", (UpdatesChoiceRequest request, Store store) =>
        {
            if (request.Choice is not ("devicehaven" or "windows")) return AgentEndpoints.Error(400, "choice", "Choose devicehaven or windows.");
            var devices = request.Choice == "devicehaven" ? TakeOverUpdates(store) : 0;
            store.SetSettingJson(UpdatesChoiceKey, request.Choice);
            store.Audit(AdminEndpoints.Actor, "setup.updates_choice", null,
                request.Choice == "devicehaven" ? "Only DeviceHaven installs Windows updates" : "Windows keeps installing updates by itself");
            return Results.Ok(new { devices });
        });

        admin.MapDelete("/configurations/{id:long}", (long id, Store store) =>
        {
            if (store.GetConfiguration(id) is not { } c || !store.DeleteConfiguration(id)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "configuration.deleted", c.Name, "Its settings come off the PCs it was deployed to");
            return Results.NoContent();
        });
    }

    public sealed record UpdatesChoiceRequest(string? Choice);
    private const string UpdatesChoiceKey = "setup.updates_choice";
    private const string ServerSetupKey = "setup.server";

    /// <summary>
    /// Deploys Windows Update control to the groups of every PC where Windows still installs updates on its own
    /// (adding them to an existing Windows Update control configuration if there is one). PCs left out of it on
    /// purpose stay left out. Returns how many PCs it reaches now.
    /// </summary>
    internal static int TakeOverUpdates(Store store)
    {
        var pcs = SelfInstalling(store);
        var existing = store.ListConfigurations().FirstOrDefault(c => c.Type == ConfigurationTypes.WindowsUpdate && !c.Paused);
        // With no PCs yet, still create it for the default group, so PCs that join later get it.
        var groups = (pcs.Count > 0 ? pcs.Select(d => d.GroupId).Distinct() : existing is null ? [Store.DefaultGroupId] : [])
            .Where(Store.GroupInScope).Select(g => g.ToString(CultureInfo.InvariantCulture)).ToList();
        if (groups.Count == 0) return 0;
        if (existing is null)
        {
            store.SaveConfiguration(null, new ConfigurationSave("All PCs: Windows Update control", ConfigurationTypes.WindowsUpdate,
                new UpdatePolicy(WindowsManaged: true), groups.Select(g => new ConfigurationTarget(TargetKinds.Group, g)).ToList(),
                "Windows doesn't install updates on its own; only updates approved in DeviceHaven install."), AdminEndpoints.Actor!);
        }
        else
        {
            var have = existing.Targets.Where(t => t.Kind == TargetKinds.Group && !t.Exclude).Select(t => t.Id).ToHashSet();
            var targets = existing.Targets.Concat(groups.Where(g => !have.Contains(g)).Select(g => new ConfigurationTarget(TargetKinds.Group, g))).ToList();
            store.SaveConfiguration(existing.Id, new ConfigurationSave(existing.Name, existing.Type, existing.Settings, targets,
                existing.Description, existing.Paused, existing.Priority), AdminEndpoints.Actor!);
        }
        store.Audit(AdminEndpoints.Actor, "updates.control_taken", null,
            $"Only DeviceHaven installs Windows updates on {pcs.Count} more PC{(pcs.Count == 1 ? "" : "s")}");
        return pcs.Count;
    }

    /// <summary>
    /// PCs where Windows still installs updates on its own: no Windows Update control reaches them. A PC that a
    /// Windows Update control configuration leaves out on purpose isn't counted.
    /// </summary>
    internal static List<DeviceSummary> SelfInstalling(Store store)
    {
        var controls = store.ListConfigurations().Where(c => c.Type == ConfigurationTypes.WindowsUpdate && !c.Paused).ToList();
        var groupsManaged = store.ListGroups().Where(g => g.Policy.WindowsManaged).Select(g => g.Id).ToHashSet();
        var needSmart = controls.Any(c => c.Targets.Any(t => t.Kind == TargetKinds.Smart));
        var list = new List<DeviceSummary>();
        foreach (var d in store.ListDevices().Where(d => d.Platform == AgentPlatforms.Windows && !d.Revoked && Store.InScope(d.Id)))
        {
            if (groupsManaged.Contains(d.GroupId)) continue;
            var smart = needSmart ? store.SmartGroupsOf(d.Id) : null;
            if (controls.Any(c => Store.Targets(c, d.Id, d.GroupId, smart))) continue;
            // Left out on purpose: the same configuration, with only its exclusions turned into inclusions, would reach it.
            if (controls.Any(c => Store.Targets(c with { Targets = c.Targets.Where(t => t.Exclude).Select(t => t with { Exclude = false }).ToList() },
                    d.Id, d.GroupId, smart))) continue;
            list.Add(d);
        }
        return list;
    }

    private static IResult Save(long? id, ConfigurationRequest r, Store store, WifiSecrets wifi)
    {
        var existing = id is null ? null : store.GetConfiguration(id.Value);
        var type = existing?.Type ?? r.Type ?? "";
        if (!ConfigurationTypes.IsKnown(type)) return AgentEndpoints.Error(400, "type", "Choose what kind of configuration this is.");
        var name = r.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100) return AgentEndpoints.Error(400, "name", "Give the configuration a name of up to 100 characters.");
        if (r.Description is { Length: > 500 }) return AgentEndpoints.Error(400, "description", "The description can be up to 500 characters.");

        var groups = store.ListGroups().Select(g => g.Id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var devices = store.ListDevices().Where(d => !d.Revoked).Select(d => d.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var smart = store.ListSmartGroups().Select(g => g.Id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var targets = new List<ConfigurationTarget>();
        foreach (var t in r.Targets ?? [])
        {
            var ok = t.Kind switch
            {
                TargetKinds.Group => groups.Contains(t.Id),
                TargetKinds.Smart => smart.Contains(t.Id),
                TargetKinds.Device => devices.Contains(t.Id),
                _ => false,
            };
            if (!ok) return AgentEndpoints.Error(400, "targets", "One of the chosen groups or PCs no longer exists.");
            targets.Add(t with { Id = t.Kind == TargetKinds.Device ? Guid.Parse(t.Id).ToString() : t.Id });
        }
        if (targets.Count > 500) return AgentEndpoints.Error(400, "targets", "A configuration can name up to 500 groups and PCs. Use a group for more.");

        var settings = ConfigurationTypes.Keep(type, r.Settings ?? UpdatePolicy.Default);
        if (AdminEndpoints.BlockedAppProblem(settings) is { } blocked) return AgentEndpoints.Error(400, "invalid_app", blocked);
        if (settings.Browser?.Problem() is { } browser) return AgentEndpoints.Error(400, "invalid_browser", browser);
        if (type == ConfigurationTypes.Wifi)
        {
            var (sealedPolicy, error) = wifi.Seal(settings, existing?.Settings ?? UpdatePolicy.Default);
            if (error is not null) return AgentEndpoints.Error(400, "invalid_wifi", error);
            settings = sealedPolicy;
        }

        var saved = store.SaveConfiguration(id, new ConfigurationSave(name, type, settings, targets, string.IsNullOrWhiteSpace(r.Description) ? null : r.Description.Trim(),
            r.Paused, r.Priority), AdminEndpoints.Actor!);
        store.Audit(AdminEndpoints.Actor, id is null ? "configuration.created" : "configuration.changed", name,
            $"{ConfigurationTypes.Names[type]}; for {targets.Count(t => !t.Exclude)} target(s), {targets.Count(t => t.Exclude)} excluded{(r.Paused ? "; paused" : "")}");
        return Results.Ok(new { id = saved });
    }

    /// <summary>For each configuration, the PCs it reaches and how it stands on each (one PC only, if given).</summary>
    internal static Dictionary<long, List<ConfigurationDeviceStatus>> Statuses(Store store, Guid? onlyDevice = null)
    {
        var configurations = store.ListConfigurations();
        var devices = store.ListDevices().Where(d => !d.Revoked && (onlyDevice is null || d.Id == onlyDevice)).ToDictionary(d => d.Id);
        var security = store.ListDeviceSecurity(onlyDevice).ToDictionary(s => s.Id);
        var smart = configurations.Any(c => c.Targets.Any(t => t.Kind == TargetKinds.Smart))
            ? devices.Keys.ToDictionary(id => id, store.SmartGroupsOf)
            : new Dictionary<Guid, IReadOnlySet<long>>();
        var result = new Dictionary<long, List<ConfigurationDeviceStatus>>();
        foreach (var c in configurations)
        {
            var list = new List<ConfigurationDeviceStatus>();
            foreach (var d in devices.Values.Where(d => Store.Targets(c, d.Id, d.GroupId, smart.GetValueOrDefault(d.Id))))
            {
                var pc = security.GetValueOrDefault(d.Id);
                var (status, message) = c.Paused ? ("paused", "Paused: its settings are off this PC") : State(c, pc);
                list.Add(new ConfigurationDeviceStatus(d.Id, d.Hostname, d.GroupName ?? "Everyone", d.LastSeen, status, message));
            }
            if (list.Count > 0 || onlyDevice is null) result[c.Id] = list;
        }
        return result;
    }

    private static (string Status, string? Message) State(Configuration c, DeviceSecurity? pc)
    {
        var report = pc?.Policy;
        if (report is null || report.Hash != pc!.WantedPolicyHash) return (States.Pending, "Waiting for the PC to check in and apply it");
        var needsExtras = c.Type is ConfigurationTypes.Printers or ConfigurationTypes.Wifi or ConfigurationTypes.Certificates or ConfigurationTypes.AdminRights;
        if (needsExtras && !report.Extras) return (States.OldAgent, "This PC's agent is too old for it. Update the agent.");
        var mine = (report.Errors ?? []).Where(e => Belongs(c, e)).ToList();
        return mine.Count > 0 ? (States.Failed, string.Join(" ", mine.Take(3))) : (States.Applied, null);
    }

    /// <summary>Whether an error the PC reported is about this configuration.</summary>
    private static bool Belongs(Configuration c, string error)
    {
        var s = c.Settings;
        return c.Type switch
        {
            ConfigurationTypes.Printers => (s.Printers ?? []).Any(p => error.StartsWith($"Printer {p.Name}:", StringComparison.Ordinal)),
            ConfigurationTypes.Wifi => (s.Wifi ?? []).Any(w => error.StartsWith($"Wi-Fi {w.Ssid}:", StringComparison.Ordinal)),
            ConfigurationTypes.Certificates => (s.Certificates ?? []).Any(x => error.StartsWith($"Certificate {x.Subject}:", StringComparison.Ordinal)),
            ConfigurationTypes.AdminRights => error.Contains("Administrators", StringComparison.Ordinal) || error.Contains("administrator", StringComparison.Ordinal),
            ConfigurationTypes.ProgramsUsb => error.Contains("Image File Execution Options", StringComparison.Ordinal) || error.Contains("RemovableStorageDevices", StringComparison.Ordinal),
            ConfigurationTypes.Browser => error.Contains(@"Policies\Google\Chrome", StringComparison.Ordinal) || error.Contains(@"Policies\Microsoft\Edge", StringComparison.Ordinal),
            ConfigurationTypes.WindowsUpdate => error.Contains(@"Windows\WindowsUpdate", StringComparison.Ordinal),
            ConfigurationTypes.Policies => error.StartsWith("Local Group Policy:", StringComparison.Ordinal)
                || (s.Registry ?? []).Any(v => error.StartsWith($"{v.Hive}\\{v.Path}\\{v.Name}:", StringComparison.OrdinalIgnoreCase))
                || (s.Settings ?? []).Select(x => Imaging.PolicyCatalog.Find(x.Split('=')[0])).OfType<Imaging.PolicySetting>()
                    .SelectMany(p => p.Values).Any(v => error.StartsWith($"{v.Hive}\\{v.Path}\\{v.Name}:", StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }
}

public sealed record AddDevicesRequest(IReadOnlyList<Guid>? DeviceIds, bool Exclude = false);
