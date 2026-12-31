using System.Text.Json.Serialization;

namespace DeviceHaven.Shared;

/// <summary>
/// Messages exchanged between the agent and the server. The agent always
/// initiates the connection; the server never connects to an endpoint.
/// </summary>
public static class ProtocolVersion
{
    public const int Current = 1;
}

/// <summary>Sent once, by an agent that has a one-time enrolment code.</summary>
public sealed record EnrollRequest(
    string EnrollmentCode,
    string Hostname,
    string OsName,
    string OsVersion,
    string AgentVersion,
    int ProtocolVersion = Shared.ProtocolVersion.Current);

/// <summary>
/// The server's answer to a successful enrolment. <see cref="DeviceToken"/> is
/// shown exactly once; the server keeps only a hash of it.
/// </summary>
public sealed record EnrollResponse(
    Guid DeviceId,
    string DeviceToken,
    AgentSettings Settings);

/// <summary>
/// The regular "I'm alive" message. Inventory is only attached when it has
/// changed since the last one the server accepted.
/// </summary>
public sealed record CheckInRequest(
    string AgentVersion,
    DateTimeOffset AgentTime,
    string? InventoryHash,
    InventorySnapshot? Inventory,
    IReadOnlyList<CommandResult>? Results = null,
    string? UpdatesHash = null,
    UpdateReport? Updates = null,
    IReadOnlyList<SelfServiceRequest>? SelfServiceRequests = null,
    AgentCapabilities? Capabilities = null,
    string? EscrowHash = null,
    IReadOnlyList<RecoveryKey>? RecoveryKeys = null,
    string? PolicyHash = null,
    PolicyReport? PolicyResult = null,
    IReadOnlyList<PerfSample>? Perf = null,
    string? DefenderHash = null,
    DefenderReport? Defender = null,
    string? DevicePolicyHash = null,
    DevicePolicyReport? DevicePolicyResult = null,
    string? Runtime = null,
    RestartPlan? Restart = null);

/// <summary>A restart the PC is waiting for: since when, by when, and the time the person picked (null until they do).</summary>
public sealed record RestartPlan(DateTimeOffset RequestedAt, DateTimeOffset Deadline, DateTimeOffset? ScheduledFor = null, string? Reason = null);

public sealed record CheckInResponse(
    AgentSettings Settings,
    bool InventoryRequested,
    IReadOnlyList<AgentCommand> Commands,
    bool UpdatesRequested = false,
    IReadOnlyList<CatalogApp>? SelfService = null,
    AgentUpdateOffer? AgentUpdate = null,
    bool EscrowRequested = false,
    PolicyPayload? Policy = null,
    bool DefenderRequested = false,
    DevicePolicyPayload? DevicePolicy = null,
    IReadOnlyList<PortalApp>? Portal = null);

/// <summary>
/// A newer agent the PC should install. The agent downloads it from
/// api/agent/update/{Version} on the same (pinned) server and refuses it
/// unless its SHA-256 and size match exactly.
/// </summary>
public sealed record AgentUpdateOffer(string Version, string Sha256, long SizeBytes)
{
    /// <summary>True if <paramref name="offered"/> is a higher version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string offered, string current) =>
        System.Version.TryParse(offered, out var o) && System.Version.TryParse(current, out var c) && o > c;
}

/// <summary>An app people can install themselves from the tray menu.</summary>
public sealed record CatalogApp(string Id, string Name);

/// <summary>
/// An app on the Apps page of the DeviceHaven app on the PC. Intent is "available" (people install it when they
/// want) or "required" (IT installs it). Status is "installed", "installing", "failed" or null (not on the PC).
/// Id is what the tray asks for: a winget id, or DeviceHaven.Package.{guid} for your own installers.
/// </summary>
public sealed record PortalApp(string Id, string Name, string? Publisher, string? Category, string? Version, string Intent,
    string? Status = null, string? Detail = null, string? InstalledVersion = null);

