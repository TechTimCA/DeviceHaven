using System.Globalization;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record PolicyOrderRequest(IReadOnlyList<long>? Ids);

/// <summary>A PC's own value for one setting. NotManaged: the setting is left alone on this PC whatever its policies say.</summary>
public sealed record PolicyOverrideRequest(string? Value, bool NotManaged = false);

/// <summary>
/// Device policies: screen lock, power and Windows Update settings, kept on PCs as Windows policy.
/// Built from templates, aimed at groups, ordered by priority, with each PC's own values and each setting's status.
/// </summary>
public static class PolicyEndpoints
{
    /// <summary>How a setting (or a policy, or a PC) stands.</summary>
    public static class States
    {
        public const string Applied = "applied";
        public const string Corrected = PolicyStates.Corrected;
        public const string Failed = "failed";
        public const string Pending = "pending";      // the PC hasn't checked in since the change
        public const string OldAgent = "old-agent";   // the PC's agent can't take device policies yet
        public const string Skipped = "skipped";      // not sent to this PC (see the setting's note)
        public const string None = "none";            // no policy settings on this PC
    }

    /// <summary>One PC with what it should have and what it last said.</summary>
    private sealed record PcView(DeviceSummary Device, IReadOnlyList<EffectiveSetting> Settings, DevicePolicyPayload Payload, DevicePolicyState? State)
    {
        public string SettingState(EffectiveSetting e)
        {
            if (e.Skipped is not null) return States.Skipped;
            if (State is null) return States.OldAgent;
            if (State.Report is not { } report || report.Hash != Payload.Hash || State.HeldHash != Payload.Hash) return States.Pending;
            return report.Results.FirstOrDefault(r => r.Id == e.Id)?.State switch
            {
                PolicyStates.Applied => States.Applied,
                PolicyStates.Corrected => States.Corrected,
                PolicyStates.Failed => States.Failed,
                _ => States.Pending,
            };
        }

        public string? SettingDetail(EffectiveSetting e) =>
            e.Skipped ?? State?.Report?.Results.FirstOrDefault(r => r.Id == e.Id && State.Report.Hash == Payload.Hash)?.Detail;

        /// <summary>Worst of these settings: failed, then waiting, then applied.</summary>
        public string Overall(IEnumerable<EffectiveSetting> settings)
        {
            var states = settings.Select(SettingState).ToList();
            if (states.Count == 0) return States.None;
            if (states.Contains(States.Failed)) return States.Failed;
            if (states.Contains(States.OldAgent)) return States.OldAgent;
            if (states.Contains(States.Pending)) return States.Pending;
            return States.Applied;
        }
    }

    private static List<PcView> Views(Store store, IReadOnlyList<DevicePolicy> policies, Func<DeviceSummary, bool>? which = null)
    {
        var states = store.ListDevicePolicyStates();
        return store.ListDevices().Where(d => !d.Revoked && (which?.Invoke(d) ?? true)).Select(d =>
        {
            var (settings, payload) = store.ResolveDevicePolicy(d.Id, policies);
            return new PcView(d, settings, payload, states.GetValueOrDefault(d.Id));
        }).ToList();
    }

    private static object Target(PolicyTarget t, IReadOnlyDictionary<long, string> groups, IReadOnlyDictionary<long, string> smart) =>
        new { t.Kind, t.Id, Name = TargetName(t, groups, smart) };

    private static string TargetName(PolicyTarget t, IReadOnlyDictionary<long, string> groups, IReadOnlyDictionary<long, string> smart)
    {
        var id = long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return t.Kind switch
        {
            PolicyTargetKinds.All => "Every PC",
            PolicyTargetKinds.Group => groups.GetValueOrDefault(id) ?? "(deleted group)",
            _ => smart.GetValueOrDefault(id) is { } s ? $"{s} (smart group)" : "(deleted smart group)",
        };
    }

    private static string StateText(string state) => state switch
    {
        States.Applied => "Applied",
        States.Corrected => "Put back",
        States.Failed => "Failed",
        States.Pending => "Waiting for the PC to check in",
        States.OldAgent => "Waiting for this PC's agent (update it to use policies)",
        States.Skipped => "Not used on this PC",
        _ => "No settings",
    };

