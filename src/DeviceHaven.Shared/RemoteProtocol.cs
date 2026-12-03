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

    /// <summary>
    /// Version 2 (consoles that send {"t":"caps","v":2}): everything that changed in one capture, in one message,
    /// so the console draws it at once and says when it's done ({"t":"ack","f":frame}). The PC keeps only a few
    /// batches waiting for an answer, so a slow connection gets fewer pictures instead of a growing delay.
    ///   [2][frame:u32][count:u16] then count × ([x:u16][y:u16][w:u16][h:u16][encoding:u8][length:u32] + data)
    /// Encodings: <see cref="Lossless"/> raw-deflate RGBA (exact pixels), <see cref="Jpeg"/> a JPEG of the area.
    /// The pointer isn't drawn into the picture: {"t":"cur","x","y","s":css cursor or "none"} says where it is.
    /// </summary>
    public const byte BatchMessage = 2;
    public const int BatchHeaderBytes = 7;
    public const int RectHeaderBytes = 13;
    public const byte Lossless = 0;
    public const byte Jpeg = 1;

    /// <summary>Batches the PC sends before it waits for the console to catch up.</summary>
    public const int BatchesInFlight = 3;

    public static void WriteBatchHeader(Span<byte> header, uint frame, int count)
    {
        header[0] = BatchMessage;
        BinaryPrimitives.WriteUInt32LittleEndian(header[1..], frame);
        BinaryPrimitives.WriteUInt16LittleEndian(header[5..], (ushort)count);
    }

    public static void WriteRectHeader(Span<byte> header, int x, int y, int w, int h, byte encoding, int length)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)h);
        header[8] = encoding;
        BinaryPrimitives.WriteInt32LittleEndian(header[9..], length);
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

/// <summary>
/// Live PowerShell and files. The agent's own service runs these (as SYSTEM, like scripts), so there's no
/// tray app and no picture: small JSON text messages both ways, and file contents from the PC as binary
/// <see cref="ShellProtocol.FileChunk"/> messages. Console → PC:
///   cmd {s}               run text in the PowerShell (variables and the folder carry over)
///   stop                  stop what's running (starts a fresh PowerShell)
///   ls {id, path}         list a folder; an empty path lists the drives
///   get {id, path}        send a file to the console; cancel {id} stops it
///   put {id, path, name, size, overwrite} then chunk {id, d: base64}… then putend {id}
///   mkdir {id, path}, del {id, path}, ren {id, path, name}
/// PC → console: out {s, err}, ready {cwd}, ls {id, path, entries[n, d, s, m], error}, file {id, name, size},
///   fileend {id}, done {id}, err {id, s}.
/// </summary>
public static class ShellProtocol
{
    /// <summary>Binary message from the PC: [2][id:u32 LE] + part of a file.</summary>
    public const byte FileChunk = 2;
    public const int FileChunkHeader = 5;
    public const int ChunkBytes = 256 * 1024;
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxEntries = 5000;
}

/// <summary>Sent to the agent as a command: open a live PowerShell and files session.</summary>
public sealed record ShellPayload(Guid SessionId, string Token, string Admin);

/// <summary>Sent to the agent as a command: start a remote session.</summary>
public sealed record RemotePayload(Guid SessionId, string Token, string Admin, bool ViewOnly, bool Unattended, bool AtSignIn = false);

/// <summary>Shown to the tray: someone wants to connect.</summary>
public sealed record TrayRemoteRequest(Guid SessionId, string Admin, bool ViewOnly, bool Unattended);
