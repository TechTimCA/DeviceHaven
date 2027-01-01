using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Linux;

namespace DeviceHaven.Agent.Mac;

/// <summary>What macOS allows DeviceHaven Remote Screen to do, as the app itself last said.</summary>
public sealed record MacScreenState(bool Screen, bool Control, bool Locked);

/// <summary>
/// DeviceHaven Remote Screen: the small app (src/DeviceHaven.MacScreen) that shows and controls the Mac's screen, in the
/// session of whoever is signed in. The agent carries it and puts it in place. macOS remembers what the person allowed
/// for exactly this program file, so it's only ever replaced when its own version went up, not with every agent.
/// </summary>
public static partial class MacScreenApp
{
    public const string Label = "com.devicehaven.screen";
    public const string Name = "DeviceHaven Remote Screen";
    public const string App = MacSetup.InstallDirectory + "/" + Name + ".app";
    public const string Program = App + "/Contents/MacOS/" + Name;
    public const string LaunchAgent = "/Library/LaunchAgents/com.devicehaven.screen.plist";
    public const string SocketPath = "/var/run/com.devicehaven.screen.sock";
    private const string Resource = "MacScreen.zip";

    /// <summary>One at a time: a session, or a look at what's allowed.</summary>
    public static readonly SemaphoreSlim Busy = new(1, 1);

    public static MacScreenState? LastState { get; set; }

    /// <summary>The version in place, or null when it isn't installed.</summary>
    public static int? InstalledVersion() => File.Exists(Program) ? VersionOf(ReadText(App + "/Contents/Info.plist")) : null;