    public static void MapPolicyAdmin(RouteGroupBuilder admin)
    {
        // Everything the editor needs: the settings, grouped, and the templates.
        admin.MapGet("/policy-settings", () => new
        {
            Areas = PolicySettings.Areas,
            Settings = PolicySettings.All,
            Templates = PolicyTemplates.All,
        });

        admin.MapGet("/policies", (Store store) =>
        {
            var policies = store.ListDevicePolicies();
            var views = Views(store, policies);
            var groups = store.ListGroups().ToDictionary(g => g.Id, g => g.Name);
            var smart = store.ListSmartGroups().ToDictionary(g => g.Id, g => g.Name);
            return policies.Select(p =>
            {
                var mine = views.Select(v => (v, s: v.Settings.Where(e => e.PolicyId == p.Id).ToList()))
                    .Where(x => Store.PolicyReaches(p, x.v.Device.GroupId, store.SmartGroupsOf(x.v.Device.Id))).ToList();
                var overall = mine.Select(x => x.s.Count == 0 ? States.Applied : x.v.Overall(x.s)).ToList();
                return new
                {
                    p.Id, p.Name, p.Description, p.Priority, p.Settings, p.UpdatedAt, p.UpdatedBy,
                    Targets = p.Targets.Select(t => Target(t, groups, smart)).ToList(),
                    Counts = new
                    {
                        Total = mine.Count,
                        Applied = overall.Count(s => s == States.Applied),
                        Pending = overall.Count(s => s is States.Pending or States.OldAgent),
                        Failed = overall.Count(s => s == States.Failed),
                    },
                };
            }).ToList();
        });

        // One policy, with every PC it reaches and how its settings stand there.
        admin.MapGet("/policies/{id:long}", (long id, Store store) =>
        {
            var policies = store.ListDevicePolicies();
            if (policies.FirstOrDefault(p => p.Id == id) is not { } p) return Results.NotFound();
            var groups = store.ListGroups().ToDictionary(g => g.Id, g => g.Name);
            var smart = store.ListSmartGroups().ToDictionary(g => g.Id, g => g.Name);
            var views = Views(store, policies, d => Store.PolicyReaches(p, d.GroupId, store.SmartGroupsOf(d.Id)));
            var devices = views.Select(v =>
            {
                var mine = v.Settings.Where(e => e.PolicyId == p.Id).ToList();
                var state = mine.Count == 0 ? States.Applied : v.Overall(mine);
                // Settings another policy or the PC's own value decides here.
                var elsewhere = p.Settings.Keys.Where(k => !mine.Any(e => e.Id == k))
                    .Select(k => v.Settings.FirstOrDefault(e => e.Id == k) is { } e
                        ? $"{PolicySettings.Find(k)?.Title}: {(e.FromPc ? "this PC's own value" : e.PolicyName)}"
                        : $"{PolicySettings.Find(k)?.Title}: not managed on this PC")
                    .ToList();
                var failed = mine.Where(e => v.SettingState(e) == States.Failed)
                    .Select(e => $"{PolicySettings.Find(e.Id)?.Title}: {v.SettingDetail(e)}").ToList();
                return new
                {
                    v.Device.Id, Hostname = v.Device.DisplayName ?? v.Device.Hostname, Group = v.Device.GroupName ?? "Everyone", v.Device.LastSeen,
                    Status = state, StatusText = StateText(state), Failed = failed, Elsewhere = elsewhere,
                };
            }).OrderBy(d => d.Status switch { States.Failed => 0, States.OldAgent => 1, States.Pending => 2, _ => 3 }).ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
            return Results.Ok(new
            {
                p.Id, p.Name, p.Description, p.Priority, p.Settings, p.UpdatedAt, p.UpdatedBy,
                Targets = p.Targets.Select(t => Target(t, groups, smart)).ToList(), Devices = devices,
            });
        });

        admin.MapPost("/policies", (DevicePolicySave request, Store store, LiveHub live) => Save(null, request, store, live));
        admin.MapPut("/policies/{id:long}", (long id, DevicePolicySave request, Store store, LiveHub live) =>
            store.GetDevicePolicy(id) is null ? Results.NotFound() : Save(id, request, store, live));

        admin.MapDelete("/policies/{id:long}", (long id, Store store, LiveHub live) =>
        {
            if (store.GetDevicePolicy(id) is not { } p) return Results.NotFound();
            var reached = Reached(store, p);
            if (!store.DeleteDevicePolicy(id)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "policy.deleted", p.Name, string.Join('\n', ["Its settings come off the PCs it was for. It had:", .. Lines(p, store)]));
            Wake(live, reached);
            return Results.NoContent();
        });

        admin.MapPut("/policies/order", (PolicyOrderRequest request, Store store, LiveHub live) =>
        {
            var before = store.ListDevicePolicies();
            store.OrderDevicePolicies(request.Ids ?? []);
            var after = store.ListDevicePolicies();
            if (!before.Select(p => p.Id).SequenceEqual(after.Select(p => p.Id)))
            {
                store.Audit(AdminEndpoints.Actor, "policy.reordered", null, "New order: " + string.Join(", ", after.Select(p => p.Name)));
                Wake(live, store.ListDevices().Where(d => !d.Revoked).Select(d => d.Id));
            }
            return Results.NoContent();
        });

        // Makes the PCs a policy is for check in now (those connected), so they pick up changes straight away.
        admin.MapPost("/policies/{id:long}/apply-now", (long id, Store store, LiveHub live) =>
        {
            if (store.GetDevicePolicy(id) is not { } p) return Results.NotFound();
            var reached = Reached(store, p);
            Wake(live, reached);
            return Results.Ok(new { devices = reached.Count, connected = reached.Count(live.IsConnected) });
        });

        // Every PC at a glance: how its policy settings stand, problems first.
        admin.MapGet("/policies/devices", (Store store) =>
        {
            var policies = store.ListDevicePolicies();
            var corrected = store.ListPolicyCorrections(30).GroupBy(c => c.DeviceId).ToDictionary(g => g.Key, g => g.Count());
            var overrides = store.ListPolicyOverrideCounts();
            return Views(store, policies).Select(v =>
            {
                var status = v.Overall(v.Settings);
                var smart = store.SmartGroupsOf(v.Device.Id);
                return new
                {
                    v.Device.Id, Hostname = v.Device.DisplayName ?? v.Device.Hostname, Group = v.Device.GroupName ?? "Everyone", v.Device.LastSeen,
                    Status = status, StatusText = StateText(status),
                    Settings = v.Settings.Count(e => e.Skipped is null),
                    Failed = v.Settings.Where(e => v.SettingState(e) == States.Failed).Select(e => $"{PolicySettings.Find(e.Id)?.Title}: {v.SettingDetail(e)}").ToList(),
                    OwnValues = overrides.GetValueOrDefault(v.Device.Id),
                    Corrected = corrected.GetValueOrDefault(v.Device.Id),
                    CheckedAt = v.State?.Report?.At,
                    Policies = policies.Where(p => Store.PolicyReaches(p, v.Device.GroupId, smart)).Select(p => p.Name).ToList(),
                };
            }).OrderBy(d => d.Status switch { States.Failed => 0, States.OldAgent => 1, States.Pending => 2, States.Applied => 3, _ => 4 })
              .ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
        });

        // Who changed which policy or PC value, and what changed: a line per setting, before → after.
        admin.MapGet("/policies/history", (int? take, Store store) =>
            store.ReadAudit(take ?? 200, "policy.").Select(a => new
            {
                a.Id, a.At, a.Actor, a.Action, a.Target,
                Changes = Split(a),
            }).ToList());

        // Settings put back on PCs lately.
        admin.MapGet("/policies/corrections", (Store store) =>
        {
            var names = store.ListDevices().ToDictionary(d => d.Id, d => d.DisplayName ?? d.Hostname);
            return store.ListPolicyCorrections().Where(c => names.ContainsKey(c.DeviceId)).Select(c => new
            {
                c.DeviceId, Hostname = names[c.DeviceId], Setting = PolicySettings.Find(c.SettingId)?.Title ?? c.SettingId, c.At,
            }).ToList();
        });

        // One PC: every setting it gets, where from, its status, and the PC's own values.
        admin.MapGet("/devices/{id:guid}/policy", (Guid id, Store store) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            var policies = store.ListDevicePolicies();
            var view = Views(store, policies, d => d.Id == id).Single();
            var overrides = store.GetPolicyOverrides(id);
            var (groupId, _, _) = store.GetDeviceGroup(id);
            var smart = store.SmartGroupsOf(id);
            var settings = view.Settings.Select(e => new
            {
                e.Id, e.Value, Source = e.FromPc ? "This PC's own value" : e.PolicyName, e.PolicyId, e.FromPc,
                State = view.SettingState(e), StateText = StateText(view.SettingState(e)), Detail = view.SettingDetail(e),
            }).ToList();
            return Results.Ok(new
            {
                Status = view.Overall(view.Settings),
                StatusText = StateText(view.Overall(view.Settings)),
                CheckedAt = view.State?.Report?.At,
                Policies = policies.Where(p => Store.PolicyReaches(p, groupId, smart)).Select(p => new { p.Id, p.Name, p.Priority }).ToList(),
                Settings = settings,
                Overrides = overrides.Select(o => new { o.SettingId, o.Value, NotManaged = o.Value is null, o.SetAt, o.SetBy }).ToList(),
                Corrections = store.ListPolicyCorrections(30, id).Select(c => new { Setting = PolicySettings.Find(c.SettingId)?.Title ?? c.SettingId, c.At }).ToList(),
            });
        });

