using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Agent.Mac;
using DeviceHaven.Server;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>What macOS's tools print, turned into facts.</summary>
public sealed class LinuxAgentMacFactsTests
{
    [Theory]
    [InlineData("26.1", "macOS Tahoe 26.1")]
    [InlineData("15.2\n", "macOS Sequoia 15.2")]
    [InlineData("14.7.1", "macOS Sonoma 14.7.1")]
    [InlineData("27.0", "macOS 27.0")]
    [InlineData(null, "macOS")]
    public void Names_the_macos_version(string? version, string expected) => Assert.Equal(expected, MacFacts.OsName(version));

    [Fact]
    public void Reads_the_hardware_and_the_drive()
    {
        var (h, drives) = MacFacts.ParseHardware("""
            {"SPHardwareDataType":[{"_name":"hardware_overview","chip_type":"Apple M3 Pro","machine_model":"Mac15,6","machine_name":"MacBook Pro","serial_number":"ABC123"}],
             "SPNVMeDataType":[{"_items":[{"_name":"APPLE SSD AP0512Z","device_model":"APPLE SSD AP0512Z","size":"500,28 GB","size_in_bytes":500277792768,"smart_status":"Verified"}],"_name":"Apple SSD Controller"}]}
            """);
        Assert.Equal(new MacFacts.Hardware("MacBook Pro", "Mac15,6", "Apple M3 Pro", "ABC123"), h);
        Assert.Equal(new PhysicalDrive("APPLE SSD AP0512Z", "SSD", "NVMe", 500277792768, "Healthy", null, null), Assert.Single(drives));
        Assert.Equal(DeviceKinds.Laptop, MacFacts.Kind("MacBook Pro", "Mac15,6"));
        Assert.Equal(DeviceKinds.Desktop, MacFacts.Kind("Mac mini", "Mac16,10"));
        Assert.Equal(DeviceKinds.VirtualMachine, MacFacts.Kind("Apple Virtual Machine 1", "VirtualMac2,1"));
        Assert.Empty(MacFacts.ParseHardware("not json").Drives);
    }

    [Fact]
    public void Lists_the_apps_people_see_with_their_makers()
    {
        var apps = MacFacts.ParseApps("""
            {"SPApplicationsDataType":[
              {"_name":"Slack","path":"/Applications/Slack.app","version":"4.41","obtained_from":"identified_developer","signed_by":["Developer ID Application: Slack Technologies, Inc. (BQR82RBBHL)","Developer ID Certification Authority","Apple Root CA"]},
              {"_name":"Slack Helper","path":"/Applications/Slack.app/Contents/Frameworks/Slack Helper.app","version":"4.41"},
              {"_name":"Keynote","path":"/Applications/Keynote.app","version":"14.2","obtained_from":"mac_app_store","signed_by":["Apple Mac OS Application Signing"]},
              {"_name":"Compressor","path":"/Applications/Utilities/Compressor.app"},
              {"_name":"Zoom","path":"/Users/sam/Applications/zoom.us.app","version":"6.1"},
              {"_name":"AirPort Base Station Agent","path":"/System/Library/CoreServices/AirPort Base Station Agent.app","version":"2"},
              {"_name":"No path"}]}
            """);
        Assert.Equal([new("Compressor", null, null), new("Keynote", "14.2", "App Store"), new("Slack", "4.41", "Slack Technologies, Inc."), new InstalledApp("zoom.us", "6.1", null)], apps);
    }

    [Fact]
    public void Reads_the_battery_volumes_and_network_names()
    {
        var battery = MacFacts.ParseBattery("+-o AppleSmartBattery  <class AppleSmartBattery>\n    {\n      \"NominalChargeCapacity\" = 5500\n      \"AppleRawMaxCapacity\" = 5400\n      \"MaxCapacity\" = 100\n      \"CycleCount\" = 212\n      \"DesignCapacity\" = 6249\n    }\n");
        Assert.Equal(212, battery!.CycleCount);
        Assert.Equal(88, Math.Round(100.0 * battery.FullChargeCapacityMwh!.Value / battery.DesignCapacityMwh!.Value));
        Assert.Null(MacFacts.ParseBattery(""));   // a Mac mini

        Assert.Equal(["/Volumes/Time Machine"], MacFacts.ExtraVolumes("""
            /dev/disk3s1s1 on / (apfs, sealed, local, read-only, journaled)
            /dev/disk3s5 on /System/Volumes/Data (apfs, local, journaled, nobrowse, protect, root data)
            /dev/disk5s1 on /Volumes/Time Machine (apfs, local, nodev, nosuid, journaled, noowners)
            /dev/disk6s1 on /Volumes/Installer (hfs, local, nodev, nosuid, read-only, noowners, quarantine)
            /dev/disk7s1 on /Volumes/Creedence11M6270.SECUREPKITRUSTSTOREASSETS_SECUREPKITRUSTSTORE_Cryptex 1 (apfs, local, nodev, nosuid, journaled)
            //sam@nas/photos on /Volumes/photos (smbfs, nodev, nosuid, mounted by sam)
            """));
        var ports = MacFacts.HardwarePorts("\nHardware Port: Wi-Fi\nDevice: en0\nEthernet Address: a0:b1:c2:d3:e4:f5\n\nHardware Port: USB 10/100/1000 LAN\nDevice: en7\nEthernet Address: 00:11:22:33:44:55\n");
        Assert.Equal(("Wi-Fi", "USB 10/100/1000 LAN"), (ports["en0"], ports["en7"]));
    }

