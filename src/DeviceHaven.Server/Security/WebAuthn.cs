using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Formats.Cbor;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeviceHaven.Server.Security;

/// <summary>A passkey's public key, as the authenticator gave it (COSE), with its algorithm.</summary>
public sealed record PasskeyKey(byte[] CredentialId, byte[] PublicKey, int Alg, uint SignCount, bool UserVerified);

/// <summary>What the browser sends back from navigator.credentials.create().</summary>
public sealed record PasskeyRegistration(string? Id, string? ClientDataJson, string? AttestationObject);

/// <summary>What the browser sends back from navigator.credentials.get().</summary>
public sealed record PasskeyAssertion(string? Id, string? ClientDataJson, string? AuthenticatorData, string? Signature);

/// <summary>
/// Passkeys (WebAuthn): checks what the browser and the authenticator (Windows Hello, a phone, a password
/// manager or a security key) send back. Only the public key is kept. Attestation isn't asked for or trusted:
/// the passkey proves it's the same one each time, which is what sign-in needs. ES256 and RS256 keys.
/// </summary>
public static class WebAuthn
{
    public const int Es256 = -7, Rs256 = -257;
    private const byte UserPresent = 0x01, UserVerifiedFlag = 0x04, AttestedData = 0x40;

    /// <summary>
    /// The relying party id for a console address: its host name. Passkeys need a name (devicehaven.example.com
    /// or localhost); browsers refuse them on a bare IP address. Null when the address can't have passkeys.
    /// </summary>
    public static string? RpId(string host)
    {
        if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host.Trim('[', ']'), out _)) return null;
        return host.ToLowerInvariant();
    }

    public static string Base64Url(ReadOnlySpan<byte> data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromBase64Url(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 16384) return null;
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }

    /// <summary>Checks a new passkey. Returns its key, or why it can't be used (in words).</summary>
    public static (PasskeyKey? Key, string? Problem) VerifyRegistration(PasskeyRegistration r, string rpId, byte[] challenge)
    {
        if (CheckClientData(r.ClientDataJson, "webauthn.create", rpId, challenge) is { } problem) return (null, problem);
        if (FromBase64Url(r.AttestationObject) is not { } attestation) return (null, "The passkey's reply couldn't be read.");
        byte[]? authData = null;
        try
        {
            var reader = new CborReader(attestation, CborConformanceMode.Lax);
            var n = reader.ReadStartMap() ?? throw new CborContentException("indefinite map");
            for (var i = 0; i < n; i++)
            {
                var key = reader.ReadTextString();
                if (key == "authData") authData = reader.ReadByteString();
                else reader.SkipValue();
            }
        }
        catch (Exception ex) when (ex is CborContentException or InvalidOperationException or FormatException)
        {
            return (null, "The passkey's reply couldn't be read.");
        }
        if (authData is null || authData.Length < 37 + 18) return (null, "The passkey's reply couldn't be read.");
        if (CheckAuthData(authData, rpId, requireVerified: false) is { } authProblem) return (null, authProblem);
        if ((authData[32] & AttestedData) == 0) return (null, "The passkey didn't send its key.");

        var idLength = BinaryPrimitives.ReadUInt16BigEndian(authData.AsSpan(53, 2));
        if (idLength is 0 or > 1023 || authData.Length < 55 + idLength + 1) return (null, "The passkey's reply couldn't be read.");
        var credentialId = authData.AsSpan(55, idLength).ToArray();
        var coseStart = 55 + idLength;
        byte[] cose;
        int alg;
        try
        {
            var reader = new CborReader(authData.AsMemory(coseStart), CborConformanceMode.Lax, allowMultipleRootLevelValues: true);
            var before = reader.BytesRemaining;
            reader.SkipValue();
            cose = authData.AsSpan(coseStart, before - reader.BytesRemaining).ToArray();
            alg = ReadAlg(cose);
            using var _ = ImportKey(cose, alg);   // check it's a key we can use
        }
        catch (Exception ex) when (ex is CborContentException or InvalidOperationException or CryptographicException or FormatException or NotSupportedException)
        {
            return (null, "This kind of passkey isn't supported. Try Windows Hello, a phone or a password manager.");
        }
        if (!Base64Url(credentialId).Equals(r.Id, StringComparison.Ordinal)) return (null, "The passkey's reply didn't match.");
        var signCount = BinaryPrimitives.ReadUInt32BigEndian(authData.AsSpan(33, 4));
        return (new PasskeyKey(credentialId, cose, alg, signCount, (authData[32] & UserVerifiedFlag) != 0), null);
    }

    /// <summary>
    /// Checks a sign-in with a passkey against its stored key. Returns the new signature counter, or why it failed.
    /// requireVerified: the person must have unlocked the passkey (PIN, fingerprint, face), as when it replaces the password.
    /// </summary>
    public static (uint SignCount, string? Problem) VerifyAssertion(PasskeyAssertion a, string rpId, byte[] challenge,
        byte[] publicKey, int alg, uint storedCount, bool requireVerified)
    {
        if (CheckClientData(a.ClientDataJson, "webauthn.get", rpId, challenge) is { } problem) return (0, problem);
        if (FromBase64Url(a.AuthenticatorData) is not { Length: >= 37 } authData || FromBase64Url(a.Signature) is not { Length: > 0 } signature
            || FromBase64Url(a.ClientDataJson) is not { } clientData)
            return (0, "The passkey's reply couldn't be read.");
        if (CheckAuthData(authData, rpId, requireVerified) is { } authProblem) return (0, authProblem);

        var signed = new byte[authData.Length + 32];
        authData.CopyTo(signed, 0);
        SHA256.HashData(clientData, signed.AsSpan(authData.Length));
        try
        {
            using var key = ImportKey(publicKey, alg);
            var ok = key switch
            {
                ECDsa ec => ec.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
                RSA rsa => rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                _ => false,
            };
            if (!ok) return (0, "The passkey's signature isn't right.");
        }
        catch (Exception ex) when (ex is CryptographicException or CborContentException or InvalidOperationException or FormatException)
        {
            return (0, "The passkey's signature isn't right.");
        }

        // A counter that goes backwards means the passkey may have been copied. Synced passkeys always send 0.
        var count = BinaryPrimitives.ReadUInt32BigEndian(authData.AsSpan(33, 4));
        if ((count != 0 || storedCount != 0) && count <= storedCount) return (0, "This passkey looks like a copy. Remove it and add it again.");
        return (count, null);
    }

    private static string? CheckClientData(string? clientDataText, string type, string rpId, byte[] challenge)
    {
        if (FromBase64Url(clientDataText) is not { } bytes) return "The passkey's reply couldn't be read.";
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() != type) return "The passkey's reply was for something else.";
            var sent = FromBase64Url(root.GetProperty("challenge").GetString());
            if (sent is null || !CryptographicOperations.FixedTimeEquals(sent, challenge)) return "That passkey request has expired. Try again.";
            if (!Uri.TryCreate(root.GetProperty("origin").GetString(), UriKind.Absolute, out var origin)
                || !origin.Host.Equals(rpId, StringComparison.OrdinalIgnoreCase)
                || !(origin.Scheme == Uri.UriSchemeHttps || (origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)))
                return "The passkey was used on a different web address.";
            if (root.TryGetProperty("crossOrigin", out var cross) && cross.ValueKind == JsonValueKind.True) return "The passkey was used inside another site.";
            return null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "The passkey's reply couldn't be read.";
        }
    }

    private static string? CheckAuthData(byte[] authData, string rpId, bool requireVerified)
    {
        if (!CryptographicOperations.FixedTimeEquals(authData.AsSpan(0, 32), SHA256.HashData(Encoding.UTF8.GetBytes(rpId))))
            return "The passkey belongs to a different web address.";
        if ((authData[32] & UserPresent) == 0) return "The passkey wasn't confirmed by a person.";
        if (requireVerified && (authData[32] & UserVerifiedFlag) == 0) return "The passkey needs your PIN, fingerprint or face to sign in without a password.";
        return null;
    }

    /// <summary>A COSE key's entries: label → whole number or bytes.</summary>
    private static Dictionary<int, object> ReadCose(byte[] cose)
    {
        var reader = new CborReader(cose, CborConformanceMode.Lax);
        var n = reader.ReadStartMap() ?? throw new CborContentException("indefinite map");
        var entries = new Dictionary<int, object>();
        for (var i = 0; i < n; i++)
        {
            var label = reader.ReadInt32();
            entries[label] = reader.PeekState() switch
            {
                CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger => reader.ReadInt32(),
                CborReaderState.ByteString => reader.ReadByteString(),
                _ => SkipTo(reader),
            };
        }
        return entries;

        static object SkipTo(CborReader r) { r.SkipValue(); return 0; }
    }

    private static int ReadAlg(byte[] cose) =>
        ReadCose(cose).GetValueOrDefault(3) is int alg ? alg : throw new CborContentException("no algorithm");

    /// <summary>The COSE key as a .NET key: EC2 P-256 for ES256, RSA (2048 bits or more) for RS256.</summary>
    private static AsymmetricAlgorithm ImportKey(byte[] cose, int alg)
    {
        var e = ReadCose(cose);
        var kty = e.GetValueOrDefault(1) as int?;
        if (alg == Es256 && kty == 2 && e.GetValueOrDefault(-1) is 1 && e.GetValueOrDefault(-2) is byte[] { Length: 32 } x && e.GetValueOrDefault(-3) is byte[] { Length: 32 } y)
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
        if (alg == Rs256 && kty == 3 && e.GetValueOrDefault(-1) is byte[] { Length: >= 256 } modulus && e.GetValueOrDefault(-2) is byte[] { Length: > 0 } exponent)
        {
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
            return rsa;
        }
        throw new NotSupportedException($"Unsupported key {alg}/{kty}");
    }
}

