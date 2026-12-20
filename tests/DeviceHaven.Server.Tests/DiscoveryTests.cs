using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Discovery;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DeviceHaven.Server.Tests;

/// <summary>Network discovery: finding devices DeviceHaven doesn't manage. The network itself is faked.</summary>
public sealed class DiscoveryTests : IDisposable
{
    private readonly FakeProbe _probe = new();
    private readonly TestServerFactory _factory;
    private readonly HttpClient _admin;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public DiscoveryTests()
    {
        _factory = new TestServerFactory(services: s =>
        {
            s.RemoveAll<INetworkProbe>();
            s.AddSingleton<INetworkProbe>(_probe);
        });
        _admin = _factory.CreateAdminClient();
        // A small made-up maker list where the server keeps the downloaded one.
        var folder = Path.Combine(_factory.DataDirectory, "discovery");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "oui.csv"),
            "Registry,Assignment,Organization Name,Organization Address\n" +
            "MA-L,A4BB6D,Example Computers Inc.,1 Example Road\n" +
            "MA-L,3C2AF4,\"Brother Industries, LTD.\",2 Example Road\n" +
            "MA-L,F09FC2,\"Ubiquiti Inc\",3 Example Road\n");
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    /// <summary>A network that answers exactly as told.</summary>
    private sealed class FakeProbe : INetworkProbe
    {
        public ConcurrentDictionary<string, ProbeHit> Hosts { get; } = new();
        public Dictionary<string, string> Arp { get; } = [];
        public Dictionary<string, string> Names { get; } = [];
        public List<(IPAddress, int)> Own { get; } = [];
        public ConcurrentBag<string> Probed { get; } = [];

        public Task<ProbeHit> ProbeAsync(IPAddress address, IReadOnlyList<int> ports, CancellationToken ct)
        {
            Probed.Add(address.ToString());
            return Task.FromResult(Hosts.TryGetValue(address.ToString(), out var hit)
                ? hit with { OpenPorts = hit.OpenPorts.Where(ports.Contains).ToList() }
                : new ProbeHit(false, []));
        }

        public IReadOnlyDictionary<string, string> Neighbours() => Arp;
        public Task<string?> NameOfAsync(IPAddress address, CancellationToken ct) => Task.FromResult(Names.GetValueOrDefault(address.ToString()));
        public IReadOnlyList<(IPAddress Address, int Prefix)> LocalAddresses() => Own;
    }

    private void MadeUpNetwork()
    {
        _probe.Hosts["192.168.10.25"] = new(true, [445, 3389]);                      // a PC DeviceHaven manages
        _probe.Arp["192.168.10.25"] = "A4:BB:6D:12:34:56";
        _probe.Hosts["192.168.10.30"] = new(true, [631, 9100, 80]);                  // a printer
        _probe.Arp["192.168.10.30"] = "3C:2A:F4:00:00:01";
        _probe.Names["192.168.10.30"] = "printer.example.lan";
        _probe.Hosts["192.168.10.12"] = new(true, [22, 443, 8006]);                  // a Proxmox host
        _probe.Arp["192.168.10.12"] = "BC:24:11:AA:BB:01";
        _probe.Arp["192.168.10.50"] = "F0:9F:C2:00:00:02";                           // answers nothing but ARP
        _probe.Arp["192.168.20.5"] = "00:11:22:33:44:55";                            // another network: not scanned
        _probe.Hosts["192.168.10.2"] = new(true, [443]);                             // the server itself
        _probe.Own.Add((IPAddress.Parse("192.168.10.2"), 24));
    }

    private sealed record Pc(Guid Id, string Token);

    private async Task<Pc> EnrollAsync(string host, InventorySnapshot? inventory = null)
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Microsoft Windows 11 Pro", "10.0.26200", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var pc = new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
        if (inventory is not null)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
            {
                Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"), inventory), ProtocolJson.Default.CheckInRequest),
            };
            m.Headers.Authorization = new("Bearer", pc.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        return pc;
    }

    private async Task<IReadOnlyList<AgentCommand>> TakeCommandsAsync(Pc pc)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        return (await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!.Commands;
    }

    private async Task ScanAsync(params string[] networks)
    {
        var res = await _admin.PostAsJsonAsync("/api/admin/discovery/scan", new { networks });
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var running = _factory.Services.GetRequiredService<NetworkDiscovery>().Running;
        Assert.NotNull(running);
        await running.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<JsonElement> PageAsync() =>
        (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/discovery"))!;

    private static JsonElement Row(JsonElement page, string ip) =>
        page.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("ip").GetString() == ip);

    // ---------- Networks ----------

    [Theory]
    [InlineData("192.168.1.0/24", "192.168.1.0/24", 254)]
    [InlineData("192.168.1.77/24", "192.168.1.0/24", 254)]      // tidied to the network
    [InlineData("10.20.0.0/22", "10.20.0.0/22", 1022)]           // the biggest allowed
    [InlineData("172.16.5.9", "172.16.5.9/32", 1)]               // one address
    [InlineData(" 192.168.1.128/25 ", "192.168.1.128/25", 126)]
    public void Networks_up_to_a_slash_22_are_accepted(string text, string expected, int hosts)
    {
        var (range, error) = Ipv4Range.Parse(text);
        Assert.Null(error);
        Assert.Equal(expected, range!.Value.ToString());
        Assert.Equal(hosts, range.Value.HostCount);
        Assert.Equal(hosts, range.Value.Hosts().Count());
    }

    [Theory]
    [InlineData("10.0.0.0/21", "too big")]
    [InlineData("10.0.0.0/8", "too big")]
    [InlineData("8.8.8.0/24", "isn't a private network")]
    [InlineData("172.32.0.0/24", "isn't a private network")]
    [InlineData("192.168.1.0/33", "between 22 and 32")]
    [InlineData("192.168.1/24", "isn't a network")]
    [InlineData("my-network", "isn't a network")]
    public void Big_public_or_mistyped_networks_are_refused(string text, string reason)
    {
        var (range, error) = Ipv4Range.Parse(text);
        Assert.Null(range);
        Assert.Contains(reason, error);
    }

    [Fact]
    public void A_list_of_networks_has_limits()
    {
        var (ranges, error) = Ipv4Range.ParseList(["192.168.1.0/24, 192.168.2.0/24", "192.168.1.5/24\n10.0.0.0/24"]);
        Assert.Null(error);
        Assert.Equal(["192.168.1.0/24", "192.168.2.0/24", "10.0.0.0/24"], ranges.Select(r => r.ToString()));

        var (_, tooMany) = Ipv4Range.ParseList(Enumerable.Range(1, 9).Select(i => $"192.168.{i}.0/24"));
        Assert.Contains("8", tooMany);
        var (_, tooBig) = Ipv4Range.ParseList(["10.0.0.0/22", "10.0.4.0/22", "10.0.8.0/22", "10.0.12.0/22", "10.0.16.0/24"]);
        Assert.NotNull(tooBig);
        var (_, bad) = Ipv4Range.ParseList(["192.168.1.0/24", "8.8.8.8"]);
        Assert.Contains("8.8.8.8", bad);
    }

    [Fact]
    public void A_big_network_is_cut_to_the_slash_24_around_the_address()
    {
        Assert.Equal("10.1.2.0/24", Ipv4Range.Around(IPAddress.Parse("10.1.2.3"), 16)!.Value.ToString());
        Assert.Equal("192.168.4.0/22", Ipv4Range.Around(IPAddress.Parse("192.168.5.9"), 22)!.Value.ToString());
        Assert.True(Ipv4Range.Parse("192.168.1.0/24").Range!.Value.Contains(IPAddress.Parse("192.168.1.200")));
        Assert.False(Ipv4Range.Parse("192.168.1.0/24").Range!.Value.Contains(IPAddress.Parse("192.168.2.1")));
    }

    // ---------- What kind of device ----------

    [Theory]
    [InlineData(new[] { 22, 443, 8006 }, null, null, DeviceKinds.Proxmox)]
    [InlineData(new[] { 445, 3389 }, null, null, DeviceKinds.Windows)]
    [InlineData(new[] { 445 }, null, null, DeviceKinds.Windows)]
    [InlineData(new[] { 22, 445 }, null, null, DeviceKinds.Linux)]               // Samba on Linux
    [InlineData(new[] { 9100 }, null, null, DeviceKinds.Printer)]
    [InlineData(new[] { 631, 80 }, null, null, DeviceKinds.Printer)]
    [InlineData(new int[0], "Brother Industries", null, DeviceKinds.Printer)]
    [InlineData(new[] { 62078 }, null, null, DeviceKinds.Apple)]
    [InlineData(new int[0], "Apple", null, DeviceKinds.Apple)]
    [InlineData(new[] { 22, 443 }, "Ubiquiti", null, DeviceKinds.Network)]
    [InlineData(new[] { 80, 443 }, "Synology", null, DeviceKinds.Network)]
    [InlineData(new[] { 22 }, null, null, DeviceKinds.Linux)]
    [InlineData(new int[0], "Raspberry Pi Trading", null, DeviceKinds.Linux)]
    [InlineData(new int[0], null, "DESKTOP-AB12CD", DeviceKinds.Windows)]
    [InlineData(new[] { 80 }, null, null, DeviceKinds.Unknown)]
    [InlineData(new int[0], null, null, DeviceKinds.Unknown)]
    public void The_kind_is_guessed_from_ports_maker_and_name(int[] ports, string? vendor, string? hostname, string kind) =>
        Assert.Equal(kind, DeviceKinds.Guess(ports, vendor, hostname));

    [Fact]
    public void Mac_addresses_are_tidied_and_random_ones_spotted()
    {
        Assert.Equal("A4:BB:6D:12:34:56", DeviceKinds.Mac("a4-bb-6d-12-34-56"));
        Assert.Null(DeviceKinds.Mac("not a mac"));
        Assert.True(DeviceKinds.IsRandomMac("DA:11:22:33:44:55"));
        Assert.False(DeviceKinds.IsRandomMac("A4:BB:6D:12:34:56"));
    }

    [Fact]
    public void Maker_names_come_from_the_ieee_list()
    {
        var list = OuiVendors.Parse("Registry,Assignment,Organization Name,Organization Address\nMA-L,3C2AF4,\"Brother Industries, LTD.\",\"1, Example\"\nMA-L,XYZ,Bad,\nMA-L,A4BB6D,Example Computers Inc.,x\n");
        Assert.Equal(2, list.Count);
        Assert.Equal("Brother Industries", list["3C2AF4"]);
        Assert.Equal("Example Computers", list["a4bb6d"]);
    }

    // ---------- Matching ----------

    [Fact]
    public void A_device_matches_a_managed_pc_by_its_card_then_by_its_address()
    {
        var a = new ManagedAddresses(Guid.NewGuid(), "PC-A", new HashSet<string> { "A4:BB:6D:12:34:56" }, new HashSet<string> { "192.168.1.10" });
        var b = new ManagedAddresses(Guid.NewGuid(), "PC-B", new HashSet<string>(), new HashSet<string> { "192.168.1.20" });
        var c = new ManagedAddresses(Guid.NewGuid(), "PC-C", new HashSet<string>(), new HashSet<string> { "192.168.1.20" });
        IReadOnlyList<ManagedAddresses> managed = [a, b];

        Assert.Same(a, DiscoveryMatch.Find(managed, "a4-bb-6d-12-34-56", "192.168.1.99"));   // the card wins, wherever it is
        Assert.Same(a, DiscoveryMatch.Find(managed, null, "192.168.1.10"));                  // no card seen: the address does
        Assert.Null(DiscoveryMatch.Find(managed, "00:11:22:33:44:55", "192.168.1.10"));      // a different card at PC-A's old address
        Assert.Same(b, DiscoveryMatch.Find(managed, "00:11:22:33:44:55", "192.168.1.20"));   // PC-B reports no cards
        Assert.Null(DiscoveryMatch.Find([a, b, c], null, "192.168.1.20"));                    // two PCs claim it: no match
        Assert.Null(DiscoveryMatch.Find(managed, null, null));
    }

    // ---------- Scanning ----------

    [Fact]
    public async Task A_scan_finds_devices_and_marks_which_are_managed()
    {
        MadeUpNetwork();
        await EnrollAsync("OFFICE-PC", ServerSecurityTests.SampleInventory());
        await ScanAsync("192.168.10.0/26");

        Assert.Equal(62, _probe.Probed.Distinct().Count());
        var page = await PageAsync();
        var ips = page.GetProperty("devices").EnumerateArray().Select(d => d.GetProperty("ip").GetString()).Order().ToList();
        Assert.Equal(["192.168.10.12", "192.168.10.25", "192.168.10.30", "192.168.10.50"], ips);   // not the server, not another network

        var pc = Row(page, "192.168.10.25");
        Assert.Equal("managed", pc.GetProperty("status").GetString());
        Assert.Equal("OFFICE-PC-01", pc.GetProperty("deviceName").GetString());   // the name it reports
        Assert.Equal("windows", pc.GetProperty("kind").GetString());
        Assert.Equal("Example Computers", pc.GetProperty("vendor").GetString());

        var printer = Row(page, "192.168.10.30");
        Assert.Equal("unmanaged", printer.GetProperty("status").GetString());
        Assert.Equal("printer", printer.GetProperty("kind").GetString());
        Assert.Equal("printer.example.lan", printer.GetProperty("name").GetString());
        Assert.Equal("Brother Industries", printer.GetProperty("vendor").GetString());
        Assert.Equal([80, 631, 9100], printer.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()).Order());
        Assert.Equal("192.168.10.0/26", printer.GetProperty("network").GetString());
        Assert.True(printer.GetProperty("new").GetBoolean());

        Assert.Equal("proxmox", Row(page, "192.168.10.12").GetProperty("kind").GetString());
        Assert.Equal("network", Row(page, "192.168.10.50").GetProperty("kind").GetString());

        var counts = page.GetProperty("counts");
        Assert.Equal(4, counts.GetProperty("found").GetInt32());
        Assert.Equal(1, counts.GetProperty("managed").GetInt32());
        Assert.Equal(3, counts.GetProperty("unmanaged").GetInt32());
        Assert.Equal(3, counts.GetProperty("newThisWeek").GetInt32());
        var last = page.GetProperty("lastScan");
        Assert.Equal(4, last.GetProperty("found").GetInt32());
        Assert.Equal(62, last.GetProperty("addresses").GetInt32());
    }

    [Fact]
    public async Task A_device_found_again_keeps_when_it_was_first_seen()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        var first = Row(await PageAsync(), "192.168.10.30").GetProperty("firstSeen").GetDateTimeOffset();

        _factory.Time.Advance(TimeSpan.FromDays(8));
        _probe.Hosts["192.168.10.30"] = new(true, [9100]);
        _probe.Arp.Remove("192.168.10.30");
        _probe.Arp["192.168.10.31"] = "3C:2A:F4:00:00:01";                // the printer moved address
        _probe.Hosts["192.168.10.31"] = _probe.Hosts["192.168.10.30"];
        _probe.Hosts.TryRemove("192.168.10.30", out _);
        await ScanAsync("192.168.10.0/26");

        var page = await PageAsync();
        var printer = Row(page, "192.168.10.31");
        Assert.Equal(first, printer.GetProperty("firstSeen").GetDateTimeOffset());
        Assert.True(printer.GetProperty("lastSeen").GetDateTimeOffset() > first);
        Assert.False(printer.GetProperty("new").GetBoolean());
        Assert.Equal("printer.example.lan", printer.GetProperty("hostname").GetString());   // what it was called is kept
        Assert.DoesNotContain(page.GetProperty("devices").EnumerateArray(), d => d.GetProperty("ip").GetString() == "192.168.10.30");
        Assert.Equal(0, page.GetProperty("counts").GetProperty("newThisWeek").GetInt32());
    }

    [Fact]
    public async Task Without_networks_set_the_server_scans_its_own()
    {
        _probe.Own.Add((IPAddress.Parse("192.168.30.4"), 24));
        _probe.Hosts["192.168.30.9"] = new(true, [22]);
        var page = await PageAsync();
        Assert.Equal(["192.168.30.0/24"], page.GetProperty("defaultNetworks").EnumerateArray().Select(n => n.GetString()));
        await ScanAsync();
        Assert.Equal("linux", Row(await PageAsync(), "192.168.30.9").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_proxy_answering_for_every_address_is_not_taken_for_devices()
    {
        for (var i = 1; i <= 14; i++) _probe.Hosts[$"192.168.40.{i}"] = new(false, [80, 443]);   // every address "answers" on the web ports
        _probe.Hosts["192.168.40.5"] = new(true, [80, 443]);                                     // this one also replies to ping
        _probe.Arp["192.168.40.9"] = "00:11:22:33:44:99";                                         // and this one is in the ARP table
        _probe.Hosts["192.168.40.11"] = new(false, [22, 80]);                                    // and this one has SSH
        await ScanAsync("192.168.40.0/28");
        var page = await PageAsync();
        Assert.Equal(["192.168.40.11", "192.168.40.5", "192.168.40.9"],
            page.GetProperty("devices").EnumerateArray().Select(d => d.GetProperty("ip").GetString()).Order());
        Assert.Contains("proxy or firewall", page.GetProperty("lastScan").GetProperty("note").GetString());

        // A busy network where many devices do serve web pages is left alone.
        _probe.Hosts.Clear();
        _probe.Arp.Clear();
        for (var i = 1; i <= 10; i++) _probe.Hosts[$"192.168.41.{i}"] = new(false, [443]);
        await ScanAsync("192.168.41.0/28");
        page = await PageAsync();
        Assert.Equal(10, page.GetProperty("devices").EnumerateArray().Count(d => d.GetProperty("ip").GetString()!.StartsWith("192.168.41.", StringComparison.Ordinal)));
        Assert.Equal(JsonValueKind.Null, page.GetProperty("lastScan").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task Scans_and_settings_refuse_networks_that_are_too_big_or_public()
    {
        var big = await _admin.PostAsJsonAsync("/api/admin/discovery/scan", new { networks = new[] { "10.0.0.0/16" } });
        Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);
        Assert.Contains("too big", await big.Content.ReadAsStringAsync());

        var settings = await _admin.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = new[] { "1.1.1.0/24" }, schedule = "off", alertNew = false });
        Assert.Equal(HttpStatusCode.BadRequest, settings.StatusCode);
        var schedule = await _admin.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = Array.Empty<string>(), schedule = "hourly", alertNew = false });
        Assert.Equal(HttpStatusCode.BadRequest, schedule.StatusCode);

        var ok = await _admin.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = new[] { "192.168.10.9/24", "192.168.11.0/24" }, schedule = "daily", alertNew = true });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        var saved = (await PageAsync()).GetProperty("settings");
        Assert.Equal(["192.168.10.0/24", "192.168.11.0/24"], saved.GetProperty("networks").EnumerateArray().Select(n => n.GetString()));
        Assert.Equal("daily", saved.GetProperty("schedule").GetString());
        Assert.True(saved.GetProperty("alertNew").GetBoolean());
    }

    // ---------- Ignore, rename, forget ----------

    [Fact]
    public async Task One_device_or_a_whole_maker_can_be_ignored()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        var page = await PageAsync();
        var proxmox = Row(page, "192.168.10.12").GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/discovery/devices/{proxmox}/ignored", new { ignored = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/discovery/vendors", new { vendor = "Ubiquiti", ignored = true })).StatusCode);

        page = await PageAsync();
        Assert.Equal("ignored", Row(page, "192.168.10.12").GetProperty("status").GetString());
        var ubiquiti = Row(page, "192.168.10.50");
        Assert.Equal("ignored", ubiquiti.GetProperty("status").GetString());
        Assert.True(ubiquiti.GetProperty("vendorIgnored").GetBoolean());
        Assert.Equal("unmanaged", Row(page, "192.168.10.30").GetProperty("status").GetString());
        Assert.Equal(2, page.GetProperty("counts").GetProperty("ignored").GetInt32());
        Assert.Equal(["Ubiquiti"], page.GetProperty("settings").GetProperty("ignoredVendors").EnumerateArray().Select(v => v.GetString()));

        // Still ignored after the next scan finds it again.
        await ScanAsync("192.168.10.0/26");
        page = await PageAsync();
        Assert.Equal("ignored", Row(page, "192.168.10.12").GetProperty("status").GetString());

        await _admin.PutAsJsonAsync($"/api/admin/discovery/devices/{proxmox}/ignored", new { ignored = false });
        await _admin.PutAsJsonAsync("/api/admin/discovery/vendors", new { vendor = "Ubiquiti", ignored = false });
        page = await PageAsync();
        Assert.Equal("unmanaged", Row(page, "192.168.10.12").GetProperty("status").GetString());
        Assert.Equal("unmanaged", Row(page, "192.168.10.50").GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_managed_pc_is_never_shown_as_ignored()
    {
        MadeUpNetwork();
        await EnrollAsync("OFFICE-PC", ServerSecurityTests.SampleInventory());
        await ScanAsync("192.168.10.0/26");
        await _admin.PutAsJsonAsync("/api/admin/discovery/vendors", new { vendor = "Example Computers", ignored = true });
        Assert.Equal("managed", Row(await PageAsync(), "192.168.10.25").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Enrolling_a_pc_later_marks_it_managed()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        Assert.Equal("unmanaged", Row(await PageAsync(), "192.168.10.25").GetProperty("status").GetString());
        await EnrollAsync("OFFICE-PC", ServerSecurityTests.SampleInventory());
        Assert.Equal("managed", Row(await PageAsync(), "192.168.10.25").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Devices_can_be_renamed_and_forgotten()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        var id = Row(await PageAsync(), "192.168.10.50").GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/discovery/devices/{id}/name", new { name = "Hall access point" })).StatusCode);
        Assert.Equal("Hall access point", Row(await PageAsync(), "192.168.10.50").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"/api/admin/discovery/devices/{id}/name", new { name = new string('x', 300) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsJsonAsync("/api/admin/discovery/devices/99999/name", new { name = "x" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/discovery/devices/{id}")).StatusCode);
        Assert.DoesNotContain((await PageAsync()).GetProperty("devices").EnumerateArray(), d => d.GetProperty("id").GetInt64() == id);
    }

    // ---------- Alerts ----------

    [Fact]
    public async Task A_new_unknown_device_raises_an_alert_only_when_turned_on()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");                       // off by default
        var store = _factory.Services.GetRequiredService<Store>();
        _probe.Hosts["192.168.10.40"] = new(true, [80]);
        _probe.Arp["192.168.10.40"] = "00:11:22:AA:BB:CC";
        await ScanAsync("192.168.10.0/26");
        Assert.DoesNotContain(store.ListAlertHistory(), a => a.Kind == "network_new_device");

        await _admin.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = new[] { "192.168.10.0/26" }, schedule = "off", alertNew = true });
        await ScanAsync("192.168.10.0/26");                       // nothing new
        Assert.DoesNotContain(store.ListAlertHistory(), a => a.Kind == "network_new_device");

        _probe.Hosts["192.168.10.41"] = new(true, [22]);
        _probe.Arp["192.168.10.41"] = "00:11:22:AA:BB:CD";
        _probe.Names["192.168.10.41"] = "mystery.example.lan";
        await ScanAsync("192.168.10.0/26");
        var alert = await WaitForAsync(() => store.ListAlertHistory().FirstOrDefault(a => a.Kind == "network_new_device"));
        Assert.Equal("New device on your network", alert.Title);
        Assert.Contains("192.168.10.41 (mystery.example.lan)", alert.Message);
    }

    [Fact]
    public async Task The_first_scan_never_alerts_even_when_turned_on()
    {
        MadeUpNetwork();
        await _admin.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = new[] { "192.168.10.0/26" }, schedule = "off", alertNew = true });
        await ScanAsync("192.168.10.0/26");
        await Task.Delay(200);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<Store>().ListAlertHistory(), a => a.Kind == "network_new_device");
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> read) where T : class
    {
        for (var i = 0; i < 100; i++)
        {
            if (read() is { } v) return v;
            await Task.Delay(50);
        }
        throw new TimeoutException("It never happened.");
    }

    // ---------- Who may do what ----------

    [Fact]
    public async Task Viewers_and_technicians_can_look_but_not_change_anything()
    {
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        var id = Row(await PageAsync(), "192.168.10.12").GetProperty("id").GetInt64();
        foreach (var role in new[] { DeviceHaven.Server.Security.Roles.Viewer, DeviceHaven.Server.Security.Roles.Technician })
        {
            using var client = _factory.CreateAdminClient(role);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/discovery")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/discovery/scan", new { networks = new[] { "192.168.10.0/26" } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/admin/discovery/settings", new { networks = Array.Empty<string>(), schedule = "daily", alertNew = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/admin/discovery/devices/{id}/ignored", new { ignored = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/admin/discovery/devices/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/admin/discovery/unifi", new { url = "https://192.168.1.1", apiKey = "abc" })).StatusCode);
        }
        Assert.Equal("unmanaged", Row(await PageAsync(), "192.168.10.12").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Nobody_signed_out_can_see_the_network()
    {
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/discovery")).StatusCode);
    }

    // ---------- A PC scans its own network ----------

    [Fact]
    public async Task A_pc_can_scan_its_own_network_and_report_back_with_its_token()
    {
        var pc = await EnrollAsync("FRONT-DESK");
        var res = await _admin.PostAsJsonAsync("/api/admin/discovery/pc-scan", new { deviceId = pc.Id });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var job = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var command = Assert.Single(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.RunScript);
        var script = JsonSerializer.Deserialize(command.PayloadJson!, ProtocolJson.Default.ScriptPayload)!;
        Assert.DoesNotContain("param(", script.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"/api/agent/discovery/jobs/$job/results", script.Body);
        Assert.Contains("DeviceHavenPin", script.Body);                              // talks only to DeviceHaven's own certificate
        var token = System.Text.RegularExpressions.Regex.Match(script.Body, @"\$token = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(64, token.Length);

        var report = new
        {
            networks = new[] { "192.168.10.0/24" },
            hosts = new object[]
            {
                new { ip = "192.168.10.60", mac = "3C-2A-F4-00-00-09", name = "label-printer", ports = new[] { 9100, 12345 } },
                new { ip = "192.168.99.1", mac = "00-11-22-33-44-66", name = "elsewhere", ports = new[] { 80 } },     // not its network
                new { ip = "not-an-ip", mac = (string?)null, name = (string?)null, ports = Array.Empty<int>() },
            },
        };
        using var bad = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/discovery/jobs/{job}/results") { Content = JsonContent.Create(report) };
        bad.Headers.Add("X-Job-Token", new string('0', 64));
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(bad)).StatusCode);
        using var none = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/discovery/jobs/{job}/results") { Content = JsonContent.Create(report) };
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(none)).StatusCode);

        using var good = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/discovery/jobs/{job}/results") { Content = JsonContent.Create(report) };
        good.Headers.Add("X-Job-Token", token);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.SendAsync(good)).StatusCode);

        var page = await PageAsync();
        var found = Assert.Single(page.GetProperty("devices").EnumerateArray());
        Assert.Equal("192.168.10.60", found.GetProperty("ip").GetString());
        Assert.Equal("printer", found.GetProperty("kind").GetString());
        Assert.Equal([9100], found.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()));
        Assert.Equal("192.168.10.0/24 via FRONT-DESK", found.GetProperty("network").GetString());
        var done = Assert.Single(page.GetProperty("pcScans").EnumerateArray());
        Assert.Equal("done", done.GetProperty("step").GetString());

        // The token works once.
        using var again = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/discovery/jobs/{job}/results") { Content = JsonContent.Create(report) };
        again.Headers.Add("X-Job-Token", token);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(again)).StatusCode);
    }

    [Fact]
    public async Task A_pc_report_for_a_public_or_huge_network_is_refused()
    {
        var pc = await EnrollAsync("FRONT-DESK");
        var job = (await (await _admin.PostAsJsonAsync("/api/admin/discovery/pc-scan", new { deviceId = pc.Id })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var script = JsonSerializer.Deserialize(Assert.Single(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.RunScript).PayloadJson!, ProtocolJson.Default.ScriptPayload)!;
        var token = System.Text.RegularExpressions.Regex.Match(script.Body, @"\$token = '([0-9A-F]{64})'").Groups[1].Value;

        using var m = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/discovery/jobs/{job}/results")
        {
            Content = JsonContent.Create(new { networks = new[] { "10.0.0.0/8" }, hosts = new[] { new { ip = "10.1.1.1", ports = new[] { 22 } } } }),
        };
        m.Headers.Add("X-Job-Token", token);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.SendAsync(m)).StatusCode);
        Assert.Empty((await PageAsync()).GetProperty("devices").EnumerateArray());
        Assert.Equal("failed", Assert.Single((await PageAsync()).GetProperty("pcScans").EnumerateArray()).GetProperty("step").GetString());
    }

    [Fact]
    public async Task Only_windows_pcs_that_allow_scripts_can_scan()
    {
        var res = await _admin.PostAsJsonAsync("/api/admin/discovery/pc-scan", new { deviceId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---------- UniFi ----------

    /// <summary>A made-up UniFi Network controller.</summary>
    private sealed class FakeUniFi : HttpMessageHandler
    {
        public string Key { get; set; } = "test-key-123";
        public List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Seen) Seen.Add(path);
            if (!request.Headers.TryGetValues("X-API-KEY", out var keys) || keys.Single() != Key)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            string? body = path switch
            {
                "/proxy/network/integration/v1/sites" => """{"data":[{"id":"s1","internalReference":"default","name":"Default"}],"totalCount":1}""",
                "/proxy/network/integration/v1/sites/s1/devices" => """{"data":[{"id":"d1","name":"Office switch"}],"totalCount":1}""",
                "/proxy/network/integration/v1/sites/s1/clients" => """
                    {"data":[
                      {"macAddress":"3c:2a:f4:00:00:01","ipAddress":"192.168.10.30","name":"Upstairs printer","type":"WIRED","uplinkDeviceId":"d1"},
                      {"macAddress":"da:11:22:33:44:55","ipAddress":"192.168.10.44","name":"Someone's phone","type":"WIRELESS"}
                    ],"totalCount":2}
                    """,
                _ => null,
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task UniFi_clients_add_names_ports_and_quiet_devices_and_the_key_is_kept_secret()
    {
        var fake = new FakeUniFi();
        _factory.Services.GetRequiredService<UniFiSource>().HandlerOverride = fake;
        MadeUpNetwork();

        var wrong = await _admin.PutAsJsonAsync("/api/admin/discovery/unifi", new { url = "https://192.168.1.1", apiKey = "wrong-key" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("API key", await wrong.Content.ReadAsStringAsync());
        var http = await _admin.PutAsJsonAsync("/api/admin/discovery/unifi", new { url = "http://192.168.1.1", apiKey = "test-key-123" });
        Assert.Equal(HttpStatusCode.BadRequest, http.StatusCode);

        var ok = await _admin.PutAsJsonAsync("/api/admin/discovery/unifi", new { url = "https://192.168.1.1/", site = "default", apiKey = "test-key-123" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("2 clients", await ok.Content.ReadAsStringAsync());

        var raw = await _admin.GetStringAsync("/api/admin/discovery");
        Assert.DoesNotContain("test-key-123", raw);
        var stored = _factory.Services.GetRequiredService<Store>().GetDiscoverySettings().UniFi!;
        Assert.DoesNotContain("test-key-123", stored.ProtectedKey);
        Assert.Equal("https://192.168.1.1", stored.Url);

        await ScanAsync("192.168.10.0/26");
        var page = await PageAsync();
        var printer = Row(page, "192.168.10.30");
        Assert.Equal("Upstairs printer", printer.GetProperty("uniFiName").GetString());
        Assert.Equal("Office switch", printer.GetProperty("uplink").GetString());
        Assert.Equal("Upstairs printer", printer.GetProperty("name").GetString());       // the name given in UniFi beats DNS
        Assert.Equal("printer.example.lan", printer.GetProperty("hostname").GetString());
        var phone = Row(page, "192.168.10.44");                                          // answered nothing, but UniFi knows it
        Assert.Equal("Someone's phone", phone.GetProperty("name").GetString());
        Assert.Equal("Private (random) address", phone.GetProperty("vendor").GetString());
        Assert.Contains("2 clients", page.GetProperty("lastScan").GetProperty("uniFi").GetString());

        // Saving again without the key keeps the saved one.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/discovery/unifi", new { url = "https://192.168.1.1", site = "default" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync("/api/admin/discovery/unifi")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await PageAsync()).GetProperty("settings").GetProperty("unifi").ValueKind);
    }

    [Fact]
    public async Task A_scan_without_unifi_set_up_skips_it()
    {
        var fake = new FakeUniFi();
        _factory.Services.GetRequiredService<UniFiSource>().HandlerOverride = fake;
        MadeUpNetwork();
        await ScanAsync("192.168.10.0/26");
        Assert.Empty(fake.Seen);
        Assert.Equal(JsonValueKind.Null, (await PageAsync()).GetProperty("lastScan").GetProperty("uniFi").ValueKind);
    }
}
