using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DeviceHaven.Server.Tests;

/// <summary>Technicians and viewers limited to some groups, second-admin approvals, and Microsoft Entra ID sign-in.</summary>
public sealed class AccessTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public AccessTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();
    private AuthService Users => _factory.Services.GetRequiredService<AuthService>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26100", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    /// <summary>A signed-in person (past two-step sign-in), like the console would be.</summary>
    private HttpClient Person(string username, string role, IReadOnlyList<long>? groups = null)
    {
        var id = Users.CreateUser(username, "Correct-Horse-Battery-9", role)!.Value;
        if (groups is not null) Users.SetScope(id, groups);
        var token = Users.CreateSession(id, SessionStage.Complete, "127.0.0.1");
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{Endpoints.AuthEndpoints.SessionCookie}={token}");
        client.DefaultRequestHeaders.Add(Endpoints.AuthEndpoints.CsrfHeader, "1");
        return client;
    }

    [Fact]
    public async Task A_technician_limited_to_a_group_only_sees_and_works_on_its_pcs()
    {
        var shop = Store.CreateGroup("Shop floor")!.Value;
        var mine = await EnrollAsync("SHOP-1");
        var other = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(mine, shop);
        using var tech = Person("sam", Roles.Technician, [shop]);

        var me = await tech.GetFromJsonAsync<JsonElement>("/api/admin/me");
        Assert.Equal("technician", me.GetProperty("role").GetString());
        var devices = await tech.GetFromJsonAsync<JsonElement>("/api/admin/devices");
        Assert.Equal(["SHOP-1"], devices.EnumerateArray().Select(d => d.GetProperty("hostname").GetString()));
        Assert.Single((await tech.GetFromJsonAsync<JsonElement>("/api/admin/devices/facts")).EnumerateArray());
        Assert.Equal(["Shop floor"], (await tech.GetFromJsonAsync<JsonElement>("/api/admin/groups")).EnumerateArray().Select(g => g.GetProperty("name").GetString()));

        // The other PC doesn't exist as far as they can tell.
        Assert.Equal(HttpStatusCode.NotFound, (await tech.GetAsync($"/api/admin/devices/{other}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await tech.PostAsJsonAsync($"/api/admin/devices/{other}/commands", new { kind = CommandKinds.ScanInventory })).StatusCode);

        // Work on their own PCs: yes. "Every PC" means every PC of theirs.
        Assert.Equal(HttpStatusCode.OK,
            (await tech.PostAsJsonAsync($"/api/admin/devices/{mine}/commands", new { kind = CommandKinds.ScanInventory })).StatusCode);
        var broadcast = await tech.PostAsJsonAsync("/api/admin/commands/broadcast", new { kind = CommandKinds.ScanUpdates });
        Assert.Equal(1, (await broadcast.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        var picked = await tech.PostAsJsonAsync("/api/admin/commands/broadcast", new { kind = CommandKinds.ScanUpdates, deviceIds = new[] { other } });
        Assert.Equal(0, (await picked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        Assert.DoesNotContain(Store.ListCommands(other), c => c.Kind == CommandKinds.ScanUpdates);

        // Settings, groups, accounts and the audit log are for admins.
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PutAsJsonAsync($"/api/admin/groups/{shop}", new { name = "Shop" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/scripts", new { name = "x", body = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PutAsJsonAsync($"/api/admin/devices/{mine}/group", new { groupId = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.DeleteAsync($"/api/admin/devices/{mine}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.GetAsync("/api/admin/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Viewers_look_only_and_admins_see_every_group()
    {
        var shop = Store.CreateGroup("Shop floor")!.Value;
        var pc = await EnrollAsync("SHOP-1");
        Store.SetDeviceGroup(pc, shop);
        await EnrollAsync("OFFICE-1");

        using var viewer = Person("val", Roles.Viewer, [shop]);
        Assert.Single((await viewer.GetFromJsonAsync<JsonElement>("/api/admin/devices")).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync($"/api/admin/devices/{pc}/commands", new { kind = CommandKinds.ScanInventory })).StatusCode);

        // A limit on an admin account means nothing: admins see everything.
        using var boss = Person("alex", Roles.Admin, [shop]);
        Assert.Equal(2, (await boss.GetFromJsonAsync<JsonElement>("/api/admin/devices")).GetArrayLength());

        // Admins set the limits.
        var sam = Users.CreateUser("sam", "Correct-Horse-Battery-9", Roles.Technician)!.Value;
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/users/{sam}/scope", new { groups = new[] { shop } })).StatusCode);
        Assert.Equal([shop], Users.ListUsers().Single(u => u.Id == sam).Scope);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"/api/admin/users/{sam}/scope", new { groups = new[] { 999L } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/users/{sam}/scope", new { groups = (long[]?)null })).StatusCode);
        Assert.Null(Users.ListUsers().Single(u => u.Id == sam).Scope);
    }

    [Fact]
    public async Task Erasing_a_pc_and_big_script_runs_wait_for_a_second_admin()
    {
        var pc = await EnrollAsync("LAPTOP-9");
        await EnrollAsync("LAPTOP-10");
        Store.SaveApprovalSettings(new ApprovalSettings(Wipe: true, ScriptPcs: 1));
        using var tim = Person("tim", Roles.Admin);
        using var alex = Person("alex", Roles.Admin);

        var wipe = await tim.PostAsJsonAsync($"/api/admin/devices/{pc}/wipe", new { confirm = "LAPTOP-9" });
        Assert.Equal(HttpStatusCode.Accepted, wipe.StatusCode);
        var requestId = (await wipe.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("request").GetInt64();
        Assert.DoesNotContain(Store.ListCommands(pc), c => c.Kind == CommandKinds.Wipe);

        Assert.Equal(HttpStatusCode.Forbidden, (await tim.PostAsJsonAsync($"/api/admin/requests/{requestId}/approve", new { })).StatusCode);
        var approved = await alex.PostAsJsonAsync($"/api/admin/requests/{requestId}/approve", new { note = "Stolen, confirmed with HR" });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var wiped = Assert.Single(Store.ListCommands(pc), c => c.Kind == CommandKinds.Wipe);
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsJsonAsync($"/api/admin/requests/{requestId}/approve", new { })).StatusCode);

        // A script on 2 PCs (more than 1) waits; on 1 it doesn't.
        var big = await tim.PostAsJsonAsync("/api/admin/scripts/run", new { name = "Clear temp", body = "Remove-Item $env:TEMP\\* -Recurse", timeoutSeconds = 60 });
        Assert.Equal(HttpStatusCode.Accepted, big.StatusCode);
        var scriptRequest = (await big.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("request").GetInt64();
        var small = await tim.PostAsJsonAsync("/api/admin/scripts/run", new { name = "Clear temp", body = "Remove-Item $env:TEMP\\* -Recurse", timeoutSeconds = 60, deviceIds = new[] { pc } });
        Assert.Equal(HttpStatusCode.OK, small.StatusCode);

        var list = await alex.GetFromJsonAsync<JsonElement>("/api/admin/requests");
        var pending = list.GetProperty("requests").EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == scriptRequest);
        Assert.Contains("Remove-Item", pending.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await alex.PostAsJsonAsync($"/api/admin/requests/{scriptRequest}/reject", new { note = "Use the library script" })).StatusCode);
        Assert.Equal(1, Store.ListCommands(pc).Count(c => c.Kind == CommandKinds.RunScript));   // only the small run
        Assert.Contains("approved by alex", wiped.CreatedBy, StringComparison.Ordinal);
    }

    // ---------- Microsoft Entra ID ----------

    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string App = "66666666-7777-8888-9999-000000000000";
    private const string TechGroup = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private sealed class FakeMicrosoft(RSA key, Func<string?> nonce, Func<(string Oid, string Upn, string[] Groups)> who, TimeProvider time) : HttpMessageHandler
    {
        public string? TokenRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";
            string body;
            if (url.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
                body = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["issuer"] = issuer,
                    ["jwks_uri"] = $"https://login.microsoftonline.com/{Tenant}/discovery/v2.0/keys",
                    ["authorization_endpoint"] = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize",
                    ["token_endpoint"] = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token",
                    ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                });
            else if (url.EndsWith("/discovery/v2.0/keys", StringComparison.Ordinal))
            {
                var p = key.ExportParameters(false);
                body = JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", use = "sig", kid = "test-key", alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } } });
            }
            else if (url.EndsWith("/oauth2/v2.0/token", StringComparison.Ordinal))
            {
                TokenRequest = await request.Content!.ReadAsStringAsync(ct);
                var (oid, upn, groups) = who();
                var now = time.GetUtcNow().UtcDateTime;
                var claims = new Dictionary<string, object> { ["oid"] = oid, ["preferred_username"] = upn, ["nonce"] = nonce()!, ["tid"] = Tenant, ["groups"] = groups };
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = issuer, Audience = App, Claims = claims, IssuedAt = now, NotBefore = now, Expires = now.AddHours(1),
                    SigningCredentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256),
                });
                body = JsonSerializer.Serialize(new { id_token = token, token_type = "Bearer" });
            }
            else return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    [Fact]
    public async Task People_sign_in_with_microsoft_and_get_the_role_their_group_gives()
    {
        using var rsa = RSA.Create(2048);
        string? nonce = null;
        var person = ("oid-sam", "sam@contoso.com", new[] { TechGroup });
        var microsoft = new FakeMicrosoft(rsa, () => nonce, () => person, _factory.Time);
        var entra = _factory.Services.GetRequiredService<EntraSignIn>();
        entra.HandlerOverride = microsoft;

        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/sign-in/microsoft", new { enabled = true, tenantId = Tenant, clientId = App })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/sign-in/microsoft",
            new { enabled = true, tenantId = Tenant, clientId = App, clientSecret = "very-secret", technicianGroup = TechGroup })).StatusCode);
        Assert.DoesNotContain("very-secret", Store.GetSettingJson("entra.settings")!, StringComparison.Ordinal);

        Users.CreateUser("tim", "Correct-Horse-Battery-9", Roles.Admin);   // set up already
        using var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true, AllowAutoRedirect = false });
        Assert.True((await browser.GetFromJsonAsync<JsonElement>("/api/auth/status")).GetProperty("microsoft").GetBoolean());

        var start = await browser.GetAsync("/api/auth/microsoft/start");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var go = start.Headers.Location!;
        Assert.StartsWith($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize", go.ToString(), StringComparison.Ordinal);
        var q = Query(go);
        Assert.Equal(App, q["client_id"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("https://localhost/api/auth/microsoft/callback", q["redirect_uri"]);
        nonce = q["nonce"];

        // A forged state is turned away.
        var forged = await browser.GetAsync($"/api/auth/microsoft/callback?code=abc&state=nope");
        Assert.Contains("signin_error", forged.Headers.Location!.ToString(), StringComparison.Ordinal);

        start = await browser.GetAsync("/api/auth/microsoft/start");
        q = Query(start.Headers.Location!);
        nonce = q["nonce"];
        var back = await browser.GetAsync($"/api/auth/microsoft/callback?code=abc&state={Uri.EscapeDataString(q["state"])}");
        Assert.Equal("/", back.Headers.Location!.ToString());
        Assert.Contains("code_verifier=", microsoft.TokenRequest, StringComparison.Ordinal);
        Assert.Contains("client_secret=very-secret", microsoft.TokenRequest, StringComparison.Ordinal);

        var me = await browser.GetFromJsonAsync<JsonElement>("/api/admin/me");
        Assert.Equal(("sam@contoso.com", "technician"), (me.GetProperty("name").GetString(), me.GetProperty("role").GetString()));
        Assert.True(Users.ListUsers().Single(u => u.Username == "sam@contoso.com").Microsoft);

        // Someone with no DeviceHaven role and no account can't get in.
        person = ("oid-eve", "eve@contoso.com", Array.Empty<string>());
        using var stranger = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true, AllowAutoRedirect = false });
        q = Query((await stranger.GetAsync("/api/auth/microsoft/start")).Headers.Location!);
        nonce = q["nonce"];
        var refused = await stranger.GetAsync($"/api/auth/microsoft/callback?code=abc&state={Uri.EscapeDataString(q["state"])}");
        Assert.Contains("isn%27t%20allowed", refused.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/admin/me")).StatusCode);
    }

    [Fact]
    public void Roles_come_from_app_roles_or_groups_strongest_first()
    {
        var s = new EntraSettings(AdminGroup: "A", TechnicianGroup: "T", ViewerGroup: "V");
        Assert.Equal(Roles.Admin, EntraSignIn.RoleFrom(s, ["DeviceHaven.Admin"], []));
        Assert.Equal(Roles.Admin, EntraSignIn.RoleFrom(s, [], ["v", "a"]));
        Assert.Equal(Roles.Technician, EntraSignIn.RoleFrom(s, ["DeviceHaven.Viewer"], ["T"]));
        Assert.Equal(Roles.Viewer, EntraSignIn.RoleFrom(s, ["viewer"], []));
        Assert.Null(EntraSignIn.RoleFrom(s, ["SomethingElse"], ["X"]));
    }
}
