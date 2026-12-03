using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeviceHaven.Agent;

/// <summary>
/// Starts the tray app for everyone signed in, after the agent has updated
/// itself (the update closes the old tray). Runs each copy as that user, in
/// their own desktop session; the agent never shows anything itself.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TrayLauncher
{
    public static void EnsureRunning(ILogger log)
    {
        var tray = Path.Combine(AppContext.BaseDirectory, "DeviceHaven.Tray.exe");
        if (!File.Exists(tray)) return;
        var running = Process.GetProcessesByName("DeviceHaven.Tray").Select(p => { using (p) return p.SessionId; }).ToHashSet();

        foreach (var session in ActiveSessions())
        {
            if (running.Contains(session)) continue;
            try { StartAsUser(session, tray); log.LogInformation("Started the tray app in session {Session}", session); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                log.LogDebug(ex, "Couldn't start the tray app in session {Session}", session);
            }
        }
    }

    /// <summary>Someone has a session at the PC or over Remote Desktop (locked counts).</summary>
    internal static bool AnyoneSignedIn() => ActiveSessions().Count > 0;

    private static List<int> ActiveSessions()
    {
        var list = new List<int>();
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count)) return list;
        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                if (info.State == 0 /* WTSActive */ && info.SessionId != 0) list.Add(info.SessionId);
            }
        }
        finally { WTSFreeMemory(buffer); }
        return list;
    }

    private static void StartAsUser(int session, string exe)
    {
        if (!WTSQueryUserToken(session, out var token)) throw new System.ComponentModel.Win32Exception();
        var env = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero;
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = "winsta0\\default" };
            const uint CREATE_UNICODE_ENVIRONMENT = 0x400, CREATE_NO_WINDOW = 0x08000000;
            if (!CreateProcessAsUserW(token, exe, $"\"{exe}\"", IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW, env, Path.GetDirectoryName(exe), ref si, out var pi))
                throw new System.ComponentModel.Win32Exception();
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO { public int SessionId; public IntPtr WinStationName; public int State; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string application, string commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFOW startup, out PROCESS_INFORMATION info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
