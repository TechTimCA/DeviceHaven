using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>One choice in a setting's drop-down. Several registry values can be filled from one choice: "8|18" fills {v0} and {v1}.</summary>
public sealed record PolicyChoice(string Value, string Label);

/// <summary>The value a setting asks for. Number values are multiplied by <see cref="Scale"/> (minutes to seconds, say).</summary>
public sealed record PolicyParam(string Kind, string Label, string Default, int Min = 0, int Max = 0,
    IReadOnlyList<PolicyChoice>? Choices = null, int Scale = 1, string? Pattern = null, string? Placeholder = null);

/// <summary>
/// A setting kept on a group's PCs through local Group Policy. Values may hold {value}, {v0} or {v1},
/// filled from the setting's parameter. <see cref="Locked"/>: every value is a Windows policy, so
/// Windows greys the setting out and says it's managed by your organization.
/// </summary>
public sealed record PolicySetting(string Id, string Group, string Title, string Description, IReadOnlyList<RegistryValue> Values,
    PolicyParam? Param = null, string? Note = null)
{
    public bool Locked => Values.All(v => PolicyCatalog.IsPolicyPath(v));
}

/// <summary>
/// Settings a group can keep on its PCs. Each one is written to the PC's local Group Policy
/// (Registry.pol), exactly as gpedit.msc would, using the official policy wherever Windows has one.
/// Stored on a group as "id" or "id=value".
/// </summary>
public static partial class PolicyCatalog
{
    private static RegistryValue M(string path, string name, int value) => new("SOFTWARE", path, name, "DWORD", value.ToString(CultureInfo.InvariantCulture));
    private static RegistryValue MS(string path, string name, string value) => new("SOFTWARE", path, name, "SZ", value);
    private static RegistryValue MD(string path, string name, string template) => new("SOFTWARE", path, name, "DWORD", template);
    private static RegistryValue S(string path, string name, int value) => new("SYSTEM", path, name, "DWORD", value.ToString(CultureInfo.InvariantCulture));
    private static RegistryValue U(string path, string name, int value) => new("DEFAULTUSER", path, name, "DWORD", value.ToString(CultureInfo.InvariantCulture));
    private static RegistryValue US(string path, string name, string value) => new("DEFAULTUSER", path, name, "SZ", value);

    private const string Sys = @"Microsoft\Windows\CurrentVersion\Policies\System";
    private const string Defender = @"Policies\Microsoft\Windows Defender";
    private const string Asr = Defender + @"\Windows Defender Exploit Guard\ASR";
    private const string Fw = @"Policies\Microsoft\WindowsFirewall";
    private const string Wu = @"Policies\Microsoft\Windows\WindowsUpdate";
    private const string Search = @"Policies\Microsoft\Windows\Windows Search";
    private const string Edge = @"Policies\Microsoft\Edge";
    private const string Chrome = @"Policies\Google\Chrome";
    private const string Firefox = @"Policies\Mozilla\Firefox";
    private const string Wsc = @"Policies\Microsoft\Windows Defender Security Center\Enterprise Customization";
    private const string Ts = @"Policies\Microsoft\Windows NT\Terminal Services";
    private const string Power = @"Policies\Microsoft\Power\PowerSettings";
    private const string Csp = @"Microsoft\Windows\CurrentVersion\PersonalizationCSP";
    private const string Cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    private static PolicyParam Minutes(string label, string def, int min, int max) => new("number", label, def, min, max, Scale: 60);
    private static PolicyParam Text(string label, string placeholder, string? pattern = null) => new("text", label, "", Pattern: pattern, Placeholder: placeholder);
    private static PolicyParam Pick(string label, string def, params (string Value, string Label)[] choices) =>
        new("choice", label, def, Choices: choices.Select(c => new PolicyChoice(c.Value, c.Label)).ToList());
    private const string Url = @"^https?://[^\s|]{3,500}$";

    private static IReadOnlyList<RegistryValue> AsrRule(string guid) => [MD(Asr, "ExploitGuard_ASR_Rules", "1"), MS(Asr + @"\Rules", guid, "{value}")];
    private static readonly PolicyParam AsrMode = Pick("Mode", "1", ("1", "Block"), ("6", "Warn (the person can allow it)"), ("2", "Audit only (log, don't block)"));

    private static IReadOnlyList<RegistryValue> PowerSetting(string guid, string side) => [MD($@"{Power}\{guid}", side, "{value}")];