/// <summary>Someone at the PC asked for an app from the tray. The server decides whether it's allowed.</summary>
public sealed record SelfServiceRequest(Guid RequestId, string AppId, string? User, DateTimeOffset RequestedAt);

/// <summary>
/// What this agent allows. Scripts and remote tools can be switched off when
/// the agent is installed (ALLOWSCRIPTS=0), and then nothing the server says can
/// switch them back on: a stolen console can't run code on that PC.
/// </summary>
public sealed record AgentCapabilities(bool Scripts, bool RemoteTools, bool LiveConnection);

/// <summary>
/// A job the server asks the agent to do. Only the kinds in
/// <see cref="CommandKinds"/> exist; the agent ignores anything else.
/// </summary>
public sealed record AgentCommand(Guid Id, string Kind, string? PayloadJson);

public static class CommandKinds
{
    public const string ScanInventory = "inventory.scan";
    public const string ScanUpdates = "updates.scan";
    public const string InstallAppUpdates = "apps.upgrade";
    public const string InstallWindowsUpdates = "windows.install";
    public const string InstallLinuxUpdates = "linux.upgrade";   // new versions of installed packages, with apt, dnf, zypper or apk
    public const string InstallMacUpdates = "macos.install";   // macOS updates, by softwareupdate's own names for them
    public const string Notify = "notify";
    public const string RequestRestart = "restart.request";
    public const string InstallApps = "apps.install";
    public const string UninstallApps = "apps.uninstall";
    public const string RunScript = "script.run";
    public const string ListProcesses = "system.processes";
    public const string StopProcess = "system.kill";
    public const string ListServices = "system.services";
    public const string ControlService = "system.service";
    public const string ReadEventLog = "system.events";
    public const string RemoteStart = "remote.start";
    public const string ShellStart = "shell.start";
    public const string Defender = "defender.action";
    public const string InstallPackage = "package.install";
    public const string UninstallPackage = "package.uninstall";
    public const string SendWake = "wake.send";
    public const string BuildImage = "image.build";
    public const string RotateAdminPassword = "admin.rotate";
    public const string LostOn = "lost.on";      // lost mode: a message on the sign-in screen, and anyone signing in is locked out
    public const string LostOff = "lost.off";
    public const string Wipe = "device.wipe";    // reset Windows to factory settings, removing everything
    public const string Refresh = "device.refresh";   // reinstall Windows keeping people's files; the agent puts itself back and enrols again
    public const string Shutdown = "power.shutdown";
    public const string AdminGrant = "admin.grant";   // make an account a local administrator for a while
    public const string VendorUpdates = "drivers.vendor";
    public const string ScanVendorUpdates = "drivers.scan";   // list what the maker's tool offers, installing the tool first if needed
    public const string PolicyTemplates = "policy.templates";   // read Windows' policy templates and fetch the vendors', for the policy catalog
    public const string Reimage = "device.reimage";   // start from the network once and restart, to install an image pushed from the console   // driver, BIOS and firmware updates with the maker's tool (Dell, HP, Lenovo)

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        ScanInventory, ScanUpdates, InstallAppUpdates, InstallWindowsUpdates, InstallLinuxUpdates, InstallMacUpdates, Notify, RequestRestart,
        InstallApps, UninstallApps, RunScript, ListProcesses, StopProcess, ListServices, ControlService, ReadEventLog, RemoteStart,
        InstallPackage, UninstallPackage, SendWake, BuildImage, RotateAdminPassword, ShellStart, Defender, LostOn, LostOff, Wipe, Refresh, Shutdown, AdminGrant, VendorUpdates, ScanVendorUpdates, Reimage, PolicyTemplates,
    };

    /// <summary>Quick look-ups and actions that run straight away, beside any long install.</summary>
    public static readonly IReadOnlySet<string> Tools = new HashSet<string>(StringComparer.Ordinal)
    {
        ListProcesses, StopProcess, ListServices, ControlService, ReadEventLog, RemoteStart, SendWake, RotateAdminPassword, ShellStart, Defender,
        LostOn, LostOff, Wipe, AdminGrant,
    };
}

