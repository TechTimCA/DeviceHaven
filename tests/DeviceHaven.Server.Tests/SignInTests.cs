using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Server.Security;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

public sealed class SignInTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private const string Password = "correct horse battery staple";

    public void Dispose() => _factory.Dispose();

    private sealed record StageReply(string Stage);

    private static string CodeNow(string base32Secret, DateTimeOffset now, int offsetSteps = 0) =>
        Totp.CodeAt(FromBase32(base32Secret), Totp.StepAt(now) + offsetSteps);

    private static byte[] FromBase32(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return [.. bytes];
    }

    /// <summary>Creates the first admin from the server, sets up two-step sign-in, returns the secret.</summary>
    private async Task<(HttpClient Client, string Secret)> SetUpFirstAdminAsync()
    {
        var client = _factory.CreateBrowserClient();
        var setup = await client.PostAsJsonAsync("/api/auth/setup", new { username = "tim", password = Password });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);

        // Can't see anything until two-step sign-in is set up.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/devices")).StatusCode);

        var mfa = await client.GetFromJsonAsync<MfaSetup>("/api/auth/mfa/setup");
        Assert.StartsWith("otpauth://totp/DeviceHaven:tim?secret=", mfa!.Uri, StringComparison.Ordinal);
        Assert.StartsWith("data:image/png;base64,", mfa.QrPng, StringComparison.Ordinal);

        var enroll = await client.PostAsJsonAsync("/api/auth/mfa/enroll", new { code = CodeNow(mfa.Secret, _factory.Time.GetUtcNow()) });
        Assert.Equal(HttpStatusCode.OK, enroll.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/devices")).StatusCode);
        return (client, mfa.Secret);
    }

    [Fact]
    public async Task First_admin_can_only_be_created_on_the_server_itself()
    {
        using var client = _factory.CreateBrowserClient();
        using var remote = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup")
        {
            Content = JsonContent.Create(new { username = "attacker", password = Password }),
        };
        remote.Headers.Add(TestServerFactory.RemoteIpHeader, "192.168.1.66");
        var response = await client.SendAsync(remote);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var status = await client.GetFromJsonAsync<AuthStatus>("/api/auth/status");
        Assert.True(status!.SetupRequired);
    }

    [Fact]
    public async Task Setup_only_works_once()
    {
        var (client, _) = await SetUpFirstAdminAsync();
        var again = await client.PostAsJsonAsync("/api/auth/setup", new { username = "second", password = Password });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Sign_in_needs_the_password_and_then_a_code()
    {
        var (_, secret) = await SetUpFirstAdminAsync();
        _factory.Time.Advance(TimeSpan.FromMinutes(1));

        using var browser = _factory.CreateBrowserClient();
        var wrong = await browser.PostAsJsonAsync("/api/auth/login", new { username = "tim", password = "not the password at all" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        var login = await browser.PostAsJsonAsync("/api/auth/login", new { username = "TIM", password = Password });
        Assert.Equal("code", (await login.Content.ReadFromJsonAsync<StageReply>())!.Stage);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/devices")).StatusCode);

        var badCode = await browser.PostAsJsonAsync("/api/auth/verify", new { code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, badCode.StatusCode);

        var code = CodeNow(secret, _factory.Time.GetUtcNow());
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/verify", new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/devices")).StatusCode);

        // The same code can't be used again, even by someone who watched it being typed.
        using var other = _factory.CreateBrowserClient();
        await other.PostAsJsonAsync("/api/auth/login", new { username = "tim", password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.PostAsJsonAsync("/api/auth/verify", new { code })).StatusCode);
    }

    [Fact]
    public async Task Too_many_wrong_passwords_lock_the_account_for_15_minutes()
    {
        await SetUpFirstAdminAsync();
        using var browser = _factory.CreateBrowserClient();
        for (var i = 0; i < AuthService.MaxFailedLogins; i++)
            await browser.PostAsJsonAsync("/api/auth/login", new { username = "tim", password = $"wrong guess number {i}" });

        var locked = await browser.PostAsJsonAsync("/api/auth/login", new { username = "tim", password = Password });
        Assert.Equal(HttpStatusCode.Locked, locked.StatusCode);

        _factory.Time.Advance(AuthService.LockoutTime + TimeSpan.FromSeconds(1));
        var after = await browser.PostAsJsonAsync("/api/auth/login", new { username = "tim", password = Password });
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Read_only_accounts_can_look_but_not_change()
    {
        using var viewer = _factory.CreateAdminClient(role: Roles.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/devices")).StatusCode);
        var change = await viewer.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Browser_changes_need_the_console_header()
    {
        var (client, _) = await SetUpFirstAdminAsync();
        client.DefaultRequestHeaders.Remove(AuthEndpoints.CsrfHeader);
        var forged = await client.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task Weak_passwords_are_refused()
    {
        using var client = _factory.CreateBrowserClient();
        var response = await client.PostAsJsonAsync("/api/auth/setup", new { username = "tim", password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_last_admin_cant_be_removed_or_demoted()
    {
        await SetUpFirstAdminAsync();
        using var admin = _factory.CreateAdminClient();
        var users = await admin.GetFromJsonAsync<List<UserInfo>>("/api/admin/users");
        var tim = users!.Single();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/admin/users/{tim.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/admin/users/{tim.Id}/role", new { role = "viewer" })).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_the_session()
    {
        var (client, _) = await SetUpFirstAdminAsync();
        await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/devices")).StatusCode);
    }

    [Fact]
    public void Passwords_are_stored_as_slow_salted_hashes()
    {
        var a = Passwords.Hash(Password);
        var b = Passwords.Hash(Password);
        Assert.NotEqual(a, b);
        Assert.StartsWith("pbkdf2-sha256$600000$", a, StringComparison.Ordinal);
        Assert.True(Passwords.Verify(Password, a));
        Assert.False(Passwords.Verify(Password + "!", a));
    }

    [Fact]
    public void Totp_matches_the_rfc_6238_test_vector()
    {
        // RFC 6238 appendix B, SHA-1, T = 59 s → 94287082 (8 digits); we use the last 6.
        var secret = "12345678901234567890"u8.ToArray();
        Assert.Equal("287082", Totp.CodeAt(secret, 59 / 30));
    }

    [Fact]
    public async Task Users_are_audited_by_name()
    {
        var (client, _) = await SetUpFirstAdminAsync();
        await client.PostAsJsonAsync("/api/admin/enrollment-codes", new { validHours = 1 });
        var audit = _factory.Services.GetRequiredService<Data.Store>().ReadAudit(20);
        Assert.Contains(audit, a => a.Action == "enrollment_code.created" && a.Actor == "tim");
    }
}
