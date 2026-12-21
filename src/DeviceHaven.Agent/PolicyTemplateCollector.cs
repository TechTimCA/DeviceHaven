using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Gathers policy templates for the server's policy catalog: Windows' own from C:\Windows\PolicyDefinitions, and
/// the ones Microsoft, Google and Mozilla publish, downloaded straight from them. Each source's .admx files and
/// their .adml (in the language asked for, else en-US) go into one zip with a manifest, which is uploaded.
/// Nothing found here is run, except Office's template package: Microsoft ships it as a self-extracting program,
/// which is only started after Windows confirms Microsoft signed it.
/// </summary>
public sealed partial class PolicyTemplateCollector(ILogger log, Func<HttpClient>? http = null)
{
    public const long MaxDownloadBytes = 400L << 20;
    private const string Agent = "DeviceHaven-Agent";

    private HttpClient Http()
    {
        var client = http?.Invoke() ?? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        if (client.DefaultRequestHeaders.UserAgent.Count == 0) client.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        return client;
    }

    /// <summary>Collects the sources into <paramref name="zipPath"/>. Returns what was found for each.</summary>
    public async Task<PolicyTemplateManifest> CollectAsync(PolicyTemplatesPayload payload, string zipPath, CancellationToken ct)
    {
        var language = PolicyTemplateSources.IsLanguage(payload.Language) ? payload.Language : "en-US";
        var work = Path.Combine(Path.GetTempPath(), "DeviceHaven-templates-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var results = new List<PolicyTemplateSourceResult>();
        try
        {
            await using (var zipFile = File.Create(zipPath))
            using (var zip = new ZipArchive(zipFile, ZipArchiveMode.Create))
            {
                foreach (var id in payload.Sources.Distinct().Where(PolicyTemplateSources.IsKnown))
                {
                    var dir = Path.Combine(work, id);
                    Directory.CreateDirectory(dir);
                    PolicyTemplateSourceResult result;
                    try
                    {
                        string? version;
                        string root;
                        if (id == PolicyTemplateSources.Windows)
                        {
                            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "PolicyDefinitions");
                            version = WindowsVersion();
                        }
                        else
                        {
                            (root, version) = await FetchAsync(id, dir, ct).ConfigureAwait(false);
                        }
                        var files = FindTemplates(root, language);
                        foreach (var (admx, adml) in files)
                        {
                            var name = Path.GetFileName(admx);
                            zip.CreateEntryFromFile(admx, $"{id}/{name}", CompressionLevel.Optimal);
                            zip.CreateEntryFromFile(adml, $"{id}/{language}/{Path.GetFileName(adml)}", CompressionLevel.Optimal);
                        }
                        result = files.Count > 0
                            ? new PolicyTemplateSourceResult(id, true, version, files.Count, null)
                            : new PolicyTemplateSourceResult(id, false, version, 0, "The package had no templates with wording in this language or English.");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        log.LogWarning(ex, "Couldn't get the {Source} policy templates", id);
                        result = new PolicyTemplateSourceResult(id, false, null, 0, Clip(ex is HttpRequestException h
                            ? $"Couldn't download them: {h.Message}" : ex.Message, 400));
                    }
                    results.Add(result);
                    TryDelete(dir);
                }
                var manifest = new PolicyTemplateManifest(language, results);
                var entry = zip.CreateEntry("manifest.json");
                await using var s = entry.Open();
                await JsonSerializer.SerializeAsync(s, manifest, ProtocolJson.Default.PolicyTemplateManifest, ct).ConfigureAwait(false);
            }
            return new PolicyTemplateManifest(language, results);
        }
        finally
        {
            TryDelete(work);
        }
    }

    /// <summary>
    /// Every .admx under <paramref name="root"/> with its .adml: the same name in a folder called
    /// <paramref name="language"/> beside it (or below), else en-US.
    /// </summary>
    public static IReadOnlyList<(string Admx, string Adml)> FindTemplates(string root, string language)
    {
        if (!Directory.Exists(root)) return [];
        var found = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var admx in Directory.EnumerateFiles(root, "*.admx", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(admx);
            if (!seen.Add(name)) continue;
            var adml = FindAdml(Path.GetDirectoryName(admx)!, name, language) ?? FindAdml(Path.GetDirectoryName(admx)!, name, "en-US");
            if (adml is not null) found.Add((admx, adml));
        }
        return found;
    }

