using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// Runs automations: when a problem starts on a PC, a PC enrols, or a PC is moved into a group,
/// do the rule's actions on that PC. Actions queue the same commands people send from the console,
/// under the name "automation: rule name", and every run is in the rule's history and the audit log.
/// </summary>
public sealed class AutomationEngine(Store store, AlertMonitor alerts, ILogger<AutomationEngine> log)
{
    private const int MaxDepth = 3;   // moving a PC to a group can trigger another rule; stop chains here
    private readonly object _gate = new();

    /// <summary>A PC enrolled, or was moved into a group (groupId), by a person or a rule.</summary>
    public void Fire(string trigger, Guid deviceId, long? groupId = null, int depth = 0)
    {
        if (depth > MaxDepth) { log.LogWarning("Automation chain stopped after {Depth} steps for {Device}", depth, deviceId); return; }
        try
        {
            foreach (var rule in store.ListAutomations().Where(r => r.Spec.Enabled && r.Spec.Trigger.Kind == trigger))
            {
                if (trigger == AutomationTriggers.JoinedGroup && rule.Spec.Trigger.GroupId is { } wanted && wanted != groupId) continue;
                var reason = trigger == AutomationTriggers.Enrolled ? "Enrolled"
                    : $"Moved to {store.ListGroups().FirstOrDefault(g => g.Id == groupId)?.Name ?? "a group"}";
                RunFor(rule, deviceId, reason, depth, force: false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log.LogError(ex, "Automation for {Trigger} failed", trigger); }
    }

    /// <summary>Once a minute (with the alert check): problems that have started since last time.</summary>
    public void CheckProblems(AlertSettings settings)
    {
        var rules = store.ListAutomations().Where(r => r.Spec.Enabled && r.Spec.Trigger.Kind == AutomationTriggers.Problem && r.Spec.Trigger.ProblemKind is not null).ToList();
        var seen = store.ListAutomationSeen();
        if (rules.Count == 0)
        {
            foreach (var s in seen) store.SetAutomationSeen(s.RuleId, s.DeviceId, s.Key, false);
            return;
        }
        var kinds = rules.Select(r => r.Spec.Trigger.ProblemKind!).Distinct().ToList();
        var found = store.FindProblems(settings with { Kinds = kinds });
        var current = new HashSet<(long, Guid, string)>();
        foreach (var rule in rules)
            foreach (var p in found.Where(p => p.Kind == rule.Spec.Trigger.ProblemKind))
            {
                current.Add((rule.Id, p.DeviceId, p.Key));
                if (seen.Contains((rule.Id, p.DeviceId, p.Key))) continue;
                store.SetAutomationSeen(rule.Id, p.DeviceId, p.Key, true);
                RunFor(rule, p.DeviceId, $"{p.Title}: {p.Message}", 0, force: false);
            }
        // Problems that have gone (and rules that are off or deleted) can act again next time.
        foreach (var s in seen.Where(s => !current.Contains(s)))
            store.SetAutomationSeen(s.RuleId, s.DeviceId, s.Key, false);
    }

    /// <summary>Runs a rule's actions on one PC now ("Try it on a PC" in the console), ignoring the cooldown.</summary>
    public (bool Ok, string Result) RunNow(AutomationRule rule, Guid deviceId, string actor) =>
        RunFor(rule, deviceId, $"Run by {actor}", 0, force: true) ?? (false, "That PC isn't in the rule's groups.");

    private (bool Ok, string Result)? RunFor(AutomationRule rule, Guid deviceId, string reason, int depth, bool force)
    {
        if (store.GetDevice(deviceId) is not { } detail || detail.Device.Revoked) return null;
        var device = detail.Device;
        if (!force && rule.Spec.GroupIds is { Count: > 0 } groups && !groups.Contains(device.GroupId)) return null;
        lock (_gate)
        {
            if (!force && rule.Spec.CooldownMinutes > 0 && store.LastAutomationRun(rule.Id, deviceId) is { } last
                && store.Time.GetUtcNow() - last < TimeSpan.FromMinutes(rule.Spec.CooldownMinutes))
                return null;

            var actor = $"automation: {rule.Spec.Name}";
            var results = new List<string>();
            var ok = true;
            foreach (var action in rule.Spec.Actions)
            {
                var (done, text) = Do(action, device, actor, rule.Spec.Name, reason, depth);
                ok &= done;
                results.Add(text);
            }
            var summary = string.Join("; ", results);
            store.AddAutomationRun(rule.Id, rule.Spec.Name, deviceId, device.Hostname, reason, summary, ok);
            store.Audit(actor, "automation.ran", device.Hostname, $"{reason} -> {summary}");
            return (ok, summary);
        }
    }

    private (bool Ok, string Result) Do(AutomationAction a, DeviceSummary device, string actor, string ruleName, string reason, int depth)
    {
        switch (a.Kind)
        {
            case AutomationActions.Script when long.TryParse(a.Target, out var scriptId) && store.ListScripts().FirstOrDefault(s => s.Id == scriptId) is { } script:
                return Script(device, script.Name, script.Body, script.TimeoutSeconds, actor);
            case AutomationActions.Library when ScriptLibrary.Find(a.Target ?? "") is { } ready:
                return Script(device, ready.Title, ready.Body, ready.TimeoutSeconds, actor);
            case AutomationActions.App when store.ListCatalog().FirstOrDefault(c => string.Equals(c.Id, a.Target, StringComparison.OrdinalIgnoreCase)) is { } app:
                return store.QueueAppJob(CommandKinds.InstallApps, [app], [device.Id], actor) == 0
                    ? (false, $"{app.Name} is a Windows app, and this isn't a Windows PC") : (true, $"Installing {app.Name}");
            case AutomationActions.Package when Guid.TryParse(a.Target, out var packageId) && store.GetPackage(packageId) is { } package:
                return store.QueuePackageJob(package, install: true, [device.Id], actor) == 0
                    ? (false, $"{package.Name} is a Windows app, and this isn't a Windows PC") : (true, $"Installing {package.Name}");
            case AutomationActions.Message:
            {
                var (payload, error) = Endpoints.AdminEndpoints.BuildPayload(CommandKinds.Notify, a.Title, a.Text, null);
                if (payload is null) return (false, error ?? "No message");
                store.CreateCommand(device.Id, CommandKinds.Notify, payload, actor);
                return (true, "Message sent");
            }
            case AutomationActions.Restart:
            {
                var (payload, error) = Endpoints.AdminEndpoints.BuildPayload(CommandKinds.RequestRestart, null, a.Text, a.Minutes ?? 240);
                if (payload is null) return (false, error ?? "No restart");
                store.CreateCommand(device.Id, CommandKinds.RequestRestart, payload, actor);
                return (true, $"Restart asked for within {Store.FormatAge(TimeSpan.FromMinutes(a.Minutes ?? 240))}");
            }
            case AutomationActions.Defender when (a.Target ?? DefenderPayload.QuickScan) is DefenderPayload.QuickScan or DefenderPayload.FullScan or DefenderPayload.UpdateDefinitions:
            {
                var what = a.Target ?? DefenderPayload.QuickScan;
                store.CreateCommand(device.Id, CommandKinds.Defender, JsonSerializer.Serialize(new DefenderPayload(what), ProtocolJson.Default.DefenderPayload), actor);
                return (true, what switch { DefenderPayload.FullScan => "Full scan started", DefenderPayload.UpdateDefinitions => "Definitions update started", _ => "Quick scan started" });
            }
            case AutomationActions.Group when long.TryParse(a.Target, out var groupId) && store.ListGroups().FirstOrDefault(g => g.Id == groupId) is { } group:
                if (device.GroupId == groupId) return (true, $"Already in {group.Name}");
                if (!store.SetDeviceGroup(device.Id, groupId)) return (false, $"Couldn't move to {group.Name}");
                Fire(AutomationTriggers.JoinedGroup, device.Id, groupId, depth + 1);
                return (true, $"Moved to {group.Name}");
            case AutomationActions.Notify:
            {
                var message = new AlertMessage("automation", device.Id, device.Hostname, "automation", ruleName,
                    string.IsNullOrWhiteSpace(a.Text) ? reason : $"{a.Text.Trim()} ({reason})", store.Time.GetUtcNow(), alerts.PublicUrl);
                _ = Task.Run(async () =>
                {
                    try { await alerts.DeliverAsync(message, CancellationToken.None); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { log.LogWarning(ex, "Automation notification failed"); }
                });
                return (true, "Notification sent");
            }
            default:
                return (false, $"Skipped {a.Kind}: what it uses has been deleted");
        }
    }

    private (bool, string) Script(DeviceSummary device, string name, string body, int timeout, string actor)
    {
        if (store.ScriptsAllowed(device.Id) == false) return (false, $"{name}: scripts are turned off on this PC");
        var payload = JsonSerializer.Serialize(new ScriptPayload(name.Length > 100 ? name[..100] : name, body, timeout), ProtocolJson.Default.ScriptPayload);
        store.CreateCommand(device.Id, CommandKinds.RunScript, payload, actor);
        return (true, $"Running {name}");
    }
}
