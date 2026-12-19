using System.Globalization;
using System.Runtime.InteropServices;
using DeviceHaven.Shared;
using static DeviceHaven.Tray.Native;

namespace DeviceHaven.Tray;

/// <summary>
/// The DeviceHaven icon by the clock: shows whether this PC is connected,
/// pops up notifications (messages from IT, installed updates, restarts),
/// and lets the user restart when updates need it.
/// </summary>
internal sealed unsafe class TrayApp
{
    private const string Caption = "DeviceHaven";
    private const uint CallbackMessage = WM_APP + 1;
    private const nuint PollTimer = 1;
    private const int MenuRestart = 10, MenuRecent = 11, MenuAbout = 12, MenuOpen = 13, MenuAppBase = 1000;

    private static TrayApp? _instance;

    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HashSet<Guid> _seen;
    private readonly string _seenPath;
    private nint _hwnd;
    private nint _icon, _largeIcon;
    private bool _iconShown;
    private TrayStatus? _status;
    private DateTimeOffset _lastRestartReminder = DateTimeOffset.MinValue;
    private long _lastLeftClick;
    private bool _finalWarningShown;

    // Remote screen
    private const uint RemoteEndedMessage = WM_APP + 7, RemoteNoticeMessage = WM_APP + 6, ChatMessage = WM_APP + 8;
    private const int BannerEndButton = 2001, BannerChatButton = 2002, ChatHistory = 2010, ChatInput = 2011, ChatSend = 2012, IDOK = 1;
    private readonly Queue<string> _chatIn = new();
    private nint _chat, _chatHistory, _chatInput;
    private string _chatAdmin = "IT";
    private readonly HashSet<Guid> _answered = [];
    private readonly Queue<(string Title, string Text)> _notices = new();
    private RemoteSession? _remote;
    private nint _banner;
    private nint _wake;   // the agent's wake signal, opened for waiting only
    private long _wakeQuietUntil;

