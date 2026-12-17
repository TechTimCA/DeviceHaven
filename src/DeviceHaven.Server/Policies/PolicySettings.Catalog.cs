using DeviceHaven.Shared;

namespace DeviceHaven.Server.Policies;

/// <summary>A registry value as an admin reads it: HKLM\... or HKCU\..., the value name, its type and data.</summary>
public sealed record RegistryWrite(string Path, string Name, string Type, string Data);

/// <summary>What one choice of a setting writes on the PC.</summary>
public sealed record SettingWrites(string Value, string Label, IReadOnlyList<RegistryWrite> Values);

/// <summary>
/// What the settings catalog shows about each setting beyond its title and help: the category it sits in
/// (area, then a smaller heading), which PCs it works on, and exactly which registry values each choice writes.
/// </summary>
public static partial class PolicySettings
{
    /// <summary>The heading inside an area, by setting id: the picker's tree is area, then heading, then setting.</summary>
    private static readonly Dictionary<string, string> Categories = new(StringComparer.Ordinal)
    {
        ["lock-after"] = "Locking", ["wake-password"] = "Locking",
        ["screen-saver"] = "Screen saver", ["screen-saver-after"] = "Screen saver", ["screen-saver-password"] = "Screen saver",
        ["edge-homepage"] = "Start-up and search", ["edge-search"] = "Start-up and search", ["edge-new-tab"] = "Start-up and search", ["edge-first-run"] = "Start-up and search",
        ["edge-safesearch"] = "Safety and filtering", ["edge-youtube"] = "Safety and filtering", ["edge-smartscreen"] = "Safety and filtering", ["edge-inprivate"] = "Safety and filtering",
        ["edge-passwords"] = "Accounts and extensions", ["edge-signin"] = "Accounts and extensions", ["edge-extensions"] = "Accounts and extensions",
        ["edge-copilot"] = "Extras and background", ["edge-shopping"] = "Extras and background", ["edge-background"] = "Extras and background",
        ["chrome-homepage"] = "Start-up and search", ["chrome-search"] = "Start-up and search",
        ["chrome-safesearch"] = "Safety and filtering", ["chrome-youtube"] = "Safety and filtering", ["chrome-safe-browsing"] = "Safety and filtering", ["chrome-incognito"] = "Safety and filtering",
        ["chrome-passwords"] = "Accounts and extensions", ["chrome-signin"] = "Accounts and extensions", ["chrome-extensions"] = "Accounts and extensions",
        ["chrome-background"] = "Extras and background",
        ["screen-off-plugged"] = "Screen and sleep", ["screen-off-battery"] = "Screen and sleep",
        ["sleep-plugged"] = "Screen and sleep", ["sleep-battery"] = "Screen and sleep",
        ["lid-plugged"] = "Lid and power button", ["lid-battery"] = "Lid and power button",
        ["button-plugged"] = "Lid and power button", ["button-battery"] = "Lid and power button",
        ["sleep-button-plugged"] = "Lid and power button", ["sleep-button-battery"] = "Lid and power button",
        ["start-power-plugged"] = "Lid and power button", ["start-power-battery"] = "Lid and power button",
        ["hibernate-plugged"] = "Screen and sleep", ["hibernate-battery"] = "Screen and sleep",
        ["unattended-sleep-plugged"] = "Screen and sleep", ["unattended-sleep-battery"] = "Screen and sleep",
        ["hybrid-sleep-plugged"] = "Sleep options", ["hybrid-sleep-battery"] = "Sleep options",
        ["standby-plugged"] = "Sleep options", ["standby-battery"] = "Sleep options",
        ["low-battery-level"] = "Battery", ["low-battery-action"] = "Battery", ["low-battery-warning"] = "Battery",
        ["critical-battery-level"] = "Battery", ["critical-battery-action"] = "Battery",
        ["power-plan"] = "Power plan",
        ["updates-auto"] = "Installing updates", ["active-hours"] = "Installing updates", ["pause-updates"] = "Installing updates", ["drivers"] = "Installing updates",
        ["delay-quality"] = "Delays and deadlines", ["delay-feature"] = "Delays and deadlines",
        ["deadline-quality"] = "Delays and deadlines", ["deadline-feature"] = "Delays and deadlines",
        ["stay-on-version"] = "Windows version",
        ["diagnostic-data"] = "Diagnostics and data", ["feedback-prompts"] = "Diagnostics and data", ["advertising-id"] = "Diagnostics and data",
        ["tailored-experiences"] = "Diagnostics and data", ["activity-history"] = "Diagnostics and data", ["location"] = "Diagnostics and data",
        ["start-web-search"] = "Start and search", ["recent-files"] = "Start and search", ["suggested-apps"] = "Suggestions and ads",
        ["windows-tips"] = "Suggestions and ads", ["spotlight"] = "Suggestions and ads",
        ["copilot"] = "Copilot and AI", ["recall"] = "Copilot and AI", ["click-to-do"] = "Copilot and AI",
        ["widgets"] = "Windows extras", ["game-recording"] = "Windows extras", ["onedrive"] = "Windows extras",
        ["defender"] = "Microsoft Defender", ["defender-cloud"] = "Microsoft Defender", ["network-protection"] = "Microsoft Defender",
        ["controlled-folders"] = "Microsoft Defender", ["smartscreen"] = "Microsoft Defender",
        ["firewall"] = "Firewall and network", ["guest-shares"] = "Firewall and network", ["llmnr"] = "Firewall and network",
        ["uac"] = "Admin prompts (UAC)", ["uac-admin-prompt"] = "Admin prompts (UAC)", ["uac-standard-users"] = "Admin prompts (UAC)",
        ["remote-desktop"] = "Remote access", ["remote-assistance"] = "Remote access",
        ["usb-storage"] = "Devices and drives", ["autoplay"] = "Devices and drives", ["camera"] = "Devices and drives", ["printer-drivers"] = "Devices and drives",
        ["store"] = "Apps",
        ["bitlocker-strength"] = "BitLocker", ["bitlocker-pin"] = "BitLocker",
        ["signin-title"] = "Sign-in screen", ["signin-text"] = "Sign-in screen", ["hide-last-user"] = "Sign-in screen", ["ctrl-alt-del"] = "Sign-in screen",
        ["fast-user-switching"] = "Accounts", ["microsoft-accounts"] = "Accounts",
        ["lock-screen-camera"] = "Lock screen", ["lock-screen-notifications"] = "Lock screen",
        ["block-settings"] = "Restrictions", ["settings-pages"] = "Restrictions", ["block-task-manager"] = "Restrictions", ["block-regedit"] = "Restrictions",
        ["block-cmd"] = "Restrictions", ["block-run"] = "Restrictions", ["screen-saver-change"] = "Restrictions", ["theme-change"] = "Restrictions",
    };

