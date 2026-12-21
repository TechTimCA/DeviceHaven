using System.Net;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server.Endpoints;

public sealed record SetupRequest(string? Username, string? Password, string? SetupCode = null);
public sealed record LoginRequest(string? Username, string? Password);
public sealed record CodeRequest(string? Code);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
/// <summary>
/// Methods: at the second step, the ways this account can finish signing in ("app", "passkey", "recovery").
/// Passkeys: passkeys can be used at this web address (it has a name, not a bare IP address).
/// </summary>
public sealed record AuthStatus(bool SetupRequired, bool SetupAllowedHere, string? Username, string? Role, string? Stage, bool Microsoft = false,
    IReadOnlyList<string>? Methods = null, bool Passkeys = false);
public sealed record MfaSetup(string Secret, string Uri, string QrPng);

/// <summary>
/// Signing in to the console: username and password, then a 6-digit code from
/// an authenticator app. Everyone must set up two-step sign-in before they
/// can see anything. The very first admin account can only be created on the
/// server itself.
/// </summary>
public static class AuthEndpoints
{
    public const string SessionCookie = "dh_session";
    public const string LoginRateLimit = "login";

    /// <summary>
    /// Sent by the console on every change. Other websites can't add custom
    /// headers to a request, so this (plus SameSite=Strict cookies) blocks
    /// cross-site request forgery.
    /// </summary>
    public const string CsrfHeader = "X-DeviceHaven";

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/auth").AddEndpointFilter(async (ctx, next) =>
        {
            if (!HttpMethods.IsGet(ctx.HttpContext.Request.Method) && !ctx.HttpContext.Request.Headers.ContainsKey(CsrfHeader))
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "csrf", "Missing request header.");
            return await next(ctx);
        });

        auth.MapGet("/status", (HttpContext http, AuthService users, SetupCode setupCode, EntraSignIn entra) =>
        {
            var session = users.GetSession(http.Request.Cookies[SessionCookie]);
            var setup = !users.AnyUsers();
            if (setup) setupCode.Get();   // make sure there's a code to read on the server
            return new AuthStatus(setup, setup && IsLocal(http), session?.Username, session?.Role, session is null ? null : StageName(session.Stage), !setup && entra.Ready,
                session is { Stage: SessionStage.NeedsMfa } ? MethodNames(users.Methods(session.UserId)) : null,
                WebAuthn.RpId(http.Request.Host.Host) is not null);
        });

        // Sign in with Microsoft Entra ID: off to Microsoft, then back here with a code.
        auth.MapGet("/microsoft/start", (HttpContext http, EntraSignIn entra) =>
            entra.Ready ? Results.Redirect(entra.Start(http)) : Results.Redirect("/?signin_error=" + Uri.EscapeDataString("Microsoft sign-in isn't turned on.")));

        auth.MapGet("/microsoft/callback", async (string? code, string? state, string? error, HttpContext http, EntraSignIn entra, AuthService users, Store store) =>
        {
            var result = await entra.CompleteAsync(http, code, state, error, http.RequestAborted);
            if (result.Error is not null || result.UserId is not { } id || result.Username is not { } username)
            {
                store.Audit("unknown", "signin.failed", null, $"Microsoft: {result.Error} ({Ip(http)})");
                return Results.Redirect("/?signin_error=" + Uri.EscapeDataString(result.Error ?? "Sign-in failed."));
            }
            StartSession(http, users, id, SessionStage.Complete);
            users.RecordLogin(id);
            store.Audit(username, "signin.ok", null, $"Microsoft Entra ID ({Ip(http)})");
            return Results.Redirect("/");
        }).RequireRateLimiting(LoginRateLimit);

        auth.MapPost("/setup", (SetupRequest request, HttpContext http, AuthService users, Store store, SetupCode setupCode) =>
        {
            if (users.AnyUsers()) return AgentEndpoints.Error(StatusCodes.Status409Conflict, "already_set_up", "An admin account already exists. Sign in instead.");
            if (!IsLocal(http) && !setupCode.Matches(request.SetupCode))
            {
                store.Audit("unknown", "setup.bad_code", null, Ip(http));
                return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "setup_code",
                    "That setup code isn't right. On the server, run: sudo devicehaven-server setup-code (Linux), or open the console on the server itself (Windows).");
            }
            if (AuthService.UsernameProblem(request.Username) is { } u) return AgentEndpoints.Error(400, "invalid_username", u);
            if (Passwords.Problem(request.Password, request.Username) is { } p) return AgentEndpoints.Error(400, "weak_password", p);

            var id = users.CreateUser(request.Username!, request.Password!, Roles.Admin);
            if (id is null) return AgentEndpoints.Error(StatusCodes.Status409Conflict, "already_set_up", "That account already exists.");
            store.Audit(request.Username!.Trim(), "user.created", request.Username!.Trim(), "First admin account");
            setupCode.Forget();
            StartSession(http, users, id.Value, SessionStage.NeedsMfaEnrollment);
            return Results.Ok(new { stage = StageName(SessionStage.NeedsMfaEnrollment) });
        });

        auth.MapPost("/login", (LoginRequest request, HttpContext http, AuthService users, Store store) =>
        {
            var (result, userId) = users.CheckPassword(request.Username, request.Password);
            var who = (request.Username ?? "").Trim();
            if (who.Length > 64) who = who[..64];
            switch (result)
            {
                case AuthService.LoginResult.Locked:
                    store.Audit(who, "signin.locked", null, Ip(http));
                    return AgentEndpoints.Error(StatusCodes.Status423Locked, "locked",
                        "Too many wrong passwords. This account is locked for 15 minutes.");
                case AuthService.LoginResult.Invalid:
                    store.Audit(who, "signin.failed", null, Ip(http));
                    return AgentEndpoints.Error(StatusCodes.Status401Unauthorized, "invalid", "That username and password don't match.");
            }
            var methods = users.Methods(userId);
            var stage = methods.Any ? SessionStage.NeedsMfa : SessionStage.NeedsMfaEnrollment;
            StartSession(http, users, userId, stage);
            return Results.Ok(new { stage = StageName(stage), methods = stage == SessionStage.NeedsMfa ? MethodNames(methods) : null });
        }).RequireRateLimiting(LoginRateLimit);

        auth.MapPost("/verify", (CodeRequest request, HttpContext http, AuthService users, Store store) =>
        {
            var token = http.Request.Cookies[SessionCookie];
            var session = users.GetSession(token);
            if (session is not { Stage: SessionStage.NeedsMfa }) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (!users.VerifyMfa(session.UserId, request.Code))
            {
                store.Audit(session.Username, "signin.code_failed", null, Ip(http));
                return AgentEndpoints.Error(StatusCodes.Status401Unauthorized, "invalid_code", "That code isn't right. Codes change every 30 seconds.");
            }
            users.SetSessionStage(token!, SessionStage.Complete);
            users.RecordLogin(session.UserId);
            store.Audit(session.Username, "signin.ok", null, Ip(http));
            return Results.Ok(new { stage = StageName(SessionStage.Complete) });
        }).RequireRateLimiting(LoginRateLimit);

        auth.MapGet("/mfa/setup", (HttpContext http, AuthService users) =>
        {
            var session = users.GetSession(http.Request.Cookies[SessionCookie]);
            if (session is not { Stage: SessionStage.NeedsMfaEnrollment }) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            var secret = users.BeginMfaEnrollment(session.UserId);
            var uri = Totp.SetupUri("DeviceHaven", session.Username, secret);
            using var qr = new QRCoder.QRCodeGenerator();
            using var data = qr.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(6);
            return Results.Ok(new MfaSetup(Totp.ToBase32(secret), uri, "data:image/png;base64," + Convert.ToBase64String(png)));
        });

        auth.MapPost("/mfa/enroll", (CodeRequest request, HttpContext http, AuthService users, Store store) =>
        {
            var token = http.Request.Cookies[SessionCookie];
            var session = users.GetSession(token);
            if (session is not { Stage: SessionStage.NeedsMfaEnrollment }) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (!users.CompleteMfaEnrollment(session.UserId, request.Code))
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_code", "That code isn't right. Check the time on your phone and try the newest code.");
            users.SetSessionStage(token!, SessionStage.Complete);
            users.RecordLogin(session.UserId);
            store.Audit(session.Username, "mfa.enrolled", session.Username, $"Authenticator app ({Ip(http)})");
            return Results.Ok(new { stage = StageName(SessionStage.Complete), recoveryCodes = users.NewRecoveryCodes(session.UserId) });
        }).RequireRateLimiting(LoginRateLimit);

        SignInMethodEndpoints.Map(auth);

        auth.MapPost("/logout", (HttpContext http, AuthService users) =>
        {
            if (http.Request.Cookies[SessionCookie] is { } token) users.EndSession(token);
            http.Response.Cookies.Delete(SessionCookie, CookieOptions());
            return Results.NoContent();
        });

        auth.MapPost("/password", (ChangePasswordRequest request, HttpContext http, AuthService users, Store store) =>
        {
            var session = users.GetSession(http.Request.Cookies[SessionCookie]);
            if (session is not { Stage: SessionStage.Complete }) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (users.CheckPassword(session.Username, request.CurrentPassword).Result != AuthService.LoginResult.Ok)
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid", "Your current password isn't right.");
            if (Passwords.Problem(request.NewPassword, session.Username) is { } p) return AgentEndpoints.Error(400, "weak_password", p);
            users.SetPassword(session.UserId, request.NewPassword!);   // also signs out everywhere
            store.Audit(session.Username, "password.changed", session.Username, Ip(http));
            StartSession(http, users, session.UserId, SessionStage.Complete);
            return Results.NoContent();
        });
    }

    internal static IReadOnlyList<string> MethodNames(SignInMethods m) =>
        [.. m.App ? ["app"] : Array.Empty<string>(), .. m.Passkeys > 0 ? ["passkey"] : Array.Empty<string>(), .. m.RecoveryCodes > 0 ? ["recovery"] : Array.Empty<string>()];

    /// <summary>The person or API key behind an admin API request, or null.</summary>
    public static Principal? Resolve(HttpContext http, AuthService users)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer " + AuthService.ApiKeyPrefix, StringComparison.Ordinal))
            return users.AuthenticateApiKey(header[7..].Trim());

        var session = users.GetSession(http.Request.Cookies[SessionCookie]);
        return session is { Stage: SessionStage.Complete } ? new Principal(session.UserId, session.Username, session.Role, false, session.Scope) : null;
    }

    internal static void StartSession(HttpContext http, AuthService users, long userId, SessionStage stage)
    {
        if (http.Request.Cookies[SessionCookie] is { } old) users.EndSession(old);
        var token = users.CreateSession(userId, stage, Ip(http));
        http.Response.Cookies.Append(SessionCookie, token, CookieOptions());
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
    };

    internal static bool IsLocal(HttpContext http) => http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

    internal static string? Ip(HttpContext http) => AgentEndpoints.ClientIp(http);

    internal static string StageName(SessionStage stage) => stage switch
    {
        SessionStage.NeedsMfa => "code",
        SessionStage.NeedsMfaEnrollment => "enroll",
        _ => "done",
    };
}
