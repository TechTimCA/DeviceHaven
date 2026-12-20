using System.Text.Json;

namespace DeviceHaven.Server.Data;

/// <summary>
/// Where a pre-staged PC is: waiting (not started yet), approval (waiting for you at network start), installing,
/// stopped (an install of it failed or went quiet), or installed (as the device it became).
/// </summary>
public sealed record PrestagedStatus(string State, string? Detail, Guid? InstallId, Guid? DeviceId, string? DeviceName, DateTimeOffset? At);

/// <summary>A pre-staged PC with where it is, and the name of the PC it replaces.</summary>
public sealed record PrestagedView(Guid Id, string? Serial, string? Mac, string? Name, long? GroupId, Guid? ImageId, string? Note,
    DateTimeOffset CreatedAt, Guid? UsedBy, DateTimeOffset? UsedAt, Guid? Replaces, string? ReplacesName, PrestagedStatus Status);

public sealed partial class Store
{
    /// <summary>Every pre-staged PC with its live status, from the installs that match it since it was added.</summary>
    public IReadOnlyList<PrestagedView> ListPrestagedWithStatus()
    {
        var installs = new List<(Guid Id, string? Serial, HashSet<string> Macs, string Status, int Stage, string? Detail, Guid? DeviceId, string? Hostname, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, serial, macs, status, stage, detail, device_id, hostname, started_at, finished_at FROM installs ORDER BY started_at DESC LIMIT 2000";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                HashSet<string> macs = [];
                if (!r.IsDBNull(2))
                    try { macs = [.. JsonSerializer.Deserialize(r.GetString(2), InstallJson.Default.ListString) ?? []]; }
                    catch (JsonException) { }
                installs.Add((Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1), macs, r.GetString(3), r.GetInt32(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : Guid.Parse(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7),
                    ParseDate(r, 8)!.Value, ParseDate(r, 9)));
            }
        }
        var devices = ListDevices().ToDictionary(d => d.Id);
        string? NameOf(Guid? id) => id is { } d && devices.TryGetValue(d, out var device) ? device.DisplayName ?? device.Hostname : null;

        return ListPrestaged().Select(p =>
        {
            PrestagedStatus status;
            var latest = installs.FirstOrDefault(i => i.StartedAt >= p.CreatedAt.AddMinutes(-1) &&
                ((p.Serial is not null && i.Serial == p.Serial) || (p.Mac is not null && i.Macs.Contains(p.Mac))));
            if (p.UsedBy is { } used && (latest.Id == Guid.Empty || latest.DeviceId == used || latest.Status is InstallStatus.Done))
                status = new("installed", null, latest.DeviceId == used ? latest.Id : null, used, NameOf(used) ?? "a removed PC", p.UsedAt);
            else if (latest.Id == Guid.Empty)
                status = new("waiting", null, null, null, null, null);
            else
                status = latest.Status switch
                {
                    InstallStatus.Installing => new("installing", InstallStages.Title(latest.Stage), latest.Id, null, null, latest.StartedAt),
                    InstallStatus.Waiting => new("approval", latest.Detail, latest.Id, null, null, latest.StartedAt),
                    InstallStatus.Failed or InstallStatus.Stalled => new("stopped", latest.Detail, latest.Id, null, null, latest.StartedAt),
                    InstallStatus.Done => new("installed", null, latest.Id, latest.DeviceId, NameOf(latest.DeviceId) ?? latest.Hostname, latest.FinishedAt),
                    _ => new("waiting", latest.Status == InstallStatus.Cancelled ? "Turned away at network start" : null, latest.Id, null, null, latest.StartedAt),
                };
            return new PrestagedView(p.Id, p.Serial, p.Mac, p.Name, p.GroupId, p.ImageId, p.Note, p.CreatedAt, p.UsedBy, p.UsedAt, p.Replaces, NameOf(p.Replaces), status);
        }).ToList();
    }

    /// <summary>When each image's full installer (USB) was last downloaded, and by whom, by image name.</summary>
    public IReadOnlyDictionary<string, (DateTimeOffset At, string Actor)> LastUsbDownloads()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT target, MAX(at), actor FROM audit_log WHERE action = 'imaging.usb_downloaded' AND target IS NOT NULL GROUP BY target";
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, (DateTimeOffset, string)>(StringComparer.Ordinal);
        while (r.Read()) result[r.GetString(0)] = (ParseDate(r, 1)!.Value, r.GetString(2));
        return result;
    }
}
