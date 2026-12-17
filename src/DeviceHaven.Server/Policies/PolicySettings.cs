using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Policies;

/// <summary>One choice in a setting's list.</summary>
public sealed record SettingOption(string Value, string Label);

/// <summary>
/// A setting a policy can enforce. Kind says what value it takes:
/// number (whole number from Min to Max, in Unit), choice (one of Options), hours ("8-17": two hours of the day)
/// or text (matching Pattern, at most MaxLength characters; TextHelp says what's wanted, in words; Upper: stored in capitals).
/// Leaving a setting out of a policy means "not managed".
/// </summary>
public sealed record PolicySettingDef(string Id, string Area, string Title, string Help, string Kind, string Default,
    int Min = 0, int Max = 0, string? Unit = null, IReadOnlyList<SettingOption>? Options = null, string? Pattern = null, string? Note = null,
    int MaxLength = 100, bool Upper = false, string? TextHelp = null)
{
    [JsonIgnore] internal Func<string, IReadOnlyList<PolicyValue>> Values { get; init; } = _ => [];

    /// <summary>
    /// Whether the setting has a Disabled state, as a Group Policy setting does: it has one managed state (its
    /// only choice) and writes only on/off numbers, so Disabled writes each of them the other way round.
    /// </summary>
    [JsonIgnore]
    public bool CanDisable => Kind == "choice" && Options is { Count: 1 } && Values(Options[0].Value) is { Count: > 0 } v
        && v.All(x => x.Type == "DWORD" && x.Data is "0" or "1");

    /// <summary>What the setting writes with this value; Disabled writes its one state's numbers flipped.</summary>
    public IReadOnlyList<PolicyValue> ValuesFor(string value) => value == PolicySettings.Disabled
        ? CanDisable ? Values(Options![0].Value).Select(x => x with { Data = x.Data == "1" ? "0" : "1" }).ToList() : []
        : Values(value);
}

public sealed record PolicyArea(string Id, string Title, string Help);

/// <summary>
/// The settings DeviceHaven policies can enforce. Every one is a Windows policy (the same values gpedit.msc
/// writes), so Windows greys it out on the PC. Screen lock, power and Windows Update are here; the other
/// areas are in PolicySettings.Areas.cs.
/// </summary>
public static partial class PolicySettings
{
    public const string Lock = "lock", Power = "power", Updates = "updates",
        Privacy = "privacy", Edge = "edge", Chrome = "chrome", Security = "security", SignIn = "signin";

    public static readonly IReadOnlyList<PolicyArea> Areas =
    [
        new(Lock, "Screen lock", "When the PC locks itself, and the screen saver."),
        new(Power, "Power", "When the screen turns off and the PC sleeps or hibernates, what the lid and buttons do, battery levels and the power plan."),
        new(Updates, "Windows Update", "How Windows installs updates, when it may restart, and how long it waits."),
        new(Privacy, "Privacy and Windows extras", "What Windows sends Microsoft, and the ads, suggestions and extras it adds."),
        new(Edge, "Microsoft Edge", "Home page, search, safe browsing and what people can change in Edge."),
        new(Chrome, "Google Chrome", "The same for Chrome, on PCs that have it."),
        new(Security, "Security", "Defender, firewall, SmartScreen, admin prompts, Remote Desktop, USB drives and BitLocker."),
        new(SignIn, "Sign-in and restrictions", "The sign-in screen, accounts, and parts of Windows people can't open."),
    ];

    private const string Sys = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string Desktop = @"SOFTWARE\Policies\Microsoft\Windows\Control Panel\Desktop";
    private const string PowerKey = @"SOFTWARE\Policies\Microsoft\Power\PowerSettings";
    private const string Wu = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string Au = Wu + @"\AU";

