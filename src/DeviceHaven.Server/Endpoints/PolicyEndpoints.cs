using System.Globalization;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record PolicyOrderRequest(IReadOnlyList<long>? Ids);

/// <summary>Link a GPO to a place (kind root, group or smart; Id the group's), or change the link.</summary>
public sealed record PolicyLinkRequest(string? Kind, string? Id, bool Enforced = false, bool Enabled = true);

/// <summary>The order of the GPOs linked to one place (first: link order 1).</summary>
public sealed record LinkOrderRequest(string? Kind, string? Id, IReadOnlyList<long>? Ids);

/// <summary>Where a group sits (ParentId null: the top level) and whether it blocks inheritance.</summary>
public sealed record GroupPlacementRequest(long? ParentId, bool BlockInheritance);

/// <summary>The order of the groups beside each other under a parent.</summary>
public sealed record GroupOrderRequest(long? ParentId, IReadOnlyList<long>? Ids);

/// <summary>A setting and a value, to see what it would write.</summary>
public sealed record PolicyPreviewRequest(string? Id, string? Value);

/// <summary>Two or more policies setting the same thing differently on the same PCs, and which one wins there.</summary>
public sealed record PolicyConflict(string SettingId, string Title, IReadOnlyList<PolicyConflictSide> Policies, long WinnerId, int Pcs);

public sealed record PolicyConflictSide(long Id, string Name, int Priority, string Value);

/// <summary>One change to a GPO: what (a setting, the name, a link...), how it was and how it will be. SettingId for settings.</summary>
public sealed record PolicyChange(string Label, string Before, string After, string? SettingId = null);

