using System.Text.Json;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>Where imaging files live: the server's data folder, under "imaging".</summary>
public sealed class ImagingFiles(string root)
{
    public string Root => root;
    public string SourcePath(Guid id) => Path.Combine(root, "sources", $"{id:N}.iso");
    public string DriverPath(Guid id) => Path.Combine(root, "drivers", $"{id:N}.zip");
    public string FilePath(Guid id) => Path.Combine(root, "files", $"{id:N}.bin");
    public string SxsPath(Guid imageId) => Path.Combine(root, "images", $"{imageId:N}", "sxs.zip");
    public string UpdatePath(Guid id, string fileName) => Path.Combine(root, "updates", $"{id:N}{Path.GetExtension(fileName).ToLowerInvariant()}");
    public string IncomingDir(Guid imageId) => Path.Combine(root, "images", $"{imageId:N}", "incoming");
    public string BuiltDir(Guid imageId) => Path.Combine(root, "images", $"{imageId:N}", "built");

    /// <summary>Free space where imaging files go, in bytes.</summary>
    public long FreeBytes()
    {
        Directory.CreateDirectory(root);
        try { return new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return long.MaxValue; }
    }

    /// <summary>Streams a request body to <paramref name="path"/>, hashing as it goes. Nothing is kept if it fails or is too big.</summary>
    public static async Task<(string? Sha256, long Size, string? Problem)> ReceiveAsync(Stream body, string path, long maxBytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > maxBytes) { Delete(part); return (null, 0, $"The file is bigger than the {maxBytes / (1024 * 1024 * 1024)} GB limit."); }
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (size == 0) { Delete(part); return (null, 0, "The file is empty."); }
            File.Move(part, path, overwrite: true);
            return (Convert.ToHexStringLower(sha.GetHashAndReset()), size, null);
        }
        catch
        {
            Delete(part);
            throw;
        }
    }

    /// <summary>Moves a finished upload (already fingerprinted) to <paramref name="path"/>.</summary>
    /// <summary>
    /// The ISO's sources\sxs folder (where .NET Framework 3.5 comes from) as a ZIP for the builder.
    /// Null when the ISO has none.
    /// </summary>
    public static (string Sha256, long Size)? WriteSxs(WindowsMedia media, string path)
    {
        var parts = media.AllFiles().Where(f => f.Name.StartsWith(@"sources\sxs\", StringComparison.OrdinalIgnoreCase)).ToList();
        if (parts.Count == 0) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach (var (name, inside) in parts)
            {
                var entry = zip.CreateEntry(name[@"sources\sxs\".Length..].Replace('\\', '/'), CompressionLevel.NoCompression);
                using var target = entry.Open();
                using var source = media.Open(inside);
                source.CopyTo(target);
            }
        }
        using var check = File.OpenRead(path);
        return (Convert.ToHexStringLower(SHA256.HashData(check)), check.Length);
    }

    public static (string? Sha256, long Size, string? Problem) Adopt(Uploads.Finished upload, string path, long maxBytes)
    {
        if (upload.Size > maxBytes)
        {
            Uploads.Discard(upload);
            return (null, 0, $"The file is bigger than the {maxBytes / (1024 * 1024 * 1024)} GB limit.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Move(upload.Path, path, overwrite: true);
        return (upload.Sha256, upload.Size, null);
    }

    public static async Task<string> HashAsync(Stream stream, CancellationToken ct) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));

    public string CapturePartPath(Guid captureId) => Path.Combine(root, "captures", $"{captureId:N}.part");
    public string CapturedPath(Guid sourceId) => Path.Combine(root, "captures", $"{sourceId:N}.wim");

    /// <summary>A captured Windows shares its ISO's boot files: its source file is a link to the ISO (a copy where links can't be made).</summary>
    public void LinkSource(Guid sourceId, Guid isoSourceId)
    {
        var link = SourcePath(sourceId);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { File.CreateSymbolicLink(link, SourcePath(isoSourceId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { File.Copy(SourcePath(isoSourceId), link, overwrite: true); }
    }

    public string VersionDir(Guid imageId, int version) => Path.Combine(root, "images", $"{imageId:N}", "versions", version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// A build's uploads become the image's files. The build they replace is kept as an earlier version
    /// (when <paramref name="keepAs"/> is given), otherwise removed.
    /// </summary>
    public void Promote(Guid imageId, int? keepAs = null)
    {
        var built = BuiltDir(imageId);
        if (Directory.Exists(built))
        {
            if (keepAs is { } version)
            {
                var kept = VersionDir(imageId, version);
                if (Directory.Exists(kept)) Directory.Delete(kept, recursive: true);
                Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                Directory.Move(built, kept);
            }
            else Directory.Delete(built, recursive: true);
        }
        Directory.Move(IncomingDir(imageId), built);
    }

    /// <summary>Swaps an earlier build back in; the build in use becomes the earlier version <paramref name="currentVersion"/>.</summary>
    public void SwapVersion(Guid imageId, int version, int currentVersion)
    {
        var built = BuiltDir(imageId);
        var earlier = VersionDir(imageId, version);
        var parked = VersionDir(imageId, currentVersion);
        if (Directory.Exists(parked)) Directory.Delete(parked, recursive: true);
        if (Directory.Exists(built)) Directory.Move(built, parked);
        Directory.Move(earlier, built);
    }

    public bool HasVersion(Guid imageId, int version) => Directory.Exists(VersionDir(imageId, version));

    public void DeleteVersion(Guid imageId, int version)
    {
        var dir = VersionDir(imageId, version);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public void ClearIncoming(Guid imageId)
    {
        var dir = IncomingDir(imageId);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public void RemoveImage(Guid imageId)
    {
        var dir = Path.Combine(root, "images", $"{imageId:N}");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The files for a bootable USB drive: everything from the Windows ISO, the built image in place of
/// Microsoft's (split into pieces under 4 GB so it fits on FAT32), and the answer file. Written as a
/// ZIP straight to the download, without a copy on the server's disk.
/// </summary>
public static class UsbMedia
{
    /// <summary>
    /// The Windows PE that starts DeviceHaven's installer from a USB drive: the one the server makes from the ISO,
    /// or, for images built before that, the build's own. Null for builds too old to use the installer.
    /// </summary>
    public static string? InstallerPe(OsImage image, string builtDir, string? serverPe)
    {
        if (image.BuiltFeatures < ImageFeatures.UsbInstaller) return null;
        if (serverPe is not null) return serverPe;
        return image.Files.Any(f => f.Name == "boot.wim") ? Path.Combine(builtDir, "boot.wim") : null;
    }

    /// <summary>
    /// The drive's files. With a plan, the drive starts DeviceHaven's installer (the built boot.wim), which reads
    /// DeviceHaven\usb.json and asks which disk to use. Without one, Windows Setup runs from the answer file.
    /// </summary>
    public static void Write(Stream output, WindowsMedia media, string builtDir, IReadOnlyList<ImageOutputFile> files, string autounattend, string imageName,
        UsbPlan? plan = null, string? wifiProfile = null, IReadOnlyList<(string Name, string Path)>? drivers = null, string? installerPe = null)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var replaced = new List<string> { @"sources\install.wim", @"sources\install.esd", @"sources\install.swm", "autounattend.xml" };
        if (plan is not null) replaced.Add(WindowsMedia.BootWim);
        var buffer = new byte[1 << 20];
        foreach (var (name, path) in media.AllFiles())
        {
            if (replaced.Any(r => name.Equals(r, StringComparison.OrdinalIgnoreCase))) continue;
            if (name.StartsWith(@"sources\install", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) continue;
            using var source = media.Open(path);
            Copy(zip, name.Replace('\\', '/'), source, buffer);
        }
        // Split pieces if the image was split, otherwise the single file.
        var pieces = files.Where(f => f.Name.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var f in pieces.Count > 0 ? pieces : files.Where(f => f.Name == "install.wim").ToList())
        {
            using var source = File.OpenRead(Path.Combine(builtDir, f.Name));
            Copy(zip, $"sources/{f.Name}", source, buffer);
        }
        string readme;
        if (plan is not null)
        {
            using (var boot = File.OpenRead(installerPe ?? Path.Combine(builtDir, "boot.wim"))) Copy(zip, "sources/boot.wim", boot, buffer);
            using (var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(plan, ProtocolJson.Default.UsbPlan))) Copy(zip, "DeviceHaven/usb.json", json, buffer);
            foreach (var (name, path) in drivers ?? [])
                using (var pack = File.OpenRead(path)) Copy(zip, $"DeviceHaven/drivers/{name}", pack, buffer);
            readme = $"""
                DeviceHaven: {imageName}

                1. Use a USB drive of 16 GB or more. Format it as FAT32 (everything on it is erased).
                2. Copy everything in this ZIP onto the drive, keeping the folders.
                3. Boot the PC from the USB drive (usually F12, F11, Esc or F8 at power-on) in UEFI mode.
                4. Check the disk it shows. With one disk it starts after 10 seconds (press Esc to stop);
                   with more than one, type the number of the disk to erase.
                5. When it says so, take the USB drive out. Windows finishes setting up, then enrols in DeviceHaven.

                Starting a PC from the drive again asks before erasing anything.
                If the install stops, what it showed (and Windows' own log) is saved on the drive in DeviceHaven\logs.
                DeviceHaven\usb.json contains the local admin password, the enrolment code and any Wi-Fi password: keep the drive safe.
                """;
        }
        else
        {
            using (var answer = new MemoryStream(Encoding.UTF8.GetBytes(autounattend))) Copy(zip, "autounattend.xml", answer, buffer);
            // Windows Setup copies sources\$OEM$\$$ into C:\Windows, where the agent finds the Wi-Fi network.
            if (wifiProfile is not null)
                using (var wifi = new MemoryStream(Encoding.UTF8.GetBytes(wifiProfile))) Copy(zip, "sources/$OEM$/$$/Setup/DeviceHaven/wifi.xml", wifi, buffer);
            readme = $"""
                DeviceHaven: {imageName}

                1. Use a USB drive of 16 GB or more. Format it as FAT32 (everything on it is erased).
                2. Copy everything in this ZIP onto the drive, keeping the folders.
                3. Boot the PC from the USB drive (usually F12, F11, Esc or F8 at power-on) in UEFI mode.
                4. Windows Setup asks which disk to install on. Everything after that happens by itself,
                   then the PC enrols in DeviceHaven.

                Build the image again in DeviceHaven for the newer installer that needs no Windows Setup screens.
                The answer file on this drive contains the local admin password and an enrolment code: keep the drive safe.
                """;
        }
        using (var text = new MemoryStream(Encoding.UTF8.GetBytes(readme.Replace("\n", "\r\n", StringComparison.Ordinal)))) Copy(zip, "DeviceHaven-README.txt", text, buffer);
    }

    /// <summary>Marks a boot stick, so the installer knows to wait for it to be taken out before restarting.</summary>
    public const string BootStickMarker = "DeviceHaven/boot-stick.txt";

    /// <summary>
    /// A small USB boot stick, like network boot without the router settings: the ISO's start-up files and the
    /// server's Windows PE, which shows a code and waits for approval in the console, then downloads the image
    /// from the server. No Windows image, no passwords and no enrolment code are on it, so one stick does any
    /// number of PCs and any image.
    /// </summary>
    public static void WriteBootStick(Stream output, WindowsMedia media, string windowsPe, string server)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var buffer = new byte[1 << 20];
        foreach (var (name, path) in media.AllFiles())
        {
            // Only what starts the PC: the boot manager, its settings and fonts, and the ramdisk file.
            var startUp = name.StartsWith(@"efi\", StringComparison.OrdinalIgnoreCase) || name.StartsWith(@"boot\", StringComparison.OrdinalIgnoreCase)
                || name.Equals("bootmgr", StringComparison.OrdinalIgnoreCase) || name.Equals("bootmgr.efi", StringComparison.OrdinalIgnoreCase);
            if (!startUp) continue;
            using var source = media.Open(path);
            Copy(zip, name.Replace('\\', '/'), source, buffer);
        }
        using (var pe = File.OpenRead(windowsPe)) Copy(zip, "sources/boot.wim", pe, buffer);
        var readme = $"""
            DeviceHaven USB boot stick

            It starts a PC and connects it to your DeviceHaven server ({server}), like starting from the network.
            The image comes from the server, so the stick stays small and works for any image and any number of PCs.

            1. Use a USB drive of 2 GB or more. Format it as FAT32 (everything on it is erased).
            2. Copy everything in this ZIP onto the drive, keeping the folders.
            3. Plug the PC into the network with a cable, then start it from the USB drive
               (usually F12, F11, Esc or F8 at power-on) in UEFI mode. Secure Boot can stay on.
            4. The PC shows a code. Approve it on the Imaging page of the DeviceHaven console and choose the image,
               or pre-stage the PC there so it starts by itself.
            5. Take the USB drive out when the PC says so.

            Nothing on a PC is changed until it's approved. The stick holds no passwords.
            """;
        using (var text = new MemoryStream(Encoding.UTF8.GetBytes(readme.Replace("\n", "\r\n", StringComparison.Ordinal)))) Copy(zip, "DeviceHaven-README.txt", text, buffer);
        using (var marker = new MemoryStream("DeviceHaven boot stick"u8.ToArray())) Copy(zip, BootStickMarker, marker, buffer);
    }

    private static void Copy(ZipArchive zip, string name, Stream source, byte[] buffer)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var target = entry.Open();
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0) target.Write(buffer, 0, read);
    }
}
