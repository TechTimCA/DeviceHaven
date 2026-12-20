using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>A Windows installation ISO you uploaded.</summary>
public sealed record WindowsSource(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, string InstallPath, long InstallSize,
    string InstallSha256, IReadOnlyList<WindowsEdition> Editions, DateTimeOffset AddedAt, string AddedBy, SourceBoot? Boot = null)
{
    public const string CapturedPrefix = "captured:";

    /// <summary>For Windows captured from a reference PC: the ISO whose boot files it uses.</summary>
    public Guid? CapturedFrom => InstallPath.StartsWith(CapturedPrefix, StringComparison.Ordinal) && Guid.TryParse(InstallPath[CapturedPrefix.Length..], out var iso) ? iso : null;
}

/// <summary>The ISO's network boot pieces: Windows PE (boot.wim) and its UEFI boot configuration.</summary>
public sealed record SourceBoot(long BootWimSize, string BootWimSha256, int BootIndex, long BcdSize, string BcdSha256);

/// <summary>A Windows update package (.msu or .cab) to add to images.</summary>
public sealed record UpdatePackage(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, DateTimeOffset AddedAt, string AddedBy);

/// <summary>Passwords an image needs, kept encrypted apart from its settings.</summary>
public sealed record ImageSecrets(string? WifiPassword = null, IReadOnlyDictionary<string, string>? AccountPasswords = null, string? DomainPassword = null);

/// <summary>A file to put into images: a wallpaper, or anything copied into a folder (ZIPs are unpacked there).</summary>
public sealed record ImagingFile(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, DateTimeOffset AddedAt, string AddedBy);

/// <summary>Another local account made on each PC (its password is kept with the image's other passwords).</summary>
public sealed record ImageAccount(string Name, bool Admin = false);

/// <summary>A library file copied into a folder on the PC's Windows drive, such as ProgramData\Contoso.</summary>
public sealed record ImageFileCopy(Guid FileId, string Folder);

/// <summary>How Windows looks and what it opens things with, for every new user.</summary>
public sealed record ImageLook(
    IReadOnlyList<string>? StartPins = null,      // catalog ids, or your own app IDs and shortcut paths
    IReadOnlyList<string>? TaskbarPins = null,
    string? Browser = null,                       // edge, chrome, firefox
    string? PdfApp = null,                        // edge, acrobat
    string? DefaultAppsXml = null,                // from Dism /Online /Export-DefaultAppAssociations
    Guid? WallpaperFileId = null,
    string? SupportName = null,                   // shown in Settings, System, About
    string? SupportPhone = null,
    string? SupportUrl = null,
    string? SupportHours = null,
    string? MediaApp = null,                      // vlc: videos and music open in VLC
    IReadOnlyList<DesktopLink>? DesktopLinks = null,
    ImageTheme? Theme = null);

/// <summary>Colours for every new user: light or dark, transparency, and the accent colour on Start, the taskbar and title bars.</summary>
public sealed record ImageTheme(
    string? Windows = null,          // light or dark: Start, the taskbar and the action centre; null: Windows' default
    string? Apps = null,             // light or dark: apps and File Explorer
    bool? Transparency = null,       // see-through Start, taskbar and windows
    bool AccentOnTaskbar = false,    // the accent colour on Start and the taskbar (needs dark Windows mode)
    bool AccentOnTitleBars = false); // the accent colour on window title bars and borders

/// <summary>A shortcut to a website on everyone's desktop.</summary>
public sealed record DesktopLink(string Name, string Url);

/// <summary>A ZIP of driver folders (.inf files) to add to images.</summary>
public sealed record DriverPack(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, DateTimeOffset AddedAt, string AddedBy,
    IReadOnlyList<string>? Models = null,   // PC models it's for: added at install time to matching PCs only
    DriverSource? Source = null);           // null: uploaded by someone

/// <summary>The PC maker's pack DeviceHaven fetched: which one, so a newer one can be spotted.</summary>
public sealed record DriverSource(string Vendor, string Model, string Version, DateTimeOffset Released, string Url, string? Os);