/// <summary>Lost mode. BitLockerLock also makes the PC ask for its BitLocker recovery key when it next starts, and restarts it.</summary>
public sealed record LostModePayload(string Message, bool BitLockerLock = false);

/// <summary>Shut down after a warning. SkipIfSignedIn leaves PCs alone while anyone is signed in (locked or not).</summary>
public sealed record ShutdownPayload(int WarningMinutes, string? Message = null, bool SkipIfSignedIn = false);

/// <summary>Payloads, one per command kind.</summary>
/// <summary>Updates to install. <see cref="IfOpen"/>, for apps, is one of the <see cref="OpenAppModes"/>; none updates them open or not.
/// <see cref="Restart"/>, for Linux, restarts it in the maintenance window if the updates need that.</summary>
public sealed record InstallUpdatesPayload(IReadOnlyList<string> Keys, string? IfOpen = null, bool Restart = false);

/// <summary>What an app update does when somebody has the app open.</summary>
public static class OpenAppModes
{
    /// <summary>Wait until it's closed, then update quietly.</summary>
    public const string Wait = "wait";
    /// <summary>Wait too, and show a notice asking them to close it.</summary>
    public const string Ask = "ask";
    /// <summary>Close it and update.</summary>
    public const string Close = "close";

    public static readonly IReadOnlyList<string> All = [Wait, Ask, Close];
}

public sealed record NotifyPayload(string Title, string Message);

/// <summary>
/// Reinstall Windows from the PC's own recovery copy, keeping people's files (Reset this PC, keep my files).
/// The agent installer and a fresh enrolment code are kept in C:\Recovery\OEM so the agent puts itself back.
/// </summary>
public sealed record ReimagePayload(int WarningMinutes, string? Message);
public sealed record RefreshPayload(string ServerUrl, string Fingerprint, string EnrollCode, string AgentVersion, long AgentSize, string AgentSha256);
/// <summary>A restart. With ForceInMinutes the PC restarts after that warning whatever the user says (0 = now);
/// agents too old to know it treat it as a request with DeadlineMinutes, so they still restart soon.</summary>
public sealed record RestartPayload(int DeadlineMinutes, string? Reason, int? ForceInMinutes = null);
public sealed record AppsPayload(IReadOnlyList<CatalogApp> Apps, string? RequestedBy = null);
public sealed record ScriptPayload(string Name, string Body, int TimeoutSeconds = 300);
public sealed record ProcessPayload(int Pid, string? Name);
public sealed record ServicePayload(string Name, string Action);   // start, stop, restart
/// <summary>
/// One of your own MSI/EXE packages. The agent downloads it from the server, checks its exact
/// size and SHA-256, then runs it. <see cref="DetectName"/> is how it shows in Windows' Programs list.
/// </summary>
public sealed record PackagePayload(
    Guid PackageId,
    string Name,
    string Version,
    string FileName,
    string Kind,
    string Sha256,
    long SizeBytes,
    string? InstallArgs,
    string? UninstallArgs,
    string? DetectName,
    int TimeoutMinutes = 60);

/// <summary>Asks an online PC to wake its neighbours: send magic packets for these network card addresses on its own network.</summary>
public sealed record WakePayload(IReadOnlyList<string> Macs, IReadOnlyList<string> Broadcasts, string? For = null);

public sealed record EventLogPayload(string Log = "System", int Hours = 24, int MaxEvents = 200, bool ErrorsOnly = true);

/// <summary>Results of the remote tools, sent back as JSON in <see cref="CommandResult.Output"/>.</summary>
public sealed record ProcessInfo(int Pid, string Name, double CpuSeconds, long MemoryBytes, string? User, DateTimeOffset? Started);
public sealed record ServiceInfo(string Name, string DisplayName, string Status, string StartType);
public sealed record EventInfo(DateTimeOffset At, string Level, string Source, long EventId, string Message);

