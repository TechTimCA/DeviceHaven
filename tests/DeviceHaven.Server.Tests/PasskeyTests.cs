using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Server.Endpoints;
using DeviceHaven.Server.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>
/// Passkeys and recovery codes for the second step of signing in (and passkeys instead of the password),
/// and each person's own page for changing them. A software passkey stands in for Windows Hello or a phone.
/// </summary>
public sealed class PasskeyTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private const string Password = "correct horse battery staple";

    public void Dispose() => _factory.Dispose();

    private sealed record Reply(string Stage, string[]? Methods, string[]? RecoveryCodes, int? RecoveryCodesLeft);

    /// <summary>A passkey in software: makes a P-256 key and signs like a real authenticator.</summary>
    private sealed class SoftPasskey : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);
        public string Id => WebAuthn.Base64Url(CredentialId);
        public uint Count { get; set; }
        public string Origin { get; set; } = "https://localhost";

        public void Dispose() => _key.Dispose();

        private string ClientData(string type, string challenge) =>
            WebAuthn.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin = Origin, crossOrigin = false }));

        private byte[] AuthData(string rpId, byte flags, byte[]? attested = null)
        {
            var data = new byte[37 + (attested?.Length ?? 0)];
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rpId), data);
            data[32] = flags;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(33), Count);
            attested?.CopyTo(data, 37);
            return data;
        }

        public object Create(JsonElement options, string? name = null)
        {
            var p = _key.ExportParameters(false);
            var cose = new CborWriter();
            cose.WriteStartMap(5);
            cose.WriteInt32(1); cose.WriteInt32(2);       // kty: EC2
            cose.WriteInt32(3); cose.WriteInt32(-7);      // alg: ES256
            cose.WriteInt32(-1); cose.WriteInt32(1);      // crv: P-256
            cose.WriteInt32(-2); cose.WriteByteString(p.Q.X!);
            cose.WriteInt32(-3); cose.WriteByteString(p.Q.Y!);
            cose.WriteEndMap();
            var key = cose.Encode();

            var attested = new byte[16 + 2 + CredentialId.Length + key.Length];
            BinaryPrimitives.WriteUInt16BigEndian(attested.AsSpan(16), (ushort)CredentialId.Length);
            CredentialId.CopyTo(attested, 18);
            key.CopyTo(attested, 18 + CredentialId.Length);

            var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;
            var att = new CborWriter();
            att.WriteStartMap(3);
            att.WriteTextString("fmt"); att.WriteTextString("none");
            att.WriteTextString("attStmt"); att.WriteStartMap(0); att.WriteEndMap();
            att.WriteTextString("authData"); att.WriteByteString(AuthData(rpId, 0x45, attested));
            att.WriteEndMap();
            return new
            {
                id = Id, name,
                clientDataJson = ClientData("webauthn.create", options.GetProperty("challenge").GetString()!),
                attestationObject = WebAuthn.Base64Url(att.Encode()),
            };
        }

        public PasskeyAssertion Sign(JsonElement options, bool verified = true)
        {
            Count++;
            var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!);
            var authData = AuthData(options.GetProperty("rpId").GetString()!, (byte)(0x01 | (verified ? 0x04 : 0)));
            var signed = authData.Concat(SHA256.HashData(WebAuthn.FromBase64Url(clientData)!)).ToArray();
            var signature = _key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new PasskeyAssertion(Id, clientData, WebAuthn.Base64Url(authData), WebAuthn.Base64Url(signature));
        }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The first admin, signed in up to the point of setting up two-step sign-in.</summary>
    private async Task<HttpClient> NewAdminAsync()
    {
        var client = _factory.CreateBrowserClient();
        Assert.Equal("enroll", (await (await client.PostAsJsonAsync("/api/auth/setup", new { username = "alex", password = Password })).Content.ReadFromJsonAsync<Reply>())!.Stage);
        return client;
    }

    /// <summary>The first admin, set up with a passkey only. Returns the browser and its recovery codes.</summary>
    private async Task<(HttpClient Client, string[] Codes)> AdminWithPasskeyAsync(SoftPasskey passkey)
    {
        var client = await NewAdminAsync();
        var options = await Json(await client.PostAsJsonAsync("/api/auth/passkey/register-options", new { }));
        Assert.Equal("required", options.GetProperty("authenticatorSelection").GetProperty("residentKey").GetString());
        var reply = (await (await client.PostAsJsonAsync("/api/auth/passkey/register", passkey.Create(options, "Laptop"))).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal("done", reply.Stage);
        Assert.Equal(10, reply.RecoveryCodes!.Length);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/devices")).StatusCode);
        return (client, reply.RecoveryCodes);
    }

    private async Task<HttpClient> SignInPasswordAsync()
    {
        var browser = _factory.CreateBrowserClient();
        var login = (await (await browser.PostAsJsonAsync("/api/auth/login", new { username = "alex", password = Password })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal("code", login.Stage);
        return browser;
    }

    [Fact]
    public async Task A_passkey_can_be_the_second_step()
    {
        using var passkey = new SoftPasskey();
        await AdminWithPasskeyAsync(passkey);

        using var browser = _factory.CreateBrowserClient();
        var login = (await (await browser.PostAsJsonAsync("/api/auth/login", new { username = "alex", password = Password })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal(["passkey", "recovery"], login.Methods!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/devices")).StatusCode);

        var options = await Json(await browser.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(passkey.Id, options.GetProperty("allowCredentials")[0].GetProperty("id").GetString());
        // After the password, a touch is enough: no PIN or fingerprint needed.
        Assert.Equal("done", (await (await browser.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options, verified: false))).Content.ReadFromJsonAsync<Reply>())!.Stage);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/devices")).StatusCode);
    }

    [Fact]
    public async Task A_passkey_without_a_password_must_be_unlocked()
    {
        using var passkey = new SoftPasskey();
        await AdminWithPasskeyAsync(passkey);

        using var browser = _factory.CreateBrowserClient();
        var options = await Json(await browser.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal("required", options.GetProperty("userVerification").GetString());
        Assert.Equal(0, options.GetProperty("allowCredentials").GetArrayLength());
        var touchOnly = await browser.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options, verified: false));
        Assert.Equal(HttpStatusCode.Unauthorized, touchOnly.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/devices")).StatusCode);

        options = await Json(await browser.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/devices")).StatusCode);
    }

    [Fact]
    public async Task Replies_can_not_be_replayed_forged_or_used_from_another_site()
    {
        using var passkey = new SoftPasskey();
        await AdminWithPasskeyAsync(passkey);
        using var browser = _factory.CreateBrowserClient();

        var options = await Json(await browser.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        var good = passkey.Sign(options);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/passkey/signin", good)).StatusCode);
        using var thief = _factory.CreateBrowserClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await thief.PostAsJsonAsync("/api/auth/passkey/signin", good)).StatusCode);

        options = await Json(await thief.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        var signed = passkey.Sign(options);
        var forged = signed with { Signature = WebAuthn.Base64Url(new byte[70]) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.PostAsJsonAsync("/api/auth/passkey/signin", forged)).StatusCode);

        options = await Json(await thief.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        passkey.Origin = "https://phishing.example";
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);

        // An unknown passkey, and a challenge that has expired.
        using var stranger = new SoftPasskey();
        options = await Json(await thief.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.PostAsJsonAsync("/api/auth/passkey/signin", stranger.Sign(options))).StatusCode);
        passkey.Origin = "https://localhost";
        options = await Json(await thief.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        _factory.Time.Advance(PasskeyChallenges.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.BadRequest, (await thief.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.GetAsync("/api/admin/devices")).StatusCode);
    }

    [Fact]
    public async Task A_copied_passkey_is_refused()
    {
        using var passkey = new SoftPasskey();
        await AdminWithPasskeyAsync(passkey);
        using var browser = _factory.CreateBrowserClient();
        passkey.Count = 10;
        var options = await Json(await browser.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);
        passkey.Count = 3;   // behind the last one seen
        using var copy = _factory.CreateBrowserClient();
        options = await Json(await copy.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await copy.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);
    }

    [Fact]
    public async Task Passkeys_need_a_named_address()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://192.168.1.20:8443"), HandleCookies = true });
        client.DefaultRequestHeaders.Add(AuthEndpoints.CsrfHeader, "1");
        var status = await client.GetFromJsonAsync<AuthStatus>("/api/auth/status");
        Assert.False(status!.Passkeys);
        var options = await client.PostAsJsonAsync("/api/auth/passkey/signin-options", new { });
        Assert.Equal(HttpStatusCode.BadRequest, options.StatusCode);
        Assert.Contains("no_passkeys_here", await options.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var named = _factory.CreateBrowserClient();
        Assert.True((await named.GetFromJsonAsync<AuthStatus>("/api/auth/status"))!.Passkeys);
    }

    [Fact]
    public async Task Each_recovery_code_works_once()
    {
        using var passkey = new SoftPasskey();
        var (_, codes) = await AdminWithPasskeyAsync(passkey);

        using var first = await SignInPasswordAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.PostAsJsonAsync("/api/auth/recovery", new { code = "AAAA-BBBB-CCCC-DDDD" })).StatusCode);
        var used = (await (await first.PostAsJsonAsync("/api/auth/recovery", new { code = codes[0].ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal) })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal("done", used.Stage);
        Assert.Equal(9, used.RecoveryCodesLeft);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/admin/devices")).StatusCode);

        using var second = await SignInPasswordAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.PostAsJsonAsync("/api/auth/recovery", new { code = codes[0] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.PostAsJsonAsync("/api/auth/recovery", new { code = codes[1] })).StatusCode);

        // A recovery code is only ever the second step, never instead of the password.
        using var noPassword = _factory.CreateBrowserClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await noPassword.PostAsJsonAsync("/api/auth/recovery", new { code = codes[2] })).StatusCode);
    }

    [Fact]
    public async Task Setting_up_the_app_gives_recovery_codes_too()
    {
        using var client = await NewAdminAsync();
        var mfa = await client.GetFromJsonAsync<MfaSetup>("/api/auth/mfa/setup");
        var code = Totp.CodeAt(Base32(mfa!.Secret), Totp.StepAt(_factory.Time.GetUtcNow()));
        var reply = (await (await client.PostAsJsonAsync("/api/auth/mfa/enroll", new { code })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal("done", reply.Stage);
        Assert.Equal(10, reply.RecoveryCodes!.Distinct().Count());

        _factory.Time.Advance(TimeSpan.FromMinutes(1));
        using var browser = _factory.CreateBrowserClient();
        var login = (await (await browser.PostAsJsonAsync("/api/auth/login", new { username = "alex", password = Password })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal(["app", "recovery"], login.Methods!);
    }

    [Fact]
    public async Task Changes_ask_for_the_password_and_keep_one_way_to_sign_in()
    {
        using var passkey = new SoftPasskey();
        var (client, codes) = await AdminWithPasskeyAsync(passkey);

        var account = await client.GetFromJsonAsync<JsonElement>("/api/auth/account");
        Assert.False(account.GetProperty("app").GetBoolean());
        Assert.Equal(10, account.GetProperty("recoveryCodesLeft").GetInt32());
        var key = account.GetProperty("passkeys")[0];
        Assert.Equal("Laptop", key.GetProperty("name").GetString());
        var id = key.GetProperty("id").GetInt64();

        // The only way to do the second step can't be removed, even with the password.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"/api/auth/account/passkeys/{id}/remove", new { password = "not my password" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/auth/account/passkeys/{id}/remove", new { password = Password })).StatusCode);

        // A second passkey from the account page needs the password.
        using var phone = new SoftPasskey();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/passkey/register-options", new { password = "not my password" })).StatusCode);
        var options = await Json(await client.PostAsJsonAsync("/api/auth/passkey/register-options", new { password = Password }));
        Assert.Equal(passkey.Id, options.GetProperty("excludeCredentials")[0].GetProperty("id").GetString());
        var added = await Json(await client.PostAsJsonAsync("/api/auth/passkey/register", phone.Create(options, "Phone")));
        Assert.False(added.TryGetProperty("recoveryCodes", out var none) && none.ValueKind == JsonValueKind.Array);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/auth/account/passkeys/{id}", new { name = "Old laptop" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/auth/account/passkeys/{id}/remove", new { password = Password })).StatusCode);
        account = await client.GetFromJsonAsync<JsonElement>("/api/auth/account");
        Assert.Equal("Phone", account.GetProperty("passkeys").EnumerateArray().Single().GetProperty("name").GetString());

        // New recovery codes need the password, and the old ones stop working.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/account/recovery-codes", new { password = "" })).StatusCode);
        var fresh = await Json(await client.PostAsJsonAsync("/api/auth/account/recovery-codes", new { password = Password }));
        Assert.Equal(10, fresh.GetProperty("recoveryCodes").GetArrayLength());
        using var browser = await SignInPasswordAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/auth/recovery", new { code = codes[3] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/recovery", new { code = fresh.GetProperty("recoveryCodes")[0].GetString() })).StatusCode);

        // An app alongside the passkey: the code from the new app confirms it. Then it can be removed again.
        var app = await client.PostAsJsonAsync("/api/auth/account/app", new { password = Password });
        var setup = (await app.Content.ReadFromJsonAsync<MfaSetup>())!;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/auth/account/app/confirm", new { code = "000000" })).StatusCode);
        var appCode = Totp.CodeAt(Base32(setup.Secret), Totp.StepAt(_factory.Time.GetUtcNow()));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/auth/account/app/confirm", new { code = appCode })).StatusCode);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/auth/account")).GetProperty("app").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/auth/account/app/remove", new { password = Password })).StatusCode);

        var store = _factory.Services.GetRequiredService<Data.Store>();
        var actions = store.ReadAudit(100).Select(a => a.Action).ToList();
        Assert.Contains("mfa.passkey_added", actions);
        Assert.Contains("mfa.passkey_removed", actions);
        Assert.Contains("mfa.change_refused", actions);
        Assert.Contains("mfa.app_added", actions);
        Assert.Contains("mfa.app_removed", actions);
    }

    [Fact]
    public async Task The_app_can_not_be_removed_when_it_is_the_only_way()
    {
        using var client = await NewAdminAsync();
        var mfa = await client.GetFromJsonAsync<MfaSetup>("/api/auth/mfa/setup");
        await client.PostAsJsonAsync("/api/auth/mfa/enroll", new { code = Totp.CodeAt(Base32(mfa!.Secret), Totp.StepAt(_factory.Time.GetUtcNow())) });
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/auth/account/app/remove", new { password = Password })).StatusCode);
    }

    [Fact]
    public async Task Resetting_two_step_sign_in_from_the_server_keeps_the_password()
    {
        using var passkey = new SoftPasskey();
        var (_, codes) = await AdminWithPasskeyAsync(passkey);

        Assert.Equal(0, ServerCli.Run(["reset-mfa", "--username", "alex"], _factory.Services));

        using var browser = _factory.CreateBrowserClient();
        var login = (await (await browser.PostAsJsonAsync("/api/auth/login", new { username = "alex", password = Password })).Content.ReadFromJsonAsync<Reply>())!;
        Assert.Equal("enroll", login.Stage);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/auth/recovery", new { code = codes[0] })).StatusCode);

        using var noPassword = _factory.CreateBrowserClient();
        var options = await Json(await noPassword.PostAsJsonAsync("/api/auth/passkey/signin-options", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await noPassword.PostAsJsonAsync("/api/auth/passkey/signin", passkey.Sign(options))).StatusCode);
        Assert.Contains("user.mfa_reset_from_server", _factory.Services.GetRequiredService<Data.Store>().ReadAudit(20).Select(a => a.Action));
    }

    private static byte[] Base32(string s)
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
}
