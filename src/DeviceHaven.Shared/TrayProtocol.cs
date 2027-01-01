using System.Text.Json.Serialization;

namespace DeviceHaven.Shared;

/// <summary>
/// The tray app talks to the agent service over a named pipe on the same PC (on a Mac, the DeviceHaven app over a socket).
/// It can ask for status, ask for a restart, and ask for an app from the
/// self-service list (which the server checks again); it can never run
/// commands or change settings.
/// </summary>
public static class TrayPipe
{
    public const string Name = "DeviceHaven.Agent.Tray";
}

public sealed record TrayRequest(string Action, Guid? Id = null, string? AppId = null, bool? Allow = null, DateTimeOffset? At = null);

public static class TrayActions
{
    public const string Status = "status";
    public const string RestartNow = "restartNow";
    /// <summary>The restart planner: restart at <see cref="TrayRequest.At"/> (null clears the planned time).</summary>
    public const string ScheduleRestart = "scheduleRestart";
    public const string InstallApp = "installApp";
    public const string RemoteAnswer = "remoteAnswer";
    /// <summary>Everything the DeviceHaven app window shows: the status plus this PC's details and the branding.</summary>
    public const string Portal = "portal";
    /// <summary>Check in with the server now.</summary>
    public const string SyncNow = "syncNow";
    /// <summary>Mac: show what to switch on, so IT can see the screen when they help.</summary>
    public const string SetUpRemote = "setUpRemote";
}

/// <summary>This PC, as the app window's My PC page shows it. From the agent's last inventory.</summary>
public sealed record PortalDevice(
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string OsName,
    string OsVersion,
    string? OsBuild,
    string? LoggedOnUser,
    int CpuCores,
    string? CpuName,
    long TotalMemoryBytes,
    IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<BatteryInfo> Batteries,
    IReadOnlyList<NetworkAdapter> Networks,
    bool? DefenderOn,
    int? DefenderSignatureAgeDays,
    bool? FirewallOn,
    bool? SecureBoot,
    bool? Tpm,
    DateTimeOffset? CollectedAt,
    MacHealth? Mac = null);

/// <summary>A Mac: what macOS lets DeviceHaven's remote screen do. Null while it isn't known.</summary>
public sealed record RemoteHelp(bool? Screen, bool? Control);

/// <summary>An update on the Updates page. <see cref="NeedsPerson"/>: macOS only installs it with the password of somebody at the Mac.</summary>
public sealed record WaitingUpdate(string Name, string? Version, bool NeedsPerson = false);

/// <summary>What the app window needs besides the status: branding, the logo file, and this PC.</summary>
public sealed record PortalInfo(WindowsAppSettings App, string? LogoPath, PortalDevice? Device, string? ServerName);

public sealed record TrayNotification(Guid Id, string Kind, string Title, string Message, DateTimeOffset CreatedAt);

public static class NotificationKinds
{
    public const string Message = "message";
    public const string UpdatesInstalled = "updates";
    public const string Restart = "restart";
    public const string UpdatesInstalling = "installing";
    public const string Health = "health";
}

/// <summary>A restart the PC needs. ScheduledFor is the time the person picked in the restart planner;
/// ForceAtDeadline says whether IT restarts the PC anyway at the deadline (off unless IT turns it on).</summary>
public sealed record RestartInfo(DateTimeOffset Deadline, string? Reason, bool Initiated, DateTimeOffset? ScheduledFor = null,
    bool ForceAtDeadline = false, int ReminderHours = RestartRules.DefaultReminderHours);

public sealed record TrayStatus(
    string DeviceName,
    string? ServerUrl,
    bool Enrolled,
    bool Connected,
    DateTimeOffset? LastCheckIn,
    bool ShowTrayIcon,
    int UpdatesWaiting,
    RestartInfo? Restart,
    IReadOnlyList<TrayNotification> Notifications,
    bool RestartReminders = true,
    IReadOnlyList<CatalogApp>? SelfService = null,
    IReadOnlyList<string>? AppsInProgress = null,
    bool Updating = false,
    TrayRemoteRequest? RemoteRequest = null,
    string? ConnectionProblem = null,
    PortalInfo? Portal = null,
    string? AppName = null,
    IReadOnlyList<PortalApp>? Apps = null,
    IReadOnlyList<string>? AppsRequested = null,
    RemoteHelp? Remote = null,
    IReadOnlyList<WaitingUpdate>? Waiting = null);

public sealed record TrayReply(bool Ok, string? Message, TrayStatus? Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TrayRequest))]
[JsonSerializable(typeof(TrayReply))]
public sealed partial class TrayJson : JsonSerializerContext;
