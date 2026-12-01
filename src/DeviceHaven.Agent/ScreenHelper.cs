using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>
/// The screen part of a remote session, run as SYSTEM in the PC's console session so it can see and
/// use the sign-in screen, the lock screen and admin (UAC) prompts as well as the desktop. It's the
/// tray app started with --screen; it opens no windows and ends with the session.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class ScreenHelper
{
    /// <summary>The session shown on the PC's own screen, or null when there's none (no one at the console).</summary>
    public static int? ConsoleSession()
    {
        var id = WTSGetActiveConsoleSessionId();
        return id == 0xFFFFFFFF ? null : (int)id;
    }

    /// <summary>Who is signed in to that session, or null at the sign-in screen.</summary>
    public static string? SignedInUser(int session)
    {
        if (!WTSQuerySessionInformationW(0, session, 5 /* WTSUserName */, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer) is { Length: > 0 } name ? name : null; }
        finally { WTSFreeMemory(buffer); }
    }

    /// <summary>True when the session is locked (the person stepped away).</summary>
    public static bool IsLocked(int session)
    {
        if (!WTSQuerySessionInformationW(0, session, 25 /* WTSSessionInfoEx */, out var buffer, out _)) return false;
        try
        {
            // WTSINFOEXW: Level, then WTSINFOEX_LEVEL1_W { SessionId, SessionState, SessionFlags, ... }
            var flags = Marshal.ReadInt32(buffer, 12);
            var build = Environment.OSVersion.Version.Build;
            // Windows 7 and Server 2008 R2 report these the wrong way round; everything since is right.
            return build < 9200 ? flags == 1 : flags == 0;
        }
        finally { WTSFreeMemory(buffer); }
    }

    /// <summary>Starts the tray app as SYSTEM in the given session. Returns null if it couldn't start.</summary>
    public static Process? Start(int session, string arguments, ILogger log)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "DeviceHaven.Tray.exe");
        if (!File.Exists(exe)) return null;
        nint own = 0, primary = 0;
        try
        {
            const uint TOKEN_ALL_ACCESS = 0xF01FF;
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ALL_ACCESS, out own)
                || !DuplicateTokenEx(own, 0x02000000 /* MAXIMUM_ALLOWED */, 0, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out primary))
                throw new System.ComponentModel.Win32Exception();
            var id = session;
            if (!SetTokenInformation(primary, 12 /* TokenSessionId */, ref id, 4)) throw new System.ComponentModel.Win32Exception();

            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = "winsta0\\default" };
            const uint CREATE_NO_WINDOW = 0x08000000;
            if (!CreateProcessAsUserW(primary, exe, $"\"{exe}\" {arguments}", 0, 0, false, CREATE_NO_WINDOW, 0, Path.GetDirectoryName(exe), ref si, out var pi))
                throw new System.ComponentModel.Win32Exception();
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return Process.GetProcessById(pi.dwProcessId);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
        {
            log.LogWarning(ex, "Couldn't start the remote screen helper in session {Session}", session);
            return null;
        }
        finally
        {
            if (primary != 0) CloseHandle(primary);
            if (own != 0) CloseHandle(own);
        }
    }

    /// <summary>
    /// Sends Ctrl+Alt+Del, as if pressed on the PC's keyboard. Windows only accepts it from a
    /// service when its "software Secure Attention Sequence" setting allows services, so that's switched on if needed.
    /// </summary>
    public static bool SendCtrlAltDel(ILogger log)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
            var current = key.GetValue("SoftwareSASGeneration") as int? ?? 0;
            if ((current & 1) == 0)
            {
                key.SetValue("SoftwareSASGeneration", current | 1, RegistryValueKind.DWord);
                log.LogInformation("Allowed services to send Ctrl+Alt+Del (SoftwareSASGeneration = {Value})", current | 1);
            }
            SendSAS(false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
        {
            log.LogWarning(ex, "Ctrl+Alt+Del couldn't be sent");
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(nint server, int session, int infoClass, out nint buffer, out int bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(nint token, uint access, nint attributes, int level, int type, out nint newToken);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(nint token, int infoClass, ref int info, int length);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(nint token, string application, string commandLine, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? directory, ref STARTUPINFOW startup, out PROCESS_INFORMATION info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("sas.dll")]
    private static partial void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}