/// <summary>What happened when the agent ran a command.</summary>
public sealed record CommandResult(
    Guid Id,
    bool Success,
    string? Message,
    DateTimeOffset CompletedAt,
    IReadOnlyList<ItemResult>? Items = null,
    string? Output = null);

/// <summary>The outcome for one update inside an install command.</summary>
/// <param name="Waiting">Nothing was tried yet: somebody has the app open. The server sends the job again later.</param>
public sealed record ItemResult(string Key, bool Success, string? Message, bool Waiting = false);

/// <summary>Updates waiting on a PC: apps through winget, and Windows Update.</summary>
public sealed record UpdateReport(
    IReadOnlyList<AppUpdate> Apps,
    IReadOnlyList<WindowsUpdate> Windows,
    DateTimeOffset ScannedAt,
    bool RebootPending,
    string? AppScanError = null,
    string? WindowsScanError = null,
    IReadOnlyList<VersionHold>? Holds = null,
    IReadOnlyList<PackageUpdate>? Packages = null,
    IReadOnlyList<MacUpdate>? Mac = null);

/// <summary>A Linux package with a newer version. <see cref="Security"/> is false where the distribution doesn't say (Alpine, Proxmox's own packages).</summary>
public sealed record PackageUpdate(string Name, string? Current, string Available, bool Security, string? Source, bool MayRestart);

/// <summary>Microsoft is holding a Windows version back from this PC (a "safeguard hold"): <see cref="Version"/> is Windows' own name for it, such as GE25H2.</summary>
public sealed record VersionHold(string Version, string Id);

/// <summary>An app with a newer version available. <see cref="Id"/> is the winget package id.</summary>
public sealed record AppUpdate(string Id, string Name, string CurrentVersion, string AvailableVersion, string? Source);

public sealed record WindowsUpdate(
    string UpdateId,
    string Title,
    string? Kb,
    string? Severity,
    IReadOnlyList<string> Categories,
    long? SizeBytes,
    bool MayRequireRestart);

public static partial class PackageIds
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_+]{0,127}$")]
    private static partial System.Text.RegularExpressions.Regex Pattern();

    /// <summary>A winget package id: letters, digits and . - _ + only, so it can never smuggle in extra arguments.</summary>
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);
}

public static class UpdateKinds
{
    public const string App = "app";
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string MacOS = "macos";
}

