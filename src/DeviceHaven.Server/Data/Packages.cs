using System.Text.Json;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>An MSI or EXE you uploaded, with how to install and remove it.</summary>
public sealed record SoftwarePackage(
    Guid Id,
    string Name,
    string Version,
    string FileName,
    string Kind,
    string Sha256,
    long SizeBytes,
    string? InstallArgs,
    string? UninstallArgs,
    string? DetectName,
    int TimeoutMinutes,
    IReadOnlyList<long> GroupIds,
    DateTimeOffset AddedAt,
    string AddedBy,
    DateTimeOffset UpdatedAt,
    int Installed,
    int Failed,
    int Waiting);

/// <summary>Where a package stands on one PC.</summary>
public sealed record PackageDeployment(
    Guid DeviceId,
    string Hostname,
    string Action,
    string Version,
    string Status,
    string? Message,
    DateTimeOffset At,
    DateTimeOffset? CompletedAt,
    string By);

public sealed record PackageSettings(string Name, string Version, string? InstallArgs, string? UninstallArgs, string? DetectName, int TimeoutMinutes, IReadOnlyList<long> GroupIds);

public static class PackageKinds
{
    public const string Msi = "msi";
    public const string Exe = "exe";

    public static string? FromFileName(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".msi" => Msi,
        ".exe" => Exe,
        _ => null,
    };

    /// <summary>The first bytes every real MSI (an OLE compound file) or EXE ("MZ") starts with.</summary>
    public static bool LooksRight(string kind, ReadOnlySpan<byte> head) => kind switch
    {
        Msi => head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }),
        Exe => head.Length >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z',
        _ => false,
    };
}

public sealed partial class Store
{
    // ---------- Your own packages ----------

    private const string PackageColumns = """
        p.id, p.name, p.version, p.file_name, p.kind, p.sha256, p.size, p.install_args, p.uninstall_args, p.detect_name,
        p.timeout_minutes, p.added_at, p.added_by, p.updated_at,
        (SELECT group_concat(target) FROM app_assignments a WHERE a.app_key = 'package/' || p.id AND a.kind = 'group' AND a.intent = 'required'),
        (SELECT COUNT(*) FROM package_deployments x JOIN commands c ON c.id = x.command_id WHERE x.package_id = p.id AND x.action = 'install' AND x.version = p.version AND c.status = 'done'),
        (SELECT COUNT(*) FROM package_deployments x JOIN commands c ON c.id = x.command_id WHERE x.package_id = p.id AND c.status = 'failed'),
        (SELECT COUNT(*) FROM package_deployments x JOIN commands c ON c.id = x.command_id WHERE x.package_id = p.id AND c.status IN ('pending', 'sent'))
        """;