        admin.MapPut("/devices/{id:guid}/policy/{setting}", (Guid id, string setting, PolicyOverrideRequest request, Store store, LiveHub live) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            if (PolicySettings.Find(setting) is not { } def) return AgentEndpoints.Error(400, "unknown_setting", $"There's no setting called {setting}.");
            string? value = null;
            if (!request.NotManaged)
            {
                if (PolicySettings.Problem(setting, request.Value) is { } problem) return AgentEndpoints.Error(400, "invalid_value", problem);
                value = PolicySettings.Normalize(setting, request.Value);
            }
            var had = store.GetPolicyOverrides(id).FirstOrDefault(o => o.SettingId == setting);
            store.SetPolicyOverride(id, setting, value, AdminEndpoints.Actor);
            string Own(string? v) => v is null ? "not managed on this PC" : Describe(def, v);
            store.Audit(AdminEndpoints.Actor, "policy.pc_value_set", device.Hostname,
                had is null ? $"{def.Title}: {Own(value)}" : $"{def.Title}: {Own(had.Value)} → {Own(value)}");
            live.Wake(id);
            return Results.NoContent();
        });

        admin.MapDelete("/devices/{id:guid}/policy/{setting}", (Guid id, string setting, Store store, LiveHub live) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            var had = store.GetPolicyOverrides(id).FirstOrDefault(o => o.SettingId == setting);
            if (!store.RemovePolicyOverride(id, setting)) return Results.NotFound();
            var title = PolicySettings.Find(setting) is { } d ? d.Title : setting;
            store.Audit(AdminEndpoints.Actor, "policy.pc_value_removed", device.Hostname,
                $"{title}: back to the policy (was {(had?.Value is { } v && PolicySettings.Find(setting) is { } def2 ? Describe(def2, v) : "not managed on this PC")})");
            live.Wake(id);
            return Results.NoContent();
        });
    }

    /// <summary>A value in words: "10 minutes", "Sleep", "8 to 18".</summary>
    public static string Describe(PolicySettingDef def, string value) => def.Kind switch
    {
        "number" => $"{value}{(def.Unit is null ? "" : " " + def.Unit)}",
        "choice" => def.Options?.FirstOrDefault(o => o.Value == value)?.Label ?? value,
        "hours" when PolicySettings.Hours(value) is { } h => $"{h.Start}:00 to {h.End}:00",
        _ => value,
    };

    private static IResult Save(long? id, DevicePolicySave request, Store store, LiveHub live)
    {
        var (save, error) = store.NormalizeDevicePolicy(request);
        if (save is null) return AgentEndpoints.Error(400, "invalid_policy", error!);
        var before = id is { } existing ? store.GetDevicePolicy(existing) : null;
        var savedId = store.SaveDevicePolicy(id, save, AdminEndpoints.Actor);
        if (savedId is null) return AgentEndpoints.Error(409, "name_taken", "There's already a policy with that name.");
        var after = store.GetDevicePolicy(savedId.Value)!;
        if (before is null) store.Audit(AdminEndpoints.Actor, "policy.created", after.Name, string.Join('\n', Lines(after, store)));
        else if (Changes(before, after, store) is { Count: > 0 } changes) store.Audit(AdminEndpoints.Actor, "policy.changed", after.Name, string.Join('\n', changes));
        Wake(live, Reached(store, after).Concat(before is null ? [] : Reached(store, before)).Distinct());
        return id is null ? Results.Created($"/api/admin/policies/{savedId}", new { id = savedId }) : Results.Ok(new { id = savedId });
    }

    /// <summary>What a policy holds, a line each: every setting with its value, then who it's for.</summary>
    private static List<string> Lines(DevicePolicy p, Store store)
    {
        var lines = PolicySettings.All.Where(d => p.Settings.ContainsKey(d.Id)).Select(d => $"{d.Title}: {Describe(d, p.Settings[d.Id])}").ToList();
        if (lines.Count == 0) lines.Add("No settings");
        lines.Add($"For: {TargetNames(p, store)}");
        return lines;
    }

    /// <summary>What changed, a line each: "Lock after no use: 10 minutes → 15 minutes".</summary>
    internal static List<string> Changes(DevicePolicy before, DevicePolicy after, Store store)
    {
        var lines = new List<string>();
        if (before.Name != after.Name) lines.Add($"Name: {before.Name} → {after.Name}");
        if ((before.Description ?? "") != (after.Description ?? "")) lines.Add($"Description: {Or(before.Description, "none")} → {Or(after.Description, "none")}");
        foreach (var d in PolicySettings.All)
        {
            var was = before.Settings.GetValueOrDefault(d.Id);
            var now = after.Settings.GetValueOrDefault(d.Id);
            if (was == now) continue;
            lines.Add($"{d.Title}: {(was is null ? "not managed" : Describe(d, was))} → {(now is null ? "not managed" : Describe(d, now))}");
        }
        var (whoBefore, whoAfter) = (TargetNames(before, store), TargetNames(after, store));
        if (whoBefore != whoAfter) lines.Add($"For: {whoBefore} → {whoAfter}");
        return lines;
    }

    /// <summary>A history entry's lines. Entries from before 0.13.115 kept a policy's settings on one line, split by "; ".</summary>
    private static string[] Split(AuditEntry a)
    {
        var detail = a.Detail ?? "";
        var lines = detail.Contains('\n') || a.Action is not ("policy.created" or "policy.changed") ? detail.Split('\n') : detail.Split("; ");
        return lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
    }

    private static string Or(string? value, string none) => string.IsNullOrWhiteSpace(value) ? none : value;

    private static string TargetNames(DevicePolicy p, Store store)
    {
        if (p.Targets.Count == 0) return "no PCs";
        var groups = store.ListGroups().ToDictionary(g => g.Id, g => g.Name);
        var smart = store.ListSmartGroups().ToDictionary(g => g.Id, g => g.Name);
        return string.Join(", ", p.Targets.Select(t => TargetName(t, groups, smart)).Order(StringComparer.OrdinalIgnoreCase));
    }

    private static List<Guid> Reached(Store store, DevicePolicy p) =>
        store.ListDevices().Where(d => !d.Revoked && Store.PolicyReaches(p, d.GroupId, store.SmartGroupsOf(d.Id))).Select(d => d.Id).ToList();

    private static void Wake(LiveHub live, IEnumerable<Guid> devices)
    {
        foreach (var d in devices) live.Wake(d);
    }
}