    public static string Category(string id) => Categories.GetValueOrDefault(id) ?? "Other";

    /// <summary>Settings Windows only fully honours on some editions.</summary>
    private static readonly Dictionary<string, string> Editions = new(StringComparer.Ordinal)
    {
        ["suggested-apps"] = "Windows 10 and 11 Enterprise and Education fully; Pro partly.",
        ["windows-tips"] = "Windows 10 and 11 Enterprise and Education.",
        ["spotlight"] = "Windows 10 and 11 Enterprise and Education.",
        ["stay-on-version"] = "Windows 10 (21H2 or later) and 11: Pro, Enterprise and Education.",
        ["recall"] = "Copilot+ PCs with Windows 11 24H2 or later.",
        ["click-to-do"] = "Copilot+ PCs with Windows 11 24H2 or later.",
    };

    /// <summary>Which PCs a setting works on, in words.</summary>
    public static string AppliesTo(PolicySettingDef d) => Editions.GetValueOrDefault(d.Id) ?? d.Area switch
    {
        Edge => "Microsoft Edge 77 or later, on Windows 10 and 11 Pro, Enterprise and Education.",
        Chrome => "Google Chrome, on Windows 10 and 11 Pro, Enterprise and Education. Nothing happens on PCs without Chrome.",
        _ => "Windows 10 and 11: Pro, Enterprise and Education.",
    };

    /// <summary>A policy value as it appears in the registry.</summary>
    public static RegistryWrite Write(PolicyValue v) =>
        new($@"{(v.User ? "HKCU" : "HKLM")}\{v.Key}", v.Name, v.Type == "SZ" ? "REG_SZ" : "REG_DWORD", v.Data);

    /// <summary>What the setting writes with this value (null when the value isn't one it takes).</summary>
    public static IReadOnlyList<RegistryWrite>? Writes(string id, string? value) =>
        Find(id) is { } d && Normalize(id, value) is { } v ? d.ValuesFor(v).Select(Write).ToList() : null;

    /// <summary>For a list setting, what each choice writes; for the others, what the default value writes.</summary>
    public static IReadOnlyList<SettingWrites> Examples(PolicySettingDef d) => d.Kind == "choice"
        ? [.. d.Options!.Select(o => new SettingWrites(o.Value, o.Label, d.Values(o.Value).Select(Write).ToList())),
            .. d.CanDisable ? [new SettingWrites(Disabled, "Disabled", d.ValuesFor(Disabled).Select(Write).ToList())] : Array.Empty<SettingWrites>()]
        : [new SettingWrites(d.Default, $"With {d.Default}{(d.Unit is null ? "" : " " + d.Unit)}", d.Values(d.Default).Select(Write).ToList())];
}