    public IReadOnlyList<SoftwarePackage> ListPackages()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PackageColumns} FROM software_packages p ORDER BY p.name COLLATE NOCASE";
        return ReadPackages(cmd);
    }

    public SoftwarePackage? GetPackage(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PackageColumns} FROM software_packages p WHERE p.id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return ReadPackages(cmd).FirstOrDefault();
    }

    private static List<SoftwarePackage> ReadPackages(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<SoftwarePackage>();
        while (r.Read())
        {
            var groups = r.IsDBNull(14) ? [] : r.GetString(14).Split(',').Select(long.Parse).Order().ToList();
            list.Add(new SoftwarePackage(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
                r.GetInt32(10), groups, ParseDate(r, 11)!.Value, r.GetString(12), ParseDate(r, 13)!.Value, r.GetInt32(15), r.GetInt32(16), r.GetInt32(17)));
        }
        return list;
    }

    public void AddPackage(Guid id, string fileName, string kind, string sha256, long size, PackageSettings settings, string actor)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO software_packages (id, name, version, file_name, kind, sha256, size, install_args, uninstall_args, detect_name, timeout_minutes, added_at, added_by, updated_at)
                VALUES ($id, $name, $version, $file, $kind, $sha, $size, $ia, $ua, $detect, $timeout, $now, $by, $now)
                """;
            AddPackageParameters(cmd, id, settings);
            cmd.Parameters.AddWithValue("$file", fileName);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.Parameters.AddWithValue("$size", size);
            cmd.Parameters.AddWithValue("$by", Clip(actor, 128));
            cmd.ExecuteNonQuery();
        }
        SetAssignments(c, tx, id, settings.GroupIds);
        tx.Commit();
    }

    public bool UpdatePackage(Guid id, PackageSettings settings)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE software_packages SET name = $name, version = $version, install_args = $ia, uninstall_args = $ua,
                    detect_name = $detect, timeout_minutes = $timeout, updated_at = $now WHERE id = $id
                """;
            AddPackageParameters(cmd, id, settings);
            if (cmd.ExecuteNonQuery() != 1) return false;
        }
        SetAssignments(c, tx, id, settings.GroupIds);
        tx.Commit();
        return true;
    }

    /// <summary>A new file for an existing package (a newer version). PCs it's assigned to get it at their next check-in.</summary>
    public bool ReplacePackageFile(Guid id, string fileName, string kind, string sha256, long size, string version)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE software_packages SET file_name = $file, kind = $kind, sha256 = $sha, size = $size, version = $version, updated_at = $now
            WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$file", fileName);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$sha", sha256);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$now", Now);
        return cmd.ExecuteNonQuery() == 1;
    }

    public bool DeletePackage(Guid id) =>
        Execute("""
            DELETE FROM package_assignments WHERE package_id = $id;
            DELETE FROM app_assignments WHERE app_key = 'package/' || $id;
            DELETE FROM package_deployments WHERE package_id = $id;
            DELETE FROM software_packages WHERE id = $id
            """, ("$id", id.ToString())) > 0;

    private void AddPackageParameters(SqliteCommand cmd, Guid id, PackageSettings s)
    {
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$name", Clip(s.Name, 100));
        cmd.Parameters.AddWithValue("$version", Clip(s.Version, 50));
        cmd.Parameters.AddWithValue("$ia", s.InstallArgs is null ? DBNull.Value : Clip(s.InstallArgs, 1000));
        cmd.Parameters.AddWithValue("$ua", s.UninstallArgs is null ? DBNull.Value : Clip(s.UninstallArgs, 1000));
        cmd.Parameters.AddWithValue("$detect", s.DetectName is null ? DBNull.Value : Clip(s.DetectName, 200));
        cmd.Parameters.AddWithValue("$timeout", Math.Clamp(s.TimeoutMinutes, 5, 240));
        cmd.Parameters.AddWithValue("$now", Now);
    }

    /// <summary>The package's groups as Required assignments (the package settings' "Installs on its own in"). Its other assignments stay.</summary>
    private void SetAssignments(SqliteConnection c, SqliteTransaction tx, Guid id, IReadOnlyList<long> groupIds)
    {
        using (var clear = c.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM app_assignments WHERE app_key = $k AND kind = 'group' AND intent = 'required'";
            clear.Parameters.AddWithValue("$k", PackageKey(id));
            clear.ExecuteNonQuery();
        }
        foreach (var group in groupIds.Distinct().Take(100))
        {
            using var add = c.CreateCommand();
            add.Transaction = tx;
            add.CommandText = """
                INSERT INTO app_assignments (app_key, kind, target, intent, added_at, added_by)
                SELECT $k, 'group', CAST(id AS TEXT), 'required', $now, 'package settings' FROM device_groups WHERE id = $g
                ON CONFLICT (app_key, kind, target) DO UPDATE SET intent = 'required'
                """;
            add.Parameters.AddWithValue("$k", PackageKey(id));
            add.Parameters.AddWithValue("$g", group);
            add.Parameters.AddWithValue("$now", Now);
            add.ExecuteNonQuery();
        }
    }

    /// <summary>Sends the package to each PC (install or remove) and records it. Returns how many PCs got a job.</summary>
    public int QueuePackageJob(SoftwarePackage package, bool install, IReadOnlyList<Guid> deviceIds, string actor, DateTimeOffset? expiresAt = null)
    {
        var payload = JsonSerializer.Serialize(ToPayload(package), ProtocolJson.Default.PackagePayload);
        var kind = install ? CommandKinds.InstallPackage : CommandKinds.UninstallPackage;
        var count = 0;
        foreach (var device in OnlyWindows(deviceIds))
        {
            var commandId = CreateCommand(device, kind, payload, actor, expiresAt: expiresAt);
            RecordDeployment(package, device, install ? "install" : "uninstall", commandId);
            count++;
        }
        return count;
    }

    /// <summary>Sends the package to one PC and records it, returning the job.</summary>
    public Guid QueuePackageFor(SoftwarePackage package, Guid deviceId, string actor)
    {
        var commandId = CreateCommand(deviceId, CommandKinds.InstallPackage, JsonSerializer.Serialize(ToPayload(package), ProtocolJson.Default.PackagePayload), actor);
        RecordDeployment(package, deviceId, "install", commandId);
        return commandId;
    }

    private void RecordDeployment(SoftwarePackage package, Guid deviceId, string action, Guid commandId) =>
        Execute("""
            INSERT INTO package_deployments (package_id, device_id, action, version, command_id, at)
            VALUES ($p, $d, $a, $v, $c, $now)
            ON CONFLICT (package_id, device_id) DO UPDATE SET action = $a, version = $v, command_id = $c, at = $now
            """, ("$p", package.Id.ToString()), ("$d", deviceId.ToString()), ("$a", action), ("$v", package.Version), ("$c", commandId.ToString()), ("$now", Now));

    public IReadOnlyList<PackageDeployment> ListDeployments(Guid packageId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT x.device_id, d.hostname, x.action, x.version, c.status, c.result, x.at, c.completed_at, c.created_by
            FROM package_deployments x
            JOIN devices d ON d.id = x.device_id
            JOIN commands c ON c.id = x.command_id
            WHERE x.package_id = $p ORDER BY d.hostname COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$p", packageId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<PackageDeployment>();
        while (r.Read())
            list.Add(new PackageDeployment(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), ParseDate(r, 6)!.Value, ParseDate(r, 7), r.GetString(8)));
        return list;
    }

    /// <summary>Only PCs that were sent this package may download it.</summary>
    public bool PackageSentTo(Guid packageId, Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM package_deployments WHERE package_id = $p AND device_id = $d";
        cmd.Parameters.AddWithValue("$p", packageId.ToString());
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    public static PackagePayload ToPayload(SoftwarePackage p) =>
        new(p.Id, p.Name, p.Version, p.FileName, p.Kind, p.Sha256, p.SizeBytes, p.InstallArgs, p.UninstallArgs, p.DetectName, p.TimeoutMinutes);
}
