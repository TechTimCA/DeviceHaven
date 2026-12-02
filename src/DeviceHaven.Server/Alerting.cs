using System.Net;
using System.Net.Mail;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;

namespace DeviceHaven.Server;

/// <summary>One alert, ready to send anywhere.</summary>
public sealed record AlertMessage(
    string Event,          // "problem", "resolved" or "test"
    Guid? DeviceId,
    string Hostname,
    string Kind,
    string Title,
    string Message,
    DateTimeOffset At,
    string ConsoleUrl)
{
    public string Subject => Event switch
    {
        "resolved" => $"Fixed on {Hostname}: {Title}",
        "test" => "DeviceHaven test alert",
        _ => $"{Hostname}: {Title}",
    };
}

/// <summary>Sends one alert to one destination. Returns a short result for the console.</summary>
public interface IAlertSender
{
    Task<(bool Ok, string Result)> SendAsync(string kind, DestinationConfig config, AlertMessage alert, CancellationToken ct);
}

/// <summary>
/// Destinations: checks what's entered, keeps the secrets encrypted, and
/// shows only a harmless summary (host name, email address) in the console.
/// </summary>
public sealed class AlertDestinations(Store store, IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("DeviceHaven.Alerts.v1");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IReadOnlyList<AlertDestination> List() => store.ListDestinations().Select(d => d.Info).ToList();

    public IReadOnlyList<(AlertDestination Info, DestinationConfig Config)> ListWithSecrets() =>
        store.ListDestinations().Select(d => (d.Info, Unprotect(d.ProtectedConfig))).ToList();

    public (long? Id, string? Error) Add(string? name, string? kind, DestinationConfig config)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 64) return (null, "Give it a name of up to 64 characters.");
        if (kind is null || !DestinationKinds.All.Contains(kind)) return (null, "Pick Discord, Teams, webhook or email.");
        var (error, target) = Validate(kind, config);
        if (error is not null) return (null, error);
        var id = store.AddDestination(name.Trim(), kind, target!, _protector.Protect(JsonSerializer.Serialize(config, Json)));
        return (id, null);
    }

    private DestinationConfig Unprotect(string data)
    {
        try { return JsonSerializer.Deserialize<DestinationConfig>(_protector.Unprotect(data), Json) ?? new(); }
        catch (System.Security.Cryptography.CryptographicException) { return new(); } // keys lost: destination needs re-adding
    }

    internal static (string? Error, string? Target) Validate(string kind, DestinationConfig c)
    {
        if (kind == DestinationKinds.Email)
        {
            if (string.IsNullOrWhiteSpace(c.SmtpHost) || c.SmtpHost.Length > 255) return ("Enter your mail server, e.g. smtp.gmail.com.", null);
            if (c.SmtpPort is < 1 or > 65535) return ("The mail server port should be between 1 and 65535 (usually 587).", null);
            if (!IsEmail(c.From)) return ("Enter the address alerts come from.", null);
            var to = (c.To ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (to.Length is 0 or > 10 || !to.All(IsEmail)) return ("Enter up to 10 addresses to send alerts to, separated by commas.", null);
            return (null, $"{string.Join(", ", to)} via {c.SmtpHost}");
        }

        if (!Uri.TryCreate(c.Url?.Trim(), UriKind.Absolute, out var uri) || c.Url!.Length > 1000)
            return ("Paste the full webhook address.", null);
        var https = uri.Scheme == Uri.UriSchemeHttps;
        switch (kind)
        {
            case DestinationKinds.Discord when !https || uri.Host is not ("discord.com" or "discordapp.com" or "ptb.discord.com" or "canary.discord.com")
                                               || !uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal):
                return ("That isn't a Discord webhook. In Discord: Server settings > Integrations > Webhooks > Copy webhook URL.", null);
            case DestinationKinds.Teams when !https:
                return ("Teams webhook addresses start with https://.", null);
            case DestinationKinds.Webhook when uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp:
                return ("Webhook addresses start with http:// or https://.", null);
        }
        // Show only where it goes, never the secret part of the address.
        return (null, $"{uri.Scheme}://{uri.Authority}/…");
    }

    private static bool IsEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 254 && MailAddress.TryCreate(value.Trim(), out var a) && a.Address == value.Trim();
}