/// <summary>
/// Settings an admin controls from the dashboard, for all devices, a group or
/// one device. Values are always passed through <see cref="Normalize"/>, so
/// an agent can never be told to check in more often than the safe minimum.
/// </summary>
public sealed record AgentSettings(
    int CheckInSeconds,
    int InventoryMinutes,
    int JitterPercent,
    bool LiveConnection,
    bool ShowTrayIcon,
    int UpdateScanHours = AgentSettings.DefaultUpdateScanHours,
    int RestartDeadlineHours = AgentSettings.DefaultRestartDeadlineHours,
    bool NotifyUpdates = true,
    bool NotifyRestart = true,
    bool NotifyHealth = true,
    bool NotifyMessages = true,
    MaintenanceWindow? Maintenance = null,
    IReadOnlyList<string>? ServerUrls = null,
    WindowsAppSettings? App = null,
    RestartRules? Restarts = null,
    // Macs: keep macOS's own automatic updates on (from the update ring)
    bool MacAutomaticUpdates = false)
{
    public const int MinCheckInSeconds = 30;
    public const int MaxCheckInSeconds = 86_400;      // once a day
    public const int MinInventoryMinutes = 15;
    public const int MaxInventoryMinutes = 10_080;    // weekly
    public const int MaxJitterPercent = 50;
    public const int DefaultUpdateScanHours = 4;
    public const int DefaultRestartDeadlineHours = 24;

    public static AgentSettings Default { get; } = new(
        CheckInSeconds: 60,
        InventoryMinutes: 60,
        JitterPercent: 10,
        LiveConnection: true,
        ShowTrayIcon: true);

    public AgentSettings Normalize() => this with
    {
        CheckInSeconds = Math.Clamp(CheckInSeconds, MinCheckInSeconds, MaxCheckInSeconds),
        InventoryMinutes = Math.Clamp(InventoryMinutes, MinInventoryMinutes, MaxInventoryMinutes),
        JitterPercent = Math.Clamp(JitterPercent, 0, MaxJitterPercent),
        UpdateScanHours = Math.Clamp(UpdateScanHours <= 0 ? DefaultUpdateScanHours : UpdateScanHours, 1, 72),
        RestartDeadlineHours = Math.Clamp(RestartDeadlineHours <= 0 ? DefaultRestartDeadlineHours : RestartDeadlineHours, 1, 168),
        App = (App ?? WindowsAppSettings.Default).Normalize(),
        Restarts = (Restarts ?? RestartRules.Default).Normalize(),
    };

    /// <summary>
    /// The next wait, with random jitter so that many devices do not all
    /// check in at the same moment.
    /// </summary>
    public TimeSpan NextCheckInDelay(Random random)
    {
        var s = Normalize();
        var spread = s.CheckInSeconds * s.JitterPercent / 100.0;
        var seconds = s.CheckInSeconds + ((random.NextDouble() * 2) - 1) * spread;
        return TimeSpan.FromSeconds(Math.Max(MinCheckInSeconds, seconds));
    }
}

/// <summary>
/// The DeviceHaven app on each Windows PC: its name and look, where its icon appears, and IT's contact details.
/// The logo itself is fetched separately by its SHA-256, so it isn't sent at every check-in.
/// </summary>
public sealed record WindowsAppSettings(
    string? Name = null,
    string? Accent = null,
    string? Welcome = null,
    bool DesktopIcon = false,
    string? LogoSha256 = null,
    string? SupportPhone = null,
    string? SupportEmail = null,
    string? SupportWeb = null,
    string? SupportHours = null)
{
    public const string DefaultName = "DeviceHaven";
    public const string DefaultAccent = "#0F6CBD";

    public static WindowsAppSettings Default { get; } = new();

    /// <summary>The name to show: yours, or DeviceHaven.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name.Trim();

    public WindowsAppSettings Normalize() => this with
    {
        Name = Clean(Name, 40),
        Accent = Accent is { } a && System.Text.RegularExpressions.Regex.IsMatch(a.Trim(), "^#[0-9A-Fa-f]{6}$") ? a.Trim().ToUpperInvariant() : null,
        Welcome = Clean(Welcome, 160),
        LogoSha256 = LogoSha256 is { Length: 64 } h && h.All(Uri.IsHexDigit) ? h.ToLowerInvariant() : null,
        SupportPhone = Clean(SupportPhone, 40),
        SupportEmail = Clean(SupportEmail, 120) is { } e && e.Contains('@') ? e : null,
        SupportWeb = Clean(SupportWeb, 200) is { } w && Uri.TryCreate(w, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? w : null,
        SupportHours = Clean(SupportHours, 80),
    };

    // One line of plain text: no control characters, and nothing a file name can't hold for the desktop icon's name.
    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
    }
}

/// <summary>
/// How a PC restarts after updates (from its update ring). People choose when, up to the deadline; the PC
/// restarts by itself only when nobody is signed in, in its maintenance window; and only with ForceAtDeadline
/// (off by default) does it restart anyway at the deadline, after a 15-minute warning. Reminders come every
/// ReminderHours hours on the last day, then every hour once the restart is overdue.
/// </summary>
public sealed record RestartRules(bool WhenNobodySignedIn = true, bool ForceAtDeadline = false, int ReminderHours = RestartRules.DefaultReminderHours)
{
    public const int DefaultReminderHours = 4;
    public const int ForceWarningMinutes = 15;
    public static RestartRules Default { get; } = new();
    public RestartRules Normalize() => this with { ReminderHours = Math.Clamp(ReminderHours <= 0 ? DefaultReminderHours : ReminderHours, 1, 12) };
}

