using System.Globalization;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;
using static DeviceHaven.Tray.Native;

namespace DeviceHaven.Tray;

/// <summary>
/// The DeviceHaven app window (Home, Apps, Updates, My PC, Get help, Notifications) and
/// the small panel above the tray icon. Both show the built-in page (portal.html) with
/// WebView2, on their own thread. What they show comes from the agent over the local
/// pipe; what people click comes back here as messages, and only these few are understood.
/// </summary>
#pragma warning disable CA1001 // one for the life of the program
internal sealed unsafe class PortalHost
{
    private const string WindowClass = "DeviceHavenPortal";
    private const uint RunQueued = WM_APP + 20;
    private const nuint RefreshTimer = 1, PanelCloseTimer = 2;
    private const uint Background = 0x00F3F3F3;

    public static readonly PortalHost Instance = new();
    public static bool Available => WebView2.RuntimeVersion() is not null;

    /// <summary>Where the window's state comes from: the agent (normally) or a sample (the build check).</summary>
    public Func<TrayStatus?> StatusSource { get; set; } = () => AgentPipeClient.Send(new TrayRequest(TrayActions.Portal))?.Status;

    /// <summary>Called on the portal thread each time a page has drawn (mode, page): the build check waits on it.</summary>
    public Action<string, string>? Rendered { get; set; }

    private static readonly Dictionary<nint, PortalWindow> Windows = [];
    private static string? _html;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _started = new();
    private Thread? _thread;
    private nint _messageWindow;
    private nint _env;
    private bool _envStarting;
    private readonly List<Action> _envWaiters = [];
    private PortalWindow? _main, _panel;
    private long _panelHiddenAt;
    private nint _iconLarge, _iconSmall;

    /// <summary>Opens the app window at a page (home, apps, updates, mypc, help, notifications).</summary>
    public void Open(string page) => Post(() => ShowMain(page));

    /// <summary>Shows or hides the panel above the tray icon.</summary>
    public void TogglePanel() => Post(() =>
    {
        if (_panel is { Visible: true }) { HidePanel(); return; }
        if (Environment.TickCount64 - _panelHiddenAt < 400) return;   // the click that just closed it
        ShowPanel();
    });

    /// <summary>Asks open windows to fetch the state again (after a notification, an install, a restart request).</summary>
    public void Refresh() { if (_thread is not null) Post(RefreshAll); }

    private void Post(Action action)
    {
        EnsureThread();
        _queue.Enqueue(action);
        PostMessage(_messageWindow, RunQueued, 0, 0);
    }

    private void EnsureThread()
    {
        if (_thread is not null) { _started.Wait(); return; }
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "DeviceHaven app window" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait();
    }

