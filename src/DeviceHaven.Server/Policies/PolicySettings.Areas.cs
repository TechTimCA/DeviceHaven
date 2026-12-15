using DeviceHaven.Shared;

namespace DeviceHaven.Server.Policies;

/// <summary>
/// Privacy, browsers, security and sign-in settings. Each is a list made on request (not a static field), so the
/// catalog in PolicySettings.cs can take them in whatever order C# runs the two files' static fields.
/// Every value sits under a Windows policy key; values that Windows only keeps elsewhere stay out.
/// </summary>
public static partial class PolicySettings
{
    private const string DataCollection = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection";
    private const string CloudContent = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";
    private const string WinSystem = @"SOFTWARE\Policies\Microsoft\Windows\System";
    private const string WinSearch = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search";
    private const string WindowsAi = @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI";
    private const string Copilot = @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot";
    private const string EdgeKey = @"SOFTWARE\Policies\Microsoft\Edge";
    private const string ChromeKey = @"SOFTWARE\Policies\Google\Chrome";
    private const string Defender = @"SOFTWARE\Policies\Microsoft\Windows Defender";
    private const string ExploitGuard = Defender + @"\Windows Defender Exploit Guard";
    private const string Firewall = @"SOFTWARE\Policies\Microsoft\WindowsFirewall";
    private const string Terminal = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string Storage = @"SOFTWARE\Policies\Microsoft\Windows\RemovableStorageDevices";
    private const string Explorer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string Fve = @"SOFTWARE\Policies\Microsoft\FVE";
    private const string UserExplorer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string UserSystem = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    private const string WebAddress = @"^https?://[^\s|]{3,500}$";
    private const string WebAddressHelp = "a web address starting with https://";

    private static SettingOption[] Opt(params (string Value, string Label)[] options) => options.Select(o => new SettingOption(o.Value, o.Label)).ToArray();

    /// <summary>A setting with one managed state: on means this; "not managed" leaves it to the PC.</summary>
    private static PolicySettingDef One(string id, string area, string title, string help, string label, Func<IReadOnlyList<PolicyValue>> values, string? note = null) =>
        new(id, area, title, help, "choice", "on", Options: [new("on", label)], Note: note) { Values = _ => values() };

    private static (string Value, string Label, string Name, string Url)[] SearchEngines =>
    [
        ("google", "Google", "Google", "https://www.google.com/search?q={searchTerms}"),
        ("duckduckgo", "DuckDuckGo", "DuckDuckGo", "https://duckduckgo.com/?q={searchTerms}"),
        ("bing", "Bing", "Bing", "https://www.bing.com/search?q={searchTerms}"),
    ];

    private static PolicySettingDef HomePage(string id, string area, string key, string browser) =>
        new(id, area, "Home page and start page", $"{browser} opens this page and shows a Home button for it.", "text", "https://www.google.com",
            Pattern: WebAddress, MaxLength: 500, TextHelp: WebAddressHelp)
        {
            Values = v => [M(key, "HomepageLocation", v), M(key, "HomepageIsNewTabPage", 0), M(key, "ShowHomeButton", 1),
                M(key, "RestoreOnStartup", 4), M(key + @"\RestoreOnStartupURLs", "1", v)],
        };

    private static PolicySettingDef Search(string id, string area, string key) =>
        new(id, area, "Search engine", "What the address bar searches with. People can't change it.", "choice", "google",
            Options: SearchEngines.Select(e => new SettingOption(e.Value, e.Label)).ToList())
        {
            Values = v =>
            {
                var e = SearchEngines.First(x => x.Value == v);
                return [M(key, "DefaultSearchProviderEnabled", 1), M(key, "DefaultSearchProviderName", e.Name), M(key, "DefaultSearchProviderSearchURL", e.Url)];
            },
        };

    private static PolicySettingDef YouTube(string id, string area, string key) =>
        new(id, area, "YouTube Restricted Mode", "Hides videos YouTube flags as mature. People can't turn it off.", "choice", "2",
            Options: Opt(("1", "Moderate"), ("2", "Strict")))
        { Values = v => [M(key, "ForceYouTubeRestrict", N(v))] };