    // Windows power setting GUIDs.
    private const string ScreenOffGuid = "3C0BC021-C8A8-4E07-A973-6B14CBCB2B7E";
    private const string SleepGuid = "29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA";
    private const string LidGuid = "5CA83367-6E45-459F-A27B-476B1D01C936";
    private const string PowerButtonGuid = "7648EFA3-DD9C-4E3E-B566-50F929386280";
    private const string SleepButtonGuid = "96996BC0-AD50-47EC-923B-6F41874DD9EB";
    private const string StartPowerGuid = "A7066653-8D6C-40A8-910E-A1F54B84C7E5";
    private const string HibernateGuid = "9D7815A6-7EE4-497E-8888-515A05F02364";
    private const string UnattendedGuid = "7BC4A2F9-D8FC-4469-B07B-33EB785AACA0";
    private const string HybridGuid = "94AC6D29-73CE-41A6-809F-6363BA21B47E";
    private const string StandbyGuid = "ABFC2519-3608-4C2A-94EA-171B0ED546AB";
    private const string CriticalActionGuid = "637EA02F-BBCB-4015-8E2C-A1C7B9C0B546";
    private const string CriticalLevelGuid = "9A66D8D7-4FF7-4EF9-B5A2-5A326CA2A469";
    private const string LowLevelGuid = "8183BA9A-E910-48DA-8769-14AE6DC1170A";
    private const string LowActionGuid = "D8742DCB-3E6A-4B3C-B3FE-374623CDCF06";
    private const string LowNotifyGuid = "BCDED951-187B-4D05-BCCC-F7E51960C258";
    private const string WakePasswordGuid = "0E796BDB-100D-47D6-A2D5-F7D2DAA51F51";

