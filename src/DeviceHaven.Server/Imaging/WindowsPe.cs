using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>Whether an ISO's Windows PE is ready to start PCs from the network.</summary>
public sealed record PeStatus(string State, string? Message = null)
{
    public const string Ready = "ready", Preparing = "preparing", Failed = "failed", Unavailable = "unavailable";
}

/// <summary>
/// Makes each ISO's network boot Windows PE on this server, as soon as the ISO is added, with no image build
/// and no Windows PC: Windows PE from the ISO with the DeviceHaven installer in it, started in place of Windows
/// Setup. It's made again when the installer or this server's addresses change. On Linux it uses wimlib and
/// hivex; on Windows, DISM and reg.exe.
/// </summary>
public sealed class WindowsPe(Store store, ImagingFiles files, BootHelper helper, CertificateProvider certs, ServerAddresses addresses,
    ILogger<WindowsPe> log) : BackgroundService
{
    /// <summary>Bumped whenever what goes into Windows PE changes, so every ISO's is made again.</summary>
    private const string Recipe = "2";
    private const string CmdLine = @"X:\Windows\System32\DeviceHaven\DeviceHaven.Boot.exe";
    private const string WinPeShl = "[LaunchApps]\r\n%SYSTEMROOT%\\System32\\wpeinit.exe\r\n%SYSTEMROOT%\\System32\\DeviceHaven\\DeviceHaven.Boot.exe\r\n";

    private readonly ConcurrentDictionary<Guid, PeStatus> _status = new();
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly ConcurrentBag<Guid> _unbootable = [];

    /// <summary>Tests: makes the Windows PE file (from the staged folder) instead of wimlib or DISM.</summary>
    internal Func<string, string, CancellationToken, Task>? MakeForTests { get; set; }
    /// <summary>Tests: puts boot manager files where Windows PE's would be taken out.</summary>
    internal Action<string>? BootFilesForTests { get; set; }

    public string Dir(Guid sourceId) => Path.Combine(files.Root, "pe", $"{sourceId:N}");
    public string BootWimPath(Guid sourceId) => Path.Combine(Dir(sourceId), "boot.wim");
    private string StampPath(Guid sourceId) => Path.Combine(Dir(sourceId), "stamp");
    /// <summary>Windows PE's own boot manager and its files (Windows\Boot\EFI and Fonts), as the network sends them.</summary>
    private string BootFilesDir(Guid sourceId) => Path.Combine(Dir(sourceId), "bootfiles");

    /// <summary>
    /// A boot manager file from inside this ISO's Windows PE, for a name the PC asks for over the network, or null.
    /// The network needs this boot manager, the one Microsoft's own network install server (WDS) takes from
    /// Windows PE: the ISO's efi\boot\bootx64.efi is made for USB drives and DVDs, and stops with 0xc0000225
    /// as soon as it has to load Windows PE over the network.
    /// </summary>
    public string? BootFile(Guid sourceId, string name)
    {
        if (ReadyPath(sourceId) is null) return null;
        var root = BootFilesDir(sourceId);
        if (!Directory.Exists(root)) return null;
        name = name.Replace('/', '\\').TrimStart('\\').ToLowerInvariant();
        string? inside = name switch
        {
            "bootmgfw.efi" or @"boot\x64\bootmgfw.efi" or @"efi\boot\bootx64.efi" or @"efi\microsoft\boot\bootmgfw.efi" => "efi\\bootmgfw.efi",
            _ when name.StartsWith(@"efi\microsoft\boot\fonts\", StringComparison.Ordinal) => "fonts\\" + name[@"efi\microsoft\boot\fonts\".Length..],
            _ when name.StartsWith(@"boot\fonts\", StringComparison.Ordinal) => "fonts\\" + name[@"boot\fonts\".Length..],
            _ when name.StartsWith(@"efi\microsoft\boot\", StringComparison.Ordinal) => "efi\\" + name[@"efi\microsoft\boot\".Length..],
            _ => null,
        };
        if (inside is null || inside.Contains("..", StringComparison.Ordinal)) return null;
        // The folders keep Windows' mixed case; the PC's request may not.
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .FirstOrDefault(f => Path.GetRelativePath(root, f).Replace('/', '\\').Equals(inside, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The ISOs that can start PCs from the network (captured Windows uses its ISO's).</summary>
    public IReadOnlyList<WindowsSource> BootSources() => store.ListSources().Where(s => s.CapturedFrom is null && s.Boot is not null).ToList();

    public PeStatus Status(Guid sourceId)
    {
        if (Missing() is { } missing) return new PeStatus(PeStatus.Unavailable, missing);
        if (store.GetSource(sourceId) is not { Boot: not null } source) return new PeStatus(PeStatus.Unavailable, "That ISO has no Windows PE in it.");
        if (_status.TryGetValue(sourceId, out var s) && s.State is PeStatus.Preparing or PeStatus.Failed) return s;
        return IsCurrent(source) ? new PeStatus(PeStatus.Ready) : new PeStatus(PeStatus.Preparing, "Waiting to be made");
    }

    /// <summary>Windows PE for this ISO if it's made and current, else null.</summary>
    public string? ReadyPath(Guid sourceId) =>
        store.GetSource(sourceId) is { Boot: not null } source && IsCurrent(source) && File.Exists(BootWimPath(sourceId)) ? BootWimPath(sourceId) : null;

    /// <summary>Asks for any ISO whose Windows PE is missing or out of date to be made now.</summary>
    public void Kick()
    {
        try { _kick.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>What this server lacks to make Windows PE, or null.</summary>
    public string? Missing()
    {
        if (helper.Current is null) return "This server doesn't have the network install program (DeviceHaven.Boot.exe). Reinstall or upgrade the server.";
        if (!File.Exists(helper.BcdPath)) return "This server doesn't have the network boot configuration (pxe.bcd). Reinstall or upgrade the server.";
        if (OperatingSystem.IsWindows() || MakeForTests is not null) return null;
        foreach (var tool in new[] { "wimlib-imagex", "hivexregedit" })
            if (Which(tool) is null) return $"{tool} isn't installed. Run: apt install wimtools libwin-hivex-perl";
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PrepareAllAsync(stoppingToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Making Windows PE failed"); }
            // Every few minutes too, so a change of address or installer is picked up without a restart.
            try { await _kick.WaitAsync(TimeSpan.FromMinutes(5), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task PrepareAllAsync(CancellationToken ct)
    {
        // One at a time: an ISO upload and the regular check can both ask at once.
        await _busy.WaitAsync(ct).ConfigureAwait(false);
        try { await PrepareAllOnceAsync(ct).ConfigureAwait(false); }
        finally { _busy.Release(); }
    }

    private async Task PrepareAllOnceAsync(CancellationToken ct)
    {
        if (Missing() is not null) return;
        // ISOs added before the server recorded their Windows PE: read it now, once.
        foreach (var old in store.ListSources().Where(s => s.CapturedFrom is null && s.Boot is null && !_unbootable.Contains(s.Id)))
        {
            try
            {
                using var media = new WindowsMedia(files.SourcePath(old.Id));
                if (Endpoints.ImagingEndpoints.ReadBoot(media) is { } found) store.SetSourceBoot(old.Id, found);
                else _unbootable.Add(old.Id);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                _unbootable.Add(old.Id);
                log.LogWarning(ex, "Couldn't read Windows PE from {Source}", old.Name);
            }
        }
        foreach (var source in BootSources())
        {
            if (IsCurrent(source)) continue;
            var stamp = Stamp(source);
            // A failure isn't retried until something changes (another installer, address or ISO).
            if (_status.TryGetValue(source.Id, out var s) && s.State == PeStatus.Failed && s.Message?.EndsWith(Tag(stamp), StringComparison.Ordinal) == true) continue;
            _status[source.Id] = new PeStatus(PeStatus.Preparing, "Making Windows PE (a minute or two)");
            try
            {
                await PrepareAsync(source, stamp, ct).ConfigureAwait(false);
                _status.TryRemove(source.Id, out _);
                store.Audit("server", "imaging.pe_ready", source.Name, "Windows PE for network installs");
                log.LogInformation("Windows PE ready for {Source}", source.Name);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
            {
                _status[source.Id] = new PeStatus(PeStatus.Failed, $"{ex.Message}{Tag(stamp)}");
                log.LogWarning(ex, "Couldn't make Windows PE for {Source}", source.Name);
            }
        }
    }

    private static string Tag(string stamp) => $" [{stamp[..8]}]";

    private bool IsCurrent(WindowsSource source) =>
        File.Exists(BootWimPath(source.Id)) && File.Exists(StampPath(source.Id)) && File.ReadAllText(StampPath(source.Id)).Trim() == Stamp(source);

    private string BootJson() => JsonSerializer.Serialize(new BootConfig(addresses.ForAgents(), certs.Fingerprint), ProtocolJson.Default.BootConfig);

    private string Stamp(WindowsSource source) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Recipe}|{source.Boot!.BootWimSha256}|{source.Boot.BootIndex}|{helper.Current?.Sha256}|{BootJson()}")));

    private async Task PrepareAsync(WindowsSource source, string stamp, CancellationToken ct)
    {
        var dir = Dir(source.Id);
        var work = Path.Combine(dir, "work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        try
        {
            // 1. Windows PE out of the ISO.
            var original = Path.Combine(work, "original.wim");
            using (var media = new WindowsMedia(files.SourcePath(source.Id)))
            await using (var from = media.Open(WindowsMedia.BootWim))
            await using (var to = File.Create(original))
                await from.CopyToAsync(to, ct).ConfigureAwait(false);

            // 2. The DeviceHaven installer and its settings, started instead of Windows Setup.
            var stage = Path.Combine(work, "stage");
            var folder = Path.Combine(stage, "Windows", "System32", "DeviceHaven");
            Directory.CreateDirectory(folder);
            File.Copy(helper.FilePath, Path.Combine(folder, BootHelper.FileName));
            await File.WriteAllTextAsync(Path.Combine(folder, "boot.json"), BootJson(), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stage, "Windows", "System32", "winpeshl.ini"), WinPeShl, ct).ConfigureAwait(false);

            var result = Path.Combine(work, "boot.wim");
            var bootFiles = Path.Combine(work, "bootfiles");
            Directory.CreateDirectory(bootFiles);
            if (MakeForTests is { } make) await make(stage, result, ct).ConfigureAwait(false);
            else if (OperatingSystem.IsWindows()) await PrepareWithDismAsync(original, source.Boot!.BootIndex, stage, result, work, bootFiles, ct).ConfigureAwait(false);
            else await PrepareWithWimlibAsync(original, source.Boot!.BootIndex, stage, result, work, bootFiles, ct).ConfigureAwait(false);
            if (BootFilesForTests is { } copy) copy(bootFiles);
            if (!File.Exists(Path.Combine(bootFiles, "EFI", "bootmgfw.efi")))
                log.LogWarning("Windows PE from {Iso} has no boot manager of its own; network boot uses the ISO's, which may fail with 0xc0000225", source.Name);

            var keep = BootFilesDir(source.Id);
            if (Directory.Exists(keep)) Directory.Delete(keep, recursive: true);
            Directory.Move(bootFiles, keep);
            File.Move(result, BootWimPath(source.Id), overwrite: true);
            await File.WriteAllTextAsync(StampPath(source.Id), stamp, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task PrepareWithWimlibAsync(string original, int index, string stage, string result, string work, string bootFiles, CancellationToken ct)
    {
        await RunAsync("wimlib-imagex", ["export", original, index.ToString(System.Globalization.CultureInfo.InvariantCulture), result, "--boot"], ct).ConfigureAwait(false);
        File.Delete(original);
        // Windows PE's boot manager and fonts, for the network (an older Windows PE may lack the fonts).
        foreach (var folder in new[] { "EFI", "Fonts" })
            await TryRunAsync("wimlib-imagex", ["extract", result, "1", $"/Windows/Boot/{folder}", $"--dest-dir={bootFiles}", "--no-acls", "--nullglob"]).ConfigureAwait(false);
        // Only the one start-up value changes; everything else in the hive stays as Microsoft made it.
        var hives = Path.Combine(work, "hive");
        await RunAsync("wimlib-imagex", ["extract", result, "1", "/Windows/System32/config/SYSTEM", $"--dest-dir={hives}", "--no-acls"], ct).ConfigureAwait(false);
        var hive = Path.Combine(hives, "SYSTEM");
        if (!File.Exists(hive)) throw new InvalidDataException("Windows PE in this ISO has no SYSTEM registry file.");
        var reg = Path.Combine(work, "setup.reg");
        await File.WriteAllTextAsync(reg, $"Windows Registry Editor Version 5.00\n\n[HKEY_LOCAL_MACHINE\\SYSTEM\\Setup]\n\"CmdLine\"=\"{CmdLine.Replace(@"\", @"\\")}\"\n", ct).ConfigureAwait(false);
        await RunAsync("hivexregedit", ["--merge", "--prefix", @"HKEY_LOCAL_MACHINE\SYSTEM", hive, reg], ct).ConfigureAwait(false);
        Directory.CreateDirectory(Path.Combine(stage, "Windows", "System32", "config"));
        File.Copy(hive, Path.Combine(stage, "Windows", "System32", "config", "SYSTEM"));
        await RunAsync("wimlib-imagex", ["update", result, "1", $"--command=add \"{stage}\" /"], ct).ConfigureAwait(false);
    }

    private static async Task PrepareWithDismAsync(string original, int index, string stage, string result, string work, string bootFiles, CancellationToken ct)
    {
        var system32 = Environment.SystemDirectory;
        var dism = Path.Combine(system32, "dism.exe");
        var regExe = Path.Combine(system32, "reg.exe");
        var i = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await RunAsync(dism, ["/English", "/Export-Image", $"/SourceImageFile:{original}", $"/SourceIndex:{i}", $"/DestinationImageFile:{result}", "/Bootable"], ct).ConfigureAwait(false);
        File.Delete(original);
        var mount = Path.Combine(work, "mount");
        Directory.CreateDirectory(mount);
        await RunAsync(dism, ["/English", "/Mount-Image", $"/ImageFile:{result}", "/Index:1", $"/MountDir:{mount}"], ct).ConfigureAwait(false);
        var committed = false;
        try
        {
            // Windows PE's boot manager and fonts, for the network.
            foreach (var folder in new[] { "EFI", "Fonts" })
            {
                var from = Path.Combine(mount, "Windows", "Boot", folder);
                if (!Directory.Exists(from)) continue;
                foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                {
                    var to = Path.Combine(bootFiles, folder, Path.GetRelativePath(from, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(file, to, overwrite: true);
                }
            }
            foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(mount, Path.GetRelativePath(stage, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to, overwrite: true);
            }
            var key = $@"HKLM\DH_PE_{Guid.NewGuid():N}";
            await RunAsync(regExe, ["load", key, Path.Combine(mount, "Windows", "System32", "config", "SYSTEM")], ct).ConfigureAwait(false);
            try { await RunAsync(regExe, ["add", $@"{key}\Setup", "/v", "CmdLine", "/t", "REG_SZ", "/d", CmdLine, "/f"], ct).ConfigureAwait(false); }
            finally
            {
                for (var tries = 0; tries < 10 && (await TryRunAsync(regExe, ["unload", key]).ConfigureAwait(false)) != 0; tries++)
                {
                    GC.Collect();
                    await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
                }
            }
            await RunAsync(dism, ["/English", "/Unmount-Image", $"/MountDir:{mount}", "/Commit"], ct).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed) await TryRunAsync(dism, ["/English", "/Unmount-Image", $"/MountDir:{mount}", "/Discard"]).ConfigureAwait(false);
        }
    }

    private static async Task RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var (code, output) = await StartAsync(file, args, ct).ConfigureAwait(false);
        if (code != 0)
        {
            var tail = string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
            throw new InvalidOperationException($"{Path.GetFileName(file)} {args.FirstOrDefault()} failed ({code}): {tail}");
        }
    }

    private static async Task<int> TryRunAsync(string file, IReadOnlyList<string> args)
    {
        try { return (await StartAsync(file, args, CancellationToken.None).ConfigureAwait(false)).Code; }
        catch (System.ComponentModel.Win32Exception) { return -1; }
    }

    private static async Task<(int Code, string Output)> StartAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {file}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
    }

    private static string? Which(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d, tool)).FirstOrDefault(File.Exists);
}
