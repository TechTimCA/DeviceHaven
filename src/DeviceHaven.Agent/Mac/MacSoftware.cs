using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// Apps on a Mac: finds newer versions, installs and removes. What's newest comes from Homebrew's public list
/// (<see cref="MacApps"/>), the app itself from its own maker. Nothing is installed unless its checksum matches (when
/// the list has one), Apple has checked it (notarized) and, for an update, the same maker signed it as the copy that's there.
///
/// macOS stops programs from changing other makers' apps, even as root. Apple's own installer may, so an app from a
/// disk image or a zip is put in a package first and installed with that.
/// </summary>
public sealed partial class MacSoftware(string dataDirectory, ILogger log)
{
    private const string Applications = "/Applications";
    private const long MaxDownload = 20L << 30;
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(6);
    private static readonly SemaphoreSlim One = new(1, 1);   // Apple's installer takes one job at a time
    private string IndexPath => Path.Combine(dataDirectory, "mac-apps.json");
    private string NotesPath => Path.Combine(dataDirectory, "mac-apps-notes.json");

    /// <summary>An app in the Applications folder.</summary>
    public sealed record Installed(string Path, string? Version, string? Build, string? BundleId)
    {
        public bool FromAppStore => File.Exists(System.IO.Path.Combine(Path, "Contents/_MASReceipt/receipt"));
    }

    // ---------- What's there and what's newer ----------