    private static PolicyValue M(string key, string name, int value) => new(false, key, name, "DWORD", value.ToString(CultureInfo.InvariantCulture));
    private static PolicyValue M(string key, string name, string value) => new(false, key, name, "SZ", value);
    private static PolicyValue U(string key, string name, string value) => new(true, key, name, "SZ", value);
    private static PolicyValue U(string key, string name, int value) => new(true, key, name, "DWORD", value.ToString(CultureInfo.InvariantCulture));
    private static int N(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static readonly IReadOnlyList<SettingOption> PowerActions =
        [new("0", "Do nothing"), new("1", "Sleep"), new("2", "Hibernate"), new("3", "Shut down")];

    private static PolicySettingDef PowerMinutes(string id, string title, string guid, bool battery, string def, string help) =>
        new(id, Power, title, help, "number", def, 0, 600, "minutes", Note: "0 means never.")
        { Values = v => [M($@"{PowerKey}\{guid}", battery ? "DCSettingIndex" : "ACSettingIndex", N(v) * 60)] };

    private static PolicySettingDef PowerAction(string id, string title, string guid, bool battery, string def, string help = "",
        IReadOnlyList<SettingOption>? options = null) =>
        new(id, Power, title, help, "choice", def, Options: options ?? PowerActions)
        { Values = v => [M($@"{PowerKey}\{guid}", battery ? "DCSettingIndex" : "ACSettingIndex", N(v))] };

    /// <summary>A power setting Windows keeps in seconds, chosen here in minutes.</summary>
    private static PolicySettingDef PowerSeconds(string id, string title, string guid, bool battery, string def, int max, string help, string? note = null) =>
        new(id, Power, title, help, "number", def, 0, max, "minutes", Note: note ?? "0 means never.")
        { Values = v => [M($@"{PowerKey}\{guid}", battery ? "DCSettingIndex" : "ACSettingIndex", N(v) * 60)] };

    private static PolicySettingDef PowerNumber(string id, string title, string guid, bool battery, string def, int min, int max, string unit, string help) =>
        new(id, Power, title, help, "number", def, min, max, unit)
        { Values = v => [M($@"{PowerKey}\{guid}", battery ? "DCSettingIndex" : "ACSettingIndex", N(v))] };

    private static readonly IReadOnlyList<SettingOption> OnOff = [new("1", "On"), new("0", "Off")];
    private static readonly IReadOnlyList<SettingOption> StartPowerActions = [new("0", "Sleep"), new("1", "Hibernate"), new("2", "Shut down")];

    public static readonly IReadOnlyList<PolicySettingDef> All =
    [
        // ---------- Screen lock ----------
        new("lock-after", Lock, "Lock after no use", "The PC locks itself after this long with no mouse or keyboard, whoever is signed in.",
            "number", "10", 1, 599, "minutes")
        { Values = v => [M(Sys, "InactivityTimeoutSecs", N(v) * 60)] },
        new("screen-saver", Lock, "Screen saver", "Which screen saver everyone gets, or none.", "choice", "scrnsave.scr",
            Options: [new("off", "No screen saver"), new("scrnsave.scr", "Blank screen"), new("PhotoScreensaver.scr", "Photos"),
                new("Bubbles.scr", "Bubbles"), new("Mystify.scr", "Mystify"), new("Ribbons.scr", "Ribbons")])
        { Values = v => v == "off" ? [U(Desktop, "ScreenSaveActive", "0")] : [U(Desktop, "ScreenSaveActive", "1"), U(Desktop, "SCRNSAVE.EXE", v)] },
        new("screen-saver-after", Lock, "Screen saver starts after", "Used when a screen saver is on.", "number", "10", 1, 599, "minutes")
        { Values = v => [U(Desktop, "ScreenSaveTimeOut", (N(v) * 60).ToString(CultureInfo.InvariantCulture))] },
        new("screen-saver-password", Lock, "Password to leave the screen saver", "", "choice", "1",
            Options: [new("1", "Required"), new("0", "Not required")])
        { Values = v => [U(Desktop, "ScreenSaverIsSecure", v)] },
        new("wake-password", Lock, "Password after sleep", "Whether people sign in again when the PC wakes up.", "choice", "1",
            Options: [new("1", "Required"), new("0", "Not required")])
        { Values = v => [M($@"{PowerKey}\{WakePasswordGuid}", "ACSettingIndex", N(v)), M($@"{PowerKey}\{WakePasswordGuid}", "DCSettingIndex", N(v))] },

        // ---------- Power ----------
        PowerMinutes("screen-off-plugged", "Turn off the screen when plugged in", ScreenOffGuid, false, "15", ""),
        PowerMinutes("screen-off-battery", "Turn off the screen on battery", ScreenOffGuid, true, "5", ""),
        PowerMinutes("sleep-plugged", "Sleep when plugged in", SleepGuid, false, "30", ""),
        PowerMinutes("sleep-battery", "Sleep on battery", SleepGuid, true, "15", ""),
        PowerAction("lid-plugged", "Closing the lid when plugged in", LidGuid, false, "1",
            "What a laptop does when its lid is closed while charging. \"Do nothing\" keeps it running with the lid shut, for a docked laptop with its own screen."),
        PowerAction("lid-battery", "Closing the lid on battery", LidGuid, true, "1", "What a laptop does when its lid is closed on battery."),
        PowerAction("button-plugged", "Power button when plugged in", PowerButtonGuid, false, "3", "What pressing the power button does while plugged in. Holding it down still forces the PC off."),
        PowerAction("button-battery", "Power button on battery", PowerButtonGuid, true, "3", "What pressing the power button does on battery."),
        PowerAction("sleep-button-plugged", "Sleep button when plugged in", SleepButtonGuid, false, "1", "What the sleep key on the keyboard does while plugged in, on keyboards that have one."),
        PowerAction("sleep-button-battery", "Sleep button on battery", SleepButtonGuid, true, "1", "What the sleep key does on battery."),
        PowerAction("start-power-plugged", "Start menu power button when plugged in", StartPowerGuid, false, "0",
            "What the main power choice in the Start menu does while plugged in.", StartPowerActions),
        PowerAction("start-power-battery", "Start menu power button on battery", StartPowerGuid, true, "0", "The same on battery.", StartPowerActions),
        PowerSeconds("hibernate-plugged", "Hibernate when plugged in", HibernateGuid, false, "180", 1440,
            "After this long asleep, the PC saves everything to disk and turns off completely, so it uses no power. It needs hibernation turned on in Windows."),
        PowerSeconds("hibernate-battery", "Hibernate on battery", HibernateGuid, true, "60", 1440, "The same on battery: protects a sleeping laptop from running flat."),
        PowerSeconds("unattended-sleep-plugged", "Sleep after waking on its own, plugged in", UnattendedGuid, false, "2", 600,
            "When the PC wakes by itself (for updates or a scheduled task) and nobody uses it, how soon it goes back to sleep.", "0 means it stays awake."),
        PowerSeconds("unattended-sleep-battery", "Sleep after waking on its own, on battery", UnattendedGuid, true, "2", 600, "The same on battery.", "0 means it stays awake."),
        PowerAction("hybrid-sleep-plugged", "Hybrid sleep when plugged in", HybridGuid, false, "1",
            "Sleep that also saves everything to disk, so nothing is lost if the power goes off while the PC sleeps. Mostly for desktops.", OnOff),
        PowerAction("hybrid-sleep-battery", "Hybrid sleep on battery", HybridGuid, true, "0", "The same on battery.", OnOff),
        PowerAction("standby-plugged", "Allow sleep when plugged in", StandbyGuid, false, "1",
            "Off: the PC can't sleep at all while plugged in (sleep disappears from the power menu), for PCs that must stay reachable.", OnOff),
        PowerAction("standby-battery", "Allow sleep on battery", StandbyGuid, true, "1", "The same on battery.", OnOff),
        PowerNumber("low-battery-level", "Low battery level", LowLevelGuid, true, "10", 0, 100, "%", "Below this charge, Windows warns that the battery is low (and does the low battery action)."),
        PowerAction("low-battery-action", "Low battery action", LowActionGuid, true, "0", "What the laptop does when the battery reaches the low level."),
        PowerAction("low-battery-warning", "Low battery warning", LowNotifyGuid, true, "1", "Whether Windows shows a warning at the low level.", OnOff),
        PowerNumber("critical-battery-level", "Critical battery level", CriticalLevelGuid, true, "5", 0, 100, "%", "Below this charge, Windows does the critical battery action."),
        PowerAction("critical-battery-action", "Critical battery action", CriticalActionGuid, true, "2",
            "What the laptop does when the battery is nearly empty. Hibernate keeps everything open without losing work."),
        new("power-plan", Power, "Power plan", "The power plan every PC uses. People can't switch to another one.", "choice", "381b4222-f694-41f0-9685-ff5bb260df2e",
            Options: [new("381b4222-f694-41f0-9685-ff5bb260df2e", "Balanced"), new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "High performance"),
                new("a1841308-3541-4fab-bc81-f71556f20b4a", "Power saver")],
            Note: "On PCs using Modern Standby (most recent laptops), Windows only offers Balanced.")
        { Values = v => [M(PowerKey, "ActivePowerScheme", v)] },

        // ---------- Windows Update ----------
        new("updates-auto", Updates, "Automatic updates", "Whether Windows downloads and installs updates by itself.", "choice", "install",
            Options: [new("install", "Download and install automatically"), new("download", "Download, then ask to install"),
                new("notify", "Ask before downloading"), new("off", "Off: no automatic updates")],
            Note: "Not used on PCs where DeviceHaven installs Windows updates itself (Windows Update control).")
        {
            Values = v => v switch
            {
                "off" => [M(Au, "NoAutoUpdate", 1)],
                "notify" => [M(Au, "NoAutoUpdate", 0), M(Au, "AUOptions", 2)],
                "download" => [M(Au, "NoAutoUpdate", 0), M(Au, "AUOptions", 3)],
                _ => [M(Au, "NoAutoUpdate", 0), M(Au, "AUOptions", 4), M(Au, "ScheduledInstallDay", 0), M(Au, "ScheduledInstallTime", 3)],
            },
        },
        new("active-hours", Updates, "Don't restart for updates between", "Windows won't restart to finish updates in these hours. Up to 18 hours.",
            "hours", "8-18")
        {
            Values = v =>
            {
                var (start, end) = Hours(v)!.Value;
                return [M(Wu, "SetActiveHours", 1), M(Wu, "ActiveHoursStart", start), M(Wu, "ActiveHoursEnd", end)];
            },
        },
        new("delay-quality", Updates, "Wait before monthly updates", "Monthly and security updates arrive this many days after Microsoft releases them.",
            "number", "3", 0, 30, "days")
        { Values = v => [M(Wu, "DeferQualityUpdates", 1), M(Wu, "DeferQualityUpdatesPeriodInDays", N(v))] },
        new("delay-feature", Updates, "Wait before new Windows versions", "Feature updates arrive this many days after release.",
            "number", "30", 0, 365, "days")
        { Values = v => [M(Wu, "DeferFeatureUpdates", 1), M(Wu, "DeferFeatureUpdatesPeriodInDays", N(v))] },
        new("deadline-quality", Updates, "Restart deadline for monthly updates",
            "After this many days Windows restarts to finish an update, even if nobody does. People are warned first.",
            "number", "7", 0, 30, "days")
        { Values = v => [M(Wu, "SetComplianceDeadline", 1), M(Wu, "ConfigureDeadlineForQualityUpdates", N(v)), M(Wu, "ConfigureDeadlineGracePeriod", 2)] },
        new("deadline-feature", Updates, "Restart deadline for new Windows versions", "", "number", "14", 0, 30, "days")
        { Values = v => [M(Wu, "SetComplianceDeadline", 1), M(Wu, "ConfigureDeadlineForFeatureUpdates", N(v)), M(Wu, "ConfigureDeadlineGracePeriodForFeatureUpdates", 2)] },
        new("pause-updates", Updates, "Pausing updates", "Whether people can pause updates in Settings.", "choice", "blocked",
            Options: [new("blocked", "Not allowed")])
        { Values = _ => [M(Wu, "SetDisablePauseUXAccess", 1)] },
        new("stay-on-version", Updates, "Stay on a Windows 11 version",
            "New Windows versions stop at this one until you change it. Monthly security updates keep coming.",
            "text", "25H2", Pattern: @"^\d{2}H[12]$", MaxLength: 4, Upper: true, TextHelp: "a version like 25H2")
        { Values = v => [M(Wu, "TargetReleaseVersion", 1), M(Wu, "ProductVersion", "Windows 11"), M(Wu, "TargetReleaseVersionInfo", v.ToUpperInvariant())] },
        new("drivers", Updates, "Drivers from Windows Update", "", "choice", "blocked", Options: [new("blocked", "Not allowed")])
        { Values = _ => [M(Wu, "ExcludeWUDriversInQualityUpdate", 1)] },

        .. PrivacySettings(), .. EdgeSettings(), .. ChromeSettings(), .. SecuritySettings(), .. SignInSettings(),
    ];