    private void ThreadMain()
    {
        WebView2.CoInitializeEx(0, 0x2 /* apartment threaded */);
        RegisterClass();
        _messageWindow = CreateWindowEx(0, WindowClass, "DeviceHaven portal", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, GetModuleHandle(0), 0);
        var exe = Environment.ProcessPath ?? "DeviceHaven.Tray.exe";
        nint large, small;
        ExtractIconEx(exe, 0, &large, &small, 1);
        _iconLarge = large; _iconSmall = small;
        _started.Set();

        MSG msg;
        while (GetMessage(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessage(&msg);
        }
    }

    private static void RegisterClass()
    {
        fixed (char* name = WindowClass)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WndProc,
                hInstance = GetModuleHandle(0),
                hCursor = LoadCursor(0, IDC_ARROW),
                hbrBackground = CreateSolidBrush(Background),
                lpszClassName = name,
            };
            RegisterClassEx(&wc);
        }
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (Instance.Handle(hwnd, msg, wParam, lParam)) return 0;
        }
        catch (Exception)
        {
            // Never let an error take down the window's message loop.
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private bool Handle(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (hwnd == _messageWindow && msg == RunQueued)
        {
            while (_queue.TryDequeue(out var action)) action();
            return true;
        }
        if (!Windows.TryGetValue(hwnd, out var w)) return false;
        switch (msg)
        {
            case WM_SIZE:
                w.Resize();
                return false;
            case WM_MOVE:
                w.Moved();
                return false;
            case WM_DPICHANGED:
            {
                var r = (RECT*)lParam;
                SetWindowPos(hwnd, 0, r->Left, r->Top, r->Right - r->Left, r->Bottom - r->Top, SWP_NOZORDER | SWP_NOACTIVATE);
                return true;
            }
            case WM_GETMINMAXINFO when !w.IsPanel:
            {
                var scale = GetDpiForWindow(hwnd) / 96.0;
                var info = (MINMAXINFO*)lParam;
                info->ptMinTrackSize = new POINT { X = (int)(640 * scale), Y = (int)(480 * scale) };
                return true;
            }
            case WM_ACTIVATE when w.IsPanel && (wParam & 0xFFFF) == 0:
                HidePanel();   // clicked somewhere else
                return false;
            case WM_TIMER when wParam == (nint)RefreshTimer:
                if (w.Visible) w.FetchState();
                return true;
            case WM_TIMER when wParam == (nint)PanelCloseTimer:
                KillTimer(hwnd, PanelCloseTimer);
                if (w.IsPanel && !w.Visible) DestroyWindow(hwnd);   // closed for a minute: free its memory
                return true;
            case WM_CLOSE:
                if (w.IsPanel) HidePanel();
                else DestroyWindow(hwnd);
                return true;
            case WM_DESTROY:
                w.Close();
                Windows.Remove(hwnd);
                if (w == _main) _main = null;
                if (w == _panel) _panel = null;
                if (Windows.Count == 0 && _env != 0)
                {
                    WebView2.Release(_env);   // the browser processes end with the last window
                    _env = 0;
                }
                return true;
        }
        return false;
    }

    // ---------- Windows ----------

    private void ShowMain(string page)
    {
        page = CleanPage(page);
        if (_main is not null)
        {
            if (IsIconic(_main.Hwnd)) ShowWindow(_main.Hwnd, SW_RESTORE);
            ShowWindow(_main.Hwnd, SW_SHOW);
            SetForegroundWindow(_main.Hwnd);
            _main.Send($$"""{"type":"open","page":"{{page}}"}""");
            return;
        }
        var hwnd = CreateWindowEx(WS_EX_APPWINDOW, WindowClass, "DeviceHaven", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            0, 0, 100, 100, 0, 0, GetModuleHandle(0), 0);
        if (hwnd == 0) return;
        SendMessage(hwnd, WM_SETICON, 1, _iconLarge);
        SendMessage(hwnd, WM_SETICON, 0, _iconSmall);

        // About 1100 × 760 at 100 %, centred on the screen the mouse is on.
        var scale = GetDpiForWindow(hwnd) / 96.0;
        var work = WorkArea(out _);
        var width = Math.Min((int)(1100 * scale), work.Right - work.Left - 40);
        var height = Math.Min((int)(760 * scale), work.Bottom - work.Top - 40);
        SetWindowPos(hwnd, 0, work.Left + (work.Right - work.Left - width) / 2, work.Top + (work.Bottom - work.Top - height) / 2, width, height, SWP_NOZORDER);
        ShowWindow(hwnd, SW_SHOWNORMAL);
        SetForegroundWindow(hwnd);

        _main = new PortalWindow(this, hwnd, false, page);
        Windows[hwnd] = _main;
        SetTimer(hwnd, RefreshTimer, 5000, 0);
        WithEnvironment(() => _main?.Start());
    }

    private void ShowPanel()
    {
        if (_panel is null)
        {
            var hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, WindowClass, "DeviceHaven", WS_POPUP | WS_BORDER | WS_CLIPCHILDREN,
                0, 0, 100, 100, 0, 0, GetModuleHandle(0), 0);
            if (hwnd == 0) return;
            _panel = new PortalWindow(this, hwnd, true, "home");
            Windows[hwnd] = _panel;
            SetTimer(hwnd, RefreshTimer, 5000, 0);
            WithEnvironment(() => _panel?.Start());
        }
        KillTimer(_panel.Hwnd, PanelCloseTimer);

        // Above the tray: the corner of the screen next to the taskbar, wherever the taskbar is.
        var scale = GetDpiForWindow(_panel.Hwnd) / 96.0;
        var work = WorkArea(out var monitor);
        int w = (int)(380 * scale), h = (int)(540 * scale), gap = (int)(12 * scale);
        var x = work.Left > monitor.Left ? work.Left + gap : work.Right - w - gap;
        var y = work.Top > monitor.Top ? work.Top + gap : work.Bottom - h - gap;
        SetWindowPos(_panel.Hwnd, HWND_TOPMOST, x, y, w, h, SWP_SHOWWINDOW);
        SetForegroundWindow(_panel.Hwnd);
        _panel.Visible = true;
        _panel.SetVisible(true);
        _panel.Focus();
        _panel.FetchState();
    }

    private void HidePanel()
    {
        if (_panel is null || !_panel.Visible) return;
        _panel.Visible = false;
        _panel.SetVisible(false);
        ShowWindow(_panel.Hwnd, SW_HIDE);
        _panelHiddenAt = Environment.TickCount64;
        SetTimer(_panel.Hwnd, PanelCloseTimer, 60_000, 0);
    }

    private static RECT WorkArea(out RECT monitorRect)
    {
        POINT p;
        GetCursorPos(&p);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfo(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), &info);
        monitorRect = info.rcMonitor;
        return info.rcWork;
    }

    private void RefreshAll()
    {
        foreach (var w in Windows.Values) if (w.Visible) w.FetchState();
    }

    // ---------- The browser ----------

    private void WithEnvironment(Action then)
    {
        if (_env != 0) { then(); return; }
        _envWaiters.Add(then);
        if (_envStarting) return;
        _envStarting = true;

        // Each person's browser data stays in their own profile.
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHaven", "WebView2");
        var handler = Callback.ForResult((hr, env) =>
        {
            _envStarting = false;
            if (hr < 0 || env == 0)
            {
                _envWaiters.Clear();
                foreach (var w in Windows.Values.ToList()) DestroyWindow(w.Hwnd);
                MessageBox(0, $"The {AppName} window couldn't open (0x{hr:X8}). Restart your PC, or contact IT if it keeps happening.", AppName, MB_OK | MB_ICONWARNING);
                return;
            }
            WebView2.AddRef(env);
            _env = env;
            var waiting = _envWaiters.ToList();
            _envWaiters.Clear();
            foreach (var w in waiting) w();
        });
        fixed (char* folder = data)
        {
            var hr = WebView2.CreateCoreWebView2EnvironmentWithOptions(null, folder, 0, handler);
            if (hr < 0) _envStarting = false;
        }
        Callback.Done(handler);
    }

    public string AppName { get; private set; } = "DeviceHaven";

    internal void NoteAppName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == AppName) return;
        AppName = name;
        foreach (var w in Windows.Values) if (!w.IsPanel) SetWindowText(w.Hwnd, name);
    }

    /// <summary>The page itself, with the mode and first page written in.</summary>
    internal static string Html(bool panel, string page)
    {
        if (_html is null)
        {
            using var stream = typeof(PortalHost).Assembly.GetManifestResourceStream("portal.html");
            using var reader = new StreamReader(stream!, Encoding.UTF8);
            _html = reader.ReadToEnd();
        }
        var start = $"<script>window.DH_MODE='{(panel ? "panel" : "window")}';window.DH_PAGE='{CleanPage(page)}';</script>";
        var at = _html.IndexOf("<script>", StringComparison.Ordinal);
        return _html.Insert(at, start);
    }

    internal static string CleanPage(string? page) => page is "home" or "apps" or "updates" or "mypc" or "help" or "notifications" ? page : "home";

    // ---------- What people click ----------

    internal void OnMessage(PortalWindow w, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("type", out var typeProp)) return;
        string? Str(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        switch (typeProp.GetString())
        {
            case "ready":
                w.FetchState();
                break;
            case "rendered":
                Rendered?.Invoke(w.IsPanel ? "panel" : "window", Str("page") ?? "home");
                break;
            case "close":
                if (w.IsPanel) HidePanel(); else DestroyWindow(w.Hwnd);
                break;
            case "openWindow":
                HidePanel();
                ShowMain(Str("page") ?? "home");
                break;
            case "copy":
                if (Str("text") is { Length: > 0 and < 10_000 } text) RemoteSession.SetClipboardText(text);
                break;
            case "openUrl":
                if (Str("url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u)
                    && (u.Scheme is "https" or "http" or "mailto" or "tel"))
                    ShellExecute(w.Hwnd, "open", u.AbsoluteUri, null, null, SW_SHOWNORMAL);
                break;
            case "syncNow":
                Ask(w, new TrayRequest(TrayActions.SyncNow), refreshAfter: true);
                break;
            case "installApp":
                if (Str("id") is { Length: > 0 and < 200 } id) Ask(w, new TrayRequest(TrayActions.InstallApp, AppId: id), refreshAfter: true);
                break;
            case "restartNow":
                if (MessageBox(w.Hwnd, "Restart now?\n\nSave your work first. Your PC restarts in 30 seconds.", AppName,
                        MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND) == IDYES)
                    Ask(w, new TrayRequest(TrayActions.RestartNow), refreshAfter: true);
                break;
            case "scheduleRestart":
                // "at" is an ISO time picked in the planner; no "at" clears the plan.
                if (Str("at") is { } at)
                {
                    if (DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
                        Ask(w, new TrayRequest(TrayActions.ScheduleRestart, At: when), refreshAfter: true);
                }
                else Ask(w, new TrayRequest(TrayActions.ScheduleRestart), refreshAfter: true);
                break;
        }
    }

    /// <summary>Sends a request to the agent off this thread, then shows its answer.</summary>
    private void Ask(PortalWindow w, TrayRequest request, bool refreshAfter)
    {
        Task.Run(() =>
        {
            var reply = AgentPipeClient.Send(request);
            var text = reply is null ? "DeviceHaven isn't responding. Try again in a minute." : reply.Message;
            Post(() =>
            {
                if (text is not null) w.Send(Toast(text));
                if (refreshAfter) RefreshAll();
            });
            if (refreshAfter && request.Action == TrayActions.SyncNow)
            {
                Thread.Sleep(8000);
                Post(RefreshAll);
            }
        });
    }

    private static string Toast(string text)
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer))
        {
            j.WriteStartObject();
            j.WriteString("type", "toast");
            j.WriteString("text", text);
            j.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ---------- The state each page draws from ----------

    private string? _logoPath;
    private DateTime _logoTime;
    private string? _logoData;

    /// <summary>Builds the state message: the agent's status, live figures from this PC, and the logo.</summary>
    internal string BuildState(TrayStatus? status)
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer))
        {
            j.WriteStartObject();
            j.WriteString("type", "state");
            j.WritePropertyName("status");
            if (status is null) j.WriteNullValue();
            else j.WriteRawValue(JsonSerializer.Serialize(status, TrayJson.Default.TrayStatus));
            j.WriteString("logo", Logo(status?.Portal?.LogoPath));
            j.WritePropertyName("live");
            Live(j);
            j.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private string? Logo(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var time = File.GetLastWriteTimeUtc(path);
            if (path != _logoPath || time != _logoTime)
            {
                var bytes = File.ReadAllBytes(path);
                _logoData = bytes.Length <= 256 * 1024 ? "data:image/png;base64," + Convert.ToBase64String(bytes) : null;
                _logoPath = path;
                _logoTime = time;
            }
            return _logoData;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Memory, battery, uptime and disks, read now (the agent's inventory can be an hour old).</summary>
    private static void Live(Utf8JsonWriter j)
    {
        j.WriteStartObject();
        j.WriteString("user", $"{Environment.UserDomainName}\\{Environment.UserName}");
        if (DisplayName() is { Length: > 0 } display) j.WriteString("displayName", display);
        j.WriteNumber("uptimeSeconds", Environment.TickCount64 / 1000);

        var memory = new MEMORYSTATUSEX { dwLength = (uint)sizeof(MEMORYSTATUSEX) };
        if (GlobalMemoryStatusEx(&memory))
        {
            j.WriteNumber("memoryTotal", memory.ullTotalPhys);
            j.WriteNumber("memoryUsedPercent", memory.dwMemoryLoad);
        }

        SYSTEM_POWER_STATUS power;
        if (GetSystemPowerStatus(&power) && power.BatteryFlag != 128 && power.BatteryFlag != 255 && power.BatteryLifePercent <= 100)
        {
            j.WriteStartObject("battery");
            j.WriteNumber("percent", power.BatteryLifePercent);
            j.WriteBoolean("charging", (power.BatteryFlag & 8) != 0);
            j.WriteBoolean("pluggedIn", power.ACLineStatus == 1);
            j.WriteEndObject();
        }

        j.WriteStartArray("disks");
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                j.WriteStartObject();
                j.WriteString("name", d.Name);
                j.WriteNumber("sizeBytes", d.TotalSize);
                j.WriteNumber("freeBytes", d.TotalFreeSpace);
                j.WriteEndObject();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        j.WriteEndArray();
        j.WriteEndObject();
    }

    // ---------- One window with a browser in it ----------

    internal sealed class PortalWindow(PortalHost host, nint hwnd, bool panel, string page)
    {
        public nint Hwnd { get; } = hwnd;
        public bool IsPanel { get; } = panel;
        public bool Visible { get; set; } = true;
        private nint _controller, _webView;
        private bool _fetching;
        private readonly List<string> _pending = [];

        public void Start()
        {
            if (host._env == 0) return;
            var handler = Callback.ForResult((hr, controller) =>
            {
                if (hr < 0 || controller == 0) return;
                WebView2.AddRef(controller);
                _controller = controller;
                _webView = WebView2.GetObject(controller, WebView2.CtlGetCoreWebView2);
                Configure();
                Resize();
                WebView2.CallBool(_controller, WebView2.CtlPutIsVisible, Visible);
                WebView2.CallString(_webView, WebView2.WvNavigateToString, Html(IsPanel, page));
                if (Visible) Focus();
            });
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)WebView2.Slot(host._env, WebView2.EnvCreateController))(host._env, Hwnd, handler);
            Callback.Done(handler);
        }

        private void Configure()
        {
            var settings = WebView2.GetObject(_webView, WebView2.WvGetSettings);
            if (settings != 0)
            {
                WebView2.CallBool(settings, WebView2.SetDevTools, false);
                WebView2.CallBool(settings, WebView2.SetContextMenus, false);
                WebView2.CallBool(settings, WebView2.SetStatusBar, false);
                WebView2.CallBool(settings, WebView2.SetHostObjects, false);
                WebView2.CallBool(settings, WebView2.SetZoomControl, false);
                WebView2.CallBool(settings, WebView2.SetBuiltInErrorPage, false);
                WebView2.Release(settings);
            }

            // Messages from the page.
            var onMessage = Callback.ForEvent((_, args) =>
            {
                if (WebView2.GetString(args, WebView2.MessageArgsGetJson) is { Length: < 20_000 } json)
                {
                    try { host.OnMessage(this, json); } catch (JsonException) { }
                }
            });
            WebView2.AddHandler(_webView, WebView2.WvAddWebMessageReceived, onMessage);
            Callback.Done(onMessage);

            // The page never goes anywhere else: links open in the person's browser through "openUrl".
            var onNavigate = Callback.ForEvent((_, args) =>
            {
                var uri = WebView2.GetString(args, WebView2.NavStartingGetUri) ?? "";
                if (!uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    WebView2.CallBool(args, WebView2.NavStartingPutCancel, true);
            });
            WebView2.AddHandler(_webView, WebView2.WvAddNavigationStarting, onNavigate);
            Callback.Done(onNavigate);

            var onNewWindow = Callback.ForEvent((_, args) => WebView2.CallBool(args, WebView2.NewWindowPutHandled, true));
            WebView2.AddHandler(_webView, WebView2.WvAddNewWindowRequested, onNewWindow);
            Callback.Done(onNewWindow);
        }

        public void Resize()
        {
            if (_controller == 0) return;
            RECT r;
            GetClientRect(Hwnd, &r);
            ((delegate* unmanaged[Stdcall]<nint, RECT, int>)WebView2.Slot(_controller, WebView2.CtlPutBounds))(_controller, r);
        }

        public void Moved()
        {
            if (_controller != 0) ((delegate* unmanaged[Stdcall]<nint, int>)WebView2.Slot(_controller, WebView2.CtlNotifyParentMoved))(_controller);
        }

        public void SetVisible(bool visible)
        {
            if (_controller != 0) WebView2.CallBool(_controller, WebView2.CtlPutIsVisible, visible);
        }

        public void Focus()
        {
            if (_controller != 0) ((delegate* unmanaged[Stdcall]<nint, int, int>)WebView2.Slot(_controller, WebView2.CtlMoveFocus))(_controller, 0);
        }

        /// <summary>Asks the agent for the state off this thread, then hands it to the page.</summary>
        public void FetchState()
        {
            if (_fetching) return;
            _fetching = true;
            Task.Run(() =>
            {
                string? json = null, name = null;
                try
                {
                    var status = host.StatusSource();
                    name = status?.AppName;
                    json = host.BuildState(status);
                }
                catch (Exception) { }
                host.Post(() =>
                {
                    _fetching = false;
                    if (json is null) return;
                    Send(json);
                    host.NoteAppName(name);   // the window's title is the name IT gave the app
                });
            });
        }

        public void Send(string json)
        {
            if (_webView == 0) { _pending.Add(json); return; }
            foreach (var p in _pending) WebView2.CallString(_webView, WebView2.WvPostWebMessageAsJson, p);
            _pending.Clear();
            WebView2.CallString(_webView, WebView2.WvPostWebMessageAsJson, json);
        }

        /// <summary>Saves a picture of the page (PNG) for the build check.</summary>
        public void Capture(string path, Action<int> done)
        {
            nint created;
            var hr = SHCreateStream(path, &created);
            if (hr < 0) { done(hr); return; }
            var stream = created;
            var handler = Callback.ForDone(result =>
            {
                WebView2.Release(stream);
                done(result);
            });
            hr = ((delegate* unmanaged[Stdcall]<nint, int, nint, nint, int>)WebView2.Slot(_webView, WebView2.WvCapturePreview))(_webView, 0, stream, handler);
            Callback.Done(handler);
            if (hr < 0) { WebView2.Release(stream); done(hr); }
        }

        private static int SHCreateStream(string path, nint* stream)
            => WebView2.SHCreateStreamOnFileEx(path, 0x1000 /* create */ | 0x1 /* write */, 0x80, true, 0, stream);

        public void Close()
        {
            if (_controller != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, int>)WebView2.Slot(_controller, WebView2.CtlClose))(_controller);
                WebView2.Release(_webView);
                WebView2.Release(_controller);
                _controller = _webView = 0;
            }
        }
    }

    internal PortalWindow? MainWindow => _main;
    internal PortalWindow? PanelWindow => _panel;
    internal void RunOnThread(Action action) => Post(action);
    internal void OpenPanel() => Post(ShowPanel);
}