/// <summary>How a PC installed from the image sets itself up, with nobody pressing anything.</summary>
public sealed record ImageSetup(
    bool EraseDisk = true,
    string AdminName = "Admin",
    string? ComputerName = null,          // null: Windows picks DESKTOP-XXXXXXX
    string TimeZone = "Mountain Standard Time",
    string Locale = "en-US",
    string? ProductKey = null,            // null: the edition's generic install key (activates from the PC's own licence)
    bool Enroll = true,
    long GroupId = 1,
    int EnrollDays = 30,
    string? WifiSsid = null,              // a Wi-Fi network new PCs join, so laptops with no cable can enrol
    string WifiSecurity = "wpa2",
    bool WifiHidden = false,
    IReadOnlyList<string>? Keyboards = null,     // extra keyboard layouts, as LCID:KLID
    IReadOnlyList<ImageAccount>? Accounts = null,
    DomainJoin? Domain = null,
    string? DisplayLanguage = null,       // Windows' own language (must be in the ISO); null: the same as Locale
    string? Keyboard = null,              // the main keyboard, as LCID:KLID; null: the region's usual one
    int? HomeLocation = null,             // GeoID: the country the Store, news and weather use
    string Privacy = "off",               // the privacy screen: off, recommended or ask
    bool ShowAccountScreens = false,      // let the person at the PC sign in with a work or Microsoft account
    bool ShowNetworkScreen = false,       // let the person at the PC pick a Wi-Fi network during setup
    int AutoLogonCount = 0,               // sign in as the admin this many times by itself (0 to 9)
    bool PasswordsNeverExpire = false,    // local account passwords never expire
    string? Organization = null,          // Registered organization (Settings, System, About)
    IReadOnlyList<string>? SetupCommands = null,       // run as SYSTEM while Windows sets itself up, before anyone signs in
    IReadOnlyList<string>? FirstLogonCommands = null,  // run when someone first signs in, as that person
    string? AnswerFile = null,            // your own answer file, used in place of the one made from these settings
    string? AnswerFileName = null);

/// <summary>Build the image again every month, a few days after Microsoft's Patch Tuesday, on this PC.</summary>
public sealed record ImageRebuild(Guid BuilderId, int DaysAfterPatchTuesday = 2);

/// <summary>PCs an image's build installed (0 when the build wasn't recorded), and the newest of them.</summary>
public sealed record ImageUsage(Guid ImageId, int Version, int Pcs, DateTimeOffset? LastAt);

/// <summary>An earlier build of an image, kept so you can go back to it.</summary>
public sealed record ImageVersion(Guid ImageId, int Version, DateTimeOffset BuiltAt, string? Message, IReadOnlyList<ImageOutputFile> Files, int BuiltFeatures);

/// <summary>Join an Active Directory domain during setup. The account's password is kept with the image's other passwords.</summary>
public sealed record DomainJoin(string Name, string Username, string? OrganizationalUnit = null);

/// <summary>Everything that goes into an image.</summary>
public sealed record ImageSettings(
    IReadOnlyList<string> RemoveApps,
    IReadOnlyList<string> Tweaks,
    IReadOnlyList<RegistryValue> CustomRegistry,
    IReadOnlyList<string> DisableFeatures,
    IReadOnlyList<Guid> DriverIds,
    ImageSetup Setup,
    IReadOnlyList<Guid>? UpdateIds = null,
    bool LatestUpdate = false,
    IReadOnlyList<string>? EnableFeatures = null,
    ImageLook? Look = null,
    IReadOnlyList<ImageFileCopy>? Files = null,
    bool ModelDrivers = false,                   // add driver packs for the PC's model as it installs
    IReadOnlyList<DeployStep>? AfterSteps = null,
    int KeepBuilds = 1,                          // earlier builds kept, to go back to
    ImageRebuild? Rebuild = null,
    IReadOnlyList<SignInCommand>? FirstSignIn = null)   // once for each person, as them, at their first sign-in
{
    public static ImageSettings Default => new(
        ImageCatalog.Apps.Where(a => a.SuggestRemoving).Select(a => a.Name).ToList(),
        ["no-suggested-apps", "min-telemetry", "no-ad-id", "no-tailored", "no-web-search", "no-finish-setup", "file-extensions"],
        [], [], [], new ImageSetup());
}

