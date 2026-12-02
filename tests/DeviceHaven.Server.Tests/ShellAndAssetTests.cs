using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Live PowerShell and files sessions, and asset details.</summary>
public sealed class ShellAndAssetTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dh-shell-" + Guid.NewGuid().ToString("N"));

    public ShellAndAssetTests()
    {
        _admin = _factory.CreateAdminClient();
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(bool scriptsAllowed = true)
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "MOM-PC", "Windows 11 Home", "10.0.26200", "0.11.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var pc = new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
        await CheckInAsync(pc, new AgentCapabilities(scriptsAllowed, scriptsAllowed, true));
        return pc;
    }

    private async Task<CheckInResponse> CheckInAsync(Pc pc, AgentCapabilities? caps = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.11.0", DateTimeOffset.UtcNow, null, null, Capabilities: caps), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        return (await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
    }

    private async Task<WebSocket> ViewerAsync(Guid sessionId)
    {
        var ws = _factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Authorization = _admin.DefaultRequestHeaders.Authorization!.ToString();
        return await ws.ConnectAsync(new Uri($"wss://localhost/api/admin/remote/{sessionId}"), CancellationToken.None);
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveAsync(WebSocket socket, int seconds = 20)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var buffer = new byte[512 * 1024];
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

    /// <summary>Reads text messages until one matches (skipping the rest), and returns it.</summary>
    private static async Task<JsonElement> WaitForAsync(WebSocket socket, Func<JsonElement, bool> match, List<JsonElement>? seen = null)
    {
        for (var i = 0; i < 200; i++)
        {
            var (type, data) = await ReceiveAsync(socket);
            if (type == WebSocketMessageType.Close) throw new InvalidOperationException("closed: " + socket.CloseStatusDescription);
            if (type != WebSocketMessageType.Text) continue;
            var m = JsonDocument.Parse(data).RootElement.Clone();
            seen?.Add(m);
            if (match(m)) return m;
        }
        throw new InvalidOperationException("never came");
    }

    private static Task SendAsync(WebSocket socket, object message) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    private static string T(JsonElement m) => m.GetProperty("t").GetString()!;

    /// <summary>A stand-in for PowerShell on Linux; on Windows the real one is used.</summary>
    private sealed class FakeShell : IShellProcess
    {
        private string? _x;
        public event Action<string, bool>? Output;
        public event Action<string>? Ready;
        public event Action? Exited { add { } remove { } }
        public void Start() => Ready?.Invoke(@"C:\");
        public void Run(string text)
        {
            if (text.StartsWith("$x = ", StringComparison.Ordinal)) { _x = "42"; Output?.Invoke("answer 42", false); }
            else if (text == "$x") Output?.Invoke(_x ?? "", false);
            else if (text.Contains("Write-Error", StringComparison.Ordinal)) Output?.Invoke("Write-Error: boom", true);
            Ready?.Invoke(@"C:\");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task<(WebSocket Viewer, Task<CommandResult> Host)> OpenShellAsync(Pc pc)
    {
        var start = await _admin.PostAsync($"/api/admin/devices/{pc.DeviceId}/shell", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var sessionId = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
        var job = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.ShellStart);
        var payload = JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.ShellPayload)!;
        Assert.Equal(sessionId, payload.SessionId);

        var viewer = await ViewerAsync(sessionId);
        var host = new ShellHost(async (p, ct) =>
        {
            var ws = _factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = r =>
            {
                r.Headers.Authorization = $"Bearer {pc.Token}";
                r.Headers["X-Remote-Token"] = p.Token;
            };
            return await ws.ConnectAsync(new Uri($"wss://localhost/api/agent/remote/{p.SessionId}"), ct);
        }, () => OperatingSystem.IsWindows() ? new PowerShellProcess(NullLogger.Instance) : new FakeShell(), NullLogger.Instance);
        var run = host.RunAsync(job, payload, CancellationToken.None);
        await WaitForAsync(viewer, m => T(m) == "ready");
        return (viewer, run);
    }

    [Fact]
    public async Task PowerShell_keeps_its_variables_and_marks_errors()
    {
        var pc = await EnrollAsync();
        var (viewer, run) = await OpenShellAsync(pc);
        using (viewer)
        {
            var seen = new List<JsonElement>();
            await SendAsync(viewer, new { t = "cmd", s = "$x = 6*7; \"answer $x\"" });
            await WaitForAsync(viewer, m => T(m) == "ready", seen);
            Assert.Contains(seen, m => T(m) == "out" && m.GetProperty("s").GetString()!.Contains("answer 42", StringComparison.Ordinal));

            seen.Clear();
            await SendAsync(viewer, new { t = "cmd", s = "$x" });
            await WaitForAsync(viewer, m => T(m) == "ready", seen);
            Assert.Contains(seen, m => T(m) == "out" && m.GetProperty("s").GetString()!.Trim() == "42");

            seen.Clear();
            await SendAsync(viewer, new { t = "cmd", s = "Write-Error 'boom'; 'after'" });
            await WaitForAsync(viewer, m => T(m) == "ready", seen);
            Assert.Contains(seen, m => T(m) == "out" && m.GetProperty("err").GetBoolean() && m.GetProperty("s").GetString()!.Contains("boom", StringComparison.Ordinal));

            await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        Assert.True((await run.WaitAsync(TimeSpan.FromSeconds(20))).Success);

        var audit = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/audit?take=50");
        Assert.Contains(audit.EnumerateArray(), a => a.GetProperty("action").GetString() == "shell.command" && a.GetProperty("detail").GetString()!.Contains("6*7", StringComparison.Ordinal));
        Assert.Contains(audit.EnumerateArray(), a => a.GetProperty("action").GetString() == "shell.started");
    }

    [Fact]
    public async Task Files_can_be_listed_sent_fetched_renamed_and_deleted()
    {
        var pc = await EnrollAsync();
        var (viewer, run) = await OpenShellAsync(pc);
        using (viewer)
        {
            // Send a file in small pieces, as the console does.
            var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("DeviceHaven file test. ", 2000)));
            await SendAsync(viewer, new { t = "put", id = 1, path = _folder, name = "notes.txt", size = content.Length });
            for (var at = 0; at < content.Length; at += 5400)
                await SendAsync(viewer, new { t = "chunk", id = 1, d = Convert.ToBase64String(content, at, Math.Min(5400, content.Length - at)) });
            await SendAsync(viewer, new { t = "putend", id = 1 });
            await WaitForAsync(viewer, m => T(m) == "done" && m.GetProperty("id").GetInt32() == 1);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_folder, "notes.txt")));

            // A second upload with the same name is refused unless asked to replace it.
            await SendAsync(viewer, new { t = "put", id = 2, path = _folder, name = "notes.txt", size = 1 });
            Assert.Contains("already there", (await WaitForAsync(viewer, m => T(m) == "err" && m.GetProperty("id").GetInt32() == 2)).GetProperty("s").GetString(), StringComparison.Ordinal);

            await SendAsync(viewer, new { t = "mkdir", id = 3, path = Path.Combine(_folder, "Reports") });
            await WaitForAsync(viewer, m => T(m) == "done" && m.GetProperty("id").GetInt32() == 3);

            await SendAsync(viewer, new { t = "ls", id = 4, path = _folder });
            var list = await WaitForAsync(viewer, m => T(m) == "ls" && m.GetProperty("id").GetInt32() == 4);
            var entries = list.GetProperty("entries").EnumerateArray().ToList();
            Assert.Equal(["Reports", "notes.txt"], entries.Select(e => e.GetProperty("n").GetString()));
            Assert.True(entries[0].GetProperty("d").GetBoolean());
            Assert.Equal(content.Length, entries[1].GetProperty("s").GetInt64());

            // Fetch it back: a "file" message, binary pieces, then "fileend".
            await SendAsync(viewer, new { t = "get", id = 5, path = Path.Combine(_folder, "notes.txt") });
            await WaitForAsync(viewer, m => T(m) == "file" && m.GetProperty("id").GetInt32() == 5);
            using var received = new MemoryStream();
            while (true)
            {
                var (type, data) = await ReceiveAsync(viewer);
                if (type == WebSocketMessageType.Binary)
                {
                    Assert.Equal(ShellProtocol.FileChunk, data[0]);
                    Assert.Equal(5u, BitConverter.ToUInt32(data, 1));
                    received.Write(data, ShellProtocol.FileChunkHeader, data.Length - ShellProtocol.FileChunkHeader);
                    continue;
                }
                var m = JsonDocument.Parse(data).RootElement;
                if (T(m) == "fileend") break;
            }
            Assert.Equal(content, received.ToArray());

            await SendAsync(viewer, new { t = "ren", id = 6, path = Path.Combine(_folder, "notes.txt"), name = "old-notes.txt" });
            await WaitForAsync(viewer, m => T(m) == "done" && m.GetProperty("id").GetInt32() == 6);
            Assert.True(File.Exists(Path.Combine(_folder, "old-notes.txt")));

            await SendAsync(viewer, new { t = "ren", id = 7, path = Path.Combine(_folder, "old-notes.txt"), name = "..\\escape.txt" });
            await WaitForAsync(viewer, m => T(m) == "err" && m.GetProperty("id").GetInt32() == 7);

            await SendAsync(viewer, new { t = "del", id = 8, path = Path.Combine(_folder, "Reports") });
            await WaitForAsync(viewer, m => T(m) == "done" && m.GetProperty("id").GetInt32() == 8);
            Assert.False(Directory.Exists(Path.Combine(_folder, "Reports")));

            await SendAsync(viewer, new { t = "ls", id = 9, path = "relative\\path" });
            await WaitForAsync(viewer, m => T(m) == "err" && m.GetProperty("id").GetInt32() == 9);

            await SendAsync(viewer, new { t = "ls", id = 10, path = "" });
            var drives = await WaitForAsync(viewer, m => T(m) == "ls" && m.GetProperty("id").GetInt32() == 10);
            if (OperatingSystem.IsWindows()) Assert.NotEmpty(drives.GetProperty("entries").EnumerateArray());

            await viewer.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        var audit = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/audit?take=50");
        var actions = audit.EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("shell.file_uploaded", actions);
        Assert.Contains("shell.file_downloaded", actions);
        Assert.Contains("shell.renamed", actions);
        Assert.Contains("shell.deleted", actions);
        Assert.Contains("shell.folder_created", actions);
        Assert.DoesNotContain(audit.EnumerateArray(), a => (a.GetProperty("detail").GetString() ?? "").Contains("DeviceHaven file test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_PC_that_refuses_scripts_gets_no_shell()
    {
        var pc = await EnrollAsync(scriptsAllowed: false);
        var start = await _admin.PostAsync($"/api/admin/devices/{pc.DeviceId}/shell", null);
        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.ShellStart);
    }

    [Fact]
    public async Task Read_only_people_cant_open_a_shell_or_change_assets()
    {
        var pc = await EnrollAsync();
        using var viewer = _factory.CreateAdminClient("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/admin/devices/{pc.DeviceId}/shell", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/asset", new { assetTag = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/admin/devices/{pc.DeviceId}/asset")).StatusCode);
    }

    [Fact]
    public async Task Asset_details_are_saved_checked_listed_and_reported()
    {
        var pc = await EnrollAsync();
        var put = await _admin.PutAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/asset", new
        {
            assetTag = "  MH-0042 ", assignedTo = "Mom", location = "Kitchen", purchaseDate = "2024-03-15", purchasePrice = 899.99m,
            supplier = "Best Buy", warrantyEnds = "2027-03-15", notes = "Bought with the extended plan.", tags = new[] { "laptop", "Laptop", "family" },
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var saved = await put.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MH-0042", saved.GetProperty("assetTag").GetString());
        Assert.Equal(["laptop", "family"], saved.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("2027-03-15", saved.GetProperty("warrantyEnds").GetString());

        var all = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/assets");
        Assert.Equal("Mom", Assert.Single(all.EnumerateArray()).GetProperty("assignedTo").GetString());

        var bad = await _admin.PutAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/asset", new { purchaseDate = "2025-01-01", warrantyEnds = "2024-01-01" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var report = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/reports/assets");
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray()).EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Equal("MOM-PC", row[0]);
        Assert.Equal("MH-0042", row[1]);
        Assert.Equal("Covered", row[12]);

        // Clearing everything removes the details.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/asset", new { })).StatusCode);
        Assert.Empty((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/assets")).EnumerateArray());

        var audit = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/audit?take=20");
        var change = audit.EnumerateArray().First(a => a.GetProperty("action").GetString() == "asset.changed" && a.GetProperty("detail").GetString()!.Contains("asset tag", StringComparison.Ordinal));
        Assert.DoesNotContain("899", change.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}
