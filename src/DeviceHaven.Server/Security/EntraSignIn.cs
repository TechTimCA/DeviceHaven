using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace DeviceHaven.Server.Security;

/// <summary>
/// Sign-in with Microsoft Entra ID (OpenID Connect, authorization code with PKCE). Each person's role comes from
/// the app roles or groups in their sign-in (DeviceHaven.Admin / .Technician / .Viewer, or chosen group IDs), or
/// from the DeviceHaven account it's linked to. Entra handles their two-step sign-in.
/// </summary>
public sealed record EntraSettings(
    bool Enabled = false,
    string? TenantId = null,
    string? ClientId = null,
    string? SecretSealed = null,
    string? AdminGroup = null,
    string? TechnicianGroup = null,
    string? ViewerGroup = null);

public sealed class EntraSignIn(Store store, Database db, IHttpClientFactory http, IDataProtectionProvider protection, TimeProvider time)
{
    public const string HttpClientName = "entra";
    public const string StateCookie = "dh_oidc";
    public const string Authority = "https://login.microsoftonline.com";

    private IDataProtector Secrets => protection.CreateProtector("DeviceHaven.Entra.Secret");
    private ITimeLimitedDataProtector States => protection.CreateProtector("DeviceHaven.Entra.State").ToTimeLimitedDataProtector();
    private readonly Dictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> _metadata = [];
    private readonly Lock _lock = new();

    /// <summary>Tests point the sign-in at a fake Microsoft.</summary>
    public HttpMessageHandler? HandlerOverride { get; set; }

    public EntraSettings Settings =>
        store.GetSettingJson("entra.settings") is { } json ? JsonSerializer.Deserialize<EntraSettings>(json) ?? new() : new();

    public bool Ready => Settings is { Enabled: true, TenantId.Length: > 0, ClientId.Length: > 0, SecretSealed.Length: > 0 };

    public void Save(EntraSettings settings) => store.SetSettingJson("entra.settings", JsonSerializer.Serialize(settings));

    public string Seal(string secret) => Secrets.Protect(secret.Trim());

    private string? Secret(EntraSettings s)
    {
        if (s.SecretSealed is null) return null;
        try { return Secrets.Unprotect(s.SecretSealed); }
        catch (CryptographicException) { return null; }
    }

    private HttpClient Client() => HandlerOverride is { } h ? new HttpClient(h, disposeHandler: false) : http.CreateClient(HttpClientName);

    public static string RedirectUri(HttpContext ctx) => $"https://{ctx.Request.Host}/api/auth/microsoft/callback";

    private sealed record State(string Value, string Nonce, string Verifier, string Redirect);

