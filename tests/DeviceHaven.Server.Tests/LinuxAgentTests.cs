using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>The Linux agent: what it reads from the system, and how the server hands it out.</summary>
public sealed class LinuxFactsTests
{
    [Fact]
    public void Reads_os_release_with_and_without_quotes()
    {
        var map = LinuxFacts.ParseOsRelease("""
            PRETTY_NAME="Ubuntu 24.04.1 LTS"
            NAME="Ubuntu"
            VERSION_ID="24.04"
            ID=ubuntu
            # a comment
            HOME_URL='https://www.ubuntu.com/'
            """);
        Assert.Equal("Ubuntu 24.04.1 LTS", map["PRETTY_NAME"]);
        Assert.Equal("24.04", map["VERSION_ID"]);
        Assert.Equal("ubuntu", map["ID"]);
        Assert.Equal("https://www.ubuntu.com/", map["HOME_URL"]);
    }

    [Fact]
    public void Reads_memory_and_processor()
    {
        Assert.Equal(16_318_440L * 1024, LinuxFacts.MemInfoBytes("MemTotal:       16318440 kB\nMemFree:  1 kB\n", "MemTotal"));
        Assert.Null(LinuxFacts.MemInfoBytes("MemFree: 1 kB", "MemTotal"));
        Assert.Contains("Ryzen", LinuxFacts.CpuName("processor\t: 0\nmodel name\t: AMD Ryzen 7 5800X 8-Core Processor\n"));
    }

    [Fact]
    public void Lists_real_disks_once_each_with_the_root_first()
    {
        var mounts = """
            proc /proc proc rw 0 0
            /dev/sda2 /home ext4 rw 0 0
            /dev/nvme0n1p2 / ext4 rw,relatime 0 0
            tmpfs /run tmpfs rw 0 0
            /dev/nvme0n1p1 /boot/efi vfat rw 0 0
            /dev/sda2 /var/lib/docker ext4 rw 0 0
            /dev/loop3 /snap/core/1 squashfs ro 0 0
            rpool/data /rpool/data zfs rw 0 0
            rpool/data/vm-100 /rpool/data/vm-100 zfs rw 0 0
            /dev/sdb1 /mnt/my\040disk ext4 rw 0 0
            """;
        Assert.Equal(["/", "/home", "/mnt/my disk", "/rpool/data"], LinuxFacts.RealMounts(mounts));
    }

    [Theory]
    [InlineData(true, null, "QEMU", "Standard PC", null, "1", false, DeviceKinds.Proxmox)]
    [InlineData(false, "lxc", null, null, null, null, false, DeviceKinds.Container)]
    [InlineData(false, null, null, null, "Raspberry Pi 5 Model B Rev 1.0", null, false, DeviceKinds.RaspberryPi)]
    [InlineData(false, null, "QEMU", "Standard PC (Q35 + ICH9, 2009)", null, "1", false, DeviceKinds.VirtualMachine)]
    [InlineData(false, null, "LENOVO", "20XW", null, "10", true, DeviceKinds.Laptop)]
    [InlineData(false, null, "Dell Inc.", "OptiPlex 7090", null, "3", false, DeviceKinds.Desktop)]
    [InlineData(false, null, "Supermicro", "X11", null, "17", false, DeviceKinds.Server)]
    public void Works_out_what_kind_of_computer_it_is(bool proxmox, string? container, string? vendor, string? product, string? board, string? chassis, bool battery, string expected) =>
        Assert.Equal(expected, LinuxFacts.Kind(proxmox, container, vendor, product, board, chassis, battery));

    [Fact]
    public void Turns_systemd_units_into_services()
    {
        var units = """
              ssh.service             loaded active   running OpenBSD Secure Shell server
            ● nginx.service           loaded failed   failed  A high performance web server
              systemd-tmpfiles.service loaded active  exited  Create Volatile Files
              gone.service            not-found inactive dead gone.service
            """;
        var files = """
            ssh.service              enabled  enabled
            nginx.service            enabled  enabled
            systemd-tmpfiles.service static   -
            cups.service             disabled enabled
            getty@.service           enabled  enabled
            """;
        var list = LinuxFacts.SystemdServices(units, files);
        Assert.Equal("nginx", list[0].Name);   // failed first
        Assert.Equal("Failed", list[0].Status);
        Assert.Contains(list, s => s is { Name: "ssh", Status: "Running", StartType: "Automatic", DisplayName: "OpenBSD Secure Shell server" });
        Assert.Contains(list, s => s is { Name: "systemd-tmpfiles", Status: "Done", StartType: "Manual" });
        Assert.Contains(list, s => s is { Name: "cups", Status: "Stopped", StartType: "Manual" });
        Assert.DoesNotContain(list, s => s.Name is "gone" or "getty@");
    }