    [Fact]
    public void Reads_the_security_settings()
    {
        Assert.Equal((true, null), MacFacts.FileVault("FileVault is On.\n"));
        Assert.Equal((false, null), MacFacts.FileVault("FileVault is Off.\n"));
        Assert.Equal((false, "Encrypting, 41% done"), MacFacts.FileVault("FileVault is On.\nEncryption in progress: Percent completed = 41\n"));
        Assert.Equal((null, null), MacFacts.FileVault("Error: -69808"));
        Assert.True(MacFacts.Firewall("Firewall is enabled. (State = 1)"));
        Assert.False(MacFacts.Firewall("Firewall is disabled. (State = 0)"));
        Assert.True(MacFacts.Gatekeeper("assessments enabled\n"));
        Assert.False(MacFacts.Gatekeeper("assessments disabled\n"));
        Assert.True(MacFacts.Sip("System Integrity Protection status: enabled.\n"));
        Assert.False(MacFacts.Sip("System Integrity Protection status: disabled.\n"));
        Assert.False(MacFacts.Sip("System Integrity Protection status: enabled (Custom Configuration).\n"));
        Assert.Null(MacFacts.Sip(""));
        Assert.Equal(["alex", "sam"], MacFacts.Admins("GroupMembership: root sam alex _mbsetupuser\n"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766390000), MacFacts.BootTime("{ sec = 1766390000, usec = 123456 } Mon Dec 22 07:53:20 2025\n"));
        Assert.Equal((501, "sam"), MacFacts.ParseConsoleUser("501 sam\n"));
        Assert.Null(MacFacts.ParseConsoleUser("0 root\n"));   // the sign-in window
    }

    [Fact]
    public void Lists_processes_and_services()
    {
        var processes = MacFacts.ParseProcesses("""
              PID USER               RSS      TIME STARTED                      COMM
                1 root             12345   1:02.50 Mon Dec 22 07:53:20 2025     /sbin/launchd
              501 sam             900000  12:34.56 Tue Dec  2 09:00:00 2025     /Applications/Google Chrome.app/Contents/MacOS/Google Chrome
            """);
        Assert.Equal(["Google Chrome", "launchd"], processes.Select(p => p.Name));
        Assert.Equal((900000 * 1024L, 754.6, "sam"), (processes[0].MemoryBytes, processes[0].CpuSeconds, processes[0].User));
        Assert.NotNull(processes[0].Started);

        var services = MacFacts.ParseServices("PID\tStatus\tLabel\n312\t0\tcom.apple.logd\n-\t0\tcom.example.backup\n401\t0\tcom.devicehaven.agent\n77\t0\tapplication.com.apple.Finder.1.2\n",
            "disabled services = {\n\t\"com.example.backup\" => disabled\n\t\"com.devicehaven.agent\" => enabled\n}");
        Assert.Equal([new("com.devicehaven.agent", "com.devicehaven.agent", "Running", "Enabled"), new("com.example.backup", "com.example.backup", "Stopped", "Disabled"),
            new ServiceInfo("com.apple.logd", "com.apple.logd", "Running", "Enabled")], services);
    }

    [Fact]
    public void Reads_the_log_and_crash_reports()
    {
        var e = MacFacts.ParseLogLine("""{"timestamp":"2026-12-22 10:00:00.123456-0800","messageType":"Fault","processImagePath":"\/usr\/libexec\/backupd","processID":321,"eventMessage":"Disk went away"}""");
        Assert.Equal((new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero), "Critical", "backupd", 321L, "Disk went away"), (e!.At.ToUniversalTime(), e.Level, e.Source, (long)e.EventId, e.Message));
        Assert.Null(MacFacts.ParseLogLine("""{"count":12,"finished":1}"""));

        Assert.Equal([e with { At = e.At.AddMinutes(1) }, e with { Message = "Other", At = e.At.AddSeconds(1) }],
            MacFacts.WithoutRepeats([e, e with { Message = "Other", At = e.At.AddSeconds(1) }, e with { At = e.At.AddMinutes(1) }]));

