using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Endpoints;

public sealed record ImageRequest(string? Name, Guid SourceId, int EditionIndex, ImageSettings? Settings, string? AdminPassword,
    string? WifiPassword = null, Dictionary<string, string>? AccountPasswords = null, string? DomainPassword = null);

public sealed record DriverPackRequest(string? Name, IReadOnlyList<string>? Models);
public sealed record DriverFetchRequest(Guid DeviceId, IReadOnlyList<string>? Models);

/// <summary>One PC model in use, its driver pack (if any) and what the maker's catalog offers.</summary>
public sealed record DriverModelRow(string Key, string? Manufacturer, string? Vendor, string Model, int Pcs, IReadOnlyList<Guid> PackIds,
    VendorPack? Available, string Status);

public sealed record CaptureRequest(Guid SourceId, string? Confirm);

/// <summary>
/// Reinstall a PC: the image, its name and group afterwards (blank keeps them), when ("now": it restarts into the
/// install after a warning; "next": nothing happens until it next starts from the network), and a message for the
/// person at it, shown in the restart warning.
/// </summary>
public sealed record ReimageRequest(Guid ImageId, string? Confirm, int WarningMinutes = 5, string? Name = null, long? GroupId = null,
    string? When = null, string? Message = null);
public sealed record PrestageRequest(string? Serial, string? Mac, string? Name, long? GroupId, Guid? ImageId, string? Note, Guid? Replaces = null);

/// <summary>
/// A list of PCs from an order, as CSV or pasted from a spreadsheet: serial number or network address, name, group,
/// image, note, replaces. Preview checks every row and adds nothing; SkipBad adds the good rows when some have problems.
/// Group, image and note fill in rows that leave them empty.
/// </summary>
public sealed record PrestageImportRequest(string? Text, bool Preview = true, bool SkipBad = false, long? GroupId = null, Guid? ImageId = null, string? Note = null);
public sealed record ImageBuildRequest(Guid DeviceId, bool Inspect = false);

/// <summary>Your own answer file to check, with the image it's for (if chosen yet) and the image's DeviceHaven settings.</summary>
public sealed record AnswerFileCheckRequest(string? Xml, Guid? SourceId = null, int EditionIndex = 0, ImageSetup? Setup = null);

/// <summary>Imaging: Windows ISOs, driver packs, images, builds on a PC, and USB media.</summary>
public sealed record NetworkBootRequest(bool Enabled, Guid? BootSourceId = null, Guid? BootImageId = null);
public sealed record NetworkApproveRequest(Guid ImageId, int DiskNumber, string? Name = null, long? GroupId = null);

public static partial class ImagingEndpoints
{
    public const string BootRateLimit = "boot";
    private const string PasswordPurpose = "DeviceHaven.ImageAdminPassword";
    private const long MaxDriverBytes = 4L * 1024 * 1024 * 1024;
    private const long MaxUpdateBytes = 6L * 1024 * 1024 * 1024;
    private const long MaxFileBytes = 4L * 1024 * 1024 * 1024;
    private static readonly string[] PictureTypes = [".jpg", ".jpeg", ".png", ".bmp"];

    private static bool UsesFile(ImageSettings s, Guid fileId) =>
        s.Look?.WallpaperFileId == fileId || s.Files?.Any(f => f.FileId == fileId) == true;
    private const string SecretsPurpose = "DeviceHaven.ImageSecrets";

    // ---------- Console (admin) ----------

