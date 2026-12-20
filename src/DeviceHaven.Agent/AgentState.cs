using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Written by the installer: where the server is, its certificate
/// fingerprint, and (until enrolment succeeds) the one-time code.
/// </summary>
public sealed class AgentConfig
{
    public string? ServerUrl { get; set; }
    public string? Fingerprint { get; set; }
    public string? EnrollmentCode { get; set; }

    /// <summary>More addresses for the same server (for example home and internet), tried when the first can't be reached.</summary>
    public List<string>? OtherServerUrls { get; set; }

    /// <summary>
    /// Set by the installer (ALLOWSCRIPTS=0). When false, this PC refuses
    /// scripts and remote tools whatever the server asks.
    /// </summary>
    public bool? AllowScripts { get; set; }

    public bool ScriptsAllowed => AllowScripts != false;
}

/// <summary>What the agent remembers between restarts. The device token is kept separately, encrypted.</summary>
public sealed class AgentStateData
{
    public Guid? DeviceId { get; set; }
    public AgentSettings? Settings { get; set; }
    public string? LastInventoryHash { get; set; }
    public DateTimeOffset? LastInventoryAt { get; set; }

    /// <summary>The agent version that sent the last inventory: a new version always sends a fresh one.</summary>
    public string? LastInventoryAgentVersion { get; set; }

    /// <summary>When each health problem was last shown, so the user is told at most once a day.</summary>
    public Dictionary<string, DateTimeOffset> HealthNotifiedAt { get; set; } = [];
    public bool ForceInventory { get; set; }

    /// <summary>Defender's state as last sent and accepted; a scan or definition update asks for a fresh read.</summary>
    public string? AcceptedDefenderHash { get; set; }
    public bool ForceDefender { get; set; }
    public DateTimeOffset? LastCheckInAt { get; set; }

    /// <summary>Why the last check-in failed, in plain words for the tray; cleared when one works.</summary>
    public string? ConnectionProblem { get; set; }

    /// <summary>The logo now in the Branding folder (its SHA-256), and the desktop icon the agent made, so a rename removes the old one.</summary>
    public string? BrandingLogoHash { get; set; }
    public string? DesktopShortcut { get; set; }

    /// <summary>Results of finished commands, kept until the server has them.</summary>
    public List<CommandResult> PendingResults { get; set; } = [];

    /// <summary>Notifications for the tray app (newest last), kept for 7 days.</summary>
    public List<TrayNotification> Notifications { get; set; } = [];

    public RestartState? Restart { get; set; }

    public UpdateReport? Updates { get; set; }
    public string? UpdatesHash { get; set; }
    public string? AcceptedUpdatesHash { get; set; }
    public DateTimeOffset? LastUpdateScanAt { get; set; }

    /// <summary>Self-update: which version was last tried, how often, and whether an install is running now.</summary>
    public string? AgentUpdateVersion { get; set; }
    public int AgentUpdateAttempts { get; set; }
    public DateTimeOffset? AgentUpdateAt { get; set; }
    public bool AgentUpdating { get; set; }

    /// <summary>An image is being built: don't update the agent underneath it.</summary>
    public bool ImageBuilding { get; set; }

    /// <summary>The agent version that ran last; a change means it was just updated.</summary>
    public string? LastRunVersion { get; set; }

    /// <summary>A remote screen request waiting for the person at the PC, and their answer.</summary>
    public TrayRemoteRequest? RemoteRequest { get; set; }
    public RemoteAnswerState? RemoteAnswer { get; set; }

    /// <summary>The server address that last worked (home or internet). Tried first next time.</summary>
    public string? ActiveServerUrl { get; set; }

    /// <summary>A fingerprint of the BitLocker recovery keys the server last confirmed (never the keys themselves).</summary>
    public string? AcceptedEscrowHash { get; set; }
    public string? LastEscrowHash { get; set; }

    /// <summary>The group's settings, as last sent by the server, and how applying them went.</summary>
    public PolicyPayload? Policy { get; set; }
    public PolicyReport? PolicyResult { get; set; }
    public bool PolicyResultSent { get; set; }

    /// <summary>The entries DeviceHaven owns in the PC's local Group Policy (key|value), and per-user policy values it wrote.</summary>
    public List<string> GpoMachine { get; set; } = [];
    public List<string> GpoUser { get; set; } = [];
    public List<string> UserPolicyValues { get; set; } = [];