        var crash = MacFacts.ParseCrashReport("""{"app_name":"Slack","timestamp":"2026-12-22 09:30:00.00 -0800","app_version":"4.41","bug_type":"309"}""", DateTimeOffset.UtcNow);
        Assert.Equal(("Error", "Slack", "Slack 4.41 crashed."), (crash!.Level, crash.Source, crash.Message));
        Assert.Contains("kernel panic", MacFacts.ParseCrashReport("""{"timestamp":"2026-12-22 09:30:00.00 -0800","bug_type":"210"}""", DateTimeOffset.UtcNow)!.Message);
        Assert.Null(MacFacts.ParseCrashReport("""{"name":"analytics","bug_type":"211"}""", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Macs_have_their_own_security_checks_and_problems()
    {
        var mac = new InventorySnapshot("macbook", "macOS Sequoia 15.2", "15.2", "24C101", "Apple", "MacBook Air", null, "Apple M2", 8, 16L << 30, "sam", [new DiskInfo("/", 500L << 30, 200L << 30, null)], [], DateTimeOffset.UtcNow)
            with { Platform = AgentPlatforms.MacOS, Mac = new MacHealth(FileVault: false, FileVaultNote: "Encrypting, 41% done", FirewallOn: true, Gatekeeper: true, Sip: true, SecurityUpdates: null, Admins: ["sam"]) };
        var score = SecurityRules.Score(new(mac, false, false, 0, false));
        Assert.Contains(score.Checks, c => c is { Id: "filevault", Passed: false });
        Assert.Contains(score.Checks, c => c is { Id: "auto-updates", Passed: null });
        Assert.DoesNotContain(score.Checks, c => c.Title.Contains("Defender", StringComparison.Ordinal) || c.Title.Contains("BitLocker", StringComparison.Ordinal));
        Assert.InRange(score.Score!.Value, 50, 99);

        var problem = Assert.Single(HealthRules.Find(mac));
        Assert.Equal(ProblemKinds.FileVaultOff, problem.Kind);
        Assert.Contains("(encrypting, 41% done)", problem.Message);
        Assert.Empty(HealthRules.Find(mac with { Mac = mac.Mac! with { FileVault = true } }));
    }

    [Fact]
    public void A_message_is_never_part_of_the_script_that_shows_it()
    {
        var args = MacNotices.Command(501, "sam", "Title", "\" & (do shell script \"id\") & \"", TimeSpan.FromMinutes(5)).ArgumentList;
        Assert.Equal("\" & (do shell script \"id\") & \"", args[^1]);
        Assert.Equal("--", args[^3]);
        Assert.All(args.Take(args.Count - 3), a => Assert.DoesNotContain("do shell script", a));
    }

    [Theory]
    [InlineData("echo \"it's fine\"")]
    [InlineData("cd /tmp\nX='a \"b\" $HOME'\necho \"$X (\" ü")]
    public async Task The_macs_shell_runs_any_text(string command)
    {
        if (OperatingSystem.IsWindows()) return;
        // The same text, once as a script file and once the way the Mac's shell gets it.
        var plain = LinuxFacts.Run("/bin/bash", ["-c", command]);
        var encoded = LinuxFacts.Run("/bin/bash", ["-c", BashShell.Encoded(command)]);
        Assert.Equal((0, plain.Output), (encoded.Code, encoded.Output));

        await using var shell = new BashShell(NullLogger.Instance);
        var output = new StringBuilder();
        var ready = new SemaphoreSlim(0);
        shell.Output += (line, _) => { lock (output) output.Append(line).Append('\n'); };
        shell.Ready += _ => ready.Release();
        shell.Start();
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(20)));
        shell.Run(command);
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(20)));
        shell.Run("pwd; echo \"[$X]\"");   // the folder and variables carry over
        Assert.True(await ready.WaitAsync(TimeSpan.FromSeconds(20)));
        lock (output) Assert.StartsWith(plain.Output, output.ToString());
        if (command.StartsWith("cd", StringComparison.Ordinal)) Assert.Contains("tmp\n[a \"b\" $HOME]", output.ToString());
    }
}