/// <summary>
/// When installs and forced restarts may happen, in the PC's local time.
/// Days are 0 = Sunday to 6 = Saturday. A window that ends at or before it
/// starts runs past midnight (22 to 5 is 10 pm to 5 am), counted from the
/// day it starts. Start equal to end means the whole day.
/// </summary>
public sealed record MaintenanceWindow(IReadOnlyList<int> Days, int StartHour, int EndHour)
{
    public bool Contains(DateTime local)
    {
        if (Days.Count == 0) return false;
        int day = (int)local.DayOfWeek, hour = local.Hour;
        int start = Math.Clamp(StartHour, 0, 23), end = Math.Clamp(EndHour, 0, 24);
        if (start == end) return Days.Contains(day);
        if (start < end) return Days.Contains(day) && hour >= start && hour < end;
        var yesterday = (day + 6) % 7;
        return (Days.Contains(day) && hour >= start) || (Days.Contains(yesterday) && hour < end);
    }

    public string Describe()
    {
        var names = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        var days = Days.Count == 7 ? "Every day" : string.Join(", ", Days.Order().Select(d => names[Math.Clamp(d, 0, 6)]));
        string H(int h) => h % 24 == 0 ? "midnight" : h == 12 ? "noon" : h < 12 ? $"{h} am" : $"{h - 12} pm";
        return StartHour == EndHour ? $"{days}, all day" : $"{days}, {H(StartHour)} to {H(EndHour)}";
    }
}

public sealed record InventorySnapshot(
    string Hostname,
    string OsName,
    string OsVersion,
    string? OsBuild,
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string? CpuName,
    int CpuCores,
    long TotalMemoryBytes,
    string? LoggedOnUser,
    IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<InstalledApp> Apps,
    DateTimeOffset CollectedAt,
    IReadOnlyList<NetworkAdapter>? Networks = null,
    bool? DefenderRealTimeOn = null,
    IReadOnlyList<PhysicalDrive>? Drives = null,
    IReadOnlyList<BatteryInfo>? Batteries = null,
    SecurityInfo? Security = null,
    string? Platform = null,
    string? Kind = null,
    LinuxHealth? Linux = null,
    MacHealth? Mac = null)
{
    /// <summary>
    /// The address people think of as "the PC's IP": the IPv4 address on the
    /// adapter that has a default gateway, else the first IPv4 address found.
    /// </summary>
    public string? PrimaryIpv4 =>
        Networks?.FirstOrDefault(n => n.Gateway is not null && n.Ipv4.Count > 0)?.Ipv4[0]
        ?? Networks?.FirstOrDefault(n => n.Ipv4.Count > 0)?.Ipv4[0];
}

/// <summary>What only Linux computers report. Anything null couldn't be read, or doesn't apply (a container has no firewall of its own to see).</summary>
public sealed record LinuxHealth(
    string? PackageManager = null,
    bool? SshOn = null,
    bool? SshPasswords = null,
    // yes, no, or keys (root signs in with a key only)
    string? SshRoot = null,
    string? Firewall = null,
    bool? FirewallOn = null,
    bool? AutomaticUpdates = null,
    IReadOnlyList<string>? FailedServices = null,
    IReadOnlyList<StoragePool>? Pools = null,
    // Why drive health is missing, when something can be done about it
    string? DriveNote = null);

