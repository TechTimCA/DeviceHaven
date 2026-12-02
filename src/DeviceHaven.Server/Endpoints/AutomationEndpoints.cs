using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record AutomationRunRequest(Guid DeviceId);

/// <summary>Automations: when something happens to a PC, do things to it.</summary>
public static class AutomationEndpoints
{
    public static void MapAutomationAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/automations", (Store store) => Results.Ok(new
        {
            rules = store.ListAutomations(),
            runs = store.ListAutomationRuns(limit: 100),
        }));

        admin.MapGet("/automations/{id:long}/runs", (long id, Store store) => Results.Ok(store.ListAutomationRuns(id, 200)));

        admin.MapPost("/automations", (AutomationSpec spec, Store store) => Save(null, spec, store));
        admin.MapPut("/automations/{id:long}", (long id, AutomationSpec spec, Store store) =>
            store.ListAutomations().Any(r => r.Id == id) ? Save(id, spec, store) : Results.NotFound());

        admin.MapDelete("/automations/{id:long}", (long id, Store store) =>
        {
            var rule = store.ListAutomations().FirstOrDefault(r => r.Id == id);
            if (rule is null || !store.DeleteAutomation(id)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "automation.deleted", rule.Spec.Name);
            return Results.NoContent();
        });

        // Try a rule on one PC now, whatever its trigger, groups and cooldown.
        admin.MapPost("/automations/{id:long}/run", (long id, AutomationRunRequest request, Store store, AutomationEngine engine) =>
        {
            var rule = store.ListAutomations().FirstOrDefault(r => r.Id == id);
            if (rule is null) return Results.NotFound();
            if (store.GetDevice(request.DeviceId) is not { Device.Revoked: false }) return AgentEndpoints.Error(404, "no_device", "That PC isn't enrolled.");
            var (ok, result) = engine.RunNow(rule, request.DeviceId, AdminEndpoints.Actor!);
            return Results.Ok(new { ok, result });
        });
    }

    private static IResult Save(long? id, AutomationSpec spec, Store store)
    {
        var (clean, error) = Validate(spec, store);
        if (clean is null) return AgentEndpoints.Error(400, "invalid_automation", error!);
        var saved = store.SaveAutomation(id, clean, AdminEndpoints.Actor!);
        store.Audit(AdminEndpoints.Actor, id is null ? "automation.created" : "automation.changed", clean.Name,
            $"{(clean.Enabled ? "on" : "paused")}; when {clean.Trigger.Kind}{(clean.Trigger.ProblemKind is { } k ? $" ({k})" : "")}; do {string.Join(", ", clean.Actions.Select(a => a.Kind))}");
        return Results.Ok(new { id = saved });
    }

    /// <summary>The rule as it will be saved, or what's wrong with it, in words for the console.</summary>
    internal static (AutomationSpec? Spec, string? Error) Validate(AutomationSpec spec, Store store)
    {
        var name = spec.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100) return (null, "Give the automation a name of up to 100 characters.");
        var groups = store.ListGroups();

        var t = spec.Trigger ?? new AutomationTrigger("");
        AutomationTrigger trigger;
        switch (t.Kind)
        {
            case AutomationTriggers.Problem when t.ProblemKind is { } kind && ProblemKinds.All.Contains(kind):
                trigger = new AutomationTrigger(AutomationTriggers.Problem, kind);
                break;
            case AutomationTriggers.Problem:
                return (null, "Choose which problem starts it.");
            case AutomationTriggers.Enrolled:
                trigger = new AutomationTrigger(AutomationTriggers.Enrolled);
                break;
            case AutomationTriggers.JoinedGroup when t.GroupId is null || groups.Any(g => g.Id == t.GroupId):
                trigger = new AutomationTrigger(AutomationTriggers.JoinedGroup, GroupId: t.GroupId);
                break;
            case AutomationTriggers.JoinedGroup:
                return (null, "That group no longer exists.");
            default:
                return (null, "Choose what starts the automation.");
        }

        var groupIds = (spec.GroupIds ?? []).Distinct().ToList();
        if (groupIds.Any(g => groups.All(x => x.Id != g))) return (null, "One of the chosen groups no longer exists.");

        var actions = spec.Actions ?? [];
        if (actions.Count == 0) return (null, "Add at least one thing for it to do.");
        if (actions.Count > AutomationSpec.MaxActions) return (null, $"An automation can do up to {AutomationSpec.MaxActions} things.");
        var clean = new List<AutomationAction>();
        foreach (var a in actions)
        {
            string? Text(int max) => string.IsNullOrWhiteSpace(a.Text) ? null : a.Text.Trim()[..Math.Min(a.Text.Trim().Length, max)];
            switch (a.Kind)
            {
                case AutomationActions.Script when long.TryParse(a.Target, out var sid) && store.ListScripts().Any(s => s.Id == sid):
                case AutomationActions.Library when ScriptLibrary.Find(a.Target ?? "") is not null:
                case AutomationActions.App when store.ListCatalog().Any(c => string.Equals(c.Id, a.Target, StringComparison.OrdinalIgnoreCase)):
                case AutomationActions.Package when Guid.TryParse(a.Target, out var pid) && store.GetPackage(pid) is not null:
                case AutomationActions.Group when long.TryParse(a.Target, out var gid) && groups.Any(g => g.Id == gid):
                    clean.Add(new AutomationAction(a.Kind, a.Target));
                    break;
                case AutomationActions.Script or AutomationActions.Library or AutomationActions.App or AutomationActions.Package or AutomationActions.Group:
                    return (null, "Choose what to run, install or move to for each step.");
                case AutomationActions.Message:
                    if (string.IsNullOrWhiteSpace(a.Text) || a.Text.Trim().Length > 500) return (null, "Write the message (up to 500 characters).");
                    if (a.Title is { Length: > 80 }) return (null, "Message titles can be up to 80 characters.");
                    clean.Add(new AutomationAction(a.Kind, Text: a.Text.Trim(), Title: string.IsNullOrWhiteSpace(a.Title) ? null : a.Title.Trim()));
                    break;
                case AutomationActions.Restart:
                    if (a.Minutes is not (>= 5 and <= 10_080)) return (null, "Give people between 5 minutes and 7 days to restart.");
                    clean.Add(new AutomationAction(a.Kind, Text: Text(200), Minutes: a.Minutes));
                    break;
                case AutomationActions.Defender:
                    var what = a.Target ?? DefenderPayload.QuickScan;
                    if (what is not (DefenderPayload.QuickScan or DefenderPayload.FullScan or DefenderPayload.UpdateDefinitions)) return (null, "Choose a quick scan, a full scan or a definitions update.");
                    clean.Add(new AutomationAction(a.Kind, what));
                    break;
                case AutomationActions.Notify:
                    clean.Add(new AutomationAction(a.Kind, Text: Text(300)));
                    break;
                default:
                    return (null, "Choose what each step does.");
            }
        }
        var cooldown = Math.Clamp(spec.CooldownMinutes, 0, 10_080);
        return (new AutomationSpec(name, spec.Enabled, trigger, clean, groupIds, cooldown), null);
    }
}
