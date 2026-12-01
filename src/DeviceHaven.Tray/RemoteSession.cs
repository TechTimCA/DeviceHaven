using System.IO.Compression;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;
using static DeviceHaven.Tray.Native;

namespace DeviceHaven.Tray;

/// <summary>
/// The person at the PC said yes: capture this screen, send only the parts
/// that changed, and (unless it's view-only) apply the admin's mouse and
/// keyboard. Runs on its own threads; ends when either side closes or the
/// person presses End on the banner.
/// </summary>
internal sealed unsafe class RemoteSession
{
    private const int FrameMs = 120;
    private readonly Guid _sessionId;
    private readonly Action<string, string> _notify;   // chat and status messages shown by the tray (UI thread)
    private readonly Action _ended;
    private NamedPipeClientStream? _pipe;
    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile bool _stop;
    private bool _viewOnly = true;
    private int _width, _height;

    public string Admin { get; private set; } = "your IT admin";

    public RemoteSession(Guid sessionId, Action<string, string> notify, Action ended)
    {
        _sessionId = sessionId;
        _notify = notify;
        _ended = ended;
    }

    public void Start() => new Thread(Run) { IsBackground = true, Name = "DeviceHaven remote" }.Start();

    public void Stop()
    {
        _stop = true;
        try { _pipe?.Dispose(); } catch (IOException) { }
    }

    private void Run()
    {
        try
        {
            _pipe = new NamedPipeClientStream(".", RemoteProtocol.PipeName(_sessionId), PipeDirection.InOut, PipeOptions.Asynchronous);
            _pipe.Connect(15_000);

            // The agent tells us who it is and what we may do.
            var start = RemoteProtocol.ReadFrameAsync(_pipe, CancellationToken.None).GetAwaiter().GetResult();
            if (start is null) return;
            using (var doc = JsonDocument.Parse(start.Value.Data))
            {
                Admin = doc.RootElement.TryGetProperty("admin", out var a) ? a.GetString() ?? Admin : Admin;
                _viewOnly = !doc.RootElement.TryGetProperty("viewOnly", out var v) || v.GetBoolean();
            }

            _width = GetSystemMetrics(SM_CXSCREEN);
            _height = GetSystemMetrics(SM_CYSCREEN);
            SendText($$"""{"t":"hello","w":{{_width}},"h":{{_height}},"viewOnly":{{(_viewOnly ? "true" : "false")}}}""");

            var input = new Thread(ReadInput) { IsBackground = true, Name = "DeviceHaven remote input" };
            input.Start();
            CaptureLoop();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            // The session ended or never started.
        }
        finally
        {
            _stop = true;
            try { _pipe?.Dispose(); } catch (IOException) { }
            _ended();
        }
    }

    // ---------- Picture ----------