/// <summary>The Mac install command, its script, and what a Mac is and isn't sent.</summary>
public sealed class LinuxAgentMacInstallTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly byte[] _mac = RandomNumberGenerator.GetBytes(40_000);

    public void Dispose() => _factory.Dispose();

    private void AddMacBuild()
    {
        Directory.CreateDirectory(Path.Combine(_factory.AgentPackageFolder, "osx-arm64"));
        File.WriteAllBytes(Path.Combine(_factory.AgentPackageFolder, "osx-arm64", "devicehaven-agent"), _mac);
        File.WriteAllText(Path.Combine(_factory.AgentPackageFolder, "version.txt"), "9.9.9\n");
    }

    [Fact]
    public async Task Without_a_mac_build_the_script_says_so()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/agent/install/macos.sh");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("no Mac agent", await response.Content.ReadAsStringAsync());
        using var admin = _factory.CreateAdminClient();
        var code = await (await admin.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 })).Content.ReadFromJsonAsync<EnrollmentCodeResponse>();
        Assert.Null(code!.MacInstallCommand);
    }

    [Fact]
    public async Task The_script_pins_this_server_and_checks_the_download()
    {
        using var client = _factory.CreateClient();
        AddMacBuild();
        using var admin = _factory.CreateAdminClient();
        var code = (await (await admin.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 })).Content.ReadFromJsonAsync<EnrollmentCodeResponse>())!;
        Assert.Matches(@"^curl -fsSk --pinnedpubkey sha256//[A-Za-z0-9+/]{43}= https://\S+/api/agent/install/macos\.sh \| sudo sh -s -- --code [A-Z0-9-]+$", code.MacInstallCommand);
        Assert.Null(code.LinuxInstallCommand);

        var script = await client.GetStringAsync("/api/agent/install/macos.sh");
        Assert.StartsWith("#!/bin/sh\n", script);
        Assert.DoesNotContain("\r", script);
        Assert.DoesNotContain("@@", script);
        Assert.Contains($"SHA='{Convert.ToHexStringLower(SHA256.HashData(_mac))}'", script);
        Assert.Contains("\nDAEMON\n", script);
        Assert.Equal(_mac, await client.GetByteArrayAsync("/api/agent/install/osx-arm64"));
        if (!OperatingSystem.IsWindows())
        {
            var file = Path.Combine(_factory.AgentPackageFolder, "check.sh");
            await File.WriteAllTextAsync(file, script);
            Assert.Equal(0, LinuxFacts.Run("/bin/sh", ["-n", file]).Code);
        }

        var fp = new string('A', 64);
        Assert.Null(MacInstallScript.Build("https://server:8443';id;'", fp, "sha256//" + new string('A', 43) + "=", "1.2.3", fp));
        Assert.Null(MacInstallScript.Build("https://server:8443", fp, "sha256//" + new string('A', 43) + "=", "1.2.3", "x'"));
    }

    [Fact]
    public async Task A_mac_gets_its_own_build_and_no_windows_apps()
    {
        AddMacBuild();
        using var admin = _factory.CreateAdminClient();
        await admin.PutAsJsonAsync("/api/admin/agent-updates", new { mode = "auto" });
        using var client = _factory.CreateClient();
        var enrol = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(await _factory.CreateCodeAsync(), "macbook", "macOS Sequoia 15.2", "15.2", "1.0.0"), ProtocolJson.Default.EnrollRequest);
        var device = (await enrol.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", device.DeviceToken);

        await admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Google.Chrome", name = "Google Chrome" });
        var store = _factory.Services.GetRequiredService<Store>();
        var app = store.ListCatalog().First(a => a.Id == "Google.Chrome");
        Assert.Equal(0, store.QueueAppJob(CommandKinds.InstallApps, [app], [device.DeviceId], "test"));   // before its first report, too

        var inventory = new InventorySnapshot("macbook", "macOS Sequoia 15.2", "15.2", "24C101", "Apple", "MacBook Air", null, "Apple M2", 8, 16L << 30, null, [],
            [new InstalledApp("Google Chrome", "100.0.0.0", "Google LLC")], DateTimeOffset.UtcNow) with { Platform = AgentPlatforms.MacOS, Kind = DeviceKinds.Laptop, Mac = new MacHealth(FileVault: true) };
        var checkIn = await client.PostAsJsonAsync("/api/agent/checkin", new CheckInRequest("1.0.0", DateTimeOffset.UtcNow, null, inventory) with { Runtime = "osx-arm64" }, ProtocolJson.Default.CheckInRequest);
        var response = (await checkIn.Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_mac)), response.AgentUpdate!.Sha256);
        Assert.Equal(_mac, await client.GetByteArrayAsync("/api/agent/update/9.9.9?runtime=osx-arm64"));

        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{device.DeviceId}");
        Assert.True(detail.GetProperty("inventory").GetProperty("mac").GetProperty("fileVault").GetBoolean());
        Assert.Equal("macos", detail.GetProperty("device").GetProperty("platform").GetString());
        Assert.Equal(0, store.QueueAppJob(CommandKinds.InstallApps, [app], [device.DeviceId], "test"));
        Assert.Empty(store.GetCatalogAppStatus("Google.Chrome")!.Value.Devices);
    }
}
