using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Software;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>The app library: find an app by name and turn it into a silent package or a catalog entry.</summary>
public sealed class AppLibraryTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public AppLibraryTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    // The real shape of winget's index (schema 1.7): names, IDs and versions in their own tables, and each
    // manifest's path as a chain of parts.
    internal static void MakeIndex(string path, params (string Id, string Name, string Version)[] apps)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var c = new SqliteConnection($"Data Source={path}");
        c.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE ids(rowid INTEGER PRIMARY KEY, id TEXT NOT NULL);
                CREATE TABLE names(rowid INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE versions(rowid INTEGER PRIMARY KEY, version TEXT NOT NULL);
                CREATE TABLE pathparts(rowid INTEGER PRIMARY KEY, parent INT64, pathpart TEXT NOT NULL);
                CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64 NOT NULL, name INT64 NOT NULL, moniker INT64 NOT NULL, version INT64 NOT NULL,
                    channel INT64 NOT NULL, pathpart INT64 NOT NULL, hash BLOB, arp_min_version INT64, arp_max_version INT64);
                INSERT INTO pathparts(rowid, parent, pathpart) VALUES (1, NULL, 'manifests');
                """;
            cmd.ExecuteNonQuery();
        }
        var n = 10;
        foreach (var (id, name, version) in apps)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ids(rowid, id) VALUES ($n, $id) ON CONFLICT DO NOTHING;
                INSERT INTO names(rowid, name) VALUES ($n, $name);
                INSERT INTO versions(rowid, version) VALUES ($n, $v);
                INSERT INTO pathparts(rowid, parent, pathpart) VALUES ($n, 1, $folder), ($n + 1, $n, $v), ($n + 2, $n + 1, 'ab12');
                INSERT INTO manifest(id, name, moniker, version, channel, pathpart) VALUES ((SELECT rowid FROM ids WHERE id = $id), $n, 0, $n, 0, $n + 2);
                """;
            cmd.Parameters.AddWithValue("$n", n);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$v", version);
            cmd.Parameters.AddWithValue("$folder", id.Replace('.', '/'));
            cmd.ExecuteNonQuery();
            n += 10;
        }
        SqliteConnection.ClearAllPools();
    }

    // Tags, as winget keeps them: one list per manifest.
    internal static void AddTags(string path, params (string Id, string[] Tags)[] apps)
    {
        using var c = new SqliteConnection($"Data Source={path}");
        c.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS tags(rowid INTEGER PRIMARY KEY, tag TEXT NOT NULL UNIQUE); CREATE TABLE IF NOT EXISTS tags_map(manifest INT64 NOT NULL, tag INT64 NOT NULL);";
            cmd.ExecuteNonQuery();
        }
        foreach (var (id, tags) in apps)
            foreach (var tag in tags)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO tags(tag) VALUES ($t) ON CONFLICT DO NOTHING;
                    INSERT INTO tags_map(manifest, tag) SELECT m.rowid, (SELECT rowid FROM tags WHERE tag = $t) FROM manifest m JOIN ids i ON i.rowid = m.id WHERE i.id = $id;
                    """;
                cmd.Parameters.AddWithValue("$t", tag);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task The_library_is_browsed_by_category_and_publisher_with_language_builds_hidden()
    {
        var index = Path.Combine(_factory.DataDirectory, "library", "index.db");
        MakeIndex(index,
            ("Mozilla.Firefox", "Mozilla Firefox", "161.0"), ("Mozilla.Firefox", "Mozilla Firefox", "162.0.1"),
            ("Mozilla.Firefox.de", "Mozilla Firefox (de)", "162.0.1"), ("Mozilla.Firefox.pt-BR", "Mozilla Firefox (pt-BR)", "162.0.1"),
            ("Mozilla.Firefox.Beta", "Firefox Beta", "163.0"),
            ("Google.Chrome", "Google Chrome", "158.0"), ("Bitwarden.Bitwarden", "Bitwarden", "2026.11.1"),
            ("Valve.Steam", "Steam", "3.0"), ("Example.Tool", "Example Tool", "1.0"), ("Example.Tool.dev", "Example Tool Dev", "1.1"));
        AddTags(index, ("Mozilla.Firefox", ["browser", "gecko"]), ("Mozilla.Firefox.Beta", ["web-browser"]), ("Google.Chrome", ["Browser", "chromium"]),
            ("Bitwarden.Bitwarden", ["password-manager", "security"]), ("Valve.Steam", ["gaming"]), ("Mozilla.Firefox.de", ["browser"]));

        async Task<JsonElement> Browse(string query) => await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library/browse" + query);
        string[] Ids(JsonElement page) => page.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToArray();
        int Count(JsonElement page, string key) => page.GetProperty("categories").EnumerateArray().Single(c => c.GetProperty("key").GetString() == key).GetProperty("count").GetInt32();

        // Every app once, newest version, without Firefox's language builds (but Example.Tool.dev isn't a language).
        var all = await Browse("");
        Assert.Equal(7, all.GetProperty("total").GetInt32());
        Assert.DoesNotContain("Mozilla.Firefox.de", Ids(all));
        Assert.Contains("Example.Tool.dev", Ids(all));
        Assert.Equal("162.0.1", all.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "Mozilla.Firefox").GetProperty("version").GetString());
        Assert.Equal(3, Count(all, "browsers"));
        Assert.Equal(1, Count(all, "security"));
        Assert.Equal(1, Count(all, "games"));
        Assert.Equal(4, Count(all, LibraryCategories.Popular));   // Firefox, Chrome, Bitwarden and Steam are in the suggestions

        var browsers = await Browse("?category=browsers");
        Assert.Equal(["Firefox Beta", "Google Chrome", "Mozilla Firefox"], browsers.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToArray());

        // Words: the app called exactly that comes before ones that start with it.
        Assert.Equal(["Mozilla.Firefox", "Mozilla.Firefox.Beta"], Ids(await Browse("?q=firefox")));
        var mozilla = await Browse("?publisher=mozilla");
        Assert.Equal(2, mozilla.GetProperty("total").GetInt32());
        Assert.Equal(2, Count(mozilla, "browsers"));
        Assert.Single(Ids(await Browse("?take=1")));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync("/api/admin/library/browse?category=nope")).StatusCode);

        // Apps you manage say so, and where.
        (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Google.Chrome", name = "Google Chrome" })).EnsureSuccessStatusCode();
        var chrome = (await Browse("?q=chrome")).GetProperty("apps")[0];
        Assert.Equal("catalog/Google.Chrome", chrome.GetProperty("managed").GetString());
        Assert.Equal(JsonValueKind.Null, (await Browse("?q=steam")).GetProperty("apps")[0].GetProperty("managed").ValueKind);

        var publishers = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library/publishers");
        var list = publishers.GetProperty("publishers").EnumerateArray().Select(p => (p.GetProperty("name").GetString(), p.GetProperty("count").GetInt32())).ToList();
        Assert.Equal([("Example", 2), ("Mozilla", 2)], list.Take(2));   // most apps first, then by name
    }

    private const string OnePasswordYaml = """
        Author: AgileBits Inc.
        Copyright: "\xA9 2026 1Password. All rights reserved."
        Installers:
        - Architecture: x64
          InstallerSha256: E11180762BD8F7998E3CDD81977B8BA9971DB345193E36C1A6922861D6F1B503
          InstallerType: msix
          InstallerUrl: https://c.1password.com/dist/1P/win8/1PasswordSetup-8.12.48.msixbundle
        - AppsAndFeaturesEntries:
          - DisplayVersion: 8.12.48
            DisplayName: 1Password
          Architecture: x64
          InstallerSha256: {SHA}
          InstallerType: msi
          InstallerUrl: https://c.1password.com/dist/1P/win8/1PasswordSetup-8.12.48.msi
          ProductCode: '{B321A80D-34AA-47EE-9985-317D9F9A5878}'
          Scope: machine
        License: Proprietary
        PackageIdentifier: AgileBits.1Password
        PackageName: 1Password
        PackageVersion: 8.12.48.25
        Publisher: AgileBits Inc.
        ShortDescription: Password manager
        """;

    [Fact]
    public void Manifests_turn_into_packages_with_the_silent_switches_for_their_installer_type()
    {
        var onePassword = AppLibrary.Describe("AgileBits.1Password", "1Password", "8.12.48.25", OnePasswordYaml.Replace("{SHA}", new string('a', 64)), false);
        Assert.Equal(("AgileBits Inc.", "8.12.48.25"), (onePassword.Publisher, onePassword.Version));
        var plan = Assert.IsType<LibraryPackagePlan>(onePassword.Package);   // the MSI, not the MSIX bundle
        Assert.Equal((PackageKinds.Msi, "msi", "1PasswordSetup-8.12.48.msi", "1Password"), (plan.Kind, plan.InstallerType, plan.FileName, plan.DetectName));
        Assert.Null(plan.InstallArgs);

        var nsis = AppLibrary.Describe("Notepad++.Notepad++", "Notepad++", "8.9.9.1", """
            Installers:
            - Architecture: x86
              InstallerSha256: 8F6F564E628D35F20FDF0F38FA827F843C29B834C2E16F5E70091ACAC259DF95
              InstallerType: nullsoft
              InstallerUrl: https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.9.9.1/npp.8.9.9.1.Installer.exe
              Scope: machine
            - Architecture: x64
              InstallerSha256: CE3267F5C4E7E42F847E00F4B20234DA6150647203033CDDE34A69593EFC3152
              InstallerType: nullsoft
              InstallerUrl: https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.9.9.1/npp.8.9.9.1.Installer.x64.exe
              Scope: machine
            PackageName: Notepad++
            Publisher: Notepad++ Team
            """, false);
        Assert.Equal(("npp.8.9.9.1.Installer.x64.exe", PackageKinds.Exe, "/S"), (nsis.Package!.FileName, nsis.Package.Kind, nsis.Package.InstallArgs));
        Assert.Equal("ce3267f5c4e7e42f847e00f4b20234da6150647203033cdde34a69593efc3152", nsis.Package.Sha256);

        var inno = AppLibrary.Describe("Some.App", "Some App", "1.0", """
            InstallerType: inno
            Installers:
            - Architecture: x64
              InstallerSha256: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
              InstallerUrl: https://example.com/download?file=setup
            """, false);
        Assert.Equal("/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", inno.Package!.InstallArgs);
        Assert.Equal("Some.App-1.0.exe", inno.Package.FileName);   // no file name in the address

        // An EXE whose manifest gives no silent switches, or only an app store package: catalog only.
        var exe = AppLibrary.Describe("Odd.App", "Odd", "2", """
            Installers:
            - Architecture: x64
              InstallerSha256: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
              InstallerType: exe
              InstallerUrl: https://example.com/odd.exe
            """, false);
        Assert.Null(exe.Package);
        Assert.Contains("app catalog", exe.WhyNoPackage, StringComparison.Ordinal);
        var withSwitches = AppLibrary.Describe("Odd.App", "Odd", "2", """
            InstallerSwitches:
              Silent: --silent --system
            Installers:
            - Architecture: x64
              InstallerSha256: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
              InstallerType: exe
              InstallerUrl: https://example.com/odd.exe
            """, false);
        Assert.Equal("--silent --system", withSwitches.Package!.InstallArgs);
    }

    [Fact]
    public void Versions_sort_the_way_people_read_them()
    {
        Assert.True(VersionOrder.Instance.Compare("8.12.48", "8.9.1") > 0);
        Assert.True(VersionOrder.Instance.Compare("158.0.8127.108", "99.1") > 0);
        Assert.True(VersionOrder.Instance.Compare("2.0", "2.0-beta") > 0 || VersionOrder.Instance.Compare("2.0", "2.0-beta") == 0);
        Assert.Equal(0, VersionOrder.Instance.Compare("1.0", "1.0.0"));
    }

    [Fact]
    public async Task Typing_a_name_finds_the_app_and_a_package_is_made_from_its_installer()
    {
        byte[] Msi() => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. RandomNumberGenerator.GetBytes(5000)];   // an MSI starts like this
        var installer = Msi();
        var sha = Convert.ToHexStringLower(SHA256.HashData(installer));
        MakeIndex(Path.Combine(_factory.DataDirectory, "library", "index.db"),
            ("AgileBits.1Password", "1Password", "7.4.767"), ("AgileBits.1Password", "1Password", "8.12.48.25"),
            ("AgileBits.1Password.CLI", "1Password CLI", "2.30.0"), ("Example.Passwords", "My Passwords", "1.0"), ("Google.Chrome", "Google Chrome", "158.0"));

        // Found by name, newest version, best match first; nothing for one letter.
        var found = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library?q=1pass");
        var results = found.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["AgileBits.1Password", "AgileBits.1Password.CLI"], results.Select(r => r.GetProperty("id").GetString()!).ToArray());
        Assert.Equal("8.12.48.25", results[0].GetProperty("version").GetString());
        Assert.Empty((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library?q=p")).GetProperty("results").EnumerateArray());

        // Details and the package: served by a stand-in for Microsoft's CDN and the maker's download site.
        var store = _factory.Services.GetRequiredService<Store>();
        var files = _factory.Services.GetRequiredService<PackageFiles>();
        var library = new AppLibrary(Path.Combine(_factory.DataDirectory, "library"), new StubFactory(new Dictionary<string, byte[]>
        {
            ["https://cdn.winget.microsoft.com/cache/manifests/AgileBits/1Password/8.12.48.25/ab12"] = System.Text.Encoding.UTF8.GetBytes(OnePasswordYaml.Replace("{SHA}", sha)),
            ["https://c.1password.com/dist/1P/win8/1PasswordSetup-8.12.48.msi"] = installer,
        }), TimeProvider.System, NullLogger<AppLibrary>.Instance);
        var (details, problem) = await library.DetailsAsync("AgileBits.1Password", false, CancellationToken.None);
        Assert.Null(problem);
        var job = library.StartPackage(details!, files, store, "tim", [1]);
        for (var i = 0; i < 100 && library.GetJob(job.Id)!.Status == "downloading"; i++) await Task.Delay(50);
        var done = library.GetJob(job.Id)!;
        Assert.True(done.Status == "done", done.Message);
        var package = store.GetPackage(done.PackageId!.Value)!;
        Assert.Equal(("1Password", "8.12.48.25", PackageKinds.Msi, sha, "1Password"), (package.Name, package.Version, package.Kind, package.Sha256, package.DetectName));
        Assert.Equal([1L], package.GroupIds);

        // A download that doesn't match its manifest's fingerprint isn't kept.
        var tampered = new AppLibrary(Path.Combine(_factory.DataDirectory, "library"), new StubFactory(new Dictionary<string, byte[]>
        {
            ["https://cdn.winget.microsoft.com/cache/manifests/AgileBits/1Password/8.12.48.25/ab12"] = System.Text.Encoding.UTF8.GetBytes(OnePasswordYaml.Replace("{SHA}", sha)),
            ["https://c.1password.com/dist/1P/win8/1PasswordSetup-8.12.48.msi"] = Msi(),
        }), TimeProvider.System, NullLogger<AppLibrary>.Instance);
        var bad = tampered.StartPackage((await tampered.DetailsAsync("AgileBits.1Password", false, CancellationToken.None)).Details!, files, store, "tim", []);
        for (var i = 0; i < 100 && tampered.GetJob(bad.Id)!.Status == "downloading"; i++) await Task.Delay(50);
        Assert.Equal("failed", tampered.GetJob(bad.Id)!.Status);
        Assert.Contains("fingerprint", tampered.GetJob(bad.Id)!.Message, StringComparison.Ordinal);
    }

    private sealed class StubFactory(Dictionary<string, byte[]> pages) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(pages));

        private sealed class Handler(Dictionary<string, byte[]> pages) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(pages.TryGetValue(request.RequestUri!.ToString(), out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
