using DeviceHaven.Tray;

// Sharp on high-DPI screens, and true pixel sizes for remote screen sessions.
DeviceHaven.Tray.Native.SetProcessDpiAwarenessContext(-4);   // per-monitor aware v2

// The screen part of a remote session, started by the agent as SYSTEM in this session
// so it can also see the sign-in screen and admin prompts. No icon, no windows.
if (args is ["--screen", var id] && Guid.TryParse(id, out var sessionId))
{
    using var done = new ManualResetEventSlim();
    new RemoteSession(sessionId, (_, _) => { }, done.Set, RemoteSessionRole.Screen).Start();
    done.Wait();
    return;
}

// One tray icon per signed-in user. Opening DeviceHaven again (from the Start
// menu) asks the running copy to show its status window instead.
using var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DeviceHaven.Tray.Show", out _);
using var single = new Mutex(true, @"Local\DeviceHaven.Tray", out var first);
if (!first)
{
    showRequested.Set();
    return;
}

new TrayApp().Run(showRequested);
