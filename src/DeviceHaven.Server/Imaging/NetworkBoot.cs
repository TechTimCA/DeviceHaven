using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Imaging;

/// <summary>Network installs: on or off, and which ISO's Windows PE starts PCs. BootImageId is from before
/// Windows PE was made on the server; it still points at that image's ISO.</summary>
public sealed record NetworkBootSettings(bool Enabled = false, Guid? BootImageId = null, Guid? BootSourceId = null, NetworkBootRules? Rules = null);

/// <summary>
/// What happens to each kind of PC that starts from the network. The defaults erase nothing new without you:
/// pre-staged PCs with an image install straight away, every other PC waits with a code.
/// </summary>
/// <param name="PrestagedInstall">Pre-staged PCs with an image install without anyone approving them.</param>
/// <param name="KnownPcs">PCs already enrolled: "offer" (wait, and reinstall keeping their name and group) or "disk" (start from their own disk).</param>
/// <param name="OtherPcs">Any other PC: "wait" (for you to approve it) or "default" (install the default image without asking).</param>
/// <param name="DefaultImageId">The image offered first when you approve a PC, and installed by "default".</param>
/// <param name="AfterInstallToDisk">A PC that tries the network again after its install starts from its own disk instead.</param>
/// <param name="WaitMinutes">How long a PC waits for you before it gives up and starts from its own disk (0: it waits until you answer).</param>
public sealed record NetworkBootRules(bool PrestagedInstall = true, string KnownPcs = "offer", string OtherPcs = "wait", Guid? DefaultImageId = null,
    bool AfterInstallToDisk = true, int WaitMinutes = 60)
{
    /// <summary>Who approved an install the rules started: the default image, for a PC nobody pre-staged.</summary>
    public const string DefaultImageActor = "rules: default image";
    public const string Offer = "offer", Disk = "disk", Wait = "wait", Default = "default";
}

/// <summary>A PC that started from the network, as shown in the console. Known: the enrolled PC it is; Suggested*: what Install uses unless you change it.</summary>
public sealed record BootSessionView(Guid Id, string Code, string Ip, BootHello Hello, DateTimeOffset StartedAt, string Status,
    string? ImageName, int DiskNumber, string? Step, int Percent, bool Failed, DateTimeOffset LastSeen, string? PrestagedName = null,
    KnownPc? Known = null, string? SuggestedName = null, long? SuggestedGroupId = null, Guid? SuggestedImageId = null, string? Message = null,
    DateTimeOffset? GivesUpAt = null);

