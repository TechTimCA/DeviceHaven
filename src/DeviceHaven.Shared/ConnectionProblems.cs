using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace DeviceHaven.Shared;

/// <summary>Turns a failed check-in into one sentence the person at the PC (or the admin on the phone) can act on.</summary>
public static class ConnectionProblems
{
    public static string Describe(Exception error, string? serverUrl)
    {
        var host = Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) ? uri.Host : "the server";
        var where = uri is null ? "the server" : $"{uri.Host}:{uri.Port}";
        for (var e = error; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return $"This PC can't find the server name \"{host}\". The server's address may only work on your home network; ask your admin to set its IP address.";
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return $"Nothing answers at {where}. The DeviceHaven server may be stopped, or that port isn't open.";
                case SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown }:
                    return $"{where} can't be reached from this PC. Check its internet or VPN connection.";
                case AuthenticationException:
                    return "The server's certificate isn't the one this PC trusts, so it won't connect. Re-install the agent with a fresh code if the server was replaced.";
                case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                    return "The server didn't accept this PC. Its enrolment code may have expired or been used up, or the PC was removed; re-install the agent with a new code.";
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                    return "The server is limiting requests from this address. It will try again shortly.";
                case TaskCanceledException or TimeoutException:
                    return $"{where} took too long to answer. Check this PC's connection.";
            }
        }
        var message = error.Message;
        return message.Length > 200 ? message[..200] + "…" : message;
    }
}