    public static int? VersionOf(string? infoPlist) =>
        infoPlist is not null && BundleVersion().Match(infoPlist) is { Success: true } m && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Puts the app in place when it's missing or this agent carries a newer one.</summary>
    public static void EnsureInstalled(ILogger log)
    {
        if (OperatingSystem.IsWindows()) return;
        using var carried = typeof(MacScreenApp).Assembly.GetManifestResourceStream(Resource);
        if (carried is null) return;   // built without it (not on a Mac)
        try
        {
            using var zip = new ZipArchive(carried, ZipArchiveMode.Read);
            int? version;
            using (var plist = new StreamReader(zip.GetEntry($"{Name}.app/Contents/Info.plist")!.Open())) version = VersionOf(plist.ReadToEnd());
            var installed = InstalledVersion();
            if (installed is null || version > installed)
            {
                Install(zip);
                if (installed is not null) ForgetPermissions();   // the old switches would look on, but no longer work
                log.LogInformation("{Name} version {Version} is in place", Name, version);
            }
            if (ReadText(LaunchAgent) != Plist)
            {
                File.WriteAllText(LaunchAgent, Plist);
                File.SetUnixFileMode(LaunchAgent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { log.LogWarning(ex, "Couldn't put {Name} in place", Name); }
    }

    [UnsupportedOSPlatform("windows")]
    private static void Install(ZipArchive zip)
    {
        var staged = MacSetup.InstallDirectory + "/screen.new";
        if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
        Directory.CreateDirectory(staged);
        zip.ExtractToDirectory(staged);
        SetModes(staged);
        if (Directory.Exists(App)) Directory.Delete(App, recursive: true);
        Directory.Move($"{staged}/{Name}.app", App);
        Directory.Delete(staged, recursive: true);
    }

    /// <summary>Everyone may read and run an unpacked app; only administrators change it.</summary>
    [UnsupportedOSPlatform("windows")]
    internal static void SetModes(string staged)
    {
        const UnixFileMode run = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        foreach (var folder in Directory.EnumerateDirectories(staged, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(folder, run);
        foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(file, Path.GetFileName(Path.GetDirectoryName(file)) == "MacOS" ? run : run & ~(UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
    }

    private static void ForgetPermissions()
    {
        foreach (var service in new[] { "ScreenCapture", "Accessibility" }) LinuxFacts.Run("/usr/bin/tccutil", ["reset", service, Label], 15_000);
    }

    /// <summary>For taking the agent off the Mac: the app itself goes with the agent's folder.</summary>
    public static void Remove()
    {
        if (MacFacts.ConsoleUser() is { } user) LinuxFacts.Run("/bin/launchctl", ["bootout", $"gui/{user.Uid}/{Label}"], 15_000);
        if (File.Exists(Program)) ForgetPermissions();
        foreach (var file in new[] { LaunchAgent, SocketPath })
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Starts the app for the person at the screen and returns the connection it makes back, or null when it didn't.</summary>
    public static async Task<NetworkStream?> StartAsync(int uid, bool replace, ILogger log, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return null;
        File.Delete(SocketPath);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        try
        {
            // Only the person at the screen may connect (and the agent itself).
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (ChangeOwner(SocketPath, (uint)uid, uint.MaxValue) != 0) return null;
            listener.Listen(4);

            var domain = $"gui/{uid.ToString(CultureInfo.InvariantCulture)}";
            if (LinuxFacts.Run("/bin/launchctl", ["print", $"{domain}/{Label}"], 10_000).Code != 0)
                LinuxFacts.Run("/bin/launchctl", ["bootstrap", domain, LaunchAgent], 15_000);
            var kick = LinuxFacts.Run("/bin/launchctl", replace ? ["kickstart", "-k", $"{domain}/{Label}"] : ["kickstart", $"{domain}/{Label}"], 15_000);
            if (kick.Code != 0) log.LogWarning("macOS didn't start {Name}: {Error}", Name, kick.Output);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var app = await listener.AcceptAsync(limit.Token).ConfigureAwait(false);
                if (IsOurApp(app)) return new NetworkStream(app, ownsSocket: true);
                log.LogWarning("Another program tried to act as {Name}", Name);
                app.Dispose();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { File.Delete(SocketPath); }
    }

    /// <summary>The program at the other end is the app in the agent's own folder, which only an administrator can change.</summary>
    private static bool IsOurApp(Socket app)
    {
        const int solLocal = 0, localPeerPid = 2;
        Span<byte> pid = stackalloc byte[4];
        if (app.GetRawSocketOption(solLocal, localPeerPid, pid) != 4) return false;
        Span<byte> path = stackalloc byte[4096];
        var length = ProcessPath(BitConverter.ToInt32(pid), ref MemoryMarshal.GetReference(path), (uint)path.Length);
        return length > 0 && Encoding.UTF8.GetString(path[..length]) == Program;
    }

    private static CancellationTokenSource? _guide;

    /// <summary>A session is wanted: the permission window, if it's open, makes way.</summary>
    public static void EndGuide() { try { _guide?.Cancel(); } catch (ObjectDisposedException) { } }

    /// <summary>
    /// While the window that says what to switch on is open: hears from it what macOS allows by now, so the DeviceHaven app
    /// and the console know at once. Takes over the connection and <see cref="Busy"/>.
    /// </summary>
    public static async Task FollowGuideAsync(Stream app, ILogger log)
    {
        using var end = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        _guide = end;
        try
        {
            await using (app)
                while (await MacRemoteScreen.NextStateAsync(app, end.Token).ConfigureAwait(false) is { } state)
                {
                    if (state != LastState) log.LogInformation("{Name}: screen {Screen}, mouse and keyboard {Control}", Name, state.Screen ? "allowed" : "not allowed", state.Control ? "allowed" : "not allowed");
                    LastState = state;
                }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        finally
        {
            _guide = null;
            Busy.Release();
            StateChanged?.Invoke();
        }
    }

    /// <summary>What macOS allows may be different now: the console should hear about it.</summary>
    public static Action? StateChanged { get; set; }

    /// <summary>Opens the window that says what to switch on, for somebody at the Mac who asked for it. Returns what to tell them.</summary>
    public static async Task<string> ShowGuideAsync(ILogger log)
    {
        if (MacFacts.ConsoleUser() is not { } user) return MacRemoteScreen.NobodySignedIn;
        EndGuide();
        if (!await Busy.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) return "Somebody is connected to this Mac right now.";
        NetworkStream? app = null;
        var handedOver = false;
        try
        {
            EnsureInstalled(log);
            app = await StartAsync(user.Uid, replace: true, log, CancellationToken.None).ConfigureAwait(false);
            if (app is null || await MacRemoteScreen.AskStateAsync(app, "", CancellationToken.None).ConfigureAwait(false) is not { } state) return MacRemoteScreen.NotStarted;
            LastState = state;
            await MacRemoteScreen.GuideAsync(app, CancellationToken.None).ConfigureAwait(false);
            handedOver = true;
            _ = FollowGuideAsync(app, log);
            return "Follow the steps in the window that just opened";
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Couldn't open the permission window");
            return MacRemoteScreen.NotStarted;
        }
        finally
        {
            if (!handedOver)
            {
                if (app is not null) await app.DisposeAsync().ConfigureAwait(false);
                Busy.Release();
            }
        }
    }

    /// <summary>Asks the app what macOS allows it, without showing anything. Skipped while it's in use.</summary>
    public static async Task CheckAsync(ILogger log, CancellationToken ct)
    {
        if (InstalledVersion() is null || MacFacts.ConsoleUser() is not { } user || !await Busy.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            await using var app = await StartAsync(user.Uid, replace: false, log, ct).ConfigureAwait(false);
            if (app is not null && await MacRemoteScreen.AskStateAsync(app, "", ct).ConfigureAwait(false) is { } state) LastState = state;
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException) { log.LogDebug(ex, "Couldn't ask {Name}", Name); }
        finally { Busy.Release(); }
    }

    private static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [LibraryImport("libc", EntryPoint = "chown", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int ChangeOwner(string path, uint owner, uint group);

    [LibraryImport("libproc", EntryPoint = "proc_pidpath")]
    private static partial int ProcessPath(int pid, ref byte buffer, uint size);

    [GeneratedRegex(@"<key>CFBundleVersion</key>\s*<string>(\d+)</string>")]
    private static partial Regex BundleVersion();

    /// <summary>launchd starts it (so macOS sees the app, not the agent, asking for the screen), and only when the agent says so.</summary>
    private const string Plist = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key><array><string>{Program}</string></array>
          <key>LimitLoadToSessionType</key><string>Aqua</string>
          <key>ThrottleInterval</key><integer>1</integer>
          <key>ProcessType</key><string>Interactive</string>
          <key>AssociatedBundleIdentifiers</key><string>{Label}</string>
        </dict>
        </plist>

        """;
}

/// <summary>Puts the app in place when the agent starts, and finds out now and then what macOS allows it.</summary>
public sealed class MacScreenKeeper(ILogger<MacScreenKeeper> log) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        MacScreenApp.EnsureInstalled(log);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            await MacScreenApp.CheckAsync(log, stoppingToken).ConfigureAwait(false);
            // Not known yet (nobody signed in): look again soon. Otherwise hourly.
            await Task.Delay(MacScreenApp.LastState is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1), stoppingToken).ConfigureAwait(false);
        }
    }
}
