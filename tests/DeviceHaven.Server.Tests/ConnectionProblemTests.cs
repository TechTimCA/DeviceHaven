using System.Net;
using System.Net.Sockets;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>A PC that can't check in says why, in words someone can act on.</summary>
public sealed class ConnectionProblemTests
{
    [Fact]
    public void A_name_only_the_home_network_knows_is_explained()
    {
        var error = new HttpRequestException("No such host is known. (devicehaven:8443)", new SocketException((int)SocketError.HostNotFound));
        var text = ConnectionProblems.Describe(error, "https://devicehaven:8443");
        Assert.Contains("\"devicehaven\"", text);
        Assert.Contains("IP address", text);
    }

    [Fact]
    public void Other_failures_get_their_own_explanation()
    {
        Assert.Contains("Nothing answers at 192.168.6.225:8443",
            ConnectionProblems.Describe(new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused)), "https://192.168.6.225:8443"));
        Assert.Contains("didn't accept this PC",
            ConnectionProblems.Describe(new HttpRequestException("x", null, HttpStatusCode.Unauthorized), "https://192.168.6.225:8443"));
        Assert.Contains("certificate", ConnectionProblems.Describe(new HttpRequestException("x", new System.Security.Authentication.AuthenticationException()), null));
    }
}
