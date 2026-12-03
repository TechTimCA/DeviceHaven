namespace DeviceHaven.Shared;

/// <summary>What to install with the PC maker's own update tool.</summary>
public sealed record DriverUpdatePayload(bool Bios = true, bool Drivers = true, bool Firmware = true);

/// <summary>
/// The PC makers' own driver and BIOS tools: Dell Command | Update, HP Image Assistant and Lenovo
/// System Update. They know each model's BIOS, firmware and drivers better than Windows Update does.
/// </summary>
public static class DriverTools
{
    public enum Maker { Other, Dell, Hp, Lenovo }

    public sealed record Tool(Maker Maker, string Name, string Winget, IReadOnlyList<string> Paths);

    /// <summary>Paths use %ProgramFiles% and %ProgramFiles(x86)%, expanded on the PC.</summary>
    public static readonly IReadOnlyList<Tool> Tools =
    [
        new(Maker.Dell, "Dell Command | Update", "Dell.CommandUpdate",
            [@"%ProgramFiles%\Dell\CommandUpdate\dcu-cli.exe", @"%ProgramFiles(x86)%\Dell\CommandUpdate\dcu-cli.exe"]),
        new(Maker.Hp, "HP Image Assistant", "HP.ImageAssistant",
            [@"%ProgramFiles%\HP\HPIA\HPImageAssistant.exe", @"%ProgramFiles(x86)%\HP\HPIA\HPImageAssistant.exe",
             @"%ProgramFiles%\HP\HP Image Assistant\HPImageAssistant.exe", @"C:\HP\HPIA\HPImageAssistant.exe"]),
        new(Maker.Lenovo, "Lenovo System Update", "Lenovo.SystemUpdate",
            [@"%ProgramFiles(x86)%\Lenovo\System Update\Tvsu.exe", @"%ProgramFiles%\Lenovo\System Update\Tvsu.exe"]),
    ];

    public static Maker MakerOf(string? manufacturer)
    {
        var m = (manufacturer ?? "").Trim();
        if (m.StartsWith("Dell", StringComparison.OrdinalIgnoreCase)) return Maker.Dell;
        if (m.StartsWith("HP", StringComparison.OrdinalIgnoreCase) || m.StartsWith("Hewlett", StringComparison.OrdinalIgnoreCase)) return Maker.Hp;
        if (m.StartsWith("Lenovo", StringComparison.OrdinalIgnoreCase)) return Maker.Lenovo;
        return Maker.Other;
    }

    public static Tool? ToolFor(Maker maker) => Tools.FirstOrDefault(t => t.Maker == maker);

    /// <summary>The command line that scans and installs everything asked for, silently, without restarting.</summary>
    public static IReadOnlyList<string> Arguments(Maker maker, DriverUpdatePayload what, string workFolder)
    {
        switch (maker)
        {
            case Maker.Dell:
            {
                var types = new List<string>();
                if (what.Bios) types.Add("bios");
                if (what.Firmware) types.Add("firmware");
                if (what.Drivers) types.Add("driver");
                return ["/applyUpdates", "-silent", "-reboot=disable", "-autoSuspendBitLocker=enable",
                    $"-updateType={string.Join(',', types)}", $@"-outputLog={workFolder}\dcu.log"];
            }
            case Maker.Hp:
            {
                var categories = new List<string>();
                if (what.Bios) categories.Add("BIOS");
                if (what.Drivers) categories.Add("Drivers");
                if (what.Firmware) categories.Add("Firmware");
                return ["/Operation:Analyze", "/Action:Install", $"/Category:{string.Join(',', categories)}", "/Selection:All",
                    "/Silent", "/Noninteractive", $@"/ReportFolder:{workFolder}\report", $@"/SoftpaqDownloadFolder:{workFolder}\softpaqs"];
            }
            case Maker.Lenovo:
                // Package types: 1 application, 2 driver, 3 BIOS, 4 firmware. Reboot types 1, 3 and 4 need or force a restart.
                return ["/CM", "-search", "A", "-action", "INSTALL", "-includerebootpackages", "1,3,4", "-noicon", "-noreboot", "-nolicense"];
            default:
                return [];
        }
    }

    public sealed record Outcome(bool Success, bool RestartNeeded, bool NothingToDo, string Message);

    /// <summary>What a tool's exit code means, in plain words.</summary>
    public static Outcome Explain(Maker maker, int code) => (maker, code) switch
    {
        (Maker.Dell, 0) => new(true, false, false, "Updates installed"),
        (Maker.Dell, 1) => new(true, true, false, "Updates installed. Restart the PC to finish"),
        (Maker.Dell, 5) => new(false, true, false, "A restart from an earlier update is waiting. Restart the PC, then try again"),
        (Maker.Dell, 500) => new(true, false, true, "Already up to date"),
        (Maker.Dell, 3) => new(false, false, false, "Dell Command | Update says this isn't a Dell PC"),
        (Maker.Dell, 7) => new(false, false, false, "Dell Command | Update doesn't support this model"),
        (Maker.Hp, 0) => new(true, false, false, "Updates installed"),
        (Maker.Hp, 256 or 257) => new(true, false, true, "Already up to date"),
        (Maker.Hp, 3010) => new(true, true, false, "Updates installed. Restart the PC to finish"),
        (Maker.Hp, 3020) => new(false, true, false, "Some updates failed to install. Restart the PC and try again"),
        (Maker.Hp, 4096) => new(false, false, false, "HP Image Assistant doesn't support this model"),
        (Maker.Lenovo, 0) => new(true, false, false, "Updates installed (some may need a restart to finish)"),
        _ => new(false, false, false, $"The update tool stopped with exit code {code}"),
    };
}
