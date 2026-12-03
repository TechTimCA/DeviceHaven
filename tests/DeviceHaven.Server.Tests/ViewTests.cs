using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>The device list's extra columns, and saved views that are personal or shared.</summary>
public sealed class ViewTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public ViewTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26300", "0.12.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    [Fact]
    public async Task Device_facts_come_from_the_inventory_and_follow_its_changes()
    {
        var id = await EnrollAsync("FACTS-PC");
        var blank = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/devices/facts");
        var none = blank.EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("model").ValueKind);

        var inventory = ServerSecurityTests.SampleInventory() with
        {
            Manufacturer = "Dell Inc.", Model = "Latitude 7450", SerialNumber = "ABC1234", LoggedOnUser = @"OFFICE\sam",
            TotalMemoryBytes = 16L * 1_073_741_824,
            Disks = [new DiskInfo(@"C:\", 500L * 1_073_741_824, 125L * 1_073_741_824, true)],
            DefenderRealTimeOn = false,
        };
        Store.RecordCheckIn(id, "0.12.0", "10.0.0.5", inventory, InventoryHash.Compute(inventory));

        var facts = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/devices/facts"))
            .EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == id);
        Assert.Equal("Dell Inc.", facts.GetProperty("manufacturer").GetString());
        Assert.Equal("Latitude 7450", facts.GetProperty("model").GetString());
        Assert.Equal("ABC1234", facts.GetProperty("serial").GetString());
        Assert.Equal(@"OFFICE\sam", facts.GetProperty("loggedOnUser").GetString());
        Assert.Equal(16, facts.GetProperty("memoryGb").GetDouble());
        Assert.Equal(25, facts.GetProperty("diskFreePercent").GetInt32());
        Assert.True(facts.GetProperty("bitLocker").GetBoolean());
        Assert.False(facts.GetProperty("defender").GetBoolean());

        // A new inventory replaces the cached facts.
        var moved = inventory with { LoggedOnUser = @"OFFICE\alex" };
        Store.RecordCheckIn(id, "0.12.0", "10.0.0.5", moved, InventoryHash.Compute(moved));
        facts = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/devices/facts"))
            .EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == id);
        Assert.Equal(@"OFFICE\alex", facts.GetProperty("loggedOnUser").GetString());
    }

    [Fact]
    public async Task Views_are_personal_unless_an_admin_shares_them()
    {
        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        var state = new { filter = "offline", columns = new[] { "name", "model" }, sort = "lastSeen" };

        // Viewers may keep their own views, but not share them.
        var mine = await viewer.PostAsJsonAsync("/api/admin/views/devices", new { name = "My offline PCs", shared = false, state });
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        var mineId = (await mine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync("/api/admin/views/devices", new { name = "For everyone", shared = true, state })).StatusCode);

        // Saving again under the same name updates the view rather than adding another.
        var again = await viewer.PostAsJsonAsync("/api/admin/views/devices", new { name = "my offline pcs", shared = false, state = new { filter = "all" } });
        Assert.Equal(mineId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64());

        // An admin's shared view shows for everyone; the viewer's own view doesn't show for the admin.
        var shared = await _admin.PostAsJsonAsync("/api/admin/views/devices", new { name = "Laptops", shared = true, state });
        Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
        var sharedId = (await shared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        var viewerList = await viewer.GetFromJsonAsync<JsonElement>("/api/admin/views/devices");
        Assert.Equal(["Laptops", "my offline pcs"], viewerList.EnumerateArray().Select(v => v.GetProperty("name").GetString()!).ToArray());
        Assert.Equal("all", viewerList.EnumerateArray().Last().GetProperty("state").GetProperty("filter").GetString());
        var adminList = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/views/devices");
        Assert.Equal(["Laptops"], adminList.EnumerateArray().Select(v => v.GetProperty("name").GetString()!).ToArray());

        // Someone else's shared name can't be taken, and only the owner (or an admin, for shared views) can delete.
        Assert.Equal(HttpStatusCode.Conflict,
            (await viewer.PostAsJsonAsync("/api/admin/views/devices", new { name = "laptops", shared = false, state })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/admin/views/{sharedId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _admin.DeleteAsync($"/api/admin/views/{mineId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.DeleteAsync($"/api/admin/views/{mineId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/views/{sharedId}")).StatusCode);

        // Bad input is turned away.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PostAsJsonAsync("/api/admin/views/devices", new { name = "", shared = false, state })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PostAsJsonAsync("/api/admin/views/Devices!", new { name = "x", shared = false, state })).StatusCode);

        // Viewers still can't change anything else.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/groups", new { name = "Nope" })).StatusCode);
    }
}
