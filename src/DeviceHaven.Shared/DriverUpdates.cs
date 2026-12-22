using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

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

    // ---------- Listing updates, and installing only the approved ones ----------

    /// <summary>
    /// One thing the maker's tool can install by itself, listed beside Windows updates. HP installs single SoftPaqs.
    /// Dell's tool only takes a type and a device category, so Dell updates that share both are one item.
    /// </summary>
    public sealed record Item(string Key, string Title, string Kind, string? Urgency, long? SizeBytes, IReadOnlyList<string> InstallArguments, string? HpNumber = null)
    {
        public bool IsFirmware => Kind is "BIOS" or "Firmware";

        /// <summary>As Windows Update would describe it, so rings, approvals and history treat it the same way.</summary>
        public WindowsUpdate ToUpdate() => new(Key, Title, null, null,
            [DriverCategories.Drivers, .. IsFirmware ? new[] { Kind == "BIOS" ? DriverCategories.Bios : DriverCategories.Firmware } : [],
             .. Urgency is null ? Array.Empty<string>() : [DriverCategories.UrgencyPrefix + Urgency]], SizeBytes, true);
    }

    public const string DellPrefix = "dell:", HpPrefix = "hp:";

    public static bool IsVendorKey(string key) =>
        key.StartsWith(DellPrefix, StringComparison.OrdinalIgnoreCase) || key.StartsWith(HpPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Makers whose tool can list updates without installing them. Lenovo System Update can't.</summary>
    public static bool CanList(Maker maker) => maker is Maker.Dell or Maker.Hp;

    public static IReadOnlyList<string> ListArguments(Maker maker, string workFolder) => maker switch
    {
        Maker.Dell => ["/scan", "-silent", "-updateType=bios,firmware,driver", $"-report={workFolder}", $@"-outputLog={workFolder}\dcu-scan.log"],
        Maker.Hp => ["/Operation:Analyze", "/Action:List", "/Category:BIOS,Drivers,Firmware", "/Selection:All", "/Silent", "/Noninteractive", $"/ReportFolder:{workFolder}"],
        _ => [],
    };

    /// <summary>Installs the HP SoftPaqs listed in <paramref name="listFile"/> (their numbers, one per line).</summary>
    public static IReadOnlyList<string> HpInstallArguments(string listFile, string workFolder) =>
        ["/Operation:Analyze", "/Action:Install", $"/SPList:{listFile}", "/Silent", "/Noninteractive", $@"/ReportFolder:{workFolder}\report", $@"/SoftpaqDownloadFolder:{workFolder}\softpaqs"];

    /// <summary>Reads Dell Command | Update's scan report (DCUApplicableUpdates.xml). Fields can be attributes or elements.</summary>
    public static IReadOnlyList<Item> ReadDellReport(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var updates = XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName.Equals("update", StringComparison.OrdinalIgnoreCase)).Select(e =>
        {
            string? F(string name) => (e.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value
                ?? e.Elements().FirstOrDefault(x => x.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value)?.Trim() is { Length: > 0 } v ? v : null;
            var type = (F("type") ?? "").ToLowerInvariant() switch { "bios" => "bios", "firmware" => "firmware", "driver" => "driver", _ => null };
            return (Release: F("release"), Name: F("name"), Version: F("version"), Urgency: F("urgency"), Type: type,
                Category: type == "driver" ? DellCategory(F("category")) : null, Size: long.TryParse(F("bytes"), out var b) ? b : (long?)null);
        }).Where(u => u.Type is not null && u.Name is not null).ToList();

        return updates.GroupBy(u => (u.Type, u.Category)).Select(g =>
        {
            var list = g.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var ids = string.Join('+', list.Select(u => u.Release ?? $"{u.Name} {u.Version}").Order(StringComparer.OrdinalIgnoreCase));
            // A new release is a new item, so it's approved afresh.
            var id = ids.Length <= 60 && ids.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-') ? ids : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ids)))[..16];
            string Name((string? Release, string? Name, string? Version, string? Urgency, string? Type, string? Category, long? Size) u) =>
                u.Version is { } v && !u.Name!.Contains(v, StringComparison.OrdinalIgnoreCase) ? $"{u.Name} {v}" : u.Name!;
            var title = list.Count <= 2 ? string.Join(" and ", list.Select(Name)) : $"{Name(list[0])} and {list.Count - 1} more {(g.Key.Category is null or "others" ? "" : g.Key.Category + " ")}updates";
            string[] arguments = ["/applyUpdates", "-silent", "-reboot=disable", "-autoSuspendBitLocker=enable", $"-updateType={g.Key.Type}",
                .. g.Key.Category is { } c ? new[] { $"-updateDeviceCategory={c}" } : []];
            return new Item($"{DellPrefix}{g.Key.Type}:{g.Key.Category ?? "all"}:{id}", title.Length > 250 ? title[..250] : title,
                g.Key.Type switch { "bios" => "BIOS", "firmware" => "Firmware", _ => "Driver" },
                list.Select(u => u.Urgency).OfType<string>().OrderBy(Rank).FirstOrDefault(), list.Any(u => u.Size is null) ? null : list.Sum(u => u.Size), arguments);
        }).ToList();
    }

    private static int Rank(string urgency) => urgency.ToLowerInvariant() switch { "urgent" or "critical" or "security" => 0, "recommended" => 1, _ => 2 };

    /// <summary>The device categories Dell's tool can be limited to.</summary>
    private static string DellCategory(string? category)
    {
        var c = (category ?? "").ToLowerInvariant();
        return c.Contains("audio", StringComparison.Ordinal) ? "audio" : c.Contains("video", StringComparison.Ordinal) ? "video"
            : c.Contains("network", StringComparison.Ordinal) ? "network" : c.Contains("storage", StringComparison.Ordinal) ? "storage"
            : c.Contains("input", StringComparison.Ordinal) ? "input" : c.Contains("chipset", StringComparison.Ordinal) ? "chipset" : "others";
    }

    /// <summary>Reads HP Image Assistant's JSON report. SoftPaqs HP lists without a number can't be installed one by one and are left out.</summary>
    public static IReadOnlyList<Item> ReadHpReport(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!Child(doc.RootElement, "HPIA", out var hpia) || !Child(hpia, "Recommendations", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var items = new List<Item>();
        foreach (var r in list.EnumerateArray())
        {
            string? F(params string[] names) => names.Select(n => Child(r, n, out var v) ? v.ToString().Trim() : null).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            var number = new string((F("SoftPaqId", "SoftPaqNumber", "Id") ?? "").Where(char.IsAsciiDigit).ToArray());
            if (number.Length is < 4 or > 9 || F("Name", "TargetComponent") is not { } name) continue;
            var version = F("ReferenceVersion", "Version");
            var category = (F("Category") ?? "") + " " + name;
            var kind = category.Contains("BIOS", StringComparison.OrdinalIgnoreCase) ? "BIOS" : category.Contains("Firmware", StringComparison.OrdinalIgnoreCase) ? "Firmware" : "Driver";
            var title = version is null || name.Contains(version, StringComparison.OrdinalIgnoreCase) ? name : $"{name} {version}";
            items.Add(new Item($"{HpPrefix}sp{number}", title.Length > 250 ? title[..250] : title, kind, F("RecommendationValue"), null, [], number));
        }
        return items.DistinctBy(i => i.Key).ToList();

        static bool Child(JsonElement e, string name, out JsonElement value)
        {
            value = default;
            if (e.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in e.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
            return false;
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
        (Maker.Hp, 3011) => new(false, false, false, "This one can't install silently: someone has to run HP's installer on the PC"),
        (Maker.Hp, 4098) => new(false, false, false, "HP Image Assistant couldn't reach the internet"),
        (Maker.Hp, 4099) => new(false, false, false, "HP has withdrawn this update"),
        (Maker.Hp, 4096) => new(false, false, false, "HP Image Assistant doesn't support this model"),
        (Maker.Lenovo, 0) => new(true, false, false, "Updates installed (some may need a restart to finish)"),
        _ => new(false, false, false, $"The update tool stopped with exit code {code}"),
    };
}

/// <summary>Categories that mark an update as a driver, BIOS or firmware (Windows Update's own name for drivers is "Drivers").</summary>
public static class DriverCategories
{
    public const string Drivers = "Drivers";
    public const string Bios = "BIOS";
    public const string Firmware = "Firmware";
    public const string UrgencyPrefix = "Urgency: ";
}
