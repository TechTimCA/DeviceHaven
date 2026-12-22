using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Drivers, BIOS and firmware: reading the makers' reports, and what each ring does with them.</summary>
public sealed class DriverUpdateTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public DriverUpdateTests() => _admin = _factory.CreateAdminClient();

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
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26100", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private static readonly WindowsUpdate Driver = new("99999999-2222-3333-4444-555555555555", "Intel - Net - 23.1", null, null, ["Drivers"], 1, true);
    private static readonly WindowsUpdate Bios = new("dell:bios:all:ABC12", "Latitude 7440 System BIOS 1.15.0", null, null, ["Drivers", "BIOS", "Urgency: Critical"], 1, true);

    private void Ring(RingSettings settings)
    {
        var ring = Store.ListRingsRaw().Single(r => r.IsDefault);
        Assert.Null(Store.SaveRing(ring.Id, new RingSave(ring.Name, null, settings, ring.Assigned), "tim"));
    }

    private void Report(Guid pc) => Store.SaveUpdateReport(pc, new UpdateReport([], [Driver, Bios], _factory.Time.GetUtcNow(), false), Guid.NewGuid().ToString());

    private string[] Approved(Guid pc) => Store.GetDeviceUpdates(pc).Updates.Where(u => u.ApprovalStatus == "approved").Select(u => u.Key).ToArray();

    [Fact]
    public void Dells_report_becomes_items_its_tool_can_install_on_their_own()
    {
        var items = DriverTools.ReadDellReport("""
            <?xml version="1.0" encoding="utf-8"?>
            <updates>
              <update release="ABC12" name="Latitude 7440 System BIOS" version="1.15.0" date="2026-11-02" urgency="Urgent" type="BIOS" category="BIOS" bytes="30000000" />
              <update><release>N1</release><name>Intel Wi-Fi Driver</name><version>23.1</version><urgency>Recommended</urgency><type>Driver</type><category>Network</category><bytes>10</bytes></update>
              <update><release>N2</release><name>Realtek Ethernet Driver</name><version>10.6</version><urgency>Optional</urgency><type>Driver</type><category>Network</category><bytes>5</bytes></update>
              <update release="A1" name="Dell Optimizer" version="6" urgency="Optional" type="Application" category="Application" />
            </updates>
            """);
        Assert.Equal(2, items.Count);
        var bios = items.Single(i => i.Kind == "BIOS");
        Assert.Equal("dell:bios:all:ABC12", bios.Key);
        Assert.Equal("Latitude 7440 System BIOS 1.15.0", bios.Title);
        Assert.True(bios.IsFirmware);
        Assert.Contains("-updateType=bios", bios.InstallArguments);
        Assert.Contains("-reboot=disable", bios.InstallArguments);
        var net = items.Single(i => i.Kind == "Driver");
        Assert.Equal("Intel Wi-Fi Driver 23.1 and Realtek Ethernet Driver 10.6", net.Title);   // Dell's tool can't tell them apart
        Assert.Equal(("dell:driver:network:N1+N2", "Recommended", 15L), (net.Key, net.Urgency, net.SizeBytes!.Value));
        Assert.Contains("-updateDeviceCategory=network", net.InstallArguments);
        Assert.Null(net.ToUpdate().Severity);   // drivers don't count as missing security updates
        Assert.Throws<System.Xml.XmlException>(() => DriverTools.ReadDellReport("<!DOCTYPE x [<!ENTITY a SYSTEM \"file:///etc/passwd\">]><updates>&a;</updates>"));
    }

    [Fact]
    public void Hps_report_becomes_one_item_per_softpaq()
    {
        var items = DriverTools.ReadHpReport("""
            {"HPIA":{"ExitCode":0,"Recommendations":[
              {"Name":"HP BIOS and System Firmware (U70)","RecommendationValue":"Critical","SoftPaqId":"sp155001","ReferenceVersion":"01.09.00","TargetVersion":"01.05.00"},
              {"Name":"Intel WLAN Driver","RecommendationValue":"Routine","SoftPaqId":"155002","ReferenceVersion":"23.10"},
              {"Name":"No number"}]}}
            """);
        Assert.Equal(["hp:sp155001", "hp:sp155002"], items.Select(i => i.Key));
        Assert.Equal(["BIOS", "Driver"], items.Select(i => i.Kind));
        Assert.Equal("Intel WLAN Driver 23.10", items[1].Title);
        Assert.Contains(@"/SPList:C:\w\l.txt", DriverTools.HpInstallArguments(@"C:\w\l.txt", @"C:\w"));
        Assert.Empty(DriverTools.ReadHpReport("{}"));
    }

    [Fact]
    public async Task A_ring_can_install_drivers_by_itself_while_bios_updates_wait()
    {
        var pc = await EnrollAsync("PC-1");
        Ring(new RingSettings(Drivers: DriverModes.Auto, DriverDelayDays: 3));
        Report(pc);
        Store.AutoApprove(pc);
        Assert.Empty(Approved(pc));   // still waiting its 3 days
        _factory.Time.Advance(TimeSpan.FromDays(3));
        Store.AutoApprove(pc);
        Assert.Equal([Driver.UpdateId], Approved(pc));

        Ring(new RingSettings(Firmware: DriverModes.Auto));
        Store.AutoApprove(pc);
        Assert.Equal(2, Approved(pc).Length);
    }

    [Fact]
    public async Task The_page_lists_them_apart_from_quality_updates_with_where_they_come_from()
    {
        var pc = await EnrollAsync("PC-1");
        Ring(new RingSettings(Drivers: DriverModes.Never));
        Report(pc);

        var view = (await _admin.GetFromJsonAsync<DriverUpdatesView>("/api/admin/updates/drivers", Web))!;
        var bios = view.Updates.Single(u => u.Kind == "BIOS");
        Assert.Equal(("Dell Command | Update", "Critical", "approve"), (bios.Source, bios.Urgency, bios.Update.Rings.Single().State));
        Assert.Equal("PC-1", bios.Pcs.Single().Hostname);
        var driver = view.Updates.Single(u => u.Kind == "Driver");
        Assert.Equal(("Windows Update", "off"), (driver.Source, driver.Update.Rings.Single().State));

        Assert.Empty((await _admin.GetFromJsonAsync<QualityUpdatesView>("/api/admin/updates/quality", Web))!.Updates);
        var overview = (await _admin.GetFromJsonAsync<UpdatesOverview>("/api/admin/updates/overview", Web))!;
        Assert.Equal(1, overview.UpToDate);   // waiting drivers don't make a PC "behind"

        (await _admin.PostAsJsonAsync("/api/admin/updates/quality/approve", new { key = Bios.UpdateId })).EnsureSuccessStatusCode();
        Assert.Equal([Bios.UpdateId], Approved(pc));
    }

    [Fact]
    public async Task Checking_the_makers_tools_only_asks_dell_and_hp_pcs()
    {
        var dell = await EnrollAsync("DELL");
        var other = await EnrollAsync("OTHER");
        foreach (var (id, maker) in new[] { (dell, "Dell Inc."), (other, "ASUS") })
        {
            var inventory = ServerSecurityTests.SampleInventory() with { Hostname = id == dell ? "DELL" : "OTHER", Manufacturer = maker, Model = "Latitude 7440" };
            Store.RecordCheckIn(id, "0.13.0", "192.168.1.9", inventory, InventoryHash.Compute(inventory), _factory.Time.GetUtcNow());
        }
        Assert.Equal("DELL", Assert.Single(Store.ListDriverUpdates().MakerPcs).Hostname);
        (await _admin.PostAsync("/api/admin/updates/drivers/scan", null)).EnsureSuccessStatusCode();
        Assert.Contains(Store.ListCommands(dell), c => c.Kind == CommandKinds.ScanVendorUpdates);
        Assert.DoesNotContain(Store.ListCommands(other), c => c.Kind == CommandKinds.ScanVendorUpdates);
    }
}
