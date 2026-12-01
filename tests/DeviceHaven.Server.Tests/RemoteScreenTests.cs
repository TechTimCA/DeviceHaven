using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>Remote screen sessions: who may start and join them, and what the relay lets through.</summary>
public sealed class RemoteScreenTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public RemoteScreenTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(string host = "MOM-PC")
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Home", "10.0.26200", "0.6.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        return new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
    }

    /// <summary>Checks in as the PC and returns the remote.start job it was sent.</summary>
    private async Task<RemotePayload> TakeRemoteJobAsync(Pc pc)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.6.0", DateTimeOffset.UtcNow, null, null), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        var response = await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse);
        var job = Assert.Single(response!.Commands, c => c.Kind == CommandKinds.RemoteStart);
        return JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.RemotePayload)!;
    }

    private async Task<WebSocket> ViewerAsync(Guid sessionId)
    {
        var ws = _factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Authorization = _admin.DefaultRequestHeaders.Authorization!.ToString();
        return await ws.ConnectAsync(new Uri($"wss://localhost/api/admin/remote/{sessionId}"), CancellationToken.None);
    }

    private async Task<WebSocket> PcSocketAsync(Pc pc, RemotePayload job, string? token = null)
    {
        var ws = _factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r =>
        {
            r.Headers.Authorization = $"Bearer {pc.Token}";
            r.Headers["X-Remote-Token"] = token ?? job.Token;
        };
        return await ws.ConnectAsync(new Uri($"wss://localhost/api/agent/remote/{job.SessionId}"), CancellationToken.None);
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveAsync(WebSocket socket, int seconds = 5)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await socket.ReceiveAsync(buffer, timeout.Token);
            message.Write(buffer, 0, r.Count);
        }
        while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
        return (r.MessageType, message.ToArray());
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var (type, data) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Text, type);
        return Encoding.UTF8.GetString(data);
    }

    private static Task SendTextAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    [Fact]
    public async Task Picture_flows_to_the_console_and_clicks_flow_to_the_pc()
    {
        var pc = await EnrollAsync();
        var start = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { viewOnly = false });
        var sessionId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var job = await TakeRemoteJobAsync(pc);
        Assert.Equal((sessionId, false, false), (job.SessionId, job.ViewOnly, job.Unattended));

        using var viewer = await ViewerAsync(sessionId);
        Assert.Contains("Waiting for the person", await ReceiveTextAsync(viewer), StringComparison.Ordinal);
        using var screen = await PcSocketAsync(pc, job);
        Assert.Contains("Connected", await ReceiveTextAsync(viewer), StringComparison.Ordinal);

        var tile = new byte[] { RemoteProtocol.TileMessage, 0, 0, 0, 0, 1, 0, 1, 0, 0x63, 0x60, 0, 0 };
        await screen.SendAsync(tile, WebSocketMessageType.Binary, true, CancellationToken.None);
        var (type, data) = await ReceiveAsync(viewer);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(tile, data);

        await SendTextAsync(viewer, """{"t":"m","x":10,"y":20}""");
        Assert.Equal("""{"t":"m","x":10,"y":20}""", await ReceiveTextAsync(screen));

        await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, (await ReceiveAsync(screen)).Type);
        for (var i = 0; i < 50 && !(await _admin.GetStringAsync("/api/admin/audit")).Contains("remote.ended", StringComparison.Ordinal); i++) await Task.Delay(50);
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("remote.started", audit, StringComparison.Ordinal);
        Assert.Contains("remote.ended", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task View_only_sessions_pass_chat_and_monitor_changes_but_never_clicks_keys_files_or_clipboard()
    {
        var pc = await EnrollAsync();
        var start = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { viewOnly = true });
        var sessionId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var job = await TakeRemoteJobAsync(pc);
        using var viewer = await ViewerAsync(sessionId);
        await ReceiveTextAsync(viewer);
        using var screen = await PcSocketAsync(pc, job);
        await ReceiveTextAsync(viewer);

        await SendTextAsync(viewer, """{"t":"k","c":"KeyA","d":true}""");
        await viewer.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        await SendTextAsync(viewer, """{"t":"clipget"}""");
        await SendTextAsync(viewer, """{"t":"file","id":"f1","name":"a.exe","size":10}""");
        await SendTextAsync(viewer, """not json""");
        await SendTextAsync(viewer, """{"t":"chat","s":"Hi Mom, it's Tim"}""");
        Assert.Equal("""{"t":"chat","s":"Hi Mom, it's Tim"}""", await ReceiveTextAsync(screen));   // the key, bytes, clipboard and file were dropped
        await SendTextAsync(viewer, """{"t":"monitor","i":1}""");
        Assert.Equal("""{"t":"monitor","i":1}""", await ReceiveTextAsync(screen));               // watching another monitor is fine
        Assert.DoesNotContain("remote.file_sent", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_and_clipboard_use_go_in_the_audit_log()
    {
        var pc = await EnrollAsync();
        var start = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { });
        var sessionId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var job = await TakeRemoteJobAsync(pc);
        using var viewer = await ViewerAsync(sessionId);
        await ReceiveTextAsync(viewer);
        using var screen = await PcSocketAsync(pc, job);
        await ReceiveTextAsync(viewer);

        await SendTextAsync(viewer, """{"t":"file","id":"f1","name":"printer-setup.pdf","size":48213}""");
        Assert.Contains("printer-setup.pdf", await ReceiveTextAsync(screen), StringComparison.Ordinal);
        await SendTextAsync(viewer, """{"t":"clipget"}""");
        await ReceiveTextAsync(screen);
        await screen.SendAsync("""{"t":"chat","s":"Thanks!"}"""u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Equal("""{"t":"chat","s":"Thanks!"}""", await ReceiveTextAsync(viewer));   // replies from the PC reach the console

        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("remote.file_sent", audit, StringComparison.Ordinal);
        Assert.Contains("printer-setup.pdf (48,213 bytes)", audit, StringComparison.Ordinal);
        Assert.Contains("remote.clipboard_read", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_right_pc_with_the_session_token_can_join()
    {
        var pc = await EnrollAsync();
        var other = await EnrollAsync("NEIGHBOUR-PC");
        var start = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { });
        var job = await TakeRemoteJobAsync(pc);

        await Assert.ThrowsAnyAsync<Exception>(() => PcSocketAsync(pc, job, token: new string('0', 64)));
        await Assert.ThrowsAnyAsync<Exception>(() => PcSocketAsync(other, job));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
    }

    [Fact]
    public async Task A_refusal_at_the_pc_reaches_the_console_at_once()
    {
        var pc = await EnrollAsync();
        var start = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { });
        var sessionId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var job = await TakeRemoteJobAsync(pc);
        using var viewer = await ViewerAsync(sessionId);
        await ReceiveTextAsync(viewer);

        using var refuse = new HttpRequestMessage(HttpMethod.Post, $"/api/agent/remote/{sessionId}/refuse") { Content = JsonContent.Create(new { reason = "The person at the PC said no." }) };
        refuse.Headers.Authorization = new("Bearer", pc.Token);
        refuse.Headers.Add("X-Remote-Token", job.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.SendAsync(refuse)).StatusCode);

        var closed = await ReceiveAsync(viewer);
        Assert.Equal(WebSocketMessageType.Close, closed.Type);
        Assert.Equal("The person at the PC said no.", viewer.CloseStatusDescription);
        Assert.Contains("remote.refused", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unattended_groups_skip_the_question_and_viewers_cant_start_sessions()
    {
        var pc = await EnrollAsync();
        await _admin.PutAsJsonAsync("/api/admin/groups/1", new { policy = new { remoteUnattended = true } });
        await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { });
        Assert.True((await TakeRemoteJobAsync(pc)).Unattended);

        using var viewerRole = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerRole.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/remote", new { })).StatusCode);
    }

    [Fact]
    public async Task A_page_on_another_site_cant_open_a_session_with_your_sign_in()
    {
        var pc = await EnrollAsync();
        var auth = _factory.Services.GetRequiredService<AuthService>();
        var userId = auth.CreateUser("tim", "a long test password 123", Roles.Admin)!.Value;
        var cookie = $"{Endpoints.AuthEndpoints.SessionCookie}={auth.CreateSession(userId, SessionStage.Complete, "127.0.0.1")}";

        using var ask = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/devices/{pc.DeviceId}/remote") { Content = JsonContent.Create(new { }) };
        ask.Headers.Add("Cookie", cookie);
        ask.Headers.Add(Endpoints.AuthEndpoints.CsrfHeader, "1");
        using var browser = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var started = await browser.SendAsync(ask);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var sessionId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var url = new Uri($"wss://localhost/api/admin/remote/{sessionId}");

        var evil = _factory.Server.CreateWebSocketClient();
        evil.ConfigureRequest = r => { r.Headers.Cookie = cookie; r.Headers.Origin = "https://evil.example"; };
        await Assert.ThrowsAnyAsync<Exception>(() => evil.ConnectAsync(url, CancellationToken.None));

        var console = _factory.Server.CreateWebSocketClient();
        console.ConfigureRequest = r => { r.Headers.Cookie = cookie; r.Headers.Origin = "https://localhost"; };
        using var viewer = await console.ConnectAsync(url, CancellationToken.None);
        Assert.Equal(WebSocketState.Open, viewer.State);
    }
}
