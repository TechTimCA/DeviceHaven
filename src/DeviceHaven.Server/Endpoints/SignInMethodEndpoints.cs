using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server.Endpoints;

public sealed record PasswordConfirm(string? Password);
public sealed record PasskeyAddRequest(string? Name, string? Id, string? ClientDataJson, string? AttestationObject);
public sealed record PasskeyRenameRequest(string? Name);

/// <summary>
/// More ways to do the second step of signing in, and each person's own page for them:
///   Passkeys (Windows Hello, a phone, a password manager, a security key): the second step after the password,
///     or on their own instead of the password when the passkey asks for a PIN, fingerprint or face.
///   Recovery codes: ten one-time codes for when the phone isn't to hand.
///   Changing the authenticator app, adding and removing passkeys, new recovery codes: each asks for the password,
///     and the last way to do the second step can't be removed.
/// </summary>
public static class SignInMethodEndpoints
{
    private const string Register = "register", SignIn = "signin";

    public static void Map(RouteGroupBuilder auth)
    {
        // ----- Signing in with a passkey -----

        // Options for navigator.credentials.get(). At the second step: this person's passkeys. With nobody signed in:
        // any passkey for this address (the browser offers them), which must then be unlocked with a PIN, fingerprint or face.
        auth.MapPost("/passkey/signin-options", (HttpContext http, AuthService users, PasskeyChallenges challenges) =>
        {
            if (RpId(http) is not { } rpId) return NoPasskeysHere();
            var session = users.GetSession(http.Request.Cookies[AuthEndpoints.SessionCookie]);
            var userId = session is { Stage: SessionStage.NeedsMfa } ? session.UserId : (long?)null;
            var challenge = challenges.Issue(SignIn, userId);
            var allow = userId is { } id
                ? users.ListPasskeys(id).Where(p => p.RpId == rpId).Select(p => new { type = "public-key", id = p.CredentialId }).ToList()
                : [];
            return Results.Ok(new
            {
                challenge = WebAuthn.Base64Url(challenge), rpId, timeout = 120_000,
                userVerification = userId is null ? "required" : "preferred", allowCredentials = allow,
            });
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPost("/passkey/signin", (PasskeyAssertion request, HttpContext http, AuthService users, PasskeyChallenges challenges, Store store) =>
        {
            if (RpId(http) is not { } rpId) return NoPasskeysHere();
            var token = http.Request.Cookies[AuthEndpoints.SessionCookie];
            var session = users.GetSession(token);
            if (challenges.Take(request.ClientDataJson, SignIn) is not { } open)
                return AgentEndpoints.Error(400, "expired", "That passkey request has expired. Try again.");
            var passkey = users.FindPasskey(request.Id);
            var secondStep = open.UserId is not null;
            if (passkey is null || passkey.RpId != rpId || (secondStep && (passkey.UserId != open.UserId || session is not { Stage: SessionStage.NeedsMfa } || session.UserId != passkey.UserId)))
            {
                store.Audit(session?.Username ?? "unknown", "signin.passkey_failed", null, $"Unknown passkey ({AuthEndpoints.Ip(http)})");
                return AgentEndpoints.Error(401, "unknown_passkey", "DeviceHaven doesn't know that passkey. Use another way to sign in.");
            }
            var (count, problem) = WebAuthn.VerifyAssertion(request, rpId, open.Challenge, passkey.PublicKey, passkey.Alg, passkey.SignCount, requireVerified: !secondStep);
            if (problem is not null)
            {
                store.Audit(passkey.Username, "signin.passkey_failed", null, $"{problem} ({AuthEndpoints.Ip(http)})");
                return AgentEndpoints.Error(401, "passkey_failed", problem);
            }
            users.PasskeyUsed(passkey.Id, count);
            if (secondStep) users.SetSessionStage(token!, SessionStage.Complete);
            else AuthEndpoints.StartSession(http, users, passkey.UserId, SessionStage.Complete);
            users.RecordLogin(passkey.UserId);
            store.Audit(passkey.Username, "signin.ok", null, $"Passkey \"{passkey.Name}\"{(secondStep ? "" : " without a password")} ({AuthEndpoints.Ip(http)})");
            return Results.Ok(new { stage = AuthEndpoints.StageName(SessionStage.Complete) });
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        // ----- Signing in with a recovery code -----

        auth.MapPost("/recovery", (CodeRequest request, HttpContext http, AuthService users, Store store) =>
        {
            var token = http.Request.Cookies[AuthEndpoints.SessionCookie];
            if (users.GetSession(token) is not { Stage: SessionStage.NeedsMfa } session) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (!users.UseRecoveryCode(session.UserId, request.Code))
            {
                store.Audit(session.Username, "signin.recovery_failed", null, AuthEndpoints.Ip(http));
                return AgentEndpoints.Error(401, "invalid_code", "That recovery code isn't right, or it's been used already.");
            }
            users.SetSessionStage(token!, SessionStage.Complete);
            users.RecordLogin(session.UserId);
            var left = users.Methods(session.UserId).RecoveryCodes;
            store.Audit(session.Username, "signin.ok", null, $"Recovery code, {left} left ({AuthEndpoints.Ip(http)})");
            return Results.Ok(new { stage = AuthEndpoints.StageName(SessionStage.Complete), recoveryCodesLeft = left });
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        // ----- Adding a passkey: when setting up two-step sign-in, or later from your own page -----

        auth.MapPost("/passkey/register-options", (PasswordConfirm request, HttpContext http, AuthService users, PasskeyChallenges challenges, Store store) =>
        {
            if (RpId(http) is not { } rpId) return NoPasskeysHere();
            if (Allowed(http, users, store, request.Password, enrolling: true) is not { } session) return Denied();
            var challenge = challenges.Issue(Register, session.UserId);
            return Results.Ok(new
            {
                challenge = WebAuthn.Base64Url(challenge),
                rp = new { id = rpId, name = "DeviceHaven" },
                user = new { id = WebAuthn.Base64Url(users.PasskeyHandle(session.UserId)), name = session.Username, displayName = session.Username },
                pubKeyCredParams = new[] { new { type = "public-key", alg = WebAuthn.Es256 }, new { type = "public-key", alg = WebAuthn.Rs256 } },
                timeout = 120_000,
                attestation = "none",
                authenticatorSelection = new { residentKey = "required", requireResidentKey = true, userVerification = "preferred" },
                excludeCredentials = users.ListPasskeys(session.UserId).Where(p => p.RpId == rpId).Select(p => new { type = "public-key", id = p.CredentialId }).ToList(),
            });
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPost("/passkey/register", (PasskeyAddRequest request, HttpContext http, AuthService users, PasskeyChallenges challenges, Store store) =>
        {
            if (RpId(http) is not { } rpId) return NoPasskeysHere();
            var token = http.Request.Cookies[AuthEndpoints.SessionCookie];
            var session = users.GetSession(token);
            if (session is not { Stage: SessionStage.NeedsMfaEnrollment or SessionStage.Complete }) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (challenges.Take(request.ClientDataJson, Register) is not { } open || open.UserId != session.UserId)
                return AgentEndpoints.Error(400, "expired", "That passkey request has expired. Try again.");
            var (key, problem) = WebAuthn.VerifyRegistration(new PasskeyRegistration(request.Id, request.ClientDataJson, request.AttestationObject), rpId, open.Challenge);
            if (key is null) return AgentEndpoints.Error(400, "passkey_refused", problem!);
            var name = Store.Clip(string.IsNullOrWhiteSpace(request.Name) ? $"Passkey added {DateTime.UtcNow:d MMM yyyy}" : request.Name, 64);
            if (!users.AddPasskey(session.UserId, key, name, rpId))
                return AgentEndpoints.Error(409, "passkey_not_added", $"That passkey is already added, or you have {AuthService.MaxPasskeys} already.");

            store.Audit(session.Username, "mfa.passkey_added", session.Username, $"\"{name}\" ({AuthEndpoints.Ip(http)})");
            if (session.Stage == SessionStage.NeedsMfaEnrollment)
            {
                users.SetSessionStage(token!, SessionStage.Complete);
                users.RecordLogin(session.UserId);
                store.Audit(session.Username, "mfa.enrolled", session.Username, $"Passkey ({AuthEndpoints.Ip(http)})");
                return Results.Ok(new { stage = AuthEndpoints.StageName(SessionStage.Complete), recoveryCodes = users.NewRecoveryCodes(session.UserId) });
            }
            return Results.Ok(new { stage = AuthEndpoints.StageName(SessionStage.Complete) });
        });

        // ----- Your own sign-in and security page -----

        auth.MapGet("/account", (HttpContext http, AuthService users) =>
        {
            if (Complete(http, users) is not { } session) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            var rpId = RpId(http);
            var m = users.Methods(session.UserId);
            var me = users.ListUsers().FirstOrDefault(u => u.Id == session.UserId);
            return Results.Ok(new
            {
                session.Username, Microsoft = me?.Microsoft ?? false, App = m.App, RecoveryCodesLeft = m.RecoveryCodes,
                PasskeysHere = rpId is not null, Address = http.Request.Host.Host,
                Passkeys = users.ListPasskeys(session.UserId).Select(p => new { p.Id, p.Name, p.CreatedAt, p.LastUsedAt, Elsewhere = p.RpId != rpId ? p.RpId : null }).ToList(),
            });
        });

        // A new authenticator app (or the first one): the password, then a code from the new app.
        auth.MapPost("/account/app", (PasswordConfirm request, HttpContext http, AuthService users, Store store) =>
        {
            if (Allowed(http, users, store, request.Password, enrolling: false) is not { } session) return Denied();
            var secret = users.BeginMfaEnrollment(session.UserId);
            var uri = Totp.SetupUri("DeviceHaven", session.Username, secret);
            using var qr = new QRCoder.QRCodeGenerator();
            using var data = qr.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(6);
            return Results.Ok(new MfaSetup(Totp.ToBase32(secret), uri, "data:image/png;base64," + Convert.ToBase64String(png)));
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPost("/account/app/confirm", (CodeRequest request, HttpContext http, AuthService users, Store store) =>
        {
            if (Complete(http, users) is not { } session) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            var had = users.Methods(session.UserId).App;
            if (!users.CompleteMfaEnrollment(session.UserId, request.Code))
                return AgentEndpoints.Error(400, "invalid_code", "That code isn't right. Check the time on your phone and try the newest code.");
            store.Audit(session.Username, had ? "mfa.app_changed" : "mfa.app_added", session.Username, AuthEndpoints.Ip(http));
            return Results.NoContent();
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPost("/account/app/remove", (PasswordConfirm request, HttpContext http, AuthService users, Store store) =>
        {
            if (Allowed(http, users, store, request.Password, enrolling: false) is not { } session) return Denied();
            if (!users.RemoveApp(session.UserId))
                return AgentEndpoints.Error(409, "last_method", "Add a passkey first: you need at least one way to do the second step of signing in.");
            store.Audit(session.Username, "mfa.app_removed", session.Username, AuthEndpoints.Ip(http));
            return Results.NoContent();
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPut("/account/passkeys/{id:long}", (long id, PasskeyRenameRequest request, HttpContext http, AuthService users) =>
        {
            if (Complete(http, users) is not { } session) return AgentEndpoints.Error(401, "signin_required", "Sign in first.");
            if (string.IsNullOrWhiteSpace(request.Name)) return AgentEndpoints.Error(400, "invalid_name", "Give the passkey a name.");
            return users.RenamePasskey(session.UserId, id, Store.Clip(request.Name, 64)) ? Results.NoContent() : Results.NotFound();
        });

        auth.MapPost("/account/passkeys/{id:long}/remove", (long id, PasswordConfirm request, HttpContext http, AuthService users, Store store) =>
        {
            if (Allowed(http, users, store, request.Password, enrolling: false) is not { } session) return Denied();
            var name = users.ListPasskeys(session.UserId).FirstOrDefault(p => p.Id == id)?.Name;
            if (name is null) return Results.NotFound();
            if (!users.RemovePasskey(session.UserId, id))
                return AgentEndpoints.Error(409, "last_method", "This is your only way to do the second step of signing in. Add another passkey or an authenticator app first.");
            store.Audit(session.Username, "mfa.passkey_removed", session.Username, $"\"{name}\" ({AuthEndpoints.Ip(http)})");
            return Results.NoContent();
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);

        auth.MapPost("/account/recovery-codes", (PasswordConfirm request, HttpContext http, AuthService users, Store store) =>
        {
            if (Allowed(http, users, store, request.Password, enrolling: false) is not { } session) return Denied();
            var codes = users.NewRecoveryCodes(session.UserId);
            store.Audit(session.Username, "mfa.recovery_codes_made", session.Username, $"Older codes stop working ({AuthEndpoints.Ip(http)})");
            return Results.Ok(new { recoveryCodes = codes });
        }).RequireRateLimiting(AuthEndpoints.LoginRateLimit);
    }

    private static string? RpId(HttpContext http) => WebAuthn.RpId(http.Request.Host.Host);

    private static IResult NoPasskeysHere() => AgentEndpoints.Error(400, "no_passkeys_here",
        "Passkeys need the console's web address with a name, like devicehaven.example.com, not an IP address. Open the console that way to use them.");

    private static IResult Denied() => AgentEndpoints.Error(401, "password", "Your password isn't right.");

    private static SessionInfo? Complete(HttpContext http, AuthService users) =>
        users.GetSession(http.Request.Cookies[AuthEndpoints.SessionCookie]) is { Stage: SessionStage.Complete } s ? s : null;

    /// <summary>
    /// The signed-in person, after checking their password (changes to how they sign in always ask for it).
    /// enrolling: someone setting up two-step sign-in for the first time has only just typed it, so isn't asked again.
    /// </summary>
    private static SessionInfo? Allowed(HttpContext http, AuthService users, Store store, string? password, bool enrolling)
    {
        var session = users.GetSession(http.Request.Cookies[AuthEndpoints.SessionCookie]);
        if (enrolling && session is { Stage: SessionStage.NeedsMfaEnrollment }) return session;
        if (session is not { Stage: SessionStage.Complete }) return null;
        if (users.CheckPassword(session.Username, password).Result == AuthService.LoginResult.Ok) return session;
        store.Audit(session.Username, "mfa.change_refused", session.Username, $"Wrong password ({AuthEndpoints.Ip(http)})");
        return null;
    }
}