    public TrayApp()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHaven");
        Directory.CreateDirectory(dir);
        _seenPath = Path.Combine(dir, "tray-seen.txt");
        _seen = File.Exists(_seenPath)
            ? File.ReadAllLines(_seenPath).Select(l => Guid.TryParse(l, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet()
            : [];
    }

    /// <summary>Where a second copy leaves the page it was asked to open, for the running copy.</summary>
    private static string PagePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceHaven", "open-page.txt");

    public static void RequestPage(string page)
    {
        try { File.WriteAllText(PagePath, PortalHost.CleanPage(page)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string TakeRequestedPage()
    {
        try
        {
            if (!File.Exists(PagePath)) return "home";
            var page = File.ReadAllText(PagePath).Trim();
            File.Delete(PagePath);
            return PortalHost.CleanPage(page);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "home"; }
    }

    /// <summary>The app window at a page, or (without WebView2) the old status box.</summary>
    private void OpenWindow(string page)
    {
        if (PortalHost.Available) PortalHost.Instance.Open(page);
        else ShowStatusWindow();
    }

    public void Run(EventWaitHandle showRequested, string? openPage = null)
    {
        _instance = this;
        CreateWindow();

        var exe = Environment.ProcessPath ?? "DeviceHaven.Tray.exe";
        nint large, small;
        ExtractIconEx(exe, 0, &large, &small, 1);
        _icon = small;
        _largeIcon = large;

        Poll();
        SetTimer(_hwnd, PollTimer, 15_000, 0);
        if (openPage is not null) OpenWindow(PortalHost.CleanPage(openPage));

        var handles = stackalloc nint[2];
        handles[0] = showRequested.SafeWaitHandle.DangerousGetHandle();
        MSG msg;
        while (true)
        {
            // The agent's wake signal (a remote request) is watched too, except for a moment after it fired:
            // it stays set for a few seconds, and one look is enough.
            // Opened for SYNCHRONIZE only: that's all the agent grants signed-in users (asking for more is refused).
            if (_wake == 0) _wake = OpenEventW(SYNCHRONIZE, false, RemoteProtocol.TrayWakeEvent);
            var watchWake = _wake != 0 && Environment.TickCount64 > _wakeQuietUntil;
            if (watchWake) handles[1] = _wake;
            var wait = MsgWaitForMultipleObjects(watchWake ? 2u : 1u, handles, false, watchWake ? INFINITE : 1000, QS_ALLINPUT);
            if (wait == WAIT_OBJECT_0)
            {
                OpenWindow(TakeRequestedPage());   // someone opened DeviceHaven from the desktop or Start menu
                continue;
            }
            if (watchWake && wait == WAIT_OBJECT_0 + 1)
            {
                _wakeQuietUntil = Environment.TickCount64 + 5000;
                Poll();
                continue;
            }
            while (PeekMessage(&msg, 0, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) return;
                if (_chat != 0 && IsDialogMessage(_chat, &msg)) continue;   // Enter sends, Tab moves between boxes
                TranslateMessage(&msg);
                DispatchMessage(&msg);
            }
        }
    }

    private void CreateWindow()
    {
        var className = "DeviceHavenTrayWindow";
        fixed (char* name = className)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WndProc,
                hInstance = GetModuleHandle(0),
                lpszClassName = name,
            };
            RegisterClassEx(&wc);
        }
        // A hidden top-level window: it receives the icon's clicks and Explorer's restart broadcast.
        _hwnd = CreateWindowEx(0, className, Caption, 0, 0, 0, 0, 0, 0, 0, GetModuleHandle(0), 0);
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        var app = _instance;
        if (app is not null)
        {
            try
            {
                if (app.Handle(hwnd, msg, wParam, lParam)) return 0;
            }
            catch (Exception)
            {
                // Never let an error take down the message loop.
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private bool Handle(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_COMMAND && (wParam & 0xFFFF) == BannerEndButton)
        {
            _remote?.Stop();   // the person pressed End on the banner
            return true;
        }
        if (msg == WM_COMMAND && (wParam & 0xFFFF) == BannerChatButton)
        {
            ShowChat(activate: true);
            return true;
        }
        if (msg == WM_COMMAND && hwnd == _chat && (wParam & 0xFFFF) is ChatSend or IDOK)
        {
            SendChat();
            return true;
        }
        if (msg == WM_CLOSE && hwnd == _chat && _chat != 0)
        {
            ShowWindow(_chat, SW_HIDE);   // closing the chat only hides it; the session goes on
            return true;
        }
        if (msg == ChatMessage)
        {
            lock (_chatIn)
                while (_chatIn.TryDequeue(out var text)) AddChatLine(_chatAdmin, text);
            ShowChat(activate: false);
            return true;
        }
        if (msg == RemoteEndedMessage)
        {
            if (_banner != 0) DestroyWindow(_banner);
            _banner = 0;
            if (_chat != 0) DestroyWindow(_chat);
            _chat = _chatHistory = _chatInput = 0;
            _remote = null;
            ShowBalloon("Remote session ended", "Nobody is connected to this PC any more.");
            return true;
        }
        if (msg == RemoteNoticeMessage)
        {
            lock (_notices)
                while (_notices.TryDequeue(out var n)) ShowBalloon(n.Title, n.Text);
            return true;
        }
        if (msg == WM_TIMER && wParam == (nint)PollTimer)
        {
            Poll();
            return true;
        }
        if (msg == _taskbarCreated)
        {
            _iconShown = false;   // Explorer restarted: put the icon back
            UpdateIcon();
            return true;
        }
        if (msg == CallbackMessage)
        {
            var evt = (uint)(lParam & 0xFFFF);
            if (evt == WM_CONTEXTMENU) ShowMenu();
            else if (evt is NIN_SELECT or NIN_KEYSELECT or WM_LBUTTONUP)
            {
                // A left click shows the panel above the icon (one click can arrive as two messages).
                if (Environment.TickCount64 - _lastLeftClick < 300) return true;
                _lastLeftClick = Environment.TickCount64;
                if (PortalHost.Available) PortalHost.Instance.TogglePanel();
                else ShowMenu();
            }
            else if (evt == NIN_BALLOONUSERCLICK)
            {
                if (_status?.Restart is { Initiated: false }) PlanRestart();
                else OpenWindow("notifications");
            }
            return true;
        }
        return false;
    }

    // ---------- Status ----------

    private void Poll()
    {
        var reply = AgentPipeClient.Send(new TrayRequest(TrayActions.Status));
        _status = reply?.Status;

        // The agent is updating itself: get out of the way so the installer can replace this
        // program. The new agent starts the new tray app again a few seconds later.
        if (_status is { Updating: true })
        {
            if (_iconShown)
            {
                var data = NewIconData();
                Shell_NotifyIcon(NIM_DELETE, &data);
                _iconShown = false;
            }
            PostQuitMessage(0);
            return;
        }
        UpdateIcon();
        if (_status is null) return;

        ShowNewNotifications(_status);
        if (PortalHost.Available) PortalHost.Instance.Refresh();
        RemindAboutRestart(_status);
        if (_status.RemoteRequest is { } request && _answered.Add(request.SessionId)) AnswerRemote(request);
    }

    // ---------- Remote screen ----------

    /// <summary>Asks the person whether to let the admin in (unless the PC is set to unattended), then starts.</summary>
    private void AnswerRemote(TrayRemoteRequest request)
    {
        if (_remote is not null)
        {
            AgentPipeClient.Send(new TrayRequest(TrayActions.RemoteAnswer, request.SessionId, Allow: false));
            return;
        }
        var what = request.ViewOnly ? "see your screen" : "see and control your screen";
        var allow = request.Unattended || MessageBox(_hwnd,
            $"{request.Admin} wants to {what} to help you, using DeviceHaven.\n\n" +
            "You'll see a bar at the top of the screen while they're connected, and you can end it at any time.\n\nAllow?",
            Caption, MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_TOPMOST | MB_SETFOREGROUND) == IDYES;
        var reply = AgentPipeClient.Send(new TrayRequest(TrayActions.RemoteAnswer, request.SessionId, Allow: allow));
        if (!allow || reply is not { Ok: true }) return;

        _chatAdmin = request.Admin;
        _remote = new RemoteSession(request.SessionId,
            (title, text) => { lock (_notices) _notices.Enqueue((title, text)); PostMessage(_hwnd, RemoteNoticeMessage, 0, 0); },
            () => PostMessage(_hwnd, RemoteEndedMessage, 0, 0))
        {
            ChatReceived = text => { lock (_chatIn) _chatIn.Enqueue(text); PostMessage(_hwnd, ChatMessage, 0, 0); },
        };
        ShowBanner($"{request.Admin} can {(request.ViewOnly ? "see" : "see and control")} this PC");
        _remote.Start();
    }

    /// <summary>A bar across the top of the screen for as long as someone is connected, with an End button.</summary>
    private void ShowBanner(string text)
    {
        const int w = 600, h = 40;
        var x = (GetSystemMetrics(SM_CXSCREEN) - w) / 2;
        _banner = CreateWindowEx(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "DeviceHavenTrayWindow", Caption,
            WS_POPUP | WS_VISIBLE | WS_BORDER, x, 0, w, h, 0, 0, GetModuleHandle(0), 0);
        if (_banner == 0) return;
        var font = GetStockObject(DEFAULT_GUI_FONT);
        var label = CreateWindowEx(0, "STATIC", $"  \u25CF  {text}", WS_CHILD | WS_VISIBLE | SS_LEFT | SS_CENTERIMAGE, 0, 0, w - 170, h - 2, _banner, 0, GetModuleHandle(0), 0);
        var chat = CreateWindowEx(0, "BUTTON", "Chat", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, w - 164, 6, 74, h - 14, _banner, BannerChatButton, GetModuleHandle(0), 0);
        var button = CreateWindowEx(0, "BUTTON", "End", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, w - 84, 6, 74, h - 14, _banner, BannerEndButton, GetModuleHandle(0), 0);
        SendMessage(label, WM_SETFONT, font, 1);
        SendMessage(chat, WM_SETFONT, font, 1);
        SendMessage(button, WM_SETFONT, font, 1);
    }

    // ---------- Chat with the admin during a session ----------

    /// <summary>A small window with the conversation and a box to reply in.</summary>
    private void ShowChat(bool activate)
    {
        if (_chat == 0)
        {
            const int w = 380, h = 330;
            var x = GetSystemMetrics(SM_CXSCREEN) - w - 24;
            var y = GetSystemMetrics(SM_CYSCREEN) - h - 72;
            _chat = CreateWindowEx(WS_EX_TOPMOST | WS_EX_APPWINDOW, "DeviceHavenTrayWindow", $"Chat with {_chatAdmin}",
                WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU, x, y, w, h, 0, 0, GetModuleHandle(0), 0);
            if (_chat == 0) return;
            var font = GetStockObject(DEFAULT_GUI_FONT);
            _chatHistory = CreateWindowEx(WS_EX_CLIENTEDGE, "EDIT", "", WS_CHILD | WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_READONLY,
                10, 10, w - 36, h - 100, _chat, ChatHistory, GetModuleHandle(0), 0);
            _chatInput = CreateWindowEx(WS_EX_CLIENTEDGE, "EDIT", "", WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL,
                10, h - 82, w - 116, 26, _chat, ChatInput, GetModuleHandle(0), 0);
            var send = CreateWindowEx(0, "BUTTON", "Send", WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_DEFPUSHBUTTON,
                w - 100, h - 83, 74, 28, _chat, ChatSend, GetModuleHandle(0), 0);
            foreach (var control in new[] { _chatHistory, _chatInput, send }) SendMessage(control, WM_SETFONT, font, 1);
        }
        ShowWindow(_chat, activate ? SW_SHOW : SW_SHOWNOACTIVATE);
        if (activate)
        {
            SetForegroundWindow(_chat);
            SetFocus(_chatInput);
        }
    }

    private void SendChat()
    {
        if (_chatInput == 0 || _remote is null) return;
        var length = GetWindowTextLength(_chatInput);
        if (length <= 0) return;
        var buffer = new char[Math.Min(length, 1000) + 1];
        string text;
        fixed (char* b = buffer) text = new string(b, 0, GetWindowText(_chatInput, b, buffer.Length)).Trim();
        if (text.Length == 0) return;
        _remote.SendChat(text);
        SetWindowText(_chatInput, "");
        AddChatLine("You", text);
    }

    private void AddChatLine(string who, string text)
    {
        if (_chatHistory == 0) ShowChat(activate: false);
        if (_chatHistory == 0) return;
        var line = $"{(GetWindowTextLength(_chatHistory) > 0 ? "\r\n" : "")}{who}: {text}";
        var end = GetWindowTextLength(_chatHistory);
        SendMessage(_chatHistory, EM_SETSEL, end, end);
        fixed (char* l = line) SendMessage(_chatHistory, EM_REPLACESEL, 0, (nint)l);
        SendMessage(_chatHistory, EM_SCROLLCARET, 0, 0);
    }

    private string Tooltip()
    {
        if (_status is null) return "DeviceHaven: agent not running";
        if (!_status.Enrolled) return "DeviceHaven: not set up yet";
        if (_status.Restart is { Initiated: false }) return "DeviceHaven: restart needed";
        return _status.Connected ? "DeviceHaven: connected" : "DeviceHaven: can't reach the server";
    }

    private void UpdateIcon()
    {
        var wanted = _status?.ShowTrayIcon ?? true;
        var data = NewIconData();
        if (!wanted)
        {
            if (_iconShown) Shell_NotifyIcon(NIM_DELETE, &data);
            _iconShown = false;
            return;
        }

        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        Copy(Tooltip(), data.szTip, 128);
        if (!_iconShown)
        {
            _iconShown = Shell_NotifyIcon(NIM_ADD, &data);
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, &data);
        }
        else
        {
            Shell_NotifyIcon(NIM_MODIFY, &data);
        }
    }

    private NOTIFYICONDATAW NewIconData() => new()
    {
        cbSize = (uint)sizeof(NOTIFYICONDATAW),
        hWnd = _hwnd,
        uID = 1,
    };

    private void ShowBalloon(string title, string message)
    {
        if (!_iconShown) return;
        var data = NewIconData();
        data.uFlags = NIF_INFO;
        data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON;
        data.hBalloonIcon = _largeIcon;
        Copy(title, data.szInfoTitle, 64);
        Copy(message, data.szInfo, 256);
        Shell_NotifyIcon(NIM_MODIFY, &data);
    }

    // ---------- Notifications ----------

    private void ShowNewNotifications(TrayStatus status)
    {
        var fresh = status.Notifications
            .Where(n => !_seen.Contains(n.Id) && n.CreatedAt > DateTimeOffset.UtcNow.AddDays(-1))
            .ToList();
        if (fresh.Count == 0) return;

        foreach (var n in fresh) _seen.Add(n.Id);
        SaveSeen(status);

        // One pop-up at a time: a restart first, then a message from IT, then the newest of the rest.
        var top = fresh.FirstOrDefault(n => n.Kind == NotificationKinds.Restart)
            ?? fresh.LastOrDefault(n => n.Kind == NotificationKinds.Message)
            ?? fresh[^1];
        var more = fresh.Count > 1 ? $" (+{fresh.Count - 1} more: open DeviceHaven to see them)" : "";
        ShowBalloon(top.Title, top.Message + more);
        if (top.Kind == NotificationKinds.Restart) _lastRestartReminder = DateTimeOffset.UtcNow;
    }

    private void SaveSeen(TrayStatus status)
    {
        // Only remember ids the agent still has, so the file stays small.
        var keep = status.Notifications.Select(n => n.Id).Where(_seen.Contains).Select(g => g.ToString());
        try { File.WriteAllLines(_seenPath, keep); } catch (IOException) { }
    }

    // ---------- Restarts ----------

    /// <summary>
    /// Reminders, never a forced restart: none while a planned time is ahead (bar one ten minutes
    /// before), every few hours (the ring's setting) on the last day before the deadline, and hourly
    /// once it's overdue. The first notice after updates install comes from the agent's notification.
    /// </summary>
    private void RemindAboutRestart(TrayStatus status)
    {
        if (status.Restart is not { Initiated: false } restart) return;
        if (!status.RestartReminders) return; // switched off in the console
        var now = DateTimeOffset.UtcNow;
        var left = restart.Deadline - now;

        if (restart.ScheduledFor is { } planned && planned > now)
        {
            if (planned - now <= TimeSpan.FromMinutes(10) && _plannedWarningFor != planned)
            {
                _plannedWarningFor = planned;
                ShowBalloon("Restarting soon", $"Your PC will restart at {Local(planned)}, as you planned. Save your work.");
            }
            return;
        }
        if (restart.ForceAtDeadline && left <= TimeSpan.FromMinutes(30) && left > TimeSpan.Zero && !_finalWarningShown)
        {
            _finalWarningShown = true;
            AskToRestart();
            return;
        }

        var every = left <= TimeSpan.Zero ? TimeSpan.FromHours(1)
            : left <= TimeSpan.FromDays(1) ? TimeSpan.FromHours(Math.Max(1, restart.ReminderHours))
            : (TimeSpan?)null;
        if (every is null || now - _lastRestartReminder < every) return;
        _lastRestartReminder = now;
        if (left <= TimeSpan.Zero)
            ShowBalloon("Restart overdue", "Updates are waiting for a restart. Click here to restart or pick a time.");
        else
            ShowBalloon("Restart needed", $"Please restart by {Local(restart.Deadline)}. Click here to restart or pick a time.");
    }

    private DateTimeOffset? _plannedWarningFor;

    /// <summary>The restart planner in the app window; the old yes/no box where the window isn't available.</summary>
    private void PlanRestart()
    {
        if (PortalHost.Available) OpenWindow("updates");
        else AskToRestart();
    }

    private void AskToRestart()
    {
        var restart = _status?.Restart;
        if (restart is null) return;
        var when = restart.ForceAtDeadline
            ? $"If it hasn't restarted by {Local(restart.Deadline)}, it will restart after a {RestartRules.ForceWarningMinutes}-minute warning."
            : $"Please restart by {Local(restart.Deadline)}. It won't restart while you're using it.";
        var text = $"{restart.Reason ?? "Your PC needs to restart."}\n\n{when}\n\n" +
                   "Save your work, then choose Yes to restart now, or No to restart later.";
        if (MessageBox(_hwnd, text, "DeviceHaven: restart needed", MB_YESNO | MB_ICONWARNING | MB_SETFOREGROUND | MB_TOPMOST) == IDYES)
        {
            var reply = AgentPipeClient.Send(new TrayRequest(TrayActions.RestartNow));
            if (reply is not { Ok: true })
                MessageBox(_hwnd, "The DeviceHaven agent isn't responding, so it couldn't restart this PC. Please restart from the Start menu.",
                    Caption, MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
    }

    // ---------- Menu and windows ----------

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (PortalHost.Available)
        {
            AppendMenu(menu, MF_STRING, MenuOpen, $"Open {(_status?.AppName ?? "DeviceHaven").Replace("&", "&&", StringComparison.Ordinal)}");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
        }
        AppendMenu(menu, MF_STRING | MF_GRAYED, 0, Tooltip().Replace("DeviceHaven: ", "Status: ", StringComparison.Ordinal));
        if (_status?.LastCheckIn is { } last)
            AppendMenu(menu, MF_STRING | MF_GRAYED, 0, $"Last check-in: {Ago(last)}");
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        if (_status?.Restart is { Initiated: false }) AppendMenu(menu, MF_STRING, MenuRestart, PortalHost.Available ? "Restart or pick a time…" : "Restart now…");

        // Self-service: apps your IT admin offers. Picking one asks the server, which checks it again.
        var apps = _status?.SelfService ?? [];
        var busy = _status?.AppsInProgress ?? [];
        nint appsMenu = 0;
        if (apps.Count > 0 || busy.Count > 0)
        {
            appsMenu = CreatePopupMenu();
            foreach (var name in busy) AppendMenu(appsMenu, MF_STRING | MF_GRAYED, 0, $"Installing {name}…");
            if (busy.Count > 0 && apps.Count > 0) AppendMenu(appsMenu, MF_SEPARATOR, 0, null);
            for (var i = 0; i < apps.Count && i < 100; i++)
                AppendMenu(appsMenu, MF_STRING, (nuint)(MenuAppBase + i), apps[i].Name.Replace("&", "&&", StringComparison.Ordinal));
            AppendMenu(menu, MF_POPUP, (nuint)appsMenu, "Install software");
        }
        AppendMenu(menu, MF_STRING, MenuRecent, "Recent notifications");
        AppendMenu(menu, MF_STRING, MenuAbout, "About DeviceHaven");

        POINT p;
        GetCursorPos(&p);
        SetForegroundWindow(_hwnd);
        var choice = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, p.X, p.Y, _hwnd, 0);
        PostMessage(_hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);   // also destroys the apps submenu attached to it

        if (choice >= MenuAppBase && choice - MenuAppBase < apps.Count)
        {
            RequestApp(apps[choice - MenuAppBase]);
            return;
        }

        switch (choice)
        {
            case MenuRestart: PlanRestart(); break;
            case MenuRecent: OpenWindow("notifications"); break;
            case MenuOpen: OpenWindow("home"); break;
            case MenuAbout:
                MessageBox(_hwnd, $"DeviceHaven Endpoint Management\nEvery Device. One Platform.\n\nTray version {Version()}\nThis PC: {Environment.MachineName}",
                    Caption, MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND);
                break;
        }
    }

    private void RequestApp(CatalogApp app)
    {
        var ask = $"Install {app.Name}?\n\nIt installs in the background, so you can keep working. You'll get a notification when it's ready.";
        if (MessageBox(_hwnd, ask, Caption, MB_YESNO | MB_ICONINFORMATION | MB_SETFOREGROUND) != IDYES) return;
        var reply = AgentPipeClient.Send(new TrayRequest(TrayActions.InstallApp, AppId: app.Id));
        if (reply is not { Ok: true })
        {
            MessageBox(_hwnd, reply?.Message ?? "The DeviceHaven agent isn't responding. Try again in a minute.", Caption,
                MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
        Poll();
    }

    private void ShowStatusWindow()
    {
        Poll();
        var s = _status;
        var text = s is null
            ? "The DeviceHaven agent isn't running on this PC right now."
            : $"Status: {Tooltip()[13..]}\n" +
              $"This PC: {s.DeviceName}\n" +
              $"Server: {s.ServerUrl ?? "not set"}\n" +
              $"Last check-in: {(s.LastCheckIn is { } l ? Ago(l) : "never")}\n" +
              (s.ConnectionProblem is { } problem ? $"\nWhy it can't connect: {problem}\n\n" : "") +
              (s.Restart is { Initiated: false } r ? $"Restart needed by {Local(r.Deadline)}\n" : "") +
              "\nRecent notifications:\n" +
              (s.Notifications.Count == 0
                  ? "None"
                  : string.Join("\n", s.Notifications.TakeLast(5).Reverse().Select(n => $"• {Local(n.CreatedAt)}  {n.Title}: {n.Message}")));
        MessageBox(_hwnd, text, Caption, MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND);
    }

    private static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("ddd MMM d, h:mm tt", CultureInfo.CurrentCulture);

    private static string Ago(DateTimeOffset t)
    {
        var mins = (DateTimeOffset.UtcNow - t).TotalMinutes;
        return mins < 1 ? "just now" : mins < 60 ? $"{(int)mins} min ago" : Local(t);
    }

    private static string Version() =>
        typeof(TrayApp).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
