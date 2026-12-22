using System.Text.RegularExpressions;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server.Endpoints;

/// <summary>
/// Who may do what. Admins: everything. Technicians: look at everything in their groups and work on those PCs
/// (remote help, scripts, updates, installs, Defender, lost mode), but not change groups, configurations,
/// schedules, settings or accounts. Viewers: look only. Technicians and viewers can be limited to some groups.
/// </summary>
public static partial class Access
{
    /// <summary>Changes a technician may make. Everything else that changes something is for admins.</summary>
    private static readonly Regex[] TechnicianChanges =
    [
        DeviceWork(),
        new("^/api/admin/commands/broadcast$"),
        new("^/api/admin/catalog/jobs$"),
        new("^/api/admin/apps/(catalog/[^/]+|package/[0-9a-fA-F-]{36})/retry$"),
        new("^/api/admin/packages/[0-9a-fA-F-]{36}/jobs$"),
        new("^/api/admin/scripts/run$"),
        new("^/api/admin/updates/approve$"),
        new("^/api/admin/updates/(quality/approve|scan|fix|drivers/scan|features/upgrade)$"),
        new("^/api/admin/vulnerabilities/fix$"),
        new("^/api/admin/defender/actions$"),
        new("^/api/admin/requests(/.*)?$"),
    ];

    /// <summary>Pages that show the whole server, not PCs: admins only when someone is limited to some groups.</summary>
    private static readonly Regex[] WholeServer =
    [
        new("^/api/admin/(audit|users|api-keys|backup|imaging|automations|schedules|server|enrollment-codes|sign-in|discovery)(/.*)?$"),
    ];

    [GeneratedRegex("^/api/admin/devices/[0-9a-fA-F-]{36}/(admin-grant|admin-password/reveal|admin-password/rotate|asset|commands|group|lost|name|policy/refresh|recovery-keys/[^/]+/reveal|remote|shell|tools|update-agent|wake|wipe)$")]
    private static partial Regex DeviceWork();

    [GeneratedRegex("^/api/admin/devices/([0-9a-fA-F-]{36})(/|$)")]
    private static partial Regex DevicePath();

    public static Guid? DeviceInPath(string? path) =>
        path is not null && DevicePath().Match(path) is { Success: true } m && Guid.TryParse(m.Groups[1].Value, out var id) ? id : null;

    /// <summary>Why this person can't make this request, or null when they can.</summary>
    public static IResult? Problem(Principal who, string method, string path)
    {
        var reading = HttpMethods.IsGet(method);
        if (who.Groups is not null && WholeServer.Any(r => r.IsMatch(path)))
            return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "admins_only", "Only admins can see that.");
        if (reading || who.IsAdmin || path.StartsWith(ViewEndpoints.ViewsPath, StringComparison.Ordinal)) return null;
        if (who.Role == Roles.Technician && TechnicianChanges.Any(r => r.IsMatch(path))) return null;
        return who.Role == Roles.Technician
            ? AgentEndpoints.Error(StatusCodes.Status403Forbidden, "admins_only", "Technicians can work on PCs but can't change that. Ask an admin.")
            : AgentEndpoints.Error(StatusCodes.Status403Forbidden, "read_only", "Your account can view but not change anything.");
    }
}
