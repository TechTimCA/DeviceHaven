using System.Runtime.InteropServices;

namespace DeviceHaven.Tray;

/// <summary>The extra Windows APIs the app window and tray panel need.</summary>
internal static unsafe partial class Native
{
    public const uint WM_SIZE = 0x0005, WM_MOVE = 0x0003, WM_ACTIVATE = 0x0006, WM_SETICON = 0x0080, WM_DPICHANGED = 0x02E0,
        WM_GETMINMAXINFO = 0x0024, WM_SYSCOMMAND = 0x0112;
    public const uint WS_OVERLAPPEDWINDOW = 0x00CF0000, WS_THICKFRAME = 0x00040000, WS_CLIPCHILDREN = 0x02000000;
    public const int SW_SHOWNORMAL = 1, SW_RESTORE = 9;
    public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const nint HWND_MESSAGE = -3, HWND_TOPMOST = -1;
    public const int IDC_ARROW = 32512;

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    public static partial int GetMessage(MSG* msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(nint hwnd, RECT* rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial nint MonitorFromPoint(POINT point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    public static partial nint KillTimer(nint hwnd, nuint id);

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateSolidBrush(uint color);

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint ShellExecute(nint hwnd, string? verb, string file, string? parameters, string? directory, int show);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalMemoryStatusEx(MEMORYSTATUSEX* status);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSystemPowerStatus(SYSTEM_POWER_STATUS* status);

    [LibraryImport("secur32.dll", EntryPoint = "GetUserNameExW")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool GetUserNameEx(int format, char* name, uint* size);

    /// <summary>The signed-in person's full name (for "Good morning, Amira"), if Windows knows it.</summary>
    public static string? DisplayName()
    {
        try
        {
            var buffer = stackalloc char[256];
            uint size = 256;
            return GetUserNameEx(3 /* NameDisplay */, buffer, &size) && size > 0 ? new string(buffer, 0, (int)size) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
