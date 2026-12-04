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
/// <summary>A Windows feature (DISM's name) offered as a tick box.</summary>
public sealed record KnownFeature(string Name, string Title, string Description);

/// <summary>A Windows capability (Features on Demand) an after-install step can add.</summary>
public sealed record KnownCapability(string Name, string Title);

public static class ImageCatalog
{
    /// <summary>Features worth turning on. Ones an edition doesn't have are skipped with a note in the build log.</summary>
    public static readonly IReadOnlyList<KnownFeature> FeaturesOn =
    [
        new("NetFx3", ".NET Framework 3.5", "For older programs that ask for it. Comes from the ISO."),
        new("Containers-DisposableClientVM", "Windows Sandbox", "A throwaway Windows to open a doubtful download safely. Pro and above."),
        new("Microsoft-Windows-Subsystem-Linux", "Windows Subsystem for Linux", "Run Linux tools. Needs Virtual Machine Platform too."),
        new("VirtualMachinePlatform", "Virtual Machine Platform", "Needed by WSL 2 and Android apps."),
        new("Microsoft-Hyper-V-All", "Hyper-V", "Run virtual machines. Pro and above."),
        new("HypervisorPlatform", "Windows Hypervisor Platform", "Lets VirtualBox and VMware run alongside Hyper-V."),
        new("TelnetClient", "Telnet client", "Test whether a network port answers."),
        new("TFTP", "TFTP client", "For copying files to network gear like switches."),
    ];

    /// <summary>Features worth turning off.</summary>
    public static readonly IReadOnlyList<KnownFeature> FeaturesOff =
    [
        new("Recall", "Recall", "Screen snapshots on Copilot+ PCs, removed rather than just switched off."),
        new("MicrosoftWindowsPowerShellV2Root", "PowerShell 2.0", "An old version attackers use to slip past security. Newer Windows no longer has it."),
        new("SMB1Protocol", "SMB 1.0 file sharing", "Old, unsafe file sharing. Off already in Windows 11; this makes sure."),
        new("WorkFolders-Client", "Work Folders", "A file sync for old company servers, rarely used."),
        new("Printing-XPSServices-Features", "XPS printing", "The Microsoft XPS Document Writer printer."),
        new("WindowsMediaPlayer", "Windows Media Player (legacy)", "The old player; the new Media Player app is separate."),
        new("FaxServicesClientPackage", "Windows Fax and Scan", ""),
    ];

    /// <summary>Capabilities an after-install step can add from Windows Update.</summary>
    public static readonly IReadOnlyList<KnownCapability> Capabilities =
    [
        new("OpenSSH.Server~~~~0.0.1.0", "OpenSSH server (sign in to the PC with ssh)"),
        new("Rsat.*", "All Remote Server Administration Tools"),
        new("Rsat.ActiveDirectory.DS-LDS.Tools~~~~0.0.1.0", "Active Directory tools"),
        new("Rsat.GroupPolicy.Management.Tools~~~~0.0.1.0", "Group Policy Management"),
        new("Rsat.Dns.Tools~~~~0.0.1.0", "DNS server tools"),
        new("Rsat.DHCP.Tools~~~~0.0.1.0", "DHCP server tools"),
        new("Print.Management.Console~~~~0.0.1.0", "Print Management"),
        new("App.WirelessDisplay.Connect~~~~0.0.1.0", "Wireless display (cast to this PC)"),
        new("XPS.Viewer~~~~0.0.1.0", "XPS Viewer"),
        new("Media.WindowsMediaPlayer~~~~0.0.12.0", "Windows Media Player (legacy)"),
    ];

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
        new("no-start-tips", "Start, taskbar and File Explorer", "No tips or new-app recommendations in Start", "Start's Recommended area shows only people's own files.",
            [Dword("DEFAULTUSER", Advanced, "Start_IrisRecommendations", 0)]),
        new("end-task", "Start, taskbar and File Explorer", "End task on the taskbar", "Right-click an app on the taskbar to close it when it hangs.",
            [Dword("DEFAULTUSER", Advanced + @"\TaskbarDeveloperSettings", "TaskbarEndTask", 1)]),
        new("show-hidden", "Start, taskbar and File Explorer", "Show hidden files", "Handy for whoever looks after the PC; leave off for everyone else.",
            [Dword("DEFAULTUSER", Advanced, "Hidden", 1)]),
        new("clock-seconds", "Start, taskbar and File Explorer", "Show seconds on the clock", "",
            [Dword("DEFAULTUSER", Advanced, "ShowSecondsInSystemClock", 1)]),
        new("numlock-on", "Start, taskbar and File Explorer", "Num Lock on after signing in", "",
            [Text("DEFAULTUSER", @"Control Panel\Keyboard", "InitialKeyboardIndicators", "2")]),

        // System
        new("no-fast-startup", "System", "Turn off Fast Startup",
            "Shut down really shuts down, so updates and drivers apply cleanly.",
            [Dword("SYSTEM", @"ControlSet001\Control\Session Manager\Power", "HiberbootEnabled", 0)]),
        new("no-auto-encryption", "System", "Don't turn on device encryption by itself",
            "Windows 11 encrypts some PCs during setup and keeps the key in a Microsoft account. Leave this off if you want that.",
            [Dword("SYSTEM", @"ControlSet001\Control\BitLocker", "PreventDeviceEncryption", 1)]),
        new("lan-update-sharing", "System", "Share updates only with PCs on this network",
            "PCs pass Windows and Store downloads to each other at home, never to strangers on the internet.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 1)]),
        new("long-paths", "System", "Allow long file paths", "Some developer tools and deep folders need paths over 260 characters.",
            [Dword("SYSTEM", @"ControlSet001\Control\FileSystem", "LongPathsEnabled", 1)]),

        // Microsoft Edge (these are policies, so Edge says it's managed by your organization)
        new("edge-no-first-run", "Microsoft Edge", "Skip Edge's welcome screens", "Edge opens straight to a page the first time. Edge then says it's managed by your organization.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Edge", "HideFirstRunExperience", 1)]),
        new("edge-no-shopping", "Microsoft Edge", "Turn off Edge's shopping offers", "No coupons and price comparisons popping up on shopping sites.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled", 0)]),
        new("edge-no-background", "Microsoft Edge", "Edge doesn't run when it's closed", "No start-up boost or background running, so it stops using memory when closed.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Edge", "StartupBoostEnabled", 0), Dword("SOFTWARE", @"Policies\Microsoft\Edge", "BackgroundModeEnabled", 0)]),
        new("edge-no-sidebar", "Microsoft Edge", "Hide Edge's sidebar", "",
            [Dword("SOFTWARE", @"Policies\Microsoft\Edge", "HubsSidebarEnabled", 0)]),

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
