using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// The DeviceHaven app on a Mac (src/DeviceHaven.MacApp): the agent carries it, puts it in the Applications folder, starts it
/// for whoever is signed in, and answers it over a socket on the Mac itself. What it may ask is in <see cref="AppRequests"/>.
/// Unlike DeviceHaven Remote Screen it needs no permissions from macOS, so it's simply replaced with every agent.
/// </summary>
public sealed partial class MacAppServer(AgentStore store, ISystemActions system, ILogger<MacAppServer> log, CommandRunner runner) : BackgroundService
{
    public const string App = "/Applications/DeviceHaven.app";
    public const string Label = "com.devicehaven.app";
    public const string LaunchAgent = "/Library/LaunchAgents/com.devicehaven.app.plist";
    public const string SocketPath = "/var/run/com.devicehaven.agent.sock";
    private const string Installed = MacSetup.InstallDirectory + "/app.sha256";
    private const int MaxRequest = 4096;

    private static long _lastAsked = long.MinValue / 2;

    /// <summary>The app looked in less than a minute ago, so it shows notices itself.</summary>
    public static bool AppIsRunning => Environment.TickCount64 - Volatile.Read(ref _lastAsked) < 60_000;

    private readonly AppRequests _requests = new(store, system, log, runner,
        () => MacScreenApp.ShowGuideAsync(log).GetAwaiter().GetResult(),
        () => new RemoteHelp(MacScreenApp.LastState?.Screen, MacScreenApp.LastState?.Control));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (OperatingSystem.IsWindows()) return;
        MacScreenApp.StateChanged = () =>
        {
            store.Update(s => s.ForceInventory = true);
            runner.RequestCheckIn();
        };
        // The socket first: the app asks for the status as soon as it starts.
        var serving = ServeAsync(stoppingToken);
        try { InstallApp(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { log.LogWarning(ex, "Couldn't put the DeviceHaven app in place"); }
        await serving.ConfigureAwait(false);
    }

    // ---------- Putting it in place ----------

    [UnsupportedOSPlatform("windows")]
    private void InstallApp()
    {
        using var carried = typeof(MacAppServer).Assembly.GetManifestResourceStream("MacApp.zip");
        if (carried is null) return;   // built without it (not on a Mac)
        var hash = Convert.ToHexStringLower(SHA256.HashData(carried));
        var changed = false;
        if (!Directory.Exists(App) || !File.Exists(Installed) || File.ReadAllText(Installed).Trim() != hash)
        {
            carried.Position = 0;
            var staged = MacSetup.InstallDirectory + "/app.new";
            if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
            Directory.CreateDirectory(staged);
            using (var zip = new ZipArchive(carried, ZipArchiveMode.Read)) zip.ExtractToDirectory(staged);
            MacScreenApp.SetModes(staged);
            Replace(staged + "/DeviceHaven.app");
            Directory.Delete(staged, recursive: true);
            File.WriteAllText(Installed, hash);
            changed = true;
            log.LogInformation("The DeviceHaven app is in the Applications folder");
        }
        if (!File.Exists(LaunchAgent) || File.ReadAllText(LaunchAgent) != Plist)
        {
            File.WriteAllText(LaunchAgent, Plist);
            File.SetUnixFileMode(LaunchAgent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        // macOS starts it at every sign-in; for somebody who's signed in already, now.
        if (MacFacts.ConsoleUser() is not { } user) return;
        var domain = $"gui/{user.Uid.ToString(CultureInfo.InvariantCulture)}";
        if (changed) StopApp();
        if (LinuxFacts.Run("/bin/launchctl", ["print", $"{domain}/{Label}"], 10_000).Code != 0)
            LinuxFacts.Run("/bin/launchctl", ["bootstrap", domain, LaunchAgent], 15_000);
        var start = LinuxFacts.Run("/bin/launchctl", ["kickstart", $"{domain}/{Label}"], 15_000);
        if (start.Code != 0) log.LogWarning("macOS didn't start the DeviceHaven app: {Error}", start.Output);
    }

    private static void StopApp() => LinuxFacts.Run("/usr/bin/pkill", ["-f", $"^{App}/Contents/MacOS/"], 10_000);

    /// <summary>Puts the unpacked app in the Applications folder. Where macOS doesn't let the agent, Apple's installer does it.</summary>
    private void Replace(string fresh)
    {
        LinuxFacts.Run("/bin/rm", ["-rf", App], 60_000);
        if (!Directory.Exists(App) && LinuxFacts.Run("/bin/mv", [fresh, App], 60_000) is { Code: 0 }) return;
        log.LogInformation("macOS didn't let the agent replace the app; using the installer");
        var work = MacSetup.InstallDirectory + "/app.pkg-files";
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work + "/scripts");
        Directory.CreateDirectory(work + "/root");
        try
        {
            Directory.Move(fresh, work + "/root/DeviceHaven.app");
            var script = work + "/scripts/preinstall";
            File.WriteAllText(script, $"#!/bin/sh\n/bin/rm -rf '{App}'\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, (UnixFileMode)Convert.ToInt32("755", 8));
            Must("/usr/bin/pkgbuild", "--analyze", "--root", work + "/root", work + "/parts.plist");
            // Always into the Applications folder, not wherever macOS last saw a copy.
            File.WriteAllText(work + "/parts.plist", Relocatable().Replace(File.ReadAllText(work + "/parts.plist"), "$1<false/>"));
            Must("/usr/bin/pkgbuild", "--root", work + "/root", "--component-plist", work + "/parts.plist", "--scripts", work + "/scripts",
                "--identifier", Label, "--version", "1", "--install-location", "/Applications", work + "/app.pkg");
            Must("/usr/sbin/installer", "-pkg", work + "/app.pkg", "-target", "/");
            LinuxFacts.Run("/usr/sbin/pkgutil", ["--forget", Label], 20_000);
        }
        finally { Directory.Delete(work, recursive: true); }

        static void Must(string program, params string[] args)
        {
            var (code, output, error) = LinuxFacts.Run(program, args, 300_000);
            if (code != 0) throw new InvalidOperationException($"{Path.GetFileName(program)}: {(error.Length > 0 ? error : output).Trim()}");
        }
    }

    [GeneratedRegex(@"(<key>BundleIsRelocatable</key>\s*)<true\s*/>")]
    private static partial Regex Relocatable();

    /// <summary>For taking the agent off the Mac.</summary>
    public static void RemoveApp()
    {
        if (MacFacts.ConsoleUser() is { } user) LinuxFacts.Run("/bin/launchctl", ["bootout", $"gui/{user.Uid}/{Label}"], 15_000);
        StopApp();
        LinuxFacts.Run("/bin/rm", ["-rf", App, LaunchAgent, SocketPath], 60_000);
        if (Directory.Exists(App)) Console.Error.WriteLine($"macOS didn't let it delete {App}: move it to the Bin yourself.");
    }

    // ---------- Answering it ----------

    [UnsupportedOSPlatform("windows")]
    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                File.Delete(SocketPath);
                using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
                // Anyone on the Mac may connect; who gets an answer is decided by who they are.
                const UnixFileMode all = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
                File.SetUnixFileMode(SocketPath, all);
                listener.Listen(8);
                while (true)
                {
                    var app = await listener.AcceptAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => AnswerAsync(app, ct), ct);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "The DeviceHaven app can't connect");
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task AnswerAsync(Socket app, CancellationToken ct)
    {
        try
        {
            await using var stream = new NetworkStream(app, ownsSocket: true);
            // Only the person at the screen: not somebody signed in over SSH, or in the background.
            if (PeerUser(app.Handle.ToInt32(), out var uid, out _) != 0 || MacFacts.ConsoleUser() is not { } user || uid != user.Uid) return;
            Volatile.Write(ref _lastAsked, Environment.TickCount64);
            await AnswerAsync(stream, user.Name, _requests.Handle, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { log.LogDebug(ex, "App request ignored"); }
    }

    /// <summary>One line with a request in, one line with the answer out.</summary>
    public static async Task AnswerAsync(Stream stream, string user, Func<TrayRequest?, string?, TrayReply> handle, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var buffer = new byte[MaxRequest];
        var length = 0;
        while (buffer.AsSpan(0, length).IndexOf((byte)'\n') < 0)
        {
            if (length == buffer.Length) return;
            var read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
            if (read == 0) return;
            length += read;
        }
        var request = JsonSerializer.Deserialize(buffer.AsSpan(0, buffer.AsSpan(0, length).IndexOf((byte)'\n')), TrayJson.Default.TrayRequest);
        var reply = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(handle(request, user), TrayJson.Default.TrayReply) + "\n");
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(reply, limit.Token).ConfigureAwait(false);
    }

    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int PeerUser(int socket, out uint uid, out uint gid);

    /// <summary>Started at sign-in without opening its window. Quitting it is fine: it's back at the next sign-in, or from the Applications folder.</summary>
    private const string Plist = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key><array><string>{App}/Contents/MacOS/DeviceHaven</string><string>--background</string></array>
          <key>LimitLoadToSessionType</key><string>Aqua</string>
          <key>RunAtLoad</key><true/>
          <key>ProcessType</key><string>Interactive</string>
          <key>AssociatedBundleIdentifiers</key><string>{Label}</string>
        </dict>
        </plist>

        """;
}