    private void CaptureLoop()
    {
        var screen = GetDC(0);
        var mem = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = _width, biHeight = -_height,   // top-down
            biPlanes = 1, biBitCount = 32,
        };
        void* bits;
        var dib = CreateDIBSection(screen, &header, 0, &bits, 0, 0);
        var old = SelectObject(mem, dib);
        var stride = _width * 4;
        var previous = new byte[stride * _height];
        var first = true;
        var tile = new byte[RemoteProtocol.TileSize * RemoteProtocol.TileSize * 4];
        try
        {
            while (!_stop)
            {
                var started = Environment.TickCount64;
                BitBlt(mem, 0, 0, _width, _height, screen, 0, 0, SRCCOPY | CAPTUREBLT);
                DrawCursor(mem);
                var current = new ReadOnlySpan<byte>(bits, stride * _height);

                for (var ty = 0; ty < _height && !_stop; ty += RemoteProtocol.TileSize)
                {
                    var h = Math.Min(RemoteProtocol.TileSize, _height - ty);
                    for (var tx = 0; tx < _width && !_stop; tx += RemoteProtocol.TileSize)
                    {
                        var w = Math.Min(RemoteProtocol.TileSize, _width - tx);
                        var rowBytes = w * 4;
                        var changed = first;
                        for (var row = 0; row < h && !changed; row++)
                        {
                            var offset = (ty + row) * stride + tx * 4;
                            changed = !current.Slice(offset, rowBytes).SequenceEqual(previous.AsSpan(offset, rowBytes));
                        }
                        if (!changed) continue;

                        for (var row = 0; row < h; row++)
                        {
                            var offset = (ty + row) * stride + tx * 4;
                            current.Slice(offset, rowBytes).CopyTo(tile.AsSpan(row * rowBytes));
                            current.Slice(offset, rowBytes).CopyTo(previous.AsSpan(offset));
                        }
                        SendTile(tx, ty, w, h, tile.AsSpan(0, rowBytes * h));
                    }
                }
                first = false;
                var wait = FrameMs - (int)(Environment.TickCount64 - started);
                if (wait > 0) Thread.Sleep(wait);
            }
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(0, screen);
        }
    }

    private static void DrawCursor(nint dc)
    {
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        if (!GetCursorInfo(&info) || (info.flags & CURSOR_SHOWING) == 0 || info.hCursor == 0) return;
        ICONINFO icon;
        int hx = 0, hy = 0;
        if (GetIconInfo(info.hCursor, &icon))
        {
            hx = (int)icon.xHotspot;
            hy = (int)icon.yHotspot;
            if (icon.hbmMask != 0) DeleteObject(icon.hbmMask);
            if (icon.hbmColor != 0) DeleteObject(icon.hbmColor);
        }
        DrawIconEx(dc, info.ptScreenPos.X - hx, info.ptScreenPos.Y - hy, info.hCursor, 0, 0, 0, 0, DI_NORMAL);
    }

    private void SendTile(int x, int y, int w, int h, ReadOnlySpan<byte> pixels)
    {
        using var output = new MemoryStream(pixels.Length / 4 + 64);
        output.Write(new byte[RemoteProtocol.TileHeaderBytes]);
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) deflate.Write(pixels);
        var message = output.GetBuffer().AsSpan(0, (int)output.Length);
        RemoteProtocol.WriteTileHeader(message, x, y, w, h);
        Send(RemoteProtocol.FrameBinary, message.ToArray());
    }

    private void SendText(string json) => Send(RemoteProtocol.FrameText, Encoding.UTF8.GetBytes(json));

    private void Send(byte kind, byte[] data)
    {
        if (_pipe is null || _stop) return;
        _write.Wait();
        try { RemoteProtocol.WriteFrameAsync(_pipe, kind, data, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _stop = true; }
        finally { _write.Release(); }
    }

    // ---------- Mouse, keyboard and chat from the console ----------

    private void ReadInput()
    {
        try
        {
            while (!_stop && RemoteProtocol.ReadFrameAsync(_pipe!, CancellationToken.None).GetAwaiter().GetResult() is { } frame)
            {
                if (frame.Kind != RemoteProtocol.FrameText) continue;
                using var doc = JsonDocument.Parse(frame.Data);
                var m = doc.RootElement;
                var t = m.TryGetProperty("t", out var tp) ? tp.GetString() : null;
                if (t == "chat")
                {
                    var text = m.TryGetProperty("s", out var s) ? s.GetString() ?? "" : "";
                    if (text.Length > 0) _notify($"Message from {Admin}", text.Length > 240 ? text[..240] : text);
                    continue;
                }
                if (t == "end") break;
                if (_viewOnly) continue;
                switch (t)
                {
                    case "m": Move(m); break;
                    case "b": Button(m); break;
                    case "w": Wheel(m.GetProperty("d").GetInt32()); break;
                    case "k": Key(m.GetProperty("c").GetString(), m.GetProperty("d").GetBoolean()); break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException) { }
        finally { Stop(); }
    }

    private void Move(JsonElement m)
    {
        var x = Math.Clamp(m.GetProperty("x").GetInt32(), 0, _width - 1);
        var y = Math.Clamp(m.GetProperty("y").GetInt32(), 0, _height - 1);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mouseDx = (int)(x * 65535L / Math.Max(1, _width - 1)),
            mouseDy = (int)(y * 65535L / Math.Max(1, _height - 1)),
            mouseFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE,
        };
        SendInput(1, &input, sizeof(INPUT));
    }

    private void Button(JsonElement m)
    {
        if (m.TryGetProperty("x", out _)) Move(m);
        var down = m.GetProperty("d").GetBoolean();
        var flags = m.GetProperty("b").GetInt32() switch
        {
            2 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            1 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        };
        var input = new INPUT { type = INPUT_MOUSE, mouseFlags = flags };
        SendInput(1, &input, sizeof(INPUT));
    }

    private static void Wheel(int delta)
    {
        var input = new INPUT { type = INPUT_MOUSE, mouseFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)Math.Clamp(-delta, -1200, 1200)) };
        SendInput(1, &input, sizeof(INPUT));
    }

    private static void Key(string? code, bool down)
    {
        if (code is null || !KeyMap.TryGetValue(code, out var vk)) return;
        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            keyVk = vk,
            keyScan = (ushort)MapVirtualKey(vk, 0),
            keyFlags = (down ? 0 : KEYEVENTF_KEYUP) | (Extended.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0),
        };
        SendInput(1, &input, sizeof(INPUT));
    }

    private static readonly HashSet<ushort> Extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0xA3, 0xA5, 0x5B, 0x5C, 0x6F, 0x90];

    /// <summary>Browser KeyboardEvent.code → Windows virtual-key code.</summary>
    private static readonly Dictionary<string, ushort> KeyMap = BuildKeyMap();

    private static Dictionary<string, ushort> BuildKeyMap()
    {
        var map = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (var c = 'A'; c <= 'Z'; c++) map[$"Key{c}"] = c;
        for (var d = 0; d <= 9; d++) { map[$"Digit{d}"] = (ushort)('0' + d); map[$"Numpad{d}"] = (ushort)(0x60 + d); }
        for (var f = 1; f <= 12; f++) map[$"F{f}"] = (ushort)(0x6F + f);
        var named = new (string, ushort)[]
        {
            ("Enter", 0x0D), ("NumpadEnter", 0x0D), ("Escape", 0x1B), ("Backspace", 0x08), ("Tab", 0x09), ("Space", 0x20),
            ("ArrowLeft", 0x25), ("ArrowUp", 0x26), ("ArrowRight", 0x27), ("ArrowDown", 0x28),
            ("ShiftLeft", 0xA0), ("ShiftRight", 0xA1), ("ControlLeft", 0xA2), ("ControlRight", 0xA3), ("AltLeft", 0xA4), ("AltRight", 0xA5),
            ("MetaLeft", 0x5B), ("MetaRight", 0x5C), ("ContextMenu", 0x5D),
            ("Insert", 0x2D), ("Delete", 0x2E), ("Home", 0x24), ("End", 0x23), ("PageUp", 0x21), ("PageDown", 0x22),
            ("CapsLock", 0x14), ("NumLock", 0x90), ("ScrollLock", 0x91), ("PrintScreen", 0x2C), ("Pause", 0x13),
            ("Minus", 0xBD), ("Equal", 0xBB), ("BracketLeft", 0xDB), ("BracketRight", 0xDD), ("Backslash", 0xDC), ("IntlBackslash", 0xE2),
            ("Semicolon", 0xBA), ("Quote", 0xDE), ("Backquote", 0xC0), ("Comma", 0xBC), ("Period", 0xBE), ("Slash", 0xBF),
            ("NumpadMultiply", 0x6A), ("NumpadAdd", 0x6B), ("NumpadSubtract", 0x6D), ("NumpadDecimal", 0x6E), ("NumpadDivide", 0x6F),
        };
        foreach (var (name, vk) in named) map[name] = vk;
        return map;
    }
}
