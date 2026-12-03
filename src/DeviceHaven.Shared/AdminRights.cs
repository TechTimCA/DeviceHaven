namespace DeviceHaven.Shared;

/// <summary>Who may be in a PC's local Administrators group. Entries are names (DOMAIN\name, AzureAD\name, or a bare name for an account on any PC) or SIDs.</summary>
public sealed record AdminRightsSetting(IReadOnlyList<string> Allowed, bool KeepEntraRoles = true, string? ManagedAccount = null);

/// <summary>Make an account a local administrator for a while ("temporary admin").</summary>
public sealed record AdminGrantPayload(string Account, int Minutes);

/// <summary>A temporary administrator, and when it ends.</summary>
public sealed record TempAdmin(string Account, DateTimeOffset Until);

/// <summary>A member of the local Administrators group.</summary>
public sealed record AdminMember(string Sid, string Name);

public static class AdminRules
{
    public const int MaxAllowed = 50;
    public const int MaxGrantMinutes = 7 * 24 * 60;

    /// <summary>
    /// The members to take out of Administrators, or why nothing is being taken out. Never removed: the
    /// built-in Administrator, Domain Admins, DeviceHaven's own admin-password account, anyone allowed or
    /// temporarily granted, and (when asked) Microsoft Entra's administrator roles. If removing would leave
    /// no administrator DeviceHaven can vouch for, nothing is removed.
    /// </summary>
    public static (IReadOnlyList<AdminMember> Remove, string? Problem) Decide(
        IReadOnlyList<AdminMember> members, AdminRightsSetting setting, IEnumerable<TempAdmin> temporary, DateTimeOffset now)
    {
        var keep = new List<AdminMember>();
        var remove = new List<AdminMember>();
        var current = temporary.Where(t => t.Until > now).ToList();
        foreach (var m in members)
        {
            if (IsBuiltIn(m) || Matches(m, setting.Allowed) || current.Any(t => Same(m, t.Account))
                || setting.ManagedAccount is { } managed && Same(m, managed)
                || setting.KeepEntraRoles && IsEntraRole(m))
                keep.Add(m);
            else remove.Add(m);
        }
        if (remove.Count == 0) return ([], null);
        var vouched = keep.Any(m => !m.Sid.EndsWith("-500", StringComparison.Ordinal) && !IsEntraRole(m));
        return vouched ? (remove, null)
            : ([], "No allowed administrator is on this PC, so nobody was removed. Add an account that should keep admin rights, or turn on DeviceHaven's admin password for the group.");
    }

    /// <summary>The built-in Administrator (RID 500) and the domain's Domain Admins (RID 512).</summary>
    public static bool IsBuiltIn(AdminMember m) =>
        m.Sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && (m.Sid.EndsWith("-500", StringComparison.Ordinal) || m.Sid.EndsWith("-512", StringComparison.Ordinal));

    /// <summary>Entra ID's Global Administrator and device-administrator roles show up as SIDs with no name.</summary>
    public static bool IsEntraRole(AdminMember m) =>
        m.Sid.StartsWith("S-1-12-1-", StringComparison.Ordinal) && (string.IsNullOrEmpty(m.Name) || m.Name.StartsWith("S-1-12-1-", StringComparison.Ordinal));

    public static bool Matches(AdminMember m, IEnumerable<string> allowed) => allowed.Any(a => Same(m, a));

    /// <summary>An entry names this member: same SID, same DOMAIN\name, or (no backslash) the same name on any domain or PC.</summary>
    public static bool Same(AdminMember m, string entry)
    {
        entry = entry.Trim();
        if (entry.Length == 0) return false;
        if (entry.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return string.Equals(m.Sid, entry, StringComparison.OrdinalIgnoreCase);
        if (entry.StartsWith(@".\", StringComparison.Ordinal)) entry = entry[2..];
        return entry.Contains('\\', StringComparison.Ordinal)
            ? string.Equals(m.Name, entry, StringComparison.OrdinalIgnoreCase)
            : string.Equals(m.Name.Split('\\')[^1], entry, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A plausible account entry: DOMAIN\name, a bare name, an email-style Entra name, or a SID.</summary>
    public static bool IsEntry(string entry) =>
        entry.Length is > 0 and <= 200 && !entry.Any(c => char.IsControl(c) || c is '"' or '/' or '[' or ']' or ':' or ';' or '|' or '=' or ',' or '+' or '*' or '?' or '<' or '>')
        && entry.Count(c => c == '\\') <= 1;
}
