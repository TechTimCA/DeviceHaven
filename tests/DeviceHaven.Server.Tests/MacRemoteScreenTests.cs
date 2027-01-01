using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent.Mac;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>The agent's part of remote screen on a Mac: who has to say yes, and what gets through. The app itself is tried on a real Mac by build.yml.</summary>
public sealed class LinuxAgentMacScreenTests
{
    /// <summary>Two ends of a connection, like the one between the agent and the app.</summary>
    private static async Task<(NetworkStream Agent, NetworkStream App)> PairAsync()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
        return (new NetworkStream(client.Client, ownsSocket: true), new NetworkStream(await listener.AcceptSocketAsync(), ownsSocket: true));
    }

    private static Task SendAsync(Stream app, string json) => RemoteProtocol.WriteFrameAsync(app, RemoteProtocol.FrameText, Encoding.UTF8.GetBytes(json), CancellationToken.None);

    private static async Task<JsonElement> ReadAsync(Stream app)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var frame = await RemoteProtocol.ReadFrameAsync(app, limit.Token);
        return JsonDocument.Parse(frame!.Value.Data).RootElement;
    }

    /// <summary>Plays the app: says what macOS allows, answers when asked. Returns what the agent decided and which messages it sent.</summary>
    private static async Task<(string? Refused, List<string> Sent)> PrepareAsync(RemotePayload payload, string state, bool scriptsAllowed = true, bool? answer = true)
    {
        var (agent, app) = await PairAsync();
        await using var a = agent;
        await using var b = app;
        var sent = new List<string>();
        var player = Task.Run(async () =>
        {
            while (await RemoteProtocol.ReadFrameAsync(app, CancellationToken.None) is { } frame)
            {
                var m = JsonDocument.Parse(frame.Data).RootElement;
                var kind = m.GetProperty("t").GetString()!;
                sent.Add(kind);
                if (kind == "start") await SendAsync(app, state);
                if (kind == "ask" && answer is { } yes) await SendAsync(app, $$"""{"t":"answer","allow":{{(yes ? "true" : "false")}}}""");
            }
        });
        var refused = await MacRemoteScreen.PrepareAsync(agent, payload, scriptsAllowed, answer is null ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(20), CancellationToken.None);
        agent.Close();
        await player;
        return (refused, sent);
    }

    private static RemotePayload Payload(bool unattended = false, bool atSignIn = false) => new(Guid.NewGuid(), "token", "Sam", ViewOnly: false, unattended, atSignIn);
    private const string Ready = """{"t":"state","screen":true,"control":true,"locked":false}""";
    private const string LockedState = """{"t":"state","screen":true,"control":true,"locked":true}""";
    private const string NotYet = """{"t":"state","screen":false,"control":false,"locked":false}""";

    [Fact]
    public async Task The_person_at_the_mac_is_asked_and_their_answer_counts()
    {
        var (refused, sent) = await PrepareAsync(Payload(), Ready);
        Assert.Null(refused);
        Assert.Equal(["start", "ask"], sent);
        Assert.Contains("said no", (await PrepareAsync(Payload(), Ready, answer: false)).Refused, StringComparison.Ordinal);
        Assert.Contains("Nobody answered", (await PrepareAsync(Payload(), Ready, answer: null)).Refused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unattended_groups_connect_without_asking_but_a_locked_down_mac_always_asks()
    {
        Assert.Equal(["start"], (await PrepareAsync(Payload(unattended: true), Ready)).Sent);
        Assert.Equal(["start", "ask"], (await PrepareAsync(Payload(unattended: true), Ready, scriptsAllowed: false)).Sent);
    }

    [Fact]
    public async Task A_locked_mac_needs_the_groups_say_so()
    {
        Assert.Equal(MacRemoteScreen.Locked, (await PrepareAsync(Payload(), LockedState)).Refused);
        Assert.Null((await PrepareAsync(Payload(atSignIn: true), LockedState)).Refused);
        Assert.Equal(MacRemoteScreen.AsksOnly, (await PrepareAsync(Payload(unattended: true, atSignIn: true), LockedState, scriptsAllowed: false)).Refused);
    }

    [Fact]
    public async Task Without_macos_permission_the_steps_are_shown_at_the_mac()
    {
        var (refused, sent) = await PrepareAsync(Payload(unattended: true), NotYet);
        Assert.Equal(MacRemoteScreen.NotAllowed, refused);
        Assert.Equal(["start", "guide"], sent);
    }

    [Fact]
    public void Every_reason_fits_in_a_closing_message()
    {
        foreach (var reason in new[] { MacRemoteScreen.NobodySignedIn, MacRemoteScreen.NotStarted, MacRemoteScreen.NotAllowed, MacRemoteScreen.Locked, MacRemoteScreen.AsksOnly })
            Assert.True(reason.Length <= 120, reason);
    }

    [Fact]
    public async Task Messages_pass_both_ways_but_the_console_cant_play_the_agent()
    {
        var (agent, app) = await PairAsync();
        var (left, right) = await PairAsync();
        await using var app1 = app;
        using var agentSocket = WebSocket.CreateFromStream(left, new WebSocketCreationOptions { IsServer = true });
        using var console = WebSocket.CreateFromStream(right, new WebSocketCreationOptions());
        var relay = MacRemoteScreen.RelayAsync(agent, agentSocket, viewOnly: true, CancellationToken.None);

        var begin = await ReadAsync(app);
        Assert.Equal(("begin", true), (begin.GetProperty("t").GetString(), begin.GetProperty("viewOnly").GetBoolean()));
        foreach (var m in new[] { """{"t":"begin","viewOnly":false}""", """{"t":"ask"}""", """{"t":"guide"}""", """{"t":"start"}""", "nonsense", """{"t":"chat","s":"hi"}""" })
            await console.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Equal("chat", (await ReadAsync(app)).GetProperty("t").GetString());   // the first and only one to arrive

        var buffer = new byte[4096];
        var info = await console.ReceiveAsync(buffer, CancellationToken.None);
        Assert.Contains("\"extras\":true", Encoding.UTF8.GetString(buffer, 0, info.Count), StringComparison.Ordinal);
        await RemoteProtocol.WriteFrameAsync(app, RemoteProtocol.FrameBinary, new byte[] { 2, 1, 0, 0, 0, 0, 0 }, CancellationToken.None);
        var picture = await console.ReceiveAsync(buffer, CancellationToken.None);
        Assert.Equal((WebSocketMessageType.Binary, 7), (picture.MessageType, picture.Count));

        app.Close();   // the person clicked Stop
        await relay.WaitAsync(TimeSpan.FromSeconds(20));
        await agent.DisposeAsync();
    }

    [Fact]
    public async Task While_the_permission_window_is_open_the_agent_hears_what_was_allowed()
    {
        var (agent, app) = await PairAsync();
        await using var app1 = app;
        await MacScreenApp.Busy.WaitAsync();
        var changed = 0;
        MacScreenApp.StateChanged = () => changed++;
        try
        {
            var following = MacScreenApp.FollowGuideAsync(agent, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            await RemoteProtocol.WriteFrameAsync(app, RemoteProtocol.FrameText, Encoding.UTF8.GetBytes("""{"t":"state","screen":true,"control":false}"""), CancellationToken.None);
            for (var i = 0; i < 100 && (MacScreenApp.LastState?.Screen, MacScreenApp.LastState?.Control) != (true, false); i++) await Task.Delay(50);
            Assert.Equal((true, false), (MacScreenApp.LastState!.Screen, MacScreenApp.LastState.Control));
            MacScreenApp.EndGuide();   // somebody from IT connects: the window makes way
            await following.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal((1, 1), (changed, MacScreenApp.Busy.CurrentCount));
        }
        finally { MacScreenApp.StateChanged = null; }
    }

    [Fact]
    public void The_version_comes_from_the_apps_info_file()
    {
        Assert.Equal(12, MacScreenApp.VersionOf("<dict><key>CFBundleShortVersionString</key><string>3</string>\n  <key>CFBundleVersion</key><string>12</string></dict>"));
        Assert.Null(MacScreenApp.VersionOf("<dict/>"));
        Assert.Null(MacScreenApp.VersionOf(null));
    }

    /// <summary>
    /// A changed app only reaches Macs when its version goes up, and then everybody has to allow it again. After a
    /// change that's worth that: raise CFBundleVersion in Info.plist, then put the version and hash from this test in source.lock.
    /// </summary>
    [Fact]
    public void A_change_to_the_app_comes_with_a_new_version()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DeviceHaven.slnx"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "src", "DeviceHaven.MacScreen");
        var source = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => Path.GetExtension(f) is ".m" or ".h" or ".plist").OrderBy(Path.GetFileName, StringComparer.Ordinal))
            source.Append(Path.GetFileName(file)).Append('\n').Append(File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal));
        var version = MacScreenApp.VersionOf(File.ReadAllText(Path.Combine(folder, "Info.plist")))!.Value;
        var now = $"{version.ToString(CultureInfo.InvariantCulture)} {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToString())))}";
        Assert.Equal(File.ReadAllText(Path.Combine(folder, "source.lock")).Trim(), now);
    }
}