    /// <summary>
    /// The PC's device policy as last sent by the server, and how applying it went. The entries DeviceHaven owns
    /// for it in local Group Policy (key|value), and the registry values it wrote (M|key|value or U|key|value),
    /// so it only ever changes or removes its own.
    /// </summary>
    public DevicePolicyPayload? DevicePolicy { get; set; }
    public DevicePolicyReport? DevicePolicyResult { get; set; }
    public bool DevicePolicyResultSent { get; set; }
    public List<string> DevicePolicyGpoMachine { get; set; } = [];
    public List<string> DevicePolicyGpoUser { get; set; } = [];
    public List<string> DevicePolicyLive { get; set; } = [];

    /// <summary>Machine settings a policy changed, and what they were before.</summary>
    public Dictionary<string, PolicyBackup> PolicyBackups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Printers, Wi-Fi networks and certificates DeviceHaven added (key and a fingerprint of how it
    /// was set up), so it only ever changes or removes its own.
    /// </summary>
    public Dictionary<string, string> ManagedPrinters { get; set; } = [];

    /// <summary>Lost mode, while it's on: the message, and the sign-in notice it replaced (put back when it ends).</summary>
    public LostState? Lost { get; set; }

    /// <summary>Accounts made administrators for a while, and when that ends.</summary>
    public List<TempAdmin> TempAdmins { get; set; } = [];
    public Dictionary<string, string> ManagedWifi { get; set; } = [];
    public List<string> ManagedCertificates { get; set; } = [];

    /// <summary>Apps people can install from the tray, as last sent by the server.</summary>
    public List<CatalogApp> SelfService { get; set; } = [];

    /// <summary>The Apps page of the DeviceHaven app: what's Available and Required here, and where each stands, as last sent by the server.</summary>
    public List<PortalApp> PortalApps { get; set; } = [];

    /// <summary>Tray requests waiting to go to the server.</summary>
    public List<SelfServiceRequest> SelfServiceRequests { get; set; } = [];

    /// <summary>Apps being installed right now (shown in the tray menu).</summary>
    public List<string> AppsInProgress { get; set; } = [];

    /// <summary>
    /// Adds a notification for the tray app, unless the admin has switched
    /// that kind off in the console (Agent settings).
    /// </summary>
    public void Notify(string kind, string title, string message)
    {
        var s = (Settings ?? AgentSettings.Default).Normalize();
        var on = kind switch
        {
            NotificationKinds.UpdatesInstalled or NotificationKinds.UpdatesInstalling => s.NotifyUpdates,
            NotificationKinds.Restart => s.NotifyRestart,
            NotificationKinds.Health => s.NotifyHealth,
            NotificationKinds.Message => s.NotifyMessages,
            _ => true,
        };
        if (!on) return;
        Notifications.Add(new TrayNotification(Guid.NewGuid(), kind, title, message, DateTimeOffset.UtcNow));
        Notifications.RemoveAll(n => n.CreatedAt < DateTimeOffset.UtcNow.AddDays(-7));
        if (Notifications.Count > 30) Notifications.RemoveRange(0, Notifications.Count - 30);
    }
}

/// <summary>A restart the admin asked for, or that installed updates need.</summary>
public sealed class RestartState
{
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public string? Reason { get; set; }
    public bool Initiated { get; set; }

    /// <summary>When the person chose to restart (from the restart planner); null until they pick.</summary>
    public DateTimeOffset? ScheduledFor { get; set; }

    /// <summary>An admin asked for this restart by a deadline: restart at the deadline whatever the ring says.</summary>
    public bool ForceAtDeadline { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentConfig))]
[JsonSerializable(typeof(AgentStateData))]
internal sealed partial class AgentJson : JsonSerializerContext;

