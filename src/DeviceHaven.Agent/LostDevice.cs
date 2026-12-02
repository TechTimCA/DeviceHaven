using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>A lost or stolen PC: lost mode (reversible) and resetting it to factory settings (not).</summary>
public interface ILostDevice
{
    void Enter(string message);
    void Leave();

    /// <summary>The PC will ask for its BitLocker recovery key when it next starts; it restarts in a minute.</summary>
    (bool Ok, string Result) BitLockerLock();

    /// <summary>Starts resetting Windows in a minute, after the server has heard it's happening.</summary>
    (bool Ok, string Result) StartWipe();
}

/// <summary>
/// While lost mode is on, the sign-in screen shows the message first (the "legal notice"), and anyone
/// who signs in is disconnected again within a few seconds, so the PC can't be used but stays online
/// for DeviceHaven (its address, a wipe). It's saved in the agent's state, so it carries on after a restart.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsLostDevice(AgentStore store, ILogger<WindowsLostDevice> log) : BackgroundService, ILostDevice
{
    private const string SystemPolicies = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    public void Enter(string message)
    {
        var state = store.ReadState();
        string? oldCaption = state.Lost?.OldCaption, oldText = state.Lost?.OldText;
        using var key = Registry.LocalMachine.CreateSubKey(SystemPolicies, true);
        if (state.Lost is null)
        {
            oldCaption = key.GetValue("legalnoticecaption") as string;
            oldText = key.GetValue("legalnoticetext") as string;
        }
        key.SetValue("legalnoticecaption", "This PC has been reported lost", RegistryValueKind.String);
        key.SetValue("legalnoticetext", message, RegistryValueKind.String);
        store.Update(s => s.Lost = new LostState(message, state.Lost?.Since ?? DateTimeOffset.UtcNow, oldCaption, oldText));
        log.LogWarning("Lost mode is on");
        LockOutEveryone();
    }

    public void Leave()
    {
        var lost = store.ReadState().Lost;
        if (lost is null) return;
        using (var key = Registry.LocalMachine.CreateSubKey(SystemPolicies, true))
        {
            if (string.IsNullOrEmpty(lost.OldCaption)) key.DeleteValue("legalnoticecaption", false); else key.SetValue("legalnoticecaption", lost.OldCaption);
            if (string.IsNullOrEmpty(lost.OldText)) key.DeleteValue("legalnoticetext", false); else key.SetValue("legalnoticetext", lost.OldText);
        }
        store.Update(s => s.Lost = null);
        log.LogWarning("Lost mode is off");
    }

    public (bool Ok, string Result) BitLockerLock()
    {
        var system = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        var (exit, output) = Run("manage-bde.exe", $"-forcerecovery {system}");
        if (exit != 0) return (false, $"BitLocker couldn't be locked: {output.Trim()}");
        Run("shutdown.exe", "/r /f /t 60 /c \"This PC has been reported lost.\"");
        return (true, "Locked with BitLocker: it restarts in a minute and asks for its recovery key");
    }

    public (bool Ok, string Result) StartWipe()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);   // the check-in that reports this goes first
            // The same reset Intune uses: Windows removes every account, file and app and starts again.
            const string script = """
                $ErrorActionPreference = 'Stop'
                $namespace = 'root\cimv2\mdm\dmmap'
                $wipe = Get-CimInstance -Namespace $namespace -ClassName 'MDM_RemoteWipe' -Filter "ParentID='./Vendor/MSFT' and InstanceID='RemoteWipe'"
                $session = New-CimSession
                $params = New-Object Microsoft.Management.Infrastructure.CimMethodParametersCollection
                $params.Add([Microsoft.Management.Infrastructure.CimMethodParameter]::Create('param', '', 'String', 'In'))
                $session.InvokeMethod($namespace, $wipe, 'doWipeProtectedMethod', $params) | Out-Null
                'Reset started'
                """;
            var (exit, output) = WindowsMonitor.RunPowerShell(script, TimeSpan.FromMinutes(5));
            if (exit == 0) log.LogWarning("Factory reset started");
            else log.LogError("Factory reset failed to start: {Output}", output);
        });
        return (true, "Resetting to factory settings in a minute. The PC removes everything, then restarts into Windows set-up.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (store.ReadState().Lost is not null) LockOutEveryone();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log.LogWarning(ex, "Lost mode check failed"); }
            await Task.Delay(TimeSpan.FromSeconds(4), stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Disconnects every signed-in session: they go back to the sign-in screen (work isn't lost).</summary>
    private void LockOutEveryone()
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count)) return;
        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + i * size);
                if (info.State == 0 /* active */ && info.SessionId != 0 && WTSDisconnectSession(IntPtr.Zero, info.SessionId, false))
                    log.LogInformation("Lost mode: locked out session {Session}", info.SessionId);
            }
        }
        finally { WTSFreeMemory(buffer); }
    }

    private static (int Exit, string Output) Run(string exe, string arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process is null) return (-1, $"{exe} didn't start");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(60_000);
        return (process.HasExited ? process.ExitCode : -1, output);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo { public int SessionId; public IntPtr WinStationName; public int State; }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSDisconnectSession(IntPtr server, int sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);
}