    private static readonly Dictionary<string, PolicySettingDef> ById = All.ToDictionary(s => s.Id, StringComparer.Ordinal);

    public static PolicySettingDef? Find(string id) => ById.GetValueOrDefault(id);

    /// <summary>The stored value of a setting that's Disabled (see PolicySettingDef.CanDisable).</summary>
    public const string Disabled = "~disabled";

    /// <summary>Whether a setting is a User Configuration one: everything it writes is for the person signed in (HKCU).</summary>
    public static bool IsUserSetting(string id, string value) => Find(id) is { } d && d.ValuesFor(value) is { Count: > 0 } v && v.All(x => x.User);

    /// <summary>Settings that hand updates back to Windows: left out where DeviceHaven installs Windows updates itself.</summary>
    public static readonly IReadOnlySet<string> ConflictWithUpdateControl = new HashSet<string>(StringComparer.Ordinal) { "updates-auto" };

    /// <summary>The value in its stored form, or null when it isn't a value this setting takes.</summary>
    public static string? Normalize(string id, string? value)
    {
        if (Find(id) is not { } s || value is null) return null;
        value = value.Trim();
        if (value == Disabled) return s.CanDisable ? Disabled : null;
        switch (s.Kind)
        {
            case "number":
                return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= s.Min && n <= s.Max
                    ? n.ToString(CultureInfo.InvariantCulture) : null;
            case "choice":
                return s.Options!.FirstOrDefault(o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase))?.Value;
            case "hours":
                return Hours(value) is { } h ? $"{h.Start}-{h.End}" : null;
            case "text":
                return value.Length > 0 && value.Length <= s.MaxLength && !value.Any(char.IsControl)
                    && (s.Pattern is null || Regex.IsMatch(value, s.Pattern, RegexOptions.IgnoreCase))
                    ? (s.Upper ? value.ToUpperInvariant() : value) : null;
            default:
                return null;
        }
    }

    /// <summary>"8-18": a start and end hour, at most 18 hours apart (Windows' limit), across midnight allowed.</summary>
    public static (int Start, int End)? Hours(string value)
    {
        var m = HoursShape().Match(value);
        if (!m.Success) return null;
        var start = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var end = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (start > 23 || end > 23 || start == end || (end - start + 24) % 24 > 18) return null;
        return (start, end);
    }

    /// <summary>Why a value isn't right for the setting, in words, or null.</summary>
    public static string? Problem(string id, string? value)
    {
        if (Find(id) is not { } s) return $"There's no setting called {id}.";
        if (Normalize(id, value) is not null) return null;
        return s.Kind switch
        {
            "number" => $"{s.Title}: a whole number from {s.Min} to {s.Max}{(s.Unit is null ? "" : " " + s.Unit)}.",
            "hours" => $"{s.Title}: two different hours, at most 18 hours apart.",
            "text" => $"{s.Title}: {s.TextHelp ?? $"at most {s.MaxLength} characters"}.",
            _ when value?.Trim() == Disabled => $"{s.Title} has no Disabled state: pick one of its choices.",
            _ => $"{s.Title}: pick one of the choices.",
        };
    }

    [GeneratedRegex(@"^(\d{1,2})-(\d{1,2})$")]
    private static partial Regex HoursShape();
}