/// <summary>Discord, Teams (Workflows), generic JSON webhooks, and SMTP email.</summary>
public sealed class AlertSender(IHttpClientFactory http) : IAlertSender
{
    public const string HttpClientName = "alerts";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public async Task<(bool Ok, string Result)> SendAsync(string kind, DestinationConfig config, AlertMessage alert, CancellationToken ct)
    {
        try
        {
            if (kind == DestinationKinds.Email) return await SendEmailAsync(config, alert, ct);

            object body = kind switch
            {
                DestinationKinds.Discord => DiscordBody(alert),
                DestinationKinds.Teams => TeamsBody(alert),
                _ => new
                {
                    source = "devicehaven",
                    @event = alert.Event,
                    kind = alert.Kind,
                    device = new { id = alert.DeviceId, hostname = alert.Hostname },
                    title = alert.Title,
                    message = alert.Message,
                    at = alert.At,
                    console = alert.ConsoleUrl,
                },
            };
            using var client = http.CreateClient(HttpClientName);
            // Buffered with a Content-Length: some simple webhook receivers can't read chunked bodies.
            using var content = new StringContent(JsonSerializer.Serialize(body, WebJson), System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(config.Url, content, ct);
            return response.IsSuccessStatusCode
                ? (true, $"Sent ({(int)response.StatusCode})")
                : (false, $"Refused: HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SmtpException or InvalidOperationException or FormatException)
        {
            return (false, $"Couldn't send: {ex.Message}");
        }
    }

    private static int Colour(AlertMessage a) => a.Event switch
    {
        "resolved" => 0x14B8A6,                                         // teal
        "test" => 0x3B82F6,
        _ => a.Kind is ProblemKinds.DriveProblem or ProblemKinds.DefenderOff or ProblemKinds.UpdateFailed ? 0xDC2626 : 0xE8A33D,
    };

    private static object DiscordBody(AlertMessage a) => new
    {
        username = "DeviceHaven",
        allowed_mentions = new { parse = Array.Empty<string>() },   // never ping @everyone from PC data
        embeds = new[]
        {
            new
            {
                title = Clip((a.Event == "resolved" ? "✅ " : a.Event == "test" ? "🔔 " : "⚠️ ") + a.Subject, 250),
                description = Clip(a.Message, 2000),
                color = Colour(a),
                timestamp = a.At.UtcDateTime.ToString("O"),
                footer = new { text = "DeviceHaven" },
            },
        },
    };

    // Teams "Workflows" webhooks (and the older connectors) accept an Adaptive Card.
    private static object TeamsBody(AlertMessage a) => new
    {
        type = "message",
        attachments = new[]
        {
            new
            {
                contentType = "application/vnd.microsoft.card.adaptive",
                content = new Dictionary<string, object>
                {
                    ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                    ["type"] = "AdaptiveCard",
                    ["version"] = "1.4",
                    ["body"] = new object[]
                    {
                        new { type = "TextBlock", text = a.Subject, weight = "Bolder", size = "Medium", wrap = true,
                              color = a.Event == "resolved" ? "Good" : a.Event == "test" ? "Accent" : "Warning" },
                        new { type = "TextBlock", text = a.Message, wrap = true },
                        new { type = "TextBlock", text = $"DeviceHaven · {a.At.ToLocalTime():MMM d, h:mm tt}", isSubtle = true, size = "Small", wrap = true },
                    },
                },
            },
        },
    };

    private static async Task<(bool, string)> SendEmailAsync(DestinationConfig c, AlertMessage a, CancellationToken ct)
    {
        using var mail = new MailMessage { From = new MailAddress(c.From!), Subject = $"[DeviceHaven] {a.Subject}" };
        foreach (var to in c.To!.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) mail.To.Add(to);
        mail.Body = $"{a.Message}\n\nPC: {a.Hostname}\nWhen: {a.At.ToLocalTime():f}\nConsole: {a.ConsoleUrl}\n\n— DeviceHaven";
#pragma warning disable SYSLIB0014 // SmtpClient is fine for a handful of alert emails over STARTTLS
        using var smtp = new SmtpClient(c.SmtpHost, c.SmtpPort) { EnableSsl = c.SmtpStartTls, Timeout = 20_000 };
#pragma warning restore SYSLIB0014
        if (!string.IsNullOrEmpty(c.SmtpUser)) smtp.Credentials = new NetworkCredential(c.SmtpUser, c.SmtpPassword);
        await smtp.SendMailAsync(mail, ct);
        return (true, "Sent");
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>
/// Once a minute: finds problems on every PC, compares them with what's
/// already known, and sends an alert when a problem starts (and, if switched
/// on, when it's fixed). Each problem alerts once, not every minute.
/// </summary>
public sealed class AlertMonitor(
    Store store, AlertDestinations destinations, IAlertSender sender, TimeProvider time,
    Microsoft.Extensions.Options.IOptions<ServerOptions> options, ILogger<AlertMonitor> log, IServiceProvider services) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.AlertMonitor) return;
        // Give agents a moment to check in after the server starts, so a restart doesn't look like an outage.
        try { await Task.Delay(TimeSpan.FromMinutes(2), time, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Alert check failed"); }
            try { await Task.Delay(Interval, time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var settings = store.GetAlertSettings();
        var now = time.GetUtcNow();
        var found = store.FindProblems(settings).ToDictionary(p => (p.DeviceId, p.Key));
        var known = store.ListActiveProblems().ToDictionary(p => (p.DeviceId, p.Key));

        foreach (var (key, problem) in found)
        {
            if (!known.TryGetValue(key, out var existing)) store.AddActiveProblem(problem);
            else if (existing.Message != problem.Message) store.UpdateActiveProblem(problem);
        }

        // Alert on problems that haven't been alerted yet (restarts get a grace period first).
        foreach (var p in store.ListActiveProblems().Where(p => p.AlertedAt is null && found.ContainsKey((p.DeviceId, p.Key))))
        {
            if (p.Kind == ProblemKinds.RestartOverdue && now - p.Since < TimeSpan.FromHours(settings.RestartOverdueHours)) continue;
            var delivery = await DeliverAsync(new AlertMessage("problem", p.DeviceId, p.Hostname, p.Kind, p.Title, p.Message, now, ConsoleUrl()), ct);
            store.MarkAlerted(p.DeviceId, p.Key);
            store.AddAlertHistory(p.DeviceId, p.Hostname, p.Kind, p.Title, p.Message, resolved: false, delivery);
        }

        // Problems that have gone away.
        foreach (var (key, p) in known.Where(k => !found.ContainsKey(k.Key)))
        {
            store.RemoveActiveProblem(key.DeviceId, key.Key);
            if (p.AlertedAt is null) continue;   // never alerted, so nothing to un-alert
            var message = $"Fixed after {Store.FormatAge(now - p.Since)}. Was: {p.Message}";
            var delivery = settings.NotifyResolved
                ? await DeliverAsync(new AlertMessage("resolved", p.DeviceId, p.Hostname, p.Kind, p.Title, message, now, ConsoleUrl()), ct)
                : "Not sent (fixed alerts are off)";
            store.AddAlertHistory(p.DeviceId, p.Hostname, p.Kind, p.Title, message, resolved: true, delivery);
        }

        // Automations that start when a problem does (they watch their own problem kinds, alerted or not).
        services.GetService<AutomationEngine>()?.CheckProblems(settings);
    }

    public string PublicUrl => ConsoleUrl();

    public async Task<string> DeliverAsync(AlertMessage alert, CancellationToken ct, long? onlyDestination = null)
    {
        var targets = destinations.ListWithSecrets()
            .Where(d => onlyDestination is null ? d.Info.Enabled : d.Info.Id == onlyDestination)
            .ToList();
        if (targets.Count == 0) return "No destinations set up";
        var results = new List<string>();
        foreach (var (info, config) in targets)
        {
            var (ok, result) = await sender.SendAsync(info.Kind, config, alert, ct);
            store.RecordDelivery(info.Id, result);
            results.Add($"{info.Name}: {(ok ? "sent" : result)}");
            if (!ok) log.LogWarning("Alert to {Destination} failed: {Result}", info.Name, result);
        }
        return string.Join("; ", results);
    }

    private string ConsoleUrl() => options.Value.ResolvePublicUrl();
}
