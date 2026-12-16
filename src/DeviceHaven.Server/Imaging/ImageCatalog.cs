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
            "PCs on the same network pass Windows and Store downloads to each other, never to strangers on the internet. Saves internet bandwidth at sites with many PCs.",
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
        new("long-status", "System", "Show detailed status messages",
            "Start-up, sign-in and shut-down say what Windows is doing (\"Applying Group Policy...\") instead of \"Please wait\". Handy when a PC is slow to start.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus", 1)]),
        new("no-first-logon-animation", "System", "Skip the \"Hi\" animation at first sign-in",
            "People see the desktop sooner the first time they sign in. Windows still sets up their profile in the background.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\System", "EnableFirstLogonAnimation", 0)]),
        new("no-hibernate", "System", "Turn off hibernation",
            "Frees the disk space hiberfil.sys takes (as much as the PC's memory). Laptops then can't hibernate when the battery runs low; they sleep instead.",
            [Dword("SYSTEM", @"ControlSet001\Control\Power", "HibernateEnabled", 0), Dword("SYSTEM", @"ControlSet001\Control\Power", "HibernateEnabledDefault", 0)]),
        new("ps-remote-signed", "System", "Let PowerShell scripts run (RemoteSigned)",
            "Scripts made on the PC run; downloaded scripts must be signed. Without this, double-clicking a .ps1 or running one from a shortcut is blocked. DeviceHaven's own scripts run either way.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\PowerShell", "EnableScripts", 1), Text("SOFTWARE", @"Policies\Microsoft\Windows\PowerShell", "ExecutionPolicy", "RemoteSigned")]),
        new("no-sticky-keys-prompt", "System", "Don't offer Sticky Keys when Shift is pressed five times",
            "Stops the Sticky Keys question popping up during games and fast typing. Sticky Keys can still be turned on in Settings, Accessibility.",
            [Text("DEFAULTUSER", @"Control Panel\Accessibility\StickyKeys", "Flags", "506")]),
        new("no-tap-to-click", "System", "Touchpad: no tap to click",
            "Tapping the touchpad doesn't click; press it down instead. Stops stray clicks while typing on laptops. People can turn it back on in Settings.",
            [Dword("DEFAULTUSER", @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "TapsEnabled", 0)]),

        // Microsoft apps and services
        new("no-copilot", "Microsoft apps and services", "Turn off Copilot in Windows",
            "Removes the Copilot button and Win+C. Copilot in Edge and Microsoft 365 apps is separate.",
            [
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
                Dword("DEFAULTUSER", @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
            ]),
        new("no-onedrive", "Microsoft apps and services", "Turn off OneDrive",
            "OneDrive can't sync files and doesn't ask people to sign in. Leave this off if your organization keeps files in OneDrive.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1)]),
        new("no-teams-chat", "Microsoft apps and services", "Don't install the personal Teams (Chat) app",
            "Windows 11 adds Microsoft Teams (free) for each new user. This stops that. Teams for work or school is a separate app.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Communications", "ConfigureChatAutoInstall", 0)]),
        new("no-cloud-content", "Microsoft apps and services", "No Microsoft content from the cloud",
            "Windows doesn't download extra content Microsoft picks, such as promoted Start pins and suggested apps on new accounts.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows\CloudContent", "DisableCloudOptimizedContent", 1)]),
        new("no-game-dvr", "Microsoft apps and services", "Turn off game recording (Game DVR)",
            "Xbox Game Bar can't record games in the background, which can slow PCs down. Game Bar itself stays unless you remove it.",
            [
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0),
                Dword("DEFAULTUSER", @"System\GameConfigStore", "GameDVR_Enabled", 0),
                Dword("DEFAULTUSER", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0),
            ]),
        new("edge-no-desktop-icon", "Microsoft Edge", "No Edge shortcut on the desktop",
            "Edge doesn't put its icon on the desktop when it installs or updates.",
            [Dword("SOFTWARE", @"Policies\Microsoft\EdgeUpdate", "CreateDesktopShortcutDefault", 0)]),

        // Security and remote access
        new("remote-desktop", "Security and remote access", "Turn on Remote Desktop",
            "People in the Administrators or Remote Desktop Users group can connect to the PC with Remote Desktop (port 3389). The firewall lets it in on domain and private networks, not public ones. Sign-in still needs the account's password (Network Level Authentication).",
            [
                Dword("SYSTEM", @"ControlSet001\Control\Terminal Server", "fDenyTSConnections", 0),
                Dword("SYSTEM", @"ControlSet001\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication", 1),
                Dword("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\DomainProfile\Services\RemoteDesktop", "Enabled", 1),
                Text("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\DomainProfile\Services\RemoteDesktop", "RemoteAddresses", "*"),
                Dword("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\StandardProfile\Services\RemoteDesktop", "Enabled", 1),
                Text("SOFTWARE", @"Policies\Microsoft\WindowsFirewall\StandardProfile\Services\RemoteDesktop", "RemoteAddresses", "*"),
            ]),
        new("no-autorun", "Security and remote access", "Turn off AutoRun and AutoPlay",
            "Nothing starts by itself when a USB drive, CD or phone is plugged in, a common way malware spreads.",
            [
                Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255),
                Dword("SOFTWARE", @"Policies\Microsoft\Windows\Explorer", "NoAutoplayfornonVolume", 1),
            ]),
        new("no-llmnr", "Security and remote access", "Turn off multicast name resolution (LLMNR)",
            "PCs stop asking the whole network for names DNS doesn't know, which attackers answer to steal passwords. Fine wherever DNS works.",
            [Dword("SOFTWARE", @"Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0)]),
        new("lsa-protection", "Security and remote access", "Protect saved sign-ins (LSA protection)",
            "Windows keeps sign-in secrets in a protected process that tools like Mimikatz can't read. Some old smart card or password tools may stop working.",
            [Dword("SYSTEM", @"ControlSet001\Control\Lsa", "RunAsPPL", 1)]),
        new("smb-signing", "Security and remote access", "Require signed file sharing (SMB signing)",
            "The PC only uses file shares that sign their traffic, so nobody can tamper with it on the way. Very old NAS boxes may stop working.",
            [Dword("SYSTEM", @"ControlSet001\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 1)]),
        new("hide-last-user", "Security and remote access", "Don't show the last person's name at sign-in",
            "The sign-in screen asks for a user name instead of showing who used the PC last. Common on shared and front-desk PCs.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\System", "DontDisplayLastUserName", 1)]),
        new("ctrl-alt-del", "Security and remote access", "Press Ctrl+Alt+Del to sign in",
            "People press Ctrl+Alt+Delete before signing in, which only Windows can answer, so a fake sign-in screen can't catch passwords.",
            [Dword("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Policies\System", "DisableCAD", 0)]),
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
