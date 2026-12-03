using DeviceHaven.Shared;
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

    /// <summary>Starts reinstalling Windows keeping people's files; the agent's installer is already in <paramref name="folder"/>.</summary>
    (bool Ok, string Result) StartRefresh(string folder, RefreshPayload payload) => (false, "Refreshing needs Windows.");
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

    /// <summary>
    /// Reset this PC, keeping files: Windows reinstalls itself from its own copy, keeping C:\Users. Apps (the agent
    /// too) go, so before it starts, C:\Recovery\OEM gets what puts the agent back: Windows runs ResetConfig.xml's
    /// command after the reset, which leaves a SetupComplete.cmd that installs the agent with a fresh enrolment code.
    /// </summary>
    public (bool Ok, string Result) StartRefresh(string folder, RefreshPayload payload)
    {
        var oem = Path.GetDirectoryName(folder)!;
        File.WriteAllText(Path.Combine(folder, "SetupComplete-DeviceHaven.cmd"),
            "\r\nmsiexec.exe /i \"%WINDIR%\\Setup\\DeviceHaven\\DeviceHaven-Agent.msi\" /qn /norestart " +
            $"SERVERURL=\"{payload.ServerUrl}\" FINGERPRINT=\"{payload.Fingerprint}\" ENROLLCODE=\"{payload.EnrollCode}\"\r\n" +
            "del /q \"%WINDIR%\\Setup\\DeviceHaven\\DeviceHaven-Agent.msi\"\r\n");
        // Runs in the recovery environment right after the new Windows is laid down; %TARGETOS% is its Windows folder.
        File.WriteAllText(Path.Combine(folder, "after-reset.cmd"), """
            @echo off
            mkdir "%TARGETOS%\Setup\Scripts" 2>nul
            mkdir "%TARGETOS%\Setup\DeviceHaven" 2>nul
            copy /y "%~dp0DeviceHaven-Agent.msi" "%TARGETOS%\Setup\DeviceHaven\DeviceHaven-Agent.msi" >nul
            type "%~dp0SetupComplete-DeviceHaven.cmd" >> "%TARGETOS%\Setup\Scripts\SetupComplete.cmd"
            rd /s /q "%~dp0"
            """.Replace("\n", "\r\n", StringComparison.Ordinal));
        AddResetStep(Path.Combine(oem, "ResetConfig.xml"));

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);   // the check-in that reports this goes first
            const string script = """
                $ErrorActionPreference = 'Stop'
                $namespace = 'root\cimv2\mdm\dmmap'
                $wipe = Get-CimInstance -Namespace $namespace -ClassName 'MDM_RemoteWipe' -Filter "ParentID='./Vendor/MSFT' and InstanceID='RemoteWipe'"
                $session = New-CimSession
                $params = New-Object Microsoft.Management.Infrastructure.CimMethodParametersCollection
                $params.Add([Microsoft.Management.Infrastructure.CimMethodParameter]::Create('param', '', 'String', 'In'))
                $session.InvokeMethod($namespace, $wipe, 'doWipePersistUserDataMethod', $params) | Out-Null
                'Refresh started'
                """;
            var (exit, output) = WindowsMonitor.RunPowerShell(script, TimeSpan.FromMinutes(5));
            if (exit == 0) log.LogWarning("Refresh (keeping files) started");
            else log.LogError("Refresh failed to start: {Output}", output);
        });
        return (true, "Reinstalling Windows in a minute, keeping people's files. Apps and settings are removed; the agent puts itself back and enrols again.");
    }

    /// <summary>Adds the DeviceHaven step to ResetConfig.xml, keeping any the PC maker put there.</summary>
    public static void AddResetStep(string path)
    {
        System.Xml.Linq.XDocument doc;
        try { doc = File.Exists(path) ? System.Xml.Linq.XDocument.Load(path) : new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Reset")); }
        catch (System.Xml.XmlException) { doc = new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Reset")); }
        var root = doc.Root!;
        if (!root.Elements("Run").Any(r => (string?)r.Element("Path") == @"DeviceHaven\after-reset.cmd"))
            root.Add(new System.Xml.Linq.XElement("Run", new System.Xml.Linq.XAttribute("Phase", "BasicReset_AfterImageApply"),
                new System.Xml.Linq.XElement("Path", @"DeviceHaven\after-reset.cmd"), new System.Xml.Linq.XElement("Duration", "2")));
        doc.Save(path);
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