public sealed record OsImage(
    Guid Id,
    string Name,
    Guid SourceId,
    int EditionIndex,
    string EditionName,
    ImageSettings Settings,
    bool HasAdminPassword,
    string Status,              // draft, building, inspecting, ready, failed
    string? Step,
    int Percent,
    string? Message,
    Guid? BuilderId,
    int BuiltVersion,
    DateTimeOffset? BuiltAt,
    IReadOnlyList<ImageOutputFile> Files,
    ImageInspection? Inspection,
    bool SettingsChangedSinceBuild,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt,
    int BuiltFeatures = 0,
    int ActiveVersion = 0,                 // the build in use: the newest, unless you went back to an earlier one
    DateTimeOffset? RebuildTriedAt = null);

/// <summary>What builds of this server's version put into an image, so older builds can be told apart.</summary>
public static class ImageFeatures
{
    /// <summary>The USB drive starts DeviceHaven's installer (disk chosen at the PC) instead of Windows Setup.</summary>
    public const int UsbInstaller = 1;
    public const int Current = UsbInstaller;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImageSettings))]
[JsonSerializable(typeof(SourceBoot))]
[JsonSerializable(typeof(List<WindowsEdition>))]
[JsonSerializable(typeof(List<ImageOutputFile>))]
[JsonSerializable(typeof(ImageInspection))]
[JsonSerializable(typeof(ImageSecrets))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(DriverSource))]
internal sealed partial class ImagingJson : JsonSerializerContext;

public sealed partial class Store
{
    // ---------- Windows sources ----------

    public void AddSource(WindowsSource s) =>
        Execute("""
            INSERT INTO imaging_sources (id, name, file_name, size, sha256, install_path, install_size, install_sha256, editions, boot, added_at, added_by)
            VALUES ($id, $name, $file, $size, $sha, $path, $isize, $isha, $editions, $boot, $now, $by)
            """,
            ("$boot", s.Boot is null ? DBNull.Value : JsonSerializer.Serialize(s.Boot, ImagingJson.Default.SourceBoot)),
            ("$id", s.Id.ToString()), ("$name", Clip(s.Name, 100)), ("$file", Clip(s.FileName, 260)), ("$size", s.SizeBytes), ("$sha", s.Sha256),
            ("$path", s.InstallPath), ("$isize", s.InstallSize), ("$isha", s.InstallSha256),
            ("$editions", JsonSerializer.Serialize(s.Editions.ToList(), ImagingJson.Default.ListWindowsEdition)), ("$now", Now), ("$by", Clip(s.AddedBy, 128)));

    public void SetSourceBoot(Guid id, SourceBoot boot) =>
        Execute("UPDATE imaging_sources SET boot = $boot WHERE id = $id",
            ("$id", id.ToString()), ("$boot", JsonSerializer.Serialize(boot, ImagingJson.Default.SourceBoot)));