    public static readonly IReadOnlyList<PolicySetting> Items =
    [
        // ---------- Managed by (your name on the PC) ----------
        new("wsc-company", "Managed by", "Your name in Windows Security",
            "Windows Security shows \"managed by\" your name, with a contact card on its pages and in its notifications.",
            [MS(Wsc, "CompanyName", "{value}"), M(Wsc, "EnableInAppCustomization", 1), M(Wsc, "EnableForToasts", 1)],
            Text("Name shown", "Example Family IT")),
        new("wsc-phone", "Managed by", "Support phone in Windows Security", "Shown on the contact card.", [MS(Wsc, "Phone", "{value}")], Text("Phone", "403-555-0100")),
        new("wsc-email", "Managed by", "Support email in Windows Security", "Shown on the contact card.", [MS(Wsc, "Email", "{value}")], Text("Email", "help@example.com", @"^[^\s@|]+@[^\s@|]+$")),
        new("wsc-url", "Managed by", "Support website in Windows Security", "Shown on the contact card.", [MS(Wsc, "URL", "{value}")], Text("Website", "https://help.example.com", Url)),
        new("legal-notice-title", "Managed by", "Message title before sign-in", "A notice people must click OK on before they sign in.",
            [MS(Sys, "LegalNoticeCaption", "{value}")], Text("Title", "This PC is managed by Example Family IT")),
        new("legal-notice-text", "Managed by", "Message text before sign-in", "Use with the title above.",
            [MS(Sys, "LegalNoticeText", "{value}")], Text("Text", "Need help? Call 403-555-0100.")),
        new("about-support", "Managed by", "Support name in Settings > System > About",
            "Fills the Support box with your name. Windows has no lock for it, so Group Policy puts it back if changed.",
            [MS(@"Microsoft\Windows\CurrentVersion\OEMInformation", "Manufacturer", "{value}")], Text("Name", "Example Family IT")),
        new("about-support-phone", "Managed by", "Support phone in Settings > System > About", "",
            [MS(@"Microsoft\Windows\CurrentVersion\OEMInformation", "SupportPhone", "{value}")], Text("Phone", "403-555-0100")),
        new("about-support-url", "Managed by", "Support website in Settings > System > About", "",
            [MS(@"Microsoft\Windows\CurrentVersion\OEMInformation", "SupportURL", "{value}")], Text("Website", "https://help.example.com", Url)),

        // ---------- Microsoft Defender ----------
        new("defender-on", "Microsoft Defender", "Defender protection on",
            "Real-time protection, cloud protection and blocking of unwanted (PUA) apps stay on.",
            [M(Defender + @"\Real-Time Protection", "DisableRealtimeMonitoring", 0), M(Defender + @"\Real-Time Protection", "DisableBehaviorMonitoring", 0),
             M(Defender, "PUAProtection", 1), M(Defender + @"\Spynet", "SpynetReporting", 2), M(Defender + @"\Spynet", "SubmitSamplesConsent", 1)]),
        new("defender-cloud-level", "Microsoft Defender", "Cloud protection level", "How hard Defender's cloud blocks files it hasn't seen before.",
            [MD(Defender + @"\MpEngine", "MpCloudBlockLevel", "{value}")],
            Pick("Level", "2", ("2", "High"), ("4", "High plus"), ("6", "Zero tolerance (blocks anything unknown)"))),
        new("defender-signatures", "Microsoft Defender", "Check for virus definitions every few hours", "On top of Windows Update.",
            [MD(Defender + @"\Signature Updates", "SignatureUpdateInterval", "{value}")], new PolicyParam("number", "Hours", "4", 1, 24)),
        new("network-protection", "Microsoft Defender", "Block dangerous websites (network protection)",
            "Defender blocks connections to known scam and malware sites in every browser and app.",
            [MD(Defender + @"\Windows Defender Exploit Guard\Network Protection", "EnableNetworkProtection", "{value}")],
            Pick("Mode", "1", ("1", "Block"), ("2", "Audit only"))),
        new("controlled-folders", "Microsoft Defender", "Ransomware protection for Documents and Pictures (controlled folder access)",
            "Only trusted apps can change files in protected folders.",
            [MD(Defender + @"\Windows Defender Exploit Guard\Controlled Folder Access", "EnableControlledFolderAccess", "{value}")],
            Pick("Mode", "2", ("1", "Block"), ("2", "Audit only")), "Can stop older apps saving files. Try Audit first and check the Defender log."),
        new("asr-office-children", "Microsoft Defender", "Office apps can't start other programs", "Attack surface reduction rule.", AsrRule("D4F940AB-401B-4EFC-AADC-AD5F3C50688A"), AsrMode),
        new("asr-office-macros", "Microsoft Defender", "Office macros can't call Windows directly", "Attack surface reduction rule.", AsrRule("92E97FA1-2EDF-4476-BDD6-9DD0B4DDDC7B"), AsrMode),
        new("asr-email", "Microsoft Defender", "Block programs and scripts in email attachments", "Attack surface reduction rule.", AsrRule("BE9BA2D9-53EA-4CDC-84E5-9B1EEEE46550"), AsrMode),
        new("asr-lsass", "Microsoft Defender", "Block password theft from Windows (LSASS)", "Attack surface reduction rule.", AsrRule("9E6C4E1F-7D60-472F-BA1A-A39EF669E4B2"), AsrMode),
        new("asr-usb", "Microsoft Defender", "Block unsigned programs running from USB sticks", "Attack surface reduction rule.", AsrRule("B2B3F03D-6A65-4F7B-A9C7-1C7EF74A9BA4"), AsrMode),
        new("asr-obfuscated", "Microsoft Defender", "Block disguised (obfuscated) scripts", "Attack surface reduction rule.", AsrRule("5BEB7EFE-FD9A-4556-801D-275E5FFC04CC"), AsrMode),
        new("asr-ransomware", "Microsoft Defender", "Advanced ransomware protection", "Attack surface reduction rule.", AsrRule("C1DB55AB-C21A-4637-BB3F-A12568109D35"), AsrMode),

        // ---------- Firewall and network ----------
        new("firewall-on", "Firewall and network", "Firewall on",
            "Windows Firewall stays on for domain, private and public networks, and blocks incoming connections nothing asked for.",
            [M(Fw + @"\DomainProfile", "EnableFirewall", 1), M(Fw + @"\PrivateProfile", "EnableFirewall", 1), M(Fw + @"\PublicProfile", "EnableFirewall", 1),
             M(Fw + @"\DomainProfile", "DefaultInboundAction", 1), M(Fw + @"\PrivateProfile", "DefaultInboundAction", 1), M(Fw + @"\PublicProfile", "DefaultInboundAction", 1)]),
        new("smb1-off", "Firewall and network", "Turn off SMBv1 file sharing",
            "The old file-sharing protocol WannaCry spread through. Nothing current needs it.",
            [S(@"ControlSet001\Services\LanmanServer\Parameters", "SMB1", 0)]),
        new("smb-signing", "Firewall and network", "Require signed file sharing (SMB signing)",
            "Stops file-sharing traffic being tampered with.",
            [S(@"ControlSet001\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 1), S(@"ControlSet001\Services\LanmanServer\Parameters", "RequireSecuritySignature", 1)],
            Note: "Very old NAS boxes may stop working."),
        new("insecure-guest-off", "Firewall and network", "No guest access to network shares",
            "PCs won't connect to shares that allow anyone in without a password.",
            [M(@"Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth", 0)]),
        new("llmnr-off", "Firewall and network", "Turn off LLMNR name lookups",
            "Stops an old way of finding PCs that attackers on the same network can abuse.",
            [M(@"Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0)]),
        new("delivery-optimization", "Firewall and network", "Share updates only with PCs on this network",
            "Windows Update doesn't upload pieces of updates to strangers on the internet.",
            [MD(@"Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", "{value}")],
            Pick("Sharing", "1", ("1", "Only PCs on my network"), ("0", "No sharing at all"))),

        // ---------- Sign-in and lock screen ----------
        new("lock-idle", "Sign-in and lock screen", "Lock the PC when it's not used",
            "The PC locks itself after this long with no mouse or keyboard.",
            [MD(Sys, "InactivityTimeoutSecs", "{value}")], Minutes("Minutes", "15", 1, 120)),
        new("screensaver-lock", "Screen saver and appearance", "Screen saver with password",
            "Each person's screen saver comes on after this long and asks for their password.",
            [US(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop", "ScreenSaveActive", "1"),
             US(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop", "ScreenSaverIsSecure", "1"),
             US(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop", "ScreenSaveTimeOut", "{value}")], Minutes("Minutes", "10", 1, 120)),
        new("screensaver-choice", "Screen saver and appearance", "Which screen saver", "",
            [US(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop", "SCRNSAVE.EXE", "{value}")],
            Pick("Screen saver", "scrnsave.scr", ("scrnsave.scr", "Blank"), ("PhotoScreensaver.scr", "Photos"), ("Bubbles.scr", "Bubbles"), ("Ribbons.scr", "Ribbons"), ("Mystify.scr", "Mystify"))),
        new("screensaver-off", "Screen saver and appearance", "No screen saver", "",
            [US(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop", "ScreenSaveActive", "0")]),
        new("screensaver-no-change", "Screen saver and appearance", "People can't change the screen saver", "",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "NoDispScrSavPage", 1)]),
        new("wallpaper", "Screen saver and appearance", "Desktop wallpaper", "Everyone gets this picture and can't change it.",
            [M(Csp, "DesktopImageStatus", 1), MS(Csp, "DesktopImagePath", "{value}"), MS(Csp, "DesktopImageUrl", "{value}")],
            Text("Picture (path on the PC, or a web address)", @"C:\Windows\Web\Wallpaper\Windows\img0.jpg", @"^([A-Za-z]:\\|\\\\|https?://)[^|]{3,400}\.(jpg|jpeg|png|bmp)$"),
            "A web address is downloaded by Windows. A path must exist on each PC (put it in your image, or use a package)."),
        new("lock-screen-picture", "Screen saver and appearance", "Lock screen picture", "Everyone sees this picture on the lock screen and can't change it.",
            [M(Csp, "LockScreenImageStatus", 1), MS(Csp, "LockScreenImagePath", "{value}"), MS(Csp, "LockScreenImageUrl", "{value}")],
            Text("Picture (path on the PC, or a web address)", @"C:\Windows\Web\Screen\img100.jpg", @"^([A-Za-z]:\\|\\\\|https?://)[^|]{3,400}\.(jpg|jpeg|png|bmp)$")),
        new("no-theme-change", "Screen saver and appearance", "People can't change the theme", "",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoThemesTab", 1)]),
        new("no-lock-notifications", "Screen saver and appearance", "No notifications on the lock screen", "",
            [U(@"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotificationOnLockScreen", 1)]),

        new("require-cad", "Sign-in and lock screen", "Press Ctrl+Alt+Del to sign in", "A fake sign-in screen can't catch passwords.",
            [M(Sys, "DisableCAD", 0)]),
        new("hide-last-user", "Sign-in and lock screen", "Don't show the last person's name at sign-in", "",
            [M(Sys, "DontDisplayLastUserName", 1)]),
        new("no-fast-user-switching", "Sign-in and lock screen", "No switching users without signing out", "",
            [M(Sys, "HideFastUserSwitching", 1)]),
        new("block-ms-accounts", "Sign-in and lock screen", "Block Microsoft accounts",
            "People can't add or sign in with a Microsoft account; local and work accounts only.",
            [M(Sys, "NoConnectedUser", 3)], Note: "Anyone who signs in with a Microsoft account now can't sign in at all. Check first."),
        new("wake-password", "Sign-in and lock screen", "Ask for a password after sleep", "",
            [M($@"{Power}\0e796bdb-100d-47d6-a2d5-f7d2daa51f51", "ACSettingIndex", 1), M($@"{Power}\0e796bdb-100d-47d6-a2d5-f7d2daa51f51", "DCSettingIndex", 1)]),
        new("no-lock-camera", "Sign-in and lock screen", "No camera on the lock screen", "",
            [M(@"Policies\Microsoft\Windows\Personalization", "NoLockScreenCamera", 1)]),

        // ---------- User Account Control ----------
        new("uac-on", "User Account Control", "User Account Control on", "Admin changes ask first, on the secure desktop.",
            [M(Sys, "EnableLUA", 1), M(Sys, "PromptOnSecureDesktop", 1)]),
        new("uac-admin-prompt", "User Account Control", "What admins see when something needs admin rights", "",
            [MD(Sys, "ConsentPromptBehaviorAdmin", "{value}")],
            Pick("Prompt", "5", ("5", "Yes/No for apps that aren't part of Windows (normal)"), ("2", "Yes/No for everything"), ("1", "Ask for their password every time"))),
        new("uac-users-no-elevate", "User Account Control", "Standard users can't run things as admin",
            "No admin password prompt for standard accounts: the request is simply refused. DeviceHaven installs still work.",
            [M(Sys, "ConsentPromptBehaviorUser", 0)]),

        // ---------- Windows Update ----------
        new("wu-target-version", "Windows Update", "Stay on a Windows 11 version",
            "Feature updates stop at this version until you change it. Security updates keep coming.",
            [M(Wu, "TargetReleaseVersion", 1), MS(Wu, "ProductVersion", "Windows 11"), MS(Wu, "TargetReleaseVersionInfo", "{value}")],
            new PolicyParam("text", "Version", "25H2", Pattern: @"^\d{2}H[12]$", Placeholder: "25H2")),
        new("wu-defer-feature", "Windows Update", "Wait before feature updates", "New Windows versions arrive this many days after release.",
            [M(Wu, "DeferFeatureUpdates", 1), MD(Wu, "DeferFeatureUpdatesPeriodInDays", "{value}")], new PolicyParam("number", "Days", "90", 0, 365)),
        new("wu-defer-quality", "Windows Update", "Wait before monthly updates", "Monthly and security updates arrive this many days after release.",
            [M(Wu, "DeferQualityUpdates", 1), MD(Wu, "DeferQualityUpdatesPeriodInDays", "{value}")], new PolicyParam("number", "Days", "3", 0, 30)),
        new("wu-no-drivers", "Windows Update", "No drivers from Windows Update", "", [M(Wu, "ExcludeWUDriversInQualityUpdate", 1)]),
        new("wu-active-hours", "Windows Update", "Active hours", "Windows won't restart for updates during these hours.",
            [M(Wu, "SetActiveHours", 1), MD(Wu, "ActiveHoursStart", "{v0}"), MD(Wu, "ActiveHoursEnd", "{v1}")],
            Pick("Hours", "8|18", ("8|18", "8 am to 6 pm"), ("7|23", "7 am to 11 pm"), ("9|17", "9 am to 5 pm"), ("6|22", "6 am to 10 pm"))),
        new("no-autoreboot", "Windows Update", "No automatic restarts while someone is signed in",
            "Windows Update waits for the person instead of restarting under them. DeviceHaven's restart prompts still work.",
            [M(Wu + @"\AU", "NoAutoRebootWithLoggedOnUsers", 1)]),
        new("wu-no-pause", "Windows Update", "People can't pause updates", "", [M(Wu, "SetDisablePauseUXAccess", 1)]),
        new("wu-no-preview", "Windows Update", "No preview builds or early features",
            "Turns off Windows Insider and \"get the latest updates as soon as they're available\".",
            [M(@"Policies\Microsoft\Windows\PreviewBuilds", "AllowBuildPreview", 0), M(Wu, "AllowOptionalContent", 0)]),
        new("wu-auto-mode", "Windows Update", "How Windows installs updates on its own", "",
            [M(Wu + @"\AU", "NoAutoUpdate", 0), MD(Wu + @"\AU", "AUOptions", "{value}")],
            Pick("Mode", "3", ("3", "Download, then ask to install"), ("2", "Tell people, don't download"), ("4", "Download and install at the time below")),
            "If you approve updates in DeviceHaven (Groups > Windows updates), \"Tell people, don't download\" leaves it all to DeviceHaven."),
        new("wu-install-time", "Windows Update", "When updates install", "Used with \"Download and install at the time below\".",
            [MD(Wu + @"\AU", "ScheduledInstallDay", "{v0}"), MD(Wu + @"\AU", "ScheduledInstallTime", "{v1}")],
            Pick("When", "0|3", ("0|3", "Every day at 3 am"), ("0|12", "Every day at noon"), ("0|19", "Every day at 7 pm"), ("1|3", "Sundays at 3 am"), ("4|3", "Wednesdays at 3 am"))),
        new("wu-deadline", "Windows Update", "Restart deadline for monthly updates",
            "After this many days Windows restarts to finish an update, whatever people are doing (they get warnings first).",
            [M(Wu, "SetComplianceDeadline", 1), MD(Wu, "ConfigureDeadlineForQualityUpdates", "{value}"), M(Wu, "ConfigureDeadlineGracePeriod", 2)],
            new PolicyParam("number", "Days", "7", 0, 30)),
        new("wu-deadline-feature", "Windows Update", "Restart deadline for new Windows versions", "",
            [M(Wu, "SetComplianceDeadline", 1), MD(Wu, "ConfigureDeadlineForFeatureUpdates", "{value}"), M(Wu, "ConfigureDeadlineGracePeriodForFeatureUpdates", 2)],
            new PolicyParam("number", "Days", "14", 0, 30)),
        new("wu-notifications", "Windows Update", "Update notifications", "",
            [M(Wu, "SetUpdateNotificationLevel", 1), MD(Wu, "UpdateNotificationLevel", "{value}")],
            Pick("Show", "1", ("0", "All of them (normal)"), ("1", "Only restart warnings"), ("2", "None, not even restart warnings"))),
        new("wu-restart-stays", "Windows Update", "Restart reminders stay until someone clicks them", "",
            [M(Wu, "SetAutoRestartRequiredNotificationDismissal", 1), M(Wu, "AutoRestartRequiredNotificationDismissal", 2)]),
        new("wu-microsoft-products", "Windows Update", "Also update Office and other Microsoft products", "",
            [M(Wu + @"\AU", "AllowMUUpdateService", 1)]),
        new("store-autoupdate", "Windows Update", "Microsoft Store apps update themselves", "", [M(@"Policies\Microsoft\WindowsStore", "AutoDownload", 4)]),

        // ---------- Privacy ----------
        new("min-telemetry", "Privacy", "Send Microsoft only required diagnostic data", "The lowest level Windows 11 Home and Pro allow.",
            [M(@"Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 1), M(@"Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1)]),
        new("no-ad-id", "Privacy", "Turn off the advertising ID", "Apps can't use an ID to show personalised ads.",
            [M(@"Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1)]),
        new("no-tailored", "Privacy", "Turn off tailored experiences", "Microsoft doesn't use diagnostic data for tips and offers.",
            [U(@"Software\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1)]),
        new("no-activity-history", "Privacy", "Turn off activity history", "Windows doesn't keep or upload a timeline of apps and files used.",
            [M(@"Policies\Microsoft\Windows\System", "EnableActivityFeed", 0), M(@"Policies\Microsoft\Windows\System", "PublishUserActivities", 0), M(@"Policies\Microsoft\Windows\System", "UploadUserActivities", 0)]),
        new("location-off", "Privacy", "Turn off location", "Apps and Windows can't find where the PC is.",
            [M(@"Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1)], Note: "Also stops Find my device and local weather."),
        new("no-web-search", "Privacy", "Keep Bing out of Start search", "Searching in Start looks only at the PC.",
            [M(Search, "DisableWebSearch", 1), M(Search, "ConnectedSearchUseWeb", 0), U(@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)]),
        new("no-recent-files", "Privacy", "Don't list recent files", "Start and File Explorer don't show recently opened files.",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRecentDocsHistory", 1)]),
        new("no-suggested-apps", "Privacy", "Stop suggested apps and ads",
            "No promoted apps installing themselves, no suggestions in Start, Settings or the lock screen.",
            [M(@"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
             U(@"Software\Policies\Microsoft\Windows\CloudContent", "DisableWindowsSpotlightFeatures", 1),
             U(@"Software\Policies\Microsoft\Windows\CloudContent", "DisableThirdPartySuggestions", 1),
             U(Cdm, "ContentDeliveryAllowed", 0), U(Cdm, "SilentInstalledAppsEnabled", 0), U(Cdm, "SystemPaneSuggestionsEnabled", 0),
             U(Cdm, "SubscribedContent-338388Enabled", 0), U(Cdm, "SubscribedContent-338389Enabled", 0), U(Cdm, "SubscribedContent-353694Enabled", 0),
             U(Cdm, "RotatingLockScreenOverlayEnabled", 0)],
            Note: "On Pro, Windows only honours part of the policy, so the per-person settings are kept too (reset by Group Policy if changed)."),
        new("no-finish-setup", "Privacy", "Skip \"Let's finish setting up your device\"", "No reminder screens asking people to sign up for Microsoft services.",
            [U(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0)]),

        // ---------- Copilot, Recall and widgets ----------
        new("no-copilot", "Copilot, Recall and widgets", "Turn off Copilot in Windows", "",
            [M(@"Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1), U(@"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1)],
            Note: "Remove the Copilot app in your image too: newer Windows ships it as an app."),
        new("no-recall", "Copilot, Recall and widgets", "Turn off Recall", "No snapshots of the screen on Copilot+ PCs.",
            [M(@"Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement", 0), M(@"Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
             U(@"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1)]),
        new("no-click-to-do", "Copilot, Recall and widgets", "Turn off Click to Do", "", [M(@"Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1)]),
        new("no-widgets", "Copilot, Recall and widgets", "Turn off Widgets", "Removes the news and weather board.", [M(@"Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)]),
        new("no-game-bar", "Copilot, Recall and widgets", "Turn off Xbox Game Bar recording", "", [M(@"Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0)]),

        // ---------- Start, taskbar and File Explorer ----------
        new("search-icon", "Start, taskbar and File Explorer", "Search on the taskbar", "",
            [MD(Search, "SearchOnTaskbarMode", "{value}")],
            Pick("Show", "1", ("1", "Icon only"), ("2", "Icon and label"), ("3", "Search box"), ("0", "Hidden"))),
        new("no-task-view", "Start, taskbar and File Explorer", "Hide the Task View button", "",
            [U(@"Software\Policies\Microsoft\Windows\Explorer", "HideTaskViewButton", 1)]),
        new("taskbar-left", "Start, taskbar and File Explorer", "Start button on the left", "The Windows 10 layout.", [U(Advanced, "TaskbarAl", 0)]),
        new("file-extensions", "Start, taskbar and File Explorer", "Show file extensions", "See .pdf, .exe and so on in File Explorer.", [U(Advanced, "HideFileExt", 0)]),
        new("explorer-this-pc", "Start, taskbar and File Explorer", "File Explorer opens to This PC", "", [U(Advanced, "LaunchTo", 1)]),
        new("classic-menu", "Start, taskbar and File Explorer", "Full right-click menu", "No \"Show more options\" step.",
            [US(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", "")]),

        // ---------- Microsoft Edge ----------
        new("edge-first-run", "Microsoft Edge", "Skip Edge's first-run screens", "", [M(Edge, "HideFirstRunExperience", 1)]),
        new("edge-homepage", "Microsoft Edge", "Home page and start page", "Edge opens this page and shows a Home button for it.",
            [MS(Edge, "HomepageLocation", "{value}"), M(Edge, "HomepageIsNewTabPage", 0), M(Edge, "ShowHomeButton", 1), M(Edge, "RestoreOnStartup", 4), MS(Edge + @"\RestoreOnStartupURLs", "1", "{value}")],
            Text("Address", "https://www.google.com", Url)),
        new("edge-search", "Microsoft Edge", "Default search engine", "",
            [M(Edge, "DefaultSearchProviderEnabled", 1), MS(Edge, "DefaultSearchProviderName", "{v0}"), MS(Edge, "DefaultSearchProviderSearchURL", "{v1}")],
            Pick("Search with", "Google|https://www.google.com/search?q={searchTerms}",
                ("Google|https://www.google.com/search?q={searchTerms}", "Google"),
                ("DuckDuckGo|https://duckduckgo.com/?q={searchTerms}", "DuckDuckGo"),
                ("Bing|https://www.bing.com/search?q={searchTerms}", "Bing"))),
        new("edge-plain-new-tab", "Microsoft Edge", "Plain new tab page", "No news feed or sponsored links.",
            [M(Edge, "NewTabPageContentEnabled", 0), M(Edge, "NewTabPageHideDefaultTopSites", 1)]),
        new("edge-no-sidebar", "Microsoft Edge", "No Copilot sidebar", "", [M(Edge, "HubsSidebarEnabled", 0)]),
        new("edge-no-shopping", "Microsoft Edge", "No shopping and recommendation pop-ups", "",
            [M(Edge, "EdgeShoppingAssistantEnabled", 0), M(Edge, "ShowRecommendationsEnabled", 0), M(Edge, "PersonalizationReportingEnabled", 0)]),
        new("edge-smartscreen", "Microsoft Edge", "SmartScreen on", "Warns about dangerous sites and downloads.",
            [M(Edge, "SmartScreenEnabled", 1), M(Edge, "SmartScreenPuaEnabled", 1)]),
        new("edge-no-passwords", "Microsoft Edge", "Don't save passwords in Edge", "For when you use a password manager.", [M(Edge, "PasswordManagerEnabled", 0)]),
        new("edge-signin", "Microsoft Edge", "Signing in to Edge", "",
            [MD(Edge, "BrowserSignin", "{value}")], Pick("Sign-in", "0", ("0", "Not allowed"), ("1", "Allowed"))),
        new("edge-no-background", "Microsoft Edge", "Edge doesn't run in the background", "Startup boost and background apps off.",
            [M(Edge, "StartupBoostEnabled", 0), M(Edge, "BackgroundModeEnabled", 0)]),

        // ---------- Google Chrome ----------
        new("chrome-homepage", "Google Chrome", "Home page and start page", "",
            [MS(Chrome, "HomepageLocation", "{value}"), M(Chrome, "HomepageIsNewTabPage", 0), M(Chrome, "ShowHomeButton", 1), M(Chrome, "RestoreOnStartup", 4), MS(Chrome + @"\RestoreOnStartupURLs", "1", "{value}")],
            Text("Address", "https://www.google.com", Url)),
        new("chrome-safe-browsing", "Google Chrome", "Safe Browsing", "",
            [MD(Chrome, "SafeBrowsingProtectionLevel", "{value}")], Pick("Level", "1", ("1", "Standard"), ("2", "Enhanced"))),
        new("chrome-no-passwords", "Google Chrome", "Don't save passwords in Chrome", "", [M(Chrome, "PasswordManagerEnabled", 0)]),
        new("chrome-signin", "Google Chrome", "Signing in to Chrome", "", [MD(Chrome, "BrowserSignin", "{value}")], Pick("Sign-in", "0", ("0", "Not allowed"), ("1", "Allowed"))),
        new("chrome-no-background", "Google Chrome", "Chrome doesn't run in the background", "", [M(Chrome, "BackgroundModeEnabled", 0)]),

        // ---------- Mozilla Firefox ----------
        new("firefox-privacy", "Mozilla Firefox", "No telemetry, studies or Pocket", "",
            [M(Firefox, "DisableTelemetry", 1), M(Firefox, "DisableFirefoxStudies", 1), M(Firefox, "DisablePocket", 1)]),
        new("firefox-homepage", "Mozilla Firefox", "Home page", "",
            [MS(Firefox + @"\Homepage", "URL", "{value}"), MS(Firefox + @"\Homepage", "StartPage", "homepage"), M(Firefox + @"\Homepage", "Locked", 1)],
            Text("Address", "https://www.google.com", Url)),

        // ---------- OneDrive and Store ----------
        new("onedrive-off", "OneDrive and Store", "Turn off OneDrive", "OneDrive can't sync files.", [M(@"Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1)]),
        new("onedrive-no-personal", "OneDrive and Store", "Only work or school OneDrive", "Personal OneDrive accounts can't sync.", [M(@"Policies\Microsoft\OneDrive", "DisablePersonalSync", 1)]),
        new("onedrive-backup", "OneDrive and Store", "Back up Desktop, Documents and Pictures to OneDrive",
            "Moves the folders into the person's work OneDrive without asking.",
            [MS(@"Policies\Microsoft\OneDrive", "KFMSilentOptIn", "{value}"), M(@"Policies\Microsoft\OneDrive", "SilentAccountConfig", 1)],
            Text("Microsoft 365 tenant ID", "00000000-0000-0000-0000-000000000000", @"^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$"),
            "Microsoft 365 work or school accounts only."),
        new("store-off", "OneDrive and Store", "Turn off the Microsoft Store app", "",
            [M(@"Policies\Microsoft\WindowsStore", "RemoveWindowsStore", 1)], Note: "Windows only honours this on Enterprise and Education. DeviceHaven's app installs still work."),

        // ---------- USB and devices ----------
        new("usb-block", "USB and devices", "Block USB drives and memory cards", "Keyboards, mice and printers keep working.",
            [M(@"Policies\Microsoft\Windows\RemovableStorageDevices", "Deny_All", 1)]),
        new("usb-read-only", "USB and devices", "USB drives are read-only", "Files can be opened from them but not copied onto them.",
            [M(@"Policies\Microsoft\Windows\RemovableStorageDevices\{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}", "Deny_Write", 1)]),
        new("autorun-off", "USB and devices", "Turn off AutoRun", "USB sticks and discs don't start anything by themselves.",
            [M(@"Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255), M(@"Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoAutorun", 1)]),
        new("camera-off", "USB and devices", "Turn off cameras", "", [M(@"Policies\Microsoft\Camera", "AllowCamera", 0)]),
        new("no-device-apps", "USB and devices", "Don't download device makers' apps", "Stops printers, mice and so on pulling in their own apps.",
            [M(@"Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork", 1)]),
        new("printer-drivers-admin", "USB and devices", "Only admins install printer drivers", "Closes the PrintNightmare hole.",
            [M(@"Policies\Microsoft\Windows NT\Printers\PointAndPrint", "RestrictDriverInstallationToAdministrators", 1)]),

        // ---------- Power ----------
        new("sleep-plugged", "Power", "Sleep when plugged in", "0 means never.", PowerSetting("29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA", "ACSettingIndex"), Minutes("Minutes", "30", 0, 600)),
        new("sleep-battery", "Power", "Sleep on battery", "0 means never.", PowerSetting("29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA", "DCSettingIndex"), Minutes("Minutes", "15", 0, 600)),
        new("screen-off-plugged", "Power", "Screen off when plugged in", "0 means never.", PowerSetting("3C0BC021-C8A8-4E07-A973-6B14CBCB2B7E", "ACSettingIndex"), Minutes("Minutes", "15", 0, 600)),
        new("screen-off-battery", "Power", "Screen off on battery", "0 means never.", PowerSetting("3C0BC021-C8A8-4E07-A973-6B14CBCB2B7E", "DCSettingIndex"), Minutes("Minutes", "5", 0, 600)),
        new("power-plan", "Power", "Power plan", "",
            [MS(Power, "ActivePowerScheme", "{value}")],
            Pick("Plan", "381b4222-f694-41f0-9685-ff5bb260df2e", ("381b4222-f694-41f0-9685-ff5bb260df2e", "Balanced"),
                ("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "High performance"), ("a1841308-3541-4dab-bc81-f71556f20b4a", "Power saver"))),
        new("lid-close", "Power", "Closing the lid", "Plugged in and on battery.",
            [MD($@"{Power}\5CA83367-6E45-459F-A27B-476B1D01C936", "ACSettingIndex", "{value}"), MD($@"{Power}\5CA83367-6E45-459F-A27B-476B1D01C936", "DCSettingIndex", "{value}")],
            Pick("Action", "1", ("1", "Sleep"), ("0", "Do nothing"), ("2", "Hibernate"), ("3", "Shut down"))),
        new("power-button", "Power", "Pressing the power button", "Plugged in and on battery.",
            [MD($@"{Power}\7648EFA3-DD9C-4E3E-B566-50F929386280", "ACSettingIndex", "{value}"), MD($@"{Power}\7648EFA3-DD9C-4E3E-B566-50F929386280", "DCSettingIndex", "{value}")],
            Pick("Action", "3", ("3", "Shut down"), ("1", "Sleep"), ("2", "Hibernate"), ("0", "Do nothing"))),
        new("start-power-button", "Power", "Power button in Start", "What the Start menu's power button does by default.",
            [MD($@"{Power}\A7066653-8D6C-40A8-910E-A1F54B84C7E5", "ACSettingIndex", "{value}"), MD($@"{Power}\A7066653-8D6C-40A8-910E-A1F54B84C7E5", "DCSettingIndex", "{value}")],
            Pick("Action", "2", ("2", "Shut down"), ("0", "Sleep"), ("1", "Hibernate"))),
        new("hibernate-plugged", "Power", "Hibernate when plugged in", "0 means never.", PowerSetting("9D7815A6-7EE4-497E-8888-515A05F02364", "ACSettingIndex"), Minutes("Minutes", "0", 0, 1440)),
        new("hibernate-battery", "Power", "Hibernate on battery", "0 means never.", PowerSetting("9D7815A6-7EE4-497E-8888-515A05F02364", "DCSettingIndex"), Minutes("Minutes", "180", 0, 1440)),
        new("disk-off", "Power", "Turn off hard disks", "Plugged in and on battery. 0 means never.",
            [MD($@"{Power}\6738E2C4-E8A5-4A42-B16A-E040E769756E", "ACSettingIndex", "{value}"), MD($@"{Power}\6738E2C4-E8A5-4A42-B16A-E040E769756E", "DCSettingIndex", "{value}")],
            Minutes("Minutes", "20", 0, 600)),
        new("critical-battery", "Power", "When the battery is almost empty", "",
            [MD($@"{Power}\637EA02F-BBCB-4015-8E2C-A1C7B9C0B546", "DCSettingIndex", "{value}")],
            Pick("Action", "2", ("2", "Hibernate"), ("1", "Sleep"), ("3", "Shut down"), ("0", "Do nothing"))),
        new("critical-battery-level", "Power", "Battery level that counts as almost empty", "",
            [MD($@"{Power}\9A66D8D7-4FF7-4EF9-B5A2-5A326CA2A469", "DCSettingIndex", "{value}")], new PolicyParam("number", "Percent", "5", 1, 50)),
        new("no-fast-startup", "Power", "Turn off Fast Startup", "Shut down really shuts down, so updates and drivers apply cleanly.",
            [M(@"Policies\Microsoft\Windows\System", "HiberbootEnabled", 0)]),

        // ---------- Remote access ----------
        new("rdp-off", "Remote access", "Turn off Remote Desktop", "Nobody can connect with Remote Desktop. DeviceHaven's remote screen still works.",
            [M(Ts, "fDenyTSConnections", 1)]),
        new("rdp-nla", "Remote access", "Remote Desktop needs sign-in first (NLA)", "If Remote Desktop is on, people must sign in before they see the PC.",
            [M(Ts, "UserAuthentication", 1)]),
        new("remote-assistance-off", "Remote access", "Turn off Remote Assistance", "", [M(Ts, "fAllowToGetHelp", 0)]),

        // ---------- Time ----------
        new("time-server", "Time", "Time server", "Where PCs set their clock from.",
            [MS(@"Policies\Microsoft\W32Time\Parameters", "NtpServer", "{value},0x9"), MS(@"Policies\Microsoft\W32Time\Parameters", "Type", "NTP"),
             M(@"Policies\Microsoft\W32Time\TimeProviders\NtpClient", "Enabled", 1)],
            Text("Server", "ca.pool.ntp.org", @"^[A-Za-z0-9.-]{3,253}$")),

        // ---------- Restrictions (kids' or shared PCs) ----------
        new("block-settings", "Restrictions (kids' or shared PCs)", "Block Settings and Control Panel", "People can't open either. DeviceHaven still works.",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoControlPanel", 1)], Note: "Applies to admins too; you can still change things from DeviceHaven."),
        new("block-task-manager", "Restrictions (kids' or shared PCs)", "Block Task Manager", "",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr", 1)]),
        new("block-regedit", "Restrictions (kids' or shared PCs)", "Block Registry Editor", "",
            [U(@"Software\Microsoft\Windows\CurrentVersion\Policies\System", "DisableRegistryTools", 1)]),
        new("block-cmd", "Restrictions (kids' or shared PCs)", "Block Command Prompt", "Batch files still run. DeviceHaven's scripts aren't affected.",
            [U(@"Software\Policies\Microsoft\Windows\System", "DisableCMD", 2)]),

        // ---------- Hardening ----------
        new("lsa-protection", "Hardening", "Protect saved sign-ins (LSA protection)",
            "Makes it much harder for malware to steal passwords from memory. Takes effect after a restart.",
            [S(@"ControlSet001\Control\Lsa", "RunAsPPL", 1)]),
        new("wdigest-off", "Hardening", "Don't keep passwords in memory (WDigest off)", "", [S(@"ControlSet001\Control\SecurityProviders\WDigest", "UseLogonCredential", 0)]),
        new("powershell-logging", "Hardening", "Log PowerShell scripts", "Every PowerShell script that runs is written to the event log, for investigating problems.",
            [M(@"Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging", "EnableScriptBlockLogging", 1)]),
        new("no-lm-hash", "Hardening", "Don't store old-style (LM) password hashes", "", [S(@"ControlSet001\Control\Lsa", "NoLMHash", 1)]),
    ];

    private static readonly Dictionary<string, PolicySetting> ById = Items.ToDictionary(t => t.Id, StringComparer.Ordinal);

    /// <summary>
    /// "Only DeviceHaven installs Windows updates": Windows stops downloading and installing updates on its own,
    /// the Settings page loses its update buttons for everyone, early or preview updates are off, and Windows doesn't
    /// restart a PC for updates while someone is signed in (DeviceHaven's restart planner asks them instead). The agent
    /// still searches and installs through the Windows Update API, so approved updates go in as before.
    /// Microsoft supports these on Pro, Enterprise and Education; Home usually follows them, unofficially.
    /// </summary>
    public static readonly IReadOnlyList<RegistryValue> ManagedWindowsUpdate =
    [
        M(Wu + @"\AU", "NoAutoUpdate", 1),
        M(Wu, "SetDisableUXWUAccess", 1),
        M(Wu, "AllowOptionalContent", 0),
        M(Wu, "SetAllowOptionalContent", 1),   // the "optional updates" policy is set: to none
        M(@"Policies\Microsoft\Windows\PreviewBuilds", "AllowBuildPreview", 0),
        M(Wu + @"\AU", "NoAutoRebootWithLoggedOnUsers", 1),   // Windows never restarts a signed-in PC for updates: DeviceHaven's restart planner asks instead
    ];

    /// <summary>Settings that would hand updates back to Windows; the managed switch wins over them.</summary>
    public static readonly IReadOnlyList<string> ConflictsWithManaged = ["wu-auto-mode", "wu-install-time"];

    /// <summary>A value under a Policies key: Windows treats it as policy and greys the setting out.</summary>
    public static bool IsPolicyPath(RegistryValue v) =>
        v.Path.StartsWith(@"Policies\", StringComparison.OrdinalIgnoreCase)
        || v.Path.StartsWith(@"Software\Policies\", StringComparison.OrdinalIgnoreCase)
        || v.Path.Contains(@"\CurrentVersion\Policies\", StringComparison.OrdinalIgnoreCase)
        || v.Path.EndsWith(@"\PersonalizationCSP", StringComparison.OrdinalIgnoreCase);   // the MDM picture settings: locked on Pro too

    public static PolicySetting? Find(string id) => ById.GetValueOrDefault(id);

    public static bool IsKnown(string entry) => Normalize(entry) is not null;

    /// <summary>"id" or "id=value", checked against the setting's parameter. Null if it isn't valid.</summary>
    public static string? Normalize(string entry)
    {
        var eq = entry.IndexOf('=');
        var id = (eq < 0 ? entry : entry[..eq]).Trim();
        if (!ById.TryGetValue(id, out var setting)) return null;
        if (setting.Param is not { } p) return id;
        var value = eq < 0 ? p.Default : entry[(eq + 1)..].Trim();
        switch (p.Kind)
        {
            case "number":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < p.Min || n > p.Max) return null;
                value = n.ToString(CultureInfo.InvariantCulture);
                break;
            case "choice":
                if (p.Choices?.Any(c => c.Value == value) != true) return null;
                break;
            default:
                if (value.Length is 0 or > 500 || value.Any(char.IsControl)) return null;
                if (p.Pattern is { } pattern && !Regex.IsMatch(value, pattern)) return null;
                break;
        }
        return $"{id}={value}";
    }

    /// <summary>
    /// Settings that now live on the Policies page. Groups that already use them keep them (a device policy
    /// setting the same value wins); the console no longer offers them for new choices.
    /// </summary>
    public static readonly IReadOnlySet<string> MovedToPolicies = new HashSet<string>(StringComparer.Ordinal)
    {
        "lock-idle", "screensaver-lock", "screensaver-choice", "screensaver-off", "wake-password",
        "sleep-plugged", "sleep-battery", "screen-off-plugged", "screen-off-battery", "lid-close", "power-button",
        "wu-target-version", "wu-defer-feature", "wu-defer-quality", "wu-no-drivers", "wu-active-hours", "wu-no-pause",
        "wu-auto-mode", "wu-install-time", "wu-deadline", "wu-deadline-feature",
        "min-telemetry", "no-ad-id", "no-tailored", "no-activity-history", "location-off", "no-web-search", "no-recent-files",
        "no-copilot", "no-recall", "no-click-to-do", "no-widgets", "no-game-bar", "onedrive-off",
        "edge-first-run", "edge-homepage", "edge-search", "edge-plain-new-tab", "edge-no-sidebar", "edge-no-shopping", "edge-smartscreen",
        "edge-no-passwords", "edge-signin", "edge-no-background",
        "chrome-homepage", "chrome-safe-browsing", "chrome-no-passwords", "chrome-signin", "chrome-no-background",
        "defender-on", "defender-cloud-level", "network-protection", "controlled-folders", "firewall-on", "uac-on", "uac-admin-prompt",
        "uac-users-no-elevate", "rdp-off", "remote-assistance-off", "usb-block", "usb-read-only", "autorun-off", "camera-off", "store-off",
        "printer-drivers-admin", "insecure-guest-off", "llmnr-off",
        "legal-notice-title", "legal-notice-text", "require-cad", "hide-last-user", "no-fast-user-switching", "block-ms-accounts",
        "no-lock-camera", "no-lock-notifications", "block-settings", "block-task-manager", "block-regedit", "block-cmd",
        "screensaver-no-change", "no-theme-change",
    };

    /// <summary>The id a device policy gives the same registry value ("M|SOFTWARE\...|NAME" or "U|...|NAME").</summary>
    public static string DevicePolicyId(RegistryValue v) => (v.Hive switch
    {
        "DEFAULTUSER" => $"U|{v.Path}|{v.Name}",
        "SYSTEM" => $@"M|SYSTEM\{v.Path}|{v.Name}",
        _ => $@"M|SOFTWARE\{v.Path}|{v.Name}",
    }).ToUpperInvariant();

    /// <summary>
    /// The group's settings without the values a device policy sets on this PC: device policies win, so the two
    /// never fight over a value. The fingerprint changes with what was taken out, so the PC gets the new set.
    /// </summary>
    public static PolicyPayload Without(PolicyPayload payload, IReadOnlySet<string> taken)
    {
        if (taken.Count == 0) return payload;
        var removed = payload.Values.Where(v => taken.Contains(DevicePolicyId(v))).ToList();
        if (removed.Count == 0) return payload;
        var text = payload.Hash + "\n" + string.Join('\n', removed.Select(DevicePolicyId).Order(StringComparer.Ordinal));
        return payload with
        {
            Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32],
            Values = payload.Values.Where(v => !removed.Contains(v)).ToList(),
        };
    }

    private static RegistryValue[] VersionValues(string version) =>
        [M(Wu, "TargetReleaseVersion", 1), MS(Wu, "ProductVersion", "Windows 11"), MS(Wu, "TargetReleaseVersionInfo", version)];

    /// <summary>Does a device policy on this PC already say which Windows version to be on?</summary>
    public static bool SetsVersion(IReadOnlySet<string> taken) => VersionValues("").Any(v => taken.Contains(DevicePolicyId(v)));

    /// <summary>
    /// The settings plus the Windows version from the PC's update ring: Windows Update offers that version, and none newer.
    /// It replaces any version set another way.
    /// </summary>
    public static PolicyPayload WithVersion(PolicyPayload payload, string? version)
    {
        if (version is null) return payload;
        var wanted = VersionValues(version);
        var ids = wanted.Select(DevicePolicyId).ToHashSet(StringComparer.Ordinal);
        return payload with
        {
            Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{payload.Hash}\nversion|{version}")))[..32],
            Values = [.. payload.Values.Where(v => !ids.Contains(DevicePolicyId(v))), .. wanted],
        };
    }

    /// <summary>The registry values a group's PCs should have, and a fingerprint of the set.</summary>
    /// <param name="openWifi">Decrypts a network's password for the PC; without it, only the fingerprint is right.</param>
    public static PolicyPayload Resolve(UpdatePolicy policy, Func<WifiNetwork, string?>? openWifi = null)
    {
        var chosen = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in policy.Settings ?? [])
        {
            if (Normalize(entry) is not { } normal) continue;
            var eq = normal.IndexOf('=');
            chosen[eq < 0 ? normal : normal[..eq]] = eq < 0 ? null : normal[(eq + 1)..];
        }

        var values = new List<RegistryValue>();
        foreach (var setting in Items.Where(s => chosen.ContainsKey(s.Id)))   // catalog order: later settings win
        {
            var raw = chosen[setting.Id];
            var scaled = raw is not null && setting.Param is { Kind: "number", Scale: > 1 } p
                ? (int.Parse(raw, CultureInfo.InvariantCulture) * p.Scale).ToString(CultureInfo.InvariantCulture) : raw;
            var parts = (raw ?? "").Split('|');
            values.AddRange(setting.Values.Select(v => v with
            {
                Value = v.Value.Replace("{value}", scaled ?? "", StringComparison.Ordinal)
                    .Replace("{v0}", parts[0], StringComparison.Ordinal)
                    .Replace("{v1}", parts.Length > 1 ? parts[1] : "", StringComparison.Ordinal),
            }));
        }
        values.AddRange((policy.Registry ?? []).Where(ImageRules.IsValid));
        values.AddRange((policy.BlockedApps ?? []).Select(AppBlocking.Value));
        if (policy.Browser is { } browser) values.AddRange(browser.Values());
        if (policy.WindowsManaged) values.AddRange(ManagedWindowsUpdate);   // last, so they win over any Windows Update setting above
        values = values.Where(ImageRules.IsValid)
            .GroupBy(v => (v.Hive, v.Path.ToUpperInvariant(), v.Name.ToUpperInvariant())).Select(g => g.Last()).ToList();
        var text = string.Join('\n', values.Select(v => $"{v.Hive}|{v.Path}|{v.Name}|{v.Type}|{v.Value}"));

        // Printers, Wi-Fi and certificates. Groups without any keep the fingerprint they always had.
        var printers = policy.Printers ?? [];
        var wifi = policy.Wifi ?? [];
        var certificates = policy.Certificates ?? [];
        foreach (var p in printers) text += $"\nprinter|{p.Name}|{p.Address}|{p.Driver}";
        foreach (var w in wifi)
            text += $"\nwifi|{w.Ssid}|{w.Security}|{w.Hidden}|{w.AutoConnect}|{(w.Secret is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(w.Secret))))}";
        foreach (var c in certificates) text += $"\ncert|{c.Store}|{c.Thumbprint}";
        if (policy.Stamp is { } stamp) text += $"\nconfigurations|{stamp}";
        AdminRightsSetting? admins = null;
        if (policy.AdminRights is { Enabled: true } rights)
        {
            admins = new AdminRightsSetting(rights.Allowed ?? [], rights.KeepEntraRoles, policy.AdminPassword is { Enabled: true } pw ? pw.Account : null);
            text += $"\nadmins|{string.Join(',', admins.Allowed)}|{admins.KeepEntraRoles}|{admins.ManagedAccount}";
        }

        var sendWifi = wifi.Select(w => new WifiSetting(w.Ssid, w.Security, w.Security == DeployRules.Security.Open ? null : openWifi?.Invoke(w), w.Hidden, w.AutoConnect))
            .Where(w => w.Security == DeployRules.Security.Open || w.Password is not null).ToList();
        return new PolicyPayload(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32], values,
            printers.Count > 0 ? printers : null, openWifi is null || sendWifi.Count == 0 ? null : sendWifi, certificates.Count > 0 ? certificates : null, admins);
    }
}
