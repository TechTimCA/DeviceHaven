using System.Net;

namespace DeviceHaven.Server.Tests;

/// <summary>With no address set, PCs are told the server's IP address, not a computer name only the home DNS knows.</summary>
public sealed class ServerAddressDefaultTests
{
    [Fact]
    public void An_unset_address_uses_the_servers_own_ip()
    {
        var url = new Uri(new ServerOptions { PublicUrl = "", Port = 8443 }.ResolvePublicUrl());
        Assert.Equal(8443, url.Port);
        if (ServerOptions.LocalAddress() is { } ip) Assert.True(IPAddress.TryParse(url.Host, out _), $"Expected an IP address, got {url.Host}");
        else Assert.Equal(Environment.MachineName.ToLowerInvariant(), url.Host);
    }

    [Fact]
    public void A_set_address_is_used_as_it_is()
    {
        Assert.Equal("https://192.168.1.225:8443", new ServerOptions { PublicUrl = "https://192.168.1.225:8443/" }.ResolvePublicUrl());
    }
}
