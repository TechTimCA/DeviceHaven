using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Mac;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>The DeviceHaven app on a Mac: what it may ask the agent, and what it's told. The app itself is checked on a Mac by the build.</summary>
public sealed class LinuxAgentMacAppTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dh-macapp").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static async Task<string> AskAsync(string sent, Func<TrayRequest?, string?, TrayReply> handle)
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var app = new TcpClient();
        await app.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
        var stream = app.GetStream();
        var agent = await listener.AcceptTcpClientAsync();
        var answering = Task.Run(async () =>
        {
            using (agent) await MacAppServer.AnswerAsync(agent.GetStream(), "sam", handle, CancellationToken.None);
        });
        await stream.WriteAsync(Encoding.UTF8.GetBytes(sent));
        try { app.Client.Shutdown(SocketShutdown.Send); } catch (Exception ex) when (ex is SocketException or InvalidOperationException) { }   // it hung up already
        using var reader = new StreamReader(stream);
        string text;
        try { text = await reader.ReadToEndAsync(); } catch (IOException) { text = ""; }
        try { await answering; } catch (JsonException) { }
        return text;
    }

    [Fact]
    public async Task The_app_asks_with_one_line_and_gets_one_line_back()
    {
        string? who = null;
        TrayRequest? asked = null;
        TrayReply Handle(TrayRequest? r, string? user) { (asked, who) = (r, user); return new TrayReply(true, "ok", null); }

        var answer = await AskAsync("""{"action":"installApp","appId":"cask.keka"}""" + "\n", Handle);
        Assert.Equal("""{"ok":true,"message":"ok","status":null}""" + "\n", answer);
        Assert.Equal(("installApp", "cask.keka", "sam"), (asked!.Action, asked.AppId, who));   // who it is comes from macOS, not from the app

        asked = null;
        Assert.Equal("", await AskAsync("nonsense\n", Handle));
        Assert.Equal("", await AskAsync("""{"action":"status"}""", Handle));        // no end of line
        Assert.Equal("", await AskAsync(new string('x', 5000), Handle));            // too long
        Assert.Null(asked);
    }

    [Fact]
    public void Only_a_mac_offers_the_steps_for_remote_help()
    {
        var store = new AgentStore(_folder);
        var pc = new AppRequests(store, new UpdatesAndCommandsTests.FakeSystem(), NullLogger.Instance);
        Assert.False(pc.Handle(new TrayRequest(TrayActions.SetUpRemote)).Ok);
        Assert.Null(pc.Handle(new TrayRequest(TrayActions.Status)).Status!.Remote);

        var opened = 0;
        var mac = new AppRequests(store, new UpdatesAndCommandsTests.FakeSystem(), NullLogger.Instance, null, () => { opened++; return "Follow the steps"; }, () => new RemoteHelp(true, false));
        var reply = mac.Handle(new TrayRequest(TrayActions.SetUpRemote), "sam");
        Assert.Equal((true, "Follow the steps", 1), (reply.Ok, reply.Message, opened));
        Assert.Equal(new RemoteHelp(true, false), reply.Status!.Remote);
    }

    [Fact]
    public void Waiting_updates_say_which_ones_need_the_person()
    {
        var found = new UpdateReport([new AppUpdate("cask.slack", "Slack", "4.40", "4.49", "homebrew")], [], DateTimeOffset.UtcNow, false,
            Mac: [new("Safari26.2-26.2", "Safari", "26.2", 1, false, false), new("macOS Tahoe 26.2-25C56", "macOS Tahoe 26.2", "26.2", 1, true, false),
                new("macOS Golden Gate 27.1-26B80", "macOS Golden Gate 27.1", "27.1", 1, true, true)]);
        Assert.Equal([new("Safari", "26.2"), new("macOS Tahoe 26.2", null, true), new("Slack", "4.49")], AppRequests.MacUpdates(found));
        Assert.Empty(AppRequests.MacUpdates(null));
    }
}
