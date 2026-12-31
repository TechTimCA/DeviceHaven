using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using DeviceHaven.Server;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Host.UseWindowsService(o => o.ServiceName = "DeviceHavenServer");
// Command-line tools (setup-code, fingerprint...) print only their answer.
if (args.Length > 0 && ServerCli.IsCommand(args[0])) builder.Logging.ClearProviders();
// Linux has no DPAPI: the keys are protected by the locked data folder instead, so this warning is expected.
if (!OperatingSystem.IsWindows())
    builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager", LogLevel.Error);
builder.Host.UseSystemd();   // Linux (the .deb): proper start-up and shutdown under systemd
if (OperatingSystem.IsWindows() && !builder.Environment.IsEnvironment("Testing"))
    builder.Configuration.AddInMemoryCollection(ServerInstallerSettings.ReadFromRegistry());
// Linux: settings live in /etc/devicehaven/server.json (kept across upgrades).
if (OperatingSystem.IsLinux() && !builder.Environment.IsEnvironment("Testing"))
    builder.Configuration.AddJsonFile("/etc/devicehaven/server.json", optional: true, reloadOnChange: false)
        .AddEnvironmentVariables();

builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection(ServerOptions.Section));
var options = builder.Configuration.GetSection(ServerOptions.Section).Get<ServerOptions>() ?? new ServerOptions();
var dataDirectory = options.ResolveDataDirectory();

// A restore chosen in the console (or with the restore command) is put in place before anything opens the files.
var restoredFrom = args.Length > 0 && ServerCli.IsCommand(args[0]) ? null : BackupService.ApplyPendingRestore(dataDirectory);

// Keys that protect the certificate password. On Windows they are themselves
// encrypted with the machine's DPAPI key, so copying the folder isn't enough.
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("DeviceHaven.Server")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new Database(dataDirectory));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<PasskeyChallenges>();
builder.Services.AddSingleton<SetupCode>();

// Alerts: Discord, Teams, webhooks (Home Assistant etc.) and email. Nothing is sent until you add a destination.
builder.Services.AddHttpClient(AlertSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<AlertDestinations>();
builder.Services.AddSingleton<IAlertSender, AlertSender>();
builder.Services.AddSingleton<AlertMonitor>();
builder.Services.AddSingleton<AutomationEngine>();
builder.Services.AddSingleton<LiveHub>();
builder.Services.AddSingleton<AccessGate>();
builder.Services.AddSingleton<NetworkConfig>();
builder.Services.AddSingleton<WakeService>();
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.BootHelper>();
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.BootAttempts>();
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.WindowsPe>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHaven.Server.Imaging.WindowsPe>());
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.NetworkBoot>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHaven.Server.Imaging.NetworkBoot>());
builder.Services.AddSingleton(new DeviceHaven.Server.Imaging.ImagingFiles(Path.Combine(dataDirectory, "imaging")));
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.DriverCatalogs>();
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.DriverFetches>();
builder.Services.AddHttpClient(DeviceHaven.Server.Imaging.DriverCatalogs.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromMinutes(2);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceHaven");
});
builder.Services.AddSingleton<DeviceHaven.Server.Discovery.INetworkProbe, DeviceHaven.Server.Discovery.SystemNetworkProbe>();
builder.Services.AddHttpClient(DeviceHaven.Server.Discovery.OuiVendors.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromMinutes(2);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceHaven");
});
builder.Services.AddSingleton(sp => new DeviceHaven.Server.Discovery.OuiVendors(Path.Combine(dataDirectory, "discovery"), sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<DeviceHaven.Server.Discovery.OuiVendors>>()));
builder.Services.AddSingleton<DeviceHaven.Server.Discovery.UniFiSource>();
builder.Services.AddSingleton<DeviceHaven.Server.Discovery.NetworkDiscovery>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHaven.Server.Discovery.NetworkDiscovery>());
builder.Services.AddSingleton<DeviceHaven.Server.Security.EscrowService>();
builder.Services.AddSingleton<DeviceHaven.Server.Security.WifiSecrets>();
builder.Services.AddSingleton(sp => new BackupService(dataDirectory, sp.GetRequiredService<Store>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<BackupService>>()));
builder.Services.AddHostedService<BackupScheduler>();
builder.Services.AddSingleton<DeviceDiagnostics>();
builder.Services.AddSingleton(sp => new ServerUpdates(dataDirectory, sp.GetRequiredService<Store>(), sp.GetRequiredService<BackupService>(),
    sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<ServerUpdates>>()));