    /// <summary>The Microsoft sign-in page to send the browser to. Remembers what to check on the way back in a short-lived cookie.</summary>
    public string Start(HttpContext ctx)
    {
        var s = Settings;
        var state = new State(Token(), Token(), Token(), RedirectUri(ctx));
        ctx.Response.Cookies.Append(StateCookie, States.Protect(JsonSerializer.Serialize(state), TimeSpan.FromMinutes(10)), new CookieOptions
        {
            // Lax: Microsoft sends the browser back with a top-level GET from its own site.
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/api/auth/microsoft", IsEssential = true,
            MaxAge = TimeSpan.FromMinutes(10),
        });
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(state.Verifier)));
        var query = new Dictionary<string, string>
        {
            ["client_id"] = s.ClientId!,
            ["response_type"] = "code",
            ["redirect_uri"] = state.Redirect,
            ["response_mode"] = "query",
            ["scope"] = "openid profile email",
            ["state"] = state.Value,
            ["nonce"] = state.Nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account",
        };
        return $"{Authority}/{Uri.EscapeDataString(s.TenantId!)}/oauth2/v2.0/authorize?" +
            string.Join('&', query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));

        static string Token() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    }

    public sealed record Result(long? UserId, string? Username, string? Error);

    /// <summary>Checks Microsoft's answer and finds (or creates) the DeviceHaven account to sign in.</summary>
    public async Task<Result> CompleteAsync(HttpContext ctx, string? code, string? state, string? error, CancellationToken ct)
    {
        var s = Settings;
        var cookie = ctx.Request.Cookies[StateCookie];
        ctx.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = "/api/auth/microsoft", Secure = true, SameSite = SameSiteMode.Lax });
        if (!Ready) return new(null, null, "Microsoft sign-in isn't turned on.");
        if (error is not null) return new(null, null, "Microsoft didn't sign you in. Try again, or ask your admin to check the app registration.");
        State saved;
        try { saved = JsonSerializer.Deserialize<State>(States.Unprotect(cookie ?? throw new CryptographicException()))!; }
        catch (Exception ex) when (ex is CryptographicException or JsonException) { return new(null, null, "That sign-in took too long or came from another browser. Try again."); }
        if (string.IsNullOrEmpty(code) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state ?? ""), Encoding.UTF8.GetBytes(saved.Value)))
            return new(null, null, "That sign-in didn't match. Try again.");

        // Swap the code for an ID token.
        using var client = Client();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = s.ClientId!,
            ["client_secret"] = Secret(s) ?? "",
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = saved.Redirect,
            ["code_verifier"] = saved.Verifier,
            ["scope"] = "openid profile email",
        });
        using var response = await client.PostAsync($"{Authority}/{Uri.EscapeDataString(s.TenantId!)}/oauth2/v2.0/token", form, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return new(null, null, body.Contains("AADSTS7000215", StringComparison.Ordinal) || body.Contains("invalid_client", StringComparison.Ordinal)
                ? "Microsoft didn't accept DeviceHaven's client secret. An admin needs to update it."
                : "Microsoft didn't finish the sign-in. Try again.");
        string? idToken;
        try { idToken = JsonDocument.Parse(body).RootElement.GetProperty("id_token").GetString(); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { return new(null, null, "Microsoft's answer was missing the sign-in token."); }

        // Check the token: signed by Microsoft for this tenant and app, not expired, and the nonce we sent.
        var config = await Metadata(s.TenantId!).GetConfigurationAsync(ct).ConfigureAwait(false);
        var check = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = config.Issuer,
            ValidAudience = s.ClientId,
            IssuerSigningKeys = config.SigningKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(5),
            LifetimeValidator = (notBefore, expires, _, _) =>
                (notBefore is null || notBefore <= time.GetUtcNow().UtcDateTime.AddMinutes(5)) && expires > time.GetUtcNow().UtcDateTime.AddMinutes(-5),
        }).ConfigureAwait(false);
        if (!check.IsValid) return new(null, null, "Microsoft's sign-in token didn't check out. Make sure the tenant and app IDs are right.");
        var claims = check.ClaimsIdentity;
        if (claims.FindFirst("nonce")?.Value != saved.Nonce) return new(null, null, "That sign-in didn't match. Try again.");
        var oid = claims.FindFirst("oid")?.Value;
        var upn = claims.FindFirst("preferred_username")?.Value ?? claims.FindFirst("email")?.Value;
        if (oid is null || string.IsNullOrWhiteSpace(upn)) return new(null, null, "Microsoft didn't say who you are.");

        var role = RoleFrom(s, claims.FindAll("roles").Select(c => c.Value), claims.FindAll("groups").Select(c => c.Value));
        return Link(oid, upn.Trim(), role);
    }

    /// <summary>The strongest role in the sign-in: app roles first (DeviceHaven.Admin...), then the chosen groups.</summary>
    public static string? RoleFrom(EntraSettings s, IEnumerable<string> roles, IEnumerable<string> groups)
    {
        var r = roles.Select(x => x.Trim().ToLowerInvariant()).ToHashSet();
        var g = groups.Select(x => x.Trim().ToLowerInvariant()).ToHashSet();
        bool Has(string role, string? group) =>
            r.Contains($"devicehaven.{role}") || r.Contains(role) || (group is { Length: > 0 } && g.Contains(group.Trim().ToLowerInvariant()));
        return Has(Roles.Admin, s.AdminGroup) ? Roles.Admin
            : Has(Roles.Technician, s.TechnicianGroup) ? Roles.Technician
            : Has(Roles.Viewer, s.ViewerGroup) ? Roles.Viewer
            : null;
    }

    /// <summary>
    /// The account for this Microsoft user: already linked, or a DeviceHaven account with the same username (linked now),
    /// or a new one when their sign-in gives them a role. With a role in the sign-in, the account follows it.
    /// </summary>
    private Result Link(string oid, string upn, string? role)
    {
        using var c = db.Open();
        long? id = null;
        string? username = null, current = null;
        using (var find = c.CreateCommand())
        {
            find.CommandText = "SELECT id, username, role FROM users WHERE entra_oid = $oid UNION ALL SELECT id, username, role FROM users WHERE entra_oid IS NULL AND username = $u LIMIT 1";
            find.Parameters.AddWithValue("$oid", oid);
            find.Parameters.AddWithValue("$u", upn);
            using var r = find.ExecuteReader();
            if (r.Read()) (id, username, current) = (r.GetInt64(0), r.GetString(1), r.GetString(2));
        }
        if (id is null || username is null)
        {
            if (role is null) return new(null, null, $"{upn} isn't allowed to use DeviceHaven. Ask an admin to give you a DeviceHaven role in Entra ID or add an account for you.");
            if (AuthService.UsernameProblem(upn) is not null) return new(null, null, "Your Microsoft username can't be used as a DeviceHaven username.");
            using var add = c.CreateCommand();
            add.CommandText = """
                INSERT INTO users (username, password_hash, role, created_at, entra_oid) VALUES ($u, $p, $r, $now, $oid)
                ON CONFLICT(username) DO NOTHING RETURNING id
                """;
            add.Parameters.AddWithValue("$u", upn);
            add.Parameters.AddWithValue("$p", Passwords.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))));   // no password sign-in
            add.Parameters.AddWithValue("$r", role);
            add.Parameters.AddWithValue("$now", time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            add.Parameters.AddWithValue("$oid", oid);
            if (add.ExecuteScalar() is not long created) return new(null, null, "Couldn't create your account. Ask an admin.");
            store.Audit(upn, "user.created", upn, $"Signed in with Microsoft, role {role}");
            return new(created, upn, null);
        }
        using (var update = c.CreateCommand())
        {
            update.CommandText = "UPDATE users SET entra_oid = $oid, role = COALESCE($r, role) WHERE id = $id";
            update.Parameters.AddWithValue("$oid", oid);
            update.Parameters.AddWithValue("$r", (object?)role ?? DBNull.Value);
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
        if (role is not null && role != current) store.Audit(username, "user.role_changed", username, $"{role} (from Microsoft Entra ID)");
        return new(id, username, null);
    }

    private ConfigurationManager<OpenIdConnectConfiguration> Metadata(string tenant)
    {
        lock (_lock)
        {
            if (_metadata.TryGetValue(tenant, out var m)) return m;
            var retriever = new HttpDocumentRetriever(Client()) { RequireHttps = true };
            return _metadata[tenant] = new ConfigurationManager<OpenIdConnectConfiguration>(
                $"{Authority}/{Uri.EscapeDataString(tenant)}/v2.0/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), retriever);
        }
    }

    /// <summary>Forget cached keys and metadata (after the tenant changes).</summary>
    public void Reset()
    {
        lock (_lock) _metadata.Clear();
    }
}
