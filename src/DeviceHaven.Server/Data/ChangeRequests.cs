using System.Globalization;
using System.Text.Json;

namespace DeviceHaven.Server.Data;

public static class ChangeKinds
{
    public const string Wipe = "wipe";
    public const string Script = "script";
}

/// <summary>Which risky actions need a second admin: erasing a PC, and running a script on more than this many PCs.</summary>
public sealed record ApprovalSettings(bool Wipe = false, int? ScriptPcs = null);

public sealed record WipeChange(Guid DeviceId, string Hostname);

public sealed record ScriptChange(string Name, string Body, int TimeoutSeconds, IReadOnlyList<Guid> DeviceIds);

public sealed record ChangeRequest(long Id, string Kind, string Summary, string RequestedBy, DateTimeOffset RequestedAt,
    string Status, string? DecidedBy, DateTimeOffset? DecidedAt, string? Note, string? Detail);

/// <summary>
/// Four-eyes approvals: a risky action waits until a second admin approves it. Requests expire after a day.
/// </summary>
public sealed partial class Store
{
    public static readonly TimeSpan RequestLife = TimeSpan.FromHours(24);

    public ApprovalSettings GetApprovalSettings() =>
        GetSettingJson("approvals.settings") is { } json ? JsonSerializer.Deserialize<ApprovalSettings>(json) ?? new() : new();

    public void SaveApprovalSettings(ApprovalSettings settings) => SetSettingJson("approvals.settings", JsonSerializer.Serialize(settings));

    public long CreateChangeRequest(string kind, string summary, string payload, string requestedBy)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO change_requests (kind, summary, payload, requested_by, requested_at, status)
            VALUES ($k, $s, $p, $by, $now, 'pending') RETURNING id
            """;
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$s", summary);
        cmd.Parameters.AddWithValue("$p", payload);
        cmd.Parameters.AddWithValue("$by", requestedBy);
        cmd.Parameters.AddWithValue("$now", Now);
        var id = (long)cmd.ExecuteScalar()!;
        Audit(requestedBy, "request.created", summary, $"Waiting for a second admin (request {id})");
        return id;
    }

    /// <summary>Pending requests first, then the last 50 decided ones. Old pending requests expire as they're read.</summary>
    public IReadOnlyList<ChangeRequest> ListChangeRequests()
    {
        using var c = Db.Open();
        using (var expire = c.CreateCommand())
        {
            expire.CommandText = "UPDATE change_requests SET status = 'expired', decided_at = $now WHERE status = 'pending' AND requested_at < $cutoff";
            expire.Parameters.AddWithValue("$now", Now);
            expire.Parameters.AddWithValue("$cutoff", Time.GetUtcNow().Subtract(RequestLife).ToString("O", CultureInfo.InvariantCulture));
            expire.ExecuteNonQuery();
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, summary, requested_by, requested_at, status, decided_by, decided_at, note, payload FROM change_requests
            ORDER BY status = 'pending' DESC, id DESC LIMIT 60
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<ChangeRequest>();
        while (r.Read())
        {
            list.Add(new ChangeRequest(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseDate(r, 4)!.Value, r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), ParseDate(r, 7), r.IsDBNull(8) ? null : r.GetString(8), Detail(r.GetString(1), r.GetString(9))));
        }
        return list;
    }

    /// <summary>What a reviewer needs to see: the PC to erase, or the script and where it runs.</summary>
    private string? Detail(string kind, string payload)
    {
        try
        {
            switch (kind)
            {
                case ChangeKinds.Script:
                    var s = JsonSerializer.Deserialize<ScriptChange>(payload)!;
                    var names = ListDevicesUnscoped().Where(d => s.DeviceIds.Contains(d.Id)).Select(d => d.Hostname).Order(StringComparer.OrdinalIgnoreCase).ToList();
                    return $"PCs: {string.Join(", ", names.Take(20))}{(names.Count > 20 ? $" and {names.Count - 20} more" : "")}\n\n{s.Body}";
                case ChangeKinds.Wipe:
                    return $"PC: {JsonSerializer.Deserialize<WipeChange>(payload)!.Hostname}";
            }
        }
        catch (JsonException) { }
        return null;
    }

    private List<DeviceSummary> ListDevicesUnscoped()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {SummaryColumns} FROM devices";
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceSummary>();
        while (r.Read()) list.Add(ReadSummary(r));
        return list;
    }

    /// <summary>Marks a pending request decided. Returns its kind and payload, or null when it isn't pending any more.</summary>
    public (string Kind, string Payload, string RequestedBy, string Summary)? DecideChangeRequest(long id, string status, string by, string? note)
    {
        ListChangeRequests();   // expire old ones first
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE change_requests SET status = $s, decided_by = $by, decided_at = $now, note = $note
            WHERE id = $id AND status = 'pending' RETURNING kind, payload, requested_by, summary
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$by", by);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)) : null;
    }

    public ChangeRequest? GetChangeRequest(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, kind, summary, requested_by, requested_at, status, decided_by, decided_at, note FROM change_requests WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new ChangeRequest(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseDate(r, 4)!.Value, r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), ParseDate(r, 7), r.IsDBNull(8) ? null : r.GetString(8), null)
            : null;
    }
}