builder.Services.AddHostedService<ServerUpdateChecker>();
builder.Services.AddHttpClient(ServerUpdates.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<DeviceHaven.Server.Imaging.ImageRebuilder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHaven.Server.Imaging.ImageRebuilder>());
builder.Services.AddSingleton<Scheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
builder.Services.AddSingleton(new PackageFiles(Path.Combine(dataDirectory, "packages"), Math.Clamp(options.PackageMaxMB, 1, 8192) * 1024L * 1024L));
builder.Services.AddSingleton(sp => new Uploads(Path.Combine(dataDirectory, "uploads"), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<ServerAddresses>();
builder.Services.AddSingleton<AgentPackage>();
builder.Services.AddSingleton<AgentUpdateRules>();
builder.Services.AddSingleton<RolloutMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RolloutMonitor>());
builder.Services.AddSingleton<RemoteRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlertMonitor>());
builder.Services.AddHttpClient(DeviceHaven.Server.Vulnerabilities.VulnFeeds.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromMinutes(3);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceHaven/" + (typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0"));
});
builder.Services.AddSingleton<DeviceHaven.Server.Vulnerabilities.VulnFeeds>();
builder.Services.AddHttpClient(DeviceHaven.Server.Security.EntraSignIn.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient("library", c =>
{
    c.Timeout = TimeSpan.FromMinutes(3);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("DeviceHaven");
});
builder.Services.AddSingleton(sp => new DeviceHaven.Server.Software.MacAppLibrary(Path.Combine(dataDirectory, "library"),
    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<DeviceHaven.Server.Software.MacAppLibrary>>()));
builder.Services.AddSingleton(sp => new DeviceHaven.Server.Software.AppLibrary(Path.Combine(dataDirectory, "library"),
    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<DeviceHaven.Server.Software.AppLibrary>>()));
builder.Services.AddSingleton<DeviceHaven.Server.Security.EntraSignIn>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHaven.Server.Vulnerabilities.VulnFeeds>());
builder.Services.AddSingleton(sp => new CertificateProvider(
    dataDirectory, sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<ILogger<CertificateProvider>>()));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, ProtocolJson.Default);
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (context, ct) => new ValueTask(context.HttpContext.Response.WriteAsJsonAsync(
        new ApiError("too_many", "Too many tries from this address. Wait a minute and try again."), ProtocolJson.Default.ApiError, cancellationToken: ct));
    o.AddPolicy(AgentEndpoints.EnrollRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, options.EnrollPerMinute),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    // PCs starting from the network: a handful a minute from one address is plenty.
    o.AddPolicy(DeviceHaven.Server.Endpoints.ImagingEndpoints.BootRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Sign-in attempts: 10 a minute from one address, on top of the per-account lock.
    o.AddPolicy(AuthEndpoints.LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, options.LoginPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// HTTPS only, with the server's own certificate. (Tests use an in-memory server instead.)
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.WebHost.ConfigureKestrel((context, kestrel) =>
    {
        kestrel.AddServerHeader = false;
        kestrel.Limits.MaxRequestBodySize = 1024 * 1024;
        void Https(ListenOptions listen)
        {
            listen.Protocols = HttpProtocols.Http1AndHttp2;
            listen.UseHttps(https =>
            {
                https.ServerCertificate = kestrel.ApplicationServices.GetRequiredService<CertificateProvider>().Certificate;
                https.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
            });
        }
        kestrel.ListenAnyIP(options.Port, Https);
        // Agents-only port, for PCs reporting in over the internet.
        if (options.AgentPort > 0 && options.AgentPort != options.Port) kestrel.ListenAnyIP(options.AgentPort, Https);
    });
}

builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
var app = builder.Build();
// Close live connections first, so stopping the service doesn't wait on them.
app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<LiveHub>().DisconnectAll());

app.Services.GetRequiredService<Database>().Migrate();
app.Services.GetRequiredService<Store>().MoveGroupSettingsToConfigurations();   // 0.12: once
app.Services.GetRequiredService<Store>().MoveGroupUpdatesToRings();             // 0.13.144: once
app.Services.GetRequiredService<Store>().RecordEarlierInstalls();               // 0.13.148: setup runs become installs, once
app.Services.GetRequiredService<NetworkConfig>().Apply();   // the console's network settings, over server.json
if (restoredFrom is not null)
{
    var restoredStore = app.Services.GetRequiredService<Store>();
    restoredStore.Audit("server", "backup.restored", null, $"The files that were replaced are kept in {restoredFrom}");
    restoredStore.RotateAllAdminPasswordsSoon();
}

if (args.Length > 0 && ServerCli.IsCommand(args[0]))
    return ServerCli.Run(args, app.Services);

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Strict-Transport-Security"] = "max-age=31536000";
    headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'";
    headers["Cache-Control"] = context.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
    await next();
});

// Who may reach what: agents-only on the internet port, console only from your own networks.
app.Use(async (context, next) =>
{
    var gate = context.RequestServices.GetRequiredService<AccessGate>();
    gate.UseRealAddress(context);   // behind a trusted proxy: the visitor's own address, for everything after this
    if (gate.Check(context) is { } status)
    {
        context.Response.StatusCode = status;
        return;
    }
    await next();
    gate.Observe(context);
});

app.UseRateLimiter();
// Pings every 30 s; a PC or browser that stops answering (asleep, unplugged) is dropped after 90 s, so "Live" never lingers.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30), KeepAliveTimeout = TimeSpan.FromSeconds(90) });

// The web console: static files only. All data comes from the admin API.
var consolePage = ConsolePage.Load(app.Environment.WebRootPath);
app.Use(async (context, next) =>
{
    if (consolePage is not null && ConsolePage.IsPage(context.Request)) await consolePage.WriteAsync(context);
    else await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapAgentEndpoints();
app.MapAuthEndpoints();
app.MapAdminEndpoints();
DeviceHaven.Server.Endpoints.ImagingEndpoints.MapNetworkBootPc(app);

if (!app.Environment.IsEnvironment("Testing"))
{
    var certs = app.Services.GetRequiredService<CertificateProvider>();
    var publicUrl = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.ResolvePublicUrl();
    app.Logger.LogInformation("DeviceHaven Server listening on {Url}. Data folder: {Data}", publicUrl, dataDirectory);
    app.Logger.LogInformation("Agents must be given this fingerprint: {Fingerprint}", Fingerprint.Display(certs.Fingerprint));
}

app.Run();
return 0;

public partial class Program;
