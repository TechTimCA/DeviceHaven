using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Tests;

/// <summary>Real visitor addresses behind trusted proxies, and network settings changed from the console.</summary>
public sealed class NetworkSettingsTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    public void Dispose() => _factory.Dispose();

    private static AccessGate Gate(string? console = null, string? proxies = null) =>
        new(Options.Create(new ServerOptions { ConsoleNetworks = console, TrustedProxies = proxies }), TimeProvider.System, NullLogger<AccessGate>.Instance);

    private static DefaultHttpContext Request(string peer, string? forwardedFor)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor is not null) http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        return http;
    }

    [Fact]
    public void A_trusted_proxy_passes_on_the_visitors_real_address()
    {
        var gate = Gate(proxies: "192.168.6.119, 192.168.6.15");
        var http = Request("192.168.6.119", "203.0.113.9");
        gate.UseRealAddress(http);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), http.Connection.RemoteIpAddress);
        Assert.False(gate.ConsoleAllowedFrom(http.Connection.RemoteIpAddress));   // an internet visitor isn't "at home"

        // Two proxies in a row (Cloudflare tunnel, then Nginx): the first address that isn't a proxy.
        http = Request("192.168.6.119", "203.0.113.9, 192.168.6.15");
        gate.UseRealAddress(http);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), http.Connection.RemoteIpAddress);

        // A visitor can't pretend: whatever they put first, the address the proxy added wins.
        http = Request("192.168.6.119", "192.168.6.50, 198.51.100.7");
        gate.UseRealAddress(http);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), http.Connection.RemoteIpAddress);
    }

    [Fact]
    public void The_header_is_ignored_from_anyone_not_trusted_and_their_address_is_suggested()
    {
        var gate = Gate();
        var http = Request("192.168.6.119", "203.0.113.9");
        gate.UseRealAddress(http);
        Assert.Equal(IPAddress.Parse("192.168.6.119"), http.Connection.RemoteIpAddress);
        Assert.Equal(["192.168.6.119"], gate.UntrustedProxiesSeen());

        gate.Reload(null, "192.168.6.119");
        Assert.Empty(gate.UntrustedProxiesSeen());
        http = Request("10.9.9.9", "192.168.6.1");     // someone on the LAN faking a header: not a proxy, ignored
        gate.UseRealAddress(http);
        Assert.Equal(IPAddress.Parse("10.9.9.9"), http.Connection.RemoteIpAddress);
    }

    [Fact]
    public async Task Network_settings_are_saved_applied_and_checked()
    {
        using var admin = _factory.CreateAdminClient();
        var bad = await admin.PutAsJsonAsync("/api/admin/server/network", new { trustedProxies = "not-an-ip" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await admin.PutAsJsonAsync("/api/admin/server/network",
            new { homeUrl = "https://192.168.6.225:8443", consoleNetworks = "any", trustedProxies = "192.168.6.119" });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());

        var options = _factory.Services.GetRequiredService<IOptions<ServerOptions>>().Value;
        Assert.Equal("https://192.168.6.225:8443", options.ResolvePublicUrl());
        Assert.True(_factory.Services.GetRequiredService<AccessGate>().ConsoleAllowedFrom(IPAddress.Parse("203.0.113.9")));

        var n = await admin.GetFromJsonAsync<JsonElement>("/api/admin/server/network");
        Assert.Equal("192.168.6.119", n.GetProperty("trustedProxies").GetString());
        Assert.Equal(JsonValueKind.Null, n.GetProperty("homeWarning").ValueKind);

        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/server/network", new { consoleNetworks = "any" })).StatusCode);
    }

    [Fact]
    public void A_bare_name_gets_a_warning()
    {
        Assert.NotNull(NetworkConfig.AddressWarning("https://devicehaven:8443"));
        Assert.Null(NetworkConfig.AddressWarning("https://192.168.6.225:8443"));
        Assert.Null(NetworkConfig.AddressWarning("https://devicehaven.masonlab.dev:8444"));
    }
}
