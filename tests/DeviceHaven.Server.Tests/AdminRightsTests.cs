using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

public sealed class AdminRightsTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public AdminRightsTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private static readonly AdminMember BuiltIn = new("S-1-5-21-1-2-3-500", @"PC1\Administrator");
    private static readonly AdminMember DomainAdmins = new("S-1-5-21-9-8-7-512", @"OFFICE\Domain Admins");
    private static readonly AdminMember ItGroup = new("S-1-5-21-9-8-7-1105", @"OFFICE\IT Admins");
    private static readonly AdminMember Sam = new("S-1-5-21-1-2-3-1001", @"PC1\sam");
    private static readonly AdminMember EntraRole = new("S-1-12-1-111-222-333-444", "");
    private static readonly AdminMember EntraUser = new("S-1-12-1-555-666-777-888", @"AzureAD\TimMason");
    private static readonly AdminMember Laps = new("S-1-5-21-1-2-3-1002", @"PC1\DHAdmin");

    [Fact]
    public void Only_allowed_accounts_stay_and_the_safety_nets_hold()
    {
        var members = new[] { BuiltIn, DomainAdmins, ItGroup, Sam, EntraRole, EntraUser, Laps };
        var now = DateTimeOffset.UtcNow;

        var (remove, problem) = AdminRules.Decide(members, new AdminRightsSetting([@"OFFICE\IT Admins"], KeepEntraRoles: true, ManagedAccount: "DHAdmin"), [], now);
        Assert.Null(problem);
        Assert.Equal([Sam, EntraUser], remove);

        // A temporary grant keeps sam until it ends; a bare name matches the account on any PC.
        (remove, _) = AdminRules.Decide(members, new AdminRightsSetting(["timmason"], KeepEntraRoles: false), [new TempAdmin(@"PC1\sam", now.AddHours(1))], now);
        Assert.Equal([ItGroup, EntraRole, Laps], remove);
        (remove, _) = AdminRules.Decide(members, new AdminRightsSetting(["timmason"], KeepEntraRoles: false), [new TempAdmin(@"PC1\sam", now.AddHours(-1))], now);
        Assert.Contains(Sam, remove);

        // Nobody DeviceHaven can vouch for would be left: remove nothing, and say so.
        (remove, problem) = AdminRules.Decide([BuiltIn, Sam, EntraRole], new AdminRightsSetting([@"OFFICE\IT Admins"]), [], now);
        Assert.Empty(remove);
        Assert.Contains("nobody was removed", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Groups_send_allowed_admins_and_temporary_grants_are_checked()
    {
        var policy = new { adminPassword = new { enabled = true, account = "DHAdmin" }, adminRights = new { enabled = true, allowed = new[] { @"OFFICE\IT Admins", "bad|name" } } };
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy })).StatusCode);
        var store = _factory.Services.GetRequiredService<Store>();
        var sent = PolicyCatalog.Resolve(store.ListGroups().First(g => g.Id == 1).Policy).AdminRights!;
        Assert.Equal([@"OFFICE\IT Admins"], sent.Allowed);
        Assert.Equal("DHAdmin", sent.ManagedAccount);
        Assert.True(sent.KeepEntraRoles);

        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var enrolled = await (await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "PC1", "Windows 11 Pro", "10.0.26300", "0.11.0"))).Content.ReadFromJsonAsync<EnrollResponse>();
        var id = enrolled!.DeviceId;
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/admin-grant", new { account = @"OFFICE\sam", minutes = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/admin-grant", new { account = @"OFFICE\sam", minutes = 60 })).StatusCode);
        Assert.Contains(store.ListCommands(id), c => c.Kind == CommandKinds.AdminGrant && c.Payload!.Contains("sam", StringComparison.Ordinal));
        Assert.Contains("device.admin_granted", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }
}
