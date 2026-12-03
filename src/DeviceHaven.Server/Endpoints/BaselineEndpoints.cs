using System.Globalization;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;

namespace DeviceHaven.Server.Endpoints;

public sealed record BaselineDeployRequest(IReadOnlyList<ConfigurationTarget>? Targets, bool OnlyMissing = false);

/// <summary>Smart groups (PCs chosen by rules), security baselines, and settings drift.</summary>
public static class BaselineEndpoints
{
    public static void MapBaselineAdmin(RouteGroupBuilder admin)
    {
        // ---------- Smart groups ----------

        admin.MapGet("/smart-groups/fields", () => SmartFields.Fields);

        admin.MapGet("/smart-groups", (Store store) =>
        {
            var counts = store.SmartCounts();
            var used = store.ListConfigurations()
                .SelectMany(c => c.Targets.Where(t => t.Kind == TargetKinds.Smart).Select(t => (t.Id, c.Name)))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Select(x => x.Name).Distinct().ToList());
            return store.ListSmartGroups().Select(g => new
            {
                g.Id, g.Name, g.Match, g.Rules, g.UpdatedAt, g.UpdatedBy,
                Devices = counts.GetValueOrDefault(g.Id),
                Configurations = used.GetValueOrDefault(g.Id.ToString(CultureInfo.InvariantCulture)) ?? [],
            }).ToList();
        });

        admin.MapGet("/smart-groups/{id:long}/devices", (long id, Store store) =>
            store.ListSmartGroups().Any(g => g.Id == id)
                ? Results.Ok(store.SmartMembers(id).Select(Member).ToList())
                : Results.NotFound());

        admin.MapPost("/smart-groups/preview", (SmartGroupSave request, Store store) =>
        {
            if (SmartFields.Problem(request with { Name = "preview" }) is { } problem) return AgentEndpoints.Error(400, "invalid_rules", problem);
            var members = store.PreviewSmartGroup(request.Match!, request.Rules!);
            return Results.Ok(new { Count = members.Count, Devices = members.Take(50).Select(Member).ToList() });
        });

        admin.MapPost("/smart-groups", (SmartGroupSave request, Store store) => Save(null, request, store));
        admin.MapPut("/smart-groups/{id:long}", (long id, SmartGroupSave request, Store store) =>
            store.ListSmartGroups().Any(g => g.Id == id) ? Save(id, request, store) : Results.NotFound());

        admin.MapDelete("/smart-groups/{id:long}", (long id, Store store) =>
        {
            if (store.ListSmartGroups().FirstOrDefault(g => g.Id == id) is not { } group) return Results.NotFound();
            var key = id.ToString(CultureInfo.InvariantCulture);
            var users = store.ListConfigurations().Where(c => c.Targets.Any(t => t.Kind == TargetKinds.Smart && t.Id == key)).Select(c => c.Name).ToList();
            if (users.Count > 0)
                return AgentEndpoints.Error(409, "in_use", $"{group.Name} is used by {string.Join(", ", users)}. Take it out of {(users.Count == 1 ? "that configuration" : "those configurations")} first.");
            store.DeleteSmartGroup(id);
            store.Audit(AdminEndpoints.Actor, "smart-group.deleted", group.Name, null);
            return Results.NoContent();
        });

        // ---------- Baselines ----------

        admin.MapGet("/baselines", (Store store) =>
        {
            var titles = PolicyCatalog.Items.ToDictionary(s => s.Id);
            return Baselines.All.Select(b => new
            {
                b.Id, b.Name, b.Source, b.Description,
                Checks = b.Checks.Select(c => new
                {
                    c.Setting, Title = titles[c.Setting].Title, Group = titles[c.Setting].Group, ValueText = Baselines.ValueText(c),
                }).ToList(),
                Summary = Store.Summarize(store.BaselineDevices(b)),
            }).ToList();
        });

        admin.MapGet("/baselines/{id}", (string id, Store store) =>
        {
            if (Baselines.Get(id) is not { } baseline) return Results.NotFound();
            var devices = store.BaselineDevices(baseline);
            return Results.Ok(new { Summary = Store.Summarize(devices), Devices = devices });
        });

        // Puts a baseline's settings into a new "Windows settings" configuration, aimed where you choose
        // (or nowhere yet, to review first). OnlyMissing leaves out what PCs already get elsewhere.
        admin.MapPost("/baselines/{id}/configuration", (string id, BaselineDeployRequest request, Store store) =>
        {
            if (Baselines.Get(id) is not { } baseline) return Results.NotFound();
            var checks = baseline.Checks;
            if (request.OnlyMissing)
            {
                var missing = store.BaselineDevices(baseline).SelectMany(d => d.Missing).ToHashSet();
                checks = checks.Where(c => missing.Contains(c.Setting)).ToList();
                if (checks.Count == 0) return AgentEndpoints.Error(409, "nothing_missing", "Every PC already gets all of this baseline's settings.");
            }
            var names = store.ListConfigurations().Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = baseline.Name;
            for (var n = 2; names.Contains(name); n++) name = $"{baseline.Name} ({n})";

            var groups = store.ListGroups().Select(g => g.Id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
            var smart = store.ListSmartGroups().Select(g => g.Id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
            var targets = new List<ConfigurationTarget>();
            foreach (var t in request.Targets ?? [])
            {
                var ok = t.Kind == TargetKinds.Group ? groups.Contains(t.Id) : t.Kind == TargetKinds.Smart && smart.Contains(t.Id);
                if (!ok) return AgentEndpoints.Error(400, "targets", "Choose groups or smart groups that still exist.");
                targets.Add(t with { Exclude = false });
            }

            var save = new ConfigurationSave(name, ConfigurationTypes.Policies,
                UpdatePolicy.Default with { Settings = checks.Select(c => c.Entry).ToList() }, targets,
                $"From {baseline.Source}. {checks.Count} settings.", Paused: false, Priority: 40);
            var created = store.SaveConfiguration(null, save, AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, "baseline.deployed", baseline.Name, $"Configuration: {name}; {checks.Count} settings; {targets.Count} targets");
            return Results.Ok(new { Id = created, Name = name });
        });

        admin.MapGet("/drift", (int? days, Guid? device, Store store) =>
            store.ListDrift(Math.Clamp(days ?? 30, 1, 90), device, 500));
    }

    private static object Member(DeviceSummary d) => new { d.Id, d.Hostname, Group = d.GroupName ?? "Everyone", d.OsName, d.LastSeen };

    private static IResult Save(long? id, SmartGroupSave request, Store store)
    {
        if (SmartFields.Problem(request) is { } problem) return AgentEndpoints.Error(400, "invalid", problem);
        if (id is null && store.ListSmartGroups().Count >= 200) return AgentEndpoints.Error(400, "too_many", "You can have up to 200 smart groups.");
        var saved = store.SaveSmartGroup(id, request, AdminEndpoints.Actor);
        if (saved is null) return AgentEndpoints.Error(409, "exists", "There's already a smart group with that name.");
        store.Audit(AdminEndpoints.Actor, id is null ? "smart-group.created" : "smart-group.changed", request.Name!.Trim(),
            $"{request.Rules!.Count} rule(s), match {request.Match}");
        return Results.Ok(store.ListSmartGroups().First(g => g.Id == saved));
    }
}
