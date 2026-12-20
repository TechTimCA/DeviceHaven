using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Server.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace DeviceHaven.Server.Tests;

/// <summary>
/// Runs the real server in memory with its own empty data folder.
/// Requests appear to come from the server itself unless a test sets
/// the X-Test-Remote-IP header.
/// </summary>
public sealed class TestServerFactory : WebApplicationFactory<Program>
{
    public const string RemoteIpHeader = "X-Test-Remote-IP";
    public const string LocalPortHeader = "X-Test-Local-Port";

    // The agents in these tests act as Windows PCs, whatever system runs the tests.
    static TestServerFactory() => DeviceHaven.Agent.AgentInfo.UpdateRuntime = null;

    public string DataDirectory { get; }
    private readonly bool _keepData;

    /// <summary>A fresh server, or (for restart tests) one on an existing data folder that is left in place afterwards.</summary>
    public TestServerFactory(string? dataDirectory = null, bool keepData = false, Action<IServiceCollection>? services = null)
    {
        DataDirectory = dataDirectory ?? Path.Combine(Path.GetTempPath(), "devicehaven-tests", Guid.NewGuid().ToString("N"));
        _keepData = keepData;
        _services = services;
    }
    private readonly Action<IServiceCollection>? _services;
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero));
    public FakeAlertSender Alerts { get; } = new();

    /// <summary>Where tests put a fake agent installer (empty means the server carries none).</summary>
    public string AgentPackageFolder => Path.Combine(DataDirectory, "agent-package");
    public string BootHelperFolder => Path.Combine(DataDirectory, "boot-helper");

    /// <summary>Records alerts instead of sending them.</summary>
    public sealed class FakeAlertSender : IAlertSender
    {
        public List<(string Kind, AlertMessage Alert)> Sent { get; } = [];
        public bool Fail { get; set; }

        public Task<(bool Ok, string Result)> SendAsync(string kind, Data.DestinationConfig config, AlertMessage alert, CancellationToken ct)
        {
            lock (Sent) Sent.Add((kind, alert));
            return Task.FromResult(Fail ? (false, "Refused: HTTP 404 Not Found") : (true, "Sent (204)"));
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(DataDirectory);
        builder.UseEnvironment("Testing");
        builder.UseSetting("DeviceHaven:DataDirectory", DataDirectory);
        builder.UseSetting("DeviceHaven:PublicUrl", "https://devicehaven.test:8443");
        builder.UseSetting("DeviceHaven:EnrollPerMinute", "1000");
        builder.UseSetting("DeviceHaven:LoginPerMinute", "1000");
        builder.UseSetting("DeviceHaven:AlertMonitor", "false");
        builder.UseSetting("DeviceHaven:VulnerabilityFeeds", "false");
        builder.UseSetting("DeviceHaven:UpdateChecks", "false");
        builder.UseSetting("DeviceHaven:AgentPackageFolder", AgentPackageFolder);
        builder.UseSetting("DeviceHaven:TftpPort", "0");                           // any free port: tests can't use 69
        builder.UseSetting("DeviceHaven:BootHttpPort", "0");                       // likewise for Windows PE over HTTP
        builder.UseSetting("DeviceHaven:BootHelperFolder", BootHelperFolder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<IStartupFilter, RemoteIpStartupFilter>();
            services.RemoveAll<IAlertSender>();
            services.AddSingleton<IAlertSender>(Alerts);
            _services?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (_keepData) return;
        try { Directory.Delete(DataDirectory, recursive: true); } catch (IOException) { }
    }

    private string? _adminKey;

    /// <summary>An HTTPS client signed in with an admin API key.</summary>
    public HttpClient CreateAdminClient(string role = "admin")
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var key = role == "admin"
            ? _adminKey ??= Services.GetRequiredService<Security.AuthService>().CreateApiKey("tests", role, "tests").Key
            : Services.GetRequiredService<Security.AuthService>().CreateApiKey("tests-" + role, role, "tests").Key;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>An HTTPS client with no credentials, keeping cookies like a browser.</summary>
    public HttpClient CreateBrowserClient()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true });
        client.DefaultRequestHeaders.Add(Endpoints.AuthEndpoints.CsrfHeader, "1");
        return client;
    }

    public async Task<string> CreateCodeAsync(int validHours = 24)
    {
        using var client = CreateAdminClient();
        var response = await client.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<EnrollmentCodeResponse>();
        return body!.Code;
    }

    private sealed class RemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress =
                    context.Request.Headers.TryGetValue(RemoteIpHeader, out var ip) ? IPAddress.Parse(ip!) : IPAddress.Loopback;
                context.Connection.LocalPort = context.Request.Headers.TryGetValue(LocalPortHeader, out var port) ? int.Parse(port!, System.Globalization.CultureInfo.InvariantCulture) : 8443;
                await nextMiddleware();
            });
            next(app);
        };
    }
}
