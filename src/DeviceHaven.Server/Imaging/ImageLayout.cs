using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>An app you can pin: Start uses an app ID or a shortcut, the taskbar the same or a desktop app ID.</summary>
public sealed record PinnableApp(string Id, string Title, string? AppId, string? Shortcut, string? DesktopId = null);

/// <summary>A keyboard layout Windows can add, as input locale (LCID:KLID).</summary>
public sealed record KeyboardLayout(string Id, string Title);

/// <summary>
/// Start pins, taskbar pins and default apps for new users, written into the image the way PC makers do it:
/// LayoutModification.json in the default profile, TaskbarLayoutModification.xml with LayoutXMLPath, and DISM's
/// default app associations.
/// </summary>
public static partial class ImageLayout
{
    private const string Programs = @"%ALLUSERSPROFILE%\Microsoft\Windows\Start Menu\Programs\";

    public static readonly IReadOnlyList<PinnableApp> Apps =
    [
        new("explorer", "File Explorer", null, @"%APPDATA%\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk", "Microsoft.Windows.Explorer"),
        new("edge", "Microsoft Edge", null, Programs + "Microsoft Edge.lnk", "MSEdge"),
        new("settings", "Settings", "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel", null),
        new("store", "Microsoft Store", "Microsoft.WindowsStore_8wekyb3d8bbwe!App", null),
        new("outlook", "Outlook (new)", "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", null),
        new("teams", "Microsoft Teams", "MSTeams_8wekyb3d8bbwe!MSTeams", null),
        new("calculator", "Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", null),
        new("notepad", "Notepad", "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App", null),
        new("snipping", "Snipping Tool", "Microsoft.ScreenSketch_8wekyb3d8bbwe!App", null),
        new("photos", "Photos", "Microsoft.Windows.Photos_8wekyb3d8bbwe!App", null),
        new("terminal", "Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", null),
        new("word", "Word", null, Programs + "Word.lnk"),
        new("excel", "Excel", null, Programs + "Excel.lnk"),
        new("powerpoint", "PowerPoint", null, Programs + "PowerPoint.lnk"),
        new("outlook-classic", "Outlook (classic)", null, Programs + "Outlook (classic).lnk"),
        new("chrome", "Google Chrome", null, Programs + "Google Chrome.lnk"),
        new("firefox", "Firefox", null, Programs + "Firefox.lnk"),
        new("acrobat", "Adobe Acrobat Reader", null, Programs + "Adobe Acrobat.lnk"),
        new("vlc", "VLC media player", null, Programs + @"VideoLAN\VLC media player.lnk"),
    ];

