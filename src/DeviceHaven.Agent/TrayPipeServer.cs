using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Answers the tray app over a local named pipe. Nothing on the network can
/// reach it. The tray can read status, ask for a restart, and ask for an app
/// from the self-service list (the server checks that request again).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayPipeServer(AgentStore store, ISystemActions system, ILogger<TrayPipeServer> log, CommandRunner? runner = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected, stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Tray connection failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>SYSTEM owns the pipe; signed-in users may connect to it. Nobody can connect from another PC.</summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(TrayPipe.Name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 65536, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null || line.Length > 4096) return;

            var request = JsonSerializer.Deserialize(line, TrayJson.Default.TrayRequest);
            string? user = null;
            try { user = pipe.GetImpersonationUserName(); } catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
            var reply = Handle(request, user);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, TrayJson.Default.TrayReply) + "\n");
            await pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException)
        {
            log.LogDebug(ex, "Tray request ignored");
        }
    }

    private readonly AppRequests _requests = new(store, system, log, runner);

    public TrayReply Handle(TrayRequest? request, string? user = null) => _requests.Handle(request, user);
}