    private static string? FindAdml(string dir, string name, string language)
    {
        foreach (var sub in Directory.EnumerateDirectories(dir))
            if (string.Equals(Path.GetFileName(sub), language, StringComparison.OrdinalIgnoreCase)
                && Directory.EnumerateFiles(sub, "*.adml").FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase)) is { } f)
                return f;
        return null;
    }

    // ---------- Downloads ----------

    private async Task<(string Root, string? Version)> FetchAsync(string id, string dir, CancellationToken ct)
    {
        using var client = Http();
        switch (id)
        {
            case PolicyTemplateSources.Chrome:
            {
                var file = await DownloadAsync(client, "https://dl.google.com/dl/edgedl/chrome/policy/policy_templates.zip", dir, "chrome.zip", null, ct).ConfigureAwait(false);
                var root = Path.Combine(dir, "x");
                ExtractZip(file, root);
                return (root, VersionFile(root));
            }
            case PolicyTemplateSources.Firefox:
            {
                using var release = JsonDocument.Parse(await client.GetStringAsync("https://api.github.com/repos/mozilla/policy-templates/releases/latest", ct).ConfigureAwait(false));
                var asset = release.RootElement.GetProperty("assets").EnumerateArray()
                    .Select(a => a.GetProperty("browser_download_url").GetString())
                    .FirstOrDefault(u => u is not null && u.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && u.Contains("policy_templates", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("Mozilla's latest release has no template package.");
                var file = await DownloadAsync(client, asset, dir, "firefox.zip", null, ct).ConfigureAwait(false);
                var root = Path.Combine(dir, "x");
                ExtractZip(file, root);
                return (root, release.RootElement.TryGetProperty("tag_name", out var tag) ? tag.GetString() : null);
            }
            case PolicyTemplateSources.Edge:
            {
                using var products = JsonDocument.Parse(await client.GetStringAsync("https://edgeupdates.microsoft.com/api/products?view=enterprise", ct).ConfigureAwait(false));
                var policy = products.RootElement.EnumerateArray().FirstOrDefault(p => p.GetProperty("Product").GetString() == "Policy");
                if (policy.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Microsoft's Edge download list has no policy templates.");
                var release = policy.GetProperty("Releases").EnumerateArray()
                    .Where(r => r.GetProperty("Artifacts").GetArrayLength() > 0)
                    .MaxBy(r => System.Version.TryParse(r.GetProperty("ProductVersion").GetString(), out var v) ? v : new System.Version());
                if (release.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Microsoft's Edge download list has no policy templates.");
                var artifacts = release.GetProperty("Artifacts").EnumerateArray().ToList();
                var pick = artifacts.FirstOrDefault(a => string.Equals(a.GetProperty("ArtifactName").GetString(), "zip", StringComparison.OrdinalIgnoreCase));
                if (pick.ValueKind != JsonValueKind.Object) pick = artifacts.First();
                var url = pick.GetProperty("Location").GetString()!;
                var hash = pick.TryGetProperty("Hash", out var h) && pick.TryGetProperty("HashAlgorithm", out var alg) && alg.GetString() == "SHA256" ? h.GetString() : null;
                var cab = url.EndsWith(".cab", StringComparison.OrdinalIgnoreCase);
                var file = await DownloadAsync(client, url, dir, cab ? "edge.cab" : "edge.zip", hash, ct).ConfigureAwait(false);
                var root = Path.Combine(dir, "x");
                if (cab) await ExpandCabAsync(file, root, ct).ConfigureAwait(false);
                else ExtractZip(file, root);
                // The cab holds a zip.
                foreach (var inner in Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories))
                    ExtractZip(inner, Path.Combine(root, Path.GetFileNameWithoutExtension(inner)));
                return (root, release.GetProperty("ProductVersion").GetString());
            }
            case PolicyTemplateSources.Office:
            {
                var page = await client.GetStringAsync("https://www.microsoft.com/en-us/download/details.aspx?id=49030", ct).ConfigureAwait(false);
                var url = OfficeLink().Match(page) is { Success: true } m ? m.Value
                    : throw new InvalidDataException("Couldn't find the Office templates on Microsoft's download page.");
                var file = await DownloadAsync(client, url, dir, "admintemplates.exe", null, ct).ConfigureAwait(false);
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Office's templates can only be unpacked on Windows.");
                await RequireMicrosoftSignatureAsync(file, ct).ConfigureAwait(false);
                var root = Path.Combine(dir, "x");
                Directory.CreateDirectory(root);
                var (exit, _) = await RunAsync(file, $"/extract:\"{root}\" /quiet", TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                if (exit != 0) throw new InvalidDataException($"Office's template package didn't unpack (exit code {exit}).");
                var version = OfficeVersion().Match(url) is { Success: true } v ? v.Groups[1].Value : null;
                return (root, version);
            }
            default:
                throw new InvalidDataException($"Unknown template source {id}.");
        }
    }

    [GeneratedRegex(@"https://download\.microsoft\.com/download/[^""'\s<>]+?/admintemplates_x64_[^""'\s<>/]+?\.exe", RegexOptions.IgnoreCase)]
    private static partial Regex OfficeLink();

    [GeneratedRegex(@"admintemplates_x64_([0-9.\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex OfficeVersion();

    private static async Task<string> DownloadAsync(HttpClient client, string url, string dir, string name, string? sha256, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("The download address isn't https.");
        var path = Path.Combine(dir, name);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxDownloadBytes) throw new InvalidDataException("The download is too big.");
        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = File.Create(path))
        {
            var buffer = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > MaxDownloadBytes) throw new InvalidDataException("The download is too big.");
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        if (sha256 is not null)
        {
            await using var f = File.OpenRead(path);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(f, ct).ConfigureAwait(false));
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download didn't match the checksum its publisher gave.");
        }
        return path;
    }

    /// <summary>Unzips, refusing paths that would land outside <paramref name="to"/> and archives that unpack too big.</summary>
    public static void ExtractZip(string zipPath, string to)
    {
        Directory.CreateDirectory(to);
        var root = Path.GetFullPath(to) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(zipPath);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            total += entry.Length;
            if (total > 2 * MaxDownloadBytes) throw new InvalidDataException("The package unpacks too big.");
            var target = Path.GetFullPath(Path.Combine(to, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static async Task ExpandCabAsync(string cab, string to, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Cab files can only be unpacked on Windows.");
        Directory.CreateDirectory(to);
        var expand = Path.Combine(Environment.SystemDirectory, "expand.exe");
        var (exit, output) = await RunAsync(expand, $"\"{cab}\" -F:* \"{to}\"", TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        if (exit != 0) throw new InvalidDataException($"Couldn't unpack the cab file: {Clip(output, 200)}");
    }

    /// <summary>Windows must say the file is validly signed, by Microsoft.</summary>
    private static async Task RequireMicrosoftSignatureAsync(string file, CancellationToken ct)
    {
        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var escaped = file.Replace("'", "''", StringComparison.Ordinal);
        var (_, output) = await RunAsync(ps,
            $"-NoProfile -NonInteractive -Command \"$s = Get-AuthenticodeSignature -LiteralPath '{escaped}'; $s.Status.ToString(); $s.SignerCertificate.Subject\"",
            TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2 || lines[0] != "Valid" || !lines[1].Contains("O=Microsoft Corporation", StringComparison.Ordinal))
            throw new InvalidDataException("Office's template package wasn't signed by Microsoft, so it wasn't opened.");
    }

    private static async Task<(int Exit, string Output)> RunAsync(string file, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(file, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true },
        };
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"{Path.GetFileName(file)} took too long.");
        }
        return (p.ExitCode, (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)));
    }

    private static string? WindowsVersion()
    {
        var v = Environment.OSVersion.Version;
        if (!OperatingSystem.IsWindows()) return v.ToString();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var display = key?.GetValue("DisplayVersion") as string;
            var ubr = key?.GetValue("UBR") is int u ? $".{u}" : "";
            return $"{v.Major}.{v.Minor}.{v.Build}{ubr}{(display is null ? "" : $" ({display})")}";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return v.ToString();
        }
    }

    private static string? VersionFile(string root)
    {
        var file = Directory.EnumerateFiles(root, "VERSION", SearchOption.AllDirectories).FirstOrDefault();
        if (file is null) return null;
        var parts = File.ReadAllLines(file).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        return parts.TryGetValue("MAJOR", out var major) ? $"{major}.{parts.GetValueOrDefault("MINOR", "0")}.{parts.GetValueOrDefault("BUILD", "0")}.{parts.GetValueOrDefault("PATCH", "0")}" : null;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}
