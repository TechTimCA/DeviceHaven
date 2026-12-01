using System.Buffers;
using System.IO.Compression;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;
using static DeviceHaven.Tray.Native;

namespace DeviceHaven.Tray;

/// <summary>
/// Full: the tray does everything (no screen helper). Screen: the SYSTEM helper's part, picture and
/// mouse/keyboard on whichever desktop is showing. Companion: the tray's part beside the helper,
/// chat, clipboard and files for the signed-in person.
/// </summary>
internal enum RemoteSessionRole { Full, Screen, Companion }

/// <summary>
/// The person at the PC said yes: capture this screen, send only the parts
/// that changed, and (unless it's view-only) apply the admin's mouse and
/// keyboard. Runs on its own threads; ends when either side closes or the
/// person presses End on the banner.
/// </summary>
internal sealed unsafe class RemoteSession
{
    private const int FrameMs = 120;
    private const long MaxFileBytes = 200L * 1024 * 1024;
    private const int MaxClipboardChars = 100_000;
    private readonly Guid _sessionId;
    private readonly Action<string, string> _notify;   // chat and status messages shown by the tray (UI thread)
    private readonly Action _ended;
    private NamedPipeClientStream? _pipe;
    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile bool _stop;
    private bool _viewOnly = true;

    // What's being shown: one monitor, or all of them (-1). Coordinates are on the whole desktop.
    private List<RECT> _monitors = [];
    private int _primary;
    private volatile int _wantMonitor;
    private int _monitor, _originX, _originY, _width, _height;

    private readonly Dictionary<string, Incoming> _files = new(StringComparer.Ordinal);

    public string Admin { get; private set; } = "your IT admin";

    /// <summary>A chat message from the admin, for the tray's chat window.</summary>
    public Action<string>? ChatReceived { get; init; }

    private RemoteSessionRole _role;
    private readonly DesktopFollower _captureDesktop = new();
    private readonly DesktopFollower _inputDesktop = new();

    public RemoteSession(Guid sessionId, Action<string, string> notify, Action ended, RemoteSessionRole role = RemoteSessionRole.Full)
    {
        _sessionId = sessionId;
        _notify = notify;
        _ended = ended;
        _role = role;
    }

    private bool Captures => _role != RemoteSessionRole.Companion;
    private bool HandlesExtras => _role != RemoteSessionRole.Screen;

    public void Start() => new Thread(Run) { IsBackground = true, Name = "DeviceHaven remote" }.Start();

    public void Stop()
    {
        _stop = true;
        try { _pipe?.Dispose(); } catch (IOException) { }
    }

    /// <summary>The person at the PC typed a reply.</summary>
    public void SendChat(string text) => SendJson(w => { w.WriteString("t", "chat"); w.WriteString("s", text.Length > 1000 ? text[..1000] : text); });

    private void Run()
    {
        try
        {
            var pipeName = RemoteProtocol.PipeName(_sessionId) + (_role == RemoteSessionRole.Screen ? RemoteProtocol.ScreenPipeSuffix : "");
            _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            _pipe.Connect(15_000);

            // The agent tells us who it is and what we may do.
            var start = RemoteProtocol.ReadFrameAsync(_pipe, CancellationToken.None).GetAwaiter().GetResult();
            if (start is null) return;
            using (var doc = JsonDocument.Parse(start.Value.Data))
            {
                Admin = doc.RootElement.TryGetProperty("admin", out var a) ? a.GetString() ?? Admin : Admin;
                _viewOnly = !doc.RootElement.TryGetProperty("viewOnly", out var v) || v.GetBoolean();
                if (_role != RemoteSessionRole.Screen && doc.RootElement.TryGetProperty("role", out var r) && r.GetString() == "companion")
                    _role = RemoteSessionRole.Companion;
            }

            if (!Captures)
            {
                ReadInput();   // chat, clipboard and files only; the helper sends the picture
                return;
            }
            if (_role == RemoteSessionRole.Screen) _captureDesktop.Sync();

            _monitors = Monitors();
            _primary = Math.Max(0, _monitors.FindIndex(m => m.Left == 0 && m.Top == 0));
            _wantMonitor = _primary;
            SetView(_primary);
            SendJson(w =>
            {
                w.WriteString("t", "hello");
                w.WriteNumber("w", _width);
                w.WriteNumber("h", _height);
                w.WriteBoolean("viewOnly", _viewOnly);
                w.WriteNumber("m", _monitor);
                w.WriteStartArray("monitors");
                for (var i = 0; i < _monitors.Count; i++)
                {
                    var r = _monitors[i];
                    w.WriteStartObject();
                    w.WriteNumber("w", r.Right - r.Left);
                    w.WriteNumber("h", r.Bottom - r.Top);
                    w.WriteBoolean("primary", i == _primary);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            });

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
            lock (_files)
            {
                foreach (var f in _files.Values) f.Abandon();
                _files.Clear();
            }
            _ended();
        }
    }

    // ---------- Monitors ----------

    private static List<RECT>? s_found;

    private static List<RECT> Monitors()
    {
        lock (typeof(RemoteSession))
        {
            s_found = [];
            EnumDisplayMonitors(0, 0, &OnMonitor, 0);
            var list = s_found;
            s_found = null;
            if (list.Count == 0)
                list.Add(new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(SM_CXSCREEN), Bottom = GetSystemMetrics(SM_CYSCREEN) });
            return list.OrderBy(r => r.Left).ThenBy(r => r.Top).ToList();
        }
    }

