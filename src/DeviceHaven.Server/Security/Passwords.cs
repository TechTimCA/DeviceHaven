using System.Globalization;
using System.Security.Cryptography;

namespace DeviceHaven.Server.Security;

/// <summary>
/// Password storage: PBKDF2 with SHA-256, a random 16-byte salt and 600,000
/// iterations (the current OWASP recommendation). Only the hash is stored.
/// </summary>
public static class Passwords
{
    public const int MinLength = 12;
    private const int Iterations = 600_000;
    private const int SaltBytes = 16, HashBytes = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256") return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations < 100_000) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Returns why a new password isn't acceptable, or null if it is.</summary>
    public static string? Problem(string? password, string? username)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength)
            return $"Use at least {MinLength} characters. A short sentence works well.";
        if (password.Length > 256) return "That password is too long (256 characters at most).";
        if (username is not null && password.Contains(username, StringComparison.OrdinalIgnoreCase))
            return "The password can't contain the username.";
        if (password.Distinct().Count() < 5) return "That password is too easy to guess.";
        return null;
    }

    /// <summary>A random password for resets, shown once: 20 characters with no look-alike letters.</summary>
    public static string NewRandom()
    {
        const string chars = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789";
        return string.Create(20, chars, (span, c) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = c[RandomNumberGenerator.GetInt32(c.Length)];
        });
    }
}