    /// <summary>File types the media choice opens (VLC names its file types VLC.&lt;extension&gt;).</summary>
    private static readonly string[] MediaTypes = [".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".mp3", ".m4a", ".flac", ".wav", ".ogg", ".wma"];

    public static readonly IReadOnlyList<KeyboardLayout> Keyboards =
    [
        new("0409:00000409", "English (US)"),
        new("1009:00011009", "Canadian Multilingual Standard"),
        new("0c0c:00001009", "Canadian French"),
        new("0809:00000809", "English (UK)"),
        new("040c:0000040c", "French (France)"),
        new("0407:00000407", "German"),
        new("040a:0000040a", "Spanish"),
        new("0410:00000410", "Italian"),
        new("0416:00000416", "Portuguese (Brazil)"),
        new("0413:00020409", "United States-International"),
        new("1009:00000409", "English (Canada), US keyboard"),
        new("0c09:00000409", "English (Australia), US keyboard"),
        new("1409:00000409", "English (New Zealand), US keyboard"),
        new("1809:00001809", "Irish"),
        new("080a:0000080a", "Latin American"),
        new("0807:00000807", "Swiss German"),
        new("100c:0000100c", "Swiss French"),
        new("080c:0000080c", "Belgian French"),
        new("0813:00000813", "Belgian (Period)"),
        new("0413:00000413", "Dutch"),
        new("0816:00000816", "Portuguese (Portugal)"),
        new("041d:0000041d", "Swedish"),
        new("0414:00000414", "Norwegian"),
        new("0406:00000406", "Danish"),
        new("040b:0000040b", "Finnish"),
        new("0415:00000415", "Polish (Programmers)"),
    ];

    /// <summary>The PDF and browser choices, and the associations each writes.</summary>
    private static readonly Dictionary<string, (string App, (string Id, string ProgId)[] Links)> Browsers = new(StringComparer.Ordinal)
    {
        ["edge"] = ("Microsoft Edge", [(".htm", "MSEdgeHTM"), (".html", "MSEdgeHTM"), ("http", "MSEdgeHTM"), ("https", "MSEdgeHTM")]),
        ["chrome"] = ("Google Chrome", [(".htm", "ChromeHTML"), (".html", "ChromeHTML"), ("http", "ChromeHTML"), ("https", "ChromeHTML")]),
        ["firefox"] = ("Firefox", [(".htm", "FirefoxHTML-308046B0AF4A39CB"), (".html", "FirefoxHTML-308046B0AF4A39CB"),
            ("http", "FirefoxURL-308046B0AF4A39CB"), ("https", "FirefoxURL-308046B0AF4A39CB")]),
    };

    private static readonly Dictionary<string, (string App, string ProgId)> PdfApps = new(StringComparer.Ordinal)
    {
        ["edge"] = ("Microsoft Edge", "MSEdgePDF"),
        ["acrobat"] = ("Adobe Acrobat", "Acrobat.Document.DC"),
    };

    public static IEnumerable<string> BrowserIds => Browsers.Keys;
    public static IEnumerable<string> PdfIds => PdfApps.Keys;

    /// <summary>Your own pin: an app ID (Name_publisher!App) or a shortcut (.lnk) in a Start menu folder.</summary>
    public static bool IsOwnPin(string pin) => AppId().IsMatch(pin) || ShortcutPath().IsMatch(pin);

    public static bool IsPin(string pin) => Apps.Any(a => a.Id == pin) || IsOwnPin(pin);

    /// <summary>{"pinnedList":[…]} for the default profile's Shell folder, or null to keep Windows' own pins.</summary>
    public static string? StartJson(IReadOnlyList<string>? pins)
    {
        if (pins is not { Count: > 0 }) return null;
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteStartArray("pinnedList");
            foreach (var pin in pins.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var app = Apps.FirstOrDefault(a => a.Id == pin);
                var (appId, shortcut) = app is not null ? (app.AppId, app.Shortcut) : AppId().IsMatch(pin) ? (pin, null) : ShortcutPath().IsMatch(pin) ? (null, pin) : (null, null);
                if (appId is null && shortcut is null) continue;
                json.WriteStartObject();
                if (appId is not null) json.WriteString("packagedAppId", appId);
                else json.WriteString("desktopAppLink", shortcut);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The taskbar pin list (replacing Windows' own), or null to keep them.</summary>
    public static string? TaskbarXml(IReadOnlyList<string>? pins)
    {
        if (pins is not { Count: > 0 }) return null;
        XNamespace ns = "http://schemas.microsoft.com/Start/2014/LayoutModification";
        XNamespace layout = "http://schemas.microsoft.com/Start/2014/FullDefaultLayout";
        XNamespace taskbar = "http://schemas.microsoft.com/Start/2014/TaskbarLayout";
        var list = new XElement(taskbar + "TaskbarPinList");
        foreach (var pin in pins.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var app = Apps.FirstOrDefault(a => a.Id == pin);
            var appId = app is not null ? app.AppId : AppId().IsMatch(pin) ? pin : null;
            var link = app is not null ? app.Shortcut : ShortcutPath().IsMatch(pin) ? pin : null;
            if (appId is not null)
                list.Add(new XElement(taskbar + "UWA", new XAttribute("AppUserModelID", appId)));
            else if (app?.DesktopId is { } desktop)
                list.Add(new XElement(taskbar + "DesktopApp", new XAttribute("DesktopApplicationID", desktop)));
            else if (link is not null)
                list.Add(new XElement(taskbar + "DesktopApp", new XAttribute("DesktopApplicationLinkPath", link)));
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "LayoutModificationTemplate",
                new XAttribute(XNamespace.Xmlns + "defaultlayout", layout),
                new XAttribute(XNamespace.Xmlns + "taskbar", taskbar),
                new XAttribute("Version", "1"),
                new XElement(ns + "CustomTaskbarLayoutCollection", new XAttribute("PinListPlacement", "Replace"),
                    new XElement(layout + "TaskbarLayout", list))));
        return doc.Declaration + "\n" + doc.ToString();
    }

    /// <summary>Where the taskbar file goes in the image, and the registry value that points Windows at it.</summary>
    public const string TaskbarFile = @"Windows\OEM\TaskbarLayoutModification.xml";
    public static RegistryValue TaskbarPointer => new("SOFTWARE", @"Microsoft\Windows\CurrentVersion\Explorer", "LayoutXMLPath", "SZ", @"C:\" + TaskbarFile);

    /// <summary>
    /// DISM's default app associations: the browser and PDF choices, plus your own exported list (yours wins
    /// for anything both set). Null when there's nothing to set; an error message when your list isn't valid.
    /// </summary>
    public static (string? Xml, string? Problem) DefaultApps(string? browser, string? pdf, string? ownXml, string? media = null)
    {
        var links = new Dictionary<string, (string ProgId, string App)>(StringComparer.OrdinalIgnoreCase);
        if (media == "vlc") foreach (var type in MediaTypes) links[type] = ("VLC" + type, "VLC media player");
        if (browser is not null && Browsers.TryGetValue(browser, out var b))
            foreach (var (id, progId) in b.Links) links[id] = (progId, b.App);
        if (pdf is not null && PdfApps.TryGetValue(pdf, out var p)) links[".pdf"] = (p.ProgId, p.App);
        if (!string.IsNullOrWhiteSpace(ownXml))
        {
            XDocument own;
            try { own = XDocument.Parse(ownXml, LoadOptions.None); }
            catch (XmlException ex) { return (null, $"The default apps list isn't valid XML: {ex.Message}"); }
            if (own.Root?.Name.LocalName != "DefaultAssociations") return (null, "The default apps list should be what Dism /Online /Export-DefaultAppAssociations saves (<DefaultAssociations>).");
            foreach (var a in own.Root.Elements().Where(e => e.Name.LocalName == "Association"))
            {
                if ((string?)a.Attribute("Identifier") is not { Length: > 0 } id || (string?)a.Attribute("ProgId") is not { Length: > 0 } progId)
                    return (null, "Each <Association> needs an Identifier and a ProgId.");
                links[id] = (progId, (string?)a.Attribute("ApplicationName") ?? "");
            }
        }
        if (links.Count == 0) return (null, null);
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("DefaultAssociations",
            links.OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase).Select(l => new XElement("Association",
                new XAttribute("Identifier", l.Key), new XAttribute("ProgId", l.Value.ProgId), new XAttribute("ApplicationName", l.Value.App)))));
        return (doc.Declaration + "\n" + doc.ToString(), null);
    }

    /// <summary>Support details in Settings, System, About.</summary>
    public static IEnumerable<RegistryValue> SupportValues(ImageLook? look)
    {
        const string path = @"Microsoft\Windows\CurrentVersion\OEMInformation";
        if (look is null) yield break;
        if (look.SupportName is { Length: > 0 } n) yield return new RegistryValue("SOFTWARE", path, "Manufacturer", "SZ", n);
        if (look.SupportPhone is { Length: > 0 } ph) yield return new RegistryValue("SOFTWARE", path, "SupportPhone", "SZ", ph);
        if (look.SupportUrl is { Length: > 0 } u) yield return new RegistryValue("SOFTWARE", path, "SupportURL", "SZ", u);
        if (look.SupportHours is { Length: > 0 } h) yield return new RegistryValue("SOFTWARE", path, "SupportHours", "SZ", h);
    }

    /// <summary>Light or dark, transparency and accent colour, for every new user (the default profile's Personalize values).</summary>
    public static IEnumerable<RegistryValue> ThemeValues(ImageLook? look)
    {
        const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        if (look?.Theme is not { } t) yield break;
        static RegistryValue Dword(string path, string name, bool on) => new("DEFAULTUSER", path, name, "DWORD", on ? "1" : "0");
        if (t.Windows is { } windows) yield return Dword(personalize, "SystemUsesLightTheme", windows == "light");
        if (t.Apps is { } apps) yield return Dword(personalize, "AppsUseLightTheme", apps == "light");
        if (t.Transparency is { } see) yield return Dword(personalize, "EnableTransparency", see);
        if (t.AccentOnTaskbar) yield return Dword(personalize, "ColorPrevalence", true);
        if (t.AccentOnTitleBars) yield return Dword(@"Software\Microsoft\Windows\DWM", "ColorPrevalence", true);
    }

    /// <summary>The wallpaper's place in the image, which the answer file names as the desktop background.</summary>
    public static string WallpaperFolder => @"Windows\Web\Wallpaper\DeviceHaven";

    [GeneratedRegex(@"^[A-Za-z0-9.\-]{2,100}_[a-z0-9]{13}![A-Za-z0-9.\-]{1,100}$")]
    private static partial Regex AppId();

    [GeneratedRegex(@"^%(ALLUSERSPROFILE|APPDATA)%\\Microsoft\\Windows\\Start Menu\\Programs\\[^<>""|?*:]{1,200}\.lnk$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortcutPath();
}