    [UnmanagedCallersOnly]
    private static int OnMonitor(nint monitor, nint dc, RECT* rect, nint data)
    {
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        s_found?.Add(GetMonitorInfo(monitor, &info) ? info.rcMonitor : *rect);
        return 1;
    }

    /// <summary>Shows one monitor, or the whole desktop for -1.</summary>
    private void SetView(int index)
    {
        if (index < 0 || index >= _monitors.Count)
        {
            index = -1;
            _originX = GetSystemMetrics(SM_XVIRTUALSCREEN);
            _originY = GetSystemMetrics(SM_YVIRTUALSCREEN);
            _width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            _height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        }
        else
        {
            var r = _monitors[index];
            (_originX, _originY, _width, _height) = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        _monitor = index;
    }

    // ---------- Picture ----------

    private void CaptureLoop()
    {
        while (!_stop)
        {
            if (_role == RemoteSessionRole.Screen) _captureDesktop.Sync();
            if (_wantMonitor != _monitor)
            {
                SetView(_wantMonitor);
                SendJson(w => { w.WriteString("t", "size"); w.WriteNumber("w", _width); w.WriteNumber("h", _height); w.WriteNumber("m", _monitor); });
            }
            CaptureView();
        }
    }

    /// <summary>Sends the current view until it changes to another monitor or the session ends.</summary>
    private void CaptureView()
    {
        var (width, height, originX, originY, showing) = (_width, _height, _originX, _originY, _monitor);
        var screen = GetDC(0);
        var mem = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height,   // top-down
            biPlanes = 1, biBitCount = 32,
        };
        void* bits;
        var dib = CreateDIBSection(screen, &header, 0, &bits, 0, 0);
        var old = SelectObject(mem, dib);
        var stride = width * 4;
        var previous = new byte[stride * height];
        var first = true;
        var tile = new byte[RemoteProtocol.TileSize * RemoteProtocol.TileSize * 4];
        try
        {
            while (!_stop && _wantMonitor == showing)
            {
                // The sign-in screen or an admin prompt took over the screen: start again on that desktop.
                if (_role == RemoteSessionRole.Screen && _captureDesktop.Changed()) break;
                var started = Environment.TickCount64;
                BitBlt(mem, 0, 0, width, height, screen, originX, originY, SRCCOPY | CAPTUREBLT);
                DrawCursor(mem, originX, originY);
                var current = new ReadOnlySpan<byte>(bits, stride * height);

                for (var ty = 0; ty < height && !_stop; ty += RemoteProtocol.TileSize)
                {
                    var h = Math.Min(RemoteProtocol.TileSize, height - ty);
                    for (var tx = 0; tx < width && !_stop; tx += RemoteProtocol.TileSize)
                    {
                        var w = Math.Min(RemoteProtocol.TileSize, width - tx);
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

    private static void DrawCursor(nint dc, int originX, int originY)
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
        DrawIconEx(dc, info.ptScreenPos.X - originX - hx, info.ptScreenPos.Y - originY - hy, info.hCursor, 0, 0, 0, 0, DI_NORMAL);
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

    private void SendJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        Send(RemoteProtocol.FrameText, buffer.WrittenSpan.ToArray());
    }

    private void Send(byte kind, byte[] data)
    {
        if (_pipe is null || _stop) return;
        _write.Wait();
        try { RemoteProtocol.WriteFrameAsync(_pipe, kind, data, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _stop = true; }
        finally { _write.Release(); }
    }

    // ---------- Mouse, keyboard, chat, clipboard and files from the console ----------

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
                switch (t)
                {
                    case "chat" when !HandlesExtras:
                        continue;
                    case "chat":
                        var text = m.TryGetProperty("s", out var s) ? s.GetString() ?? "" : "";
                        if (text.Length == 0) continue;
                        text = text.Length > 1000 ? text[..1000] : text;
                        if (ChatReceived is { } chat) chat(text);
                        else _notify($"Message from {Admin}", text.Length > 240 ? text[..240] : text);
                        continue;
                    case "monitor" when !Captures:
                        continue;
                    case "monitor":
                        var i = m.GetProperty("i").GetInt32();
                        if (i >= -1 && i < _monitors.Count) _wantMonitor = i;
                        continue;
                    case "end":
                        return;
                }
                if (_viewOnly) continue;
                if (t is "m" or "b" or "w" or "k")
                {
                    if (!Captures) continue;
                    if (_role == RemoteSessionRole.Screen) _inputDesktop.Sync();
                }
                else if (!HandlesExtras) continue;
                switch (t)
                {
                    case "m": Move(m); break;
                    case "b": Button(m); break;
                    case "w": Wheel(m.GetProperty("d").GetInt32()); break;
                    case "k": Key(m.GetProperty("c").GetString(), m.GetProperty("d").GetBoolean()); break;
                    case "clip": SetClipboardText(m.GetProperty("s").GetString() ?? ""); break;
                    case "clipget":
                        var clip = GetClipboardText() ?? "";
                        SendJson(w => { w.WriteString("t", "clip"); w.WriteString("s", clip.Length > MaxClipboardChars ? clip[..MaxClipboardChars] : clip); });
                        break;
                    case "file": FileStart(m); break;
                    case "chunk": FileChunk(m); break;
                    case "fileend": FileEnd(m); break;
                    case "filecancel": FileCancel(m.GetProperty("id").GetString() ?? ""); break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        finally { Stop(); }
    }

    private void Move(JsonElement m)
    {
        var x = Math.Clamp(m.GetProperty("x").GetInt32(), 0, _width - 1) + _originX;
        var y = Math.Clamp(m.GetProperty("y").GetInt32(), 0, _height - 1) + _originY;
        // Absolute positions across all monitors: 0–65535 spans the whole desktop.
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mouseDx = (int)((x - vx) * 65535L / (vw - 1)),
            mouseDy = (int)((y - vy) * 65535L / (vh - 1)),
            mouseFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
        };
        SendInput(1, &input, sizeof(INPUT));
    }

    // ---------- Clipboard ----------

    private static void SetClipboardText(string text)
    {
        if (text.Length > MaxClipboardChars) text = text[..MaxClipboardChars];
        if (!OpenWithRetry()) return;
        try
        {
            EmptyClipboard();
            var bytes = (nuint)((text.Length + 1) * 2);
            var mem = GlobalAlloc(GMEM_MOVEABLE, bytes);
            if (mem == 0) return;
            var target = (char*)GlobalLock(mem);
            fixed (char* source = text) Buffer.MemoryCopy(source, target, (long)bytes, text.Length * 2);
            target[text.Length] = '\0';
            GlobalUnlock(mem);
            if (SetClipboardData(CF_UNICODETEXT, mem) == 0) GlobalFree(mem);   // on success Windows owns it
        }
        finally { CloseClipboard(); }
    }

    private static string? GetClipboardText()
    {
        if (!OpenWithRetry()) return null;
        try
        {
            var mem = GetClipboardData(CF_UNICODETEXT);
            if (mem == 0) return null;
            var text = (char*)GlobalLock(mem);
            try { return text is null ? null : new string(text); }
            finally { GlobalUnlock(mem); }
        }
        finally { CloseClipboard(); }
    }

    /// <summary>Another program may have the clipboard open for a moment.</summary>
    private static bool OpenWithRetry()
    {
        for (var i = 0; i < 10; i++)
        {
            if (OpenClipboard(0)) return true;
            Thread.Sleep(30);
        }
        return false;
    }

    // ---------- Files sent from the console (saved in Downloads\DeviceHaven) ----------

    private sealed class Incoming(string id, string name, string partPath, string finalPath, long size)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string FinalPath { get; } = finalPath;
        public long Size { get; } = size;
        public long Received { get; set; }
        public FileStream Stream { get; } = new(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        public string PartPath { get; } = partPath;

        public void Abandon()
        {
            Stream.Dispose();
            try { File.Delete(PartPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void FileStart(JsonElement m)
    {
        var id = m.GetProperty("id").GetString() ?? "";
        var size = m.GetProperty("size").GetInt64();
        var name = SafeName(m.GetProperty("name").GetString());
        if (id.Length is 0 or > 40 || size is < 0 or > MaxFileBytes)
        {
            FileFailed(id, size > MaxFileBytes ? "Files up to 200 MB can be sent." : "That file can't be sent.");
            return;
        }
        lock (_files)
        {
            if (_files.Count >= 3 || _files.ContainsKey(id)) { FileFailed(id, "Too many files at once. Wait for the others to finish."); return; }
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "DeviceHaven");
                Directory.CreateDirectory(folder);
                var final = Path.Combine(folder, name);
                for (var n = 2; File.Exists(final); n++)
                    final = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                _files[id] = new Incoming(id, Path.GetFileName(final), final + $".{id}.part", final, size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FileFailed(id, "The file couldn't be saved on the PC.");
            }
        }
    }

    private void FileChunk(JsonElement m)
    {
        var id = m.GetProperty("id").GetString() ?? "";
        Incoming? file;
        lock (_files) _files.TryGetValue(id, out file);
        if (file is null) return;
        var data = Convert.FromBase64String(m.GetProperty("d").GetString() ?? "");
        if (file.Received + data.Length > file.Size) { FileCancel(id); FileFailed(id, "The file was bigger than announced."); return; }
        try
        {
            file.Stream.Write(data);
            file.Received += data.Length;
        }
        catch (IOException)
        {
            FileCancel(id);
            FileFailed(id, "The PC's disk is full or the file couldn't be written.");
        }
    }

    private void FileEnd(JsonElement m)
    {
        var id = m.GetProperty("id").GetString() ?? "";
        Incoming? file;
        lock (_files) { _files.Remove(id, out file); }
        if (file is null) return;
        if (file.Received != file.Size) { file.Abandon(); FileFailed(id, "Part of the file went missing."); return; }
        try
        {
            file.Stream.Dispose();
            File.Move(file.PartPath, file.FinalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            file.Abandon();
            FileFailed(id, "The file couldn't be saved on the PC.");
            return;
        }
        SendJson(w => { w.WriteString("t", "filedone"); w.WriteString("id", id); w.WriteString("name", file.Name); });
        _notify($"{Admin} sent you a file", $"{file.Name} is in your Downloads folder, under DeviceHaven.");
    }

    private void FileCancel(string id)
    {
        Incoming? file;
        lock (_files) { _files.Remove(id, out file); }
        file?.Abandon();
    }

    private void FileFailed(string id, string message) =>
        SendJson(w => { w.WriteString("t", "fileerror"); w.WriteString("id", id); w.WriteString("message", message); });

    /// <summary>Just a file name: no folders, no characters Windows won't accept, not too long.</summary>
    private static string SafeName(string? name)
    {
        name = Path.GetFileName(name ?? "") ?? "";
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (name.Length > 120) name = name[..100] + Path.GetExtension(name)[..Math.Min(20, Path.GetExtension(name).Length)];
        return name.Length == 0 || name.StartsWith('.') ? "file" + name : name;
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

    /// <summary>
    /// Keeps one thread on the desktop that's showing now (the normal desktop, the sign-in screen
    /// or a UAC prompt). Only works for SYSTEM, and only on threads with no windows of their own.
    /// </summary>
    private sealed class DesktopFollower
    {
        private const uint GENERIC_ALL = 0x10000000;
        private nint _handle;
        private string? _name;

        /// <summary>Switches this thread to the showing desktop if it changed. True when it switched.</summary>
        public bool Sync()
        {
            var desktop = OpenInputDesktop(0, false, GENERIC_ALL);
            if (desktop == 0) return false;
            var name = NameOf(desktop);
            if (name == _name || !SetThreadDesktop(desktop))
            {
                CloseDesktop(desktop);
                return false;
            }
            if (_handle != 0) CloseDesktop(_handle);
            (_handle, _name) = (desktop, name);
            return true;
        }

        /// <summary>True when a different desktop is showing than the one this thread is on.</summary>
        public bool Changed()
        {
            var desktop = OpenInputDesktop(0, false, GENERIC_ALL);
            if (desktop == 0) return false;
            try { return NameOf(desktop) != _name; }
            finally { CloseDesktop(desktop); }
        }

        private static string? NameOf(nint desktop)
        {
            var buffer = stackalloc char[128];
            return GetUserObjectInformationW(desktop, 2 /* UOI_NAME */, buffer, 256, out _) ? new string(buffer) : null;
        }
    }
}
