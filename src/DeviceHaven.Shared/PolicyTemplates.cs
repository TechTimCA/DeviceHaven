namespace DeviceHaven.Shared;

/// <summary>
/// Policy templates (ADMX and ADML files): Windows' own, read from a PC's C:\Windows\PolicyDefinitions, and the
/// ones Microsoft, Google and Mozilla publish for their apps, downloaded from them by a PC. Nobody uploads anything.
/// </summary>
public static class PolicyTemplateSources
{
    public const string Windows = "windows", Edge = "edge", Chrome = "chrome", Office = "office", Firefox = "firefox";

    public sealed record Source(string Id, string Name, string Where);

    public static readonly IReadOnlyList<Source> All =
    [
        new(Windows, "Windows", "Read from a PC's own C:\\Windows\\PolicyDefinitions, so it matches the Windows your PCs run."),
        new(Edge, "Microsoft Edge", "Microsoft's Edge policy templates, from edgeupdates.microsoft.com."),
        new(Chrome, "Google Chrome", "Google's Chrome policy templates, from dl.google.com."),
        new(Office, "Microsoft Office", "Microsoft's Office (Microsoft 365 Apps) administrative templates, from the Microsoft Download Center."),
        new(Firefox, "Mozilla Firefox", "Mozilla's Firefox policy templates, from their GitHub releases."),
    ];

    public static bool IsKnown(string id) => All.Any(s => s.Id == id);

    /// <summary>A language tag such as en-US: letters and one hyphen.</summary>
    public static bool IsLanguage(string tag) => tag.Length is >= 2 and <= 12 && tag.All(c => char.IsAsciiLetter(c) || c == '-');
}

/// <summary>Collect these template sources and upload them as one zip to api/agent/policy-templates/{CollectionId}.</summary>
public sealed record PolicyTemplatesPayload(Guid CollectionId, IReadOnlyList<string> Sources, string Language = "en-US");

/// <summary>What the PC found for one source: its version, the files, or why it couldn't get them.</summary>
public sealed record PolicyTemplateSourceResult(string Id, bool Ok, string? Version, int Files, string? Detail);

/// <summary>manifest.json in the uploaded zip.</summary>
public sealed record PolicyTemplateManifest(string Language, IReadOnlyList<PolicyTemplateSourceResult> Sources);
