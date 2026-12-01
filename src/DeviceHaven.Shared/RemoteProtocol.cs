using System.Buffers.Binary;

namespace DeviceHaven.Shared;

/// <summary>
/// Remote screen sessions. The picture and the clicks travel
///   tray app (in the user's session) ⇄ agent service (named pipe) ⇄ server (WebSocket) ⇄ console (WebSocket),
/// so the PC never opens a port and everything rides the pinned, encrypted agent connection.
/// </summary>
public static class RemoteProtocol
{
    /// <summary>Signalled by the agent when the tray should check for news (a remote request) at once.</summary>
    public const string TrayWakeEvent = @"Global\DeviceHaven.Tray.Wake";

    public static string PipeName(Guid sessionId) => $"DeviceHaven.Agent.Remote.{sessionId:N}";

    /// <summary>Added to the pipe name for the screen helper (SYSTEM, sees the sign-in screen and admin prompts).</summary>
    public const string ScreenPipeSuffix = ".screen";

    /// <summary>Binary message: one changed tile. [1][x:u16][y:u16][w:u16][h:u16] + raw-deflate BGRA pixels.</summary>
    public const byte TileMessage = 1;
    public const int TileHeaderBytes = 9;
    public const int TileSize = 64;

    public static void WriteTileHeader(Span<byte> header, int x, int y, int w, int h)
    {
        header[0] = TileMessage;
        BinaryPrimitives.WriteUInt16LittleEndian(header[1..], (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(header[3..], (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(header[5..], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(header[7..], (ushort)h);
    }

    // Pipe framing between the tray and the agent: [kind:u8][length:i32 LE][bytes]. Kind 1 = binary, 2 = text (JSON).
    public const byte FrameBinary = 1;
    public const byte FrameText = 2;
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    public static async Task WriteFrameAsync(Stream stream, byte kind, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var header = new byte[5];
        header[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), data.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one frame, or null at the end of the stream.</summary>
    public static async Task<(byte Kind, byte[] Data)?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        if (!await ReadExactlyOrEndAsync(stream, header, ct).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > MaxFrameBytes || header[0] is not (FrameBinary or FrameText))
            throw new InvalidDataException("Bad remote frame.");
        var data = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, data, ct).ConfigureAwait(false)) return null;
        return (header[0], data);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}

/// <summary>Sent to the agent as a command: start a remote session.</summary>
public sealed record RemotePayload(Guid SessionId, string Token, string Admin, bool ViewOnly, bool Unattended, bool AtSignIn = false);

/// <summary>Shown to the tray: someone wants to connect.</summary>
public sealed record TrayRemoteRequest(Guid SessionId, string Admin, bool ViewOnly, bool Unattended);
