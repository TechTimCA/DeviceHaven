using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeviceHaven.Agent;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>
/// PCs reporting in over the internet: the agents-only port, the console kept
/// to your own networks, blocking token guessers, and agents that roam
/// between the home and internet addresses.
/// </summary>
public sealed class InternetAccessTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string PublicIp = "203.0.113.9";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public InternetAccessTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? fromIp = null, int? port = null,
        HttpContent? content = null, string? bearer = null)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        if (fromIp is not null) message.Headers.Add(TestServerFactory.RemoteIpHeader, fromIp);
        if (port is not null) message.Headers.Add(TestServerFactory.LocalPortHeader, port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (bearer is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        return await client.SendAsync(message);
    }

    private static JsonContent CheckIn() =>
        JsonContent.Create(new CheckInRequest("0.4.0", DateTimeOffset.UtcNow, null, null), ProtocolJson.Default.CheckInRequest);

    [Theory]
    [InlineData("192.168.1.20/24", "192.168.1.200", true)]
    [InlineData("192.168.1.0/24", "192.168.2.1", false)]
    [InlineData("100.64.0.0/10", "100.114.23.45", true)]
    [InlineData("100.64.0.0/10", "100.128.0.1", false)]
    [InlineData("fc00::/7", "fd12:3456::1", true)]
    [InlineData("10.0.0.0/8", "::ffff:10.0.0.82", true)]
    public void Address_ranges_match_correctly(string range, string ip, bool expected)
    {
        Assert.True(IpRange.TryParse(range, out var r));
        Assert.Equal(expected, r!.Contains(IPAddress.Parse(ip)));
    }

    [Fact]
    public async Task The_internet_port_only_answers_agents()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/", PublicIp, 8444)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/index.html", PublicIp, 8444)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/api/auth/status", PublicIp, 8444)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/api/auth/login", PublicIp, 8444,
            JsonContent.Create(new { username = "tim", password = "x" }))).StatusCode);
        // Even from inside the house, the agent port never shows the console.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/api/admin/devices", "192.168.1.20", 8444)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/health", PublicIp, 8444)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/agent/checkin", PublicIp, 8444, CheckIn(), "bad.token")).StatusCode);
    }

    [Fact]
    public async Task The_console_only_opens_from_your_own_networks()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/", PublicIp)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/auth/status", PublicIp)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/auth/status", "192.168.1.20")).StatusCode);   // home LAN
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/auth/status", "100.101.5.7")).StatusCode);    // Tailscale
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/auth/status", "192.168.2.3")).StatusCode);    // WireGuard on the UDM

        // Agents may still check in on the console port from anywhere.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/agent/checkin", PublicIp, null, CheckIn(), "bad.token")).StatusCode);
    }

    [Fact]
    public async Task Addresses_that_keep_guessing_device_tokens_are_blocked()
    {
        for (var i = 0; i < 30; i++)
            await SendAsync(HttpMethod.Post, "/api/agent/checkin", PublicIp, 8444, CheckIn(), $"{Guid.NewGuid():N}.guess");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(HttpMethod.Post, "/api/agent/checkin", PublicIp, 8444, CheckIn(), "x.y")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(HttpMethod.Get, "/api/health", PublicIp, 8444)).StatusCode);
        // Someone else is unaffected, and the block lifts after an hour.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/health", "198.51.100.4", 8444)).StatusCode);
        _factory.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/health", PublicIp, 8444)).StatusCode);
    }

    [Fact]
    public async Task The_internet_address_reaches_agents_and_install_commands()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/server/internet-address", new { url = "http://devicehaven.example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/server/internet-address", new { url = "https://devicehaven.example.com/path?x=1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/server/internet-address", new { url = "devicehaven.example.com:8444" })).StatusCode);

        var code = await (await _admin.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 })).Content.ReadFromJsonAsync<EnrollmentCodeResponse>();
        Assert.Equal("https://devicehaven.example.com:8444", code!.InternetUrl);
        Assert.Contains("SERVERURL=\"https://devicehaven.example.com:8444\"", code.InternetInstallCommand, StringComparison.Ordinal);

        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code.Code, "MOM-PC", "Windows 11 Home", "10.0.26200", "0.4.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var checkin = await (await SendAsync(HttpMethod.Post, "/api/agent/checkin", PublicIp, 8444, CheckIn(), enrolled!.DeviceToken))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse);
        Assert.Equal(["https://devicehaven.test:8443", "https://devicehaven.example.com:8444"], checkin!.Settings.ServerUrls);
    }

    [Fact]
    public async Task A_laptop_switches_to_the_internet_address_when_home_is_out_of_reach()
    {
        await _admin.PutAsJsonAsync("/api/admin/server/internet-address", new { url = "https://devicehaven.example.com:8444" });
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var awayFromHome = false;
        var reached = new List<string>();
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance, c =>
        {
            if (awayFromHome && c.ServerUrl!.Contains("devicehaven.test", StringComparison.Ordinal))
                return new ServerClient(c.ServerUrl!, c.Fingerprint!, new Unreachable());
            reached.Add(c.ServerUrl!);
            return new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler());
        }, null, null, new UpdatesAndCommandsTests.FakeSystem());

        await worker.RunOnceAsync(CancellationToken.None);   // at home: enrol and learn both addresses
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal("https://devicehaven.test:8443", store.ReadState().ActiveServerUrl);

        awayFromHome = true;                                  // at the coffee shop
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal("https://devicehaven.example.com:8444", store.ReadState().ActiveServerUrl);
        Assert.Contains("https://devicehaven.example.com:8444", reached);
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("No route to host");
    }

    [Fact]
    public async Task First_admin_can_be_created_from_another_pc_with_the_setup_code()
    {
        var code = _factory.Services.GetRequiredService<Security.SetupCode>().Get();
        JsonContent Body(string? setupCode) => JsonContent.Create(new { username = "tim", password = "Correct-Horse-Battery-9", setupCode });

        async Task<HttpResponseMessage> Setup(string? setupCode)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup") { Content = Body(setupCode) };
            message.Headers.Add(TestServerFactory.RemoteIpHeader, "192.168.1.20");
            message.Headers.Add(AuthEndpoints.CsrfHeader, "1");
            using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            return await client.SendAsync(message);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Setup(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Setup("AAAA-BBBB-CCCC-DDDD")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Setup(code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Setup(code)).StatusCode);   // only ever once
    }
}