/// <summary>
/// Files under %ProgramData%\DeviceHaven\Agent. On Windows the device token
/// is encrypted with the machine's DPAPI key, so it can't be copied to
/// another PC and reused.
/// </summary>
public sealed class AgentStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeviceHaven.Agent.DeviceToken.v1");
    private readonly string _dir;
    private readonly Lock _stateLock = new();

    public string DataDirectory => _dir;

    public AgentStore(string? directory = null)
    {
        _dir = directory ?? DefaultDirectory();
        Directory.CreateDirectory(_dir);
        if (OperatingSystem.IsWindows() && directory is null) LockDown(_dir);
        // Linux and macOS: only root may open the agent's folder (the token and settings are in it).
        if (!OperatingSystem.IsWindows() && directory is null && Environment.IsPrivilegedProcess)
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Only SYSTEM and Administrators may open the agent's folder. (ProgramData
    /// normally lets every user read, so the defaults aren't good enough.)
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void LockDown(string path)
    {
        try
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            }
            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // Not running elevated (e.g. a developer run); the installer sets the same rules.
        }
    }

    /// <summary>
    /// Windows: %ProgramData%\DeviceHaven\Agent. Linux: /var/lib/devicehaven-agent (the server, if it's on the same
    /// computer, has /var/lib/devicehaven). macOS: /Library/Application Support/DeviceHaven/Agent. A run that isn't
    /// root (a developer's) keeps its data next to the program. DEVICEHAVEN_AGENT_DATA overrides all of these.
    /// </summary>
    public static string DefaultDirectory()
    {
        if (Environment.GetEnvironmentVariable("DEVICEHAVEN_AGENT_DATA") is { Length: > 0 } custom) return custom;
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeviceHaven", "Agent");
        if (Environment.IsPrivilegedProcess && OperatingSystem.IsLinux()) return LinuxDataDirectory;
        if (Environment.IsPrivilegedProcess && OperatingSystem.IsMacOS()) return "/Library/Application Support/DeviceHaven/Agent";
        return Path.Combine(AppContext.BaseDirectory, "agent-data");
    }

    public const string LinuxDataDirectory = "/var/lib/devicehaven-agent";

    private string ConfigPath => Path.Combine(_dir, "agent.json");
    private string StatePath => Path.Combine(_dir, "state.json");
    private string TokenPath => Path.Combine(_dir, "device.token");

    public AgentConfig LoadConfig() =>
        File.Exists(ConfigPath)
            ? JsonSerializer.Deserialize(File.ReadAllText(ConfigPath), AgentJson.Default.AgentConfig) ?? new AgentConfig()
            : new AgentConfig();

    public void SaveConfig(AgentConfig config) =>
        WriteAtomic(ConfigPath, JsonSerializer.SerializeToUtf8Bytes(config, AgentJson.Default.AgentConfig));

    public AgentStateData LoadState() =>
        File.Exists(StatePath)
            ? JsonSerializer.Deserialize(File.ReadAllText(StatePath), AgentJson.Default.AgentStateData) ?? new AgentStateData()
            : new AgentStateData();

    public void SaveState(AgentStateData state)
    {
        lock (_stateLock) WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, AgentJson.Default.AgentStateData));
    }

    /// <summary>
    /// Changes the saved state safely while other parts of the agent (jobs,
    /// the tray connection) may be doing the same. Returns the saved state.
    /// </summary>
    public AgentStateData Update(Action<AgentStateData> change)
    {
        lock (_stateLock)
        {
            var state = LoadState();
            change(state);
            WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, AgentJson.Default.AgentStateData));
            return state;
        }
    }

    public AgentStateData ReadState()
    {
        lock (_stateLock) return LoadState();
    }

    /// <summary>Drops this PC's enrolment (token and identity) so it enrols again, for example with a new server.</summary>
    public void ForgetEnrolment()
    {
        if (File.Exists(TokenPath)) File.Delete(TokenPath);
        Update(s =>
        {
            s.DeviceId = null;
            s.ActiveServerUrl = null;
            s.LastInventoryHash = null;
            s.LastInventoryAt = null;
            s.AcceptedUpdatesHash = null;
            s.AcceptedEscrowHash = null;
            s.PolicyResultSent = false;
            s.PendingResults.Clear();
        });
    }

    public string? LoadToken()
    {
        if (!File.Exists(TokenPath)) return null;
        var bytes = File.ReadAllBytes(TokenPath);
        return Encoding.UTF8.GetString(OperatingSystem.IsWindows() ? Unprotect(bytes) : bytes);
    }

    public void SaveToken(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(token);
        WriteAtomic(TokenPath, OperatingSystem.IsWindows() ? Protect(bytes) : bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(TokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private const string SealedPrefix = "dpapi:";

    /// <summary>Wi-Fi passwords in the saved group settings are encrypted for this PC, like the device token.</summary>
    public static PolicyPayload SealSecrets(PolicyPayload policy)
    {
        if (!OperatingSystem.IsWindows() || policy.Wifi is null) return policy;
        var sealedWifi = new List<WifiSetting>();
        foreach (var w in policy.Wifi)
            sealedWifi.Add(w.Password is null || w.Password.StartsWith(SealedPrefix, StringComparison.Ordinal) ? w
                : w with { Password = SealedPrefix + Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(w.Password))) });
        return policy with { Wifi = sealedWifi };
    }

    public static string? OpenSecret(string? value)
    {
        if (value is null || !value.StartsWith(SealedPrefix, StringComparison.Ordinal) || !OperatingSystem.IsWindows()) return value;
        try { return Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(value[SealedPrefix.Length..]))); }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);

    [SupportedOSPlatform("windows")]
    private static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);

    private static void WriteAtomic(string path, byte[] content)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}

public sealed record RemoteAnswerState(Guid SessionId, bool Allow);

public sealed record LostState(string Message, DateTimeOffset Since, string? OldCaption, string? OldText);