/// <summary>Restore an older version of a GPO, saying why.</summary>
public sealed record PolicyRestoreRequest(string? Reason, string? Apply = null);
public sealed record GpRefreshRequest(string? Kind, string? Id);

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

    /// <summary>
    /// Which GPOs reach which PCs, worked out once per request: the group tree, and each PC's smart groups and
    /// GPOs in their order there (winner first).
    /// </summary>
    internal sealed class Reach(Store store)
    {
        private readonly Dictionary<Guid, IReadOnlySet<long>> _smart = [];
        private readonly Dictionary<Guid, IReadOnlyList<RankedPolicy>> _ranked = [];
        private IReadOnlyList<DevicePolicy>? _all;
        public GroupTree Tree { get; } = store.GroupTree();
        public Store Store => store;

        public IReadOnlySet<long> SmartOf(Guid id) => _smart.TryGetValue(id, out var s) ? s : _smart[id] = store.SmartGroupsOf(id);

        /// <summary>Every GPO a PC gets, winner first, with the link each comes through.</summary>
        public IReadOnlyList<RankedPolicy> For(DeviceSummary d, IReadOnlyList<DevicePolicy> policies)
        {
            if (!ReferenceEquals(policies, _all)) { _all = policies; _ranked.Clear(); }
            return _ranked.TryGetValue(d.Id, out var r) ? r : _ranked[d.Id] = store.PoliciesFor(d.Id, d.GroupId, SmartOf(d.Id), policies, Tree);
        }

        public bool Reaches(DevicePolicy p, DeviceSummary d) => store.PoliciesFor(d.Id, d.GroupId, SmartOf(d.Id), [p], Tree).Count > 0;
    }

    private static List<PcView> Views(Store store, IReadOnlyList<DevicePolicy> policies, Func<DeviceSummary, bool>? which = null, GroupTree? tree = null)
    {
        var states = store.ListDevicePolicyStates();
        tree ??= store.GroupTree();
        return store.ListDevices().Where(d => !d.Revoked && (which?.Invoke(d) ?? true)).Select(d =>
        {
            var (settings, payload) = store.ResolveDevicePolicy(d.Id, policies, tree);
            return new PcView(d, settings, payload, states.GetValueOrDefault(d.Id));
        }).ToList();
    }

    private sealed record Names(IReadOnlyDictionary<long, string> Groups, IReadOnlyDictionary<long, string> Smart, IReadOnlyDictionary<Guid, string> Pcs)
    {
        public static Names Of(Store store) => new(store.ListGroups().ToDictionary(g => g.Id, g => g.Name),
            store.ListSmartGroups().ToDictionary(g => g.Id, g => g.Name),
            store.ListDevices().ToDictionary(d => d.Id, d => d.DisplayName ?? d.Hostname));
    }

    private static object Target(PolicyTarget t, Names names) => new { t.Kind, t.Id, t.Exclude, Name = TargetName(t, names) };

    private static string TargetName(PolicyTarget t, Names names)
    {
        var id = long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return t.Kind switch
        {
            PolicyTargetKinds.All => "Every PC",
            PolicyTargetKinds.Group => names.Groups.GetValueOrDefault(id) ?? "(deleted group)",
            PolicyTargetKinds.Device => Guid.TryParse(t.Id, out var pc) && names.Pcs.GetValueOrDefault(pc) is { } h ? h : "(removed PC)",
            _ => names.Smart.GetValueOrDefault(id) is { } s ? $"{s} (smart group)" : "(deleted smart group)",
        };
    }

    /// <summary>
    /// Settings two or more GPOs set differently on the same PCs, with the winner there (the GPO first in that PC's
    /// order). Sides are in that order, each with its place in it (1 wins).
    /// </summary>
    internal static List<PolicyConflict> Conflicts(Store store, IReadOnlyList<DevicePolicy> policies, Reach? reach = null)
    {
        reach ??= new Reach(store);
        var found = new Dictionary<string, (string Setting, string Title, List<DevicePolicy> Sides, Dictionary<long, string> Values, int Pcs)>(StringComparer.Ordinal);
        foreach (var d in store.ListDevices().Where(d => !d.Revoked))
        {
            var mine = reach.For(d, policies).Select(x => x.Policy).ToList();
            if (mine.Count < 2) continue;
            var settings = mine.SelectMany(p => p.Settings.Select(kv => (Id: kv.Key, Title: PolicySettings.Find(kv.Key)?.Title ?? kv.Key, Value: Describe(PolicySettings.Find(kv.Key)!, kv.Value), Policy: p)))
                .Concat(mine.SelectMany(p => (p.Custom ?? []).Select(c => (Id: c.SettingId, Title: $"{c.Title} (custom)", Value: $"{c.Type} {c.Data}", Policy: p))));
            foreach (var g in settings.GroupBy(x => x.Id))
            {
                var sides = g.ToList();
                if (sides.Select(x => x.Value).Distinct(StringComparer.Ordinal).Count() < 2) continue;
                var key = g.Key + "|" + string.Join(',', sides.Select(x => x.Policy.Id));
                if (!found.TryGetValue(key, out var entry))
                    entry = (g.Key, sides[0].Title, sides.Select(x => x.Policy).ToList(), sides.ToDictionary(x => x.Policy.Id, x => x.Value), 0);
                found[key] = entry with { Pcs = entry.Pcs + 1 };
            }
        }
        return found.Values.Select(c => new PolicyConflict(c.Setting, c.Title,
            c.Sides.Select((p, i) => new PolicyConflictSide(p.Id, p.Name, i + 1, c.Values[p.Id])).ToList(), c.Sides[0].Id, c.Pcs))
            .OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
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
            Settings = PolicySettings.All.Select(d => new
            {
                d.Id, d.Area, d.Title, d.Help, d.Kind, d.Default, d.Min, d.Max, d.Unit, d.Options, d.Pattern, d.Note, d.MaxLength, d.Upper, d.TextHelp, d.CanDisable,
                User = PolicySettings.IsUserSetting(d.Id, d.Default),
                Category = PolicySettings.Category(d.Id),
                AppliesTo = PolicySettings.AppliesTo(d),
                Examples = PolicySettings.Examples(d),
                ConflictsWithUpdateControl = PolicySettings.ConflictWithUpdateControl.Contains(d.Id),
            }),
            Templates = PolicyTemplates.All,
        });

        // Exactly what a setting writes with a value, as the editor changes it.
        admin.MapPost("/policy-settings/preview", (PolicyPreviewRequest r) =>
            PolicySettings.Find(r.Id ?? "") is null ? Results.NotFound()
            : PolicySettings.Problem(r.Id!, r.Value) is { } problem ? Results.Ok(new { problem })
            : Results.Ok(new { values = PolicySettings.Writes(r.Id!, r.Value) }));

        // Settings policies set differently on the same PCs.
        admin.MapGet("/policies/conflicts", (Store store) => Conflicts(store, store.ListDevicePolicies()));

        admin.MapGet("/policies", (Store store) =>
        {
            var policies = store.ListDevicePolicies();
            var reach = new Reach(store);
            var views = Views(store, policies, tree: reach.Tree);
            var names = Names.Of(store);
            var conflicts = Conflicts(store, policies, reach);
            return policies.Select(p =>
            {
                var mine = views.Select(v => (v, s: v.Settings.Where(e => e.PolicyId == p.Id).ToList()))
                    .Where(x => reach.For(x.v.Device, policies).Any(r => r.Policy.Id == p.Id)).ToList();
                var overall = mine.Select(x => x.s.Count == 0 ? States.Applied : x.v.Overall(x.s)).ToList();
                return new
                {
                    p.Id, p.Name, p.Description, p.Priority, p.Settings, p.Custom, p.UpdatedAt, p.UpdatedBy, p.Status, Comments = p.Notes,
                    StatusText = StatusText(p.Status),
                    Targets = p.Targets.Select(t => Target(t, names)).ToList(),
                    Links = Links(p, reach.Tree), LinkedTo = LinkNames(p, reach.Tree), AppliesTo = FilterNames(p, names),
                    Conflicts = conflicts.Where(c => c.Policies.Any(x => x.Id == p.Id)).ToList(),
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
            var names = Names.Of(store);
            var reach = new Reach(store);
            var views = Views(store, policies, d => reach.For(d, policies).Any(r => r.Policy.Id == p.Id), reach.Tree);
            var devices = views.Select(v =>
            {
                var mine = v.Settings.Where(e => e.PolicyId == p.Id).ToList();
                var state = mine.Count == 0 ? States.Applied : v.Overall(mine);
                // Settings another policy or the PC's own value decides here.
                var elsewhere = p.Settings.Keys.Concat((p.Custom ?? []).Select(c => c.SettingId)).Where(k => !mine.Any(e => e.Id == k))
                    .Select(k => v.Settings.FirstOrDefault(e => e.Id == k) is { } e
                        ? $"{Title(k, p)}: {(e.FromPc ? "this PC's own value" : e.Skipped ?? e.PolicyName)}"
                        : $"{Title(k, p)}: not managed on this PC")
                    .ToList();
                var failed = mine.Where(e => v.SettingState(e) == States.Failed)
                    .Select(e => $"{Title(e.Id, p)}: {v.SettingDetail(e)}").ToList();
                var ranked = reach.For(v.Device, policies);
                var at = ranked.Select((r, i) => (r, i)).First(x => x.r.Policy.Id == p.Id);
                return new
                {
                    v.Device.Id, Hostname = v.Device.DisplayName ?? v.Device.Hostname, Group = v.Device.GroupName ?? "Everyone", v.Device.LastSeen,
                    Status = state, StatusText = StateText(state), Failed = failed, Elsewhere = elsewhere,
                    Through = LinkText(at.r), Rank = at.i + 1, Of = ranked.Count,
                    Settings = mine.Select(e => new { e.Id, Title = Title(e.Id, p), State = v.SettingState(e), Detail = v.SettingDetail(e) }).ToList(),
                };
            }).OrderBy(d => d.Status switch { States.Failed => 0, States.OldAgent => 1, States.Pending => 2, _ => 3 }).ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
            return Results.Ok(new
            {
                p.Id, p.Name, p.Description, p.Priority, p.Settings, p.Custom, p.UpdatedAt, p.UpdatedBy, p.Status, Comments = p.Notes,
                StatusText = StatusText(p.Status),
                Targets = p.Targets.Select(t => Target(t, names)).ToList(), Devices = devices,
                Links = Links(p, reach.Tree), LinkedTo = LinkNames(p, reach.Tree), AppliesTo = FilterNames(p, names),
                Conflicts = Conflicts(store, policies, reach).Where(c => c.Policies.Any(x => x.Id == p.Id)).ToList(),
            });
        });

        admin.MapPost("/policies", (DevicePolicySave request, Store store, LiveHub live) => Save(null, request, store, live));
        admin.MapPost("/policies/preview", (DevicePolicySave request, Store store, LiveHub live) => Preview(null, request, store, live));
        admin.MapPost("/policies/{id:long}/preview", (long id, DevicePolicySave request, Store store, LiveHub live) => Preview(id, request, store, live));

        // A GPO's History: every version, newest first, with who, when, why and what changed.
        admin.MapGet("/policies/{id:long}/versions", (long id, Store store) =>
            store.GetDevicePolicy(id) is null ? Results.NotFound()
            : Results.Ok(store.ListPolicyVersions(id).Select(v => new { v.Version, v.At, v.Actor, v.Reason, v.Changes }).ToList()));

        // Puts an older version back: its settings, comments, scope and status, saved as a new version.
        admin.MapPost("/policies/{id:long}/versions/{version:int}/restore", (long id, int version, PolicyRestoreRequest request, Store store, LiveHub live) =>
        {
            if (store.GetDevicePolicy(id) is null) return Results.NotFound();
            if (store.ListPolicyVersions(id).FirstOrDefault(v => v.Version == version) is not { } old) return Results.NotFound();
            return Save(id, old.Snapshot with { Reason = request.Reason, Apply = request.Apply }, store, live, $"Restored version {version}");
        });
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
            var reach = new Reach(store);
            return Views(store, policies, tree: reach.Tree).Select(v =>
            {
                var status = v.Overall(v.Settings);
                return new
                {
                    v.Device.Id, Hostname = v.Device.DisplayName ?? v.Device.Hostname, Group = v.Device.GroupName ?? "Everyone", v.Device.LastSeen,
                    Status = status, StatusText = StateText(status),
                    Settings = v.Settings.Count(e => e.Skipped is null),
                    Failed = v.Settings.Where(e => v.SettingState(e) == States.Failed).Select(e => $"{Title(e.Id, policies)}: {v.SettingDetail(e)}").ToList(),
                    OwnValues = overrides.GetValueOrDefault(v.Device.Id),
                    Corrected = corrected.GetValueOrDefault(v.Device.Id),
                    CheckedAt = v.State?.Report?.At,
                    Policies = reach.For(v.Device, policies).Select(r => r.Policy.Name).ToList(),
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
            var policies = store.ListDevicePolicies();
            return store.ListPolicyCorrections().Where(c => names.ContainsKey(c.DeviceId)).Select(c => new
            {
                c.DeviceId, Hostname = names[c.DeviceId], Setting = Title(c.SettingId, policies), c.At,
            }).ToList();
        });

        // One PC: every setting it gets, where from, its status, and the PC's own values.
        admin.MapGet("/devices/{id:guid}/policy", (Guid id, Store store) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            var policies = store.ListDevicePolicies();
            var reach = new Reach(store);
            var view = Views(store, policies, d => d.Id == id, reach.Tree).Single();
            var overrides = store.GetPolicyOverrides(id);
            var settings = view.Settings.Select(e => new
            {
                e.Id, e.Value, Title = Title(e.Id, policies), Source = e.FromPc ? "This PC's own value" : e.PolicyName, e.PolicyId, e.FromPc,
                State = view.SettingState(e), StateText = StateText(view.SettingState(e)), Detail = view.SettingDetail(e),
            }).ToList();
            return Results.Ok(new
            {
                Status = view.Overall(view.Settings),
                StatusText = StateText(view.Overall(view.Settings)),
                CheckedAt = view.State?.Report?.At,
                Policies = reach.For(device, policies).Select((r, i) => new { r.Policy.Id, r.Policy.Name, Priority = i + 1, Through = LinkText(r), r.Link.Enforced }).ToList(),
                Settings = settings,
                Overrides = overrides.Select(o => new { o.SettingId, o.Value, NotManaged = o.Value is null, o.SetAt, o.SetBy }).ToList(),
                Corrections = store.ListPolicyCorrections(30, id).Select(c => new { Setting = PolicySettings.Find(c.SettingId)?.Title ?? c.SettingId, c.At }).ToList(),
            });
        });

        MapGroupPolicy(admin);
        MapResults(admin);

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
    public static string Describe(PolicySettingDef def, string value) => value == PolicySettings.Disabled ? "Disabled" : def.Kind switch
    {
        "number" => $"{value}{(def.Unit is null ? "" : " " + def.Unit)}",
        "choice" => def.Options?.FirstOrDefault(o => o.Value == value)?.Label ?? value,
        "hours" when PolicySettings.Hours(value) is { } h => $"{h.Start}:00 to {h.End}:00",
        _ => value,
    };

    /// <summary>What a GPO does, without its name and notes.</summary>
    private static string PolicyEffect(DevicePolicy p) => System.Text.Json.JsonSerializer.Serialize(new
    {
        Settings = p.Settings.OrderBy(s => s.Key, StringComparer.Ordinal), Custom = p.Custom ?? [], p.Targets, p.Status,
        Links = p.Linked.Select(l => l with { Order = 0 }).OrderBy(l => l.Key, StringComparer.Ordinal),
    });

    private static IResult Save(long? id, DevicePolicySave request, Store store, LiveHub live, string? restored = null)
    {
        var (save, error) = store.NormalizeDevicePolicy(request);
        if (save is null) return AgentEndpoints.Error(400, "invalid_policy", error!);
        var before = id is { } existing ? store.GetDevicePolicy(existing) : null;
        var savedId = store.SaveDevicePolicy(id, save, AdminEndpoints.Actor);
        if (savedId is null) return AgentEndpoints.Error(409, "name_taken", "There's already a GPO with that name.");
        var after = store.GetDevicePolicy(savedId.Value)!;
        var lines = before is null ? Lines(after, store) : Changes(before, after, store);
        if (restored is not null) lines = [restored, .. lines];
        var why = save.Reason is null ? [] : new[] { $"Reason: {save.Reason}" };
        if (before is null) store.Audit(AdminEndpoints.Actor, "policy.created", after.Name, string.Join('\n', [.. lines, .. why]));
        else if (lines.Count > 0) store.Audit(AdminEndpoints.Actor, "policy.changed", after.Name, string.Join('\n', [.. lines, .. why]));
        if (before is null || lines.Count > 0) store.AddPolicyVersion(after.Id, AdminEndpoints.Actor, save.Reason, before is null ? ["Created", .. lines] : lines, before);
        var acts = before is null || PolicyEffect(before) != PolicyEffect(after);
        if (acts) store.StagePolicyChange(after.Id, before, AdminEndpoints.Actor, atOnce: restored is not null);
        // "next": PCs pick it up at their next check-in, as Windows does at its next Group Policy refresh.
        if (save.Apply != "next") Wake(live, Reached(store, after).Concat(before is null ? [] : Reached(store, before)).Distinct());
        return id is null ? Results.Created($"/api/admin/policies/{savedId}", new { id = savedId }) : Results.Ok(new { id = savedId });
    }

    /// <summary>
    /// What saving would do, without saving: each change (old → new), who it would reach, and the settings
    /// another GPO (or a PC's own value) keeps on some PCs, with how many.
    /// </summary>
    private static IResult Preview(long? id, DevicePolicySave request, Store store, LiveHub live)
    {
        var (save, error) = store.NormalizeDevicePolicy(request);
        if (save is null) return Results.Ok(new { problem = error });
        var policies = store.ListDevicePolicies();
        var before = id is { } existing ? policies.FirstOrDefault(p => p.Id == existing) : null;
        if (id is not null && before is null) return Results.NotFound();
        var after = new DevicePolicy(id ?? 0, save.Name!, save.Description, before?.Priority ?? int.MaxValue,
            (save.Settings ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal),
            save.Targets ?? [], DateTimeOffset.UtcNow, AdminEndpoints.Actor, save.Custom,
            (save.Links ?? []).Select(l => l with { Order = before?.Linked.FirstOrDefault(x => x.Key == l.Key)?.Order ?? 1000 }).ToList(),
            save.Status ?? GpoStatus.Enabled, (save.Comments ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal));
        var list = policies.Where(p => p.Id != after.Id).Append(after).ToList();
        var reach = new Reach(store);
        var reached = new List<Guid>();
        var kept = new Dictionary<(string Setting, string Winner, string Value), (bool Enforced, long? WinnerId, int Pcs)>();
        foreach (var d in store.ListDevices().Where(d => !d.Revoked))
        {
            var ranked = store.PoliciesFor(d.Id, d.GroupId, reach.SmartOf(d.Id), list, reach.Tree);
            if (ranked.All(r => r.Policy.Id != after.Id)) continue;
            reached.Add(d.Id);
            var (effective, _) = store.ResolveDevicePolicy(d.Id, list, reach.Tree, staged: false);
            foreach (var (setting, value) in after.Settings)
            {
                var e = effective.FirstOrDefault(x => x.Id == setting);
                var def = PolicySettings.Find(setting)!;
                (string Winner, string Value, bool Enforced, long? WinnerId)? other = e switch
                {
                    null => null,   // the GPO's status leaves this half out: not a conflict
                    { Skipped: { } why } => ("Windows Update control", why, false, null),
                    { FromPc: true } => ("This PC's own value", Describe(def, e.Value), false, null),
                    _ when e.PolicyId != after.Id && e.Value != value =>
                        (e.PolicyName!, Describe(def, e.Value), ranked.FirstOrDefault(r => r.Policy.Id == e.PolicyId)?.Link.Enforced ?? false, e.PolicyId),
                    _ => null,
                };
                if (other is not { } o) continue;
                var key = (setting, o.Winner, o.Value);
                var was = kept.GetValueOrDefault(key);
                kept[key] = (o.Enforced, o.WinnerId, was.Pcs + 1);
            }
        }
        var names = Names.Of(store);
        return Results.Ok(new
        {
            Changes = before is null ? NewRows(after, store) : ChangeRows(before, after, store),
            Reach = new { Pcs = reached.Count, Connected = reached.Count(live.IsConnected), Before = before is null ? 0 : Reached(store, before).Count },
            LinkedTo = after.Linked.Count == 0 ? null : LinkNames(after, reach.Tree), AppliesTo = FilterNames(after, names),
            Excluded = after.Targets.Where(t => t.Exclude).Select(t => TargetName(t, names)).ToList(),
            Overridden = kept.Select(k => new
            {
                SettingId = k.Key.Setting, PolicySettings.Find(k.Key.Setting)!.Title, Mine = Describe(PolicySettings.Find(k.Key.Setting)!, after.Settings[k.Key.Setting]),
                k.Key.Winner, k.Value.WinnerId, k.Key.Value, k.Value.Enforced, k.Value.Pcs,
            }).OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList(),
        });
    }

    /// <summary>A new GPO's review: everything in it, as changes from nothing.</summary>
    private static List<PolicyChange> NewRows(DevicePolicy p, Store store) =>
        ChangeRows(p with { Description = null, Settings = new Dictionary<string, string>(), Custom = [], Links = [], Targets = [], Status = GpoStatus.Enabled, Comments = null }, p, store);

    /// <summary>What a policy holds, a line each: every setting with its value, then who it's for.</summary>
    private static List<string> Lines(DevicePolicy p, Store store)
    {
        var lines = PolicySettings.All.Where(d => p.Settings.ContainsKey(d.Id)).Select(d => $"{d.Title}: {Describe(d, p.Settings[d.Id])}")
            .Concat((p.Custom ?? []).Select(c => $"{c.Title} (custom): {CustomText(c)}")).ToList();
        if (lines.Count == 0) lines.Add("No settings");
        return [.. lines, .. ScopeLines(p, store)];
    }

    /// <summary>What changed, a line each: "Lock after no use: 10 minutes → 15 minutes".</summary>
    internal static List<string> Changes(DevicePolicy before, DevicePolicy after, Store store) =>
        ChangeRows(before, after, store).Select(r => $"{r.Label}: {r.Before} → {r.After}").ToList();

    /// <summary>What changed: each setting, registry value, comment, the name and scope, old → new.</summary>
    private static List<PolicyChange> ChangeRows(DevicePolicy before, DevicePolicy after, Store store)
    {
        const string NotConfigured = "Not configured";
        var rows = new List<PolicyChange>();
        if (before.Name != after.Name) rows.Add(new("Name", before.Name, after.Name));
        if ((before.Description ?? "") != (after.Description ?? "")) rows.Add(new("Description", Or(before.Description, "none"), Or(after.Description, "none")));
        foreach (var d in PolicySettings.All)
        {
            var was = before.Settings.GetValueOrDefault(d.Id);
            var now = after.Settings.GetValueOrDefault(d.Id);
            if (was != now) rows.Add(new(d.Title, was is null ? NotConfigured : Describe(d, was), now is null ? NotConfigured : Describe(d, now), d.Id));
        }
        var wasCustom = (before.Custom ?? []).ToDictionary(c => c.SettingId);
        var nowCustom = (after.Custom ?? []).ToDictionary(c => c.SettingId);
        foreach (var id in wasCustom.Keys.Union(nowCustom.Keys))
        {
            var was = wasCustom.GetValueOrDefault(id);
            var now = nowCustom.GetValueOrDefault(id);
            if (was != now) rows.Add(new($"{(now ?? was)!.Title} (custom)", was is null ? "not set" : CustomText(was), now is null ? "removed" : CustomText(now), id));
        }
        foreach (var id in before.Notes.Keys.Union(after.Notes.Keys).Order(StringComparer.Ordinal))
        {
            var was = before.Notes.GetValueOrDefault(id);
            var now = after.Notes.GetValueOrDefault(id);
            if (was != now) rows.Add(new($"Comment on {Title(id, [before, after])}", was ?? "none", now ?? "none", id));
        }
        var (scopeBefore, scopeAfter) = (ScopeLines(before, store), ScopeLines(after, store));
        foreach (var label in new[] { "Linked to", "Applies to", "Excluded", "GPO status" })
        {
            var a = scopeBefore.FirstOrDefault(l => l.StartsWith(label + ": ", StringComparison.Ordinal))?[(label.Length + 2)..];
            var b = scopeAfter.FirstOrDefault(l => l.StartsWith(label + ": ", StringComparison.Ordinal))?[(label.Length + 2)..];
            if (a != b) rows.Add(new(label, a ?? Default(label), b ?? Default(label)));
        }
        return rows;

        static string Default(string label) => label switch { "Linked to" => "nowhere", "GPO status" => StatusText(GpoStatus.Enabled), _ => "none" };
    }

    /// <summary>A history entry's lines. Entries from before 0.13.115 kept a policy's settings on one line, split by "; ".</summary>
    private static string[] Split(AuditEntry a)
    {
        var detail = a.Detail ?? "";
        var lines = detail.Contains('\n') || a.Action is not ("policy.created" or "policy.changed") ? detail.Split('\n') : detail.Split("; ");
        return lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
    }

    private static string Or(string? value, string none) => string.IsNullOrWhiteSpace(value) ? none : value;

    private static string CustomText(PolicyCustomSetting c) => $@"{(c.User ? "HKCU" : "HKLM")}\{c.Key}\{c.Name} = {c.Data} ({c.Type})";

    /// <summary>A setting's name: from the catalog, or a policy's custom setting.</summary>
    private static string Title(string id, DevicePolicy p) => Title(id, [p]);

    private static string Title(string id, IEnumerable<DevicePolicy> policies) =>
        PolicySettings.Find(id)?.Title ?? policies.SelectMany(x => x.Custom ?? []).FirstOrDefault(c => c.SettingId == id)?.Title ?? id;

    /// <summary>Where a GPO is linked, its filters and status, a line each ("Linked to: Every PC, Sales (enforced)").</summary>
    private static List<string> ScopeLines(DevicePolicy p, Store store)
    {
        var tree = store.GroupTree();
        var names = Names.Of(store);
        var lines = new List<string> { $"Linked to: {(p.Linked.Count == 0 ? "nowhere" : LinkNames(p, tree))}" };
        if (FilterNames(p, names) is { } applies) lines.Add($"Applies to: {applies}");
        var excluded = p.Targets.Where(t => t.Exclude).Select(t => TargetName(t, names)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (excluded.Count > 0) lines.Add($"Excluded: {string.Join(", ", excluded)}");
        if (p.Status != GpoStatus.Enabled) lines.Add($"GPO status: {StatusText(p.Status)}");
        return lines;
    }

    /// <summary>A GPO's Applies to in words, or null when it applies to every PC where it's linked.</summary>
    private static string? FilterNames(DevicePolicy p, Names names)
    {
        var include = p.Targets.Where(t => !t.Exclude).Select(t => TargetName(t, names)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return include.Count == 0 ? null : string.Join(", ", include);
    }

    public static string StatusText(string status) => status switch
    {
        GpoStatus.ComputerDisabled => "Computer settings off",
        GpoStatus.UserDisabled => "User settings off",
        GpoStatus.Disabled => "All settings off",
        _ => "Enabled",
    };

    /// <summary>The name of the place a link is to.</summary>
    private static string PlaceName(string kind, string? id, GroupTree tree)
    {
        var n = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var x) ? x : 0;
        return kind switch
        {
            PolicyLinkKinds.Root => "Every PC",
            PolicyLinkKinds.Group => tree.Get(n)?.Name ?? "(deleted group)",
            _ => $"{tree.SmartName(n)} (smart group)",
        };
    }

    private static List<object> Links(DevicePolicy p, GroupTree tree) =>
        p.Linked.OrderBy(l => l.Kind == PolicyLinkKinds.Root ? 0 : l.Kind == PolicyLinkKinds.Group ? 1 : 2).ThenBy(l => PlaceName(l.Kind, l.Id, tree), StringComparer.OrdinalIgnoreCase)
            .Select(l => (object)new { l.Kind, l.Id, l.Enforced, l.Enabled, l.Order, Name = PlaceName(l.Kind, l.Id, tree) }).ToList();

    private static string LinkNames(DevicePolicy p, GroupTree tree) =>
        string.Join(", ", p.Linked.OrderBy(l => l.Kind == PolicyLinkKinds.Root ? 0 : l.Kind == PolicyLinkKinds.Group ? 1 : 2)
            .ThenBy(l => PlaceName(l.Kind, l.Id, tree), StringComparer.OrdinalIgnoreCase)
            .Select(l => PlaceName(l.Kind, l.Id, tree) + (l.Enforced && !l.Enabled ? " (enforced, link off)" : l.Enforced ? " (enforced)" : !l.Enabled ? " (link off)" : "")));

    /// <summary>How a GPO reaches a PC: "Sales, link order 2", "Every PC (enforced)".</summary>
    private static string LinkText(RankedPolicy r) =>
        $"{r.Where}{(r.Link.Kind == PolicyLinkKinds.Smart ? " (smart group)" : "")}, link order {r.Link.Order}{(r.Link.Enforced ? ", enforced" : "")}";

    private static List<Guid> Reached(Store store, DevicePolicy p)
    {
        var reach = new Reach(store);
        return store.ListDevices().Where(d => !d.Revoked && reach.Reaches(p, d)).Select(d => d.Id).ToList();
    }

    private static void WakeAll(Store store, LiveHub live) => Wake(live, store.ListDevices().Where(d => !d.Revoked).Select(d => d.Id));

    /// <summary>
    /// Group Policy management: the tree of groups with the GPOs linked at each place, links (Enforced, Link
    /// enabled, link order), where groups sit and blocking inheritance, and what a group inherits.
    /// </summary>
    /// <summary>
    /// Group Policy results on one PC, like gpresult: the GPOs it gets (winner first) and the ones it doesn't with why,
    /// each setting with the GPO that won it and the GPOs that set it too, and Refresh policy now.
    /// </summary>
    private static void MapResults(RouteGroupBuilder admin)
    {
        admin.MapGet("/devices/{id:guid}/gp-results", (Guid id, Store store, LiveHub live) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            var policies = store.ListDevicePolicies();
            var reach = new Reach(store);
            var tree = reach.Tree;
            var smart = reach.SmartOf(id);
            var ranked = reach.For(device, policies);
            var view = Views(store, policies, d => d.Id == id, tree).Single();
            static bool On(DevicePolicy p, bool user) => p.Status switch
            {
                GpoStatus.ComputerDisabled => user,
                GpoStatus.UserDisabled => !user,
                _ => true,
            };
            // What each GPO sets for a setting id (catalog or its own registry value), with whether that half is on.
            (string Value, bool User)? Sets(DevicePolicy p, string settingId)
            {
                if (p.Settings.TryGetValue(settingId, out var v) && PolicySettings.Find(settingId) is { } def)
                    return (Describe(def, v), PolicySettings.IsUserSetting(settingId, v));
                return (p.Custom ?? []).FirstOrDefault(c => c.SettingId == settingId) is { } c ? (CustomText(c), c.User) : null;
            }
            var settings = view.Settings.Select(e =>
            {
                var def = PolicySettings.Find(e.Id);
                var state = view.SettingState(e);
                var also = ranked.Where(r => r.Policy.Id != e.PolicyId && Sets(r.Policy, e.Id) is { } s && On(r.Policy, s.User))
                    .Select(r => new { r.Policy.Id, r.Policy.Name, Value = Sets(r.Policy, e.Id)!.Value.Value }).ToList();
                var winner = ranked.FirstOrDefault(r => r.Policy.Id == e.PolicyId);
                return new
                {
                    e.Id, Title = Title(e.Id, policies),
                    Value = def is null ? (policies.SelectMany(p => p.Custom ?? []).FirstOrDefault(c => c.SettingId == e.Id) is { } c ? CustomText(c) : e.Value) : Describe(def, e.Value),
                    User = def is null ? policies.SelectMany(p => p.Custom ?? []).FirstOrDefault(c => c.SettingId == e.Id)?.User ?? false : PolicySettings.IsUserSetting(e.Id, e.Value),
                    Area = def is null ? "Registry" : PolicySettings.Areas.FirstOrDefault(a => a.Id == def.Area)?.Title ?? def.Area,
                    Winner = e.FromPc ? "This PC's own value" : e.PolicyName, WinnerId = e.PolicyId, Through = winner is null ? null : LinkText(winner),
                    State = state, StateText = StateText(state), Detail = view.SettingDetail(e), Also = also,
                };
            }).ToList();
            var refresh = store.GetPolicyRefresh(id);
            var reportAt = view.State?.Report?.At;
            var path = tree.PathTo(device.GroupId);
            var names = Names.Of(store);
            return Results.Ok(new
            {
                Hostname = device.DisplayName ?? device.Hostname, Connected = live.IsConnected(id), device.LastSeen,
                Path = new[] { "Every PC" }.Concat(path.Select(g => tree.Get(g)?.Name ?? "")).ToList(),
                Blocks = path.Select(tree.Get).Where(g => g is { BlockInheritance: true }).Select(g => g!.Name).ToList(),
                Smart = smart.Select(tree.SmartName).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Status = view.Overall(view.Settings), StatusText = StateText(view.Overall(view.Settings)), CheckedAt = reportAt,
                Refresh = refresh is null ? null : new
                {
                    refresh.RequestedAt, refresh.RequestedBy, refresh.SentAt, refresh.DoneAt,
                },
                Applied = ranked.Select((r, i) => new
                {
                    r.Policy.Id, r.Policy.Name, Precedence = i + 1, Through = LinkText(r), r.Link.Enforced, r.Policy.Status, StatusText = StatusText(r.Policy.Status),
                    Wins = settings.Count(s => s.WinnerId == r.Policy.Id),
                    Sets = r.Policy.Settings.Count + (r.Policy.Custom?.Count ?? 0),
                    AppliesTo = FilterNames(r.Policy, names),
                }).ToList(),
                Denied = store.DeniedPolicies(id, device.GroupId, smart, policies, tree).Select(x => new { x.Policy.Id, x.Policy.Name, x.Reason }).ToList(),
                Settings = settings,
            });
        });

        // Refresh policy now on one PC: like gpupdate /force, it applies its GPOs again and checks every setting.
        admin.MapPost("/devices/{id:guid}/policy/refresh", (Guid id, Store store, LiveHub live) =>
        {
            if (store.ListDevices().FirstOrDefault(d => d.Id == id && !d.Revoked) is not { } device) return Results.NotFound();
            store.RequestPolicyRefresh([id], AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, "policy.refresh", device.DisplayName ?? device.Hostname, "Refresh policy now");
            live.Wake(id);
            return Results.Ok(new { devices = 1, connected = live.IsConnected(id) ? 1 : 0 });
        });

        // Refresh policy now on every PC at a place in the tree: Every PC, a group (and the groups inside it) or a smart group.
        admin.MapPost("/gp/refresh", (GpRefreshRequest request, Store store, LiveHub live) =>
        {
            var reach = new Reach(store);
            var tree = reach.Tree;
            var n = long.TryParse(request.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var x) ? x : 0;
            Func<DeviceSummary, bool>? at = request.Kind switch
            {
                PolicyLinkKinds.Root => _ => true,
                PolicyLinkKinds.Group when tree.Get(n) is not null => d => tree.IsWithin(d.GroupId, n),
                PolicyLinkKinds.Smart => d => reach.SmartOf(d.Id).Contains(n),
                _ => null,
            };
            if (at is null) return AgentEndpoints.Error(400, "unknown_place", "That group doesn't exist any more.");
            var ids = store.ListDevices().Where(d => !d.Revoked && at(d)).Select(d => d.Id).ToList();
            store.RequestPolicyRefresh(ids, AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, "policy.refresh", PlaceName(request.Kind ?? "", request.Id, tree), $"Refresh policy now: {ids.Count} PCs");
            Wake(live, ids);
            return Results.Ok(new { devices = ids.Count, connected = ids.Count(live.IsConnected) });
        });
    }

    private static void MapGroupPolicy(RouteGroupBuilder admin)
    {
        admin.MapGet("/gp/tree", (Store store) =>
        {
            var tree = store.GroupTree();
            var policies = store.ListDevicePolicies();
            object LinksAt(string kind, string? id) => policies.SelectMany(p => p.Linked.Where(l => l.Kind == kind && (l.Id ?? "") == (id ?? "")).Select(l => (p, l)))
                .OrderBy(x => x.l.Order).ThenBy(x => x.p.Id)
                .Select(x => new { PolicyId = x.p.Id, x.p.Name, x.l.Enforced, x.l.Enabled, x.l.Order, x.p.Status, StatusText = StatusText(x.p.Status), Settings = x.p.Settings.Count + (x.p.Custom?.Count ?? 0) }).ToList();
            return new
            {
                Root = new { Name = "Every PC", Links = LinksAt(PolicyLinkKinds.Root, null), Devices = store.ListDevices().Count(d => !d.Revoked) },
                Groups = tree.All.Where(g => Store.GroupInScope(g.Id)).OrderBy(g => g.Sort).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(g => new
                {
                    g.Id, g.Name, g.ParentId, g.Sort, g.BlockInheritance, g.IsDefault, g.DeviceCount,
                    Depth = tree.PathTo(g.Id).Count,
                    Links = LinksAt(PolicyLinkKinds.Group, g.Id.ToString(CultureInfo.InvariantCulture)),
                }).ToList(),
                Smart = store.ListSmartGroups().Select(g => new
                {
                    g.Id, g.Name, Links = LinksAt(PolicyLinkKinds.Smart, g.Id.ToString(CultureInfo.InvariantCulture)),
                }).ToList(),
                Policies = policies.Select(p => new { p.Id, p.Name, p.Status }).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            };
        });

        // What a PC in this group gets from links, winner first, and why (before each GPO's Applies to and Excluded).
        admin.MapGet("/gp/groups/{id:long}/inheritance", (long id, Store store) =>
        {
            var tree = store.GroupTree();
            if (tree.Get(id) is null) return Results.NotFound();
            var policies = store.ListDevicePolicies();
            var names = Names.Of(store);
            var path = tree.PathTo(id);
            var ranked = Store.RankLinks(path, new HashSet<long>(), policies, tree);
            var blocked = policies.Where(p => p.Status != GpoStatus.Disabled && ranked.All(r => r.Policy.Id != p.Id))
                .SelectMany(p => p.Linked.Where(l => l.Enabled && !l.Enforced && (l.Kind == PolicyLinkKinds.Root
                    || l.Kind == PolicyLinkKinds.Group && long.TryParse(l.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && path.Contains(g))).Select(l => (p, l)))
                .Select(x => new { x.p.Id, x.p.Name, Where = PlaceName(x.l.Kind, x.l.Id, tree) }).DistinctBy(x => x.Id).ToList();
            return Results.Ok(new
            {
                Path = path.Select(g => new { Id = g, tree.Get(g)!.Name, tree.Get(g)!.BlockInheritance }).ToList(),
                Policies = ranked.Select((r, i) => new
                {
                    Precedence = i + 1, r.Policy.Id, r.Policy.Name, r.Where, r.Link.Enforced, r.Link.Order, r.Policy.Status, StatusText = StatusText(r.Policy.Status),
                    Inherited = !(r.Link.Kind == PolicyLinkKinds.Group && r.Link.Id == id.ToString(CultureInfo.InvariantCulture)),
                    AppliesTo = FilterNames(r.Policy, names),
                    Excluded = r.Policy.Targets.Where(t => t.Exclude).Select(t => TargetName(t, names)).ToList(),
                }).ToList(),
                Blocked = blocked,
            });
        });

        admin.MapPost("/policies/{id:long}/links", (long id, PolicyLinkRequest request, Store store, LiveHub live) =>
        {
            if (store.GetDevicePolicy(id) is not { } p) return Results.NotFound();
            var tree = store.GroupTree();
            if (LinkProblem(request.Kind, request.Id, store, tree) is { } problem) return AgentEndpoints.Error(400, "invalid_link", problem);
            var id2 = request.Kind == PolicyLinkKinds.Root ? null : request.Id;
            var existing = p.Linked.FirstOrDefault(l => l.Kind == request.Kind && (l.Id ?? "") == (id2 ?? ""));
            if (existing is null && p.Linked.Count >= Store.MaxPolicyTargets) return AgentEndpoints.Error(400, "invalid_link", "A GPO can be linked to 50 places at most.");
            store.SetPolicyLink(id, new PolicyLink(request.Kind!, id2, request.Enforced, request.Enabled, existing?.Order ?? 0));
            var place = PlaceName(request.Kind!, id2, tree);
            var flags = $"{(request.Enforced ? "enforced" : "not enforced")}, link {(request.Enabled ? "on" : "off")}";
            string? line = existing is null ? $"Linked to {place} ({flags})"
                : existing.Enforced != request.Enforced || existing.Enabled != request.Enabled ? $"Link to {place}: {flags}" : null;
            if (line is not null)
            {
                store.Audit(AdminEndpoints.Actor, existing is null ? "policy.linked" : "policy.link_changed", p.Name, line);
                store.AddPolicyVersion(id, AdminEndpoints.Actor, null, [line], p);
                if (request.Enabled) store.StagePolicyChange(id, p, AdminEndpoints.Actor);
            }
            WakeAll(store, live);
            return Results.NoContent();
        });

        admin.MapDelete("/policies/{id:long}/links", (long id, string? kind, string? target, Store store, LiveHub live) =>
        {
            if (store.GetDevicePolicy(id) is not { } p) return Results.NotFound();
            var tree = store.GroupTree();
            var t = kind == PolicyLinkKinds.Root ? null : target;
            if (kind is null || !store.RemovePolicyLink(id, kind, t)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "policy.unlinked", p.Name, $"Link to {PlaceName(kind, t, tree)} removed");
            store.AddPolicyVersion(id, AdminEndpoints.Actor, null, [$"Link to {PlaceName(kind, t, tree)} removed"], p);
            WakeAll(store, live);
            return Results.NoContent();
        });

        admin.MapPut("/gp/links/order", (LinkOrderRequest request, Store store, LiveHub live) =>
        {
            var tree = store.GroupTree();
            if (LinkProblem(request.Kind, request.Id, store, tree) is { } problem) return AgentEndpoints.Error(400, "invalid_link", problem);
            var target = request.Kind == PolicyLinkKinds.Root ? null : request.Id;
            var policiesBefore = store.ListDevicePolicies();
            var before = Order();
            if (!store.OrderPolicyLinks(request.Kind!, target, request.Ids ?? [])) return Results.NotFound();
            var after = Order();
            if (!before.SequenceEqual(after))
            {
                var place = PlaceName(request.Kind!, target, tree);
                store.Audit(AdminEndpoints.Actor, "policy.link_order", place, "Link order: " + string.Join(", ", after));
                foreach (var p in policiesBefore)
                    if (p.Linked.FirstOrDefault(l => l.Kind == request.Kind && (l.Id ?? "") == (target ?? "")) is { } l && after.IndexOf(p.Name) + 1 is var now && now != l.Order)
                        store.AddPolicyVersion(p.Id, AdminEndpoints.Actor, null, [$"Link order at {place}: {l.Order} → {now}"], p);
                WakeAll(store, live);
            }
            return Results.NoContent();

            List<string> Order() => store.ListDevicePolicies()
                .SelectMany(p => p.Linked.Where(l => l.Kind == request.Kind && (l.Id ?? "") == (target ?? "")).Select(l => (p.Name, l.Order)))
                .OrderBy(x => x.Order).Select(x => x.Name).ToList();
        });

        admin.MapPut("/gp/groups/{id:long}/placement", (long id, GroupPlacementRequest request, Store store, LiveHub live) =>
        {
            var tree = store.GroupTree();
            if (tree.Get(id) is not { } g) return Results.NotFound();
            if (store.PlaceGroup(id, request.ParentId, request.BlockInheritance) is { } problem) return AgentEndpoints.Error(400, "invalid_placement", problem);
            var lines = new List<string>();
            if (g.ParentId != request.ParentId)
                lines.Add($"Inside: {(g.ParentId is { } a ? tree.Get(a)?.Name : "top level")} → {(request.ParentId is { } b ? tree.Get(b)?.Name : "top level")}");
            if (g.BlockInheritance != request.BlockInheritance)
                lines.Add(request.BlockInheritance ? "Blocks inheritance: GPOs linked above reach its PCs only when enforced" : "Inherits GPOs linked above again");
            if (lines.Count > 0)
            {
                store.Audit(AdminEndpoints.Actor, "policy.group_placed", g.Name, string.Join('\n', lines));
                WakeAll(store, live);
            }
            return Results.NoContent();
        });

        admin.MapPut("/gp/groups/order", (GroupOrderRequest request, Store store) =>
        {
            store.OrderGroups(request.ParentId, request.Ids ?? []);
            return Results.NoContent();
        });
    }

    private static string? LinkProblem(string? kind, string? id, Store store, GroupTree tree)
    {
        var n = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var x) ? x : -1;
        return kind switch
        {
            PolicyLinkKinds.Root => null,
            PolicyLinkKinds.Group => tree.Get(n) is null ? "There's no such group." : null,
            PolicyLinkKinds.Smart => store.ListSmartGroups().Any(g => g.Id == n) ? null : "There's no such smart group.",
            _ => "Link a GPO to Every PC, a group or a smart group.",
        };
    }

    private static void Wake(LiveHub live, IEnumerable<Guid> devices)
    {
        foreach (var d in devices) live.Wake(d);
    }
}
