using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceHaven.Server.Data;

/// <summary>
/// What you know about a PC as something you own: who has it, where it is, when it was
/// bought and when its warranty ends. Typed in by people, never sent by the PC.
/// </summary>
public sealed record DeviceAsset(
    string? AssetTag = null,
    string? AssignedTo = null,
    string? Location = null,
    DateOnly? PurchaseDate = null,
    decimal? PurchasePrice = null,
    string? Supplier = null,
    DateOnly? WarrantyEnds = null,
    string? Notes = null,
    IReadOnlyList<string>? Tags = null)
{
    public const int MaxText = 100;
    public const int MaxNotes = 4000;
    public const int MaxTags = 12;
    public const int MaxTag = 32;

    /// <summary>Trimmed, with empty text as null and tags without repeats; or what's wrong with it.</summary>
    public (DeviceAsset? Asset, string? Error) Normalize()
    {
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var tags = (Tags ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var asset = this with
        {
            AssetTag = Clean(AssetTag), AssignedTo = Clean(AssignedTo), Location = Clean(Location), Supplier = Clean(Supplier),
            Notes = Clean(Notes)?.Replace("\r\n", "\n", StringComparison.Ordinal), Tags = tags,
        };
        foreach (var (name, value) in new[] { ("The asset tag", asset.AssetTag), ("Assigned to", asset.AssignedTo), ("The location", asset.Location), ("The supplier", asset.Supplier) })
            if (value is { Length: > MaxText }) return (null, $"{name} can be up to {MaxText} characters.");
        if (asset.Notes is { Length: > MaxNotes }) return (null, $"Notes can be up to {MaxNotes:N0} characters.");
        if (tags.Count > MaxTags) return (null, $"A PC can have up to {MaxTags} tags.");
        if (tags.FirstOrDefault(t => t.Length > MaxTag || t.Contains(',', StringComparison.Ordinal)) is { } bad)
            return (null, $"Tags can be up to {MaxTag} characters, with no commas (\"{(bad.Length > 40 ? bad[..40] + "…" : bad)}\").");
        if (asset.PurchasePrice is < 0 or > 10_000_000) return (null, "The price must be between 0 and 10,000,000.");
        if (asset.PurchaseDate is { } bought && asset.WarrantyEnds is { } ends && ends < bought)
            return (null, "The warranty can't end before the PC was bought.");
        return (asset, null);
    }

    [JsonIgnore]
    public bool IsEmpty => AssetTag is null && AssignedTo is null && Location is null && PurchaseDate is null && PurchasePrice is null
        && Supplier is null && WarrantyEnds is null && Notes is null && (Tags is null || Tags.Count == 0);
}

/// <summary>A PC's asset details and who last changed them.</summary>
public sealed record DeviceAssetEntry(Guid DeviceId, DeviceAsset Asset, DateTimeOffset UpdatedAt, string UpdatedBy);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DeviceAsset))]
internal sealed partial class AssetJson : JsonSerializerContext;

public sealed partial class Store
{
    public DeviceAssetEntry? GetAsset(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT device_id, data, updated_at, updated_by FROM device_assets WHERE device_id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadAsset(r) : null;
    }

    /// <summary>Asset details of every PC that has any (removed PCs left out).</summary>
    public IReadOnlyList<DeviceAssetEntry> ListAssets()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT a.device_id, a.data, a.updated_at, a.updated_by FROM device_assets a
            JOIN devices d ON d.id = a.device_id WHERE d.revoked = 0
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceAssetEntry>();
        while (r.Read()) list.Add(ReadAsset(r));
        return list.Where(x => InScope(x.DeviceId)).ToList();
    }

    /// <summary>Saves a PC's details (already normalized). Saving nothing at all removes them.</summary>
    public void SaveAsset(Guid deviceId, DeviceAsset asset, string by)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        if (asset.IsEmpty)
        {
            cmd.CommandText = "DELETE FROM device_assets WHERE device_id = $d";
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO device_assets (device_id, data, updated_at, updated_by) VALUES ($d, $j, $now, $by)
                ON CONFLICT(device_id) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at, updated_by = excluded.updated_by
                """;
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(asset, AssetJson.Default.DeviceAsset));
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$by", by);
        }
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.ExecuteNonQuery();
    }

    private static DeviceAssetEntry ReadAsset(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        Guid.Parse(r.GetString(0)),
        JsonSerializer.Deserialize(r.GetString(1), AssetJson.Default.DeviceAsset) ?? new DeviceAsset(),
        DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
        r.GetString(3));

    private Report AssetsReport()
    {
        var assets = ListAssets().ToDictionary(a => a.DeviceId, a => a.Asset);
        var today = DateOnly.FromDateTime(Time.GetUtcNow().LocalDateTime);
        static string Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "–";
        var rows = ReportDevices().Select(d =>
        {
            var a = assets.GetValueOrDefault(d.Id) ?? new DeviceAsset();
            var warranty = a.WarrantyEnds is not { } ends ? "Unknown"
                : ends < today ? "Expired"
                : ends <= today.AddDays(90) ? "Ends within 90 days" : "Covered";
            return (IReadOnlyList<string>)
            [
                d.Hostname, a.AssetTag ?? "–", a.AssignedTo ?? "–", a.Location ?? "–", d.Group,
                d.Inventory?.Manufacturer ?? "–", d.Inventory?.Model ?? "–", d.Inventory?.SerialNumber ?? "–",
                Date(a.PurchaseDate), a.PurchasePrice?.ToString("0.00", CultureInfo.InvariantCulture) ?? "–", a.Supplier ?? "–",
                Date(a.WarrantyEnds), warranty, a.Tags is { Count: > 0 } t ? string.Join(", ", t) : "–",
            ];
        }).ToList();

        var expired = rows.Count(r => r[12] == "Expired");
        var soon = rows.Count(r => r[12] == "Ends within 90 days");
        var spent = assets.Values.Sum(a => a.PurchasePrice ?? 0);
        return new Report("assets", "Assets", "Who has each PC, where it is, when it was bought and when its warranty ends.",
            Time.GetUtcNow(),
            ["PC", "Asset tag", "Assigned to", "Location", "Group", "Manufacturer", "Model", "Serial number",
             "Purchased", "Price", "Supplier", "Warranty ends", "Warranty", "Tags"],
            rows,
            [
                $"{rows.Count(r => r[12] != "Unknown")} of {rows.Count} PCs have a warranty date",
                $"{expired} out of warranty",
                $"{soon} ending within 90 days",
                spent > 0 ? $"{spent.ToString("N2", CultureInfo.InvariantCulture)} spent (where a price is recorded)" : "No prices recorded",
            ]);
    }
}
