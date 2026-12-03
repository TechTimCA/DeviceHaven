namespace DeviceHaven.Server.Data;

/// <summary>
/// Technicians and viewers can be limited to some groups. For the length of their request, every list
/// of PCs (and everything about a PC) only includes the PCs in those groups. Background work and
/// full admins see everything.
/// </summary>
public sealed partial class Store
{
    public sealed record RequestScope(IReadOnlySet<long> Groups, IReadOnlySet<Guid> Devices);

    private static readonly AsyncLocal<RequestScope?> CurrentScope = new();

    /// <summary>The current request's limits, or null when it sees every PC.</summary>
    public static RequestScope? Scope => CurrentScope.Value;

    public static bool InScope(Guid deviceId) => CurrentScope.Value is not { } s || s.Devices.Contains(deviceId);

    public static bool GroupInScope(long groupId) => CurrentScope.Value is not { } s || s.Groups.Contains(groupId);

    /// <summary>Limits the rest of this request to the PCs in <paramref name="groups"/>.</summary>
    public void LimitTo(IReadOnlyCollection<long> groups)
    {
        var devices = new HashSet<Guid>();
        if (groups.Count > 0)
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT id FROM devices WHERE COALESCE(group_id, 1) IN ({string.Join(',', groups.Select((_, i) => $"$g{i}"))})";
            var i = 0;
            foreach (var g in groups) cmd.Parameters.AddWithValue($"$g{i++}", g);
            using var r = cmd.ExecuteReader();
            while (r.Read()) devices.Add(Guid.Parse(r.GetString(0)));
        }
        CurrentScope.Value = new RequestScope(groups.ToHashSet(), devices);
    }
}