/// <summary>What only Macs report. Anything null couldn't be read.</summary>
public sealed record MacHealth(
    bool? FileVault = null,
    // "Encrypting, 41% done" and the like
    string? FileVaultNote = null,
    bool? FirewallOn = null,
    bool? Gatekeeper = null,
    // System Integrity Protection
    bool? Sip = null,
    // Whether macOS installs security responses, and its own new versions, by itself
    bool? SecurityUpdates = null,
    bool? SystemUpdates = null,
    bool? SshOn = null,
    bool? ScreenSharingOn = null,
    IReadOnlyList<string>? Admins = null,
    // DeviceHaven Remote Screen: its version (null: not there, as with older agents), and what macOS allows it
    int? RemoteScreen = null,
    bool? ScreenAllowed = null,
    bool? ControlAllowed = null);

/// <summary>A ZFS pool or a Linux software RAID (mdadm). <see cref="State"/> is in the system's own word (ONLINE, DEGRADED, active).</summary>
public sealed record StoragePool(string Name, string Kind, string State, bool Healthy, string? Detail = null);

public sealed record DiskInfo(string Name, long SizeBytes, long FreeBytes, bool? BitLockerOn);

/// <summary>The operating system family an agent runs on. Older Windows agents don't say: null means Windows.</summary>
public static class AgentPlatforms
{
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string MacOS = "macos";

    /// <summary>The family from the inventory, or from the operating system's name when an older agent didn't say.</summary>
    public static string Of(string? platform, string? osName) =>
        platform is Windows or Linux or MacOS ? platform
        : osName is null || osName.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || osName.StartsWith("Microsoft Windows", StringComparison.OrdinalIgnoreCase) ? Windows
        : osName.StartsWith("macOS", StringComparison.OrdinalIgnoreCase) || osName.StartsWith("Mac OS", StringComparison.OrdinalIgnoreCase) ? MacOS
        : Linux;
}

/// <summary>What kind of computer it is, for the console. Windows agents leave it out (their chassis says it).</summary>
public static class DeviceKinds
{
    public const string Laptop = "laptop";
    public const string Desktop = "desktop";
    public const string Server = "server";
    public const string VirtualMachine = "vm";
    public const string Container = "container";
    public const string Proxmox = "proxmox";
    public const string RaspberryPi = "raspberry-pi";
}

/// <summary>The agent builds a server can carry for Linux and Macs, by .NET runtime identifier.</summary>
public static class AgentRuntimes
{
    public const string LinuxX64 = "linux-x64";
    public const string LinuxArm64 = "linux-arm64";
    public const string LinuxMuslX64 = "linux-musl-x64";

    public static readonly IReadOnlyList<string> Linux = [LinuxX64, LinuxArm64, LinuxMuslX64];

    /// <summary>Macs with Apple silicon. Intel Macs aren't supported.</summary>
    public const string MacArm64 = "osx-arm64";

    public static bool IsLinux(string? runtime) => runtime is not null && Linux.Contains(runtime);

    /// <summary>A build that's one program, not a Windows installer.</summary>
    public static bool IsProgram(string? runtime) => runtime == MacArm64 || IsLinux(runtime);
}

/// <summary>
/// A physical drive as Windows Storage sees it. Health is "Healthy", "Warning",
/// "Unhealthy" or "Unknown". WearPercent is how much of an SSD's rated life is
/// used (100 = worn out); not every drive reports it.
/// </summary>
public sealed record PhysicalDrive(
    string Name,
    string? MediaType,
    string? BusType,
    long SizeBytes,
    string Health,
    int? WearPercent,
    long? ReadErrors)
{
    public bool HasProblem => Health is "Warning" or "Unhealthy" || WearPercent >= 90 || ReadErrors > 0;
}

/// <summary>A laptop battery. Health is how much charge it holds now compared with when new.</summary>
public sealed record BatteryInfo(string Name, long? DesignCapacityMwh, long? FullChargeCapacityMwh, int? CycleCount)
{
    public int? HealthPercent => DesignCapacityMwh is > 0 && FullChargeCapacityMwh is { } full
        ? (int)Math.Clamp(Math.Round(100.0 * full / DesignCapacityMwh.Value), 0, 100)
        : null;
}