/// <summary>
/// Passkey challenges handed out and not yet used: one use each, gone after 5 minutes. Kept in memory: a
/// restart only means asking again.
/// </summary>
public sealed class PasskeyChallenges(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, (byte[] Challenge, string Purpose, long? UserId, DateTimeOffset Expires)> _open = new();

    /// <summary>A new challenge for this purpose ("register", "signin") and person (null: whoever's passkey it turns out to be).</summary>
    public byte[] Issue(string purpose, long? userId)
    {
        var now = time.GetUtcNow();
        foreach (var (k, v) in _open) if (v.Expires <= now) _open.TryRemove(k, out _);
        if (_open.Count > 10_000) _open.Clear();   // flooded: start again rather than grow
        var challenge = RandomNumberGenerator.GetBytes(32);
        _open[WebAuthn.Base64Url(challenge)] = (challenge, purpose, userId, now + Lifetime);
        return challenge;
    }

    /// <summary>Takes back the challenge in a browser's reply: null if it wasn't handed out for this, has expired or was used.</summary>
    public (byte[] Challenge, long? UserId)? Take(string? clientDataJson, string purpose)
    {
        if (WebAuthn.FromBase64Url(clientDataJson) is not { } bytes) return null;
        string? sent;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            sent = doc.RootElement.TryGetProperty("challenge", out var c) ? c.GetString() : null;
        }
        catch (JsonException) { return null; }
        if (sent is null || !_open.TryRemove(sent, out var open)) return null;
        if (open.Purpose != purpose || open.Expires <= time.GetUtcNow()) return null;
        return (open.Challenge, open.UserId);
    }
}