/// <summary>
/// Network installs. When switched on, the server answers TFTP on port 69 and HTTP on the boot port. A PC
/// gets iPXE through the shim Microsoft signed (so Secure Boot stays on), iPXE fetches wimboot and Windows PE
/// over HTTP, and wimboot starts Microsoft's boot manager from memory, the way FOG and netboot.xyz do.
/// The older start (Microsoft's boot manager straight from TFTP) is still answered.
/// The DeviceHaven installer in Windows PE shows a code; nothing happens to the PC until that code is
/// approved in the console, and only then does it get the image and the answer file (which holds a
/// password and an enrolment code).
/// </summary>
public sealed class NetworkBoot(
    Store store, ImagingFiles files, WindowsPe pe, BootHelper helper, BootAttempts attempts, AccessGate gate, IDataProtectionProvider dp, CertificateProvider certs, ServerAddresses addresses,
    IOptions<ServerOptions> options, TimeProvider time, ILogger<NetworkBoot> log) : BackgroundService
{
    private const string SettingsKey = "imaging.network_boot";
    private static readonly TimeSpan SessionLife = TimeSpan.FromHours(4);
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly SemaphoreSlim _apply = new(1, 1);
    private TftpServer? _tftp;
    private BootHttpServer? _http;

    /// <summary>The router's boot file name for the iPXE start. The shim loads devicehaven.efi, by its own name.</summary>
    public const string ShimName = "devicehaven-shimx64.efi";
    public const string IpxeName = "devicehaven.efi";
    public const string ScriptName = "autoexec.ipxe";

    private string? _tftpProblem, _httpProblem;
    public string? TftpProblem => _tftpProblem ?? _httpProblem;
    public bool TftpRunning => _tftp is not null;
    public int TftpPort => _tftp?.Port ?? options.Value.TftpPort;
    public bool HttpRunning => _http is not null;
    public int HttpPort => _http?.Port ?? options.Value.BootHttpPort;
    /// <summary>What the router hands out: the iPXE start when this server has it, else the boot manager.</summary>
    public string RouterFileName => helper.HasIpxe ? ShimName : "bootmgfw.efi";

    private sealed class Session
    {
        public required Guid Id { get; init; }
        public required string Code { get; init; }
        public required string TokenHash { get; init; }
        public required string Ip { get; init; }
        public required BootHello Hello { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public string Status { get; set; } = BootStatus.Waiting;
        public Guid? ImageId { get; set; }
        public string? ImageName { get; set; }
        public int DiskNumber { get; set; }
        public string? AnswerFile { get; set; }
        public string? WifiProfile { get; set; }
        public List<BootDriverPack> Drivers { get; set; } = [];
        public PrestagedPc? Prestaged { get; set; }
        public KnownPc? Known { get; set; }
        /// <summary>Until then, the PC at this address starts from its own disk if it tries the network again.</summary>
        public DateTimeOffset? ToDiskUntil { get; set; }
        public Guid? CaptureId { get; set; }
        public Guid? InstallId { get; set; }
        public string? Message { get; set; }
        public string? Step { get; set; }
        public int Percent { get; set; }
        public bool Failed { get; set; }
        public DateTimeOffset LastSeen { get; set; }
    }

    // ---------- Settings and the TFTP server ----------

    public NetworkBootSettings Settings =>
        store.GetSettingJson(SettingsKey) is { } json ? JsonSerializer.Deserialize<NetworkBootSettings>(json) ?? new() : new();

    public NetworkBootRules Rules => Settings.Rules ?? new();

    public void SaveRules(NetworkBootRules rules) =>
        store.SetSettingJson(SettingsKey, JsonSerializer.Serialize(Settings with { Rules = rules }));

    public async Task SaveSettingsAsync(NetworkBootSettings settings)
    {
        store.SetSettingJson(SettingsKey, JsonSerializer.Serialize(settings));
        await ApplyAsync().ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ApplyAsync().ConfigureAwait(false);
        try { await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        if (_tftp is not null) await _tftp.DisposeAsync().ConfigureAwait(false);
        if (_http is not null) await _http.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ApplyAsync()
    {
        await _apply.WaitAsync().ConfigureAwait(false);
        try
        {
            var on = Settings.Enabled;
            if (on && _tftp is null)
            {
                var server = new TftpServer(OpenForTftp, ip => gate.ConsoleAllowedFrom(ip), log) { Observe = attempts.Record };
                try
                {
                    server.Start(new IPEndPoint(IPAddress.Any, options.Value.TftpPort));
                    _tftp = server;
                    _tftpProblem = null;
                    log.LogInformation("Network boot on: TFTP listening on port {Port}", server.Port);
                }
                catch (SocketException ex)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    _tftpProblem = ex.SocketErrorCode == SocketError.AccessDenied
                        ? $"The server isn't allowed to use port {options.Value.TftpPort}."
                        : $"Port {options.Value.TftpPort} is already in use by another program ({ex.SocketErrorCode}).";
                    log.LogWarning(ex, "Couldn't start TFTP on port {Port}", options.Value.TftpPort);
                }
            }
            else if (!on && _tftp is not null)
            {
                await _tftp.DisposeAsync().ConfigureAwait(false);
                _tftp = null;
                log.LogInformation("Network boot off");
            }

            // Windows PE over HTTP, for PCs that start with iPXE.
            if (on && _http is null && helper.HasIpxe)
            {
                var http = new BootHttpServer(OpenForHttp, ip => gate.ConsoleAllowedFrom(ip), log) { Observe = attempts.Record };
                try
                {
                    http.Start(new IPEndPoint(IPAddress.Any, options.Value.BootHttpPort));
                    _http = http;
                    _httpProblem = null;
                    log.LogInformation("Network boot: Windows PE over HTTP on port {Port}", http.Port);
                }
                catch (SocketException ex)
                {
                    await http.DisposeAsync().ConfigureAwait(false);
                    _httpProblem = $"TCP port {options.Value.BootHttpPort} (for loading Windows PE) is already in use by another program ({ex.SocketErrorCode}). " +
                        "Free it, or set DeviceHaven:BootHttpPort to another port and restart the server.";
                    log.LogWarning(ex, "Couldn't start boot HTTP on port {Port}", options.Value.BootHttpPort);
                }
            }
            else if (!on && _http is not null)
            {
                await _http.DisposeAsync().ConfigureAwait(false);
                _http = null;
            }
            if (!on) _httpProblem = null;
        }
        finally { _apply.Release(); }
    }

    /// <summary>The ISO whose Windows PE starts PCs: the one chosen, or the ISO of the image chosen before.</summary>
    public Guid? BootSourceId()
    {
        var settings = Settings;
        if (settings.BootSourceId is { } id) return id;
        if (settings.BootImageId is { } imageId && store.GetImage(imageId) is { } image && store.GetSource(image.SourceId) is { } source)
            return source.CapturedFrom ?? source.Id;
        return null;
    }

    /// <summary>
    /// What TFTP serves, from the chosen ISO: Microsoft's boot manager, the network boot configuration, the
    /// ramdisk file and Windows PE with the DeviceHaven installer (made on this server). Any other file the
    /// boot manager asks for (fonts, language files) comes from the ISO as it is.
    /// </summary>
    private Stream? OpenForTftp(string requested, IPAddress client)
    {
        if (BootSourceId() is not { } sourceId || store.GetSource(sourceId) is not { } source) return null;
        var name = requested.Replace('/', '\\').TrimStart('\\').ToLowerInvariant();
        switch (name)
        {
            // The iPXE start: the signed shim, iPXE (which the shim fetches by its own name), and the script
            // iPXE looks for next to it, which loads Windows PE over HTTP.
            case ShimName when helper.HasIpxe:
                return File.OpenRead(helper.ShimPath);
            case IpxeName or "ipxe.efi" when helper.HasIpxe:
                return File.OpenRead(helper.IpxePath);
            case ScriptName when helper.HasIpxe && StartsFromDisk(client):
                return new MemoryStream(System.Text.Encoding.ASCII.GetBytes(LocalDiskScript));
            case ScriptName when helper.HasIpxe && _http is not null && pe.ReadyPath(sourceId) is not null:
                return new MemoryStream(System.Text.Encoding.ASCII.GetBytes(IpxeScript(ServerAddressFor(client), _http.Port)));
            case @"boot\bcd":
                return File.Exists(helper.BcdPath) ? File.OpenRead(helper.BcdPath) : null;
            case @"sources\boot.wim":
                return pe.ReadyPath(sourceId) is { } wim ? File.OpenRead(wim) : null;
        }
        // Security policy files (*.p7b) are made for starting from the ISO's own USB/DVD media. Sent over the
        // network (WinSiPolicy.p7b from the ISO), the boot manager stops with 0xc0000225 before it loads Windows
        // PE. Microsoft's own network install server doesn't have them either, and their absence is normal.
        if (name.EndsWith(".p7b", StringComparison.Ordinal)) return null;
        // The boot manager and its files from inside Windows PE; anything else from the ISO as it is.
        if (pe.BootFile(sourceId, name) is { } fromPe) return File.OpenRead(fromPe);
        if (name is "bootmgfw.efi" or @"boot\x64\bootmgfw.efi" or @"efi\boot\bootx64.efi") name = WindowsMedia.EfiBootManager;
        if (name.Contains("..", StringComparison.Ordinal) || name.StartsWith(@"sources\install", StringComparison.Ordinal)) return null;
        var media = new WindowsMedia(files.SourcePath(source.Id));
        var match = media.AllFiles().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match.Path is null) { media.Dispose(); return null; }
        return new OwnedStream(media.Open(match.Path), media);
    }

    /// <summary>
    /// What iPXE runs: wimboot, then the ISO's boot settings and ramdisk file, and Windows PE with the DeviceHaven
    /// installer. wimboot takes Microsoft's boot manager (and its fonts and security list) out of Windows PE
    /// itself and starts it from memory, so the boot manager never has to find files over the network.
    /// If anything fails the PC goes on to its next boot option instead of starting over.
    /// </summary>
    internal static string IpxeScript(string server, int port)
    {
        // The address the PC already reached for TFTP (the router's "next server"), else this server's own guess.
        var at = $"http://${{dh}}:{port}";
        return string.Join('\n',
            "#!ipxe",
            "isset ${ip} || dhcp || goto failed",
            $"set dh {server}",
            "isset ${next-server} && set dh ${next-server} ||",
            "echo",
            "echo DeviceHaven: loading Windows PE from ${dh}...",
            $"kernel {at}/wimboot || goto failed",
            $"initrd -n BCD {at}/BCD || goto failed",
            $"initrd -n boot.sdi {at}/boot.sdi || goto failed",
            $"initrd -n boot.wim {at}/boot.wim || goto failed",
            "boot || goto failed",
            ":failed",
            "echo",
            $"echo DeviceHaven couldn't load Windows PE from {at}",
            "echo Check that network installs are on in the console, and that this PC can reach the server.",
            "prompt --timeout 60000 Press any key to go on to the next way of starting this PC... ||",
            "exit 1",
            "");
    }

    /// <summary>How long after a network install finishes the PC is sent to its own disk if it starts from the network again.</summary>
    public static readonly TimeSpan AfterInstall = TimeSpan.FromHours(2);

    /// <summary>
    /// For a PC that has just been installed: leave iPXE, so the firmware goes on to its next way of starting
    /// (the disk with the new Windows). Without this, a PC whose firmware puts the network first loops back
    /// into the installer instead of finishing Windows setup.
    /// </summary>
    internal const string LocalDiskScript = "#!ipxe\necho\necho DeviceHaven: starting this PC from its own disk...\nsleep 2\nexit 1\n";

    /// <summary>How long a PC that was turned away (or gave up waiting) starts from its own disk if it tries the network again.</summary>
    public static readonly TimeSpan AfterTurnedAway = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The PC at this address goes to its own disk: it finished a network install in the last two hours (unless the
    /// rules say otherwise), or it was just turned away. Otherwise a PC whose firmware puts the network first loops.
    /// </summary>
    internal bool StartsFromDisk(IPAddress client)
    {
        var ip = client.ToString();
        var now = time.GetUtcNow();
        var since = now - AfterInstall;
        var afterInstall = Rules.AfterInstallToDisk;
        return _sessions.Values.Any(s => s.Ip == ip &&
            ((afterInstall && s.Status == BootStatus.Approved && s.Percent == 100 && !s.Failed && s.LastSeen >= since) || s.ToDiskUntil > now));
    }

    /// <summary>The address of this server that a PC on that network reaches it at.</summary>
    internal static string ServerAddressFor(IPAddress client)
    {
        try
        {
            using var probe = new Socket(client.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(client, 9));
            if (probe.LocalEndPoint is IPEndPoint { Address: var local } && !IPAddress.Any.Equals(local)) return local.ToString();
        }
        catch (SocketException) { }
        return LocalAddresses().FirstOrDefault() ?? "127.0.0.1";
    }

    /// <summary>
    /// What the boot HTTP port serves: wimboot, and from the chosen ISO its boot settings, its ramdisk file and
    /// Windows PE with the DeviceHaven installer (made on this server). Nothing else.
    /// </summary>
    private Stream? OpenForHttp(string requested, IPAddress client)
    {
        if (BootSourceId() is not { } sourceId || store.GetSource(sourceId) is not { } source) return null;
        switch (requested.ToLowerInvariant())
        {
            case "wimboot":
                return helper.HasIpxe ? File.OpenRead(helper.WimbootPath) : null;
            case "boot.wim":
                return pe.ReadyPath(sourceId) is { } wim ? File.OpenRead(wim) : null;
            case "bcd":
                return FromIso(source.Id, @"efi\microsoft\boot\bcd");
            case "boot.sdi":
                return FromIso(source.Id, @"boot\boot.sdi");
            default:
                return null;
        }
    }

    private Stream? FromIso(Guid sourceId, string name)
    {
        var media = new WindowsMedia(files.SourcePath(sourceId));
        var match = media.AllFiles().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match.Path is null) { media.Dispose(); return null; }
        return new OwnedStream(media.Open(match.Path), media);
    }

    /// <summary>This server's addresses on your network, for the DHCP settings.</summary>
    public static IReadOnlyList<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && WakeOnLan.IsPrivate(a))
            .Select(a => a.ToString())
            .Distinct()
            .ToList();

    // ---------- PCs that started from the network ----------

    public BootHelloResponse Hello(BootHello hello, string ip)
    {
        Tidy();
        if (_sessions.Count > 200) throw new InvalidOperationException("Too many network installs waiting.");
        var token = Security.Secrets.NewOpaqueToken();
        var session = new Session
        {
            Id = Guid.NewGuid(),
            Code = RandomNumberGenerator.GetInt32(1000, 10000).ToString(System.Globalization.CultureInfo.InvariantCulture),
            TokenHash = Security.Secrets.Hash(token),
            Ip = ip,
            Hello = Clean(hello),
            StartedAt = time.GetUtcNow(),
            LastSeen = time.GetUtcNow(),
        };
        _sessions[session.Id] = session;
        store.Audit($"network boot@{ip}", "imaging.network_hello", $"{session.Hello.Manufacturer} {session.Hello.Model}".Trim(), $"code {session.Code}, serial {session.Hello.Serial}");

        // A reference PC you're capturing: it sends its Windows in, nothing is installed.
        if (store.FindWaitingCapture(session.Hello.Serial, session.Hello.Macs) is { } capture)
        {
            session.CaptureId = capture.Id;
            session.Status = BootStatus.Capture;
            session.ImageName = $"Capture of {capture.Hostname}";
            store.SaveCapture(capture with { Status = "capturing", Message = "Capturing Windows", Received = 0 });
            ImagingFiles.Delete(files.CapturePartPath(capture.Id));
            return new BootHelloResponse(session.Id, session.Code, token);
        }

        session.InstallId = store.StartNetworkInstall(session.Hello, ip, session.Code, IPAddress.TryParse(ip, out var address) ? attempts.StartedAt(address, time.GetUtcNow() - TimeSpan.FromMinutes(20)) : null);

        session.Prestaged = store.FindPrestaged(session.Hello.Serial, session.Hello.Macs);
        session.Known = store.FindKnownPc(session.Hello.Serial, session.Hello.Macs);
        var rules = Rules;
        var onlyDisk = session.Hello.Disks.Where(d => d.SizeBytes is 0 or >= 20_000_000_000).ToList() is [var one] ? one : null;
        if (session.Prestaged is { ImageId: { } imageId })
        {
            // A PC you pre-staged with an image installs without waiting, when there's no doubt which disk.
            if (rules.PrestagedInstall && onlyDisk is not null && Approve(session.Id, imageId, onlyDisk.Number, "pre-staged") is { } problem)
                store.Audit("pre-staged", "imaging.network_not_approved", session.Prestaged.Serial ?? session.Prestaged.Mac, problem);
        }
        else if (session.Prestaged is null && session.Known is { } known)
        {
            // A PC that's already enrolled, set to start from the network every time: back to its own Windows.
            if (rules.KnownPcs == NetworkBootRules.Disk)
                ToDisk(session, $"This PC is {known.DisplayName ?? known.Hostname} in DeviceHaven. Starting it from its own disk.", "rules",
                    "Known PC: started from its disk", $"DeviceHaven knows it as {known.DisplayName ?? known.Hostname}, and the rules start known PCs from their own disk.");
        }
        else if (session.Prestaged is null && rules.OtherPcs == NetworkBootRules.Default && rules.DefaultImageId is { } defaultImage && onlyDisk is not null)
        {
            // Only on networks where every PC that can start is yours: the default image, without asking.
            if (Approve(session.Id, defaultImage, onlyDisk.Number, NetworkBootRules.DefaultImageActor) is { } problem)
                store.Audit("rules", "imaging.network_not_approved", $"code {session.Code}", problem);
        }
        return new BootHelloResponse(session.Id, session.Code, token);
    }

    private static BootHello Clean(BootHello h) => new(
        Clip(h.Manufacturer, 100), Clip(h.Model, 100), Clip(h.Serial, 100),
        (h.Macs ?? []).Take(8).Select(m => Clip(m, 32)!).ToList(),
        (h.Disks ?? []).Take(16).Select(d => new BootDisk(d.Number, Clip(d.Name, 100), d.SizeBytes)).ToList());

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s.Trim() : s[..max].Trim();

    /// <summary>The PC's session if its token matches.</summary>
    private Session? Find(Guid id, string? token)
    {
        if (token is null || !_sessions.TryGetValue(id, out var s) || !Security.Secrets.HashMatches(token, s.TokenHash)) return null;
        s.LastSeen = time.GetUtcNow();
        return s;
    }

    public BootPlan? Plan(Guid id, string? token)
    {
        if (Find(id, token) is not { } s) return null;
        GiveUp(s, Rules);
        if (s.Status == BootStatus.Capture) return new BootPlan(s.Status, s.ImageName, 0, 0, null, null, "Capture this PC's Windows");
        if (s.Status != BootStatus.Approved || s.ImageId is not { } imageId || store.GetImage(imageId) is not { } image)
            return new BootPlan(s.Status, null, 0, 0, null, null, s.Message);
        var wim = image.Files.FirstOrDefault(f => f.Name == "install.wim");
        return new BootPlan(s.Status, image.Name, s.DiskNumber, wim?.SizeBytes ?? 0, wim?.Sha256, s.AnswerFile, null, s.WifiProfile, s.Drivers);
    }

    private const long MaxCaptureBytes = 64L << 30;

    /// <summary>
    /// One piece of a captured Windows, at the offset the PC thinks it's at. A wrong offset gets what the
    /// server has so far, so the PC can carry on from there.
    /// </summary>
    public async Task<(bool Ok, long Received)> ReceiveCaptureAsync(Guid id, string? token, long offset, Stream body, CancellationToken ct)
    {
        if (Find(id, token) is not { Status: BootStatus.Capture, CaptureId: { } captureId }) return (false, -1);
        var path = files.CapturePartPath(captureId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (offset != file.Length) return (false, file.Length);
        file.Seek(0, SeekOrigin.End);
        var buffer = new byte[1 << 20];
        long piece = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            piece += read;
            if (piece > 64L << 20 || file.Length + read > MaxCaptureBytes) { file.SetLength(offset); return (false, offset); }
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (store.ListCaptures().FirstOrDefault(c => c.Id == captureId) is { } job) store.SaveCapture(job with { Received = file.Length, Message = "Receiving" });
        return (true, file.Length);
    }

    /// <summary>All of it arrived: check it, and add it as a Windows source images can be made from. Null when done.</summary>
    public string? FinishCapture(Guid id, string? token, CaptureDone done)
    {
        if (Find(id, token) is not { Status: BootStatus.Capture, CaptureId: { } captureId } s) return "This PC isn't capturing.";
        if (store.ListCaptures().FirstOrDefault(c => c.Id == captureId) is not { } job || store.GetSource(job.BaseSourceId) is not { } iso) return "The capture or its ISO was deleted.";
        var part = files.CapturePartPath(captureId);
        string sha;
        long size;
        using (var f = File.OpenRead(part)) { size = f.Length; sha = Convert.ToHexStringLower(SHA256.HashData(f)); }
        if (size != done.SizeBytes || !string.Equals(sha, done.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            ImagingFiles.Delete(part);
            store.SaveCapture(job with { Status = "failed", Message = "It didn't arrive intact. Start the PC from the network again." });
            return "It didn't arrive intact.";
        }
        IReadOnlyList<WindowsEdition> editions;
        using (var f = File.OpenRead(part)) editions = WimInfo.ReadEditions(f);
        if (editions.Count == 0) { store.SaveCapture(job with { Status = "failed", Message = "That isn't a Windows image." }); return "That isn't a Windows image."; }
        var sourceId = Guid.NewGuid();
        File.Move(part, files.CapturedPath(sourceId));
        files.LinkSource(sourceId, iso.Id);
        store.AddSource(new WindowsSource(sourceId, $"Captured: {job.Hostname} ({time.GetUtcNow():yyyy-MM-dd})", iso.FileName, iso.SizeBytes, iso.Sha256,
            WindowsSource.CapturedPrefix + iso.Id.ToString("N"), size, sha, editions, time.GetUtcNow(), "capture", iso.Boot));
        store.SaveCapture(job with { Status = "done", Message = "Ready to make images from", Received = size, SourceId = sourceId });
        s.Step = "Captured";
        s.Percent = 100;
        store.Audit("capture", "imaging.captured", job.Hostname, $"{size / (1024 * 1024):N0} MB, SHA-256 {sha}");
        return null;
    }

    /// <summary>A driver pack chosen for that PC's model, for that PC only.</summary>
    public string? DriverPath(Guid id, string? token, Guid driverId) =>
        Find(id, token) is { Status: BootStatus.Approved } s && s.Drivers.Any(d => d.Id == driverId) && files.DriverPath(driverId) is var path && File.Exists(path) ? path : null;

    /// <summary>The approved image's file, for that PC only.</summary>
    public string? ImagePath(Guid id, string? token) =>
        Find(id, token) is { Status: BootStatus.Approved, ImageId: { } imageId } && Path.Combine(files.BuiltDir(imageId), "install.wim") is var path && File.Exists(path) ? path : null;

    public bool Progress(Guid id, string? token, BootProgress progress)
    {
        if (Find(id, token) is not { } s) return false;
        s.Step = Clip(progress.Step, 200);
        s.Percent = Math.Clamp(progress.Percent, 0, 100);
        if (s.InstallId is { } installId && (s.Status == BootStatus.Approved || progress.Failed)) store.InstallProgress(installId, s.Step ?? "", s.Percent, progress.Failed);
        if (progress.Failed && !s.Failed)
        {
            s.Failed = true;
            store.Audit($"network boot@{s.Ip}", "imaging.network_failed", s.ImageName ?? s.Code, s.Step);
        }
        if (s.Percent == 100 && !s.Failed) store.Audit($"network boot@{s.Ip}", "imaging.network_installed", s.ImageName, $"{s.Hello.Model} {s.Hello.Serial}");
        return true;
    }

    /// <summary>The last PCs that started from the network, and how far each got.</summary>
    public IReadOnlyList<BootAttemptView> Attempts() =>
        attempts.List((ip, from, until) => _sessions.Values.Any(s => s.Ip == ip && s.StartedAt >= from && s.StartedAt < until));

    public IReadOnlyList<BootSessionView> Sessions()
    {
        Tidy();
        var rules = Rules;
        foreach (var s in _sessions.Values) GiveUp(s, rules);
        return _sessions.Values.OrderByDescending(s => s.StartedAt)
            .Select(s =>
            {
                var image = s.Prestaged?.ImageId ?? rules.DefaultImageId;
                return new BootSessionView(s.Id, s.Code, s.Ip, s.Hello, s.StartedAt, s.Status, s.ImageName, s.DiskNumber, s.Step, s.Percent, s.Failed, s.LastSeen,
                    s.Prestaged is { } p ? p.Name ?? "pre-staged" : null, s.Known,
                    s.Status == BootStatus.Waiting ? SuggestedName(s, image is { } i ? store.GetImage(i) : null) : null,
                    s.Prestaged?.GroupId ?? s.Known?.GroupId, image, s.Message,
                    s.Status == BootStatus.Waiting && rules.WaitMinutes > 0 ? s.StartedAt.AddMinutes(rules.WaitMinutes) : null);
            })
            .ToList();
    }

    /// <summary>The name the PC gets unless you type another: pre-staged, its name in DeviceHaven, or the image's pattern.</summary>
    private static string? SuggestedName(Session s, OsImage? image) =>
        s.Prestaged?.Name ?? s.Known?.Hostname ?? (image is not null && ComputerNames.IsPattern(image.Settings.Setup.ComputerName)
            ? ComputerNames.Resolve(image.Settings.Setup.ComputerName!, s.Hello.Serial, s.Hello.Macs) : null);

    /// <summary>A PC that waited longer than the rules allow gives up and starts from its own disk.</summary>
    private void GiveUp(Session s, NetworkBootRules rules)
    {
        if (s.Status != BootStatus.Waiting || rules.WaitMinutes <= 0 || time.GetUtcNow() - s.StartedAt < TimeSpan.FromMinutes(rules.WaitMinutes)) return;
        ToDisk(s, $"Nobody approved this PC in {plural(rules.WaitMinutes, "minute")}. Starting it from its own disk.", "rules",
            "Gave up waiting", $"Nobody approved it in {plural(rules.WaitMinutes, "minute")}, so it started from its own disk. Nothing on it was changed.");
    }

    private static string plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    /// <summary>Turns the PC away: the installer restarts it, and for a while it starts from its own disk instead of the network.</summary>
    private void ToDisk(Session s, string message, string actor, string? title = null, string? text = null)
    {
        s.Status = BootStatus.Rejected;
        s.Message = message;
        s.ToDiskUntil = time.GetUtcNow() + AfterTurnedAway;
        if (s.InstallId is { } installId) store.InstallCancelled(installId, actor, title, text);
    }

    /// <summary>Lets the PC install the image onto the disk. The answer file gets a fresh enrolment code into the image's group.</summary>
    public string? Approve(Guid id, Guid imageId, int disk, string actor, string? nameOverride = null, long? groupOverride = null)
    {
        if (!_sessions.TryGetValue(id, out var s)) return "That PC is no longer waiting.";
        if (s.Status != BootStatus.Waiting) return "That PC has already been answered.";
        if (store.GetImage(imageId) is not { BuiltVersion: > 0 } image || !image.Files.Any(f => f.Name == "install.wim")) return "Build the image first.";
        if (store.GetSource(image.SourceId) is not { } source) return "Its Windows ISO has been deleted.";
        if (s.Hello.Disks.Count > 0 && s.Hello.Disks.All(d => d.Number != disk)) return "Choose one of the PC's disks.";
        if (groupOverride is { } g && store.ListGroups().All(x => x.Id != g)) return "Choose one of your groups.";
        // The name and group chosen when approving; else a pre-staged PC's, or the name and group it has in DeviceHaven;
        // else a name pattern (FAM-{serial}) filled in from what the PC said, and the image's group.
        var prestaged = s.Prestaged ?? store.FindPrestaged(s.Hello.Serial, s.Hello.Macs);
        s.Prestaged = prestaged;
        var name = nameOverride ?? SuggestedName(s, image);
        var groupId = groupOverride ?? prestaged?.GroupId ?? s.Known?.GroupId;
        var (answer, note) = Endpoints.ImagingEndpoints.AnswerFile(image, source, store, dp, certs, addresses, name, groupId);
        // A PC that's already enrolled: once the new install enrols, it takes the old entry's place (and keeps its shown name).
        if (prestaged is null && s.Known is { } known)
            store.SavePrestaged(new PrestagedPc(Guid.NewGuid(), Store.RealSerial(s.Hello.Serial), s.Hello.Macs.Select(Store.CleanMac).FirstOrDefault(m => m is not null),
                name, groupId, null, $"Reinstall of {known.DisplayName ?? known.Hostname}", time.GetUtcNow(), null, null, Replaces: known.DeviceId));
        s.Drivers = image.Settings.ModelDrivers
            ? store.ListDriverPacks().Where(d => ImageRules.ModelMatches(s.Hello.Model, d.Models) && File.Exists(files.DriverPath(d.Id)))
                .Select(d => new BootDriverPack(d.Id, d.Name, d.SizeBytes, d.Sha256)).ToList()
            : [];
        s.ImageId = image.Id;
        s.ImageName = image.Name;
        s.DiskNumber = disk;
        s.AnswerFile = answer;
        s.WifiProfile = Endpoints.ImagingEndpoints.WifiProfile(image, store, dp);
        s.Status = BootStatus.Approved;
        if (s.InstallId is { } installId)
            store.InstallApproved(installId, image, s.Hello.Disks.FirstOrDefault(d => d.Number == disk), disk, name, prestaged is null ? null : prestaged.Name ?? "yes", actor);
        store.Audit(actor, "imaging.network_approved", $"{s.Hello.Model} {s.Hello.Serial} (code {s.Code})".Trim(),
            $"{image.Name} onto disk {disk}{(name is null ? "" : $" as {name}")}; {note}");
        return null;
    }

    public bool Reject(Guid id, string actor)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.Status != BootStatus.Waiting) return false;
        ToDisk(s, "Turned away in the DeviceHaven console. Starting this PC from its own disk.", actor);
        store.Audit(actor, "imaging.network_rejected", $"code {s.Code}");
        return true;
    }

    private void Tidy()
    {
        var cutoff = time.GetUtcNow() - SessionLife;
        foreach (var (key, s) in _sessions)
            if (s.LastSeen < cutoff) _sessions.TryRemove(key, out _);
    }

    /// <summary>A stream that also closes the ISO it came from.</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); owner.Dispose(); } base.Dispose(disposing); }
    }
}
