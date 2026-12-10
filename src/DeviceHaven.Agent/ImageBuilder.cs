using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Builds a Windows image for the server on this PC, using Windows' own tools (dism.exe and reg.exe):
/// downloads the install image, keeps just the chosen edition, removes the chosen apps and features,
/// adds drivers, writes the chosen settings into the image's registry, puts the DeviceHaven agent
/// inside, recompresses it, splits it for FAT32 USB drives and uploads it. Everything happens in the
/// agent's own locked folder, and is deleted afterwards.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ImageBuilder(AgentStore store, Func<ServerClient> client, ILogger log)
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly string Dism = Path.Combine(System32, "dism.exe");
    private static readonly string Reg = Path.Combine(System32, "reg.exe");

    private ImageBuildPayload _p = null!;
    private ServerClient _server = null!;
    private string _token = "";

    public async Task<CommandResult> RunAsync(AgentCommand command, ImageBuildPayload payload, CancellationToken ct)
    {
        _p = payload;
        _token = store.LoadToken() ?? "";
        if (!store.LoadConfig().ScriptsAllowed)
            return await FailAsync(command, "This PC was installed with ALLOWSCRIPTS=0, so it doesn't build images.", ct).ConfigureAwait(false);

        var work = Path.Combine(store.DataDirectory, "imaging", payload.ImageId.ToString("N"));
        var mount = Path.Combine(work, "mount");
        var mounted = false;
        store.Update(s => s.ImageBuilding = true);
        using var server = client();
        _server = server;
        try
        {
            CleanFolder(work);
            Directory.CreateDirectory(mount);
            var need = payload.SourceSize * 3 + (10L << 30)
                + (payload.Updates ?? []).Sum(u => u.SizeBytes * 3) + (payload.LatestUpdate is null ? 0 : 12L << 30);
            var free = new DriveInfo(Path.GetPathRoot(work)!).AvailableFreeSpace;
            if (free < need) throw new BuildException($"This PC needs {need >> 30} GB free on {Path.GetPathRoot(work)} to build the image, and has {free >> 30} GB.");

            // 1. The install image from the server, checked against the ISO's own copy.
            var source = Path.Combine(work, payload.SourceFile.EndsWith(".esd", StringComparison.OrdinalIgnoreCase) ? "source.esd" : "source.wim");
            await ProgressAsync("Downloading Windows from the server", 2, null, ct).ConfigureAwait(false);
            await DownloadAsync($"api/agent/imaging/{payload.ImageId}/source", source, payload.SourceSize, payload.SourceSha256, ct).ConfigureAwait(false);

            // 2. Just the chosen edition, as a WIM DISM can edit.
            var image = Path.Combine(work, "image.wim");
            await ProgressAsync("Taking out the chosen edition", 20, null, ct).ConfigureAwait(false);
            await DismAsync(ct, "/Export-Image", $"/SourceImageFile:{source}", $"/SourceIndex:{payload.EditionIndex}", $"/DestinationImageFile:{image}", "/Compress:max", "/CheckIntegrity").ConfigureAwait(false);
            File.Delete(source);

            await ProgressAsync("Opening the image", 30, null, ct).ConfigureAwait(false);
            string[] mountArgs = ["/Mount-Image", $"/ImageFile:{image}", "/Index:1", $"/MountDir:{mount}", .. payload.InspectOnly ? new[] { "/ReadOnly" } : []];
            await DismAsync(ct, mountArgs).ConfigureAwait(false);
            mounted = true;

            // The app and feature lists, when anything needs them (reading them takes a few minutes on a real image).
            var inspection = payload.InspectOnly || payload.RemoveApps.Count > 0 || payload.DisableFeatures.Count > 0 || payload.EnableFeatures is { Count: > 0 }
                ? await InspectAsync(mount, ct).ConfigureAwait(false)
                : new ImageInspection([], []);
            if (payload.InspectOnly)
            {
                await DismAsync(ct, "/Unmount-Image", $"/MountDir:{mount}", "/Discard").ConfigureAwait(false);
                mounted = false;
                await DoneAsync(new ImageBuildDone(true, $"Found {inspection.Apps.Count} apps and {inspection.Features.Count} features.", [], inspection), ct).ConfigureAwait(false);
                return new CommandResult(command.Id, true, $"Looked inside the image: {inspection.Apps.Count} apps, {inspection.Features.Count} features", DateTimeOffset.UtcNow);
            }

            // 3. Windows updates: packages from the server's library, and the newest update straight from Microsoft.
            var updatesAdded = await AddUpdatesAsync(work, mount, ct).ConfigureAwait(false);

            // 3b. Apps nobody asked for.
            await ProgressAsync("Removing apps", 35, null, ct).ConfigureAwait(false);
            var wanted = payload.RemoveApps.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = new List<string>();
            foreach (var app in inspection.Apps.Where(a => wanted.Contains(a.DisplayName) && !ImageRules.IsProtected(a.DisplayName)))
            {
                ct.ThrowIfCancellationRequested();
                await DismAsync(ct, $"/Image:{mount}", "/Remove-ProvisionedAppxPackage", $"/PackageName:{app.PackageName}").ConfigureAwait(false);
                removed.Add(app.DisplayName);
            }
            if (removed.Count > 0) await ProgressAsync("Removing apps", 44, $"Removed: {string.Join(", ", removed)}", ct).ConfigureAwait(false);

            // 4. Windows features to switch off.
            var present = inspection.Features.ToDictionary(f => f.Name, f => f.State, StringComparer.OrdinalIgnoreCase);
            foreach (var feature in payload.DisableFeatures.Where(ImageRules.IsFeatureName))
            {
                if (!present.TryGetValue(feature, out var state)) { await ProgressAsync("Switching off features", 46, $"Feature {feature} isn't in this edition; skipped.", ct).ConfigureAwait(false); continue; }
                if (state.StartsWith("Disabled", StringComparison.OrdinalIgnoreCase)) continue;
                await ProgressAsync("Switching off features", 47, null, ct).ConfigureAwait(false);
                await DismAsync(ct, $"/Image:{mount}", "/Disable-Feature", $"/FeatureName:{feature}").ConfigureAwait(false);
            }

            // 4b. Windows features to turn on. .NET Framework 3.5 comes from the ISO's sources\sxs folder.
            foreach (var feature in (payload.EnableFeatures ?? []).Where(ImageRules.IsFeatureName))
            {
                if (!present.TryGetValue(feature, out var state)) { await ProgressAsync("Turning on features", 48, $"Feature {feature} isn't in this edition; skipped.", ct).ConfigureAwait(false); continue; }
                if (state.StartsWith("Enabled", StringComparison.OrdinalIgnoreCase)) continue;
                await ProgressAsync($"Turning on {feature}", 48, null, ct).ConfigureAwait(false);
                if (feature.Equals("NetFx3", StringComparison.OrdinalIgnoreCase))
                {
                    if (payload.Sxs is not { } sxs) { await ProgressAsync("Turning on features", 48, "NetFx3 needs the ISO's sources\\sxs folder, which this ISO doesn't have; skipped.", ct).ConfigureAwait(false); continue; }
                    var zip = Path.Combine(work, "sxs.zip");
                    var folder = Path.Combine(work, "sxs");
                    await DownloadAsync($"api/agent/imaging/{payload.ImageId}/sxs", zip, sxs.SizeBytes, sxs.Sha256, ct).ConfigureAwait(false);
                    ZipFile.ExtractToDirectory(zip, folder, overwriteFiles: true);
                    File.Delete(zip);
                    await DismAsync(ct, $"/Image:{mount}", "/Enable-Feature", "/FeatureName:NetFx3", "/All", "/LimitAccess", $"/Source:{folder}").ConfigureAwait(false);
                    CleanFolder(folder);
                }
                else
                {
                    await DismAsync(ct, $"/Image:{mount}", "/Enable-Feature", $"/FeatureName:{feature}", "/All").ConfigureAwait(false);
                }
            }

            // 5. Drivers.
            foreach (var driver in payload.Drivers)
            {
                await ProgressAsync($"Adding drivers: {driver.Name}", 50, null, ct).ConfigureAwait(false);
                var zip = Path.Combine(work, "drivers", $"{driver.Id:N}.zip");
                var folder = Path.Combine(work, "drivers", driver.Id.ToString("N"));
                Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
                await DownloadAsync($"api/agent/imaging/{payload.ImageId}/drivers/{driver.Id}", zip, driver.SizeBytes, driver.Sha256, ct).ConfigureAwait(false);
                ZipFile.ExtractToDirectory(zip, folder);   // refuses entries that would land outside the folder
                File.Delete(zip);
                await DismAsync(ct, $"/Image:{mount}", "/Add-Driver", $"/Driver:{folder}", "/Recurse").ConfigureAwait(false);
            }

            // 6. Settings: registry values written straight into the image's registry files.
            await ProgressAsync("Writing settings", 60, null, ct).ConfigureAwait(false);
            await WriteRegistryAsync(mount, payload.Registry.Where(ImageRules.IsValid).ToList(), ct).ConfigureAwait(false);

            // 6b. Files, pins and default apps.
            await AddFilesAndLayoutAsync(work, mount, ct).ConfigureAwait(false);

            // 7. The DeviceHaven agent, installed by Windows Setup so new PCs enrol themselves.
            if (payload.Agent is { } agent)
            {
                await ProgressAsync("Adding the DeviceHaven agent", 64, null, ct).ConfigureAwait(false);
                var target = Path.Combine(mount, "Windows", "Setup", "DeviceHaven", "DeviceHaven-Agent.msi");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await DownloadAsync($"api/agent/imaging/{payload.ImageId}/agent", target, agent.SizeBytes, agent.Sha256, ct).ConfigureAwait(false);
            }

            // 8. Save, then recompress into a fresh file (removed apps leave space behind otherwise).
            await ProgressAsync("Saving the changes", 67, null, ct).ConfigureAwait(false);
            await DismAsync(ct, "/Unmount-Image", $"/MountDir:{mount}", "/Commit").ConfigureAwait(false);
            mounted = false;
            var output = Path.Combine(work, "out");
            Directory.CreateDirectory(output);
            var final = Path.Combine(output, "install.wim");
            await ProgressAsync("Compressing the image", 75, null, ct).ConfigureAwait(false);
            await DismAsync(ct, "/Export-Image", $"/SourceImageFile:{image}", "/SourceIndex:1", $"/DestinationImageFile:{final}", "/Compress:max", "/CheckIntegrity").ConfigureAwait(false);
            File.Delete(image);

            // 9. Pieces under 4 GB for FAT32 USB drives (network boot uses the whole file).
            var files = new List<string> { final };
            if (payload.Split && new FileInfo(final).Length > ImageRules.SplitBytes)
            {
                await ProgressAsync("Splitting for USB drives", 85, null, ct).ConfigureAwait(false);
                await DismAsync(ct, "/Split-Image", $"/ImageFile:{final}", $"/SWMFile:{Path.Combine(output, "install.swm")}",
                    $"/FileSize:{(ImageRules.SplitBytes >> 20).ToString(CultureInfo.InvariantCulture)}").ConfigureAwait(false);
                files.AddRange(Directory.GetFiles(output, "install*.swm").Order(StringComparer.OrdinalIgnoreCase));
            }

            // 9b. The network boot environment: Windows PE from the ISO, starting the DeviceHaven installer.
            if (payload.Boot is { } boot) files.AddRange(await BuildBootAsync(work, output, boot, ct).ConfigureAwait(false));

            // 10. Upload, then tell the server what it should have received.
            var total = files.Sum(f => new FileInfo(f).Length);
            long before = 0;
            var sent = new List<ImageOutputFile>();
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (!ImageRules.IsOutputName(name)) throw new BuildException($"Unexpected file {name}.");
                string sha;
                await using (var s = File.OpenRead(file)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false));
                var start = before;
                var lastReport = Environment.TickCount64;
                var received = await _server.UploadBuildFileAsync($"api/agent/imaging/{payload.ImageId}/output/{name}", file, _token, _p.Token, done =>
                {
                    if (Environment.TickCount64 - lastReport < 5000) return;
                    lastReport = Environment.TickCount64;
                    _ = ProgressAsync($"Uploading {name}", 87 + (int)(12 * (start + done) / Math.Max(1, total)), null, CancellationToken.None);
                }, ct).ConfigureAwait(false);
                if (received.Sha256 != sha) throw new BuildException($"{name} was damaged on the way to the server.");
                sent.Add(received);
                before += received.SizeBytes;
            }
            var size = new FileInfo(final).Length;
            var message = $"Built {size / (1024.0 * 1024 * 1024):N1} GB image; removed {removed.Count} app(s), {payload.Registry.Count} setting(s), {payload.Drivers.Count} driver pack(s)"
                + (updatesAdded.Count > 0 ? $"; added {string.Join(", ", updatesAdded)}." : ".");
            await DoneAsync(new ImageBuildDone(true, message, sent, inspection.Apps.Count > 0 ? inspection : null), ct).ConfigureAwait(false);
            return new CommandResult(command.Id, true, message, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is BuildException or IOException or UnauthorizedAccessException or HttpRequestException or ServerRejectedException or InvalidDataException
                                   || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Image build failed");
            if (mounted) await RunAsync(Dism, ["/Unmount-Image", $"/MountDir:{mount}", "/Discard"], CancellationToken.None).ConfigureAwait(false);
            mounted = false;
            return await FailAsync(command, ex is BuildException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}", ct).ConfigureAwait(false);
        }
        finally
        {
            if (mounted) await RunAsync(Dism, ["/Unmount-Image", $"/MountDir:{mount}", "/Discard"], CancellationToken.None).ConfigureAwait(false);
            CleanFolder(work);
            store.Update(s => s.ImageBuilding = false);
        }
    }

    /// <summary>Copies the image's files in (ZIPs unpacked), and writes Start and taskbar pins and default apps for new users.</summary>
    private async Task AddFilesAndLayoutAsync(string work, string mount, CancellationToken ct)
    {
        foreach (var item in _p.Files ?? [])
        {
            if (!ImageRules.IsImageFolder(item.Folder)) { await ProgressAsync("Copying files in", 61, $"Skipped {item.FileName}: {item.Folder} isn't allowed.", ct).ConfigureAwait(false); continue; }
            await ProgressAsync($"Copying {item.FileName} in", 61, null, ct).ConfigureAwait(false);
            var download = Path.Combine(work, $"file-{item.Id:N}");
            await DownloadAsync($"api/agent/imaging/{_p.ImageId}/files/{item.Id}", download, item.SizeBytes, item.Sha256, ct).ConfigureAwait(false);
            var target = Path.Combine(mount, item.Folder.Replace('/', '\\'));
            Directory.CreateDirectory(target);
            if (item.Unzip) ZipFile.ExtractToDirectory(download, target, overwriteFiles: true);   // refuses entries that would land outside the folder
            else File.Copy(download, Path.Combine(target, Path.GetFileName(item.FileName)), overwrite: true);
            File.Delete(download);
        }
        foreach (var text in _p.TextFiles ?? [])
        {
            var folder = Path.GetDirectoryName(text.Path.Replace('/', '\\')) ?? "";
            if (!ImageRules.IsImageFolder(folder) || Path.GetFileName(text.Path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            Directory.CreateDirectory(Path.Combine(mount, folder));
            await File.WriteAllTextAsync(Path.Combine(mount, folder, Path.GetFileName(text.Path)), text.Content, ct).ConfigureAwait(false);
        }
        if (_p.StartLayoutJson is { } start)
        {
            var shell = Path.Combine(mount, "Users", "Default", "AppData", "Local", "Microsoft", "Windows", "Shell");
            Directory.CreateDirectory(shell);
            await File.WriteAllTextAsync(Path.Combine(shell, "LayoutModification.json"), start, ct).ConfigureAwait(false);
        }
        if (_p.TaskbarLayoutXml is { } taskbar)
        {
            var oem = Path.Combine(mount, "Windows", "OEM");
            Directory.CreateDirectory(oem);
            await File.WriteAllTextAsync(Path.Combine(oem, "TaskbarLayoutModification.xml"), taskbar, ct).ConfigureAwait(false);
        }
        if (_p.DefaultAppsXml is { } apps)
        {
            await ProgressAsync("Setting default apps", 63, null, ct).ConfigureAwait(false);
            var file = Path.Combine(work, "defaultapps.xml");
            await File.WriteAllTextAsync(file, apps, ct).ConfigureAwait(false);
            await DismAsync(ct, $"/Image:{mount}", $"/Import-DefaultAppAssociations:{file}").ConfigureAwait(false);
        }
    }

    /// <summary>Adds the image's update packages, oldest KB first (a checkpoint update before the one that needs it). Returns what went in.</summary>
    private async Task<IReadOnlyList<string>> AddUpdatesAsync(string work, string mount, CancellationToken ct)
    {
        if (_p.Updates is not { Count: > 0 } && _p.LatestUpdate is null) return [];
        var folder = Path.Combine(work, "updates");
        Directory.CreateDirectory(folder);
        foreach (var u in _p.Updates ?? [])
        {
            await ProgressAsync($"Downloading update {u.Name}", 31, null, ct).ConfigureAwait(false);
            var name = string.Concat(Path.GetFileName(u.FileName).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            await DownloadAsync($"api/agent/imaging/{_p.ImageId}/updates/{u.Id}", Path.Combine(folder, $"{u.Id.ToString("N")[..8]}-{name}"), u.SizeBytes, u.Sha256, ct).ConfigureAwait(false);
        }
        var chosen = Directory.GetFiles(folder).ToHashSet(StringComparer.OrdinalIgnoreCase);   // updates you uploaded
        if (_p.LatestUpdate is { } latest)
        {
            await ProgressAsync($"Fetching {latest.Kb} from Microsoft", 31, null, ct).ConfigureAwait(false);
            if (await FetchLatestAsync(latest, folder, ct).ConfigureAwait(false) is { } problem)
                await ProgressAsync($"Fetching {latest.Kb} from Microsoft", 32, $"Built without the newest update: {problem}", ct).ConfigureAwait(false);
        }

        var added = new List<string>();
        foreach (var package in UpdateCatalog.InstallOrder(Directory.GetFiles(folder)))
        {
            var shown = KbOf(package) ?? Path.GetFileName(package);
            await ProgressAsync("Adding Windows updates", 33, $"Adding {shown} (this can take 20 minutes or more)", ct).ConfigureAwait(false);
            try
            {
                await DismAsync(ct, $"/Image:{mount}", "/Add-Package", $"/PackagePath:{package}").ConfigureAwait(false);
                if (!added.Contains(shown)) added.Add(shown);
            }
            catch (BuildException ex) when (ex.Message.Contains("-2146498530", StringComparison.Ordinal) || ex.Message.Contains("0x800f081e", StringComparison.OrdinalIgnoreCase))
            {
                await ProgressAsync("Adding Windows updates", 33, $"{shown} isn't needed by this edition; skipped.", ct).ConfigureAwait(false);
            }
            catch (BuildException ex) when (!chosen.Contains(package))
            {
                // The newest update is a bonus, not something you picked: build without it rather than fail.
                // (A newer update format can need a newer DISM than this PC has; PCs get it from Windows Update.)
                await ProgressAsync("Adding Windows updates", 33,
                    $"Built without the newest update ({shown}): this PC's DISM couldn't add it. PCs get it from Windows Update after setup. {ex.Message}", ct).ConfigureAwait(false);
            }
        }
        CleanFolder(folder);
        if (added.Count > 0)
        {
            // Throw away the replaced files the update left behind, or the image grows by gigabytes.
            await ProgressAsync("Tidying after updates", 34, null, ct).ConfigureAwait(false);
            try { await DismAsync(ct, $"/Image:{mount}", "/Cleanup-Image", "/StartComponentCleanup", "/ResetBase").ConfigureAwait(false); }
            catch (BuildException ex) { await ProgressAsync("Tidying after updates", 34, $"Skipped the tidy-up: {ex.Message}", ct).ConfigureAwait(false); }
        }
        return added;
    }

    private static string? KbOf(string file) =>
        System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"kb\d{6,8}", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m
            ? m.Value.ToUpperInvariant() : null;

    /// <summary>Downloads the update's files from Microsoft into the folder. Returns why it couldn't, or null.</summary>
    private async Task<string?> FetchLatestAsync(ImageLatestUpdate latest, string folder, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"DeviceHaven-Agent/{AgentInfo.Version}");
        using (var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            lookup.CancelAfter(TimeSpan.FromMinutes(2));
            UpdateCatalog.Found? found;
            try
            {
                (found, var problem) = await UpdateCatalog.FindAsync(http, latest, lookup.Token).ConfigureAwait(false);
                if (found is null) return problem;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return "Microsoft's Update Catalog didn't answer within 2 minutes.";
            }
            await ProgressAsync($"Fetching {latest.Kb} from Microsoft", 31, $"Found {found.Title}: {found.Files.Count} file(s)", ct).ConfigureAwait(false);
            foreach (var url in found.Files)
            {
                var name = Path.GetFileName(url.AbsolutePath);
                var target = Path.Combine(folder, name);
                try
                {
                    using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > 8L << 30) return $"{name} is bigger than expected.";
                    await using (var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var file = File.Create(target))
                        await body.CopyToAsync(file, 1 << 20, ct).ConfigureAwait(false);
                    bool ok;
                    await using (var check = File.OpenRead(target)) ok = UpdateCatalog.MatchesName(name, check);
                    if (!ok)
                    {
                        File.Delete(target);
                        return $"{name} didn't match its fingerprint, so it wasn't used.";
                    }
                }
                catch (HttpRequestException ex)
                {
                    if (File.Exists(target)) File.Delete(target);
                    return $"Couldn't download {name} ({ex.Message}).";
                }
            }
        }
        return null;
    }

    /// <summary>Returns the files to upload: boot.wim (bootable) and bcd.</summary>
    private async Task<IReadOnlyList<string>> BuildBootAsync(string work, string output, ImageBootPayload boot, CancellationToken ct)
    {
        await ProgressAsync("Preparing network boot", 86, null, ct).ConfigureAwait(false);
        var source = Path.Combine(work, "boot-source.wim");
        await DownloadAsync($"api/agent/imaging/{_p.ImageId}/boot/boot.wim", source, boot.BootWimSize, boot.BootWimSha256, ct).ConfigureAwait(false);
        var pe = Path.Combine(work, "pe");
        Directory.CreateDirectory(pe);
        await DismAsync(ct, "/Mount-Image", $"/ImageFile:{source}", $"/Index:{boot.BootIndex}", $"/MountDir:{pe}").ConfigureAwait(false);
        var committed = false;
        try
        {
            var folder = Path.Combine(pe, "Windows", "System32", "DeviceHaven");
            Directory.CreateDirectory(folder);
            await DownloadAsync($"api/agent/imaging/{_p.ImageId}/boot/helper", Path.Combine(folder, "DeviceHaven.Boot.exe"), boot.HelperSize, boot.HelperSha256, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, "boot.json"), boot.BootConfigJson, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(pe, "Windows", "System32", "winpeshl.ini"),
                "[LaunchApps]\r\n%SYSTEMROOT%\\System32\\wpeinit.exe\r\n%SYSTEMROOT%\\System32\\DeviceHaven\\DeviceHaven.Boot.exe\r\n", ct).ConfigureAwait(false);
            // Windows Setup's boot image starts setup.exe from this registry value; start the DeviceHaven installer instead.
            await WriteRegistryAsync(pe, [new RegistryValue("SYSTEM", "Setup", "CmdLine", "SZ", @"X:\Windows\System32\DeviceHaven\DeviceHaven.Boot.exe")], ct).ConfigureAwait(false);
            await DismAsync(ct, "/Unmount-Image", $"/MountDir:{pe}", "/Commit").ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed) await RunAsync(Dism, ["/Unmount-Image", $"/MountDir:{pe}", "/Discard"], CancellationToken.None).ConfigureAwait(false);
        }
        var bootWim = Path.Combine(output, "boot.wim");
        try
        {
            await DismAsync(ct, "/Export-Image", $"/SourceImageFile:{source}", $"/SourceIndex:{boot.BootIndex}", $"/DestinationImageFile:{bootWim}", "/Bootable").ConfigureAwait(false);
        }
        catch (BuildException ex)
        {
            // Only Windows PE images can be marked bootable; anything else is exported as it is.
            await ProgressAsync("Preparing network boot", 87, $"Not marked bootable: {ex.Message}", ct).ConfigureAwait(false);
            if (File.Exists(bootWim)) File.Delete(bootWim);
            await DismAsync(ct, "/Export-Image", $"/SourceImageFile:{source}", $"/SourceIndex:{boot.BootIndex}", $"/DestinationImageFile:{bootWim}").ConfigureAwait(false);
        }
        File.Delete(source);

        // The boot configuration for starting from the network, made the way Microsoft documents for PXE: one
        // Windows PE entry on a ramdisk fetched over TFTP. The ISO's own BCD is made for a USB drive or DVD, and
        // its boot manager can't find Windows PE over the network with it (error 0xc0000225).
        var bcd = Path.Combine(output, "bcd");
        if (await MakeNetworkBcdAsync(bcd, ct).ConfigureAwait(false) is { } problem)
        {
            await ProgressAsync("Preparing network boot", 87, $"Using the ISO's boot configuration: {problem}", ct).ConfigureAwait(false);
            if (File.Exists(bcd)) File.Delete(bcd);
            await DownloadAsync($"api/agent/imaging/{_p.ImageId}/boot/bcd", bcd, boot.BcdSize, boot.BcdSha256, ct).ConfigureAwait(false);
        }
        return [bootWim, bcd];
    }

    /// <summary>Writes a network boot BCD. Null when done; otherwise what went wrong.</summary>
    private async Task<string?> MakeNetworkBcdAsync(string bcd, CancellationToken ct)
    {
        var bcdedit = Path.Combine(System32, "bcdedit.exe");
        async Task<string?> Run(params string[] args)
        {
            var (code, text) = await RunAsync(bcdedit, ["/store", bcd, .. args], ct).ConfigureAwait(false);
            return code == 0 ? text : throw new BuildException($"bcdedit {string.Join(' ', args)}: {text.Trim()}");
        }
        try
        {
            var (made, why) = await RunAsync(bcdedit, ["/createstore", bcd], ct).ConfigureAwait(false);
            if (made != 0) return why.Trim();
            await Run("/create", "{ramdiskoptions}", "/d", "DeviceHaven ramdisk").ConfigureAwait(false);
            await Run("/set", "{ramdiskoptions}", "ramdisksdidevice", "boot").ConfigureAwait(false);
            await Run("/set", "{ramdiskoptions}", "ramdisksdipath", @"\boot\boot.sdi").ConfigureAwait(false);
            // Bigger TFTP blocks and windows, so Windows PE loads in seconds, not minutes.
            await Run("/set", "{ramdiskoptions}", "ramdisktftpblocksize", "16384").ConfigureAwait(false);
            await Run("/set", "{ramdiskoptions}", "ramdisktftpwindowsize", "8").ConfigureAwait(false);
            var created = await Run("/create", "/d", "DeviceHaven network install", "/application", "osloader").ConfigureAwait(false) ?? "";
            var id = System.Text.RegularExpressions.Regex.Match(created, @"\{[0-9a-fA-F-]{36}\}").Value;
            if (id.Length == 0) return $"bcdedit didn't say which entry it made: {created.Trim()}";
            const string ramdisk = @"ramdisk=[boot]\sources\boot.wim,{ramdiskoptions}";
            await Run("/set", id, "device", ramdisk).ConfigureAwait(false);
            await Run("/set", id, "osdevice", ramdisk).ConfigureAwait(false);
            await Run("/set", id, "path", @"\windows\system32\boot\winload.efi").ConfigureAwait(false);
            await Run("/set", id, "systemroot", @"\windows").ConfigureAwait(false);
            await Run("/set", id, "detecthal", "Yes").ConfigureAwait(false);
            await Run("/set", id, "winpe", "Yes").ConfigureAwait(false);
            await Run("/create", "{bootmgr}", "/d", "DeviceHaven").ConfigureAwait(false);
            await Run("/set", "{bootmgr}", "timeout", "0").ConfigureAwait(false);
            await Run("/set", "{bootmgr}", "default", id).ConfigureAwait(false);
            await Run("/set", "{bootmgr}", "displayorder", id).ConfigureAwait(false);
            return null;
        }
        catch (BuildException ex) { return ex.Message; }
    }

    private async Task<CommandResult> FailAsync(AgentCommand command, string message, CancellationToken ct)
    {
        try { await DoneAsync(new ImageBuildDone(false, message, []), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or ServerRejectedException or TaskCanceledException) { }
        return new CommandResult(command.Id, false, message, DateTimeOffset.UtcNow);
    }

    // ---------- Looking inside ----------

    private async Task<ImageInspection> InspectAsync(string mount, CancellationToken ct)
    {
        var apps = new List<ProvisionedApp>();
        var appsText = await DismAsync(ct, $"/Image:{mount}", "/Get-ProvisionedAppxPackages").ConfigureAwait(false);
        foreach (var block in Blocks(appsText))
            if (block.TryGetValue("DisplayName", out var name) && block.TryGetValue("PackageName", out var package))
                apps.Add(new ProvisionedApp(name, package, block.GetValueOrDefault("Version")));

        var features = new List<WindowsFeatureState>();
        var featureText = await DismAsync(ct, $"/Image:{mount}", "/Get-Features", "/Format:Table").ConfigureAwait(false);
        foreach (var line in featureText.Split('\n'))
        {
            var parts = line.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && ImageRules.IsFeatureName(parts[0]) && parts[0] != "Feature Name") features.Add(new WindowsFeatureState(parts[0], parts[1]));
        }
        return new ImageInspection(apps.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(), features.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>DISM's "Name : value" blocks, separated by blank lines.</summary>
    public static IEnumerable<Dictionary<string, string>> Blocks(string text)
    {
        var block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(" : ", StringComparison.Ordinal);
            if (colon > 0)
            {
                block[line[..colon].Trim()] = line[(colon + 3)..].Trim();
                continue;
            }
            if (line.Length == 0 && block.Count > 0)
            {
                yield return block;
                block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
        if (block.Count > 0) yield return block;
    }

    // ---------- Registry ----------

    private async Task WriteRegistryAsync(string mount, IReadOnlyList<RegistryValue> values, CancellationToken ct)
    {
        var hives = new Dictionary<string, string>
        {
            ["SOFTWARE"] = Path.Combine(mount, "Windows", "System32", "config", "SOFTWARE"),
            ["SYSTEM"] = Path.Combine(mount, "Windows", "System32", "config", "SYSTEM"),
            ["DEFAULTUSER"] = Path.Combine(mount, "Users", "Default", "NTUSER.DAT"),
        };
        var skipped = new List<string>();
        foreach (var group in values.GroupBy(v => v.Hive))
        {
            var file = hives[group.Key];
            if (!File.Exists(file)) throw new BuildException($"The image has no {group.Key} registry file ({file}). Is this a Windows image?");
            var key = $@"HKLM\DH_{group.Key}";
            await RunCheckedAsync(Reg, ["load", key, file], "reg load", ct).ConfigureAwait(false);
            try
            {
                foreach (var v in group)
                {
                    var args = new List<string> { "add", $@"{key}\{v.Path}" };
                    args.AddRange(v.Name.Length == 0 ? ["/ve"] : ["/v", v.Name]);
                    args.AddRange(["/t", v.Type == "DWORD" ? "REG_DWORD" : "REG_SZ", "/d", v.Value, "/f"]);
                    try
                    {
                        await RunCheckedAsync(Reg, args, $"setting {v.Path}\\{v.Name}", ct).ConfigureAwait(false);
                    }
                    catch (BuildException ex)
                    {
                        // Some Windows builds ship keys even SYSTEM can't write to; the Restore privilege can.
                        // If that fails too, one setting isn't worth losing the whole build: skip it and say so.
                        try { OfflineRegistry.Write($@"DH_{group.Key}\{v.Path}", v.Name, v.Type == "DWORD", v.Value); }
                        catch (Exception inner) when (inner is IOException or FormatException or OverflowException or ArgumentException)
                        {
                            skipped.Add($"{v.Path}\\{v.Name}");
                            await ProgressAsync("Writing settings", 60, $"Skipped {v.Path}\\{v.Name}: Windows refused it ({ex.Message}; {inner.Message}).", ct).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                // Windows can hold the hive a moment longer; it must be unloaded before the image is saved.
                for (var i = 0; i < 10; i++)
                {
                    if ((await RunAsync(Reg, ["unload", key], CancellationToken.None).ConfigureAwait(false)).Code == 0) break;
                    GC.Collect();
                    await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        if (values.Count > 0)
        {
            var note = skipped.Count == 0
                ? $"Wrote {values.Count} registry value(s)."
                : $"Wrote {values.Count - skipped.Count} of {values.Count} registry value(s). Windows refused, so the image is built without: {string.Join(", ", skipped)}.";
            await ProgressAsync("Writing settings", 63, note, ct).ConfigureAwait(false);
        }
    }

    // ---------- Running tools ----------

    private async Task<string> DismAsync(CancellationToken ct, params string[] args) =>
        await RunCheckedAsync(Dism, ["/English", .. args], $"DISM {args.FirstOrDefault(a => a.StartsWith("/", StringComparison.Ordinal) && !a.StartsWith("/Image:", StringComparison.Ordinal))}", ct).ConfigureAwait(false);

    private async Task<string> RunCheckedAsync(string file, IReadOnlyList<string> args, string what, CancellationToken ct)
    {
        var (code, output) = await RunAsync(file, args, ct).ConfigureAwait(false);
        if (code is 0 or 3010) return output;
        var tail = string.Join('\n', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
        throw new BuildException($"{what} failed (exit code {code}): {tail}".Trim());
    }

    private static async Task<(int Code, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new BuildException($"{Path.GetFileName(file)} didn't start.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
        return (process.ExitCode, (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)));
    }

    // ---------- Talking to the server ----------

    private async Task DownloadAsync(string path, string file, long size, string sha256, CancellationToken ct)
    {
        var got = await _server.DownloadAsync(path, _token, file, size, ct, _p.Token).ConfigureAwait(false);
        string hash;
        await using (var s = File.OpenRead(file)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false));
        if (got != size || !string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
            throw new BuildException($"{Path.GetFileName(file)} from the server didn't match its fingerprint, so it wasn't used.");
    }

    private async Task ProgressAsync(string step, int percent, string? logLine, CancellationToken ct)
    {
        log.LogInformation("Image build: {Step} ({Percent}%) {Log}", step, percent, logLine);
        try
        {
            await _server.PostBuildAsync($"api/agent/imaging/{_p.ImageId}/progress", new ImageProgress(step, percent, logLine ?? step),
                ProtocolJson.Default.ImageProgress, _token, _p.Token, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or ServerRejectedException or TaskCanceledException && !ct.IsCancellationRequested) { }
    }

    private Task DoneAsync(ImageBuildDone done, CancellationToken ct) =>
        _server.PostBuildAsync($"api/agent/imaging/{_p.ImageId}/done", done, ProtocolJson.Default.ImageBuildDone, _token, _p.Token, ct);

    private static void CleanFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class BuildException(string message) : Exception(message);
}
