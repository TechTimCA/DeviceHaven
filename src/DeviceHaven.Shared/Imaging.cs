using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceHaven.Shared;

/// <summary>A registry value written into an image. Hive is SOFTWARE, SYSTEM or DEFAULTUSER (the template for every new user).</summary>
public sealed record RegistryValue(string Hive, string Path, string Name, string Type, string Value);

public sealed record ImageDriver(Guid Id, string Name, string Sha256, long SizeBytes);

public static partial class ImageRules
{
    /// <summary>A Windows capability name (Get-WindowsCapability), such as OpenSSH.Server~~~~0.0.1.0 or Rsat.* for all RSAT tools.</summary>
    public static bool IsCapabilityName(string? name) =>
        name is { Length: >= 3 and <= 200 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '~' or '_' or '-' or '*');

    /// <summary>Whether a driver pack is for this PC model: a listed model is part of the PC's model name (or the other way round).</summary>
    public static bool ModelMatches(string? model, IReadOnlyList<string>? models)
    {
        if (string.IsNullOrWhiteSpace(model) || models is not { Count: > 0 }) return false;
        var m = model.Trim();
        return models.Any(x => x.Trim() is { Length: >= 2 } entry
            && (m.Contains(entry, StringComparison.OrdinalIgnoreCase) || entry.Contains(m, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// A folder on the PC's Windows drive, written without the drive: ProgramData\Contoso. Nothing that climbs
    /// out, and not straight into Windows' own system folders.
    /// </summary>
    public static bool IsImageFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.Length > 200 || Path.IsPathRooted(folder) || folder.Contains(':', StringComparison.Ordinal)) return false;
        var parts = folder.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Trim() != p || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)) return false;
        var path = string.Join('\\', parts);
        string[] guarded = [@"Windows\System32", @"Windows\SysWOW64", @"Windows\WinSxS", @"Windows\servicing", "Boot", "EFI"];
        return !guarded.Any(g => path.Equals(g, StringComparison.OrdinalIgnoreCase) || path.StartsWith(g + "\\", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>A Windows update package (.msu or .cab) to add to the image.</summary>
public sealed record ImageUpdate(Guid Id, string Name, string FileName, string Sha256, long SizeBytes);

/// <summary>The agent installer to put inside the image, so new PCs enrol themselves.</summary>
public sealed record ImageAgentMsi(string Version, string Sha256, long SizeBytes);

/// <summary>
/// The network boot environment, built with the image: Windows PE from the ISO with the
/// DeviceHaven installer added, and a boot configuration tuned for fast TFTP.
/// </summary>
public sealed record ImageBootPayload(string BootWimSha256, long BootWimSize, int BootIndex, string BcdSha256, long BcdSize,
    string HelperSha256, long HelperSize, string BootConfigJson);

/// <summary>
/// Build (or just look inside) a Windows image on a PC with the agent. The PC downloads the
/// install image from the server, edits it with Windows' own DISM, and uploads the result.
/// </summary>
public sealed record ImageBuildPayload(
    Guid ImageId,
    int Version,
    string Token,
    string SourceFile,              // install.wim or install.esd
    string SourceSha256,
    long SourceSize,
    int EditionIndex,
    bool InspectOnly,
    IReadOnlyList<string> RemoveApps,
    IReadOnlyList<string> DisableFeatures,
    IReadOnlyList<RegistryValue> Registry,
    IReadOnlyList<ImageDriver> Drivers,
    ImageAgentMsi? Agent,
    bool Split,
    ImageBootPayload? Boot = null,
    IReadOnlyList<ImageUpdate>? Updates = null,
    ImageLatestUpdate? LatestUpdate = null,
    IReadOnlyList<string>? EnableFeatures = null,
    ImageFileItem? Sxs = null,                      // the ISO's sources\sxs folder as a ZIP, for .NET Framework 3.5
    IReadOnlyList<ImageFileItem>? Files = null,
    string? StartLayoutJson = null,                 // Start pins for new users
    string? TaskbarLayoutXml = null,                // taskbar pins for new users
    string? DefaultAppsXml = null,                  // which app opens web links, PDFs and so on
    IReadOnlyList<ImageTextFile>? TextFiles = null);  // small files written into the image, such as website shortcuts

/// <summary>A small text file written into the image at Path (under the Windows drive, like Users\Public\Desktop\Help.url).</summary>
public sealed record ImageTextFile(string Path, string Content);

/// <summary>A file the builder downloads and puts into the image: Folder is under the Windows drive (ProgramData\Contoso).</summary>
public sealed record ImageFileItem(Guid Id, string FileName, string Sha256, long SizeBytes, string Folder, bool Unzip);

/// <summary>The newest Windows update for the image's build: the PC building the image fetches it from Microsoft's Update Catalog.</summary>
public sealed record ImageLatestUpdate(string Kb, int Build, string Arch);

public sealed record ImageProgress(string Step, int Percent, string? Log = null);

public sealed record ImageOutputFile(string Name, long SizeBytes, string Sha256);

public sealed record ProvisionedApp(string DisplayName, string PackageName, string? Version);

public sealed record WindowsFeatureState(string Name, string State);

public sealed record ImageInspection(IReadOnlyList<ProvisionedApp> Apps, IReadOnlyList<WindowsFeatureState> Features);

public sealed record ImageBuildDone(bool Success, string Message, IReadOnlyList<ImageOutputFile> Files, ImageInspection? Inspection = null);

public static partial class ImageRules
{
    public const long MaxSourceBytes = 12L * 1024 * 1024 * 1024;
    public const long MaxOutputBytes = 16L * 1024 * 1024 * 1024;
    public const long SplitBytes = 3800L * 1024 * 1024;   // FAT32 USB drives can't hold files of 4 GB or more

    /// <summary>Never removed from an image: DeviceHaven needs winget (App Installer), and these keep other apps working.</summary>
    public static readonly IReadOnlyList<string> ProtectedApps =
    [
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.SecHealthUI",
        "Microsoft.VCLibs", "Microsoft.UI.Xaml", "Microsoft.NET.Native", "Microsoft.WindowsAppRuntime", "Microsoft.ApplicationCompatibilityEnhancements",
        "Microsoft.HEIFImageExtension", "Microsoft.HEVCVideoExtension", "Microsoft.VP9VideoExtensions", "Microsoft.WebMediaExtensions",
        "Microsoft.WebpImageExtension", "Microsoft.RawImageExtension", "Microsoft.AV1VideoExtension", "Microsoft.AVCEncoderVideoExtension",
        "Microsoft.MPEG2VideoExtension", "Microsoft.Winget.Source", "Microsoft.WidgetsPlatformRuntime",
    ];

    public static bool IsProtected(string displayName) =>
        ProtectedApps.Any(p => displayName.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static readonly IReadOnlySet<string> Hives = new HashSet<string>(StringComparer.Ordinal) { "SOFTWARE", "SYSTEM", "DEFAULTUSER" };

    /// <summary>A registry value safe to write: a known hive, a plain relative path, DWORD or text.</summary>
    public static bool IsValid(RegistryValue v) =>
        Hives.Contains(v.Hive)
        && v.Path.Length is > 0 and <= 400 && !v.Path.StartsWith('\\') && !v.Path.Contains("..", StringComparison.Ordinal) && !v.Path.Any(char.IsControl)
        && v.Name.Length <= 200 && !v.Name.Any(char.IsControl)
        && v.Value.Length <= 2000 && !v.Value.Any(char.IsControl)
        && v.Type switch
        {
            "DWORD" => uint.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) || int.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            "SZ" => true,
            _ => false,
        };

    /// <summary>Names a build may upload: the image (whole or split for USB) and nothing else.</summary>
    public static bool IsOutputName(string name) => OutputName().IsMatch(name);

    /// <summary>A Windows feature name as DISM spells it.</summary>
    public static bool IsFeatureName(string name) => FeatureName().IsMatch(name);

    [GeneratedRegex(@"^(install([2-9])?\.(wim|swm)|boot\.wim|bcd)$")]
    private static partial Regex OutputName();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex FeatureName();
}
