using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Security;

/// <summary>
/// Lets you create the first admin account from another PC, which a server
/// with no screen (a Linux container) needs. Until the first account exists,
/// the server keeps a random one-time code in its locked data folder. Anyone
/// opening the console from elsewhere must enter it; only someone who can
/// sign in to the server itself can read it (`devicehaven-server setup-code`).
/// From the server itself (https://localhost) no code is needed.
/// </summary>
public sealed class SetupCode(IOptions<ServerOptions> options)
{
    private string FilePath => Path.Combine(options.Value.ResolveDataDirectory(), "setup-code.txt");

    /// <summary>The current code, made on first use.</summary>
    public string Get()
    {
        if (File.Exists(FilePath)) return File.ReadAllText(FilePath).Trim();
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var chars = RandomNumberGenerator.GetString(alphabet, 16);
        var code = string.Join('-', Enumerable.Range(0, 4).Select(i => chars.Substring(i * 4, 4)));
        File.WriteAllText(FilePath, code);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return code;
    }

    public bool Matches(string? entered)
    {
        if (string.IsNullOrWhiteSpace(entered) || !File.Exists(FilePath)) return false;
        var a = Encoding.UTF8.GetBytes(Normalize(entered));
        var b = Encoding.UTF8.GetBytes(Normalize(Get()));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void Forget()
    {
        try { File.Delete(FilePath); } catch (IOException) { }
    }

    private static string Normalize(string s) => new(s.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
}