    public async Task<List<AppUpdate>> ListUpdatesAsync(CancellationToken ct)
    {
        var notes = ReadNotes();
        return (await FindAsync(ct).ConfigureAwait(false))
            .Where(f => MacApps.IsNewer(f.App.Version, f.Have.Version, f.Have.Build) && notes.GetValueOrDefault("done:" + f.App.Token) != Mark(f.App, f.Have))
            .Select(f => new AppUpdate(f.App.Id, f.App.Name, f.Have.Version ?? "", f.App.Version.Split(',')[0], "homebrew"))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The apps in the Applications folder that the list knows. App Store apps are the App Store's to update.</summary>
    private async Task<List<(MacApp App, Installed Have)>> FindAsync(CancellationToken ct)
    {
        var byName = (await LoadAsync(ct).ConfigureAwait(false)).ToLookup(a => a.Detect, StringComparer.OrdinalIgnoreCase);
        HashSet<string>? receipts = null;
        bool HasReceipt(MacApp app) => app.Remove is { Receipts.Count: > 0 } r && r.Receipts.Any((receipts ??= Receipts()).Contains);
        var found = new List<(MacApp, Installed)>();
        foreach (var path in Directory.EnumerateDirectories(Applications, "*.app"))
        {
            var same = byName[Path.GetFileNameWithoutExtension(path)].ToList();
            if (same.Count == 0 || Read(path) is not { FromAppStore: false } have) continue;
            if (MacApps.Match(same, have.BundleId, HasReceipt) is { } app) found.Add((app, have));
        }
        return found;
    }

    /// <summary>Remembers that the listed version turned out to be what the Mac has, however its maker writes it.</summary>
    private static string Mark(MacApp app, Installed have) => $"{app.Version}|{have.Version}|{have.Build}";

    private static HashSet<string> Receipts() =>
        LinuxFacts.Run("/usr/sbin/pkgutil", ["--pkgs"], 20_000).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    private static Installed? Read(string app)
    {
        var plist = Path.Combine(app, "Contents/Info.plist");
        if (!File.Exists(plist)) return null;
        var facts = ParsePlist(LinuxFacts.Run("/usr/bin/plutil", ["-convert", "xml1", "-o", "-", plist], 10_000).Output);
        return new Installed(app, facts.GetValueOrDefault("CFBundleShortVersionString") ?? facts.GetValueOrDefault("CFBundleVersion"), facts.GetValueOrDefault("CFBundleVersion"), facts.GetValueOrDefault("CFBundleIdentifier"));
    }

    /// <summary>The texts at the top of a property list.</summary>
    public static Dictionary<string, string> ParsePlist(string xml)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null });
            var dict = XDocument.Load(reader).Root?.Element("dict");
            foreach (var key in dict?.Elements("key") ?? [])
                if (key.ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "string" } value) map[key.Value] = value.Value.Trim();
        }
        catch (System.Xml.XmlException) { }
        return map;
    }

    /// <summary>Which of these apps somebody has open. With <paramref name="close"/> they're closed, and only the ones that wouldn't close come back.</summary>
    public List<string> FindOpen(IReadOnlyList<AppUpdate> apps, bool close)
    {
        var known = ReadIndex()?.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase) ?? [];
        var open = new List<string>();
        foreach (var update in apps)
        {
            if (!known.TryGetValue(update.Id, out var app)) continue;
            var path = $"{Applications}/{app.Detect}.app";
            if (Running(path).Count == 0) continue;
            if (!close || !Close(path)) open.Add(update.Id);
        }
        return open;
    }

    private static List<int> Running(string app) => RunningFrom(LinuxFacts.Run("/bin/ps", ["-axo", "pid=,comm="], 10_000).Output, app);

    /// <summary>The app's own program in the list of processes. Its helpers in the background don't make it open.</summary>
    public static List<int> RunningFrom(string ps, string app)
    {
        var list = new List<int>();
        foreach (var line in ps.Split('\n'))
        {
            var text = line.Trim();
            var space = text.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && text[(space + 1)..].TrimStart().StartsWith(app + "/Contents/MacOS/", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(text[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) list.Add(pid);
        }
        return list;
    }

    /// <summary>Asks it to stop the way macOS does when shutting down, and makes it after 20 seconds.</summary>
    private static bool Close(string app)
    {
        foreach (var signal in new[] { "-TERM", "-KILL" })
        {
            var running = Running(app);
            if (running.Count == 0) return true;
            LinuxFacts.Run("/bin/kill", [signal, .. running.Select(p => p.ToString(CultureInfo.InvariantCulture))], 10_000);
            for (var i = 0; i < (signal == "-TERM" ? 40 : 10); i++)
            {
                Thread.Sleep(500);
                if (Running(app).Count == 0) return true;
            }
        }
        return false;
    }

    // ---------- Installing ----------

    public async Task<ItemResult> InstallAsync(string id, bool update, CancellationToken ct)
    {
        if (!MacApps.IsId(id)) return new ItemResult(id, false, "This app is for Windows.");
        await One.WaitAsync(ct).ConfigureAwait(false);
        var folder = Path.Combine(dataDirectory, "apps", Guid.NewGuid().ToString("N"));
        var mounted = new List<string>();
        try
        {
            if ((await LoadAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Token == MacApps.TokenOf(id)) is not { } app)
                return new ItemResult(id, false, "The app isn't in Homebrew's list any more, or not for this version of macOS.");
            var target = $"{Applications}/{app.Detect}.app";
            var have = Directory.Exists(target) ? Read(target) : null;
            if (have is not null && !update)
            {
                if (have.FromAppStore) return new ItemResult(id, true, $"Already on this Mac, from the App Store ({have.Version})");
                if (!MacApps.IsNewer(app.Version, have.Version, have.Build)) return new ItemResult(id, true, $"Already on this Mac ({have.Version})");
            }
            log.LogInformation("Installing {App} {Version}", app.Name, app.Version);
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var file = Path.Combine(folder, "download");
            await DownloadAsync(app, file, ct).ConfigureAwait(false);
            var team = have is null ? null : TeamOf(have.Path);
            var message = app.Pkg is null ? InstallApps(app, have, team, file, folder, mounted) : InstallPackage(app, team, file, folder, mounted);
            if (Read(target) is { } now) Remember(app, now);
            if (app.IntelOnly && !Directory.Exists("/Library/Apple/usr/share/rosetta")) message += ". It's made for Intel Macs: macOS offers to install Rosetta the first time it opens";
            return new ItemResult(id, true, message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or CryptographicException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning(ex, "Couldn't install {App}", id);
            return new ItemResult(id, false, ex is HttpRequestException or TaskCanceledException ? $"The download didn't work: {ex.Message}" : ex.Message);
        }
        finally
        {
            foreach (var m in Enumerable.Reverse(mounted)) LinuxFacts.Run("/usr/bin/hdiutil", ["detach", m, "-force"], 60_000);
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LinuxFacts.Run("/bin/rm", ["-rf", folder], 60_000); }
            One.Release();
        }
    }

    private string InstallApps(MacApp app, Installed? have, string? team, string file, string folder, List<string> mounted)
    {
        var from = Open(app, file, folder, mounted);
        var root = Path.Combine(folder, "root");
        Directory.CreateDirectory(root);
        foreach (var bundle in app.Apps)
        {
            var staged = Path.Combine(root, bundle.Name);
            Must("/usr/bin/ditto", [FindIn(from, bundle.Source), staged], "copy the app out of its download", 900_000);
            CheckApp(staged, app, team);
        }
        var fresh = Read(Path.Combine(root, app.Apps[0].Name)) ?? throw new InvalidOperationException("The download has no working app in it.");
        if (have is not null && (fresh.Version, fresh.Build) == (have.Version, have.Build) || have?.Version is { } old && fresh.Version is { } offered && VersionOrder.Instance.Compare(MacApps.Bare(offered), MacApps.Bare(old)) < 0)
        {
            Remember(app, have);
            return $"It already has the newest version ({have.Version})";
        }

        // The app keeps its owner, so one that updates itself still can. A new one belongs to the Mac's administrators.
        var owner = have is null ? "root:admin" : LinuxFacts.Run("/usr/bin/stat", ["-f", "%u:%g", have.Path], 10_000).Output.Trim();
        Must("/usr/sbin/chown", ["-R", OwnerPattern().IsMatch(owner) ? owner : "root:admin", root], "prepare the app", 120_000);
        if (have is null) Must("/bin/chmod", ["-R", "g+w", root], "prepare the app", 120_000);
        // Some downloads unpack so only their owner can read them, and here that's root: everyone has to be able to open the app.
        Must("/bin/chmod", ["-R", "u+rwX,go+rX", root], "prepare the app", 120_000);
        Must("/usr/sbin/chown", ["root:admin", root], "prepare the app", 10_000);   // stands for the Applications folder itself
        Must("/bin/chmod", ["775", root], "prepare the app", 10_000);

        var parts = Path.Combine(folder, "parts.plist");
        Must("/usr/bin/pkgbuild", ["--analyze", "--root", root, parts], "prepare the app", 300_000);
        // Always into the Applications folder, over what's there: not wherever macOS last saw a copy, and not only "if newer".
        File.WriteAllText(parts, Settings().Replace(File.ReadAllText(parts), "$1<false/>"));
        var package = Path.Combine(folder, "app.pkg");
        Must("/usr/bin/pkgbuild", ["--root", root, "--component-plist", parts, "--ownership", "preserve", "--identifier", ReceiptOf(app),
            "--version", PackageVersion().Replace(fresh.Version ?? "1", "") is { Length: > 0 } v ? v : "1", "--install-location", Applications, package], "prepare the app", 1_800_000);
        var target = $"{Applications}/{app.Detect}.app";
        RunInstaller(package, null);
        if (!Verifies(target))
        {
            // Files of the old version were left between the new ones: start clean.
            log.LogWarning("{App} doesn't check out after installing over the old copy; replacing it", app.Name);
            Delete(target, folder);
            RunInstaller(package, null);
            if (!Verifies(target)) throw new InvalidOperationException("The app is damaged after installing it. Try again, or install it at the Mac.");
        }
        return have is null ? $"Installed ({fresh.Version})" : $"Updated from {have.Version} to {fresh.Version}";
    }

    private string InstallPackage(MacApp app, string? team, string file, string folder, List<string> mounted)
    {
        var package = Kind(file) == "pkg" ? file : FindIn(Open(app, file, folder, mounted), app.Pkg!);
        if (package == file) { package = Path.Combine(folder, "installer.pkg"); File.Move(file, package); }
        var (code, output, _) = LinuxFacts.Run("/usr/sbin/pkgutil", ["--check-signature", package], 300_000);
        var signer = PackageSigner().Match(output);
        if (code != 0 || !signer.Success || !output.Contains("Notarization: trusted", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Its installer isn't signed by its maker and checked by Apple (notarized), so it wasn't installed.");
        SameMaker(app, team, signer.Groups[2].Value, signer.Groups[1].Value);
        string? choices = null;
        if (app.Choices is { Count: > 0 })
        {
            choices = Path.Combine(folder, "choices.plist");
            File.WriteAllText(choices, ChoicesPlist(app.Choices));
        }
        RunInstaller(package, choices);
        return Read($"{Applications}/{app.Detect}.app")?.Version is { } version ? $"Installed ({version})" : "Installed";
    }

    public static string ChoicesPlist(IEnumerable<MacPkgChoice> choices) => new XDocument(
        new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null!),
        new XElement("plist", new XAttribute("version", "1.0"), new XElement("array", choices.Select(c => new XElement("dict",
            new XElement("key", "choiceIdentifier"), new XElement("string", c.Id), new XElement("key", "choiceAttribute"), new XElement("string", c.Attribute),
            new XElement("key", "attributeSetting"), new XElement("integer", c.Setting)))))).ToString();

    private static void RunInstaller(string package, string? choices)
    {
        var (code, output, error) = LinuxFacts.Run("/usr/sbin/installer", ["-pkg", package, "-target", "/", .. choices is null ? Array.Empty<string>() : ["-applyChoiceChangesXML", choices]], 3_600_000);
        if (code != 0) throw new InvalidOperationException($"macOS couldn't install it: {Last(error, output)}");
    }

    /// <summary>Links may only point inside the app. Leftover Finder information is let through, as macOS does: Chrome and Zoom come with it.</summary>
    private const string Strict = "--strict=symlinks";

    /// <summary>Signed, unchanged since, and checked by Apple. This doesn't depend on whether Gatekeeper is switched on.</summary>
    private static void CheckApp(string path, MacApp app, string? team)
    {
        var (code, _, error) = LinuxFacts.Run("/usr/bin/codesign", ["--verify", Strict, "--check-notarization", "-R=notarized", path], 600_000);
        if (code != 0) throw new InvalidOperationException($"{app.Name} isn't signed by its maker and checked by Apple (notarized), so it wasn't installed. ({Last(error, "").Replace(path, app.Name, StringComparison.Ordinal)})");
        var maker = TeamOf(path) ?? throw new InvalidOperationException($"{app.Name} doesn't say who made it, so it wasn't installed.");
        SameMaker(app, team, maker, null);
    }

    private static void SameMaker(MacApp app, string? before, string now, string? name)
    {
        if (before is not null && before != now)
            throw new InvalidOperationException($"The copy on this Mac was signed by another maker ({before}) than the new one ({name ?? now}). If that's right, remove {app.Name} first, then install it again.");
    }

    private static bool Verifies(string path) => Directory.Exists(path) && LinuxFacts.Run("/usr/bin/codesign", ["--verify", Strict, path], 600_000).Code == 0;

    /// <summary>Apple's ten-character id of the maker who signed it, or null.</summary>
    private static string? TeamOf(string path) =>
        TeamLine().Match(LinuxFacts.Run("/usr/bin/codesign", ["-dv", "--verbose=2", path], 60_000).Error) is { Success: true } m ? m.Groups[1].Value : null;

    // ---------- The download ----------

    private static HttpClient Client() => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli, ConnectTimeout = TimeSpan.FromSeconds(60),
        MaxAutomaticRedirections = 10,   // never from https to http
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task DownloadAsync(MacApp app, string file, CancellationToken stop)
    {
        using var http = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, app.Url);
        // SourceForge, VideoLAN and others answer a browser with a web page, and a download tool with the file.
        request.Headers.TryAddWithoutValidation("User-Agent", app.UserAgent ?? "curl/8.7.1");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (app.Referer is not null) request.Headers.TryAddWithoutValidation("Referer", app.Referer);
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(stop);
        stalled.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stalled.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var size = response.Content.Headers.ContentLength ?? 0;
        // The download, the app out of it, the package made from it, and the installed copy.
        if (size > 0 && new DriveInfo("/").AvailableFreeSpace < size * 5 + (1L << 30)) throw new InvalidOperationException("There isn't enough free space on this Mac to install it.");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var body = await response.Content.ReadAsStreamAsync(stalled.Token).ConfigureAwait(false))
        await using (var to = File.Create(file))
        {
            var buffer = new byte[256 * 1024];
            long total = 0;
            int n;
            while ((n = await body.ReadAsync(buffer, stalled.Token).ConfigureAwait(false)) > 0)
            {
                stalled.CancelAfter(TimeSpan.FromMinutes(2));   // slow is fine, stopped isn't
                if ((total += n) > MaxDownload) throw new InvalidOperationException("The download is far bigger than any app should be.");
                sha.AppendData(buffer, 0, n);
                await to.WriteAsync(buffer.AsMemory(0, n), stalled.Token).ConfigureAwait(false);
            }
        }
        if (app.Sha256 is { } wanted && !Convert.ToHexStringLower(sha.GetHashAndReset()).Equals(wanted, StringComparison.Ordinal))
            throw new InvalidOperationException("The download isn't the file Homebrew's list describes (its checksum differs), so it wasn't installed. A brand-new version can be a few hours ahead of the list: it's tried again later.");
    }

    /// <summary>What a file is by its contents: addresses often don't end in a name that says so.</summary>
    public static string Kind(string file)
    {
        using var s = File.OpenRead(file);
        Span<byte> start = stackalloc byte[6];
        var n = s.ReadAtLeast(start, 6, throwOnEndOfStream: false);
        if (n >= 4 && start[..4].SequenceEqual("xar!"u8)) return "pkg";
        if (n >= 2 && start[..2].SequenceEqual("PK"u8)) return "zip";
        if (s.Length >= 512)
        {
            Span<byte> end = stackalloc byte[4];
            s.Seek(-512, SeekOrigin.End);
            s.ReadExactly(end);
            if (end.SequenceEqual("koly"u8)) return "dmg";
        }
        return n >= 3 && ((start[0] == 0x1f && start[1] == 0x8b) || start[..3].SequenceEqual("BZh"u8) || (start[0] == 0xfd && start[1] == '7' && start[2] == 'z')) ? "tar" : "other";
    }

    /// <summary>Opens a disk image or archive (and the one inside it, for the few that have one) and says where its files are.</summary>
    private string Open(MacApp app, string file, string folder, List<string> mounted)
    {
        var at = OpenOne(file, Path.Combine(folder, "open"), mounted);
        return app.Nested is { } nested ? OpenOne(FindIn(at, nested), Path.Combine(folder, "nested"), mounted) : at;
    }

    private static string OpenOne(string file, string to, List<string> mounted)
    {
        Directory.CreateDirectory(to);
        switch (Kind(file))
        {
            case "zip": Must("/usr/bin/ditto", ["-x", "-k", file, to], "open the download", 900_000); return to;
            case "tar": Must("/usr/bin/tar", ["-xf", file, "-C", to], "open the download", 900_000); return to;
            case "dmg":
                // A few images show a licence first and wait for "Y".
                var (code, output, error) = LinuxFacts.Run("/bin/sh", ["-c", "yes 2>/dev/null | PAGER=cat /usr/bin/hdiutil attach -nobrowse -readonly -noautoopen -mountpoint \"$1\" \"$2\"", "sh", to, file], 900_000);
                if (code != 0) throw new InvalidOperationException($"The download couldn't be opened: {Last(error, output)}");
                mounted.Add(to);
                return to;
            default: throw new InvalidOperationException("The download isn't a disk image, an archive or an installer. Its maker may have moved it.");
        }
    }

    /// <summary>A file in the opened download: where the list says, or by its name up to three folders deep. Never outside it.</summary>
    public static string FindIn(string root, string relative)
    {
        if (!MacApps.IsInside(relative)) throw new InvalidOperationException("The list points outside the download.");
        var path = Path.Combine(root, relative);
        var found = Path.Exists(path) ? path : Directory.EnumerateFileSystemEntries(root, Path.GetFileName(relative), new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint })
            .FirstOrDefault() ?? throw new InvalidOperationException($"{Path.GetFileName(relative)} isn't in the download. Its maker may have changed it.");
        for (var at = found; at.Length > root.Length; at = Path.GetDirectoryName(at)!)
            if (new FileInfo(at).LinkTarget is not null) throw new InvalidOperationException("The download points to somewhere else on the Mac, so it wasn't installed.");
        return found;
    }

    // ---------- Removing ----------

    public async Task<ItemResult> UninstallAsync(string id, CancellationToken ct)
    {
        if (!MacApps.IsId(id)) return new ItemResult(id, false, "This app is for Windows.");
        await One.WaitAsync(ct).ConfigureAwait(false);
        var folder = Path.Combine(dataDirectory, "apps", Guid.NewGuid().ToString("N"));
        try
        {
            if ((await LoadAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Token == MacApps.TokenOf(id)) is not { } app)
                return new ItemResult(id, false, "The app isn't in Homebrew's list any more, so DeviceHaven doesn't know what to remove.");
            var receipts = Receipts();
            var target = $"{Applications}/{app.Detect}.app";
            var have = Directory.Exists(target) ? Read(target) : null;
            if (have is not null && MacApps.Match([app], have.BundleId, a => a.Remove?.Receipts.Any(receipts.Contains) == true) is null)
                return new ItemResult(id, false, $"{target} is another app with the same name, so it was left alone.");
            Directory.CreateDirectory(folder);
            foreach (var path in app.Apps.Select(a => $"{Applications}/{a.Name}").Append(target).Distinct().Where(Directory.Exists))
            {
                if (!Close(path)) throw new InvalidOperationException($"{app.Name} wouldn't close, so it wasn't removed.");
                Delete(path, folder);
            }
            foreach (var service in app.Remove?.Services ?? [])
            {
                LinuxFacts.Run("/bin/launchctl", ["bootout", $"system/{service}"], 30_000);
                if (MacFacts.ConsoleUser() is { } user) LinuxFacts.Run("/bin/launchctl", ["bootout", $"gui/{user.Uid}/{service}"], 30_000);
                foreach (var file in new[] { $"/Library/LaunchDaemons/{service}.plist", $"/Library/LaunchAgents/{service}.plist", $"/Library/PrivilegedHelperTools/{service}" })
                    if (File.Exists(file)) File.Delete(file);
            }
            foreach (var file in app.Remove?.Files ?? [])
                if (MacApps.IsRemovable(file) && Path.Exists(file)) Delete(file, folder);
            foreach (var receipt in (app.Remove?.Receipts ?? []).Append(ReceiptOf(app)).Where(receipts.Contains)) LinuxFacts.Run("/usr/sbin/pkgutil", ["--forget", receipt], 20_000);
            UpdateNotes(n => n.Remove("done:" + app.Token));
            return new ItemResult(id, true, have is null ? "It wasn't on this Mac" : "Removed. People's own settings and files for it are still there");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Couldn't remove {App}", id);
            return new ItemResult(id, false, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (IOException) { }
            One.Release();
        }
    }

    /// <summary>Deletes an app. Where macOS stops the agent from doing it, Apple's installer runs the same one line.</summary>
    private void Delete(string path, string folder)
    {
        var (_, _, error) = LinuxFacts.Run("/bin/rm", ["-rf", path], 300_000);
        if (!Path.Exists(path)) return;
        log.LogInformation("macOS didn't let the agent delete {Path} ({Error}); using the installer", path, error.Trim());
        var scripts = Path.Combine(folder, "scripts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scripts);
        var script = Path.Combine(scripts, "preinstall");
        File.WriteAllText(script, $"#!/bin/sh\n/bin/rm -rf '{path.Replace("'", "'\\''", StringComparison.Ordinal)}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var package = scripts + ".pkg";
        Must("/usr/bin/pkgbuild", ["--nopayload", "--scripts", scripts, "--identifier", "com.devicehaven.remove", "--version", "1", package], "remove it", 60_000);
        RunInstaller(package, null);
        LinuxFacts.Run("/usr/sbin/pkgutil", ["--forget", "com.devicehaven.remove"], 20_000);
        if (Path.Exists(path)) throw new InvalidOperationException($"macOS didn't let DeviceHaven delete {path}. Delete it at the Mac.");
    }

    // ---------- The list ----------

    private async Task<List<MacApp>> LoadAsync(CancellationToken ct)
    {
        var kept = ReadIndex();
        var macOS = int.TryParse(MacFacts.SystemVersion.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : 0;
        var notes = ReadNotes();
        var current = kept is not null && notes.GetValueOrDefault("list:macos") == macOS.ToString(CultureInfo.InvariantCulture) && notes.GetValueOrDefault("list:agent") == AgentInfo.Version;
        if (current && DateTime.UtcNow - File.GetLastWriteTimeUtc(IndexPath) < RefreshAfter) return kept!;
        for (var tried = 1; ; tried++) try
        {
            using var http = Client();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, MacApps.Source);
            request.Headers.TryAddWithoutValidation("User-Agent", "DeviceHaven");
            if (current && notes.GetValueOrDefault("list:etag") is { } etag) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && current)
            {
                File.SetLastWriteTimeUtc(IndexPath, DateTime.UtcNow);
                return kept!;
            }
            response.EnsureSuccessStatusCode();
            List<MacApp> apps;
            await using (var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false))
                apps = await MacApps.ReadAsync(body, macOS, limit.Token).ConfigureAwait(false);
            if (apps.Count < 500) throw new InvalidOperationException($"Homebrew's list of apps looks incomplete ({apps.Count} apps).");
            Write(IndexPath, JsonSerializer.SerializeToUtf8Bytes(apps, MacAppsJson.Default.ListMacApp));
            UpdateNotes(n =>
            {
                n["list:macos"] = macOS.ToString(CultureInfo.InvariantCulture);
                n["list:agent"] = AgentInfo.Version;
                if (response.Headers.ETag is { } tag) n["list:etag"] = tag.ToString(); else n.Remove("list:etag");
            });
            return apps;
        }
        catch (HttpRequestException ex) when (tried < 3 && ex.StatusCode is null)
        {
            await Task.Delay(TimeSpan.FromSeconds(10 * tried), ct).ConfigureAwait(false);   // just woken up, or changing networks
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidOperationException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            if (kept is not null) { log.LogWarning(ex, "Couldn't refresh the list of Mac apps; using the last one"); return kept; }
            throw new InvalidOperationException($"Couldn't get the list of apps from {new Uri(MacApps.Source).Host}: {ex.Message}");
        }
    }

    private List<MacApp>? ReadIndex()
    {
        try { return File.Exists(IndexPath) ? JsonSerializer.Deserialize(File.ReadAllBytes(IndexPath), MacAppsJson.Default.ListMacApp) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    private void Remember(MacApp app, Installed have) => UpdateNotes(n => n["done:" + app.Token] = Mark(app, have));

    private static readonly Lock NotesLock = new();

    private Dictionary<string, string> ReadNotes()
    {
        try { return File.Exists(NotesPath) ? JsonSerializer.Deserialize(File.ReadAllBytes(NotesPath), MacAppsJson.Default.DictionaryStringString) ?? [] : []; }
        catch (Exception ex) when (ex is JsonException or IOException) { return []; }
    }

    private void UpdateNotes(Action<Dictionary<string, string>> change)
    {
        lock (NotesLock)
        {
            var notes = ReadNotes();
            change(notes);
            Write(NotesPath, JsonSerializer.SerializeToUtf8Bytes(notes, MacAppsJson.Default.DictionaryStringString));
        }
    }

    private static void Write(string path, byte[] content)
    {
        File.WriteAllBytes(path + ".part", content);
        File.Move(path + ".part", path, overwrite: true);
    }

    private static string ReceiptOf(MacApp app) => "com.devicehaven.app." + app.Token;

    private static void Must(string file, IEnumerable<string> args, string toDo, int timeoutMs)
    {
        var (code, output, error) = LinuxFacts.Run(file, args, timeoutMs);
        if (code != 0) throw new InvalidOperationException($"Couldn't {toDo}: {Last(error, output)}");
    }

    private static string Last(string error, string output)
    {
        var text = string.Join(" ", (output + "\n" + error).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3)).Replace("installer: ", "", StringComparison.Ordinal);
        return text.Length == 0 ? "no reason given" : text.Length > 300 ? text[..300] + "…" : text;
    }

    [GeneratedRegex(@"^TeamIdentifier=([A-Z0-9]{10})\s*$", RegexOptions.Multiline)] private static partial Regex TeamLine();
    [GeneratedRegex(@"Developer ID Installer: (.+?) \(([A-Z0-9]{10})\)")] private static partial Regex PackageSigner();
    [GeneratedRegex(@"(<key>(?:BundleIsRelocatable|BundleIsVersionChecked|BundleHasStrictIdentifier)</key>\s*)<true/>")] private static partial Regex Settings();
    [GeneratedRegex(@"^\d+:\d+$")] private static partial Regex OwnerPattern();
    [GeneratedRegex(@"[^0-9A-Za-z.]")] private static partial Regex PackageVersion();
}