    public IReadOnlyList<WindowsSource> ListSources()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, file_name, size, sha256, install_path, install_size, install_sha256, editions, added_at, added_by, boot FROM imaging_sources ORDER BY added_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<WindowsSource>();
        while (r.Read())
            list.Add(new WindowsSource(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetString(7),
                JsonSerializer.Deserialize(r.GetString(8), ImagingJson.Default.ListWindowsEdition)!, ParseDate(r, 9)!.Value, r.GetString(10),
                r.IsDBNull(11) ? null : JsonSerializer.Deserialize(r.GetString(11), ImagingJson.Default.SourceBoot)));
        return list;
    }

    public WindowsSource? GetSource(Guid id) => ListSources().FirstOrDefault(s => s.Id == id);

    public bool DeleteSource(Guid id) => Execute("DELETE FROM imaging_sources WHERE id = $id", ("$id", id.ToString())) == 1;

    // ---------- Driver packs ----------

    public void AddDriverPack(DriverPack d) =>
        Execute("INSERT INTO imaging_drivers (id, name, file_name, size, sha256, added_at, added_by, models, source) VALUES ($id, $name, $file, $size, $sha, $now, $by, $m, $src)",
            ("$id", d.Id.ToString()), ("$name", Clip(d.Name, 100)), ("$file", Clip(d.FileName, 260)), ("$size", d.SizeBytes), ("$sha", d.Sha256), ("$now", Now), ("$by", Clip(d.AddedBy, 128)),
            ("$m", d.Models is { Count: > 0 } ? JsonSerializer.Serialize(d.Models.ToList(), ImagingJson.Default.ListString) : DBNull.Value),
            ("$src", d.Source is null ? DBNull.Value : JsonSerializer.Serialize(d.Source, ImagingJson.Default.DriverSource)));

    public IReadOnlyList<DriverPack> ListDriverPacks()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, file_name, size, sha256, added_at, added_by, models, source FROM imaging_drivers ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<DriverPack>();
        while (r.Read())
            list.Add(new DriverPack(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), ParseDate(r, 5)!.Value, r.GetString(6),
                r.IsDBNull(7) ? null : JsonSerializer.Deserialize(r.GetString(7), ImagingJson.Default.ListString),
                r.IsDBNull(8) ? null : JsonSerializer.Deserialize(r.GetString(8), ImagingJson.Default.DriverSource)));
        return list;
    }

    public bool UpdateDriverPack(Guid id, string name, IReadOnlyList<string>? models) =>
        Execute("UPDATE imaging_drivers SET name = $n, models = $m WHERE id = $id", ("$id", id.ToString()), ("$n", Clip(name, 100)),
            ("$m", models is { Count: > 0 } ? JsonSerializer.Serialize(models.ToList(), ImagingJson.Default.ListString) : DBNull.Value)) == 1;

    /// <summary>The PC models in use (from each PC's last inventory), with how many PCs have each.</summary>
    public IReadOnlyList<(string? Manufacturer, string Model, int Pcs)> ModelCounts()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT json_extract(inventory_json, '$.manufacturer') AS maker, TRIM(json_extract(inventory_json, '$.model')) AS model, COUNT(*)
            FROM devices WHERE revoked = 0 AND inventory_json IS NOT NULL AND TRIM(COALESCE(json_extract(inventory_json, '$.model'), '')) <> ''
            GROUP BY maker, model ORDER BY COUNT(*) DESC, model COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(string?, string, int)>();
        while (r.Read()) list.Add((r.IsDBNull(0) ? null : r.GetString(0).Trim(), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    public bool DeleteDriverPack(Guid id) => Execute("DELETE FROM imaging_drivers WHERE id = $id", ("$id", id.ToString())) == 1;

    // ---------- Images ----------

    private const string ImageColumns = """
        id, name, source_id, edition_index, edition_name, settings, admin_password IS NOT NULL, status, step, percent, message, builder_id,
        built_version, built_at, files, inspection, settings_hash, built_settings_hash, created_at, created_by, updated_at, built_features,
        active_version, rebuild_tried_at
        """;

    public IReadOnlyList<OsImage> ListImages()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {ImageColumns} FROM os_images ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<OsImage>();
        while (r.Read())
        {
            list.Add(new OsImage(Guid.Parse(r.GetString(0)), r.GetString(1), Guid.Parse(r.GetString(2)), r.GetInt32(3), r.GetString(4),
                JsonSerializer.Deserialize(r.GetString(5), ImagingJson.Default.ImageSettings)!, r.GetInt64(6) != 0, r.GetString(7),
                r.IsDBNull(8) ? null : r.GetString(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10),
                r.IsDBNull(11) ? null : Guid.Parse(r.GetString(11)), r.GetInt32(12), ParseDate(r, 13),
                r.IsDBNull(14) ? [] : JsonSerializer.Deserialize(r.GetString(14), ImagingJson.Default.ListImageOutputFile)!,
                r.IsDBNull(15) ? null : JsonSerializer.Deserialize(r.GetString(15), ImagingJson.Default.ImageInspection),
                r.GetInt32(12) > 0 && (r.IsDBNull(17) || r.GetString(16) != r.GetString(17)),
                ParseDate(r, 18)!.Value, r.GetString(19), ParseDate(r, 20)!.Value, r.IsDBNull(21) ? 0 : r.GetInt32(21),
                r.IsDBNull(22) ? r.GetInt32(12) : r.GetInt32(22), ParseDate(r, 23)));
        }
        return list;
    }

    public OsImage? GetImage(Guid id) => ListImages().FirstOrDefault(i => i.Id == id);

    /// <summary>Creates or updates an image. A null password keeps the one already saved.</summary>
    public void SaveImage(Guid id, bool isNew, string name, Guid sourceId, int editionIndex, string editionName, ImageSettings settings, byte[]? protectedPassword, string actor)
    {
        var json = JsonSerializer.Serialize(settings, ImagingJson.Default.ImageSettings);
        var hash = Security.Secrets.Hash($"{sourceId}|{editionIndex}|{json}");
        Execute(isNew
            ? """
              INSERT INTO os_images (id, name, source_id, edition_index, edition_name, settings, settings_hash, admin_password, status, percent, built_version, created_at, created_by, updated_at)
              VALUES ($id, $name, $source, $index, $edition, $settings, $hash, $pw, 'draft', 0, 0, $now, $by, $now)
              """
            : """
              UPDATE os_images SET name = $name, source_id = $source, edition_index = $index, edition_name = $edition, settings = $settings,
                  settings_hash = $hash, admin_password = COALESCE($pw, admin_password), updated_at = $now
              WHERE id = $id
              """,
            ("$id", id.ToString()), ("$name", Clip(name, 100)), ("$source", sourceId.ToString()), ("$index", editionIndex), ("$edition", Clip(editionName, 200)),
            ("$settings", json), ("$hash", hash), ("$pw", (object?)protectedPassword ?? DBNull.Value), ("$now", Now), ("$by", Clip(actor, 128)));
    }

    public byte[]? GetImageSecrets(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT secrets FROM os_images WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() as byte[];
    }

    public void SetImageSecrets(Guid id, byte[]? protectedSecrets) =>
        Execute("UPDATE os_images SET secrets = $s WHERE id = $id", ("$id", id.ToString()), ("$s", (object?)protectedSecrets ?? DBNull.Value));

    // ---------- Where images are used ----------

    /// <summary>How many PCs (not removed) each image and build installed, and when the last one did.</summary>
    public IReadOnlyList<ImageUsage> ListImageUsage()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT image_id, COALESCE(image_version, 0), COUNT(*), MAX(enrolled_at) FROM devices
            WHERE image_id IS NOT NULL AND revoked = 0 GROUP BY image_id, COALESCE(image_version, 0)
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<ImageUsage>();
        while (r.Read())
            if (Guid.TryParse(r.GetString(0), out var id)) list.Add(new ImageUsage(id, r.GetInt32(1), r.GetInt32(2), ParseDate(r, 3)));
        return list;
    }

    // ---------- Earlier builds ----------

    public void AddImageVersion(OsImage image) => Execute("""
        INSERT OR REPLACE INTO image_versions (image_id, version, built_at, message, files, built_features)
        VALUES ($i, $v, $at, $m, $f, $features)
        """, ("$i", image.Id.ToString()), ("$v", image.ActiveVersion), ("$at", (image.BuiltAt ?? image.UpdatedAt).ToString("O", CultureInfo.InvariantCulture)),
        ("$m", (object?)Clip(image.Message, 2000) ?? DBNull.Value), ("$f", JsonSerializer.Serialize(image.Files.ToList(), ImagingJson.Default.ListImageOutputFile)),
        ("$features", image.BuiltFeatures));

    public IReadOnlyList<ImageVersion> ListImageVersions(Guid imageId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT image_id, version, built_at, message, files, built_features FROM image_versions WHERE image_id = $i ORDER BY version DESC";
        cmd.Parameters.AddWithValue("$i", imageId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<ImageVersion>();
        while (r.Read())
            list.Add(new ImageVersion(Guid.Parse(r.GetString(0)), r.GetInt32(1), ParseDate(r, 2)!.Value, r.IsDBNull(3) ? null : r.GetString(3),
                JsonSerializer.Deserialize(r.GetString(4), ImagingJson.Default.ListImageOutputFile) ?? [], r.GetInt32(5)));
        return list;
    }

    public void DeleteImageVersion(Guid imageId, int version) =>
        Execute("DELETE FROM image_versions WHERE image_id = $i AND version = $v", ("$i", imageId.ToString()), ("$v", version));

    /// <summary>Makes an earlier build the one in use (its files have already been put back).</summary>
    public void UseImageVersion(ImageVersion v) => Execute("""
        UPDATE os_images SET files = $f, built_at = $at, built_features = $features, active_version = $v, message = $m, updated_at = $now WHERE id = $id
        """, ("$id", v.ImageId.ToString()), ("$f", JsonSerializer.Serialize(v.Files.ToList(), ImagingJson.Default.ListImageOutputFile)),
        ("$at", v.BuiltAt.ToString("O", CultureInfo.InvariantCulture)), ("$features", v.BuiltFeatures), ("$v", v.Version),
        ("$m", $"Back to build {v.Version} ({v.BuiltAt:yyyy-MM-dd})"), ("$now", Now));

    public void MarkRebuildTried(Guid imageId) =>
        Execute("UPDATE os_images SET rebuild_tried_at = $now WHERE id = $id", ("$id", imageId.ToString()), ("$now", Now));

    // ---------- Files for images ----------

    public void AddImagingFile(ImagingFile f) => Execute("""
        INSERT INTO imaging_files (id, name, file_name, size, sha256, added_at, added_by) VALUES ($id, $n, $f, $s, $h, $at, $by)
        """, ("$id", f.Id.ToString()), ("$n", Clip(f.Name, 100)), ("$f", Clip(f.FileName, 200)), ("$s", f.SizeBytes), ("$h", f.Sha256),
        ("$at", f.AddedAt.ToString("O", CultureInfo.InvariantCulture)), ("$by", Clip(f.AddedBy, 128)));

    public IReadOnlyList<ImagingFile> ListImagingFiles()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, file_name, size, sha256, added_at, added_by FROM imaging_files ORDER BY name";
        using var r = cmd.ExecuteReader();
        var list = new List<ImagingFile>();
        while (r.Read())
            list.Add(new ImagingFile(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), ParseDate(r, 5)!.Value, r.GetString(6)));
        return list;
    }

    public bool DeleteImagingFile(Guid id) => Execute("DELETE FROM imaging_files WHERE id = $id", ("$id", id.ToString())) == 1;

    // ---------- Update packages ----------

    public void AddUpdatePackage(UpdatePackage u) => Execute("""
        INSERT INTO imaging_updates (id, name, file_name, size, sha256, added_at, added_by) VALUES ($id, $n, $f, $s, $h, $at, $by)
        """, ("$id", u.Id.ToString()), ("$n", Clip(u.Name, 100)), ("$f", Clip(u.FileName, 200)), ("$s", u.SizeBytes), ("$h", u.Sha256),
        ("$at", u.AddedAt.ToString("O", CultureInfo.InvariantCulture)), ("$by", Clip(u.AddedBy, 128)));

    public IReadOnlyList<UpdatePackage> ListUpdatePackages()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, file_name, size, sha256, added_at, added_by FROM imaging_updates ORDER BY added_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<UpdatePackage>();
        while (r.Read())
            list.Add(new UpdatePackage(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), ParseDate(r, 5)!.Value, r.GetString(6)));
        return list;
    }

    public bool DeleteUpdatePackage(Guid id) => Execute("DELETE FROM imaging_updates WHERE id = $id", ("$id", id.ToString())) == 1;

    /// <summary>The newest Windows update Microsoft has published for a build (from the vulnerability feed), if known.</summary>
    public string? LatestWindowsUpdate(int build)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT kb FROM vuln_windows WHERE build = $b AND kb IS NOT NULL AND kb <> '' ORDER BY fixed_revision DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$b", build);
        return cmd.ExecuteScalar() is string kb ? (kb.StartsWith("KB", StringComparison.OrdinalIgnoreCase) ? kb.ToUpperInvariant() : "KB" + kb) : null;
    }

    public byte[]? GetImagePassword(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT admin_password FROM os_images WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() as byte[];
    }

    public bool DeleteImage(Guid id) => Execute("DELETE FROM os_images WHERE id = $id", ("$id", id.ToString())) == 1;

    /// <summary>Hands the image to a builder PC. Returns the one-time token the PC uses for its downloads and uploads.</summary>
    public string StartImageBuild(Guid id, Guid builderId, bool inspectOnly, Guid commandId)
    {
        var token = Security.Secrets.NewOpaqueToken();
        Execute("""
            UPDATE os_images SET status = $status, step = 'Waiting for the PC', percent = 0, message = NULL, builder_id = $builder,
                command_id = $cmd, token_hash = $token, build_started_at = $now, updated_at = $now
            WHERE id = $id
            """,
            ("$id", id.ToString()), ("$status", inspectOnly ? "inspecting" : "building"), ("$builder", builderId.ToString()),
            ("$cmd", commandId.ToString()), ("$token", Security.Secrets.Hash(token)), ("$now", Now));
        return token;
    }

    /// <summary>The image being built by this PC with this token, or null.</summary>
    public OsImage? ImageForBuilder(Guid imageId, Guid deviceId, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT token_hash FROM os_images WHERE id = $id AND builder_id = $d AND status IN ('building', 'inspecting')";
        cmd.Parameters.AddWithValue("$id", imageId.ToString());
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is string hash && Security.Secrets.HashMatches(token, hash) ? GetImage(imageId) : null;
    }

    public void SetImageProgress(Guid id, string step, int percent, string? log) =>
        Execute("UPDATE os_images SET step = $step, percent = $p, log = substr(COALESCE(log, '') || $log, -20000), updated_at = $now WHERE id = $id",
            ("$id", id.ToString()), ("$step", Clip(step, 200)), ("$p", Math.Clamp(percent, 0, 100)),
            ("$log", log is null ? "" : $"{Clip(log, 4000)}\n"), ("$now", Now));

    public string? GetImageLog(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT log FROM os_images WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>A finished build: records the new files (and moves the version on) or just the inspection.</summary>
    public void FinishImageBuild(Guid id, bool success, string message, IReadOnlyList<ImageOutputFile>? files, ImageInspection? inspection, bool inspectOnly)
    {
        if (!success)
        {
            Execute("""
                UPDATE os_images SET status = CASE WHEN built_version > 0 THEN 'ready' ELSE 'failed' END, step = 'Failed', message = $m,
                    token_hash = NULL, updated_at = $now WHERE id = $id
                """, ("$id", id.ToString()), ("$m", Clip(message, 2000)), ("$now", Now));
            return;
        }
        if (inspectOnly)
        {
            Execute("""
                UPDATE os_images SET status = CASE WHEN built_version > 0 THEN 'ready' ELSE 'draft' END, step = NULL, percent = 100, message = $m,
                    inspection = $i, token_hash = NULL, updated_at = $now WHERE id = $id
                """, ("$id", id.ToString()), ("$m", Clip(message, 2000)),
                ("$i", JsonSerializer.Serialize(inspection ?? new ImageInspection([], []), ImagingJson.Default.ImageInspection)), ("$now", Now));
            return;
        }
        Execute("""
            UPDATE os_images SET status = 'ready', step = NULL, percent = 100, message = $m, built_version = built_version + 1, built_at = $now,
                files = $f, built_settings_hash = settings_hash, token_hash = NULL, updated_at = $now, built_features = $features,
                active_version = built_version + 1
                , inspection = COALESCE($i, inspection)
            WHERE id = $id
            """, ("$id", id.ToString()), ("$m", Clip(message, 2000)),
            ("$f", JsonSerializer.Serialize((files ?? []).ToList(), ImagingJson.Default.ListImageOutputFile)),
            ("$i", inspection is null ? DBNull.Value : JsonSerializer.Serialize(inspection, ImagingJson.Default.ImageInspection)), ("$now", Now),
            ("$features", ImageFeatures.Current));
    }
}
