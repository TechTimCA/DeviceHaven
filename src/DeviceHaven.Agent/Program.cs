using DeviceHaven.Shared;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Updates;

// Command-line setup, used by the installer:
//   DeviceHaven.Agent.exe configure --server https://server:8443 --fingerprint AB:CD:.. --code XXXX-XXXX-XXXX-XXXX
if (args.Length > 0 && args[0].Equals("configure", StringComparison.OrdinalIgnoreCase))
{
    return Setup.Configure(args[1..], new AgentStore());
}
if (args.Length > 0 && args[0] is "--version" or "version")
{
    Console.WriteLine($"DeviceHaven agent {AgentInfo.Version} ({AgentInfo.Runtime})");
    return 0;
}
// Linux: devicehaven-agent uninstall takes the agent off this computer (service, program and data).
if (args.Length > 0 && args[0].Equals("uninstall", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsLinux())
{
    return DeviceHaven.Agent.Linux.LinuxSetup.Uninstall(args[1..]);
}

if (args.Length > 0 && args[0].Equals("uninstall", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsMacOS())
{
    return DeviceHaven.Agent.Mac.MacSetup.Uninstall(args[1..]);
}

// The program's own folder, not the working directory: services start in "/", and .NET watches its content root
// for settings changes, which on Linux means a watch on every folder of the disk (minutes, or forever, on a big server).
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "DeviceHavenAgent");
builder.Services.AddSystemd();   // Linux: log lines the journal understands, and a clean stop when systemd asks
builder.Services.AddSingleton(new AgentStore());
builder.Services.AddSingleton(sp => InventoryCollectorFactory.Create(sp.GetRequiredService<ILoggerFactory>()));
#pragma warning disable CA1416 // Each part runs behind an OperatingSystem check; the analyzer doesn't follow it into the lambdas.
if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
{
    if (OperatingSystem.IsMacOS())
    {
        builder.Services.AddHostedService<DeviceHaven.Agent.Mac.MacScreenKeeper>();
        builder.Services.AddHostedService<DeviceHaven.Agent.Mac.MacNotices>();
        builder.Services.AddHostedService<DeviceHaven.Agent.Mac.MacAppServer>();
    }
    builder.Services.AddSingleton<IRemoteTools>(sp => OperatingSystem.IsMacOS()
        ? new DeviceHaven.Agent.Mac.MacRemoteTools(sp.GetRequiredService<AgentStore>().DataDirectory, sp.GetRequiredService<ILogger<DeviceHaven.Agent.Mac.MacRemoteTools>>())
        : new DeviceHaven.Agent.Linux.LinuxRemoteTools(sp.GetRequiredService<AgentStore>().DataDirectory, sp.GetRequiredService<ILogger<DeviceHaven.Agent.Linux.LinuxRemoteTools>>()));
    builder.Services.AddSingleton<Func<ServerClient>>(sp =>
    {
        var store = sp.GetRequiredService<AgentStore>();
        return () =>
        {
            var config = store.LoadConfig();
            return new ServerClient(store.ReadState().ActiveServerUrl ?? config.ServerUrl!, config.Fingerprint!);
        };
    });
}
builder.Services.AddSingleton<IUpdateService, UpdateService>();
builder.Services.AddSingleton<ISystemActions, SystemActions>();
if (OperatingSystem.IsWindows())
{
    // A signal the tray apps wait on, so a remote request reaches them at once (any signed-in user may wait on it).
    var wakeSecurity = new System.Security.AccessControl.EventWaitHandleSecurity();
    wakeSecurity.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
        new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null),
        System.Security.AccessControl.EventWaitHandleRights.Synchronize, System.Security.AccessControl.AccessControlType.Allow));
    wakeSecurity.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
        new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
        System.Security.AccessControl.EventWaitHandleRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
    try
    {
        var wake = System.Threading.EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, RemoteProtocol.TrayWakeEvent, out _, wakeSecurity);
        RemoteHost.WakeTray = () =>
        {
            wake.Set();
            _ = Task.Delay(3000).ContinueWith(_ => wake.Reset(), TaskScheduler.Default);
        };
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { }

    builder.Services.AddSingleton(sp =>
    {
        var store = sp.GetRequiredService<AgentStore>();
        return new PackageInstaller(store, new WindowsInstalledPrograms(), () =>
        {
            var config = store.LoadConfig();
            return new ServerClient(store.ReadState().ActiveServerUrl ?? config.ServerUrl!, config.Fingerprint!);
        }, sp.GetRequiredService<ILogger<PackageInstaller>>());
    });
    builder.Services.AddSingleton(sp =>
    {
        var store = sp.GetRequiredService<AgentStore>();
        // Image transfers are big: no overall time limit (a stalled download still gives up after 2 minutes).
        return new ImageBuilder(store, () =>
        {
            var config = store.LoadConfig();
            return new ServerClient(store.ReadState().ActiveServerUrl ?? config.ServerUrl!, config.Fingerprint!, timeout: Timeout.InfiniteTimeSpan);
        }, sp.GetRequiredService<ILogger<ImageBuilder>>());
    });
    builder.Services.AddSingleton<IPcSecurity, WindowsPcSecurity>();
    builder.Services.AddSingleton<WindowsMonitor>();
    builder.Services.AddSingleton<IMonitor>(sp => sp.GetRequiredService<WindowsMonitor>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WindowsMonitor>());
    builder.Services.AddSingleton<WindowsLostDevice>();
    builder.Services.AddSingleton<ILostDevice>(sp => sp.GetRequiredService<WindowsLostDevice>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WindowsLostDevice>());
    builder.Services.AddHostedService<AdminGrantExpiry>();
    builder.Services.AddSingleton<IVendorUpdates, VendorUpdates>();
    builder.Services.AddSingleton<Func<ServerClient>>(sp =>
    {
        var store = sp.GetRequiredService<AgentStore>();
        return () =>
        {
            var config = store.LoadConfig();
            return new ServerClient(store.ReadState().ActiveServerUrl ?? config.ServerUrl!, config.Fingerprint!);
        };
    });
    builder.Services.AddSingleton<IRemoteTools>(sp => new WindowsRemoteTools(
        sp.GetRequiredService<AgentStore>().DataDirectory, sp.GetRequiredService<ILogger<WindowsRemoteTools>>()));
}
#pragma warning restore CA1416
builder.Services.AddSingleton<CommandRunner>();
builder.Services.AddHostedService(sp => new AgentWorker(
    sp.GetRequiredService<AgentStore>(),
    sp.GetRequiredService<IInventoryCollector>(),
    sp.GetRequiredService<ILogger<AgentWorker>>(),
    installerSettings: OperatingSystem.IsWindows() ? new RegistryPendingConfigSource() : null,
    runner: sp.GetRequiredService<CommandRunner>(),
    system: sp.GetRequiredService<ISystemActions>(),
    selfUpdater: new SelfUpdater(sp.GetRequiredService<AgentStore>(),
        OperatingSystem.IsWindows() ? new MsiAgentInstaller()
            : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? new UnixAgentInstaller(sp.GetRequiredService<ILogger<SelfUpdater>>()) : null,
        sp.GetRequiredService<ILogger<SelfUpdater>>()),
    security: sp.GetService<IPcSecurity>(),
    monitor: sp.GetService<IMonitor>()));
if (OperatingSystem.IsWindows()) builder.Services.AddHostedService<TrayPipeServer>();

builder.Build().Run();
return 0;
