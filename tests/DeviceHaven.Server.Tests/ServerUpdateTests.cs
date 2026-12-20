using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>New releases from GitHub, and updating the server from the console.</summary>
public sealed class ServerUpdateTests
{
    private const string Password = "correct horse battery";

    /// <summary>A fake GitHub releases API that counts how often it's asked.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        public string Json = Releases(("0.13.149", false, true), ("0.13.151", false, true), ("0.13.150", false, true), ("0.13.152", true, true));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal("https://api.github.com/repos/TechTimCA/DeviceHaven/releases?per_page=30", request.RequestUri!.ToString());
            Assert.NotEmpty(request.Headers.UserAgent);
            return Task.FromResult(Fail
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private static string Releases(params (string Version, bool Draft, bool Package)[] releases) =>
        JsonSerializer.Serialize(releases.Select(r => new Dictionary<string, object?>
        {
            ["tag_name"] = "v" + r.Version,
            ["name"] = $"DeviceHaven {r.Version} (preview)",
            ["body"] = $"Notes for {r.Version}",
            ["draft"] = r.Draft,
            ["prerelease"] = true,
            ["published_at"] = "2026-11-20T10:00:00Z",
            ["html_url"] = $"https://github.com/TechTimCA/DeviceHaven/releases/tag/v{r.Version}",
            ["assets"] = (r.Package
                ? new[] { $"devicehaven-server_{r.Version}_amd64.deb", "SHA256SUMS", "DeviceHaven-Server.msi" }
                : new[] { "DeviceHaven-Server.msi" })
                .Select(n => new { name = n, browser_download_url = $"https://github.com/TechTimCA/DeviceHaven/releases/download/v{r.Version}/{n}", size = 1234 }),
        }));

    private static (ServerUpdates Updates, FakeGitHub GitHub) Setup(TestServerFactory factory, UpdateInstall? install = null)
    {
        var updates = factory.Services.GetRequiredService<ServerUpdates>();
        var github = new FakeGitHub();
        updates.HandlerOverride = github;
        updates.CurrentVersion = "0.13.149";
        updates.InstallOverride = install ?? new UpdateInstall("deb", true, null, []);
        updates.HelperStatusPath = Path.Combine(factory.DataDirectory, "helper-status.json");
        return (updates, github);
    }

    private static void HelperSays(ServerUpdates updates, TestServerFactory factory, string version, string step, bool? ok) =>
        File.WriteAllText(updates.HelperStatusPath, JsonSerializer.Serialize(new
        {
            version, from = "0.13.149", step, message = $"helper: {step}", ok, at = factory.Time.GetUtcNow(),
        }));

    [Theory]
    [InlineData("v0.13.150", "0.13.149", true)]
    [InlineData("0.13.10", "0.13.9", true)]       // numbers, not text
    [InlineData("0.14.0", "0.13.999", true)]
    [InlineData("0.13.149", "0.13.149", false)]
    [InlineData("0.13.148", "0.13.149", false)]
    [InlineData("nightly", "0.13.149", false)]
    [InlineData("0.13", "0.12.0", false)]          // a release is always three numbers
    [InlineData("0.13.1.2", "0.12.0", false)]
    [InlineData("0.13.1", null, true)]
    public void Versions_compare_as_three_numbers(string candidate, string? current, bool newer) =>
        Assert.Equal(newer, ServerUpdates.IsNewer(candidate, current));

    [Fact]
    public void Releases_are_read_newest_first_without_drafts()
    {
        using var doc = JsonDocument.Parse(new FakeGitHub().Json);
        var releases = ServerUpdates.ParseReleases(doc.RootElement);
        Assert.Equal(["0.13.151", "0.13.150", "0.13.149"], releases.Select(r => r.Version));
        Assert.Contains(releases[0].Assets, a => a.Name == "devicehaven-server_0.13.151_amd64.deb" && a.Url.StartsWith("https://github.com/", StringComparison.Ordinal));
        Assert.Equal("Notes for 0.13.151", releases[0].Notes);
    }

    [Fact]
    public async Task Releases_are_checked_every_six_hours_and_an_hour_after_a_failure()
    {
        using var factory = new TestServerFactory();
        var (updates, github) = Setup(factory);

        Assert.True(updates.CheckDue);
        await updates.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(1, github.Calls);
        var status = updates.Status();
        Assert.Equal("0.13.151", status.Latest);
        Assert.True(status.UpdateAvailable);
        Assert.Equal(2, status.ReleasesBehind);
        Assert.Equal("Notes for 0.13.151", status.Release!.Notes);
        Assert.Null(status.CheckError);

        factory.Time.Advance(TimeSpan.FromHours(5));
        await updates.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(1, github.Calls);                    // cached
        factory.Time.Advance(TimeSpan.FromHours(1));
        github.Fail = true;
        await updates.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(2, github.Calls);
        status = updates.Status();
        Assert.Contains("503", status.CheckError);
        Assert.Equal("0.13.151", status.Latest);           // what it knew stays

        factory.Time.Advance(TimeSpan.FromMinutes(30));
        await updates.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(2, github.Calls);
        factory.Time.Advance(TimeSpan.FromMinutes(30));
        github.Fail = false;
        await updates.RefreshIfDueAsync(CancellationToken.None);
        Assert.Equal(3, github.Calls);
        Assert.Null(updates.Status().CheckError);

        updates.CurrentVersion = "0.13.151";
        Assert.False(updates.Status().UpdateAvailable);
    }

    [Fact]
    public async Task Only_admins_can_check_or_update_and_everyone_else_can_only_look()
    {
        using var factory = new TestServerFactory();
        Setup(factory);
        using var viewer = factory.CreateAdminClient(DeviceHaven.Server.Security.Roles.Viewer);
        using var technician = factory.CreateAdminClient(DeviceHaven.Server.Security.Roles.Technician);
        using var admin = factory.CreateAdminClient();

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/server/updates")).StatusCode);
        foreach (var client in new[] { viewer, technician })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/admin/server/updates/check", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/server/updates/install", new { backupPassword = Password })).StatusCode);
        }
        var checkedNow = await admin.PostAsync("/api/admin/server/updates/check", null);
        Assert.Equal(HttpStatusCode.OK, checkedNow.StatusCode);
        var body = await checkedNow.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("0.13.151", body.GetProperty("latest").GetString());
        Assert.True(body.GetProperty("updateAvailable").GetBoolean());
    }

    [Theory]
    [InlineData("other", "Update it the way you installed it")]
    [InlineData("msi", "running the new server installer")]
    public async Task Servers_that_cant_update_themselves_say_how_to(string method, string says)
    {
        using var factory = new TestServerFactory();
        var (updates, _) = Setup(factory, method == "msi" ? ServerUpdates.MsiInstall() : ServerUpdates.OtherInstall());
        await updates.CheckAsync(CancellationToken.None);
        using var admin = factory.CreateAdminClient();

        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/server/updates");
        var install = status.GetProperty("install");
        Assert.False(install.GetProperty("oneClick").GetBoolean());
        Assert.Contains(says, install.GetProperty("reason").GetString());
        Assert.NotEmpty(install.GetProperty("steps").EnumerateArray());

        var refused = await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { backupPassword = Password });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(says, await refused.Content.ReadAsStringAsync());
        Assert.False(File.Exists(updates.RequestPath));
    }

    [Fact]
    public async Task An_update_makes_a_backup_asks_the_helper_follows_it_and_records_the_outcome_after_the_restart()
    {
        using var factory = new TestServerFactory();
        var (updates, _) = Setup(factory);
        using var admin = factory.CreateAdminClient();

        // Nothing known yet, then no password for the backup.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { })).StatusCode);
        await updates.CheckAsync(CancellationToken.None);
        var noPassword = await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { });
        Assert.Equal(HttpStatusCode.BadRequest, noPassword.StatusCode);
        Assert.Contains("password_needed", await noPassword.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { backupPassword = "short" })).StatusCode);

        var started = await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { backupPassword = Password });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/server/updates/install", new { backupPassword = Password })).StatusCode);

        // The backup comes first, then the request: just the version number.
        for (var i = 0; i < 200 && !File.Exists(updates.RequestPath); i++) await Task.Delay(50);
        Assert.Equal("0.13.151\n", await File.ReadAllTextAsync(updates.RequestPath));
        var run = updates.Status().Run!;
        Assert.Equal("requested", run.Step);
        Assert.Null(run.Ok);
        Assert.EndsWith("-before-0.13.151.dhbackup", run.Backup);
        Assert.True(File.Exists(Path.Combine(factory.DataDirectory, "backups", run.Backup!)));

        // The helper's progress shows in the console.
        File.Delete(updates.RequestPath);   // as the helper does
        HelperSays(updates, factory, "0.13.151", "installing", null);
        Assert.Equal("installing", updates.Status().Run!.Step);

        // "Done" from the helper while the old server still runs: it's restarting.
        HelperSays(updates, factory, "0.13.151", "done", true);
        Assert.Equal("restarting", updates.Status().Run!.Step);

        // The server starts again on the new version: the outcome is recorded once.
        updates.CurrentVersion = "0.13.151";
        run = updates.Reconcile()!;
        Assert.True(run.Ok);
        Assert.Equal("done", run.Step);
        updates.Reconcile();
        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/admin/audit?take=50");
        var actions = (audit.ValueKind == JsonValueKind.Array ? audit : audit.GetProperty("entries")).EnumerateArray()
            .Select(e => e.GetProperty("action").GetString()).ToList();
        Assert.Single(actions, a => a == "server.updated");
        Assert.Contains("server.update_started", actions);
        Assert.False(updates.Status().UpdateAvailable);
    }

    [Fact]
    public async Task A_rolled_back_or_ignored_update_is_reported_as_failed()
    {
        using var factory = new TestServerFactory();
        var (updates, _) = Setup(factory);
        await updates.CheckAsync(CancellationToken.None);

        updates.Start("tests", Password);
        for (var i = 0; i < 200 && !File.Exists(updates.RequestPath); i++) await Task.Delay(50);
        File.Delete(updates.RequestPath);
        HelperSays(updates, factory, "0.13.151", "rolled-back", false);
        var run = updates.Status().Run!;
        Assert.False(run.Ok);
        Assert.Equal("rolled-back", run.Step);

        // Next time the helper never picks the request up (its .path unit isn't running).
        File.Delete(updates.HelperStatusPath);
        updates.Start("tests", Password);
        for (var i = 0; i < 200 && !File.Exists(updates.RequestPath); i++) await Task.Delay(50);
        for (var i = 0; i < 200 && updates.Status().Run!.Step != "requested"; i++) await Task.Delay(50);
        factory.Time.Advance(TimeSpan.FromMinutes(4));
        run = updates.Status().Run!;
        Assert.False(run.Ok);
        Assert.Contains("systemctl enable --now devicehaven-update.path", run.Message);
        Assert.False(File.Exists(updates.RequestPath));
    }

    [Fact]
    public async Task A_release_without_the_linux_package_isnt_installed()
    {
        using var factory = new TestServerFactory();
        var (updates, github) = Setup(factory);
        github.Json = Releases(("0.13.151", false, false));
        await updates.CheckAsync(CancellationToken.None);
        var ex = Assert.Throws<ServerUpdateException>(() => updates.Start("tests", Password));
        Assert.Equal("no_package", ex.Code);
    }
}
