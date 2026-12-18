using DeviceHaven.Tray;

// Sharp on high-DPI screens, and true pixel sizes for remote screen sessions.
DeviceHaven.Tray.Native.SetProcessDpiAwarenessContext(-4);   // per-monitor aware v2

// A program this PC's group blocks: Windows starts this instead of it (Image File Execution
// Options), with the program's path after --blocked. Say so, and stop.
if (args is ["--blocked", var blockedPath, ..])
{
    string name;
    try { name = System.Diagnostics.FileVersionInfo.GetVersionInfo(blockedPath).FileDescription is { Length: > 0 } d ? d.Trim() : Path.GetFileNameWithoutExtension(blockedPath); }
    catch (Exception ex) when (ex is FileNotFoundException or ArgumentException) { name = Path.GetFileNameWithoutExtension(blockedPath); }
    DeviceHaven.Tray.Native.MessageBox(0, $"{name} is blocked on this PC.\n\nYour IT administrator has turned it off. Ask them if you need it.", "DeviceHaven",
        0x40 | 0x10000 | 0x40000);   // information icon, in front of other windows
    return;
}

// Build check: can this PC capture the screen and make JPEGs for remote sessions?
if (args is ["--selftest-screen", var resultPath])
{
    Environment.ExitCode = RemoteSession.SelfTest(resultPath);
    return;
}

// Build check: can this PC show the app window? Saves a picture of each page.
if (args is ["--selftest-portal", var portalResult])
{
    Environment.ExitCode = PortalSelfTest.Run(portalResult);
    return;
}

// The screen part of a remote session, started by the agent as SYSTEM in this session
// so it can also see the sign-in screen and admin prompts. No icon, no windows.
if (args is ["--screen", var id] && Guid.TryParse(id, out var sessionId))
{
    using var done = new ManualResetEventSlim();
    new RemoteSession(sessionId, (_, _) => { }, done.Set, RemoteSessionRole.Screen).Start();
    done.Wait();
    return;
}

// "--open home" (the desktop icon and Start menu) opens the app window at that page.
string? openPage = args is ["--open", var p, ..] ? p : null;

// One tray icon per signed-in user. Opening DeviceHaven again (from the desktop icon or
// the Start menu) asks the running copy to open its window instead.
using var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DeviceHaven.Tray.Show", out _);
using var single = new Mutex(true, @"Local\DeviceHaven.Tray", out var first);
if (!first)
{
    TrayApp.RequestPage(openPage ?? "home");
    showRequested.Set();
    return;
}

new TrayApp().Run(showRequested, openPage);
