using System.Text.RegularExpressions;

namespace DeviceHaven.Shared;

/// <summary>
/// Reads the PC's UEFI start-up list (bcdedit /enum firmware) to find its network (PXE) entry, so the
/// agent can start the PC from the network once, for a reinstall pushed from the console.
/// </summary>
public static partial class FirmwareBoot
{
    public sealed record Entry(string Id, string Description);

    public static IReadOnlyList<Entry> Parse(string bcdeditOutput)
    {
        var list = new List<Entry>();
        string? id = null;
        foreach (var raw in bcdeditOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (IdLine().Match(line) is { Success: true } m) { id = m.Groups[1].Value; continue; }
            if (id is not null && DescriptionLine().Match(line) is { Success: true } d)
            {
                list.Add(new Entry(id, d.Groups[1].Value.Trim()));
                id = null;
            }
        }
        return list;
    }

    /// <summary>The network entry to start from: IPv4 PXE first, then any other network entry. Null when there is none.</summary>
    public static Entry? NetworkEntry(IReadOnlyList<Entry> entries)
    {
        static bool Network(Entry e) => NetworkWords().IsMatch(e.Description) && !e.Description.Contains("HTTP", StringComparison.OrdinalIgnoreCase);
        return entries.FirstOrDefault(e => Network(e) && e.Description.Contains("IPv4", StringComparison.OrdinalIgnoreCase) && !e.Description.Contains("IPv6", StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => Network(e) && !e.Description.Contains("IPv6", StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(Network);
    }

    [GeneratedRegex(@"^identifier\s+(\{[0-9A-Za-z\-]+\})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex IdLine();

    [GeneratedRegex(@"^description\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DescriptionLine();

    [GeneratedRegex(@"PXE|IPv4|IPv6|Network|NIC|LAN|Ethernet|Onboard NIC", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkWords();
}