public sealed record InstalledApp(string Name, string? Version, string? Publisher);

public sealed record NetworkAdapter(
    string Name,
    string? MacAddress,
    IReadOnlyList<string> Ipv4,
    IReadOnlyList<string> Ipv6,
    string? Gateway,
    string Type,
    long? SpeedMbps);

/// <summary>Problem response body used by every API error.</summary>
public sealed record ApiError(string Code, string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EnrollRequest))]
[JsonSerializable(typeof(EnrollResponse))]
[JsonSerializable(typeof(CheckInRequest))]
[JsonSerializable(typeof(CheckInResponse))]
[JsonSerializable(typeof(AgentSettings))]
[JsonSerializable(typeof(InventorySnapshot))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(UpdateReport))]
[JsonSerializable(typeof(InstallUpdatesPayload))]
[JsonSerializable(typeof(NotifyPayload))]
[JsonSerializable(typeof(RestartPayload))]
[JsonSerializable(typeof(RestartRules))]
[JsonSerializable(typeof(CommandResult))]
[JsonSerializable(typeof(AppsPayload))]
[JsonSerializable(typeof(PackagePayload))]
[JsonSerializable(typeof(WakePayload))]
[JsonSerializable(typeof(ImageBuildPayload))]
[JsonSerializable(typeof(PolicyTemplatesPayload))]
[JsonSerializable(typeof(PolicyTemplateManifest))]
[JsonSerializable(typeof(ImageBootPayload))]
[JsonSerializable(typeof(ImageProgress))]
[JsonSerializable(typeof(ImageBuildDone))]
[JsonSerializable(typeof(ImageInspection))]
[JsonSerializable(typeof(ImageOutputFile))]
[JsonSerializable(typeof(BootConfig))]
[JsonSerializable(typeof(BootHello))]
[JsonSerializable(typeof(BootHelloResponse))]
[JsonSerializable(typeof(BootPlan))]
[JsonSerializable(typeof(UsbPlan))]
[JsonSerializable(typeof(BootProgress))]
[JsonSerializable(typeof(RemotePayload))]
[JsonSerializable(typeof(ShellPayload))]
[JsonSerializable(typeof(ScriptPayload))]
[JsonSerializable(typeof(ProcessPayload))]
[JsonSerializable(typeof(ServicePayload))]
[JsonSerializable(typeof(EventLogPayload))]
[JsonSerializable(typeof(List<ProcessInfo>))]
[JsonSerializable(typeof(List<ServiceInfo>))]
[JsonSerializable(typeof(List<EventInfo>))]
[JsonSerializable(typeof(List<CommandResult>))]
[JsonSerializable(typeof(AdminRotatePayload))]
[JsonSerializable(typeof(AdminPasswordEscrow))]
[JsonSerializable(typeof(AdminPasswordApplied))]
[JsonSerializable(typeof(PolicyPayload))]
[JsonSerializable(typeof(PolicyReport))]
[JsonSerializable(typeof(DevicePolicyPayload))]
[JsonSerializable(typeof(DevicePolicyReport))]
[JsonSerializable(typeof(SecurityScore))]
[JsonSerializable(typeof(PerfSample))]
[JsonSerializable(typeof(DefenderReport))]
[JsonSerializable(typeof(DefenderPayload))]
[JsonSerializable(typeof(LostModePayload))]
[JsonSerializable(typeof(ShutdownPayload))]
[JsonSerializable(typeof(AdminGrantPayload))]
[JsonSerializable(typeof(RefreshPayload))]
[JsonSerializable(typeof(ReimagePayload))]
[JsonSerializable(typeof(CaptureDone))]
[JsonSerializable(typeof(DriverUpdatePayload))]
public sealed partial class ProtocolJson : JsonSerializerContext;
