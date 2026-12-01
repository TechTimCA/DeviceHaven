using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>One setting you can switch on for an image, and the registry values it writes into the image.</summary>
public sealed record ImageTweak(string Id, string Group, string Title, string Description, IReadOnlyList<RegistryValue> Values);

/// <summary>An app Windows installs for every new user, which you can leave out of the image.</summary>
public sealed record KnownApp(string Name, string Title, bool SuggestRemoving);

/// <summary>
/// The settings and apps offered when you build an image. Every change is a plain registry
/// value or a provisioned app removal made to the image itself before it's ever installed,
/// so nothing has to run on the PC afterwards.
/// Hives: SOFTWARE and SYSTEM are the machine; DEFAULTUSER is the template every new user's settings start from.
/// </summary>
public static class ImageCatalog
{
    private static RegistryValue Dword(string hive, string path, string name, int value) => new(hive, path, name, "DWORD", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static RegistryValue Text(string hive, string path, string name, string value) => new(hive, path, name, "SZ", value);

    private const string Cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    public static readonly IReadOnlyList<ImageTweak> Tweaks =
    [
        // Privacy and ads
        new("no-suggested-apps", "Privacy and ads", "Stop suggested apps and ads",
            "No promoted apps installing themselves, no suggestions in Start, Settings or the lock screen.",
            [
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
                Dword("DEFAULTUSER", Cdm, "ContentDeliveryAllowed", 0),
                Dword("DEFAULTUSER", Cdm, "OemPreInstalledAppsEnabled", 0),
                Dword("DEFAULTUSER", Cdm, "PreInstalledAppsEnabled", 0),
                Dword("DEFAULTUSER", Cdm, "SilentInstalledAppsEnabled", 0),
                Dword("DEFAULTUSER", Cdm, "SoftLandingEnabled", 0),
                Dword("DEFAULTUSER", Cdm, "SystemPaneSuggestionsEnabled", 0),
                Dword("DEFAULTUSER", Cdm, "SubscribedContent-338388Enabled", 0),
                Dword("DEFAULTUSER", Cdm, "SubscribedContent-338389Enabled", 0),
                Dword("DEFAULTUSER", Cdm, "SubscribedContent-338393Enabled", 0),
                Dword("DEFAULTUSER", Cdm, "SubscribedContent-353694Enabled", 0),
                Dword("DEFAULTUSER", Cdm, "SubscribedContent-353696Enabled", 0),
                Dword("DEFAULTUSER", Cdm, "RotatingLockScreenOverlayEnabled", 0),
            ]),
        new("min-telemetry", "Privacy and ads", "Send Microsoft only required diagnostic data",
            "The lowest level Windows 11 Home and Pro allow.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 1)]),
        new("no-ad-id", "Privacy and ads", "Turn off the advertising ID",
            "Apps can't use an ID to show you personalised ads.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1)]),
        new("no-tailored", "Privacy and ads", "Turn off tailored experiences",
            "Microsoft doesn't use diagnostic data for tips and offers.",
            [Dword("DEFAULTUSER", @"Software\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1)]),
        new("no-web-search", "Privacy and ads", "Keep Bing out of Start search",
            "Searching in Start looks only at the PC.",
            [Dword("DEFAULTUSER", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)]),
        new("no-recall", "Privacy and ads", "Turn off Recall",
            "No snapshots of the screen on Copilot+ PCs.",
            [
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement", 0),
            ]),
        new("no-widgets", "Privacy and ads", "Turn off Widgets",
            "Removes the news and weather board.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)]),
        new("no-finish-setup", "Privacy and ads", "Skip \"Let's finish setting up your device\"",
            "No reminder screens asking people to sign up for Microsoft services.",
            [Dword("DEFAULTUSER", @"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0)]),

        // Start, taskbar and File Explorer
        new("taskbar-left", "Start, taskbar and File Explorer", "Start button on the left", "The Windows 10 layout.",
            [Dword("DEFAULTUSER", Advanced, "TaskbarAl", 0)]),
        new("search-icon", "Start, taskbar and File Explorer", "Search as an icon, not a box", "Takes less room on the taskbar.",
            [Dword("DEFAULTUSER", @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 1)]),
        new("no-task-view", "Start, taskbar and File Explorer", "Hide the Task View button", "",
            [Dword("DEFAULTUSER", Advanced, "ShowTaskViewButton", 0)]),
        new("file-extensions", "Start, taskbar and File Explorer", "Show file extensions", "See .pdf, .exe and so on in File Explorer.",
            [Dword("DEFAULTUSER", Advanced, "HideFileExt", 0)]),
        new("explorer-this-pc", "Start, taskbar and File Explorer", "File Explorer opens to This PC", "",
            [Dword("DEFAULTUSER", Advanced, "LaunchTo", 1)]),
        new("classic-menu", "Start, taskbar and File Explorer", "Full right-click menu", "No \"Show more options\" step.",
            [Text("DEFAULTUSER", @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", "")]),

        // System
        new("no-fast-startup", "System", "Turn off Fast Startup",
            "Shut down really shuts down, so updates and drivers apply cleanly.",
            [Dword("SYSTEM", @"ControlSet001\Control\Session Manager\Power", "HiberbootEnabled", 0)]),
        new("no-auto-encryption", "System", "Don't turn on device encryption by itself",
            "Windows 11 encrypts some PCs during setup and keeps the key in a Microsoft account. Leave this off if you want that.",
            [Dword("SYSTEM", @"ControlSet001\Control\BitLocker", "PreventDeviceEncryption", 1)]),
        new("no-device-apps", "System", "Don't download device makers' apps",
            "Stops printers, mice and so on pulling in their own apps from Windows Update.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork", 1)]),
    ];

    /// <summary>
    /// Apps Windows 11 installs for every user. The Store, App Installer (winget, which DeviceHaven
    /// uses to install and update apps) and the parts other apps depend on are never removed.
    /// </summary>
    public static readonly IReadOnlyList<KnownApp> Apps =
    [
        new("Clipchamp.Clipchamp", "Clipchamp video editor", true),
        new("Microsoft.BingNews", "News", true),
        new("Microsoft.BingSearch", "Bing Search", true),
        new("Microsoft.BingWeather", "Weather", false),
        new("Microsoft.Copilot", "Copilot", false),
        new("Microsoft.GamingApp", "Xbox app", true),
        new("Microsoft.GetHelp", "Get Help", false),
        new("Microsoft.MicrosoftOfficeHub", "Microsoft 365 (Office) hub", true),
        new("Microsoft.MicrosoftSolitaireCollection", "Solitaire Collection", true),
        new("Microsoft.MicrosoftStickyNotes", "Sticky Notes", false),
        new("Microsoft.OutlookForWindows", "Outlook (new)", false),
        new("Microsoft.PowerAutomateDesktop", "Power Automate", true),
        new("Microsoft.Todos", "Microsoft To Do", true),
        new("Microsoft.Windows.DevHome", "Dev Home", true),
        new("Microsoft.WindowsAlarms", "Clock", false),
        new("Microsoft.WindowsCamera", "Camera", false),
        new("Microsoft.WindowsFeedbackHub", "Feedback Hub", true),
        new("Microsoft.WindowsSoundRecorder", "Sound Recorder", false),
        new("Microsoft.Xbox.TCUI", "Xbox TCUI", true),
        new("Microsoft.XboxGamingOverlay", "Xbox Game Bar", true),
        new("Microsoft.XboxIdentityProvider", "Xbox Identity Provider", true),
        new("Microsoft.XboxSpeechToTextOverlay", "Xbox speech to text", true),
        new("Microsoft.YourPhone", "Phone Link", false),
        new("Microsoft.ZuneMusic", "Media Player", false),
        new("Microsoft.ZuneVideo", "Movies & TV", true),
        new("MicrosoftCorporationII.MicrosoftFamily", "Family Safety", true),
        new("MicrosoftCorporationII.QuickAssist", "Quick Assist", false),
        new("MSTeams", "Microsoft Teams (personal)", true),
        new("Microsoft.Windows.Photos", "Photos", false),
        new("Microsoft.Paint", "Paint", false),
        new("Microsoft.ScreenSketch", "Snipping Tool", false),
        new("Microsoft.WindowsCalculator", "Calculator", false),
        new("Microsoft.WindowsNotepad", "Notepad", false),
        new("Microsoft.WindowsTerminal", "Terminal", false),
    ];

    /// <summary>Never removed, whatever the image says: DeviceHaven needs winget, and these keep other apps working.</summary>
    public static readonly IReadOnlyList<string> Protected = ImageRules.ProtectedApps;

    public static IEnumerable<RegistryValue> ValuesFor(IEnumerable<string> tweakIds)
    {
        var chosen = tweakIds.ToHashSet(StringComparer.Ordinal);
        return Tweaks.Where(t => chosen.Contains(t.Id)).SelectMany(t => t.Values);
    }
}
