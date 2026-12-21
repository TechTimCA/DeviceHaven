using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Endpoints;

/// <summary>Agent: whether agent updates roll out in stages. Null leaves that as it is.</summary>
public sealed record RolloutSettingsRequest(bool? Agent, bool Apps, bool Policies, List<RolloutTarget>? Test, int SecondPercent, int WaitHours, int MaxFailPercent);

/// <summary>Staged rollouts: a change goes to a few devices first, and stops by itself when it fails.</summary>
public static class RolloutEndpoints
{
    public static void MapRolloutAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/rollouts", (Store store) => new
        {
            settings = Settings(store),
            rollouts = store.ListRollouts().Select(r => View(store, r)).ToList(),
        });

        admin.MapGet("/rollouts/{id:long}", (long id, Store store) =>
        {
            if (store.GetRollout(id) is not { } r) return Results.NotFound();
            var pcs = store.ListDevices().ToDictionary(d => d.Id);   // only those the person may see
            return Results.Ok(new
            {
                rollout = View(store, r),
                devices = store.RolloutDevices(id).Where(d => pcs.ContainsKey(d.DeviceId)).OrderBy(d => d.Stage)
                    .ThenBy(d => pcs[d.DeviceId].DisplayName ?? pcs[d.DeviceId].Hostname, StringComparer.OrdinalIgnoreCase)
                    .Select(d => new { d.DeviceId, hostname = pcs[d.DeviceId].DisplayName ?? pcs[d.DeviceId].Hostname, d.Stage, d.OfferedAt, d.Result, d.ResultAt, d.Message, pcs[d.DeviceId].LastSeen }).ToList(),
            });
        });

        admin.MapPut("/rollouts/settings", (RolloutSettingsRequest s, Store store) =>
        {
            if (store.SetRolloutSettings(new RolloutSettings(s.Apps, s.Policies, s.Test, s.SecondPercent, s.WaitHours, s.MaxFailPercent)) is { } problem)
                return AgentEndpoints.Error(400, "invalid_rollout_settings", problem);
            // On: staged. Off: back to every device at once, unless updates are by hand.
            if (s.Agent is true) store.SetAgentUpdateMode(AgentUpdateModes.Staged);
            else if (s.Agent is false && store.GetAgentUpdateMode() == AgentUpdateModes.Staged) store.SetAgentUpdateMode(AgentUpdateModes.Automatic);
            string On(bool on) => on ? "in stages" : "all at once";
            store.Audit(AdminEndpoints.Actor, "rollout.settings", null,
                $"Agent updates: {store.GetAgentUpdateMode()}; apps {On(s.Apps)}; policies {On(s.Policies)}; second stage {s.SecondPercent}%, wait {s.WaitHours} h, pause at {s.MaxFailPercent}% failures");
            return Results.Ok(Settings(store));
        });

        admin.MapPost("/rollouts/{id:long}/pause", (long id, Store store) =>
            store.PauseRollout(id, AdminEndpoints.Actor) ? Results.NoContent() : NotGoing());
        admin.MapPost("/rollouts/{id:long}/resume", (long id, Store store) =>
            store.ResumeRollout(id, AdminEndpoints.Actor) ? Results.NoContent() : NotGoing());
        admin.MapPost("/rollouts/{id:long}/next", (long id, Store store, LiveHub live) => Advance(id, false, store, live));
        admin.MapPost("/rollouts/{id:long}/everyone", (long id, Store store, LiveHub live) => Advance(id, true, store, live));
    }

    private static IResult Advance(long id, bool all, Store store, LiveHub live)
    {
        if (store.AdvanceRollout(id, all, AdminEndpoints.Actor) is not { } devices) return NotGoing();
        foreach (var d in devices) live.Wake(d);
        return Results.Ok(new { devices = devices.Count });
    }

    private static IResult NotGoing() => AgentEndpoints.Error(409, "not_going", "That rollout has moved on. Refresh the page.");

    private static object Settings(Store store)
    {
        var s = store.GetRolloutSettings();
        return new
        {
            agentMode = store.GetAgentUpdateMode(), s.Apps, s.Policies, s.SecondPercent, s.WaitHours, s.MaxFailPercent,
            test = (s.Test ?? []).Select(t => new { t.Kind, t.Id, name = store.RolloutTargetName(t) }).ToList(),
        };
    }

    private static object View(Store store, Rollout r)
    {
        var rows = store.RolloutDevices(r.Id).Where(d => Store.InScope(d.DeviceId)).ToList();
        return new
        {
            r.Id, r.Kind, r.Subject, r.Title, r.State, r.Stage, r.StageStartedAt, r.CreatedAt, r.CreatedBy, r.Reason, r.EndedAt, r.Rules.WaitHours, r.Rules.MaxFailPercent,
            stages = Enumerable.Range(1, Store.LastRolloutStage).Select(n =>
            {
                var mine = rows.Where(d => d.Stage == n).ToList();
                return new { stage = n, total = mine.Count, done = mine.Count(d => d.Result == "done"), failed = mine.Count(d => d.Result == "failed"), sent = mine.Count(d => d.OfferedAt is not null) };
            }).Where(x => x.total > 0).ToList(),
        };
    }
}