    public static void MapImagingAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/imaging", (Store store, ImagingFiles files, AgentPackage agent, LiveHub live) => new
        {
            sources = store.ListSources(),
            drivers = store.ListDriverPacks(),
            updates = store.ListUpdatePackages(),
            files = store.ListImagingFiles(),
            pins = ImageLayout.Apps.Select(a => new { a.Id, a.Title, desktop = a.AppId is null }),
            keyboards = ImageLayout.Keyboards,
            featuresOn = ImageCatalog.FeaturesOn,
            featuresOff = ImageCatalog.FeaturesOff,
            prestaged = store.ListPrestagedWithStatus(),
            usbDownloads = store.LastUsbDownloads().ToDictionary(d => d.Key, d => new { at = d.Value.At, actor = d.Value.Actor }),
            captures = store.ListCaptures(),
            // What an image's after-install steps can use.
            stepChoices = new
            {
                packages = store.ListPackages().Select(p => new { id = p.Id.ToString(), p.Name }),
                // Your catalog's apps, then the suggested ones not in it; any other winget ID can be typed.
                apps = store.ListCatalog().Where(a => a.Platform == AgentPlatforms.Windows).Select(a => new { a.Id, a.Name })
                    .Concat(CatalogSuggestions.Apps.Where(x => store.GetCatalogApp(x.Id) is null).Select(x => new { x.Id, x.Name }))
                    .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
                capabilities = ImageCatalog.Capabilities,
                scripts = store.ListScripts().Select(sc => new { id = sc.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), sc.Name }),
                library = ScriptLibrary.Items.Select(l => new { l.Id, name = l.Title }),
            },
            // The newest Windows update for each build your ISOs have, from Microsoft's monthly security data.
            latestUpdates = store.ListSources().SelectMany(x => x.Editions).Select(e => e.Build).OfType<string>().Distinct()
                .Select(b => (Build: b, Kb: int.TryParse(b.Split('.')[0], out var n) ? store.LatestWindowsUpdate(n) : null))
                .Where(x => x.Kb is not null).ToDictionary(x => x.Build, x => x.Kb),
            images = store.ListImages(),
            usage = store.ListImageUsage(),
            tweaks = ImageCatalog.Tweaks,
            apps = ImageCatalog.Apps,
            protectedApps = ImageCatalog.Protected,
            timeZones = SetupOptions.TimeZones,
            locales = SetupOptions.Locales,
            homeLocations = SetupOptions.HomeLocations,
            privacyChoices = SetupOptions.PrivacyChoices,
            builders = store.ListDevices().Where(d => !d.Revoked && d.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                .Select(d => new { d.Id, d.Hostname, d.ScriptsAllowed, Live = live.IsConnected(d.Id), d.LastSeen }),
            freeBytes = files.FreeBytes(),
            agentVersion = agent.Current?.Version,
        });

        // A Windows ISO: the body is the file.
        admin.MapPost("/imaging/sources", async (HttpContext http, Store store, ImagingFiles files, Uploads uploads) =>
        {
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            var fileName = Path.GetFileName(upload?.FileName ?? http.Request.Query["fileName"].ToString());
            if (!fileName.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                if (upload is not null) Uploads.Discard(upload);
                return AgentEndpoints.Error(400, "file_type", "Upload a Windows .iso file.");
            }
            if (upload is null && http.Request.ContentLength is { } length && length + (1L << 30) > files.FreeBytes())
                return AgentEndpoints.Error(507, "disk_full", "The server doesn't have enough free space for that ISO.");
            AllowBigBody(http, ImageRules.MaxSourceBytes);
            var id = Guid.NewGuid();
            var path = files.SourcePath(id);
            var (sha, size, problem) = upload is not null
                ? ImagingFiles.Adopt(upload, path, ImageRules.MaxSourceBytes)
                : await ImagingFiles.ReceiveAsync(http.Request.Body, path, ImageRules.MaxSourceBytes, http.RequestAborted);
            if (problem is not null) return AgentEndpoints.Error(400, "bad_file", problem);

            try
            {
                using var media = new WindowsMedia(path);
                if (media.InstallImagePath is null) throw new InvalidDataException("no install image");
                var editions = media.Editions();
                if (editions.Count == 0) throw new InvalidDataException("no editions");
                string installSha;
                await using (var wim = media.Open(media.InstallImagePath)) installSha = await ImagingFiles.HashAsync(wim, http.RequestAborted);
                SourceBoot? boot = null;
                if (media.CanNetworkBoot)
                {
                    int bootIndex;
                    string bootSha, bcdSha;
                    await using (var bootWim = media.Open(WindowsMedia.BootWim)) { bootIndex = WimInfo.BootIndex(bootWim); bootWim.Position = 0; bootSha = await ImagingFiles.HashAsync(bootWim, http.RequestAborted); }
                    await using (var bcd = media.Open(WindowsMedia.EfiBcd)) bcdSha = await ImagingFiles.HashAsync(bcd, http.RequestAborted);
                    boot = new SourceBoot(media.Length(WindowsMedia.BootWim), bootSha, bootIndex, media.Length(WindowsMedia.EfiBcd), bcdSha);
                }
                // Microsoft's file names say it all (Win11_26H2_English_x64.iso), so they're the default name.
                var name = Clip(http.Request.Query["name"].ToString().Trim(), 100) is { Length: > 0 } n ? n : Clip(Path.GetFileNameWithoutExtension(fileName), 100)!;
                var source = new WindowsSource(id, name, fileName, size, sha!, media.InstallImagePath, media.Length(media.InstallImagePath), installSha, editions, DateTimeOffset.UtcNow, AdminEndpoints.Actor, boot);
                store.AddSource(source);
                http.RequestServices.GetService<WindowsPe>()?.Kick();   // its Windows PE for network installs is made now
                store.Audit(AdminEndpoints.Actor, "imaging.source_added", name, $"{fileName}, {editions.Count} edition(s), SHA-256 {sha}");
                return Results.Ok(store.GetSource(id));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                ImagingFiles.Delete(path);
                return AgentEndpoints.Error(400, "not_windows", "That ISO isn't Windows installation media (there's no sources\\install.wim or install.esd in it).");
            }
        });

        admin.MapDelete("/imaging/sources/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (store.GetSource(id) is not { } source) return Results.NotFound();
            if (store.ListImages().Where(i => i.SourceId == id).Select(i => i.Name).ToList() is { Count: > 0 } users)
                return AgentEndpoints.Error(409, "in_use", $"Images still use it: {string.Join(", ", users)}.");
            if (store.ListSources().Where(x => x.CapturedFrom == id).Select(x => x.Name).ToList() is { Count: > 0 } captured)
                return AgentEndpoints.Error(409, "in_use", $"Captured Windows uses its boot files: {string.Join(", ", captured)}.");
            store.DeleteSource(id);
            ImagingFiles.Delete(files.SourcePath(id));
            ImagingFiles.Delete(files.CapturedPath(id));
            store.Audit(AdminEndpoints.Actor, "imaging.source_deleted", source.Name);
            return Results.NoContent();
        });

        // A driver pack: a ZIP of folders with .inf files (as PC makers publish them).
        admin.MapPost("/imaging/drivers", async (HttpContext http, Store store, ImagingFiles files, Uploads uploads) =>
        {
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            var fileName = Path.GetFileName(upload?.FileName ?? http.Request.Query["fileName"].ToString());
            if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (upload is not null) Uploads.Discard(upload);
                return AgentEndpoints.Error(400, "file_type", "Upload the drivers as a .zip of their folders.");
            }
            AllowBigBody(http, MaxDriverBytes);
            var id = Guid.NewGuid();
            var path = files.DriverPath(id);
            var (sha, size, problem) = upload is not null
                ? ImagingFiles.Adopt(upload, path, MaxDriverBytes)
                : await ImagingFiles.ReceiveAsync(http.Request.Body, path, MaxDriverBytes, http.RequestAborted);
            if (problem is not null) return AgentEndpoints.Error(400, "bad_file", problem);
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                if (!zip.Entries.Any(e => e.Name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("no inf");
            }
            catch (InvalidDataException)
            {
                ImagingFiles.Delete(path);
                return AgentEndpoints.Error(400, "no_drivers", "That ZIP has no drivers in it (no .inf files).");
            }
            var name = Clip(http.Request.Query["name"].ToString().Trim(), 100) is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(fileName);
            var models = http.Request.Query["models"].ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(m => m.Length is >= 2 and <= 100).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
            store.AddDriverPack(new DriverPack(id, name, fileName, size, sha!, store.Time.GetUtcNow(), AdminEndpoints.Actor, models));
            store.Audit(AdminEndpoints.Actor, "imaging.drivers_added", name, $"{fileName}, SHA-256 {sha}");
            return Results.Ok(store.ListDriverPacks().First(d => d.Id == id));
        });

        // A file for images: a wallpaper, a logo, a settings file, or a ZIP of folders to copy in.
        admin.MapPost("/imaging/files", async (HttpContext http, Store store, ImagingFiles files, Uploads uploads) =>
        {
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            var raw = Path.GetFileName(upload?.FileName ?? http.Request.Query["fileName"].ToString());
            var fileName = Regex.Replace(raw, @"[^A-Za-z0-9 ._()-]", "_").Trim();
            if (fileName.Length is 0 or > 120 || fileName.StartsWith('.'))
            {
                if (upload is not null) Uploads.Discard(upload);
                return AgentEndpoints.Error(400, "file_name", "Give the file a plain name (letters, digits, spaces, dots, dashes).");
            }
            AllowBigBody(http, MaxFileBytes);
            var id = Guid.NewGuid();
            var path = files.FilePath(id);
            var (sha, size, problem) = upload is not null
                ? ImagingFiles.Adopt(upload, path, MaxFileBytes)
                : await ImagingFiles.ReceiveAsync(http.Request.Body, path, MaxFileBytes, http.RequestAborted);
            if (problem is not null) return AgentEndpoints.Error(400, "bad_file", problem);
            var name = Clip(http.Request.Query["name"].ToString().Trim(), 100) is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(fileName);
            store.AddImagingFile(new ImagingFile(id, name, fileName, size, sha!, DateTimeOffset.UtcNow, AdminEndpoints.Actor));
            store.Audit(AdminEndpoints.Actor, "imaging.file_added", name, $"{fileName}, SHA-256 {sha}");
            return Results.Ok(store.ListImagingFiles().First(f => f.Id == id));
        });

        admin.MapDelete("/imaging/files/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (store.ListImagingFiles().FirstOrDefault(f => f.Id == id) is not { } file) return Results.NotFound();
            if (store.ListImages().Where(i => UsesFile(i.Settings, id)).Select(i => i.Name).ToList() is { Count: > 0 } users)
                return AgentEndpoints.Error(409, "in_use", $"Images still use it: {string.Join(", ", users)}.");
            store.DeleteImagingFile(id);
            ImagingFiles.Delete(files.FilePath(id));
            store.Audit(AdminEndpoints.Actor, "imaging.file_deleted", file.Name);
            return Results.NoContent();
        });

        // A Windows update package (.msu or .cab, from Microsoft's Update Catalog) to add to images.
        admin.MapPost("/imaging/updates", async (HttpContext http, Store store, ImagingFiles files, Uploads uploads) =>
        {
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            var fileName = Path.GetFileName(upload?.FileName ?? http.Request.Query["fileName"].ToString());
            if (!fileName.EndsWith(".msu", StringComparison.OrdinalIgnoreCase) && !fileName.EndsWith(".cab", StringComparison.OrdinalIgnoreCase))
            {
                if (upload is not null) Uploads.Discard(upload);
                return AgentEndpoints.Error(400, "file_type", "Upload a Windows update: an .msu or .cab file from the Microsoft Update Catalog.");
            }
            AllowBigBody(http, MaxUpdateBytes);
            var id = Guid.NewGuid();
            var path = files.UpdatePath(id, fileName);
            var (sha, size, problem) = upload is not null
                ? ImagingFiles.Adopt(upload, path, MaxUpdateBytes)
                : await ImagingFiles.ReceiveAsync(http.Request.Body, path, MaxUpdateBytes, http.RequestAborted);
            if (problem is not null) return AgentEndpoints.Error(400, "bad_file", problem);
            // Microsoft's names carry the KB number: windows11.0-kb5048667-x64_….msu
            var kb = Regex.Match(fileName, @"kb\d{6,8}", RegexOptions.IgnoreCase).Value.ToUpperInvariant();
            var name = Clip(http.Request.Query["name"].ToString().Trim(), 100) is { Length: > 0 } n ? n : kb.Length > 0 ? kb : Path.GetFileNameWithoutExtension(fileName);
            store.AddUpdatePackage(new UpdatePackage(id, name, fileName, size, sha!, DateTimeOffset.UtcNow, AdminEndpoints.Actor));
            store.Audit(AdminEndpoints.Actor, "imaging.update_added", name, $"{fileName}, SHA-256 {sha}");
            return Results.Ok(store.ListUpdatePackages().First(u => u.Id == id));
        });

        admin.MapDelete("/imaging/updates/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (store.ListUpdatePackages().FirstOrDefault(u => u.Id == id) is not { } update) return Results.NotFound();
            if (store.ListImages().Where(i => i.Settings.UpdateIds?.Contains(id) == true).Select(i => i.Name).ToList() is { Count: > 0 } users)
                return AgentEndpoints.Error(409, "in_use", $"Images still use it: {string.Join(", ", users)}.");
            store.DeleteUpdatePackage(id);
            ImagingFiles.Delete(files.UpdatePath(id, update.FileName));
            store.Audit(AdminEndpoints.Actor, "imaging.update_deleted", update.Name);
            return Results.NoContent();
        });

        // A driver pack's name, and the PC models it's for (then it's added only to those, as they install).
        admin.MapPut("/imaging/drivers/{id:guid}", (Guid id, DriverPackRequest r, Store store) =>
        {
            if (store.ListDriverPacks().FirstOrDefault(d => d.Id == id) is not { } pack) return Results.NotFound();
            var name = r.Name?.Trim() is { Length: > 0 } n ? n : pack.Name;
            var models = (r.Models ?? []).Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (name.Length > 100 || models.Count > 50 || models.Any(m => m.Length is < 2 or > 100))
                return AgentEndpoints.Error(400, "models", "Give up to 50 models, each 2 to 100 characters.");
            store.UpdateDriverPack(id, name, models);
            store.Audit(AdminEndpoints.Actor, "imaging.drivers_updated", name, models.Count > 0 ? $"for {string.Join(", ", models)}" : "for every PC");
            return Results.Ok(store.ListDriverPacks().First(d => d.Id == id));
        });

        // Drivers by model: the models of your PCs, the pack each has, and what Dell, HP and Lenovo offer.
        admin.MapGet("/imaging/drivers/models", (Store store, DriverCatalogs catalogs, DriverFetches fetches) =>
        {
            if (catalogs.Stale) _ = Task.Run(() => catalogs.RefreshAsync(false, CancellationToken.None));
            return Results.Ok(DriverModels(store, catalogs, fetches, []));
        });

        admin.MapPost("/imaging/drivers/check", async (HttpContext http, Store store, DriverCatalogs catalogs, DriverFetches fetches) =>
        {
            var problems = await catalogs.RefreshAsync(true, http.RequestAborted);
            store.Audit(AdminEndpoints.Actor, "imaging.drivers_checked", "Dell, HP and Lenovo catalogs", problems.Count > 0 ? string.Join(" ", problems) : null);
            return Results.Ok(DriverModels(store, catalogs, fetches, problems));
        });

        // Get the makers' packs for the models given (or every model that has none, or has a newer one out), on one Windows PC.
        admin.MapPost("/imaging/drivers/fetch", (DriverFetchRequest r, Store store, DriverCatalogs catalogs, DriverFetches fetches) =>
        {
            var rows = ModelRows(store, catalogs);
            var wanted = r.Models is { Count: > 0 }
                ? rows.Where(x => r.Models.Contains(x.Key, StringComparer.OrdinalIgnoreCase)).ToList()
                : rows.Where(x => x.Status is "available" or "newer").ToList();
            var picks = wanted.Where(x => x.Available is not null).Select(x => x.Available!).DistinctBy(p => p.Url).ToList();
            if (picks.Count == 0)
                return AgentEndpoints.Error(400, "nothing", wanted.Count == 0 ? "Every model already has its maker's latest pack." : "Dell, HP and Lenovo have no pack for those models.");
            if (picks.Count > 20) return AgentEndpoints.Error(400, "too_many", "Get up to 20 packs at a time.");
            var started = new List<DriverFetchView>();
            foreach (var pick in picks)
            {
                var (job, error) = fetches.Start(r.DeviceId, pick, AdminEndpoints.Actor);
                if (error is not null) return AgentEndpoints.Error(400, "device", error);
                started.Add(job!);
            }
            return Results.Ok(started);
        });

        // Pre-staged PCs: known by serial number or network address before they arrive.
        admin.MapGet("/imaging/prestaged", (Store store) => store.ListPrestagedWithStatus());
        admin.MapPost("/imaging/prestaged", (PrestageRequest r, Store store) => SavePrestaged(null, r, store));
        admin.MapPost("/imaging/prestaged/import", (PrestageImportRequest r, Store store) => ImportPrestaged(r, store));
        admin.MapPut("/imaging/prestaged/{id:guid}", (Guid id, PrestageRequest r, Store store) =>
            store.ListPrestaged().Any(p => p.Id == id) ? SavePrestaged(id, r, store) : Results.NotFound());
        admin.MapDelete("/imaging/prestaged/{id:guid}", (Guid id, Store store) =>
        {
            if (!store.DeletePrestaged(id)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "imaging.prestaged_deleted", id.ToString());
            return Results.NoContent();
        });

        // Earlier builds of an image: list, go back to one, or delete one.
        admin.MapGet("/imaging/images/{id:guid}/versions", (Guid id, Store store) =>
            store.GetImage(id) is null ? Results.NotFound() : Results.Ok(store.ListImageVersions(id)));
        admin.MapPost("/imaging/images/{id:guid}/versions/{version:int}/use", (Guid id, int version, Store store, ImagingFiles files) =>
        {
            if (store.GetImage(id) is not { } image) return Results.NotFound();
            if (image.Status is "building" or "inspecting") return AgentEndpoints.Error(409, "busy", "Wait for the build to finish first.");
            if (store.ListImageVersions(id).FirstOrDefault(v => v.Version == version) is not { } earlier || !files.HasVersion(id, version))
                return AgentEndpoints.Error(404, "version", "That build isn't kept any more.");
            files.SwapVersion(id, version, image.ActiveVersion);
            store.DeleteImageVersion(id, version);
            store.AddImageVersion(image);
            store.UseImageVersion(earlier);
            store.Audit(AdminEndpoints.Actor, "imaging.version_used", image.Name, $"build {version} instead of {image.ActiveVersion}");
            return Results.Ok(store.GetImage(id));
        });
        admin.MapDelete("/imaging/images/{id:guid}/versions/{version:int}", (Guid id, int version, Store store, ImagingFiles files) =>
        {
            if (store.GetImage(id) is not { } image) return Results.NotFound();
            files.DeleteVersion(id, version);
            store.DeleteImageVersion(id, version);
            store.Audit(AdminEndpoints.Actor, "imaging.version_deleted", image.Name, $"build {version}");
            return Results.NoContent();
        });

        // Capture a reference PC: Sysprep it (the agent leaves first), then start it from the network to send its Windows in.
        admin.MapPost("/devices/{id:guid}/capture", (Guid id, CaptureRequest r, Store store, ImagingFiles files) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device } detail) return Results.NotFound();
            if (!device.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return AgentEndpoints.Error(409, "windows", "Only Windows PCs can be captured.");
            if (device.ScriptsAllowed == false) return AgentEndpoints.Error(409, "scripts_off", "This PC was installed with remote scripts turned off, so it can't be prepared remotely.");
            if (store.GetSource(r.SourceId) is not { CapturedFrom: null } iso)
                return AgentEndpoints.Error(400, "source", "Choose the Windows ISO whose start-up files images made from the capture use.");
            if (!string.Equals(r.Confirm?.Trim(), device.Hostname, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(400, "confirm", $"Type the PC's name, {device.Hostname}, to confirm.");
            if (files.FreeBytes() < 15L << 30) return AgentEndpoints.Error(507, "disk_full", "The server needs at least 15 GB free to receive a captured Windows (usually 6 to 12 GB).");
            var serial = detail.Inventory?.SerialNumber;
            var mac = detail.Inventory?.Networks?.Select(n => n.MacAddress).FirstOrDefault(m => Store.CleanMac(m) is not null);
            if (Store.CleanSerial(serial) is null && mac is null) return AgentEndpoints.Error(409, "serial", "This PC hasn't reported its serial number or network address yet.");
            var job = new CaptureJob(Guid.NewGuid(), id, device.Hostname, serial, mac, iso.Id, "preparing", "Removing the agent and running Sysprep", 0, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            store.SaveCapture(job);
            store.CreateCommand(id, CommandKinds.RunScript, JsonSerializer.Serialize(new ScriptPayload("Prepare for capture", PrepareForCapture, 600), ProtocolJson.Default.ScriptPayload),
                AdminEndpoints.Actor!);
            store.Audit(AdminEndpoints.Actor, "imaging.capture_started", device.Hostname, $"boot files from {iso.Name}");
            return Results.Ok(job);
        });
        admin.MapDelete("/imaging/captures/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (!store.DeleteCapture(id)) return Results.NotFound();
            ImagingFiles.Delete(files.CapturePartPath(id));
            return Results.NoContent();
        });

        // PCs working through their image's after-install steps.
        admin.MapGet("/imaging/setup-runs", (Store store) => store.ListSetupRuns());

        // The apps Required for a group (and the groups above it, and every PC): they install on a new PC in that group too.
        admin.MapGet("/imaging/group-apps/{groupId:long}", (long groupId, Store store) =>
        {
            var catalog = store.ListCatalog().GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
            return store.AppResolver().For(Guid.Empty, groupId).Where(e => e.Intent == AppIntents.Required).Select(e =>
            {
                var (kind, id) = Store.SplitAppKey(e.AppKey);
                var name = kind == AppKinds.Package && Guid.TryParse(id, out var pid) ? store.GetPackage(pid)?.Name : catalog.GetValueOrDefault(id) ?? store.AppName(id);
                return new { name = name ?? id, from = e.From };
            }).OrderBy(a => a.name, StringComparer.OrdinalIgnoreCase).ToList();
        });
        admin.MapPost("/imaging/setup-runs/{deviceId:guid}/{action}", (Guid deviceId, string action, Store store) =>
        {
            var ok = action switch
            {
                "retry" => store.RetrySetupStep(deviceId),
                "skip" => store.SkipSetupStep(deviceId),
                "stop" => store.StopSetupRun(deviceId),
                _ => false,
            };
            if (!ok) return AgentEndpoints.Error(409, "setup", "That PC's setup can't do that now.");
            store.Audit(AdminEndpoints.Actor, $"imaging.setup_{action}", deviceId.ToString());
            return Results.Ok(store.GetSetupRun(deviceId));
        });

        // Installs: one record per PC, from its first network start (or USB enrolment) to its last step.
        admin.MapGet("/imaging/installs", (Store store) => store.ListInstalls());
        admin.MapGet("/imaging/installs/{id:guid}", (Guid id, Store store) =>
        {
            if (store.GetInstall(id) is not { } install) return Results.NotFound();
            var run = install.DeviceId is { } device ? store.GetSetupRun(device) : null;
            var detail = install.DeviceId is { } d ? store.GetDevice(d) : null;
            var group = detail?.Device.GroupId is { } g ? store.ListGroups().FirstOrDefault(x => x.Id == g)?.Name : null;
            var logs = install.LogsCommand is { } logsId ? store.GetCommand(logsId) : null;
            return Results.Ok(new
            {
                install,
                stages = InstallStages.Names,
                device = detail is null ? null : new { detail.Device.Id, detail.Device.Hostname, detail.Device.DisplayName, detail.Device.LastSeen, detail.Device.Revoked, group = detail.Device.GroupName ?? group },
                run = run is null ? null : new
                {
                    run.Status, run.Current, run.StartedAt, run.UpdatedAt,
                    steps = run.Steps.Select((s, n) => new
                    {
                        s.Kind, s.Ref, s.Title, s.ContinueOnError, s.Status, s.Message, s.At,
                        // What the PC said, for a step that failed or is the one to look at: the end, where the error usually is.
                        output = s.CommandId is { } c && (s.Status == "failed" || n == run.Current) && store.GetCommand(c) is { } cmd ? Tail(string.IsNullOrWhiteSpace(cmd.Output) ? cmd.Result : cmd.Output, 4000) : null,
                        result = s.CommandId is { } rc && (s.Status == "failed" || n == run.Current) && store.GetCommand(rc) is { } rcmd ? rcmd.Result : null,
                        hasOutput = s.CommandId is not null,
                    }),
                },
                logs = logs is null ? null : new { logs.Status, logs.CreatedAt, logs.CompletedAt },
                prestaged = install.Serial is null ? null : store.FindPrestaged(install.Serial, []) is { } p ? new { p.Name, p.CreatedAt } : null,
            });
        });
        admin.MapPost("/imaging/installs/{id:guid}/{action:regex(^(retry|skip|stop)$)}", (Guid id, string action, Store store) =>
        {
            if (store.GetInstall(id) is not { DeviceId: { } deviceId } install) return AgentEndpoints.Error(409, "setup", "This install hasn't reached its apps and steps.");
            var ok = action switch
            {
                "retry" => store.RetrySetupStep(deviceId),
                "skip" => store.SkipSetupStep(deviceId),
                _ => store.StopSetupRun(deviceId),
            };
            if (!ok) return AgentEndpoints.Error(409, "setup", "That PC's setup can't do that now.");
            store.Audit(AdminEndpoints.Actor, $"imaging.setup_{action}", install.Hostname ?? deviceId.ToString());
            return Results.Ok(store.GetInstall(id));
        });
        // The full output of one after-install step, as a text file.
        admin.MapGet("/imaging/installs/{id:guid}/steps/{n:int}/output", (Guid id, int n, Store store) =>
            store.GetInstall(id) is { DeviceId: { } deviceId } install && store.GetSetupRun(deviceId) is { } run && n >= 0 && n < run.Steps.Count
                && run.Steps[n].CommandId is { } c && store.GetCommand(c) is { } cmd
                ? TextFile($"{run.Steps[n].Title}\r\n{cmd.Status}{(cmd.CompletedAt is { } at ? $" at {at:u}" : "")}\r\n{cmd.Result}\r\n\r\n{cmd.Output}", $"{Safe(install.Hostname ?? "pc")}-step-{n + 1}.txt")
                : Results.NotFound());
        // Windows setup's own logs from the PC (C:\Windows\Panther), read by a script at its next check-in.
        admin.MapPost("/imaging/installs/{id:guid}/setup-logs", (Guid id, Store store) =>
            store.RequestInstallLogs(id, AdminEndpoints.Actor!) is { } problem ? AgentEndpoints.Error(409, "logs", problem) : Results.Ok(store.GetInstall(id)));
        admin.MapGet("/imaging/installs/{id:guid}/setup-logs", (Guid id, Store store) =>
            store.GetInstall(id) is { LogsCommand: { } c } install && store.GetCommand(c) is { Status: "done" or "failed" } cmd
                ? TextFile($"{cmd.Output}{(string.IsNullOrWhiteSpace(cmd.Output) ? cmd.Result : "")}", $"{Safe(install.Hostname ?? "pc")}-windows-setup-logs.txt")
                : Results.NotFound());

        admin.MapDelete("/imaging/drivers/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (store.ListDriverPacks().FirstOrDefault(d => d.Id == id) is not { } pack) return Results.NotFound();
            store.DeleteDriverPack(id);
            ImagingFiles.Delete(files.DriverPath(id));
            store.Audit(AdminEndpoints.Actor, "imaging.drivers_deleted", pack.Name);
            return Results.NoContent();
        });

        admin.MapPost("/imaging/images", (ImageRequest request, Store store, IDataProtectionProvider dp) => SaveImage(null, request, store, dp));
        admin.MapPut("/imaging/images/{id:guid}", (Guid id, ImageRequest request, Store store, IDataProtectionProvider dp) =>
            store.GetImage(id) is null ? Results.NotFound() : SaveImage(id, request, store, dp));

        admin.MapDelete("/imaging/images/{id:guid}", (Guid id, Store store, ImagingFiles files) =>
        {
            if (store.GetImage(id) is not { } image) return Results.NotFound();
            if (image.Status is "building" or "inspecting") return AgentEndpoints.Error(409, "busy", "Wait for the build to finish first.");
            store.DeleteImage(id);
            files.RemoveImage(id);
            store.Audit(AdminEndpoints.Actor, "imaging.image_deleted", image.Name);
            return Results.NoContent();
        });

        admin.MapGet("/imaging/images/{id:guid}/log", (Guid id, Store store) =>
            store.GetImage(id) is null ? Results.NotFound() : Results.Text(store.GetImageLog(id) ?? "", "text/plain"));

        // Build (or just look inside) the image on a Windows PC with the agent.
        admin.MapPost("/imaging/images/{id:guid}/build", (Guid id, ImageBuildRequest request, Store store, AgentPackage agent, ImagingFiles files,
            BootHelper helper, CertificateProvider certs, ServerAddresses addresses) =>
        {
            if (store.GetImage(id) is not { } image) return Results.NotFound();
            return StartBuild(image, request, AdminEndpoints.Actor, store, agent, files, helper, certs, addresses) ?? Results.Ok(store.GetImage(id));
        });

        // The USB drive's files as a ZIP. Each download gets its own enrolment code.
        admin.MapGet("/imaging/images/{id:guid}/usb", (Guid id, HttpContext http, Store store, ImagingFiles files, IDataProtectionProvider dp,
            CertificateProvider certs, ServerAddresses addresses, WindowsPe pe) =>
        {
            if (store.GetImage(id) is not { BuiltVersion: > 0 } image) return AgentEndpoints.Error(409, "not_built", "Build the image first.");
            if (store.GetSource(image.SourceId) is not { } source || !File.Exists(files.SourcePath(source.Id)))
                return AgentEndpoints.Error(409, "no_source", "Its Windows ISO has been deleted.");
            // Images built by this version start DeviceHaven's installer from the drive, which asks which disk at the PC.
            // Older builds use Windows Setup, which now asks which disk too instead of erasing disk 0.
            var installerPe = UsbMedia.InstallerPe(image, files.BuiltDir(id), pe.ReadyPath(source.CapturedFrom ?? source.Id));
            var installer = installerPe is not null;
            var (answer, codeNote) = AnswerFile(image, source, store, dp, certs, addresses);
            var wifi = WifiProfile(image, store, dp);
            // Driver packs for particular models go on the drive; the installer adds the ones for the PC it's on.
            var modelPacks = installer && image.Settings.ModelDrivers
                ? store.ListDriverPacks().Where(d => d.Models is { Count: > 0 } && File.Exists(files.DriverPath(d.Id))).ToList() : [];
            // Pre-staged PCs' names, by serial number, so the installer names them with no network.
            var names = installer ? store.ListPrestaged().Where(p => p is { Serial: not null, Name: not null } && (p.ImageId is null || p.ImageId == image.Id))
                .GroupBy(p => p.Serial!).ToDictionary(g => g.Key, g => g.First().Name!) : null;
            store.Audit(AdminEndpoints.Actor, "imaging.usb_downloaded", image.Name, $"{(installer ? "DeviceHaven installer" : "Windows Setup")}; {codeNote}");
            var safeName = Regex.Replace(image.Name, @"[^A-Za-z0-9._-]+", "-").Trim('-');
            return Results.Stream(async output =>
            {
                // ZIP writing is synchronous: give it a buffered pipe to the response.
                http.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
                using var media = new WindowsMedia(files.SourcePath(source.Id));
                UsbMedia.Write(output, media, files.BuiltDir(id), image.Files, answer, image.Name, installer ? new UsbPlan(image.Name, answer, wifi,
                    ComputerNames.IsPattern(image.Settings.Setup.ComputerName) ? image.Settings.Setup.ComputerName : null,
                    modelPacks.Select(d => new UsbDriverPack(d.Name, $"{d.Id:N}.zip", d.Models!, d.Sha256)).ToList(), names) : null, wifi,
                    modelPacks.Select(d => (Name: $"{d.Id:N}.zip", Path: files.DriverPath(d.Id))).ToList(), installerPe);
                await output.FlushAsync();
            }, "application/zip", $"DeviceHaven-USB-{(safeName.Length > 0 ? safeName : "image")}.zip");
        });

        // A small USB boot stick: Windows PE that connects to this server, like network boot. No image, no passwords.
        admin.MapGet("/imaging/boot-stick", (Guid? sourceId, HttpContext http, Store store, ImagingFiles files, WindowsPe pe, NetworkBoot boot,
            ServerAddresses addresses) =>
        {
            var chosen = sourceId ?? boot.BootSourceId() ?? pe.BootSources().Select(s => (Guid?)s.Id).FirstOrDefault();
            if (chosen is not { } id || store.GetSource(id) is not { } source || !File.Exists(files.SourcePath(id)))
                return AgentEndpoints.Error(409, "no_source", "Upload a Windows ISO first: the boot stick starts PCs with its Windows PE.");
            if (pe.ReadyPath(id) is not { } windowsPe)
                return AgentEndpoints.Error(409, "pe", pe.Status(id) is { State: PeStatus.Preparing }
                    ? "Windows PE for that ISO is still getting ready. Try again in a minute or two."
                    : $"Windows PE for that ISO isn't ready: {pe.Status(id).Message}");
            var server = addresses.ForAgents().FirstOrDefault() ?? "this server";
            store.Audit(AdminEndpoints.Actor, "imaging.boot_stick_downloaded", source.Name, null);
            return Results.Stream(async output =>
            {
                http.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
                using var media = new WindowsMedia(files.SourcePath(id));
                UsbMedia.WriteBootStick(output, media, windowsPe, server);
                await output.FlushAsync();
            }, "application/zip", "DeviceHaven-Boot-USB.zip");
        });

        // The answer file on its own, to check what setup will do (the password and code are left out).
        admin.MapGet("/imaging/images/{id:guid}/autounattend.xml", (Guid id, Store store, IDataProtectionProvider dp) =>
        {
            if (store.GetImage(id) is not { } image || store.GetSource(image.SourceId) is not { } source) return Results.NotFound();
            var edition = source.Editions.FirstOrDefault(e => e.Index == image.EditionIndex);
            var setup = image.Settings.Setup with { EraseDisk = false };
            var enroll = setup.Enroll ? new EnrollInfo("https://(server)", "(fingerprint)", "(code made when you download the USB files)") : null;
            var extras = new UnattendExtras((setup.Accounts ?? []).Select(a => new UnattendAccount(a.Name, a.Admin, "(password)")).ToList(),
                Extras(image, store, dp, null).WallpaperPath, null, setup.Domain is null ? null : "(password)");
            var xml = setup.AnswerFile is { } own
                ? AnswerFiles.Merge(own, setup, edition?.Arch ?? "x64", enroll, extras)
                : Unattend.Write(setup, edition?.EditionId, edition?.Arch ?? "x64", image.HasAdminPassword ? "(password)" : null, enroll, extras);
            return Results.Text(xml, "application/xml");
        });

        // What DeviceHaven does with your own answer file: what's used, what's skipped, what it adds, and anything that would stop setup.
        admin.MapPost("/imaging/answer-file/check", (AnswerFileCheckRequest r, Store store) =>
        {
            var source = r.SourceId is { } sid ? store.GetSource(sid) : null;
            var edition = source?.Editions.FirstOrDefault(e => e.Index == r.EditionIndex);
            var setup = r.Setup ?? new ImageSetup();
            var group = setup.Enroll ? store.ListGroups().FirstOrDefault(g => g.Id == setup.GroupId)?.Name : null;
            return Results.Ok(new { findings = AnswerFiles.Check(r.Xml, setup, edition?.Arch, group) });
        });
    }

    // ---------- Network installs ----------

    public static void MapNetworkBootAdmin(RouteGroupBuilder admin)
    {
        // Install an image on a PC that's already here: it starts from the network once and installs with nobody
        // at it, keeping its name and group unless you change them. The new install replaces the old entry when it
        // enrols. "now" asks the agent to restart it into network boot; "next" only leaves the one-off entry, so it
        // installs the next time someone starts it from the network (a PC that's off or away).
        admin.MapPost("/devices/{id:guid}/reimage", (Guid id, ReimageRequest request, Store store, NetworkBoot boot, WindowsPe pe, ImagingFiles files) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device } detail) return Results.NotFound();
            if (!string.Equals(request.Confirm?.Trim(), device.Hostname, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(request.Confirm?.Trim(), device.DisplayName, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(400, "confirm", $"Type the PC's name, {device.DisplayName ?? device.Hostname}, to confirm.");
            var when = request.When?.Trim().ToLowerInvariant() is { Length: > 0 } w ? w : "now";
            if (when is not ("now" or "next")) return AgentEndpoints.Error(400, "when", "Choose now, or the next time it starts from the network.");
            var now = when == "now";
            if (!device.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return AgentEndpoints.Error(409, "windows", "Only Windows PCs can be reinstalled this way.");
            var name = request.Name?.Trim() is { Length: > 0 } typed ? typed.ToUpperInvariant() : null;
            if (name is not null && (!ComputerName().IsMatch(name) || name.All(char.IsDigit)))
                return AgentEndpoints.Error(400, "name", "A PC name is 1 to 15 letters, digits or dashes, and not only digits.");
            if (request.GroupId is { } g && store.ListGroups().All(x => x.Id != g)) return AgentEndpoints.Error(400, "group", "Choose one of your groups.");
            var message = request.Message?.Trim() is { Length: > 0 } said ? said : null;
            if (message is { Length: > 500 }) return AgentEndpoints.Error(400, "message", "Keep the message to 500 characters.");
            if (now && device.ScriptsAllowed == false)
                return AgentEndpoints.Error(409, "scripts_off", "This PC was installed with remote scripts turned off, so it won't restart itself into the install. Choose the next time it starts from the network instead.");
            if (request.WarningMinutes is < 0 or > 60) return AgentEndpoints.Error(400, "warning", "The warning must be between 0 and 60 minutes.");
            if (store.GetImage(request.ImageId) is not { } image) return AgentEndpoints.Error(400, "image", "Choose an image.");
            if (image.BuiltVersion == 0 || !File.Exists(Path.Combine(files.BuiltDir(image.Id), "install.wim")))
                return AgentEndpoints.Error(409, "not_built", $"Build {image.Name} first.");
            if (now && (!boot.Settings.Enabled || boot.BootSourceId() is null))
                return AgentEndpoints.Error(409, "network_off", "Turn on Network installs on the Imaging page first: the PC installs the image from the network.");
            if (now && pe.ReadyPath(boot.BootSourceId()!.Value) is null)
                return AgentEndpoints.Error(409, "pe", "Windows PE for network installs isn't ready yet. See Network installs on the Imaging page.");
            // Placeholder serials ("To be filled by O.E.M.") are shared by many PCs: match those by network address only.
            var serial = Store.CleanSerial(detail.Inventory?.SerialNumber) is { } sn && !Regex.IsMatch(sn, "OEM|DEFAULT|TOBEFILLED|SERIALNUMBER|^0+$|^NONE$") ? sn : null;
            var mac = (detail.Inventory?.Networks ?? []).Select(n => Store.CleanMac(n.MacAddress)).FirstOrDefault(m => m is not null);
            if (serial is null && mac is null)
                return AgentEndpoints.Error(409, "unknown_pc", "The PC hasn't reported its serial number or network address yet. Scan it, then try again.");

            // One entry per PC: a reinstall takes the place of any pre-staged entry for it.
            foreach (var old in store.ListPrestaged().Where(p => (serial is not null && p.Serial == serial) || (mac is not null && p.Mac == mac)))
                store.DeletePrestaged(old.Id);
            var shown = device.DisplayName ?? device.Hostname;
            var groupId = request.GroupId ?? device.GroupId;
            store.SavePrestaged(new PrestagedPc(Guid.NewGuid(), serial, mac, name ?? device.Hostname, groupId, image.Id,
                $"Reinstall of {shown}", store.Time.GetUtcNow(), null, null, Replaces: id));
            var changes = string.Join("", new[]
            {
                name is not null && !string.Equals(name, device.Hostname, StringComparison.OrdinalIgnoreCase) ? $", renamed {name}" : null,
                groupId != device.GroupId ? $", moving to {store.ListGroups().FirstOrDefault(x => x.Id == groupId)?.Name ?? "no group"}" : null,
            });
            if (!now)
            {
                store.Audit(AdminEndpoints.Actor, "device.reimage_next_start", device.Hostname,
                    $"install {image.Name} the next time it starts from the network, erasing the PC{changes}");
                return Results.NoContent();
            }
            store.CreateCommand(id, CommandKinds.Reimage,
                JsonSerializer.Serialize(new ReimagePayload(request.WarningMinutes, message), ProtocolJson.Default.ReimagePayload), AdminEndpoints.Actor!,
                expiresAt: store.Time.GetUtcNow().AddDays(7));
            store.Audit(AdminEndpoints.Actor, "device.reimage_requested", device.Hostname, $"install {image.Name}, erasing the PC{changes}");
            return Results.NoContent();
        });

        admin.MapGet("/imaging/network", (NetworkBoot boot, WindowsPe pe) => new
        {
            settings = new { boot.Settings.Enabled, bootSourceId = boot.BootSourceId() },
            rules = boot.Rules,
            running = boot.TftpRunning,
            problem = boot.TftpProblem,
            port = boot.TftpPort,
            httpPort = boot.HttpRunning ? boot.HttpPort : (int?)null,
            routerFile = boot.RouterFileName,
            addresses = NetworkBoot.LocalAddresses(),
            sessions = boot.Sessions(),
            attempts = boot.Attempts(),
            // Each ISO's Windows PE, made on this server when the ISO is added.
            bootSources = pe.BootSources().Select(s => new { s.Id, s.Name, status = pe.Status(s.Id) }),
            bootProblem = pe.Missing(),
        });

        admin.MapPut("/imaging/network", async (NetworkBootRequest request, NetworkBoot boot, WindowsPe pe, Store store) =>
        {
            var sourceId = request.BootSourceId;
            if (sourceId is null && request.BootImageId is { } imageId && store.GetImage(imageId) is { } image && store.GetSource(image.SourceId) is { } fromImage)
                sourceId = fromImage.CapturedFrom ?? fromImage.Id;
            if (request.Enabled)
            {
                if (sourceId is not { } id || store.GetSource(id) is not { Boot: not null })
                    return AgentEndpoints.Error(400, "source", "Choose the Windows ISO whose Windows PE starts PCs from the network.");
                if (pe.Status(id) is { State: PeStatus.Unavailable or PeStatus.Failed } status)
                    return AgentEndpoints.Error(409, "pe", status.Message ?? "Windows PE isn't ready.");
            }
            await boot.SaveSettingsAsync(boot.Settings with { Enabled = request.Enabled, BootSourceId = sourceId, BootImageId = null });
            pe.Kick();
            store.Audit(AdminEndpoints.Actor, request.Enabled ? "imaging.network_on" : "imaging.network_off", null);
            return Results.Ok(new { settings = new { boot.Settings.Enabled, bootSourceId = boot.BootSourceId() }, running = boot.TftpRunning, problem = boot.TftpProblem });
        });

        // What happens to each kind of PC that starts from the network.
        admin.MapPut("/imaging/network/rules", (NetworkBootRules rules, NetworkBoot boot, Store store) =>
        {
            if (rules.KnownPcs is not (NetworkBootRules.Offer or NetworkBootRules.Disk)) return AgentEndpoints.Error(400, "known", "Choose what happens to PCs DeviceHaven already knows.");
            if (rules.OtherPcs is not (NetworkBootRules.Wait or NetworkBootRules.Default)) return AgentEndpoints.Error(400, "other", "Choose what happens to any other PC.");
            if (rules.WaitMinutes is not 0 and (< 5 or > 1440)) return AgentEndpoints.Error(400, "wait", "Waiting PCs give up after 5 to 1440 minutes (or 0 to wait until you answer).");
            if (rules.DefaultImageId is { } imageId && store.GetImage(imageId) is null) return AgentEndpoints.Error(400, "image", "Choose one of your images.");
            if (rules.OtherPcs == NetworkBootRules.Default && (rules.DefaultImageId is not { } d || store.GetImage(d) is not { BuiltVersion: > 0 }))
                return AgentEndpoints.Error(400, "image", "Choose a built default image to install on other PCs without asking.");
            var before = boot.Rules;
            boot.SaveRules(rules);
            if (before != rules)
                store.Audit(AdminEndpoints.Actor, "imaging.network_rules", null,
                    $"pre-staged: {(rules.PrestagedInstall ? "install straight away" : "wait")}; known PCs: {(rules.KnownPcs == NetworkBootRules.Disk ? "start from disk" : "offer reinstall")}; " +
                    $"other PCs: {(rules.OtherPcs == NetworkBootRules.Default ? "install the default image without asking" : "wait")}; " +
                    $"after installing: {(rules.AfterInstallToDisk ? "start from disk" : "nothing")}; give up after {(rules.WaitMinutes == 0 ? "never" : $"{rules.WaitMinutes} min")}");
            return Results.Ok(boot.Rules);
        });

        admin.MapPost("/imaging/network/{id:guid}/approve", (Guid id, NetworkApproveRequest request, NetworkBoot boot) =>
        {
            var name = request.Name?.Trim() is { Length: > 0 } n ? n.ToUpperInvariant() : null;
            if (name is not null && (!ComputerName().IsMatch(name) || name.All(char.IsDigit)))
                return AgentEndpoints.Error(400, "name", "A PC name is 1 to 15 letters, digits or dashes.");
            return boot.Approve(id, request.ImageId, request.DiskNumber, AdminEndpoints.Actor, name, request.GroupId) is { } problem
                ? AgentEndpoints.Error(409, "cant", problem) : Results.NoContent();
        });

        admin.MapPost("/imaging/network/{id:guid}/reject", (Guid id, NetworkBoot boot) =>
            boot.Reject(id, AdminEndpoints.Actor) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>Null when a step's condition is fine, otherwise what's wrong with it.</summary>
    private static string? CheckCondition(StepCondition? c)
    {
        if (c is null) return null;
        if (!StepConditions.All.Contains(c.Kind)) return "Choose which PCs each step is for.";
        if (c.Kind is StepConditions.Model or StepConditions.Name)
        {
            var parts = StepConditions.Parts(c.Value);
            if (parts.Count == 0 || c.Value!.Length > 200)
                return c.Kind == StepConditions.Model ? "Type the model (or several, with commas), like Latitude 7450." : "Type how the PC's name starts (or several, with commas), like LAP-.";
            if (c.Kind == StepConditions.Name && parts.Any(p => !ComputerNamePrefix().IsMatch(p))) return "A PC name has only letters, digits and dashes.";
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,15}$")]
    private static partial Regex ComputerNamePrefix();

    private static IResult TextFile(string text, string name) => Results.File(System.Text.Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", name);

    /// <summary>A name safe to use in a file name.</summary>
    private static string Safe(string name) => new string(name.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray()) is { Length: > 0 } s ? s : "pc";

    /// <summary>The end of some output, where the error usually is.</summary>
    private static string? Tail(string? text, int max) => text is null || text.Length <= max ? text : "…" + text[^max..];

    /// <summary>The installer in Windows PE. Your own networks only (the console port's rule), never the internet port.</summary>
    public static void MapNetworkBootPc(WebApplication app)
    {
        var boot = app.MapGroup("/api/boot");
        boot.MapPost("/hello", (BootHello hello, HttpContext http, NetworkBoot nb) =>
        {
            try { return Results.Ok(nb.Hello(hello, AgentEndpoints.ClientIp(http) ?? "?")); }
            catch (InvalidOperationException ex) { return AgentEndpoints.Error(429, "busy", ex.Message); }
        }).RequireRateLimiting(BootRateLimit);

        boot.MapGet("/{id:guid}", (Guid id, HttpContext http, NetworkBoot nb) =>
            nb.Plan(id, http.Request.Headers["X-Boot-Token"]) is { } plan ? Results.Ok(plan) : Results.NotFound());

        boot.MapGet("/{id:guid}/drivers/{driverId:guid}", (Guid id, Guid driverId, HttpContext http, NetworkBoot nb) =>
            nb.DriverPath(id, http.Request.Headers["X-Boot-Token"], driverId) is { } path ? Results.File(path, "application/zip", enableRangeProcessing: true) : Results.NotFound());

        boot.MapGet("/{id:guid}/image", (Guid id, HttpContext http, NetworkBoot nb) =>
            nb.ImagePath(id, http.Request.Headers["X-Boot-Token"]) is { } path ? Results.File(path, "application/octet-stream", "install.wim", enableRangeProcessing: true) : Results.NotFound());

        boot.MapPut("/{id:guid}/capture", async (Guid id, HttpContext http, NetworkBoot nb) =>
        {
            AllowBigBody(http, 64L << 20);
            var offset = long.TryParse(http.Request.Query["offset"], out var o) ? o : -1;
            var (ok, received) = await nb.ReceiveCaptureAsync(id, http.Request.Headers["X-Boot-Token"], offset, http.Request.Body, http.RequestAborted);
            return ok ? Results.Ok(new { received }) : received < 0 ? Results.NotFound() : Results.Conflict(new { received });
        });
        boot.MapPost("/{id:guid}/capture/done", (Guid id, CaptureDone done, HttpContext http, NetworkBoot nb) =>
            nb.FinishCapture(id, http.Request.Headers["X-Boot-Token"], done) is { } problem ? AgentEndpoints.Error(400, "capture", problem) : Results.NoContent());

        boot.MapPost("/{id:guid}/progress", (Guid id, BootProgress progress, HttpContext http, NetworkBoot nb) =>
            nb.Progress(id, http.Request.Headers["X-Boot-Token"], progress) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>The answer file for USB media, with a fresh enrolment code that puts PCs in the image's group.</summary>
    private static UnattendExtras Extras(OsImage image, Store store, IDataProtectionProvider dp, string? computerName)
    {
        var secrets = ReadSecrets(store, dp, image.Id);
        var accounts = (image.Settings.Setup.Accounts ?? [])
            .Select(a => secrets.AccountPasswords?.GetValueOrDefault(a.Name) is { } pw ? new UnattendAccount(a.Name, a.Admin, pw) : null)
            .OfType<UnattendAccount>().ToList();
        var wallpaper = image.Settings.Look?.WallpaperFileId is { } id && store.ListImagingFiles().FirstOrDefault(f => f.Id == id) is { } file
            ? $@"%WINDIR%\{ImageLayout.WallpaperFolder["Windows\\".Length..]}\{file.FileName}" : null;
        return new UnattendExtras(accounts, wallpaper, computerName, image.Settings.Setup.Domain is not null ? secrets.DomainPassword : null);
    }

    /// <summary>The Wi-Fi network new PCs join (a WLAN profile with its password), or null.</summary>
    internal static string? WifiProfile(OsImage image, Store store, IDataProtectionProvider dp)
    {
        if (image.Settings.Setup is not { WifiSsid: { } ssid } setup) return null;
        var secrets = ReadSecrets(store, dp, image.Id);
        return DeployRules.WifiProfileXml(new WifiSetting(ssid, setup.WifiSecurity, secrets.WifiPassword, setup.WifiHidden));
    }

    internal static (string Xml, string Note) AnswerFile(OsImage image, WindowsSource source, Store store, IDataProtectionProvider dp, CertificateProvider certs, ServerAddresses addresses,
        string? computerName = null, long? groupId = null)
    {
        // The disk is always chosen at the PC (or when approving a network install), never "disk 0" in advance.
        var setup = image.Settings.Setup with { EraseDisk = false };
        var edition = source.Editions.FirstOrDefault(e => e.Index == image.EditionIndex);
        string? password = null;
        if (store.GetImagePassword(image.Id) is { } protectedPassword)
            password = System.Text.Encoding.UTF8.GetString(dp.CreateProtector(PasswordPurpose).Unprotect(protectedPassword));
        EnrollInfo? enroll = null;
        var note = "no enrolment";
        if (setup.Enroll)
        {
            var (code, expires) = store.CreateEnrollmentCode(TimeSpan.FromDays(Math.Clamp(setup.EnrollDays, 1, 365)), $"Image: {image.Name}", 100,
                groupId ?? setup.GroupId, image.Id);
            enroll = new EnrollInfo(string.Join(' ', addresses.ForAgents()), certs.Fingerprint, code);
            note = $"enrolment code for up to 100 PCs, valid until {expires:yyyy-MM-dd}";
        }
        var extras = Extras(image, store, dp, computerName);
        return (setup.AnswerFile is { } own
            ? AnswerFiles.Merge(own, setup, edition?.Arch ?? "x64", enroll, extras)
            : Unattend.Write(setup, edition?.EditionId, edition?.Arch ?? "x64", password, enroll, extras), note);
    }

    private static IResult SaveImage(Guid? id, ImageRequest r, Store store, IDataProtectionProvider dp)
    {
        var name = r.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return AgentEndpoints.Error(400, "name", "Give the image a name (up to 100 characters).");
        if (store.GetSource(r.SourceId) is not { } source) return AgentEndpoints.Error(400, "source", "Choose a Windows ISO.");
        if (source.Editions.FirstOrDefault(e => e.Index == r.EditionIndex) is not { } edition) return AgentEndpoints.Error(400, "edition", "Choose a Windows edition.");
        var s = r.Settings ?? ImageSettings.Default;
        if (CheckSettings(s, store) is { } problem) return AgentEndpoints.Error(400, "settings", problem);
        var existing = id is null ? null : store.GetImage(id.Value);
        if (existing is { Status: "building" or "inspecting" }) return AgentEndpoints.Error(409, "busy", "Wait for the build to finish first.");
        byte[]? password = null;
        if (!string.IsNullOrEmpty(r.AdminPassword))
        {
            if (r.AdminPassword.Length is < 8 or > 127) return AgentEndpoints.Error(400, "password", "The admin password must be 8 to 127 characters.");
            password = dp.CreateProtector(PasswordPurpose).Protect(System.Text.Encoding.UTF8.GetBytes(r.AdminPassword));
        }
        else if (existing is not { HasAdminPassword: true } && s.Setup.AnswerFile is null)
        {
            return AgentEndpoints.Error(400, "password", "Give the local admin account a password.");
        }
        // Passwords other than the admin's: a blank one keeps what's saved, unless the thing it belongs to was turned off.
        var secrets = existing is null ? new ImageSecrets() : ReadSecrets(store, dp, existing.Id);
        if (s.Setup.WifiSsid is null || s.Setup.WifiSecurity == "open" || s.Setup.WifiSsid != existing?.Settings.Setup.WifiSsid)
            secrets = secrets with { WifiPassword = null };   // another network needs its own password
        if (s.Setup.WifiSsid is not null && s.Setup.WifiSecurity != "open" && !string.IsNullOrEmpty(r.WifiPassword))
            secrets = secrets with { WifiPassword = r.WifiPassword };
        if (s.Setup.WifiSsid is not null && s.Setup.WifiSecurity != "open" && string.IsNullOrEmpty(secrets.WifiPassword))
            return AgentEndpoints.Error(400, "wifi", "Give the Wi-Fi password.");
        if (secrets.WifiPassword is { } wifiPassword && s.Setup.WifiSecurity != "open" && wifiPassword.Length is < 8 or > 63)
            return AgentEndpoints.Error(400, "wifi", "A Wi-Fi password is 8 to 63 characters.");
        // Other accounts: a blank password keeps the saved one for an account that's still there.
        var passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in s.Setup.Accounts ?? [])
        {
            var given = r.AccountPasswords?.FirstOrDefault(p => p.Key.Equals(account.Name, StringComparison.OrdinalIgnoreCase)).Value;
            var accountPassword = !string.IsNullOrEmpty(given) ? given : secrets.AccountPasswords?.GetValueOrDefault(account.Name);
            if (string.IsNullOrEmpty(accountPassword)) return AgentEndpoints.Error(400, "password", $"Give {account.Name} a password.");
            if (accountPassword.Length is < 8 or > 127) return AgentEndpoints.Error(400, "password", $"{account.Name}'s password must be 8 to 127 characters.");
            passwords[account.Name] = accountPassword;
        }
        secrets = secrets with { AccountPasswords = passwords.Count > 0 ? passwords : null };
        // The domain join account: its password is kept while the domain and account stay the same.
        var oldDomain = existing?.Settings.Setup.Domain;
        if (s.Setup.Domain is not { } joining) secrets = secrets with { DomainPassword = null };
        else
        {
            if (!string.IsNullOrEmpty(r.DomainPassword)) secrets = secrets with { DomainPassword = r.DomainPassword };
            else if (oldDomain is null || !oldDomain.Name.Equals(joining.Name, StringComparison.OrdinalIgnoreCase) || !oldDomain.Username.Equals(joining.Username, StringComparison.OrdinalIgnoreCase))
                secrets = secrets with { DomainPassword = null };
            if (string.IsNullOrEmpty(secrets.DomainPassword)) return AgentEndpoints.Error(400, "domain", "Give the password of the account that joins PCs to the domain.");
            if (secrets.DomainPassword.Length > 256) return AgentEndpoints.Error(400, "domain", "That password is too long.");
        }
        var imageId = id ?? Guid.NewGuid();
        store.SaveImage(imageId, id is null, name, source.Id, edition.Index, edition.Name, s with
        {
            RemoveApps = s.RemoveApps.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Tweaks = s.Tweaks.Distinct().ToList(),
            DisableFeatures = s.DisableFeatures.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            DriverIds = s.DriverIds.Distinct().ToList(),
            UpdateIds = s.UpdateIds?.Distinct().ToList(),
            EnableFeatures = s.EnableFeatures?.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Files = s.Files?.Select(f => f with { Folder = f.Folder.Replace('/', '\\').Trim('\\') }).ToList(),
        }, password, AdminEndpoints.Actor);
        store.SetImageSecrets(imageId, dp.CreateProtector(SecretsPurpose).Protect(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(secrets, ImagingJson.Default.ImageSecrets))));
        store.Audit(AdminEndpoints.Actor, id is null ? "imaging.image_created" : "imaging.image_updated", name,
            $"{edition.Name}; removes {s.RemoveApps.Count} app(s), {s.Tweaks.Count + s.CustomRegistry.Count} setting(s), {s.DriverIds.Count} driver pack(s){(password is null ? "" : "; admin password set")}");
        return Results.Ok(store.GetImage(imageId));
    }

    /// <summary>The ISO's Windows PE and boot configuration, or null when it has none.</summary>
    internal static SourceBoot? ReadBoot(WindowsMedia media)
    {
        if (!media.CanNetworkBoot) return null;
        int bootIndex;
        string bootSha, bcdSha;
        using (var bootWim = media.Open(WindowsMedia.BootWim))
        {
            bootIndex = WimInfo.BootIndex(bootWim);
            bootWim.Position = 0;
            bootSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bootWim));
        }
        using (var bcd = media.Open(WindowsMedia.EfiBcd)) bcdSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bcd));
        return new SourceBoot(media.Length(WindowsMedia.BootWim), bootSha, bootIndex, media.Length(WindowsMedia.EfiBcd), bcdSha);
    }

    /// <summary>Sends an image to a PC to build (or just look inside). Null when sent; otherwise the reason it wasn't.</summary>
    internal static IResult? StartBuild(OsImage image, ImageBuildRequest request, string actor, Store store, AgentPackage agent, ImagingFiles files,
        BootHelper helper, CertificateProvider certs, ServerAddresses addresses)
    {
        var id = image.Id;
        if (image.Status is "building" or "inspecting") return AgentEndpoints.Error(409, "busy", "It's already being built.");
        if (store.GetSource(image.SourceId) is not { } source) return AgentEndpoints.Error(409, "no_source", "Its Windows ISO has been deleted.");
        var builder = store.ListDevices().FirstOrDefault(d => d.Id == request.DeviceId && !d.Revoked);
        if (builder is null || !builder.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return AgentEndpoints.Error(400, "builder", "Choose a Windows PC with the agent to build on.");
        if (builder.ScriptsAllowed == false)
            return AgentEndpoints.Error(400, "builder", $"{builder.Hostname} was installed with ALLOWSCRIPTS=0, so it can't build images. Choose another PC.");
        if (!request.Inspect && image.Settings.Setup.Enroll && agent.Current is null)
            return AgentEndpoints.Error(409, "no_agent", "This server has no agent installer to put in the image. Turn off \"Enrol in DeviceHaven\" or reinstall the server.");
        if (!request.Inspect && files.FreeBytes() < source.InstallSize * 3)
            return AgentEndpoints.Error(507, "disk_full", "The server needs more free space to receive the built image.");

        var drivers = store.ListDriverPacks().Where(d => image.Settings.DriverIds.Contains(d.Id)).Select(d => new ImageDriver(d.Id, d.Name, d.Sha256, d.SizeBytes)).ToList();
        var wantedUpdates = image.Settings.UpdateIds ?? [];
        var updates = store.ListUpdatePackages().Where(u => wantedUpdates.Contains(u.Id))
            .Select(u => new ImageUpdate(u.Id, u.Name, u.FileName, u.Sha256, u.SizeBytes)).ToList();
        var edition = source.Editions.FirstOrDefault(e => e.Index == image.EditionIndex);
        var latest = !request.Inspect && image.Settings.LatestUpdate && int.TryParse(edition?.Build?.Split('.')[0], out var buildNumber)
            && store.LatestWindowsUpdate(buildNumber) is { } kb ? new ImageLatestUpdate(kb, buildNumber, edition!.Arch ?? "x64") : null;
        var look = image.Settings.Look;
        var startJson = ImageLayout.StartJson(look?.StartPins);
        var taskbarXml = ImageLayout.TaskbarXml(look?.TaskbarPins);
        var registry = ImageCatalog.ValuesFor(image.Settings.Tweaks).Concat(image.Settings.CustomRegistry)
            .Concat(ImageLayout.SupportValues(look)).Concat(ImageLayout.ThemeValues(look)).Concat(taskbarXml is null ? [] : [ImageLayout.TaskbarPointer]).ToList();
        var library = store.ListImagingFiles().ToDictionary(f => f.Id);
        var fileItems = (image.Settings.Files ?? []).Where(f => library.ContainsKey(f.FileId)).Select(f => library[f.FileId] is var lf
                ? new ImageFileItem(lf.Id, lf.FileName, lf.Sha256, lf.SizeBytes, f.Folder, lf.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) : null!)
            .ToList();
        if (look?.WallpaperFileId is { } wallpaperId && library.TryGetValue(wallpaperId, out var wallpaper))
            fileItems.Add(new ImageFileItem(wallpaper.Id, wallpaper.FileName, wallpaper.Sha256, wallpaper.SizeBytes, ImageLayout.WallpaperFolder, false));
        var (defaultApps, _) = ImageLayout.DefaultApps(look?.Browser, look?.PdfApp, look?.DefaultAppsXml, look?.MediaApp);
        // Website shortcuts on everyone's desktop.
        var textFiles = (look?.DesktopLinks ?? []).Select(l => new ImageTextFile($@"Users\Public\Desktop\{l.Name.Trim()}.url",
            $"[InternetShortcut]\r\nURL={l.Url}\r\n")).ToList();
        // .NET Framework 3.5 comes from the ISO's own sources\sxs folder.
        ImageFileItem? sxs = null;
        if (!request.Inspect && (image.Settings.EnableFeatures ?? []).Any(f => f.Equals("NetFx3", StringComparison.OrdinalIgnoreCase)))
        {
            using var media = new WindowsMedia(files.SourcePath(source.Id));
            if (ImagingFiles.WriteSxs(media, files.SxsPath(id)) is { } packed)
                sxs = new ImageFileItem(Guid.Empty, "sxs.zip", packed.Sha256, packed.Size, "", true);
        }
        var commandId = Guid.NewGuid();
        files.ClearIncoming(id);
        var token = store.StartImageBuild(id, builder.Id, request.Inspect, commandId);
        var payload = new ImageBuildPayload(id, image.BuiltVersion + 1, token, source.CapturedFrom is not null ? "install.wim" : Path.GetFileName(source.InstallPath.Replace('\\', '/')),
            source.InstallSha256, source.InstallSize, image.EditionIndex, request.Inspect,
            image.Settings.RemoveApps, image.Settings.DisableFeatures, registry, drivers,
            image.Settings.Setup.Enroll && agent.Current is { } a ? new ImageAgentMsi(a.Version, a.Sha256, a.SizeBytes) : null, Split: true,
            // The network boot environment too, when the ISO has one and this server carries the installer for it.
            // Windows PE for network installs is made on the server from the ISO (WindowsPe), not by image builds.
            Boot: null,
            Updates: request.Inspect ? null : updates, LatestUpdate: latest,
            EnableFeatures: image.Settings.EnableFeatures, Sxs: sxs, Files: request.Inspect ? null : fileItems,
            StartLayoutJson: startJson, TaskbarLayoutXml: taskbarXml, DefaultAppsXml: defaultApps, TextFiles: textFiles);
        store.CreateCommandWithId(commandId, builder.Id, CommandKinds.BuildImage, JsonSerializer.Serialize(payload, ProtocolJson.Default.ImageBuildPayload), actor);
        store.Audit(actor, request.Inspect ? "imaging.inspect_sent" : "imaging.build_sent", image.Name, $"on {builder.Hostname}");
        return null;
    }

    /// <summary>
    /// Runs on the reference PC as SYSTEM: a one-off task removes the agent (so the capture carries no identity)
    /// and runs Sysprep, which turns the PC off. It waits a minute so this job's result reaches the server first.
    /// </summary>
    internal const string PrepareForCapture = """
        $ErrorActionPreference = 'Stop'
        $sysprep = "$env:WINDIR\System32\Sysprep\sysprep.exe"
        if (-not (Test-Path $sysprep)) { throw 'Sysprep is missing from this PC.' }
        $bl = Get-CimInstance -Namespace root\cimv2\Security\MicrosoftVolumeEncryption -ClassName Win32_EncryptableVolume -Filter "DriveLetter='$env:SystemDrive'" -ErrorAction SilentlyContinue
        if ($bl -and $bl.ProtectionStatus -eq 1) { throw 'BitLocker is on for the Windows drive. Turn it off (and let it finish decrypting), then capture again.' }
        $agent = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | ForEach-Object { Get-ItemProperty $_.PSPath } |
          Where-Object { $_.DisplayName -like 'DeviceHaven Agent*' } | Select-Object -First 1
        $remove = if ($agent) { "msiexec.exe /x $($agent.PSChildName) /qn /norestart" } else { 'rem no agent' }
        $cmd = "@echo off`r`nschtasks /Delete /TN `"DeviceHaven capture`" /F`r`nping -n 61 127.0.0.1 >nul`r`n$remove`r`n`"$sysprep`" /generalize /oobe /shutdown /quiet`r`n"
        Set-Content "$env:WINDIR\Temp\devicehaven-capture.cmd" $cmd -Encoding Ascii
        schtasks /Create /TN 'DeviceHaven capture' /SC ONCE /ST 23:59 /RU SYSTEM /RL HIGHEST /TR "$env:WINDIR\Temp\devicehaven-capture.cmd" /F | Out-Null
        schtasks /Run /TN 'DeviceHaven capture' | Out-Null
        'In a minute the agent is removed and Sysprep runs; the PC turns off when it is done. Then start it from the network (F12) to capture it.'
        """;

    private static IResult SavePrestaged(Guid? id, PrestageRequest r, Store store)
    {
        var serial = Store.CleanSerial(r.Serial);
        var mac = Store.CleanMac(r.Mac);
        if (serial is null && mac is null) return AgentEndpoints.Error(400, "serial", "Give the PC's serial number or network (MAC) address.");
        if (serial is { Length: > 64 }) return AgentEndpoints.Error(400, "serial", "That serial number is too long.");
        var name = r.Name?.Trim() is { Length: > 0 } n ? n.ToUpperInvariant() : null;
        if (name is not null && (!ComputerName().IsMatch(name) || name.All(char.IsDigit)))
            return AgentEndpoints.Error(400, "name", "A PC name is 1 to 15 letters, digits or dashes.");
        if (r.GroupId is { } g && store.ListGroups().All(x => x.Id != g)) return AgentEndpoints.Error(400, "group", "Choose one of your groups.");
        if (r.ImageId is { } i && store.GetImage(i) is null) return AgentEndpoints.Error(400, "image", "Choose one of your images.");
        if (r.Replaces is { } old && store.GetDevice(old)?.Device is not { Revoked: false })
            return AgentEndpoints.Error(400, "replaces", "Choose an enrolled PC for this one to replace.");
        if (store.ListPrestaged().FirstOrDefault(p => p.Id != id && ((serial is not null && p.Serial == serial) || (mac is not null && p.Mac == mac))) is { } twin)
            return AgentEndpoints.Error(409, "duplicate", $"That PC is already pre-staged{(twin.Name is null ? "" : $" as {twin.Name}")}.");
        var existing = id is null ? null : store.ListPrestaged().FirstOrDefault(p => p.Id == id);
        var pc = new PrestagedPc(id ?? Guid.NewGuid(), serial, mac, name, r.GroupId, r.ImageId, r.Note?.Trim(), existing?.CreatedAt ?? store.Time.GetUtcNow(), existing?.UsedBy, existing?.UsedAt,
            r.Replaces);
        store.SavePrestaged(pc);
        store.Audit(AdminEndpoints.Actor, id is null ? "imaging.prestaged_added" : "imaging.prestaged_updated", name ?? serial ?? mac, $"serial {serial}, MAC {mac}");
        return Results.Ok(store.ListPrestaged().First(p => p.Id == pc.Id));
    }

    private const int MaxImportRows = 2000;

    /// <summary>A pre-staged list from an order: every row checked, then all added (or the good ones, with SkipBad).</summary>
    private static IResult ImportPrestaged(PrestageImportRequest r, Store store)
    {
        if (string.IsNullOrWhiteSpace(r.Text)) return AgentEndpoints.Error(400, "text", "Paste the list, or choose a CSV file.");
        if (r.GroupId is { } dg && store.ListGroups().All(x => x.Id != dg)) return AgentEndpoints.Error(400, "group", "Choose one of your groups.");
        if (r.ImageId is { } di && store.GetImage(di) is null) return AgentEndpoints.Error(400, "image", "Choose one of your images.");
        var lines = r.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select((text, index) => (Line: index + 1, Text: text.Trim())).Where(l => l.Text.Length > 0 && !l.Text.StartsWith('#')).ToList();
        if (lines.Count == 0) return AgentEndpoints.Error(400, "text", "The list is empty.");
        var separator = lines[0].Text.Contains('\t') ? '\t' : lines[0].Text.Contains(';') && !lines[0].Text.Contains(',') ? ';' : ',';
        // A heading row says which column is which; without one: serial or address, name, group, image, note, replaces.
        var first = CsvCells(lines[0].Text, separator).Select(h => h.ToLowerInvariant()).ToList();
        var columns = new Dictionary<string, int>();
        if (first.Any(h => Regex.IsMatch(h, "serial|mac|address|^name$|computer|hostname|service tag")))
        {
            for (var c = 0; c < first.Count; c++)
            {
                var h = first[c];
                var key = h.Contains("serial", StringComparison.Ordinal) && (h.Contains("address", StringComparison.Ordinal) || h.Contains(" or ", StringComparison.Ordinal)) ? "id"
                    : h.Contains("serial", StringComparison.Ordinal) || h.Contains("service tag", StringComparison.Ordinal) ? "serial"
                    : h.Contains("mac", StringComparison.Ordinal) || h.Contains("address", StringComparison.Ordinal) ? "mac"
                    : h.Contains("replace", StringComparison.Ordinal) ? "replaces"
                    : h.Contains("name", StringComparison.Ordinal) || h.Contains("hostname", StringComparison.Ordinal) ? "name"
                    : h.Contains("group", StringComparison.Ordinal) ? "group"
                    : h.Contains("image", StringComparison.Ordinal) ? "image"
                    : h.Contains("note", StringComparison.Ordinal) || h.Contains("order", StringComparison.Ordinal) ? "note" : null;
                if (key is not null) columns.TryAdd(key, c);
            }
            lines.RemoveAt(0);
            if (!columns.ContainsKey("id") && !columns.ContainsKey("serial") && !columns.ContainsKey("mac"))
                return AgentEndpoints.Error(400, "columns", "The heading row needs a serial number or network address column.");
        }
        else
        {
            string[] order = ["id", "name", "group", "image", "note", "replaces"];
            for (var c = 0; c < order.Length; c++) columns[order[c]] = c;
        }
        if (lines.Count > MaxImportRows) return AgentEndpoints.Error(400, "rows", $"Import at most {MaxImportRows} PCs at a time.");

        var groups = store.ListGroups();
        var images = store.ListImages();
        var devices = store.ListDevices().Where(d => !d.Revoked).ToList();
        var existing = store.ListPrestaged();
        var seen = new Dictionary<string, int>();
        var rows = new List<(int Line, PrestagedPc? Pc, string? Serial, string? Mac, string? Name, string? Group, string? Image, string? Replaces, string? Problem)>();
        foreach (var (line, text) in lines)
        {
            var cells = CsvCells(text, separator);
            string? Cell(string key) => columns.TryGetValue(key, out var c) && c < cells.Count && cells[c].Trim() is { Length: > 0 } v ? v : null;
            var id = Cell("id");
            string? serial = Cell("serial"), mac = Cell("mac");
            if (id is not null)
            {
                if (MacAddress().IsMatch(id)) mac ??= id;
                else serial ??= id;
            }
            // A network address in the serial column (an order lists either) is taken as one.
            if (serial is not null && mac is null && MacAddress().IsMatch(serial)) (mac, serial) = (serial, null);
            var cleanSerial = Store.CleanSerial(serial);
            var cleanMac = Store.CleanMac(mac);
            var name = Cell("name")?.ToUpperInvariant();
            var groupText = Cell("group");
            var imageText = Cell("image");
            var replacesText = Cell("replaces");
            string? problem = null;
            long? groupId = r.GroupId;
            Guid? imageId = r.ImageId;
            Guid? replaces = null;
            if (cleanSerial is null && cleanMac is null) problem = mac is not null ? $"{mac} isn't a network address." : "No serial number or network address.";
            else if (cleanSerial is { Length: > 64 }) problem = "That serial number is too long.";
            else if (name is not null && (!ComputerName().IsMatch(name) || name.All(char.IsDigit))) problem = $"{name} isn't a PC name: 1 to 15 letters, digits or dashes.";
            else if (groupText is not null && !TryFind(groups, groupText, g => g.Name, g => g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var group))
                problem = $"There's no group called {groupText}.";
            else if (imageText is not null && !TryFind(images, imageText, i => i.Name, i => i.Id.ToString(), out var image))
                problem = $"There's no image called {imageText}.";
            else if (replacesText is not null && !TryFind(devices, replacesText, d => d.DisplayName ?? d.Hostname, d => d.Hostname, out var old))
                problem = $"There's no enrolled PC called {replacesText} to replace.";
            else
            {
                if (groupText is not null) groupId = groups.First(g => Matches(groupText, g.Name, g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))).Id;
                if (imageText is not null) imageId = images.First(i => Matches(imageText, i.Name, i.Id.ToString())).Id;
                if (replacesText is not null) replaces = devices.First(d => Matches(replacesText, d.DisplayName ?? d.Hostname, d.Hostname)).Id;
                var keys = new[] { cleanSerial is null ? null : "s:" + cleanSerial, cleanMac is null ? null : "m:" + cleanMac }.OfType<string>().ToList();
                if (keys.FirstOrDefault(seen.ContainsKey) is { } twice) problem = $"Listed twice (line {seen[twice]} too).";
                else if (existing.FirstOrDefault(p => (cleanSerial is not null && p.Serial == cleanSerial) || (cleanMac is not null && p.Mac == cleanMac)) is { } twin)
                    problem = $"Already pre-staged{(twin.Name is null ? "" : $" as {twin.Name}")}.";
                foreach (var k in keys) seen.TryAdd(k, line);
            }
            var pc = problem is null
                ? new PrestagedPc(Guid.NewGuid(), cleanSerial, cleanMac, name, groupId, imageId, Clip(Cell("note") ?? r.Note?.Trim(), 200), store.Time.GetUtcNow(), null, null, replaces)
                : null;
            rows.Add((line, pc, cleanSerial ?? serial, cleanMac ?? mac, name, groupId is { } gid ? groups.FirstOrDefault(g => g.Id == gid)?.Name : groupText,
                imageId is { } iid ? images.FirstOrDefault(i => i.Id == iid)?.Name : imageText, replacesText, problem));
        }

        var bad = rows.Count(x => x.Problem is not null);
        var added = 0;
        if (!r.Preview)
        {
            if (bad > 0 && !r.SkipBad)
                return AgentEndpoints.Error(400, "rows", $"{bad} of {rows.Count} rows have problems. Fix them, or add only the rows without problems.");
            foreach (var row in rows.Where(x => x.Pc is not null)) { store.SavePrestaged(row.Pc!); added++; }
            if (added > 0) store.Audit(AdminEndpoints.Actor, "imaging.prestaged_imported", $"{added} PCs", bad > 0 ? $"{bad} rows with problems left out" : null);
        }
        return Results.Ok(new
        {
            added,
            good = rows.Count - bad,
            bad,
            rows = rows.Select(x => new { x.Line, x.Serial, mac = x.Mac, x.Name, x.Group, x.Image, x.Replaces, x.Problem }),
        });
    }

    private static bool Matches(string text, params string?[] values) => values.Any(v => string.Equals(v, text.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool TryFind<T>(IEnumerable<T> items, string text, Func<T, string?> name, Func<T, string?> id, out T? found)
    {
        found = items.FirstOrDefault(x => Matches(text, name(x), id(x)));
        return found is not null;
    }

    /// <summary>One CSV row's cells: separated by commas (or tabs, or semicolons), with "quoted" cells as spreadsheets write them.</summary>
    internal static List<string> CsvCells(string line, char separator)
    {
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"' && cell.Length == 0) quoted = true;
            else if (ch == separator) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    [GeneratedRegex(@"^([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$")]
    private static partial Regex MacAddress();

    internal static ImageSecrets ReadSecrets(Store store, IDataProtectionProvider dp, Guid imageId)
    {
        if (store.GetImageSecrets(imageId) is not { } sealedSecrets) return new ImageSecrets();
        try
        {
            return JsonSerializer.Deserialize(dp.CreateProtector(SecretsPurpose).Unprotect(sealedSecrets), ImagingJson.Default.ImageSecrets) ?? new ImageSecrets();
        }
        catch (System.Security.Cryptography.CryptographicException) { return new ImageSecrets(); }
    }

    private static string? CheckSettings(ImageSettings s, Store store)
    {
        if (s.EnableFeatures is { } on && (on.Count > 50 || on.Any(f => !ImageRules.IsFeatureName(f)))) return "A Windows feature name to turn on isn't valid.";
        if (s.EnableFeatures?.Intersect(s.DisableFeatures, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } both) return $"{both} is both turned on and off.";
        var library = store.ListImagingFiles().ToDictionary(f => f.Id);
        if (s.Files is { } copies)
        {
            if (copies.Count > 50) return "Copy at most 50 files into an image.";
            if (copies.Any(c => !library.ContainsKey(c.FileId))) return "A file to copy in has been deleted.";
            if (copies.FirstOrDefault(c => !ImageRules.IsImageFolder(c.Folder)) is { } bad)
                return $"\"{bad.Folder}\" isn't a folder files can go to. Write it without the drive, like ProgramData\\Contoso (not Windows\\System32).";
        }
        if (s.Look is { } look)
        {
            if ((look.StartPins?.Count ?? 0) > 40 || (look.TaskbarPins?.Count ?? 0) > 20) return "That's too many pins.";
            if ((look.StartPins ?? []).Concat(look.TaskbarPins ?? []).FirstOrDefault(p => !ImageLayout.IsPin(p)) is { } pin)
                return $"\"{pin}\" isn't a pin: use an app ID like Microsoft.WindowsCalculator_8wekyb3d8bbwe!App or a shortcut like %ALLUSERSPROFILE%\\Microsoft\\Windows\\Start Menu\\Programs\\App.lnk.";
            if (look.Browser is { } browser && !ImageLayout.BrowserIds.Contains(browser)) return "Choose the web browser from the list.";
            if (look.PdfApp is { } pdf && !ImageLayout.PdfIds.Contains(pdf)) return "Choose the PDF app from the list.";
            if (look.MediaApp is not (null or "vlc")) return "Choose the music and video app from the list.";
            if (look.DesktopLinks is { } links)
            {
                if (links.Count > 20) return "Add at most 20 website shortcuts.";
                foreach (var link in links)
                    if (link.Name.Trim().Length is 0 or > 60 || link.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || link.Name.IndexOfAny(['<', '>', ':', '"', '|', '?', '*', '\\', '/']) >= 0)
                        return "A shortcut name is 1 to 60 characters, without \\ / : * ? \" < > |.";
                    else if (!(Uri.TryCreate(link.Url, UriKind.Absolute, out var l) && (l.Scheme == Uri.UriSchemeHttps || l.Scheme == Uri.UriSchemeHttp)))
                        return $"The shortcut \"{link.Name}\" needs a web address starting with https://.";
            }
            if (look.DefaultAppsXml is { Length: > 100_000 }) return "The default apps list is too long.";
            if (ImageLayout.DefaultApps(look.Browser, look.PdfApp, look.DefaultAppsXml, look.MediaApp).Problem is { } appsProblem) return appsProblem;
            if (look.WallpaperFileId is { } wallpaperId && (!library.TryGetValue(wallpaperId, out var picture)
                    || !PictureTypes.Contains(Path.GetExtension(picture.FileName).ToLowerInvariant())))
                return "The wallpaper must be a .jpg, .png or .bmp from the files for images.";
            if (new[] { look.SupportName, look.SupportPhone, look.SupportHours }.Any(v => v is { Length: > 100 }) || look.SupportUrl is { Length: > 300 })
                return "Support details are at most 100 characters (the website 300).";
            if (look.SupportUrl is { Length: > 0 } url && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
                return "The support website must start with https://.";
        }
        if (s.KeepBuilds is < 0 or > 3) return "Keep 0 to 3 earlier builds.";
        if (s.Rebuild is { } rebuild)
        {
            if (rebuild.DaysAfterPatchTuesday is < 0 or > 20) return "Rebuild 0 to 20 days after Patch Tuesday.";
            if (store.ListDevices().FirstOrDefault(d => d.Id == rebuild.BuilderId && !d.Revoked) is not { } pc || !pc.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase))
                return "Choose the Windows PC that rebuilds the image each month.";
        }
        if (s.AfterSteps is { } steps)
        {
            if (steps.Count > 30) return "An image can have at most 30 after-install steps.";
            foreach (var step in steps)
            {
                if (CheckCondition(step.When) is { } badWhen) return badWhen;
                var ok = step.Kind switch
                {
                    DeployKinds.Package => Guid.TryParse(step.Ref, out var pid) && store.GetPackage(pid) is not null,
                    DeployKinds.App => PackageIds.IsValid(step.Ref),
                    DeployKinds.Script => long.TryParse(step.Ref, out var sid) && store.ListScripts().Any(x => x.Id == sid),
                    DeployKinds.Library => ScriptLibrary.Find(step.Ref ?? "") is not null,
                    DeployKinds.Capability => ImageRules.IsCapabilityName(step.Ref),
                    DeployKinds.Restart or DeployKinds.BitLocker => true,
                    _ => false,
                };
                if (!ok) return step.Kind switch
                {
                    DeployKinds.Capability => $"\"{step.Ref}\" isn't a Windows capability name (like OpenSSH.Server~~~~0.0.1.0 or Rsat.*).",
                    DeployKinds.App => string.IsNullOrWhiteSpace(step.Ref) ? "Choose the app to install, or remove that step."
                        : $"\"{step.Ref}\" isn't a winget app ID. Find IDs with \"winget search <name>\".",
                    _ => "An after-install step has nothing chosen, or uses something that has been deleted.",
                };
            }
        }
        if (s.FirstSignIn is { } signIn)
        {
            if (signIn.Count > 20) return "An image can have at most 20 first sign-in commands.";
            foreach (var c in signIn)
            {
                if (c.Name?.Trim() is not { Length: > 0 and <= 100 }) return "Give each first sign-in command a name (up to 100 characters).";
                if (string.IsNullOrWhiteSpace(c.Command) || c.Command.Length > 8000) return $"\"{c.Name}\" needs a PowerShell command (up to 8000 characters).";
                if (CheckCondition(c.When) is { } badWhen) return badWhen;
            }
        }
        if (s.Setup.Domain is { } domain)
        {
            if (!DomainName().IsMatch(domain.Name)) return "The domain is a name like corp.contoso.com.";
            if (domain.Username.Trim().Length is 0 or > 104 || domain.Username.IndexOfAny(['"', '<', '>']) >= 0) return "Give the account that joins PCs to the domain.";
            if (domain.OrganizationalUnit is { Length: > 0 } ou && (ou.Length > 500 || !ou.Contains("DC=", StringComparison.OrdinalIgnoreCase)))
                return "The OU is written like OU=Laptops,DC=corp,DC=contoso,DC=com (leave it empty for the default Computers container).";
        }
        if (s.Setup.Keyboards is { } keyboards && (keyboards.Count > 5 || keyboards.Any(k => ImageLayout.Keyboards.All(l => l.Id != k)))) return "Choose up to 5 keyboards from the list.";
        if (s.Setup.Accounts is { } accounts)
        {
            if (accounts.Count > 10) return "Add at most 10 more accounts.";
            foreach (var a in accounts)
            {
                if (!AccountName().IsMatch(a.Name) || a.Name is "Administrator" or "Guest" || a.Name.Equals(s.Setup.AdminName, StringComparison.OrdinalIgnoreCase))
                    return $"\"{a.Name}\" can't be an account name: 1 to 20 letters, digits, spaces, dots, dashes or underscores, and not the admin account's name.";
            }
            if (accounts.Select(a => a.Name.ToLowerInvariant()).Distinct().Count() != accounts.Count) return "Two accounts have the same name.";
        }
        var updates = store.ListUpdatePackages().Select(u => u.Id).ToHashSet();
        if ((s.UpdateIds ?? []).Any(u => !updates.Contains(u))) return "An update package has been deleted.";
        if (s.Setup.WifiSsid is { } ssid)
        {
            if (ssid.Trim().Length is 0 or > 32 || ssid != ssid.Trim()) return "A Wi-Fi network name is 1 to 32 characters.";
            if (s.Setup.WifiSecurity is not ("wpa2" or "wpa3" or "open")) return "Choose the Wi-Fi security: WPA2, WPA3 or open.";
        }
        if (s.RemoveApps.Count > 200 || s.RemoveApps.Any(a => !AppName().IsMatch(a))) return "An app name isn't valid.";
        if (s.RemoveApps.FirstOrDefault(ImageRules.IsProtected) is { } kept) return $"{kept} can't be removed: Windows or DeviceHaven needs it.";
        var known = ImageCatalog.Tweaks.Select(t => t.Id).ToHashSet();
        if (s.Tweaks.Any(t => !known.Contains(t))) return "Unknown setting.";
        if (s.CustomRegistry.Count > 200 || s.CustomRegistry.Any(v => !ImageRules.IsValid(v))) return "A custom registry value isn't valid (hive SOFTWARE, SYSTEM or DEFAULTUSER; type DWORD or SZ; a plain path).";
        if (s.DisableFeatures.Count > 50 || s.DisableFeatures.Any(f => !ImageRules.IsFeatureName(f))) return "A Windows feature name isn't valid.";
        var packs = store.ListDriverPacks().Select(d => d.Id).ToHashSet();
        if (s.DriverIds.Any(d => !packs.Contains(d))) return "A driver pack has been deleted.";
        var setup = s.Setup;
        if (!AccountName().IsMatch(setup.AdminName) || setup.AdminName.Equals("Administrator", StringComparison.OrdinalIgnoreCase) || setup.AdminName.Equals("Guest", StringComparison.OrdinalIgnoreCase))
            return "The admin account name must be 1 to 20 letters, digits, spaces, dots, dashes or underscores (and not Administrator or Guest).";
        if (setup.ComputerName is { Length: > 0 } pattern && ComputerNames.IsPattern(pattern))
        {
            if (ComputerNames.Check(pattern) is { } nameProblem) return nameProblem;
        }
        else if (setup.ComputerName is { Length: > 0 } pc && (!ComputerName().IsMatch(pc) || pc.All(char.IsDigit)))
            return "A computer name is 1 to 15 letters, digits or dashes, or a pattern like FAM-{serial}. Leave it empty to let Windows pick one for each PC.";
        if (!SetupOptions.IsTimeZone(setup.TimeZone)) return "Choose a time zone.";
        if (!LocaleName().IsMatch(setup.Locale)) return "The language must look like en-US.";
        if (setup.ProductKey is { Length: > 0 } key && !ProductKey().IsMatch(key)) return "A product key is five groups of five letters or digits.";
        if (setup.Enroll && !store.ListGroups().Any(g => g.Id == setup.GroupId)) return "Choose the group new PCs join.";
        if (setup.EnrollDays is < 1 or > 365) return "The enrolment code must last 1 to 365 days.";
        if (setup.DisplayLanguage is { } language && !LocaleName().IsMatch(language)) return "The display language must look like en-US.";
        if (setup.Keyboard is { } keyboard && ImageLayout.Keyboards.All(l => l.Id != keyboard)) return "Choose the main keyboard from the list.";
        if (setup.HomeLocation is { } geo && SetupOptions.HomeLocations.All(h => h.Id != geo)) return "Choose the home location from the list.";
        if (SetupOptions.PrivacyChoices.All(c => c.Id != setup.Privacy)) return "Choose how setup handles the privacy screen.";
        if (setup.AutoLogonCount is < 0 or > 9) return "Sign in by itself 0 to 9 times.";
        if (setup.Organization is { } org && (org.Trim().Length is 0 or > 80 || org.IndexOfAny(['<', '>', '"']) >= 0))
            return "The organization name is 1 to 80 characters, without < > or \".";
        if (setup.SetupCommands is { } setupCommands)
        {
            if (setupCommands.Count > 30) return "Add at most 30 setup commands.";
            if (setupCommands.FirstOrDefault(c => c.Trim().Length == 0 || c.Length > Unattend.MaxCommandLength || c.Any(char.IsControl)) is { } bad)
                return $"Each setup command is one line of 1 to {Unattend.MaxCommandLength} characters (Windows refuses longer ones). Put longer work in a script step instead. Problem: \"{(bad.Length > 60 ? bad[..60] + "…" : bad)}\"";
        }
        if (setup.FirstLogonCommands is { } logonCommands)
        {
            if (logonCommands.Count > 30) return "Add at most 30 first sign-in commands.";
            if (logonCommands.Any(c => c.Trim().Length == 0 || c.Length > Unattend.MaxFirstLogonLength || c.Any(char.IsControl)))
                return $"Each first sign-in command is one line of 1 to {Unattend.MaxFirstLogonLength} characters.";
        }
        if (setup.AnswerFile is { } own)
        {
            if (AnswerFiles.Parse(own).Problem is { } fileProblem) return fileProblem;
            if (setup.AnswerFileName is { Length: > 200 }) return "The answer file's name is too long.";
        }
        return null;
    }

    /// <summary>Each PC model in use (from inventories), matched to the packs you have and the makers' catalogs.</summary>
    internal static IReadOnlyList<DriverModelRow> ModelRows(Store store, DriverCatalogs catalogs)
    {
        var packs = store.ListDriverPacks();
        return store.ModelCounts()
            .GroupBy(m => (Maker: DriverCatalogs.VendorOf(m.Manufacturer, m.Model) ?? m.Manufacturer ?? "", Model: m.Model), x => x)
            .Select(g =>
            {
                var first = g.First();
                var vendor = DriverCatalogs.VendorOf(first.Manufacturer, first.Model);
                var mine = packs.Where(d => ImageRules.ModelMatches(first.Model, d.Models)).ToList();
                var available = catalogs.Find(first.Manufacturer, first.Model);
                var fromVendor = mine.Where(d => d.Source is not null).MaxBy(d => d.Source!.Released);
                var status = vendor == "virtual" && mine.Count == 0 ? "virtual"
                    : fromVendor is not null && available is not null && (fromVendor.Source!.Url != available.Url && available.Released > fromVendor.Source.Released) ? "newer"
                    : fromVendor is not null ? "current"
                    : mine.Count > 0 ? "own"
                    : available is not null ? "available"
                    : "none";
                return new DriverModelRow($"{first.Manufacturer}|{first.Model}", first.Manufacturer, vendor, first.Model, g.Sum(x => x.Pcs), mine.Select(d => d.Id).ToList(), available, status);
            })
            .OrderByDescending(r => r.Pcs).ThenBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static object DriverModels(Store store, DriverCatalogs catalogs, DriverFetches fetches, IReadOnlyList<string> problems) => new
    {
        catalogs = catalogs.Status().Select(c => new { vendor = c.Vendor, checkedAt = c.CheckedAt, problem = c.Problem }),
        models = ModelRows(store, catalogs),
        jobs = fetches.List(),
        problems,
    };

    private static void AllowBigBody(HttpContext http, long max)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = max + 1;
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex AppName();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,19}$")]
    private static partial Regex AccountName();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,15}$")]
    private static partial Regex ComputerName();

    [GeneratedRegex(@"^(?=.{2,253}$)([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$")]
    private static partial Regex DomainName();

    [GeneratedRegex(@"^[a-z]{2,3}-[A-Z]{2}$")]
    private static partial Regex LocaleName();

    [GeneratedRegex(@"^([A-Z0-9]{5}-){4}[A-Z0-9]{5}$")]
    private static partial Regex ProductKey();

    // ---------- The builder PC (agent) ----------

    public static void MapImagingAgent(RouteGroupBuilder agent)
    {
        OsImage? Builder(Guid id, HttpContext http, Store store) =>
            store.Authenticate(AgentEndpoints.BearerToken(http)) is { } device ? store.ImageForBuilder(id, device.Id, http.Request.Headers["X-Build-Token"]) : null;

        agent.MapGet("/imaging/{id:guid}/source", (Guid id, HttpContext http, Store store, ImagingFiles files) =>
        {
            if (Builder(id, http, store) is not { } image || store.GetSource(image.SourceId) is not { } source) return Results.NotFound();
            if (source.CapturedFrom is not null)
                return File.Exists(files.CapturedPath(source.Id)) ? Results.File(files.CapturedPath(source.Id), "application/octet-stream", "install.wim", enableRangeProcessing: true) : Results.NotFound();
            var media = new WindowsMedia(files.SourcePath(source.Id));
            var stream = new OwningStream(media.Open(source.InstallPath), media);
            return Results.Stream(stream, "application/octet-stream", Path.GetFileName(source.InstallPath.Replace('\\', '/')), enableRangeProcessing: true);
        });

        agent.MapGet("/imaging/{id:guid}/drivers/{driverId:guid}", (Guid id, Guid driverId, HttpContext http, Store store, ImagingFiles files) =>
            Builder(id, http, store) is { } image && image.Settings.DriverIds.Contains(driverId) && File.Exists(files.DriverPath(driverId))
                ? Results.File(files.DriverPath(driverId), "application/zip", enableRangeProcessing: true)
                : Results.NotFound());

        agent.MapGet("/imaging/{id:guid}/files/{fileId:guid}", (Guid id, Guid fileId, HttpContext http, Store store, ImagingFiles files) =>
            Builder(id, http, store) is { } image && UsesFile(image.Settings, fileId) && File.Exists(files.FilePath(fileId))
                ? Results.File(files.FilePath(fileId), "application/octet-stream", enableRangeProcessing: true)
                : Results.NotFound());

        agent.MapGet("/imaging/{id:guid}/sxs", (Guid id, HttpContext http, Store store, ImagingFiles files) =>
            Builder(id, http, store) is not null && File.Exists(files.SxsPath(id))
                ? Results.File(files.SxsPath(id), "application/zip", enableRangeProcessing: true)
                : Results.NotFound());

        agent.MapGet("/imaging/{id:guid}/updates/{updateId:guid}", (Guid id, Guid updateId, HttpContext http, Store store, ImagingFiles files) =>
            Builder(id, http, store) is { } image && image.Settings.UpdateIds?.Contains(updateId) == true
                && store.ListUpdatePackages().FirstOrDefault(u => u.Id == updateId) is { } update && File.Exists(files.UpdatePath(updateId, update.FileName))
                ? Results.File(files.UpdatePath(updateId, update.FileName), "application/octet-stream", enableRangeProcessing: true)
                : Results.NotFound());

        agent.MapGet("/imaging/{id:guid}/boot/{part}", (Guid id, string part, HttpContext http, Store store, ImagingFiles files, BootHelper helper) =>
        {
            if (Builder(id, http, store) is not { } image || store.GetSource(image.SourceId) is not { } source) return Results.NotFound();
            if (part == "helper") return helper.Current is null ? Results.NotFound() : Results.File(helper.FilePath, "application/octet-stream", BootHelper.FileName);
            var path = part switch { "boot.wim" => WindowsMedia.BootWim, "bcd" => WindowsMedia.EfiBcd, _ => null };
            if (path is null) return Results.NotFound();
            var media = new WindowsMedia(files.SourcePath(source.Id));
            if (!media.Exists(path)) { media.Dispose(); return Results.NotFound(); }
            return Results.Stream(new OwningStream(media.Open(path), media), "application/octet-stream", part, enableRangeProcessing: true);
        });

        agent.MapGet("/imaging/{id:guid}/agent", (Guid id, HttpContext http, Store store, AgentPackage package) =>
            Builder(id, http, store) is not null && package.Current is not null
                ? Results.File(package.FilePath, "application/x-msi", AgentPackage.FileName)
                : Results.NotFound());

        // A PC fetching a maker's driver pack: how it's going, then the ZIP. The job's own token is the only key.
        agent.MapPost("/imaging/driver-jobs/{id:guid}/progress", (Guid id, DriverFetchProgress p, HttpContext http, DriverFetches fetches) =>
            fetches.Progress(id, http.Request.Headers["X-Job-Token"], p) ? Results.NoContent() : Results.NotFound());

        agent.MapPut("/imaging/driver-jobs/{id:guid}/pack", async (Guid id, HttpContext http, ImagingFiles files, DriverFetches fetches) =>
        {
            if (http.Request.ContentLength is { } length && length + (1L << 30) > files.FreeBytes())
                return AgentEndpoints.Error(507, "disk_full", "The server is out of space.");
            AllowBigBody(http, DriverFetches.MaxBytes);
            var (pack, status, error) = await fetches.ReceiveAsync(id, http.Request.Headers["X-Job-Token"], http.Request.Body, http.RequestAborted);
            return pack is not null ? Results.Ok(new { pack.Id, pack.Name }) : status == 404 ? Results.NotFound() : AgentEndpoints.Error(status, "bad_file", error ?? "Not kept.");
        });

        agent.MapPost("/imaging/{id:guid}/progress", (Guid id, ImageProgress progress, HttpContext http, Store store) =>
        {
            if (Builder(id, http, store) is null) return Results.NotFound();
            store.SetImageProgress(id, progress.Step, progress.Percent, progress.Log);
            return Results.NoContent();
        });

        agent.MapPut("/imaging/{id:guid}/output/{name}", async (Guid id, string name, HttpContext http, Store store, ImagingFiles files) =>
        {
            if (Builder(id, http, store) is null) return Results.NotFound();
            if (!ImageRules.IsOutputName(name)) return AgentEndpoints.Error(400, "name", "Not an image file name.");
            if (http.Request.ContentLength is { } length && length + (1L << 30) > files.FreeBytes())
                return AgentEndpoints.Error(507, "disk_full", "The server is out of space.");
            AllowBigBody(http, ImageRules.MaxOutputBytes);
            var path = Path.Combine(files.IncomingDir(id), name);
            var (sha, size, problem) = await ImagingFiles.ReceiveAsync(http.Request.Body, path, ImageRules.MaxOutputBytes, http.RequestAborted);
            if (problem is not null) return AgentEndpoints.Error(400, "bad_file", problem);
            await File.WriteAllTextAsync(path + ".sha256", $"{sha} {size}", http.RequestAborted);
            return Results.Ok(new ImageOutputFile(name, size, sha!));
        });

        agent.MapPost("/imaging/{id:guid}/done", (Guid id, ImageBuildDone done, HttpContext http, Store store, ImagingFiles files) =>
        {
            if (Builder(id, http, store) is not { } image) return Results.NotFound();
            var inspectOnly = image.Status == "inspecting";
            if (!done.Success)
            {
                files.ClearIncoming(id);
                store.FinishImageBuild(id, false, done.Message, null, null, inspectOnly);
                store.Audit($"builder", "imaging.build_failed", image.Name, done.Message);
                return Results.NoContent();
            }
            if (inspectOnly)
            {
                store.FinishImageBuild(id, true, done.Message, null, done.Inspection, true);
                return Results.NoContent();
            }
            // Every file must have arrived exactly as the PC built it.
            var received = new List<ImageOutputFile>();
            foreach (var f in done.Files)
            {
                var side = Path.Combine(files.IncomingDir(id), f.Name + ".sha256");
                var parts = ImageRules.IsOutputName(f.Name) && File.Exists(side) ? File.ReadAllText(side).Split(' ') : [];
                if (parts.Length != 2 || !string.Equals(parts[0], f.Sha256, StringComparison.OrdinalIgnoreCase) || parts[1] != f.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture))
                {
                    files.ClearIncoming(id);
                    store.FinishImageBuild(id, false, $"{f.Name} didn't arrive intact. Build it again.", null, null, false);
                    return Results.NoContent();
                }
                received.Add(new ImageOutputFile(f.Name, f.SizeBytes, f.Sha256.ToLowerInvariant()));
            }
            if (!received.Any(f => f.Name is "install.wim" or "install.swm"))
            {
                files.ClearIncoming(id);
                store.FinishImageBuild(id, false, "The PC didn't send the image.", null, null, false);
                return Results.NoContent();
            }
            foreach (var side in Directory.GetFiles(files.IncomingDir(id), "*.sha256")) ImagingFiles.Delete(side);
            // The build in use is kept as an earlier version (as many as the image keeps), to go back to.
            var keep = Math.Clamp(image.Settings.KeepBuilds, 0, 3);
            var keepCurrent = keep > 0 && image.BuiltVersion > 0 && Directory.Exists(files.BuiltDir(id));
            files.Promote(id, keepCurrent ? image.ActiveVersion : null);
            if (keepCurrent) store.AddImageVersion(image);
            foreach (var old in store.ListImageVersions(id).Skip(keep))
            {
                files.DeleteVersion(id, old.Version);
                store.DeleteImageVersion(id, old.Version);
            }
            store.FinishImageBuild(id, true, done.Message, received, done.Inspection, false);
            store.Audit("builder", "imaging.built", image.Name, $"{received.Sum(f => f.SizeBytes) / (1024 * 1024):N0} MB in {received.Count} file(s)");
            return Results.NoContent();
        });
    }

    /// <summary>A stream that also closes the ISO it was read from.</summary>
    private sealed class OwningStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
