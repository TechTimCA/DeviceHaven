using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>A Windows installation ISO you uploaded.</summary>
public sealed record WindowsSource(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, string InstallPath, long InstallSize,
    string InstallSha256, IReadOnlyList<WindowsEdition> Editions, DateTimeOffset AddedAt, string AddedBy, SourceBoot? Boot = null);

/// <summary>The ISO's network boot pieces: Windows PE (boot.wim) and its UEFI boot configuration.</summary>
public sealed record SourceBoot(long BootWimSize, string BootWimSha256, int BootIndex, long BcdSize, string BcdSha256);

/// <summary>A ZIP of driver folders (.inf files) to add to images.</summary>
public sealed record DriverPack(Guid Id, string Name, string FileName, long SizeBytes, string Sha256, DateTimeOffset AddedAt, string AddedBy);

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
    int EnrollDays = 30);

/// <summary>Everything that goes into an image.</summary>
public sealed record ImageSettings(
    IReadOnlyList<string> RemoveApps,
    IReadOnlyList<string> Tweaks,
    IReadOnlyList<RegistryValue> CustomRegistry,
    IReadOnlyList<string> DisableFeatures,
    IReadOnlyList<Guid> DriverIds,
    ImageSetup Setup)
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
    DateTimeOffset UpdatedAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ImageSettings))]
[JsonSerializable(typeof(SourceBoot))]
[JsonSerializable(typeof(List<WindowsEdition>))]
[JsonSerializable(typeof(List<ImageOutputFile>))]
[JsonSerializable(typeof(ImageInspection))]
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
        Execute("INSERT INTO imaging_drivers (id, name, file_name, size, sha256, added_at, added_by) VALUES ($id, $name, $file, $size, $sha, $now, $by)",
            ("$id", d.Id.ToString()), ("$name", Clip(d.Name, 100)), ("$file", Clip(d.FileName, 260)), ("$size", d.SizeBytes), ("$sha", d.Sha256), ("$now", Now), ("$by", Clip(d.AddedBy, 128)));

    public IReadOnlyList<DriverPack> ListDriverPacks()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, file_name, size, sha256, added_at, added_by FROM imaging_drivers ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<DriverPack>();
        while (r.Read())
            list.Add(new DriverPack(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), ParseDate(r, 5)!.Value, r.GetString(6)));
        return list;
    }

    public bool DeleteDriverPack(Guid id) => Execute("DELETE FROM imaging_drivers WHERE id = $id", ("$id", id.ToString())) == 1;

    // ---------- Images ----------

    private const string ImageColumns = """
        id, name, source_id, edition_index, edition_name, settings, admin_password IS NOT NULL, status, step, percent, message, builder_id,
        built_version, built_at, files, inspection, settings_hash, built_settings_hash, created_at, created_by, updated_at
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
                ParseDate(r, 18)!.Value, r.GetString(19), ParseDate(r, 20)!.Value));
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
                files = $f, built_settings_hash = settings_hash, token_hash = NULL, updated_at = $now
                , inspection = COALESCE($i, inspection)
            WHERE id = $id
            """, ("$id", id.ToString()), ("$m", Clip(message, 2000)),
            ("$f", JsonSerializer.Serialize((files ?? []).ToList(), ImagingJson.Default.ListImageOutputFile)),
            ("$i", inspection is null ? DBNull.Value : JsonSerializer.Serialize(inspection, ImagingJson.Default.ImageInspection)), ("$now", Now));
    }
}