    [Fact]
    public void Turns_openrc_status_into_services()
    {
        var list = LinuxFacts.OpenRcServices("""
            Runlevel: default
             sshd                                          [  started  ]
             crond                                         [  crashed  ]
            Dynamic Runlevel: needed/wanted
             networking                                    [  started  ]
            Runlevel: sysinit
             devfs                                         [  started  ]
            """);
        Assert.Equal("crond", list[0].Name);
        Assert.Contains(list, s => s is { Name: "sshd", Status: "Running", StartType: "Automatic" });
        Assert.Contains(list, s => s is { Name: "networking", StartType: "Manual" });
    }

    [Fact]
    public void Reads_the_journal_including_messages_sent_as_bytes()
    {
        var hello = JsonSerializer.Serialize("héllo"u8.ToArray().Select(b => (int)b).ToArray());
        var text = $$"""
            {"__REALTIME_TIMESTAMP":"1766260000000000","PRIORITY":"3","SYSLOG_IDENTIFIER":"kernel","MESSAGE":"disk error"}
            {"__REALTIME_TIMESTAMP":"1766260001000000","PRIORITY":"4","_COMM":"app","MESSAGE":{{hello}}}
            not json
            """;
        var list = LinuxFacts.ParseJournal(text, 10);
        Assert.Equal(2, list.Count);
        Assert.Equal("Error", list[0].Level);
        Assert.Equal("kernel", list[0].Source);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766260000), list[0].At);
        Assert.Equal("Warning", list[1].Level);
        Assert.Equal("héllo", list[1].Message);
    }

    [Theory]
    [InlineData("sshd", "sshd")]
    [InlineData("/opt/google/chrome/chrome-headless-shell.real --type=renderer --flags", "chrome-headless-shell.real")]
    [InlineData("postgres: checkpointer", "postgres")]
    public void Keeps_process_names_short(string raw, string expected) => Assert.Equal(expected, LinuxFacts.ProcessName(raw));

    [Fact]
    public void Tells_platforms_apart_for_older_agents()
    {
        Assert.Equal(AgentPlatforms.Windows, AgentPlatforms.Of(null, "Windows 11 Pro"));
        Assert.Equal(AgentPlatforms.Linux, AgentPlatforms.Of(null, "Debian GNU/Linux 12 (bookworm)"));
        Assert.Equal(AgentPlatforms.Linux, AgentPlatforms.Of("linux", "Windows 11 Pro"));
        Assert.True(AgentRuntimes.IsLinux("linux-musl-x64"));
        Assert.False(AgentRuntimes.IsLinux("../linux-x64"));
        Assert.False(AgentRuntimes.IsLinux("win-x64"));
    }
}

