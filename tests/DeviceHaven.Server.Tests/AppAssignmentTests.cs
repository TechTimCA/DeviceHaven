using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>App assignments: Required, Available, Uninstall and Excluded, who wins on a PC, and what the PC's agent is sent.</summary>
public sealed class AppAssignmentTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public AppAssignmentTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private static AppAssignmentRow Row(string kind, string target, string intent, string? category = null) =>
        new("catalog/Zoom.Zoom", kind, target, intent, category, DateTimeOffset.UtcNow, "tests");

    private static readonly Guid Pc = Guid.NewGuid();

    /// <summary>Default (1) at the top, Head office (2) with Finance (3) inside it; smart group 7 holds the PC.</summary>
    private static AppResolver Resolver(params AppAssignmentRow[] rows)
    {
        var groups = new[]
        {
            new GroupInfo(1, "Default", 0, new UpdatePolicy(), true, null),
            new GroupInfo(2, "Head office", 0, new UpdatePolicy(), false, null),
            new GroupInfo(3, "Finance", 0, new UpdatePolicy(), false, null, ParentId: 2),
        };
        var tree = new GroupTree(groups, [(7L, "Laptops")]);
        return new AppResolver(tree, new Dictionary<long, HashSet<Guid>> { [7] = [Pc] }, rows);
    }

    [Fact]
    public void The_most_specific_assignment_wins_and_Excluded_always_wins()
    {
        // A group beats Every PC, and a group inside another gets what's assigned above it.
        var r = Resolver(Row("every", "", "required"), Row("group", "2", "available", "Meetings"));
        var e = r.For("catalog/Zoom.Zoom", Pc, 3)!;
        Assert.Equal(("available", "Meetings"), (e.Intent, e.Category));
        Assert.Contains("Head office", e.From, StringComparison.Ordinal);
        Assert.Equal("required", r.For("catalog/Zoom.Zoom", Pc, 1)!.Intent);                 // a PC outside Head office

        // The PC's own group beats the group above it; the PC itself beats both.
        r = Resolver(Row("group", "2", "required"), Row("group", "3", "uninstall"), Row("device", Pc.ToString(), "available"));
        Assert.Equal("available", r.For("catalog/Zoom.Zoom", Pc, 3)!.Intent);
        r = Resolver(Row("group", "2", "required"), Row("group", "3", "uninstall"));
        Assert.Equal("uninstall", r.For("catalog/Zoom.Zoom", Pc, 3)!.Intent);

        // Excluded beats even an assignment to the PC itself.
        r = Resolver(Row("device", Pc.ToString(), "required"), Row("every", "", "excluded"));
        Assert.Equal("excluded", r.For("catalog/Zoom.Zoom", Pc, 3)!.Intent);
        Assert.DoesNotContain(r.For(Pc, 3), x => x.Intent is "required" or "available");

        // Same level: Required beats Available; Required and Uninstall is a conflict, and nothing is done.
        r = Resolver(Row("group", "3", "available"), Row("smart", "7", "required"));
        Assert.Equal("required", r.For("catalog/Zoom.Zoom", Pc, 3)!.Intent);
        r = Resolver(Row("group", "3", "uninstall"), Row("smart", "7", "required"));
        Assert.Equal("conflict", r.For("catalog/Zoom.Zoom", Pc, 3)!.Intent);

        // Not assigned to this PC at all.
        Assert.Null(Resolver(Row("group", "2", "required")).For("catalog/Zoom.Zoom", Pc, 1));
        Assert.Null(Resolver(Row("smart", "7", "required")).For("catalog/Zoom.Zoom", Guid.NewGuid(), 1));
    }

    [Fact]
    public void Required_and_Uninstall_send_only_what_is_needed()
    {
        var now = DateTimeOffset.UtcNow;
        Store.Sent S(string action, string status, string? item = null, double hoursAgo = 1, double? doneHoursAgo = null) =>
            new(Guid.Empty, action, "1.0", status, item, null, now.AddHours(-hoursAgo), doneHoursAgo is { } d ? now.AddHours(-d) : null, "tests");
        string? A(string intent, Store.Sent? sent, bool found, bool versionChanged = false, DateTimeOffset? inventoryAt = null) =>
            Store.AssignmentAction(intent, sent, found, versionChanged, inventoryAt, now);

        // Required
        Assert.Equal("install", A("required", null, found: false));
        Assert.Null(A("required", null, found: true));                                         // it's there already
        Assert.Equal("install", A("required", null, found: true, versionChanged: true));       // a package: the approved version
        Assert.Null(A("required", S("install", "pending"), found: false));                     // on its way
        Assert.Equal("install", A("required", S("uninstall", "done"), found: false));          // was removed by an assignment
        Assert.Null(A("required", S("install", "failed", hoursAgo: 2), found: false));          // failed just now: wait
        Assert.Equal("install", A("required", S("install", "failed", hoursAgo: 13), found: false));   // ...then try again
        Assert.Null(A("required", S("install", "done", "failed", hoursAgo: 13), found: true));  // failed, but it's on the PC anyway
        Assert.Null(A("required", S("install", "done", hoursAgo: 30, doneHoursAgo: 30), found: false, inventoryAt: now.AddHours(-29.99)));
        Assert.Equal("install", A("required", S("install", "done", hoursAgo: 30, doneHoursAgo: 30), found: false, inventoryAt: now.AddHours(-1)));   // someone removed it
        Assert.Null(A("required", S("install", "done", hoursAgo: 2, doneHoursAgo: 2), found: false, inventoryAt: now));     // not a day yet

        // Uninstall
        Assert.Equal("uninstall", A("uninstall", null, found: true));
        Assert.Null(A("uninstall", null, found: false));
        Assert.Equal("uninstall", A("uninstall", S("install", "done"), found: false));          // we installed it: take it off
        Assert.Equal("uninstall", A("uninstall", S("install", "pending"), found: false));
        Assert.Null(A("uninstall", S("uninstall", "sent"), found: true));
        Assert.Null(A("uninstall", S("uninstall", "failed", hoursAgo: 1), found: true));
        Assert.Equal("uninstall", A("uninstall", S("uninstall", "failed", hoursAgo: 13), found: true));
        Assert.Equal("uninstall", A("uninstall", S("uninstall", "done", hoursAgo: 30, doneHoursAgo: 30), found: true, inventoryAt: now));   // put back
        Assert.Null(A("available", null, found: false));
    }

    private sealed record Agent(AgentWorker Worker, AgentStore Store, UpdatesAndCommandsTests.FakeUpdates Updates, Guid DeviceId);

    private async Task<Agent> EnrolledAgentAsync()
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var updates = new UpdatesAndCommandsTests.FakeUpdates();
        var runner = new CommandRunner(store, updates, NullLogger<CommandRunner>.Instance, new ToolsAndCatalogTests.FakeTools());
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, runner, new UpdatesAndCommandsTests.FakeSystem());
        await worker.RunOnceAsync(CancellationToken.None);
        return new Agent(worker, store, updates, store.ReadState().DeviceId!.Value);
    }

    private static async Task CycleAsync(AgentWorker worker)
    {
        await worker.RunOnceAsync(CancellationToken.None);
        await worker.Runner.RunPendingAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
    }

    private Task<HttpResponseMessage> AssignAsync(string app, params object[] assignments) =>
        _admin.PutAsJsonAsync($"/api/admin/apps/catalog/{app}/assignments", new { assignments });

    [Fact]
    public async Task Assignments_install_remove_and_fill_the_apps_page_on_the_pc()
    {
        var agent = await EnrolledAgentAsync();
        foreach (var (id, name) in new[] { ("VideoLAN.VLC", "VLC media player"), ("Mozilla.Firefox", "Mozilla Firefox"), ("7zip.7zip", "7-Zip"), ("Valve.Steam", "Steam") })
            await _admin.PostAsJsonAsync("/api/admin/catalog", new { id, name });

        Assert.Equal(HttpStatusCode.OK, (await AssignAsync("VideoLAN.VLC", new { intent = "required", kind = "every" })).StatusCode);
        var firefox = await AssignAsync("Mozilla.Firefox", new { intent = "available", kind = "device", target = agent.DeviceId.ToString(), category = "Browsers" });
        var app = (await firefox.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("app");
        var target = Assert.Single(app.GetProperty("available").EnumerateArray());
        Assert.Equal(("device", "Browsers", 1), (target.GetProperty("kind").GetString(), target.GetProperty("category").GetString(), target.GetProperty("pcs").GetInt32()));
        await AssignAsync("7zip.7zip", new { intent = "uninstall", kind = "group", target = "1" });
        // Steam: Required for every PC, but this PC is excluded.
        await AssignAsync("Valve.Steam", new { intent = "required", kind = "every" }, new { intent = "excluded", kind = "device", target = agent.DeviceId.ToString() });

        await CycleAsync(agent.Worker);
        Assert.Equal(["VideoLAN.VLC"], agent.Updates.InstalledPackages);      // Required, and not the excluded Steam
        Assert.Equal(["7zip.7zip"], agent.Updates.RemovedPackages);           // found in the PC's programs, so removed

        var state = agent.Store.ReadState();
        Assert.Equal(["Mozilla.Firefox"], state.SelfService.Select(a => a.Id));
        Assert.Equal(["Mozilla Firefox", "VLC media player"], state.PortalApps.Select(a => a.Name));
        var vlc = state.PortalApps.Single(a => a.Id == "VideoLAN.VLC");
        Assert.Equal(("required", "installed"), (vlc.Intent, vlc.Status));
        Assert.Equal(("available", "Browsers", (string?)null), (state.PortalApps[0].Intent, state.PortalApps[0].Category, state.PortalApps[0].Status));

        // Nothing is sent twice.
        await CycleAsync(agent.Worker);
        Assert.Equal(["VideoLAN.VLC"], agent.Updates.InstalledPackages);
        Assert.Equal(["7zip.7zip"], agent.Updates.RemovedPackages);

        // The console lists every assignment, and the PCs' status.
        var steam = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps/catalog/Valve.Steam");
        Assert.Equal("Every PC", steam.GetProperty("app").GetProperty("required")[0].GetProperty("name").GetString());
        Assert.Equal("OFFICE-PC-01", steam.GetProperty("app").GetProperty("excluded")[0].GetProperty("name").GetString());
        Assert.Empty(steam.GetProperty("devices").EnumerateArray());
        Assert.Contains("apps.assignments", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);

        // The older self-service switch still works: off takes away Available.
        await _admin.PutAsJsonAsync("/api/admin/catalog/Mozilla.Firefox", new { selfService = false });
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.Empty(agent.Store.ReadState().SelfService);
    }

    [Fact]
    public async Task Bad_assignments_are_refused()
    {
        await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "VideoLAN.VLC", name = "VLC media player" });
        async Task<string> Refused(params object[] list)
        {
            var r = await AssignAsync("VideoLAN.VLC", list);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }
        Assert.Contains("Required, Available", await Refused(new { intent = "maybe", kind = "every" }), StringComparison.Ordinal);
        Assert.Contains("no longer exists", await Refused(new { intent = "required", kind = "group", target = "999" }), StringComparison.Ordinal);
        Assert.Contains("no longer enrolled", await Refused(new { intent = "required", kind = "device", target = Guid.NewGuid().ToString() }), StringComparison.Ordinal);
        Assert.Contains("listed twice", await Refused(new { intent = "required", kind = "every" }, new { intent = "uninstall", kind = "every" }), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsJsonAsync("/api/admin/apps/catalog/Nope.Nope/assignments", new { assignments = Array.Empty<object>() })).StatusCode);

        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/apps/catalog/VideoLAN.VLC/assignments", new { assignments = Array.Empty<object>() })).StatusCode);
    }

    [Fact]
    public async Task Packages_keep_their_groups_as_Required_and_can_be_Available_in_the_app()
    {
        var agent = await EnrolledAgentAsync();
        var store = _factory.Services.GetRequiredService<Store>();
        var id = Guid.NewGuid();
        store.AddPackage(id, "tool.msi", PackageKinds.Msi, new string('a', 64), 1000, new PackageSettings("Tool", "1.0", null, null, null, 30, [1]), "tests");
        Assert.Equal([1L], store.GetPackage(id)!.GroupIds);
        var app = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/apps/package/{id}")).GetProperty("app");
        Assert.Equal("group", app.GetProperty("required")[0].GetProperty("kind").GetString());

        // Make it Available instead: the PC's app offers it under an id older agents pass on, and the server accepts that id.
        var put = await _admin.PutAsJsonAsync($"/api/admin/apps/package/{id}/assignments", new { assignments = new[] { new { intent = "available", kind = "every" } } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Empty(store.GetPackage(id)!.GroupIds);
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        var offered = Assert.Single(agent.Store.ReadState().PortalApps);
        Assert.Equal((Store.PortalPackageId(id), "available", "1.0"), (offered.Id, offered.Intent, offered.Version));
        Assert.True(PackageIds.IsValid(offered.Id));
        Assert.Equal(id, Store.PackageFromPortalId(offered.Id));
        Assert.False(store.PackageSentTo(id, agent.DeviceId));

        agent.Store.Update(s => s.SelfServiceRequests.Add(new SelfServiceRequest(Guid.NewGuid(), offered.Id, @"HOME\kid", DateTimeOffset.UtcNow)));
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.True(store.PackageSentTo(id, agent.DeviceId));

        // Deleting the package takes its assignments with it.
        store.DeletePackage(id);
        Assert.Empty(store.ListAppAssignments(Store.PackageKey(id)));
    }

    [Fact]
    public void Upgrading_keeps_what_pcs_got_before()
    {
        // Before assignments: a self-service catalog app, and a package assigned to the default group.
        var dir = Path.Combine(Path.GetTempPath(), "devicehaven-migrate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new Database(dir);
        db.Migrate();
        var package = Guid.NewGuid();
        using (var c = db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                DROP TABLE app_assignments;
                INSERT INTO app_catalog (id, name, self_service, added_at, added_by) VALUES ('Mozilla.Firefox', 'Mozilla Firefox', 1, '2026-12-01T00:00:00Z', 'admin');
                INSERT INTO app_catalog (id, name, self_service, added_at, added_by) VALUES ('Valve.Steam', 'Steam', 0, '2026-12-01T00:00:00Z', 'admin');
                INSERT INTO software_packages (id, name, version, file_name, kind, sha256, size, added_at, added_by, updated_at)
                VALUES ('{package}', 'Tool', '1.0', 'tool.msi', 'msi', '{new string('a', 64)}', 10, '2026-12-01T00:00:00Z', 'admin', '2026-12-01T00:00:00Z');
                INSERT INTO package_assignments (package_id, group_id) VALUES ('{package}', 1);
                """;
            cmd.ExecuteNonQuery();
        }
        db.Migrate();
        db.Migrate();   // running twice is safe, and doesn't copy again

        var store = new Store(db, TimeProvider.System);
        var rows = store.ListAppAssignments();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r is { AppKey: "catalog/Mozilla.Firefox", Kind: "every", Intent: "available" });
        Assert.Contains(rows, r => r.AppKey == Store.PackageKey(package) && r is { Kind: "group", Target: "1", Intent: "required" });
        Assert.True(store.GetCatalogApp("Mozilla.Firefox")!.SelfService);
        Assert.False(store.GetCatalogApp("Valve.Steam")!.SelfService);
        Assert.Equal([1L], store.GetPackage(package)!.GroupIds);
    }
}
