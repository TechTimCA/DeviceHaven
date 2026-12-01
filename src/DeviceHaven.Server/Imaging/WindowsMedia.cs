using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using DiscUtils;

namespace DeviceHaven.Server.Imaging;

/// <summary>One Windows edition inside install.wim/esd (Home, Pro, Education…).</summary>
public sealed record WindowsEdition(int Index, string Name, string? EditionId, string? Build, string? Arch, IReadOnlyList<string> Languages, long SizeBytes);

/// <summary>
/// Reads Windows installation media (an ISO from Microsoft) without mounting it or
/// needing Windows: the UDF file system with DiscUtils, and the edition list from the
/// install image's own header.
/// </summary>
public sealed class WindowsMedia : IDisposable
{
    private readonly Stream _iso;
    private readonly DiscFileSystem _fs;

    public WindowsMedia(string isoPath)
    {
        _iso = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            _fs = DiscUtils.Udf.UdfReader.Detect(_iso)
                ? new DiscUtils.Udf.UdfReader(_iso)
                : new DiscUtils.Iso9660.CDReader(_iso, joliet: true);
        }
        catch
        {
            _iso.Dispose();
            throw;
        }
        InstallImagePath = new[] { @"sources\install.wim", @"sources\install.esd" }.FirstOrDefault(Exists);
    }

    /// <summary>sources\install.wim or sources\install.esd; null when this isn't Windows installation media.</summary>
    public string? InstallImagePath { get; }

    public bool Exists(string path) => _fs.FileExists(path);

    public long Length(string path) => _fs.GetFileLength(path);

    public Stream Open(string path) => _fs.OpenFile(path, FileMode.Open, FileAccess.Read);

    /// <summary>Every file on the media: a clean relative name with backslashes, and the path to open it by.</summary>
    public IReadOnlyList<(string Name, string Path)> AllFiles() =>
        _fs.GetFiles("", "*.*", SearchOption.AllDirectories)
            .Select(f => (Clean(f), f))
            .OrderBy(f => f.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>"/boot/bcd." or "\\SETUP.EXE;1" → "boot\\bcd", "SETUP.EXE".</summary>
    private static string Clean(string path)
    {
        var name = path.Replace('/', '\\').TrimStart('\\');
        var version = name.LastIndexOf(';');
        if (version > name.LastIndexOf('\\')) name = name[..version];
        return name.EndsWith('.') ? name[..^1] : name;
    }

    public IReadOnlyList<WindowsEdition> Editions()
    {
        if (InstallImagePath is null) return [];
        using var wim = Open(InstallImagePath);
        return WimInfo.ReadEditions(wim);
    }

    public void Dispose()
    {
        _fs.Dispose();
        _iso.Dispose();
    }
}

/// <summary>Reads the XML description every WIM/ESD carries uncompressed, without unpacking anything.</summary>
public static class WimInfo
{
    private static readonly byte[] Magic = "MSWIM\0\0\0"u8.ToArray();

    public static IReadOnlyList<WindowsEdition> ReadEditions(Stream wim)
    {
        var header = new byte[208];
        wim.Position = 0;
        wim.ReadExactly(header);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Not a Windows image (WIM/ESD) file.");
        // rhXmlData: 7-byte size + flags byte, then offset, at byte 72.
        var size = (long)(BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72)) & 0x00FF_FFFF_FFFF_FFFF);
        var offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(80));
        if (size is <= 0 or > 64 * 1024 * 1024 || offset <= 0) throw new InvalidDataException("The image's description is missing.");
        var xml = new byte[size];
        wim.Position = offset;
        wim.ReadExactly(xml);
        return Parse(Encoding.Unicode.GetString(xml).TrimStart('﻿'));
    }

    public static IReadOnlyList<WindowsEdition> Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        return doc.Root!.Elements("IMAGE").Select(image =>
        {
            var windows = image.Element("WINDOWS");
            var version = windows?.Element("VERSION");
            var build = version?.Element("BUILD")?.Value is { } b ? $"{b}{(version.Element("SPBUILD")?.Value is { } sp ? "." + sp : "")}" : null;
            var arch = windows?.Element("ARCH")?.Value switch { "9" => "x64", "12" => "ARM64", "0" => "x86", var other => other };
            return new WindowsEdition(
                int.Parse(image.Attribute("INDEX")!.Value, CultureInfo.InvariantCulture),
                image.Element("DISPLAYNAME")?.Value ?? image.Element("NAME")?.Value ?? $"Image {image.Attribute("INDEX")!.Value}",
                windows?.Element("EDITIONID")?.Value,
                build,
                arch,
                windows?.Element("LANGUAGES")?.Elements("LANGUAGE").Select(l => l.Value).ToList() ?? [],
                long.TryParse(image.Element("TOTALBYTES")?.Value, CultureInfo.InvariantCulture, out var bytes) ? bytes : 0);
        }).ToList();
    }
}