public sealed class LinuxInstallTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly byte[] _x64 = RandomNumberGenerator.GetBytes(50_000);
    private readonly byte[] _arm = RandomNumberGenerator.GetBytes(40_000);

    public void Dispose() => _factory.Dispose();

    private void AddLinuxBuilds()
    {
        foreach (var (rid, bytes) in new[] { ("linux-x64", _x64), ("linux-arm64", _arm) })
        {
            Directory.CreateDirectory(Path.Combine(_factory.AgentPackageFolder, rid));
            File.WriteAllBytes(Path.Combine(_factory.AgentPackageFolder, rid, "devicehaven-agent"), bytes);
        }
        File.WriteAllText(Path.Combine(_factory.AgentPackageFolder, "version.txt"), "9.9.9\n");
    }

    [Fact]
    public async Task Without_a_linux_build_the_script_says_so_and_codes_have_no_linux_command()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/agent/install/linux.sh");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("no Linux agent", await response.Content.ReadAsStringAsync());

        using var admin = _factory.CreateAdminClient();
        var code = await (await admin.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 })).Content.ReadFromJsonAsync<EnrollmentCodeResponse>();
        Assert.Null(code!.LinuxInstallCommand);
    }

    [Fact]
    public async Task The_script_pins_this_server_and_checks_each_download()
    {
        AddLinuxBuilds();
        using var admin = _factory.CreateAdminClient();
        var code = (await (await admin.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 })).Content.ReadFromJsonAsync<EnrollmentCodeResponse>())!;
        var certs = _factory.Services.GetRequiredService<Security.CertificateProvider>();
        Assert.Matches(@"^curl -fsSk --pinnedpubkey sha256//[A-Za-z0-9+/]{43}= https://\S+/api/agent/install/linux\.sh \| \$\(command -v sudo\) sh -s -- --code [A-Z0-9-]+$", code.LinuxInstallCommand);
        Assert.Contains(certs.PublicKeyPin, code.LinuxInstallCommand);
        Assert.EndsWith(code.Code, code.LinuxInstallCommand);

        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/agent/install/linux.sh");
        response.EnsureSuccessStatusCode();
        var script = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("#!/bin/sh\n", script);
        Assert.DoesNotContain("\r", script);
        Assert.DoesNotContain("@@", script);
        Assert.Contains($"FINGERPRINT='{certs.Fingerprint}'", script);
        Assert.Contains($"PIN='{certs.PublicKeyPin}'", script);
        Assert.Contains("VERSION='9.9.9'", script);
        Assert.Contains($"linux-x64) SHA='{Convert.ToHexStringLower(SHA256.HashData(_x64))}'", script);
        Assert.Contains($"linux-arm64) SHA='{Convert.ToHexStringLower(SHA256.HashData(_arm))}'", script);
        Assert.DoesNotContain("linux-musl-x64) SHA", script);   // not built here
        Assert.Contains("[ \"$(id -u)\" -eq 0 ]", script);
        Assert.Contains("ExecStart=/opt/devicehaven/agent/devicehaven-agent", script);
        Assert.Contains("supervise-daemon", script);

        Assert.Equal(_x64, await client.GetByteArrayAsync("/api/agent/install/linux-x64"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agent/install/linux-musl-x64")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agent/install/win-x64")).StatusCode);
    }

    [Fact]
    public void The_script_refuses_values_that_would_break_out_of_it()
    {
        var fp = new string('A', 64);
        var pin = "sha256//" + new string('A', 43) + "=";
        Assert.NotNull(LinuxInstallScript.Build("https://server:8443", fp, pin, "1.2.3", new Dictionary<string, string> { ["linux-x64"] = fp }));
        Assert.Null(LinuxInstallScript.Build("https://server:8443';rm -rf /;'", fp, pin, "1.2.3", new Dictionary<string, string>()));
        Assert.Null(LinuxInstallScript.Build("https://server:8443", "x'", pin, "1.2.3", new Dictionary<string, string>()));
        Assert.Null(LinuxInstallScript.Build("https://server:8443", fp, pin, "1.2.3", new Dictionary<string, string> { ["linux-x64') x"] = fp }));
    }

    [Fact]
    public async Task Linux_agents_get_their_own_build_and_report_their_platform()
    {
        AddLinuxBuilds();
        using var admin = _factory.CreateAdminClient();
        await admin.PutAsJsonAsync("/api/admin/agent-updates", new { mode = "auto" });
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient();
        var enrol = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "pve1", "Debian GNU/Linux 12 (bookworm)", "12", "1.0.0"), ProtocolJson.Default.EnrollRequest);
        var device = (await enrol.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", device.DeviceToken);

        var inventory = new InventorySnapshot("pve1", "Debian GNU/Linux 12 (bookworm)", "12", "6.8.12-4-pve", "QEMU", "Standard PC", null, "AMD EPYC", 4, 8L << 30,
            null, [], [], DateTimeOffset.UtcNow) with { Platform = AgentPlatforms.Linux, Kind = DeviceKinds.Proxmox };
        var checkIn = await client.PostAsJsonAsync("/api/agent/checkin", new CheckInRequest("1.0.0", DateTimeOffset.UtcNow, null, inventory) with { Runtime = "linux-arm64" }, ProtocolJson.Default.CheckInRequest);
        var response = (await checkIn.Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_arm)), response.AgentUpdate!.Sha256);
        Assert.Equal(_arm.Length, response.AgentUpdate.SizeBytes);
        Assert.Equal(_arm, await client.GetByteArrayAsync("/api/agent/update/9.9.9?runtime=linux-arm64"));

        var listed = await admin.GetFromJsonAsync<JsonElement>("/api/admin/devices");
        var row = listed.EnumerateArray().Single();
        Assert.Equal("linux", row.GetProperty("platform").GetString());
        Assert.Equal("proxmox", row.GetProperty("kind").GetString());
    }
}
