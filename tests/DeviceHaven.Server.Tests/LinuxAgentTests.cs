using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Server.Data;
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

/// <summary>Linux packages: what the four package managers print, and how updates go through a ring.</summary>
public sealed class LinuxAgentUpdateTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private Store Store => _factory.Services.GetRequiredService<Store>();

    public LinuxAgentUpdateTests() => _factory.CreateAdminClient().Dispose();
    public void Dispose() => _factory.Dispose();

    [Fact]
    public void Reads_apt_updates_and_which_are_security_fixes()
    {
        var list = LinuxPackages.ParseApt("""
            NOTE: This is only a simulation!
            Inst libc6 [2.39-0ubuntu8.12] (2.39-0ubuntu8.13 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64])
            Inst openssl [3.0.14-1~deb12u1] (3.0.15-1~deb12u1 Debian-Security:12/stable-security [amd64]) []
            Inst linux-image-6.8.0-60-generic (6.8.0-60.63 Ubuntu:24.04/noble-updates [amd64])
            Inst pve-manager [8.2.4] (8.3.0 Proxmox Debian Bookworm:pve-no-subscription [all])
            Remv old-thing [1.0]
            Conf libc6 (2.39-0ubuntu8.13 Ubuntu:24.04/noble-updates [amd64])
            """);
        Assert.Equal(["libc6", "openssl", "pve-manager"], list.Select(p => p.Name));   // new packages come along with the others
        Assert.Equal([true, true, false], list.Select(p => p.Security));
        Assert.Equal(("2.39-0ubuntu8.12", "2.39-0ubuntu8.13", "Ubuntu:24.04/noble-security", true), (list[0].Current, list[0].Available, list[0].Source, list[0].MayRestart));
        Assert.Equal("Proxmox Debian Bookworm:pve-no-subscription", list[2].Source);
    }

    [Fact]
    public void Reads_dnf_updates_with_epochs_and_wrapped_lines()
    {
        var installed = LinuxPackages.ParseRpm("bash\t0:5.2.26-3.fc40\nopenssl-libs\t1:3.2.1-2.fc40\nkernel-core\t0:6.8.5-301.fc40\nkernel-core\t0:6.8.9-300.fc40\n");
        var list = LinuxPackages.ParseDnf("""

            bash.x86_64                    5.2.32-1.fc40            updates
            openssl-libs.x86_64            1:3.2.2-3.fc40           updates
            kernel-core.x86_64             6.10.3-200.fc40          updates
            a-package-with-a-very-long-name-that-wraps.noarch
                                           2.0-1.fc40               updates
            Obsoleting Packages
            newer.x86_64                   1.0-1.fc40               updates
            """, "FEDORA-2024-abc Important/Sec. openssl-libs-1:3.2.2-3.fc40.x86_64\nFEDORA-2024-def Moderate/Sec. bash-5.2.99-1.fc40.x86_64\n", installed);
        Assert.Equal(["bash", "openssl-libs", "kernel-core", "a-package-with-a-very-long-name-that-wraps"], list.Select(p => p.Name));
        Assert.Equal([false, true, false, false], list.Select(p => p.Security));
        Assert.Equal(("1:3.2.1-2.fc40", "1:3.2.2-3.fc40"), (list[1].Current, list[1].Available));
        Assert.Equal(("6.8.9-300.fc40", true), (list[2].Current, list[2].MayRestart));
    }

    [Fact]
    public void Reads_zypper_and_apk_updates()
    {
        var zypper = LinuxPackages.ParseZypper("""
            S | Repository  | Name    | Current Version  | Available Version | Arch
            --+-------------+---------+------------------+-------------------+-------
            v | Update-oss  | curl    | 8.6.0-150600.2.1 | 8.6.0-150600.4.9  | x86_64
            v | Update-oss  | timezone| 2024a-1.1        | 2024b-1.1         | x86_64
            """, "The following NEW patch is going to be installed:\n  openSUSE-SLE-15.6-2024-1\n\nThe following 2 packages are going to be upgraded:\n  curl libcurl4\n\n2 packages to upgrade.\n");
        Assert.Equal([("curl", true), ("timezone", false)], zypper.Select(p => (p.Name, p.Security)));

        var apk = LinuxPackages.ParseApk("Installed:                                Available:\nbusybox-1.36.1-r5                       < 1.36.1-r7 \nca-certificates-bundle-20240226-r0      < 20240705-r0\n");
        Assert.Equal([("busybox", "1.36.1-r5", "1.36.1-r7"), ("ca-certificates-bundle", "20240226-r0", "20240705-r0")], apk.Select(p => (p.Name, p.Current!, p.Available)));
    }

    [Theory]
    [InlineData("libstdc++6", true)]
    [InlineData("libc6:i386", true)]
    [InlineData("python3.12", true)]
    [InlineData("-o=Dir::Etc=/tmp", false)]
    [InlineData("../thing.deb", false)]
    [InlineData("a b", false)]
    [InlineData("a;reboot", false)]
    public void Only_package_names_reach_a_package_manager(string name, bool allowed) => Assert.Equal(allowed, LinuxPackages.IsName(name));

    [Fact]
    public void Says_why_an_update_failed()
    {
        var reason = LinuxPackages.Reason("Reading package lists...", "W: something small\nE: Packages need to be removed but remove is disabled.\n");
        Assert.Equal("Packages need to be removed but remove is disabled.", reason);
        Assert.True(LinuxPackages.OnePackagesFault(reason));
        Assert.False(LinuxPackages.OnePackagesFault("Could not resolve 'deb.debian.org'"));
    }

    [Fact]
    public void A_kernel_installed_since_the_start_needs_a_restart()
    {
        var modules = Directory.CreateTempSubdirectory("dh-modules").FullName;
        try
        {
            void Kernel(string version, DateTime at) { var f = Path.Combine(Directory.CreateDirectory(Path.Combine(modules, version)).FullName, "modules.dep"); File.WriteAllText(f, ""); File.SetLastWriteTimeUtc(f, at); }
            var boot = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
            Assert.False(LinuxPackageManager.NewKernel(Path.Combine(modules, "none"), "6.8.0-50", boot));
            Kernel("6.8.0-49", boot.UtcDateTime.AddDays(-60));
            Kernel("6.8.0-50", boot.UtcDateTime.AddDays(-9));
            Assert.False(LinuxPackageManager.NewKernel(modules, "6.8.0-50", boot));
            Kernel("6.8.0-51", boot.UtcDateTime.AddDays(1));
            Assert.True(LinuxPackageManager.NewKernel(modules, "6.8.0-50", boot));
            Assert.True(LinuxPackageManager.NewKernel(modules, "6.6.1-lts", boot.AddYears(1)));   // the running kernel's modules are gone
        }
        finally { Directory.Delete(modules, true); }
    }

    [Fact]
    public void Reads_drives_and_their_health()
    {
        var drives = LinuxHealthReader.ParseLsblk("""
            {"blockdevices":[{"name":"zram0","model":null,"size":4,"rota":false,"tran":null,"type":"disk"},
             {"name":"nvme0n1","model":"Samsung SSD 980 1TB","size":1000204886016,"rota":false,"tran":"nvme","type":"disk"},
             {"name":"sda","model":"WDC WD40EFRX","size":"4000787030016","rota":"1","tran":"sata","type":"disk"}]}
            """);
        Assert.Equal([("nvme0n1", "Samsung SSD 980 1TB (nvme0n1)", "SSD", "NVMe"), ("sda", "WDC WD40EFRX (sda)", "HDD", "SATA")], drives.Select(d => (d.Device, d.Drive.Name, d.Drive.MediaType!, d.Drive.BusType!)));

        Assert.Equal(("Healthy", 7, 0L), LinuxHealthReader.ParseSmart("""{"smart_status":{"passed":true},"nvme_smart_health_information_log":{"percentage_used":7,"media_errors":0}}"""));
        Assert.Equal(("Warning", null, 8L), LinuxHealthReader.ParseSmart("""
            {"smart_status":{"passed":true},"ata_smart_attributes":{"table":[{"id":5,"value":100,"raw":{"value":3}},{"id":197,"value":200,"raw":{"value":8}},{"id":198,"value":200,"raw":{"value":0}}]}}
            """));
        Assert.Equal("Unhealthy", LinuxHealthReader.ParseSmart("""{"smart_status":{"passed":false}}""")!.Value.Health);
        Assert.Null(LinuxHealthReader.ParseSmart("""{"smartctl":{"exit_status":2}}"""));
        Assert.Null(LinuxHealthReader.ParseSmart("not json"));
    }

    [Fact]
    public void Reads_zfs_pools_and_software_raid()
    {
        var pools = LinuxHealthReader.ParseZpool("""
              pool: rpool
             state: ONLINE
              scan: scrub repaired 0B in 00:04:11 with 0 errors on Sun Nov  8 00:28:12 2026
            config:

            	NAME        STATE     READ WRITE CKSUM
            	rpool       ONLINE       0     0     0
            	  nvme0n1p3 ONLINE       0     0     0

            errors: No known data errors

              pool: tank
             state: DEGRADED
            status: One or more devices could not be used
            config:

            	NAME        STATE     READ WRITE CKSUM
            	tank        DEGRADED     0     0     0
            	  mirror-0  DEGRADED     0     0     0
            	    sda     ONLINE       0     0     0
            	    sdb     UNAVAIL      0     0     0  cannot open

            errors: No known data errors
            """);
        Assert.Equal([("rpool", true), ("tank", false)], pools.Select(p => (p.Name, p.Healthy)));
        Assert.StartsWith("scrub repaired", pools[0].Detail);
        Assert.Equal("mirror-0 is DEGRADED", pools[1].Detail);

        var raid = LinuxHealthReader.ParseMdstat("""
            Personalities : [raid1] [raid6]
            md0 : active raid1 sdb1[1] sda1[0]
                  976630464 blocks super 1.2 [2/2] [UU]

            md1 : active raid1 sdd1[2] sdc1[0]
                  976630464 blocks super 1.2 [2/1] [U_]
                  [=>...................]  recovery =  8.5% (83145/976630) finish=99.1min speed=150000K/sec

            unused devices: <none>
            """);
        Assert.Equal([("md0", "RAID 1", "active", true), ("md1", "RAID 1", "degraded", false)], raid.Select(p => (p.Name, p.Kind, p.State, p.Healthy)));
        Assert.Equal("1 of 2 drives missing. Rebuilding, 8% done", raid[1].Detail);
    }

    [Fact]
    public void Reads_ssh_and_firewall_settings()
    {
        Assert.Equal((true, "yes"), LinuxHealthReader.ParseSshd("port 22\npermitrootlogin yes\nusepam yes\npasswordauthentication yes\nkbdinteractiveauthentication no\n"));
        Assert.Equal((false, "keys"), LinuxHealthReader.ParseSshd("permitrootlogin yes\nusepam yes\npasswordauthentication no\nkbdinteractiveauthentication no\n"));
        Assert.Equal((true, "keys"), LinuxHealthReader.ParseSshd("permitrootlogin without-password\nusepam yes\npasswordauthentication no\nkbdinteractiveauthentication yes\n"));
        Assert.Equal((null, null), LinuxHealthReader.ParseSshd(""));

        Assert.True(LinuxHealthReader.DropsInput("table inet filter {\n\tchain input {\n\t\ttype filter hook input priority filter; policy drop;\n\t}\n}"));
        Assert.False(LinuxHealthReader.DropsInput("table ip filter {\n\tchain INPUT {\n\t\ttype filter hook input priority filter; policy accept;\n\t}\n\tchain FORWARD {\n\t\ttype filter hook forward priority filter; policy drop;\n\t}\n}"));
        Assert.True(LinuxHealthReader.InputRules("-P INPUT DROP\n-A INPUT -i lo -j ACCEPT\n"));
        Assert.False(LinuxHealthReader.InputRules("-P INPUT ACCEPT\n"));
    }

    private static InventorySnapshot Server(LinuxHealth linux, long free = 5L << 30) => ServerSecurityTests.SampleInventory() with
    {
        OsName = "Debian GNU/Linux 12", Platform = AgentPlatforms.Linux, Kind = DeviceKinds.Server, DefenderRealTimeOn = null, Security = null, Batteries = null, Drives = null,
        Disks = [new DiskInfo("/", 20L << 30, free, null)], Linux = linux,
    };

    [Fact]
    public void Storage_and_services_raise_problems_and_small_disks_dont()
    {
        Assert.Empty(HealthRules.Find(Server(new LinuxHealth())));   // 5 of 20 GB free is fine on a server
        Assert.Equal(ProblemKinds.LowDisk, Assert.Single(HealthRules.Find(Server(new LinuxHealth(), free: 1L << 30))).Kind);
        var found = HealthRules.Find(Server(new LinuxHealth(FailedServices: ["nginx"], Pools: [new("tank", "ZFS", "DEGRADED", false, "sdb is UNAVAIL"), new("rpool", "ZFS", "ONLINE", true)])));
        Assert.Equal([ProblemKinds.DriveProblem, ProblemKinds.ServiceFailed], found.Select(p => p.Kind));
        Assert.Contains("ZFS tank is degraded: sdb is UNAVAIL", found[0].Message);
    }

    [Fact]
    public void Linux_computers_have_their_own_security_checks()
    {
        SecurityScore Score(LinuxHealth h, int? days = 0, bool ring = false) => SecurityRules.Score(new(Server(h), false, false, days, ring));
        var open = Score(new LinuxHealth("apt", true, true, "yes", "nftables", false, false), days: 20);
        Assert.Equal(0, open.Score);
        Assert.DoesNotContain(open.Checks, c => c.Id is "bitlocker" or "defender");
        Assert.Equal(100, Score(new LinuxHealth("apt", true, false, "keys", "ufw", true, false), ring: true).Score);
        // A container without SSH: its host's firewall isn't its own to fail.
        Assert.Equal(100, Score(new LinuxHealth("apk", false), ring: true).Score);
    }

    private async Task<Guid> EnrollAsync(string name)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, name, "Debian GNU/Linux 12", "12", "0.13.170"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private void Report(Guid device, params PackageUpdate[] packages) =>
        Store.SaveUpdateReport(device, new UpdateReport([], [], _factory.Time.GetUtcNow(), false, Packages: packages), Guid.NewGuid().ToString());

    private static PackageUpdate OpenSsl(string version = "3.0.15") => new("openssl", "3.0.14", version, true, "Debian-Security:12/stable-security", false);
    private static readonly PackageUpdate Nginx = new("nginx", "1.22.0", "1.22.1", false, "Debian:12.6/stable", false);

    private void SetRing(RingSettings settings, long? ring = null, params RingTarget[] assigned)
    {
        var r = Store.ListRingsRaw().Single(x => ring is null ? x.IsDefault : x.Id == ring);
        Assert.Null(Store.SaveRing(r.Id, new RingSave(r.Name, r.Description, settings, assigned.Length == 0 ? r.Assigned : assigned), "tim"));
    }

    private string? Status(Guid pc, string key) => Store.GetDeviceUpdates(pc).Updates.Single(u => u.Key == key).ApprovalStatus;

    [Fact]
    public async Task A_ring_installs_security_fixes_at_once_and_the_rest_after_its_wait()
    {
        var server = await EnrollAsync("WEB-1");
        Report(server, OpenSsl(), Nginx);
        Assert.Equal(0, Store.AutoApprove(server));   // until the ring says so, they wait for someone

        SetRing(new RingSettings(LinuxSecurityAuto: true, LinuxOtherAuto: true, LinuxOtherDelayDays: 5, LinuxRestart: true));
        Assert.Equal(1, Store.AutoApprove(server));
        Assert.Equal(("approved", null), (Status(server, "openssl"), Status(server, "nginx")));

        var command = Assert.Single(Store.TakePendingCommands(server), c => c.Kind == CommandKinds.InstallLinuxUpdates);
        var payload = JsonSerializer.Deserialize(command.PayloadJson!, ProtocolJson.Default.InstallUpdatesPayload)!;
        Assert.Equal(["openssl"], payload.Keys);
        Assert.True(payload.Restart);
        Store.RecordResults(server, [new CommandResult(command.Id, true, "1 of 1 installed", _factory.Time.GetUtcNow(), [new ItemResult("openssl", true, "Installed")])]);
        var row = Assert.Single(Store.UpdateHistory(30, null, UpdateKinds.Linux, null, null, false).Rows);
        Assert.Equal(("openssl", "3.0.15", true), (row.Title, row.Version, row.Ok));

        _factory.Time.Advance(TimeSpan.FromDays(5));
        Assert.Equal(1, Store.AutoApprove(server));
        Assert.Equal("approved", Status(server, "nginx"));
    }

    [Fact]
    public async Task Other_updates_wait_for_the_ring_before_but_security_fixes_dont()
    {
        var test = await EnrollAsync("TEST-1");
        var live = await EnrollAsync("LIVE-1");
        var auto = new RingSettings(LinuxSecurityAuto: true, LinuxOtherAuto: true, LinuxOtherDelayDays: 0);
        var first = Store.CreateRing("Test servers", null, "tim").Id!.Value;
        SetRing(auto, first, new RingTarget(RingTargetKinds.Device, test.ToString(), false));
        SetRing(auto with { GateRingId = first });
        Report(test, OpenSsl(), Nginx);
        Report(live, OpenSsl(), Nginx);

        Store.AutoApprove(live);
        Assert.Equal(("approved", null), (Status(live, "openssl"), Status(live, "nginx")));

        Assert.Equal(2, Store.AutoApprove(test));
        var command = Assert.Single(Store.TakePendingCommands(test), c => c.Kind == CommandKinds.InstallLinuxUpdates);
        Store.RecordResults(test, [new CommandResult(command.Id, true, null, _factory.Time.GetUtcNow(), [new ItemResult("openssl", true, null), new ItemResult("nginx", true, null)])]);
        Store.AutoApprove(live);
        Assert.Equal("approved", Status(live, "nginx"));
    }

    [Fact]
    public async Task Linux_installs_keep_to_the_maintenance_window()
    {
        var server = await EnrollAsync("NIGHT-1");
        var hour = _factory.Time.GetLocalNow().Hour;
        SetRing(new RingSettings(LinuxSecurityAuto: true, Window: new MaintenanceWindow([0, 1, 2, 3, 4, 5, 6], (hour + 3) % 24, (hour + 5) % 24)));
        Report(server, OpenSsl());
        Assert.Equal(1, Store.AutoApprove(server));
        Assert.DoesNotContain(Store.TakePendingCommands(server), c => c.Kind == CommandKinds.InstallLinuxUpdates);
        _factory.Time.Advance(TimeSpan.FromHours(3.5));
        Assert.Contains(Store.TakePendingCommands(server), c => c.Kind == CommandKinds.InstallLinuxUpdates);
    }

    [Fact]
    public async Task Waiting_failed_and_old_packages_count_against_a_computer()
    {
        var server = await EnrollAsync("DB-1");
        Store.RecordCheckIn(server, "0.13.170", "192.168.1.20", Server(new LinuxHealth("apt")), "h1", _factory.Time.GetUtcNow());
        Report(server, OpenSsl(), Nginx);
        var facts = Store.ListDeviceFacts().Single(f => f.Id == server);
        Assert.Equal((1, 2, 0), (facts.SecurityUpdates, facts.AppUpdates, facts.WindowsUpdates));

        var behind = Assert.Single(Store.UpdatesOverview().Behind, b => b.Id == server);
        Assert.Equal(("approval", "2 package updates, 1 for security, waiting for you to approve."), (behind.Reason, behind.Detail));

        // Its ring gets to them by itself: it isn't behind, just not due.
        SetRing(new RingSettings(LinuxSecurityAuto: true, LinuxSecurityDelayDays: 3, LinuxOtherAuto: true));
        Assert.DoesNotContain(Store.UpdatesOverview().Behind, b => b.Id == server);

        Store.Approve([new ApprovalItem(UpdateKinds.Linux, "nginx", [server])], "me");
        Assert.Equal("installing", Assert.Single(Store.UpdatesOverview().Behind, b => b.Id == server).Reason);
        var command = Assert.Single(Store.TakePendingCommands(server), c => c.Kind == CommandKinds.InstallLinuxUpdates);
        Store.RecordResults(server, [new CommandResult(command.Id, false, null, _factory.Time.GetUtcNow(), [new ItemResult("nginx", false, "It would remove nginx-extras.")])]);
        behind = Assert.Single(Store.UpdatesOverview().Behind, b => b.Id == server);
        Assert.Equal(("failed", "It would remove nginx-extras.", UpdateFixes.Retry), (behind.Reason, behind.Detail, behind.Fix));
        Assert.Null(Store.FixUpdates(server, UpdateFixes.Retry, "me"));
        Assert.Equal("approved", Status(server, "nginx"));

        // The wait is counted from the version, not the package.
        _factory.Time.Advance(TimeSpan.FromDays(16));
        Report(server, OpenSsl());
        Assert.False(Assert.Single(Store.ListDeviceSecurity(server)).Score.Checks.Single(c => c.Id == "updates").Passed);
        Report(server, OpenSsl("3.0.16"));
        Assert.True(Assert.Single(Store.ListDeviceSecurity(server)).Score.Checks.Single(c => c.Id == "updates").Passed);
    }
}
