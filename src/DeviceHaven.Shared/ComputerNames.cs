using System.Security.Cryptography;
using System.Text;

namespace DeviceHaven.Shared;

/// <summary>
/// PC names made from a pattern, such as FAM-{serial}: worked out at each PC as it installs,
/// because only the PC knows its serial number.
/// </summary>
public static class ComputerNames
{
    public const int MaxLength = 15;
    private const string Tokens = "{serial} {mac} {rand}";

    /// <summary>Serial numbers PC makers leave in when they don't set one.</summary>
    private static readonly string[] Placeholders =
        ["TOBEFILLEDBYOEM", "DEFAULTSTRING", "SYSTEMSERIALNUMBER", "0", "NONE", "NA", "123456789", "0123456789", "CHASSISSERIALNUMBER"];

    public static bool IsPattern(string? name) => name?.Contains('{', StringComparison.Ordinal) == true;

    /// <summary>Null when the pattern is fine, otherwise what's wrong with it.</summary>
    public static string? Check(string pattern)
    {
        var literal = new StringBuilder();
        var tokens = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '{')
            {
                var end = pattern.IndexOf('}', i);
                if (end < 0) return "A { in the PC name has no closing }.";
                var token = pattern[i..(end + 1)].ToLowerInvariant();
                if (!Tokens.Split(' ').Contains(token)) return $"{pattern[i..(end + 1)]} isn't something a PC name can use. Use {Tokens.Replace(" ", ", ", StringComparison.Ordinal)}.";
                tokens++;
                i = end;
            }
            else if (char.IsAsciiLetterOrDigit(pattern[i]) || pattern[i] == '-') literal.Append(pattern[i]);
            else return "PC names can only have letters, digits and dashes.";
        }
        if (tokens == 0) return null;
        if (literal.Length > MaxLength - 2) return $"Leave room for the serial number: PC names are at most {MaxLength} characters.";
        return null;
    }

    /// <summary>The PC's name: tokens filled in, cut to 15 characters (keeping the end of the serial, which differs most).</summary>
    public static string Resolve(string pattern, string? serial, IReadOnlyList<string> macs)
    {
        var parts = new List<(bool Token, string Text)>();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '{' && pattern.IndexOf('}', i) is var end and > 0)
            {
                var token = pattern[i..(end + 1)].ToLowerInvariant();
                parts.Add((true, token switch
                {
                    "{serial}" => Clean(serial) is { Length: > 0 } s && !Placeholders.Contains(s) ? s : Random(6),
                    "{mac}" => macs.Select(Clean).FirstOrDefault(m => m.Length >= 6) is { } mac ? mac[^6..] : Random(6),
                    _ => Random(4),
                }));
                i = end;
            }
            else parts.Add((false, pattern[i].ToString()));
        }
        // Too long: shorten the filled-in parts from the front, never the words you typed.
        var fixedLength = parts.Where(p => !p.Token).Sum(p => p.Text.Length);
        var room = Math.Max(1, MaxLength - fixedLength);
        var filled = parts.Where(p => p.Token).Sum(p => p.Text.Length);
        var name = new StringBuilder();
        foreach (var (token, text) in parts)
        {
            if (!token || filled <= room) { name.Append(text); continue; }
            var keep = Math.Max(1, text.Length * room / Math.Max(1, filled));
            name.Append(text[^Math.Min(keep, text.Length)..]);
        }
        var result = name.ToString().ToUpperInvariant().Trim('-');
        if (result.Length > MaxLength) result = result[..MaxLength].TrimEnd('-');
        if (result.Length == 0 || result.All(char.IsAsciiDigit)) result = ("PC-" + result)[..Math.Min(MaxLength, 3 + result.Length)];
        return result;
    }

    /// <summary>Puts the name into an answer file whose ComputerName is "*" (Windows picks one).</summary>
    public static string Apply(string answerFile, string name) =>
        answerFile.Replace("<ComputerName>*</ComputerName>", $"<ComputerName>{name}</ComputerName>", StringComparison.Ordinal);

    private static string Clean(string? text) =>
        new((text ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string Random(int length)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return new string(Enumerable.Range(0, length).Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
    }
}
