using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using DeviceHaven.Agent.Interop;
using DeviceHaven.Shared;

namespace DeviceHaven.Boot;

/// <summary>
/// Runs in Windows PE. After a PC starts from the network, nothing happens to it until someone
/// approves its code in the DeviceHaven console and chooses an image. Started from a DeviceHaven USB
/// drive, it installs the image on the drive, choosing the disk at the PC (never the USB drive itself).
/// </summary>
internal static class Program
{
    private static HttpClient _http = null!;
    private static BootHelloResponse _session = null!;
    /// <summary>
    /// A USB install keeps what it shows on the USB drive (DeviceHaven\logs), because nothing reaches the
    /// server from it: when it stops, the reason can still be read after the PC has restarted.
    /// </summary>
    private static string? _log;

    private static int Main()
    {
        Console.Title = "DeviceHaven network install";
        try
        {
            return RunAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunAsync()
    {
        Header();
        // Started straight from Windows PE's registry, so start its networking here.
        try { await RunAsync("wpeinit.exe", []).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
        if (FindUsbPlan() is { } usb) return await InstallFromUsbAsync(usb.Plan, usb.Root).ConfigureAwait(false);
        var configPath = Path.Combine(AppContext.BaseDirectory, "boot.json");
        var config = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(configPath), ProtocolJson.Default.BootConfig)
            ?? throw new InvalidDataException("boot.json is missing.");

        var hello = Describe();
        Line($"This PC:  {hello.Manufacturer} {hello.Model}   serial {hello.Serial ?? "unknown"}");
        Line($"Network:  {string.Join(", ", hello.Macs)}");
        foreach (var d in hello.Disks) Line($"Disk {d.Number}:   {d.Name}  {d.SizeBytes / 1_000_000_000:N0} GB");
        Line("");

        // The network can take a few seconds to come up after wpeinit.
        var server = await ConnectAsync(config).ConfigureAwait(false);
        Line($"Connected to {server}");
        var r = await _http.PostAsJsonAsync("api/boot/hello", hello, ProtocolJson.Default.BootHello).ConfigureAwait(false);
        r.EnsureSuccessStatusCode();
        _session = (await r.Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse).ConfigureAwait(false))!;
        _http.DefaultRequestHeaders.Add("X-Boot-Token", _session.Token);

        Line("");
        Console.ForegroundColor = ConsoleColor.Yellow;
        Line($"   Approve this PC in the DeviceHaven console (Imaging page).   Code:  {_session.Code}");
        Console.ResetColor();
        Line("   Nothing on this PC is changed until you do.");
        Line("");

        BootPlan plan;
        while (true)
        {
            plan = (await _http.GetFromJsonAsync($"api/boot/{_session.SessionId}", ProtocolJson.Default.BootPlan).ConfigureAwait(false))!;
            if (plan.Status != BootStatus.Waiting) break;
            await Task.Delay(3000).ConfigureAwait(false);
        }
        if (plan.Status == BootStatus.Capture) return await CaptureAsync().ConfigureAwait(false);
        if (plan.Status == BootStatus.Rejected)
        {
            Line(plan.Message ?? "The install was cancelled in the console.");
            // Nobody may be at the PC (it gave up waiting, or the rules sent it back to its disk): restart by itself.
            Line("Restarting in 30 seconds (or press any key).");
            for (var i = 0; i < 300 && !KeyWaiting(); i++) await Task.Delay(100).ConfigureAwait(false);
            Reboot();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Red;
        Line($"Approved: installing {plan.ImageName}. Everything on disk {plan.DiskNumber} will be erased.");
        Console.ResetColor();
        if (!await CountdownAsync().ConfigureAwait(false)) return 0;

        await PartitionAsync(plan.DiskNumber).ConfigureAwait(false);

        // 2. The image, checked against its fingerprint.
        var wim = @"W:\DeviceHaven\install.wim";
        Directory.CreateDirectory(Path.GetDirectoryName(wim)!);
        await StepAsync("Downloading the image", 5).ConfigureAwait(false);
        await DownloadAsync($"api/boot/{_session.SessionId}/image", wim, plan.WimSize).ConfigureAwait(false);
        await StepAsync("Checking the download", 60).ConfigureAwait(false);
        string hash;
        await using (var s = File.OpenRead(wim)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(s).ConfigureAwait(false));
        if (!string.Equals(hash, plan.WimSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The image didn't match its fingerprint, so it wasn't used.");

        await StepAsync("Installing Windows", 65).ConfigureAwait(false);
        await RunAsync("dism.exe", ["/English", "/Apply-Image", $"/ImageFile:{wim}", "/Index:1", @"/ApplyDir:W:\"]).ConfigureAwait(false);
        File.Delete(wim);
        Directory.Delete(Path.GetDirectoryName(wim)!, recursive: true);

        // Drivers for this PC's model, chosen by the server from what the PC said.
        if (plan.Drivers is { Count: > 0 } packs)
        {
            var zips = new List<(string Name, string Zip)>();
            foreach (var d in packs)
            {
                var zip = Path.Combine(DriverWork, $"{d.Id:N}.zip");
                Directory.CreateDirectory(DriverWork);
                await StepAsync($"Downloading drivers: {d.Name}", 86).ConfigureAwait(false);
                try
                {
                    using (var response = await _http.GetAsync($"api/boot/{_session.SessionId}/drivers/{d.Id}", HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        await using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        await using var target = File.Create(zip);
                        await body.CopyToAsync(target).ConfigureAwait(false);
                    }
                    if (string.Equals(await Sha256Async(zip), d.Sha256, StringComparison.OrdinalIgnoreCase)) zips.Add((d.Name, zip));
                    else Line($"   {d.Name} didn't match its fingerprint, so it wasn't used.");
                }
                catch (HttpRequestException ex) { Line($"   Couldn't download {d.Name}: {ex.Message}"); }
            }
            await AddDriversAsync(zips).ConfigureAwait(false);
        }
        await FinishAsync(plan.AnswerFile, plan.WifiProfile, null).ConfigureAwait(false);
        await WaitForBootStickOutAsync().ConfigureAwait(false);
        Line("Done. Restarting in 5 seconds…");
        await Task.Delay(5000).ConfigureAwait(false);
        Reboot();
        return 0;
    }

    /// <summary>The DeviceHaven boot stick this PC started from, if it did.</summary>
    private static string? FindBootStick()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && File.Exists(Path.Combine(drive.RootDirectory.FullName, "DeviceHaven", "boot-stick.txt"))) return drive.RootDirectory.FullName;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>
    /// Started from a boot stick: wait for it to be taken out before restarting, or a PC that starts from USB first
    /// would start the install all over again. A key restarts anyway.
    /// </summary>
    private static async Task WaitForBootStickOutAsync()
    {
        if (FindBootStick() is null) return;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Line("Windows is installed. Take the USB drive out now; the PC restarts once it's out.");
        Console.ResetColor();
        Line("(Or press any key to restart with it in.)");
        while (FindBootStick() is not null)
        {
            if (Console.KeyAvailable) { Console.ReadKey(true); break; }
            await Task.Delay(1000).ConfigureAwait(false);
        }
    }

    // ---------- Capturing a prepared reference PC ----------

    /// <summary>
    /// The PC was prepared with Sysprep for capturing: its Windows drive is captured into a WIM on that same
    /// drive (left out of the capture), sent to the server in pieces that can carry on after a dropped
    /// connection, then deleted. Nothing else on the PC changes.
    /// </summary>
    private static async Task<int> CaptureAsync()
    {
        Line("This PC was prepared for capturing: its Windows is sent to the server to make images from.");
        var windows = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !d.Name.StartsWith('X') && File.Exists(Path.Combine(d.Name, "Windows", "System32", "config", "SYSTEM")))
            .OrderByDescending(d => d.TotalSize).FirstOrDefault()
            ?? throw new IOException("No Windows drive was found to capture.");
        var root = windows.Name;
        var wim = Path.Combine(root, "DeviceHaven-capture.wim");
        var config = Path.Combine(Path.GetTempPath(), "devicehaven-capture.ini");
        await File.WriteAllTextAsync(config, string.Join("\r\n", "[ExclusionList]", "\\DeviceHaven-capture.wim", "\\$ntfs.log", "\\hiberfil.sys",
            "\\pagefile.sys", "\\swapfile.sys", "\\System Volume Information", "\\RECYCLER", "\\$Recycle.Bin", "\\Windows\\CSC", "",
            "[CompressionExclusionList]", "*.mp3", "*.zip", "*.cab", "\\WINDOWS\\inf\\*.pnf", "")).ConfigureAwait(false);
        Line($"Windows drive: {root}  ({windows.AvailableFreeSpace / 1_000_000_000:N0} GB free)");
        await StepAsync("Capturing Windows (this takes a while)", 10).ConfigureAwait(false);
        if (File.Exists(wim)) File.Delete(wim);
        await RunAsync("dism.exe", ["/English", "/Capture-Image", $"/ImageFile:{wim}", $"/CaptureDir:{root}", "/Name:Captured Windows",
            "/Compress:max", $"/ConfigFile:{config}", "/CheckIntegrity"]).ConfigureAwait(false);

        await StepAsync("Checking the capture", 50).ConfigureAwait(false);
        var size = new FileInfo(wim).Length;
        var sha = await Sha256Async(wim).ConfigureAwait(false);
        const int piece = 16 << 20;
        long sent = 0;
        var buffer = new byte[piece];
        var failures = 0;
        await using (var file = File.OpenRead(wim))
        {
            while (sent < size)
            {
                file.Seek(sent, SeekOrigin.Begin);
                var read = await file.ReadAtLeastAsync(buffer, (int)Math.Min(piece, size - sent), throwOnEndOfStream: false).ConfigureAwait(false);
                try
                {
                    using var content = new ByteArrayContent(buffer, 0, read);
                    using var r = await _http.PutAsync($"api/boot/{_session.SessionId}/capture?offset={sent}", content).ConfigureAwait(false);
                    if (r.StatusCode == System.Net.HttpStatusCode.Conflict)
                    {
                        // The server has a different amount: carry on from there.
                        var have = System.Text.Json.JsonDocument.Parse(await r.Content.ReadAsStringAsync().ConfigureAwait(false)).RootElement.GetProperty("received").GetInt64();
                        sent = Math.Clamp(have, 0, size);
                        continue;
                    }
                    r.EnsureSuccessStatusCode();
                    sent += read;
                    failures = 0;
                }
                catch (HttpRequestException) when (++failures < 10)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5 * failures)).ConfigureAwait(false);
                    continue;
                }
                var pct = (int)(sent * 100 / Math.Max(1, size));
                Console.Write($"\r   {sent / 1_048_576:N0} of {size / 1_048_576:N0} MB ({pct}%)   ");
                if (pct % 5 == 0) await ProgressAsync($"Sending the capture ({pct}%)", 50 + pct * 45 / 100).ConfigureAwait(false);
            }
        }
        Line("");
        var done = await _http.PostAsJsonAsync($"api/boot/{_session.SessionId}/capture/done", new CaptureDone(size, sha), ProtocolJson.Default.CaptureDone).ConfigureAwait(false);
        if (!done.IsSuccessStatusCode) throw new IOException($"The server didn't accept the capture: {await done.Content.ReadAsStringAsync().ConfigureAwait(false)}");
        File.Delete(wim);
        await StepAsync("Captured", 100).ConfigureAwait(false);
        Console.ForegroundColor = ConsoleColor.Green;
        Line("Captured. Make images from it on the Imaging page (Windows ISOs shows it). This PC can be turned off.");
        Console.ResetColor();
        Line("Press any key to turn it off.");
        Console.ReadKey(true);
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), "shutdown") { UseShellExecute = false })?.WaitForExit(); }
        catch (System.ComponentModel.Win32Exception) { }
        return 0;
    }

    // ---------- Installing from a DeviceHaven USB drive ----------

    private static (UsbPlan Plan, string Root)? FindUsbPlan()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                var file = Path.Combine(drive.RootDirectory.FullName, "DeviceHaven", "usb.json");
                if (!File.Exists(file)) continue;
                var plan = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(file), ProtocolJson.Default.UsbPlan);
                if (plan is not null) return (plan, drive.RootDirectory.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static async Task<int> InstallFromUsbAsync(UsbPlan plan, string root)
    {
        var hello = Describe();
        StartUsbLog(root, hello.Serial);
        Line($"Installing {plan.ImageName} from this USB drive.");
        Line($"This PC:  {hello.Manufacturer} {hello.Model}   serial {hello.Serial ?? "unknown"}");
        // Internal disks only (Describe leaves out USB drives), and nothing too small to hold Windows.
        var disks = hello.Disks.Where(d => d.SizeBytes is 0 or >= 20_000_000_000).ToList();
        if (disks.Count == 0) throw new IOException("No internal disk was found to install Windows on.");
        Line("");

        BootDisk target;
        if (disks.Count == 1)
        {
            target = disks[0];
            var earlier = EarlierUsbInstall();
            Console.ForegroundColor = ConsoleColor.Red;
            Line($"Everything on disk {target.Number} ({DiskText(target)}) will be erased.");
            Console.ResetColor();
            if (earlier is not null)
            {
                // Probably the PC started from the drive again by itself: don't erase it a second time unasked.
                Line($"This PC was already installed from a DeviceHaven USB drive ({earlier}).");
                Line("Press Enter to install it again, or any other key to restart (take the USB drive out first).");
                if (Console.ReadKey(true).Key != ConsoleKey.Enter) { Reboot(); return 0; }
            }
            else if (!await CountdownAsync().ConfigureAwait(false)) return 0;
        }
        else
        {
            Line("This PC has more than one disk. Which one should Windows go on? Everything on it will be erased.");
            foreach (var d in disks) Line($"   {d.Number}   {DiskText(d)}");
            while (true)
            {
                Console.Write("Type the disk number and press Enter (or just Enter to stop): ");
                var answer = Console.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(answer)) { Line("Stopped. Nothing was changed."); Reboot(); return 0; }
                if (int.TryParse(answer, out var n) && disks.FirstOrDefault(d => d.Number == n) is { } chosen)
                {
                    target = chosen;
                    break;
                }
                Line("That isn't one of the disks above.");
            }
            Console.ForegroundColor = ConsoleColor.Red;
            Line($"Erasing disk {target.Number} ({DiskText(target)}).");
            Console.ResetColor();
            if (!await CountdownAsync().ConfigureAwait(false)) return 0;
        }
        Line("");

        await PartitionAsync(target.Number).ConfigureAwait(false);
        await StepAsync("Installing Windows", 10).ConfigureAwait(false);
        var sources = Path.Combine(root, "sources");
        var split = Path.Combine(sources, "install.swm");
        string[] apply = File.Exists(split)
            ? ["/English", "/Apply-Image", $"/ImageFile:{split}", $"/SWMFile:{Path.Combine(sources, "install*.swm")}", "/Index:1", @"/ApplyDir:W:\"]
            : ["/English", "/Apply-Image", $"/ImageFile:{Path.Combine(sources, "install.wim")}", "/Index:1", @"/ApplyDir:W:\"];
        await RunAsync("dism.exe", apply).ConfigureAwait(false);

        // Driver packs on the drive that are for this PC's model.
        var packs = (plan.Drivers ?? []).Where(d => ImageRules.ModelMatches(hello.Model, d.Models)).ToList();
        if (packs.Count > 0)
        {
            var zips = new List<(string Name, string Zip)>();
            foreach (var d in packs)
            {
                var zip = Path.Combine(root, "DeviceHaven", "drivers", Path.GetFileName(d.File));
                if (File.Exists(zip) && string.Equals(await Sha256Async(zip), d.Sha256, StringComparison.OrdinalIgnoreCase)) zips.Add((d.Name, zip));
                else Line($"   {d.Name} is missing from the drive or damaged, so it wasn't used.");
            }
            await AddDriversAsync(zips).ConfigureAwait(false);
        }

        // A pre-staged PC's name (by serial number), otherwise the image's name pattern.
        var answerFile = plan.AnswerFile;
        var serial = new string((hello.Serial ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        var name = plan.Names is { } names && serial.Length > 0 && names.TryGetValue(serial, out var staged) ? staged
            : plan.ComputerNamePattern is { } pattern ? ComputerNames.Resolve(pattern, hello.Serial, hello.Macs) : null;
        if (name is not null)
        {
            answerFile = ComputerNames.Apply(answerFile, name);
            Line($"This PC will be called {name}.");
        }
        await FinishAsync(answerFile, plan.WifiProfile, plan.ImageName).ConfigureAwait(false);
        Console.ForegroundColor = ConsoleColor.Green;
        Line("Done. Take out the USB drive now. Restarting in 20 seconds…");
        Console.ResetColor();
        await Task.Delay(20000).ConfigureAwait(false);
        Reboot();
        return 0;
    }

    private static string DiskText(BootDisk d) => $"{d.Name ?? "disk"}, {d.SizeBytes / 1_000_000_000:N0} GB";

    /// <summary>When a fixed drive already holds a Windows this installer put there, what it says.</summary>
    private static string? EarlierUsbInstall()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            try
            {
                var marker = Path.Combine(drive.RootDirectory.FullName, InstallFiles.UsbMarker);
                if (drive.IsReady && File.Exists(marker)) return File.ReadAllText(marker).Trim();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>15 seconds to change your mind. False if Esc was pressed (and the PC is restarting).</summary>
    private static async Task<bool> CountdownAsync()
    {
        for (var i = 15; i > 0; i--)
        {
            Console.Write($"\r   Starting in {i,2} seconds. Press Esc to stop.   ");
            for (var t = 0; t < 10; t++)
            {
                if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape)
                {
                    await ProgressAsync("Stopped at the PC", 0, failed: true).ConfigureAwait(false);
                    Line("\nStopped. Nothing was changed. Press any key to restart.");
                    Console.ReadKey(true);
                    Reboot();
                    return false;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        Line("");
        return true;
    }

    // ---------- The install itself (network and USB) ----------

    /// <summary>EFI, MSR, Windows: the same layout Windows Setup makes. Mounted at S: and W:.</summary>
    private static async Task PartitionAsync(int disk)
    {
        await StepAsync("Preparing the disk", 2).ConfigureAwait(false);
        var script = Path.Combine(Path.GetTempPath(), "dh-disk.txt");
        File.WriteAllText(script, $"""
            select disk {disk}
            clean
            convert gpt
            create partition efi size=300
            format quick fs=fat32 label="System"
            assign letter=S
            create partition msr size=16
            create partition primary
            format quick fs=ntfs label="Windows"
            assign letter=W
            exit
            """);
        await RunAsync("diskpart.exe", ["/s", script]).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts Windows Boot Manager first in the firmware's start order, so the PC doesn't start from the network
    /// again after the restart. Some firmware (Dell's included) keeps the network first otherwise.
    /// Best effort: the server also sends a just-installed PC to its disk.
    /// </summary>
    private static async Task StartWindowsFirstAsync()
    {
        try
        {
            var list = await OutputAsync("bcdedit.exe", ["/enum", "firmware"]).ConfigureAwait(false);
            string? id = null;
            foreach (var block in list.Replace("\r", "", StringComparison.Ordinal).Split("\n\n"))
            {
                if (!block.Contains(@"\EFI\Microsoft\Boot\bootmgfw.efi", StringComparison.OrdinalIgnoreCase)) continue;
                var line = block.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("identifier", StringComparison.OrdinalIgnoreCase));
                if (line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is { } found && found.StartsWith('{')) { id = found; break; }
            }
            if (id is null) return;
            await RunAsync("bcdedit.exe", ["/set", "{fwbootmgr}", "displayorder", id, "/addfirst"]).ConfigureAwait(false);
            await RunAsync("bcdedit.exe", ["/set", "{fwbootmgr}", "bootsequence", id]).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Makes the disk start Windows and leaves what its first start needs.</summary>
    private static async Task FinishAsync(string? answerFile, string? wifiProfile, string? usbImageName)
    {
        await StepAsync("Making the disk start Windows", 90).ConfigureAwait(false);
        await RunAsync("bcdboot.exe", [@"W:\Windows", "/s", "S:", "/f", "UEFI"]).ConfigureAwait(false);
        await StartWindowsFirstAsync().ConfigureAwait(false);
        if (answerFile is { Length: > 0 })
        {
            Directory.CreateDirectory(@"W:\Windows\Panther");
            await File.WriteAllTextAsync(@"W:\Windows\Panther\unattend.xml", answerFile, new UTF8Encoding(false)).ConfigureAwait(false);
        }
        if (wifiProfile is { Length: > 0 })
        {
            // The agent adds this Wi-Fi network on its first start (so a laptop with no cable can enrol), then deletes it.
            var wifi = Path.Combine(@"W:\", InstallFiles.WifiProfile);
            Directory.CreateDirectory(Path.GetDirectoryName(wifi)!);
            await File.WriteAllTextAsync(wifi, wifiProfile, new UTF8Encoding(false)).ConfigureAwait(false);
        }
        if (usbImageName is not null)
        {
            var marker = Path.Combine(@"W:\", InstallFiles.UsbMarker);
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            await File.WriteAllTextAsync(marker, $"{usbImageName}, {DateTime.Now:yyyy-MM-dd HH:mm}").ConfigureAwait(false);
        }
        await StepAsync("Restarting into Windows", 100).ConfigureAwait(false);
    }

    // ---------- Talking to the server ----------

    private static async Task<string> ConnectAsync(BootConfig config)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            foreach (var url in config.ServerUrls)
            {
                var handler = new SocketsHttpHandler
                {
                    ConnectTimeout = TimeSpan.FromSeconds(5),
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        // Only the DeviceHaven server's own certificate: the answer file holds a password.
                        RemoteCertificateValidationCallback = (_, cert, _, _) => Fingerprint.Matches(cert, config.Fingerprint),
                    },
                };
                // No time limit on the client itself (downloads take a while, and it can't be changed after the
                // first request); the check below gives up after 30 seconds on its own.
                var http = new HttpClient(handler) { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };
                try
                {
                    using var check = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var r = await http.GetAsync("api/health", check.Token).ConfigureAwait(false);
                    if (r.IsSuccessStatusCode)
                    {
                        _http = http;
                        return url;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
                http.Dispose();
            }
            Console.Write($"\rWaiting for the network and the DeviceHaven server… ({attempt + 1})   ");
            await Task.Delay(3000).ConfigureAwait(false);
        }
        throw new HttpRequestException($"Couldn't reach the DeviceHaven server at {string.Join(" or ", config.ServerUrls)}.");
    }

    private static async Task DownloadAsync(string path, string file, long size)
    {
        using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using var target = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[1 << 20];
        long total = 0;
        var last = -1;
        int read;
        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            total += read;
            var pct = (int)(total * 100 / Math.Max(1, size));
            if (pct != last)
            {
                last = pct;
                Console.Write($"\r   {total / 1_048_576:N0} of {size / 1_048_576:N0} MB ({pct}%)   ");
                if (pct % 5 == 0) await ProgressAsync($"Downloading the image ({pct}%)", 5 + pct * 55 / 100).ConfigureAwait(false);
            }
        }
        Line("");
        if (total != size) throw new IOException("The download stopped before the end.");
    }

    private const string DriverWork = @"W:\DeviceHaven-drivers";

    /// <summary>Unpacks each driver pack and adds its drivers to the installed Windows. A pack that fails is noted, not fatal.</summary>
    private static async Task AddDriversAsync(IReadOnlyList<(string Name, string Zip)> packs)
    {
        foreach (var (name, zip) in packs)
        {
            await StepAsync($"Adding drivers: {name}", 88).ConfigureAwait(false);
            var folder = Path.Combine(DriverWork, Path.GetFileNameWithoutExtension(zip));
            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, folder, overwriteFiles: true);
                await RunAsync("dism.exe", ["/English", @"/Image:W:\", "/Add-Driver", $"/Driver:{folder}", "/Recurse"]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Line($"   {name}: {ex.Message} Windows will install without them.");
            }
        }
        try { if (Directory.Exists(DriverWork)) Directory.Delete(DriverWork, recursive: true); }
        catch (IOException) { }
    }

    private static async Task<string> Sha256Async(string file)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s).ConfigureAwait(false));
    }

    private static async Task StepAsync(string step, int percent)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Line($"> {step}");
        Console.ResetColor();
        await ProgressAsync(step, percent).ConfigureAwait(false);
    }

    private static async Task ProgressAsync(string step, int percent, bool failed = false)
    {
        if (_session is null) return;
        try
        {
            using var r = await _http.PostAsJsonAsync($"api/boot/{_session.SessionId}/progress", new BootProgress(step, percent, failed), ProtocolJson.Default.BootProgress).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }

    // ---------- This PC ----------

    private static BootHello Describe()
    {
        string? manufacturer = null, model = null, serial = null;
        var disks = new List<BootDisk>();
        try
        {
            var cs = Wmi.Query(@"root\cimv2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem", TimeSpan.FromSeconds(10)).FirstOrDefault();
            manufacturer = cs.Text("Manufacturer");
            model = cs.Text("Model");
            serial = Wmi.Query(@"root\cimv2", "SELECT SerialNumber FROM Win32_BIOS", TimeSpan.FromSeconds(10)).FirstOrDefault().Text("SerialNumber");
            foreach (var d in Wmi.Query(@"root\cimv2", "SELECT Index, Model, Size, InterfaceType FROM Win32_DiskDrive", TimeSpan.FromSeconds(10)))
                if (d.Text("InterfaceType") != "USB" && d.Number("Index") is { } index)
                    disks.Add(new BootDisk((int)index, d.Text("Model"), d.Number("Size") ?? 0));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException) { }
        var macs = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(n => n.GetPhysicalAddress().GetAddressBytes())
            .Where(b => b.Length == 6 && b.Any(x => x != 0))
            .Select(b => string.Join('-', b.Select(x => x.ToString("X2", System.Globalization.CultureInfo.InvariantCulture))))
            .Distinct().ToList();
        return new BootHello(manufacturer, model, serial, macs, disks.OrderBy(d => d.Number).ToList());
    }

    // ---------- Tools ----------

    private static async Task RunAsync(string file, string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) { UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new IOException($"{file} didn't start.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode is not (0 or 3010)) throw new IOException($"{file} failed (exit code {process.ExitCode}).");
    }

    private static async Task<string> OutputAsync(string file, string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new IOException($"{file} didn't start.");
        var text = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return text;
    }

    /// <summary>A key was pressed (and is used up). False when there's no console to read.</summary>
    private static bool KeyWaiting()
    {
        try
        {
            if (!Console.KeyAvailable) return false;
            Console.ReadKey(true);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static void Reboot()
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wpeutil.exe"), "reboot") { UseShellExecute = false })?.WaitForExit(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void Fail(string message)
    {
        ProgressAsync($"Failed: {message}", 0, failed: true).GetAwaiter().GetResult();
        Console.ForegroundColor = ConsoleColor.Red;
        Line("");
        Line($"The install stopped: {message}");
        Console.ResetColor();
        KeepWindowsLogs();
        Line("Press C for a command prompt, or any other key to restart.");
        if (Console.ReadKey(true).Key == ConsoleKey.C)
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false })?.WaitForExit();
        Reboot();
    }

    private static void Header()
    {
        Console.Clear();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Line("DeviceHaven: network install");
        Console.ResetColor();
        Line(new string('-', 60));
    }

    private static void Line(string text)
    {
        Console.WriteLine(text);
        if (_log is null) return;
        try { File.AppendAllText(_log, $"{DateTime.Now:HH:mm:ss}  {text}\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log = null; }
    }

    private static void StartUsbLog(string root, string? serial)
    {
        try
        {
            var folder = Path.Combine(root, "DeviceHaven", "logs");
            Directory.CreateDirectory(folder);
            var name = new string((serial ?? "").Where(char.IsAsciiLetterOrDigit).ToArray());
            _log = Path.Combine(folder, $"{(name.Length > 0 ? name : "PC")}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log = null; }
    }

    /// <summary>When a USB install stops, Windows' own logs of what failed go onto the USB drive with ours.</summary>
    private static void KeepWindowsLogs()
    {
        if (_log is null) return;
        var keep = Path.ChangeExtension(_log, null);
        foreach (var (from, suffix) in new[] { (@"X:\Windows\Logs\DISM\dism.log", "dism.log"), (@"W:\Windows\Panther\setupact.log", "setupact.log") })
        {
            try { if (File.Exists(from)) File.Copy(from, $"{keep}-{suffix}", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Line($"What happened is saved on the USB drive, in {Path.GetDirectoryName(_log)}.");
    }
}
