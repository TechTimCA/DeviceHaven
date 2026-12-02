using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>Printers, Wi-Fi networks and certificates set on a group.</summary>
public sealed class GroupItemsTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public GroupItemsTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private static string CertificateBase64(out string thumbprint, bool pem = false, bool withKey = false)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=MasonLab Root CA, O=MasonLab", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        thumbprint = cert.Thumbprint;
        if (!pem) return Convert.ToBase64String(cert.RawData);
        var text = cert.ExportCertificatePem() + (withKey ? "\n" + rsa.ExportPkcs8PrivateKeyPem() : "");
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(text));
    }

    private async Task<JsonElement> InspectAsync(string file, string store = "Root")
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/certificates/inspect", new { store, file });
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Certificates_are_read_from_the_file_itself()
    {
        var der = await InspectAsync(CertificateBase64(out var thumbprint));
        Assert.Equal(thumbprint, der.GetProperty("thumbprint").GetString());
        Assert.Equal("MasonLab Root CA", der.GetProperty("subject").GetString());
        Assert.Equal("Root", der.GetProperty("store").GetString());

        var pem = await InspectAsync(CertificateBase64(out var pemThumbprint, pem: true), "CA");
        Assert.Equal(pemThumbprint, pem.GetProperty("thumbprint").GetString());

        var response = await _admin.PostAsJsonAsync("/api/admin/certificates/inspect", new { store = "Root", file = CertificateBase64(out _, pem: true, withKey: true) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("private key", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        response = await _admin.PostAsJsonAsync("/api/admin/certificates/inspect", new { store = "Root", file = Convert.ToBase64String("not a certificate"u8.ToArray()) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        response = await _admin.PostAsJsonAsync("/api/admin/certificates/inspect", new { store = "My", file = CertificateBase64(out _) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Wifi_passwords_are_kept_encrypted_and_never_shown_again()
    {
        const string secret = "Correct-Horse-Battery-42";
        var cert = await InspectAsync(CertificateBase64(out var thumbprint));
        var policy = new
        {
            printers = new object[] { new { name = "Office", address = "192.168.1.40" }, new { name = "Front desk", address = @"\\printsrv\FrontDesk" }, new { name = "Bad\\name", address = "x" } },
            wifi = new object[] { new { ssid = "MasonLab", security = "wpa2", password = secret }, new { ssid = "Guest", security = "open" } },
            certificates = new[] { cert },
        };
        var response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // The console sees what's set, but no password, encrypted or not.
        var groups = await _admin.GetStringAsync("/api/admin/groups");
        Assert.DoesNotContain(secret, groups, StringComparison.Ordinal);
        Assert.DoesNotContain("secret\":\"", groups, StringComparison.Ordinal);
        var group = JsonDocument.Parse(groups).RootElement.EnumerateArray().First(g => g.GetProperty("id").GetInt64() == 1).GetProperty("policy");
        Assert.True(group.GetProperty("wifi")[0].GetProperty("hasPassword").GetBoolean());
        Assert.Equal(2, group.GetProperty("printers").GetArrayLength());   // the bad name is dropped
        Assert.Equal("Microsoft PCL6 Class Driver", group.GetProperty("printers")[0].GetProperty("driver").GetString());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("printers")[1].GetProperty("driver").ValueKind);   // shared: the server's driver

        // Not stored in plain text either.
        foreach (var file in Directory.GetFiles(_factory.DataDirectory, "devicehaven.db*"))
        {
            // The server has it open (Windows locks it), so read it the way SQLite shares it.
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(copy.ToArray()), StringComparison.Ordinal);
        }

        // PCs get the password; saving again without one keeps it.
        var store = _factory.Services.GetService(typeof(Store)) as Store;
        var wifi = _factory.Services.GetService(typeof(Security.WifiSecrets)) as Security.WifiSecrets;
        var sent = PolicyCatalog.Resolve(store!.ListGroups().First(g => g.Id == 1).Policy, wifi!.Open);
        Assert.Equal(secret, sent.Wifi!.Single(w => w.Ssid == "MasonLab").Password);
        Assert.Null(sent.Wifi!.Single(w => w.Ssid == "Guest").Password);
        Assert.Equal(thumbprint, Assert.Single(sent.Certificates!).Thumbprint);

        var keep = new { wifi = new object[] { new { ssid = "MasonLab", security = "wpa2" } }, certificates = new[] { cert } };
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = keep })).StatusCode);
        var again = PolicyCatalog.Resolve(store.ListGroups().First(g => g.Id == 1).Policy, wifi.Open);
        Assert.Equal(secret, Assert.Single(again.Wifi!).Password);
        Assert.Null(again.Printers);

        // A new secured network needs its password.
        response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { wifi = new object[] { new { ssid = "Upstairs", security = "wpa3" } } } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("password for Upstairs", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { wifi = new object[] { new { ssid = "Upstairs", security = "wpa3", password = "short" } } } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Blocked_programs_become_image_file_execution_options_and_windows_own_are_refused()
    {
        var response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { blockedApps = new[] { "Steam.exe", "discord.exe", "steam.exe" } } });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var store = (Store)_factory.Services.GetService(typeof(Store))!;
        var policy = store.ListGroups().First(g => g.Id == 1).Policy;
        Assert.Equal(["discord.exe", "steam.exe"], policy.BlockedApps!);
        var value = Assert.Single(PolicyCatalog.Resolve(policy).Values, v => v.Path.EndsWith(@"\steam.exe", StringComparison.Ordinal));
        Assert.Equal(("SOFTWARE", @"Microsoft\Windows NT\CurrentVersion\Image File Execution Options\steam.exe", "Debugger"), (value.Hive, value.Path, value.Name));
        Assert.Equal("\"{agentdir}DeviceHaven.Tray.exe\" --blocked", value.Value);

        foreach (var bad in new[] { "explorer.exe", "PowerShell.exe", "DeviceHaven.Agent.exe", "..\\evil.exe", "notes.txt" })
        {
            response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { blockedApps = new[] { bad } } });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(2, store.ListGroups().First(g => g.Id == 1).Policy.BlockedApps!.Count);   // unchanged
    }

    [Fact]
    public void On_windows_a_blocked_program_points_at_the_tray_and_comes_off_again()
    {
        if (!OperatingSystem.IsWindows()) return;
#pragma warning disable CA1416 // Windows only, checked above
        var dir = Path.Combine(Path.GetTempPath(), "dh-block-" + Guid.NewGuid().ToString("N"));
        const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\dh-blocked-test.exe";
        try
        {
            var engine = new DeviceHaven.Agent.PolicyEngine(new DeviceHaven.Agent.AgentStore(dir), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var report = engine.Apply(new PolicyPayload("block", [AppBlocking.Value("dh-blocked-test.exe")]));
            Assert.True(report.Failed == 0, string.Join("\n", report.Errors ?? []));
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key))
                Assert.Equal($"\"{AppContext.BaseDirectory}DeviceHaven.Tray.exe\" --blocked", k?.GetValue("Debugger") as string);

            engine.Apply(new PolicyPayload("none", []));
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key))
                Assert.Null(k?.GetValue("Debugger"));
        }
        finally
        {
            try { Microsoft.Win32.Registry.LocalMachine.DeleteSubKeyTree(key, false); } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
#pragma warning restore CA1416
    }

    [Fact]
    public void On_windows_locking_windows_update_still_lets_the_agent_search()
    {
        if (!OperatingSystem.IsWindows()) return;
#pragma warning disable CA1416 // Windows only, checked above
        var dir = Path.Combine(Path.GetTempPath(), "dh-wu-" + Guid.NewGuid().ToString("N"));
        const string wu = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
        try
        {
            var engine = new DeviceHaven.Agent.PolicyEngine(new DeviceHaven.Agent.AgentStore(dir), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var report = engine.Apply(new PolicyPayload("locked", [.. PolicyCatalog.ManagedWindowsUpdate]));
            Assert.True(report.Failed == 0, string.Join("\n", report.Errors ?? []));
            using (var au = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(wu + @"\AU"))
                Assert.Equal(1, au?.GetValue("NoAutoUpdate"));
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(wu))
                Assert.Equal(1, key?.GetValue("SetDisableUXWUAccess"));

            // Windows no longer updates itself, but DeviceHaven's own search (the Windows Update API) still works.
            var found = new DeviceHaven.Agent.Updates.WindowsUpdateClient(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).Search();
            Assert.NotNull(found);

            engine.Apply(new PolicyPayload("open", []));
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(wu))
                Assert.Null(key?.GetValue("SetDisableUXWUAccess"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
#pragma warning restore CA1416
    }

    [Fact]
    public async Task Browser_settings_become_chrome_and_edge_policies()
    {
        const string ublock = "cjpalhdlnbpafiamejdnhcphjbkeiagm", edgeOnly = "odfafepnkmbhccpbejgmiehpchacaeak", allowed = "nngceckbapebfimnlniiiahkandclblb";
        var browser = new
        {
            chromeExtensions = new[] { ublock.ToUpperInvariant() }, edgeExtensions = new[] { edgeOnly }, onlyListedExtensions = true,
            allowedExtensions = new[] { allowed }, blockedSites = new[] { "facebook.com", "https://example.com/games" }, allowedSites = new[] { "work.facebook.com" },
            noPasswordManager = true,
        };
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { browser } })).StatusCode);
        var store = (Store)_factory.Services.GetService(typeof(Store))!;
        var values = PolicyCatalog.Resolve(store.ListGroups().First(g => g.Id == 1).Policy).Values;
        string? Get(string path, string name) => values.SingleOrDefault(v => v.Path == path && v.Name == name)?.Value;

        Assert.Equal($"{ublock};https://clients2.google.com/service/update2/crx", Get(@"Policies\Google\Chrome\ExtensionInstallForcelist", "1"));
        Assert.Equal($"{ublock};https://clients2.google.com/service/update2/crx", Get(@"Policies\Microsoft\Edge\ExtensionInstallForcelist", "1"));
        Assert.Equal($"{edgeOnly};https://edge.microsoft.com/extensionwebstorebase/v1/crx", Get(@"Policies\Microsoft\Edge\ExtensionInstallForcelist", "2"));
        Assert.Null(Get(@"Policies\Google\Chrome\ExtensionInstallForcelist", "2"));   // Edge Add-ons don't go in Chrome
        Assert.Equal("*", Get(@"Policies\Google\Chrome\ExtensionInstallBlocklist", "1"));
        Assert.Equal(allowed, Get(@"Policies\Microsoft\Edge\ExtensionInstallAllowlist", "1"));
        Assert.Equal("https://example.com/games", Get(@"Policies\Google\Chrome\URLBlocklist", "2"));
        Assert.Equal("work.facebook.com", Get(@"Policies\Microsoft\Edge\URLAllowlist", "1"));
        Assert.Equal("0", Get(@"Policies\Google\Chrome", "PasswordManagerEnabled"));

        var bad = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { browser = new { chromeExtensions = new[] { "ublock origin" } } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("32 letters", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void Fingerprint_only_changes_when_printers_wifi_or_certificates_are_added()
    {
        var plain = new UpdatePolicy(Settings: ["lock-idle=10"]);
        var before = PolicyCatalog.Resolve(plain);
        var withPrinter = PolicyCatalog.Resolve(plain with { Printers = [new PrinterSetting("Office", "10.0.0.5", DeployRules.DefaultDriver)] });
        Assert.NotEqual(before.Hash, withPrinter.Hash);
        Assert.Equal(before.Hash, PolicyCatalog.Resolve(plain with { Printers = [] }).Hash);

        // A new password (a new encrypted copy) is a change; the same stored copy isn't.
        var a = PolicyCatalog.Resolve(plain with { Wifi = [new WifiNetwork("MasonLab", Secret: "one")] });
        Assert.Equal(a.Hash, PolicyCatalog.Resolve(plain with { Wifi = [new WifiNetwork("MasonLab", Secret: "one")] }).Hash);
        Assert.NotEqual(a.Hash, PolicyCatalog.Resolve(plain with { Wifi = [new WifiNetwork("MasonLab", Secret: "two")] }).Hash);
        Assert.Null(a.Wifi);   // without the key, no passwords go anywhere
    }

    [Fact]
    public void Wifi_profiles_are_valid_xml_whatever_the_name_and_password()
    {
        var xml = DeployRules.WifiProfileXml(new WifiSetting("Café & <Lab>", DeployRules.Security.Wpa2, "p&ss<word>\"1", Hidden: true));
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        System.Xml.Linq.XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";
        Assert.Equal("Café & <Lab>", doc.Root!.Element(ns + "name")!.Value);
        Assert.Equal(Convert.ToHexString(Encoding.UTF8.GetBytes("Café & <Lab>")), doc.Descendants(ns + "hex").Single().Value);
        Assert.Equal("p&ss<word>\"1", doc.Descendants(ns + "keyMaterial").Single().Value);
        Assert.Equal("true", doc.Descendants(ns + "nonBroadcast").Single().Value);
        Assert.Equal("WPA2PSK", doc.Descendants(ns + "authentication").Single().Value);
        Assert.Equal("WPA3SAE", System.Xml.Linq.XDocument.Parse(DeployRules.WifiProfileXml(new WifiSetting("x", "wpa3", "12345678"))).Descendants(ns + "authentication").Single().Value);
        var open = System.Xml.Linq.XDocument.Parse(DeployRules.WifiProfileXml(new WifiSetting("Guest", "open")));
        Assert.Empty(open.Descendants(ns + "sharedKey"));
        Assert.Equal("networkKey", System.Xml.Linq.XDocument.Parse(DeployRules.WifiProfileXml(new WifiSetting("x", "wpa2", new string('a', 64)))).Descendants(ns + "keyType").Single().Value);

        Assert.True(DeployRules.IsPrinterAddress(@"\\printsrv\Office 2F"));
        Assert.True(DeployRules.IsPrinterAddress("printer1.office.lan"));
        Assert.True(DeployRules.IsPrinterAddress("fe80::1"));
        Assert.False(DeployRules.IsPrinterAddress(@"\\printsrv"));
        Assert.False(DeployRules.IsPrinterAddress("a b"));
        Assert.False(DeployRules.IsSsid(new string('x', 33)));
        Assert.False(DeployRules.IsSsid("say \"hi\""));
        Assert.False(DeployRules.IsWifiPassword("wpa2", "1234567"));
        Assert.True(DeployRules.IsWifiPassword("open", null));
    }

    [Fact]
    public void On_windows_the_agent_adds_and_removes_only_its_own_printers_and_certificates()
    {
        if (!OperatingSystem.IsWindows()) return;
#pragma warning disable CA1416 // Windows only, checked above
        var dir = Path.Combine(Path.GetTempPath(), "dh-items-" + Guid.NewGuid().ToString("N"));
        try
        {
            var items = new DeviceHaven.Agent.DeviceItems(new DeviceHaven.Agent.AgentStore(dir), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var cert = new CertificateSetting("TrustedPeople", "", "DeviceHaven test", DateTimeOffset.UtcNow.AddYears(1), CertificateBase64(out var thumbprint));
            cert = cert with { Thumbprint = thumbprint };
            var printer = new PrinterSetting("DeviceHaven test printer", "192.0.2.10", "Generic / Text Only");
            var policy = new PolicyPayload("one", [], [printer], [new WifiSetting("DH-Test", "wpa2", "password123")], [cert]);
            var errors = new List<string>();

            var (applied, failed) = items.Apply(policy, errors);
            Assert.True(failed == 0, string.Join("\n", errors));
            Assert.True(applied >= 2);
            Assert.Single(Find(thumbprint));
            Assert.True(PrinterThere(), "The printer wasn't added.");

            // Nothing to do the second time: no PowerShell, no changes.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(0, items.Apply(policy, errors).Failed);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"took {timer.Elapsed}");

            // Taken off the group: DeviceHaven removes what it added.
            Assert.Equal(0, items.Apply(new PolicyPayload("two", []), errors).Failed);
            Assert.Empty(Find(thumbprint));
            Assert.False(PrinterThere(), "The printer wasn't removed.");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }

        static X509Certificate2Collection Find(string thumbprint)
        {
            using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);
        }
        static bool PrinterThere()
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Printers\DeviceHaven test printer");
            return key is not null;
        }
#pragma warning restore CA1416
    }
}
