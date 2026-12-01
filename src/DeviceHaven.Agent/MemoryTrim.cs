using System.Runtime.InteropServices;

namespace DeviceHaven.Agent;

/// <summary>
/// Gives memory back to Windows while the agent is idle: a full garbage collection that
/// returns free heap, unloads COM libraries nobody is using (WMI, Windows Update), and lets
/// Windows page out what the agent isn't touching. Runs at most once a minute.
/// </summary>
internal static partial class MemoryTrim
{
    private static long _lastTicks;

    public static void WhenIdle()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastTicks) < 60_000) return;
        Interlocked.Exchange(ref _lastTicks, now);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            CoFreeUnusedLibrariesEx(0, 0);
            EmptyWorkingSet(-1);   // -1 = this process
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [LibraryImport("ole32.dll")]
    private static partial void CoFreeUnusedLibrariesEx(uint unloadDelay, uint reserved);

    [LibraryImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(nint process);
}