    private static PolicySettingDef Allowed(string id, string area, string title, string help, string key, string name, string def,
        int allowed, int notAllowed, string? note = null) =>
        new(id, area, title, help, "choice", def, Options: Opt(("blocked", "Not allowed"), ("allowed", "Allowed")), Note: note)
        { Values = v => [M(key, name, v == "allowed" ? allowed : notAllowed)] };

    private static PolicySettingDef NoExtensions(string id, string area, string key, string browser) =>
        One(id, area, "Extensions", $"Turns off every {browser} extension, and new ones can't be added.", "Not allowed",
            () => [M(key + @"\ExtensionInstallBlocklist", "1", "*")]);

    private static IEnumerable<PolicySettingDef> PrivacySettings() =>
    [
        new("diagnostic-data", Privacy, "Diagnostic data sent to Microsoft", "", "choice", "1",
            Options: Opt(("1", "Required only (the least Windows allows)"), ("3", "Required and optional")))
        { Values = v => [M(DataCollection, "AllowTelemetry", N(v))] },
        One("feedback-prompts", Privacy, "Feedback questions", "Windows doesn't pop up asking how it's doing.", "Off",
            () => [M(DataCollection, "DoNotShowFeedbackNotifications", 1)]),
        One("advertising-id", Privacy, "Advertising ID", "Apps can't use an ID to show personalised ads.", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1)]),
        One("tailored-experiences", Privacy, "Tailored experiences", "Microsoft doesn't use diagnostic data for tips and offers.", "Off",
            () => [U(CloudContent, "DisableTailoredExperiencesWithDiagnosticData", 1)]),
        One("activity-history", Privacy, "Activity history", "Windows doesn't keep or upload a timeline of apps and files used.", "Off",
            () => [M(WinSystem, "EnableActivityFeed", 0), M(WinSystem, "PublishUserActivities", 0), M(WinSystem, "UploadUserActivities", 0)]),
        One("location", Privacy, "Location", "Apps and Windows can't find where the PC is.", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1)], "Also stops Find my device and local weather."),
        One("start-web-search", Privacy, "Bing in Start search", "Searching in Start looks only at the PC.", "Off",
            () => [M(WinSearch, "DisableWebSearch", 1), M(WinSearch, "ConnectedSearchUseWeb", 0), U(@"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)]),
        One("recent-files", Privacy, "Recent files in Start and File Explorer", "", "Not listed",
            () => [U(UserExplorer, "NoRecentDocsHistory", 1)]),
        One("suggested-apps", Privacy, "Suggested apps", "No promoted apps installing themselves, and no app suggestions from other companies.", "Off",
            () => [M(CloudContent, "DisableWindowsConsumerFeatures", 1), U(CloudContent, "DisableThirdPartySuggestions", 1)],
            "Windows only fully honours this on Enterprise and Education; on Pro some suggestions can still appear."),
        One("windows-tips", Privacy, "Windows tips", "No tips about Windows features popping up.", "Off",
            () => [M(CloudContent, "DisableSoftLanding", 1)]),
        One("spotlight", Privacy, "Windows Spotlight", "No changing pictures, facts and offers on the lock screen and desktop.", "Off",
            () => [U(CloudContent, "DisableWindowsSpotlightFeatures", 1)]),
        One("copilot", Privacy, "Copilot in Windows", "", "Off",
            () => [M(Copilot, "TurnOffWindowsCopilot", 1), U(Copilot, "TurnOffWindowsCopilot", 1)],
            "Newer Windows ships Copilot as an app: remove it in your image too."),
        One("recall", Privacy, "Recall", "No snapshots of the screen on Copilot+ PCs.", "Off",
            () => [M(WindowsAi, "AllowRecallEnablement", 0), M(WindowsAi, "DisableAIDataAnalysis", 1), U(WindowsAi, "DisableAIDataAnalysis", 1)]),
        One("click-to-do", Privacy, "Click to Do", "The Copilot+ feature that acts on what's on screen.", "Off",
            () => [M(WindowsAi, "DisableClickToDo", 1)]),
        One("widgets", Privacy, "Widgets", "Removes the news and weather board.", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)]),
        One("game-recording", Privacy, "Xbox Game Bar recording", "", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0)]),
        One("onedrive", Privacy, "OneDrive", "OneDrive can't sync files.", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1)]),
    ];

    private static IEnumerable<PolicySettingDef> EdgeSettings() =>
    [
        HomePage("edge-homepage", Edge, EdgeKey, "Edge"),
        Search("edge-search", Edge, EdgeKey),
        new("edge-safesearch", Edge, "SafeSearch", "Google and Bing hide explicit results. People can't turn it off.", "choice", "strict",
            Options: Opt(("strict", "Strict"), ("moderate", "Moderate (Bing); strict on Google")))
        { Values = v => [M(EdgeKey, "ForceGoogleSafeSearch", 1), M(EdgeKey, "ForceBingSafeSearch", v == "strict" ? 2 : 1)] },
        YouTube("edge-youtube", Edge, EdgeKey),
        Allowed("edge-inprivate", Edge, "InPrivate windows", "Private windows don't keep history.", EdgeKey, "InPrivateModeAvailability", "blocked", 0, 1),
        Allowed("edge-passwords", Edge, "Saving passwords", "Not allowed suits people who use a password manager.", EdgeKey, "PasswordManagerEnabled", "blocked", 1, 0),
        Allowed("edge-signin", Edge, "Signing in to Edge", "Signing in syncs bookmarks and passwords to that account.", EdgeKey, "BrowserSignin", "blocked", 1, 0),
        NoExtensions("edge-extensions", Edge, EdgeKey, "Edge"),
        One("edge-first-run", Edge, "First-run screens", "Edge opens straight to the page, without its welcome screens.", "Skipped",
            () => [M(EdgeKey, "HideFirstRunExperience", 1)]),
        One("edge-new-tab", Edge, "New tab page", "", "Plain: no news feed or sponsored links",
            () => [M(EdgeKey, "NewTabPageContentEnabled", 0), M(EdgeKey, "NewTabPageHideDefaultTopSites", 1)]),
        One("edge-copilot", Edge, "Copilot sidebar", "", "Off", () => [M(EdgeKey, "HubsSidebarEnabled", 0)]),
        One("edge-shopping", Edge, "Shopping and recommendation pop-ups", "", "Off",
            () => [M(EdgeKey, "EdgeShoppingAssistantEnabled", 0), M(EdgeKey, "ShowRecommendationsEnabled", 0), M(EdgeKey, "PersonalizationReportingEnabled", 0)]),
        One("edge-smartscreen", Edge, "SmartScreen", "Warns about dangerous sites and downloads.", "On",
            () => [M(EdgeKey, "SmartScreenEnabled", 1), M(EdgeKey, "SmartScreenPuaEnabled", 1)]),
        One("edge-background", Edge, "Running in the background", "Startup boost and background apps.", "Off",
            () => [M(EdgeKey, "StartupBoostEnabled", 0), M(EdgeKey, "BackgroundModeEnabled", 0)]),
    ];

    private static IEnumerable<PolicySettingDef> ChromeSettings() =>
    [
        HomePage("chrome-homepage", Chrome, ChromeKey, "Chrome"),
        Search("chrome-search", Chrome, ChromeKey),
        One("chrome-safesearch", Chrome, "Google SafeSearch", "Google hides explicit results. People can't turn it off.", "Always on",
            () => [M(ChromeKey, "ForceGoogleSafeSearch", 1)]),
        YouTube("chrome-youtube", Chrome, ChromeKey),
        Allowed("chrome-incognito", Chrome, "Incognito windows", "Private windows don't keep history.", ChromeKey, "IncognitoModeAvailability", "blocked", 0, 1),
        Allowed("chrome-passwords", Chrome, "Saving passwords", "", ChromeKey, "PasswordManagerEnabled", "blocked", 1, 0),
        Allowed("chrome-signin", Chrome, "Signing in to Chrome", "", ChromeKey, "BrowserSignin", "blocked", 1, 0),
        NoExtensions("chrome-extensions", Chrome, ChromeKey, "Chrome"),
        new("chrome-safe-browsing", Chrome, "Safe Browsing", "Warns about dangerous sites and downloads.", "choice", "1",
            Options: Opt(("1", "Standard"), ("2", "Enhanced")))
        { Values = v => [M(ChromeKey, "SafeBrowsingProtectionLevel", N(v))] },
        One("chrome-background", Chrome, "Running in the background", "", "Off", () => [M(ChromeKey, "BackgroundModeEnabled", 0)]),
    ];

    private static IEnumerable<PolicySettingDef> SecuritySettings() =>
    [
        One("defender", Security, "Microsoft Defender", "Real-time protection, cloud protection and blocking of unwanted (PUA) apps stay on.", "On",
            () => [M(Defender + @"\Real-Time Protection", "DisableRealtimeMonitoring", 0), M(Defender + @"\Real-Time Protection", "DisableBehaviorMonitoring", 0),
                M(Defender, "PUAProtection", 1), M(Defender + @"\Spynet", "SpynetReporting", 2), M(Defender + @"\Spynet", "SubmitSamplesConsent", 1)],
            "Ignored on PCs that use another antivirus."),
        new("defender-cloud", Security, "Defender cloud protection level", "How hard Defender's cloud blocks files it hasn't seen before.", "choice", "2",
            Options: Opt(("2", "High"), ("4", "High plus"), ("6", "Zero tolerance (blocks anything unknown)")))
        { Values = v => [M(Defender + @"\MpEngine", "MpCloudBlockLevel", N(v))] },
        new("network-protection", Security, "Block dangerous websites", "Defender blocks known scam and malware sites in every browser and app.", "choice", "1",
            Options: Opt(("1", "Block"), ("2", "Audit only (log, don't block)")))
        { Values = v => [M(ExploitGuard + @"\Network Protection", "EnableNetworkProtection", N(v))] },
        new("controlled-folders", Security, "Ransomware protection for Documents and Pictures", "Only trusted apps can change files in protected folders.",
            "choice", "2", Options: Opt(("1", "Block"), ("2", "Audit only (log, don't block)")),
            Note: "Can stop older apps saving files. Try Audit first.")
        { Values = v => [M(ExploitGuard + @"\Controlled Folder Access", "EnableControlledFolderAccess", N(v))] },
        new("smartscreen", Security, "SmartScreen for apps and files", "Checks programs downloaded from the internet before they run.", "choice", "Warn",
            Options: Opt(("Warn", "Warn (people can still run them)"), ("Block", "Block")))
        { Values = v => [M(WinSystem, "EnableSmartScreen", 1), M(WinSystem, "ShellSmartScreenLevel", v)] },
        One("firewall", Security, "Windows Firewall", "On for every network, blocking incoming connections nothing asked for.", "On",
            () => [M(Firewall + @"\DomainProfile", "EnableFirewall", 1), M(Firewall + @"\PrivateProfile", "EnableFirewall", 1), M(Firewall + @"\PublicProfile", "EnableFirewall", 1),
                M(Firewall + @"\DomainProfile", "DefaultInboundAction", 1), M(Firewall + @"\PrivateProfile", "DefaultInboundAction", 1), M(Firewall + @"\PublicProfile", "DefaultInboundAction", 1)]),
        One("uac", Security, "User Account Control", "Admin changes ask first, on the secure desktop.", "On",
            () => [M(Sys, "EnableLUA", 1), M(Sys, "PromptOnSecureDesktop", 1)]),
        new("uac-admin-prompt", Security, "What admins see when something needs admin rights", "", "choice", "5",
            Options: Opt(("5", "Yes/No for apps that aren't part of Windows (normal)"), ("2", "Yes/No for everything"), ("1", "Their password, every time")))
        { Values = v => [M(Sys, "ConsentPromptBehaviorAdmin", N(v))] },
        One("uac-standard-users", Security, "Standard users asking for admin rights", "No admin password prompt for standard accounts: the request is simply refused.",
            "Refused", () => [M(Sys, "ConsentPromptBehaviorUser", 0)], "DeviceHaven's installs still work."),
        new("remote-desktop", Security, "Remote Desktop", "DeviceHaven's own remote screen works either way.", "choice", "off",
            Options: Opt(("off", "Off: nobody can connect"), ("on", "On, and people sign in before they see the PC (NLA)")))
        { Values = v => v == "off" ? [M(Terminal, "fDenyTSConnections", 1)] : [M(Terminal, "fDenyTSConnections", 0), M(Terminal, "UserAuthentication", 1)] },
        One("remote-assistance", Security, "Remote Assistance", "", "Off", () => [M(Terminal, "fAllowToGetHelp", 0)]),
        new("usb-storage", Security, "USB drives and memory cards", "Keyboards, mice and printers keep working.", "choice", "blocked",
            Options: Opt(("blocked", "Blocked"), ("read-only", "Read-only: files can be opened, not copied on")))
        {
            Values = v => v == "blocked" ? [M(Storage, "Deny_All", 1)]
                : [M(Storage + @"\{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}", "Deny_Write", 1)],
        },
        One("autoplay", Security, "AutoPlay", "USB sticks and discs don't start anything by themselves.", "Off",
            () => [M(Explorer, "NoDriveTypeAutoRun", 255), M(Explorer, "NoAutorun", 1)]),
        One("camera", Security, "Cameras", "", "Off", () => [M(@"SOFTWARE\Policies\Microsoft\Camera", "AllowCamera", 0)]),
        One("store", Security, "Microsoft Store app", "", "Off", () => [M(@"SOFTWARE\Policies\Microsoft\WindowsStore", "RemoveWindowsStore", 1)],
            "Windows only honours this on Enterprise and Education. DeviceHaven's app installs still work."),
        new("bitlocker-strength", Security, "BitLocker encryption strength", "Used when BitLocker encrypts a drive. Drives already encrypted stay as they are.",
            "choice", "7", Options: Opt(("7", "XTS-AES 256-bit"), ("6", "XTS-AES 128-bit (Windows' normal)")))
        {
            Values = v => [M(Fve, "EncryptionMethodWithXtsOs", N(v)), M(Fve, "EncryptionMethodWithXtsFdv", N(v)), M(Fve, "EncryptionMethodWithXtsRdv", v == "7" ? 4 : 3)],
        },
        new("bitlocker-pin", Security, "BitLocker PIN at start-up", "A PIN typed before Windows starts, on top of the PC's security chip (TPM).",
            "choice", "allowed", Options: Opt(("allowed", "Allowed: people can add one"), ("required", "Required")),
            Note: "Required applies when BitLocker is turned on. Drives encrypted without a PIN keep starting as before.")
        {
            Values = v => v == "required"
                ? [M(Fve, "UseAdvancedStartup", 1), M(Fve, "EnableBDEWithNoTPM", 0), M(Fve, "UseTPM", 0), M(Fve, "UseTPMPIN", 1), M(Fve, "UseTPMKey", 0), M(Fve, "UseTPMKeyPIN", 0)]
                : [M(Fve, "UseAdvancedStartup", 1), M(Fve, "EnableBDEWithNoTPM", 0), M(Fve, "UseTPM", 2), M(Fve, "UseTPMPIN", 2), M(Fve, "UseTPMKey", 2), M(Fve, "UseTPMKeyPIN", 2)],
        },
        One("printer-drivers", Security, "Printer drivers", "Closes the PrintNightmare hole.", "Only admins install them",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows NT\Printers\PointAndPrint", "RestrictDriverInstallationToAdministrators", 1)]),
        One("guest-shares", Security, "Network shares without a password", "PCs won't connect to shares that let anyone in.", "Not allowed",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth", 0)], "Some old NAS boxes need this."),
        One("llmnr", Security, "LLMNR name lookups", "An old way of finding PCs that attackers on the same network can abuse.", "Off",
            () => [M(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0)]),
    ];

    private static IEnumerable<PolicySettingDef> SignInSettings() =>
    [
        new("signin-title", SignIn, "Message before sign-in: title", "A notice people click OK on before they sign in. Set the text below too.",
            "text", "This PC is managed by DeviceHaven", MaxLength: 80, TextHelp: "up to 80 characters")
        { Values = v => [M(Sys, "LegalNoticeCaption", v)] },
        new("signin-text", SignIn, "Message before sign-in: text", "", "text", "Need help? Ask whoever looks after this PC.", MaxLength: 500,
            TextHelp: "up to 500 characters")
        { Values = v => [M(Sys, "LegalNoticeText", v)] },
        One("hide-last-user", SignIn, "Last person's name at sign-in", "", "Hidden", () => [M(Sys, "DontDisplayLastUserName", 1)]),
        One("ctrl-alt-del", SignIn, "Ctrl+Alt+Del before sign-in", "A fake sign-in screen can't catch passwords.", "Required", () => [M(Sys, "DisableCAD", 0)]),
        One("fast-user-switching", SignIn, "Switching users without signing out", "", "Not allowed", () => [M(Sys, "HideFastUserSwitching", 1)]),
        new("microsoft-accounts", SignIn, "Microsoft accounts", "", "choice", "1",
            Options: Opt(("1", "Can't add new ones (existing ones still work)"), ("3", "Blocked: can't add or sign in with one")),
            Note: "With Blocked, anyone who signs in with a Microsoft account now can't sign in at all. Check first.")
        { Values = v => [M(Sys, "NoConnectedUser", N(v))] },
        One("lock-screen-camera", SignIn, "Camera on the lock screen", "", "Off", () => [M(@"SOFTWARE\Policies\Microsoft\Windows\Personalization", "NoLockScreenCamera", 1)]),
        One("lock-screen-notifications", SignIn, "Notifications on the lock screen", "", "Off",
            () => [U(@"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotificationOnLockScreen", 1)]),
        One("block-settings", SignIn, "Settings and Control Panel", "People can't open either.", "Blocked", () => [U(UserExplorer, "NoControlPanel", 1)],
            "Applies to admins too; you can still change things from DeviceHaven."),
        new("settings-pages", SignIn, "Hide pages in Settings", "Hide some Settings pages, or show only some. For example hide:windowsupdate;recovery",
            "text", "hide:windowsupdate;recovery", Pattern: @"^(hide|showonly):[a-z0-9\-.]+(;[a-z0-9\-.]+)*$", MaxLength: 500,
            TextHelp: "hide: or showonly: then page names separated by ; such as hide:windowsupdate;recovery",
            Note: "Page names are the ms-settings: names, listed in Microsoft's documentation.")
        { Values = v => [M(Explorer, "SettingsPageVisibility", v.ToLowerInvariant())] },
        One("block-task-manager", SignIn, "Task Manager", "", "Blocked", () => [U(UserSystem, "DisableTaskMgr", 1)]),
        One("block-regedit", SignIn, "Registry Editor", "", "Blocked", () => [U(UserSystem, "DisableRegistryTools", 1)]),
        One("block-cmd", SignIn, "Command Prompt", "Batch files still run. DeviceHaven's scripts aren't affected.", "Blocked",
            () => [U(WinSystem, "DisableCMD", 2)]),
        One("block-run", SignIn, "The Run box (Windows+R)", "", "Blocked", () => [U(UserExplorer, "NoRun", 1)]),
        One("screen-saver-change", SignIn, "Changing the screen saver", "", "Not allowed", () => [U(UserSystem, "NoDispScrSavPage", 1)]),
        One("theme-change", SignIn, "Changing the theme", "", "Not allowed", () => [U(UserExplorer, "NoThemesTab", 1)]),
    ];
}
