using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>One entry in a Registry.pol file (the format gpedit.msc writes).</summary>
public sealed record PolEntry(string Key, string ValueName, uint Type, byte[] Data)
{
    public const uint RegSz = 1, RegDword = 4;

    public static PolEntry From(string key, RegistryValue v) => v.Type == "DWORD"
        ? new PolEntry(key, v.Name, RegDword, BitConverter.GetBytes(uint.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? u : unchecked((uint)int.Parse(v.Value, CultureInfo.InvariantCulture))))
        : new PolEntry(key, v.Name, RegSz, Encoding.Unicode.GetBytes(v.Value + "\0"));

    public string Id => $"{Key}|{ValueName}".ToUpperInvariant();
}

/// <summary>
/// Reads and writes Registry.pol: "PReg", version 1, then entries of
/// [key\0;value\0;type;size;data] with UTF-16 text and little-endian numbers.
/// </summary>
public static class PolFile
{
    private static readonly byte[] Header = [0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0];

    public static List<PolEntry> Read(byte[] bytes)
    {
        var list = new List<PolEntry>();
        if (bytes.Length < 8 || !bytes.AsSpan(0, 4).SequenceEqual(Header.AsSpan(0, 4))) return list;
        var i = 8;
        while (i + 2 <= bytes.Length)
        {
            if (Char(bytes, i) != '[') break;
            i += 2;
            var key = ReadString(bytes, ref i);
            Expect(bytes, ref i, ';');
            var name = ReadString(bytes, ref i);
            Expect(bytes, ref i, ';');
            var type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)); i += 4;
            Expect(bytes, ref i, ';');
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)); i += 4;
            Expect(bytes, ref i, ';');
            if (size < 0 || i + size > bytes.Length) throw new InvalidDataException("Registry.pol is damaged.");
            var data = bytes.AsSpan(i, size).ToArray(); i += size;
            Expect(bytes, ref i, ']');
            list.Add(new PolEntry(key, name, type, data));
        }
        return list;
    }

    public static byte[] Write(IEnumerable<PolEntry> entries)
    {
        using var ms = new MemoryStream();
        ms.Write(Header);
        void Text(string s) => ms.Write(Encoding.Unicode.GetBytes(s));
        void Number(uint n) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, n); ms.Write(b); }
        foreach (var e in entries)
        {
            Text("["); Text(e.Key + "\0"); Text(";"); Text(e.ValueName + "\0"); Text(";");
            Number(e.Type); Text(";"); Number((uint)e.Data.Length); Text(";");
            ms.Write(e.Data); Text("]");
        }
        return ms.ToArray();
    }

    private static char Char(byte[] b, int i) => (char)BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));

    private static void Expect(byte[] b, ref int i, char c)
    {
        if (i + 2 > b.Length || Char(b, i) != c) throw new InvalidDataException("Registry.pol is damaged.");
        i += 2;
    }

    private static string ReadString(byte[] b, ref int i)
    {
        var sb = new StringBuilder();
        while (i + 2 <= b.Length)
        {
            var c = Char(b, i); i += 2;
            if (c == '\0') return sb.ToString();
            sb.Append(c);
        }
        throw new InvalidDataException("Registry.pol is damaged.");
    }
}

/// <summary>
/// The PC's local Group Policy (what gpedit.msc edits): DeviceHaven adds its settings to
/// Machine\Registry.pol and User\Registry.pol, keeps everything else that's there, bumps the
/// version in gpt.ini and asks Windows to apply it. Windows then shows the settings as managed
/// by your organization, greys them out, lists them in gpresult, and reapplies them itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LocalGpo(ILogger log, string? root = null)
{
    private const string RegistryCse = "[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}]";
    private const string RegistryCseUser = "[{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F73-3407-48AE-BA88-E8213C6761F1}]";
    private readonly string _root = root ?? Path.Combine(Environment.SystemDirectory, "GroupPolicy");

    public string MachinePol => Path.Combine(_root, "Machine", "Registry.pol");
    public string UserPol => Path.Combine(_root, "User", "Registry.pol");

    /// <summary>
    /// Makes DeviceHaven's entries in one scope exactly <paramref name="ours"/>: entries it added
    /// before and no longer wants are taken out; anyone else's are left alone. Returns true if the file changed.
    /// </summary>
    public bool Update(bool machine, IReadOnlyList<PolEntry> ours, ISet<string> previouslyOurs)
    {
        var path = machine ? MachinePol : UserPol;
        var existing = File.Exists(path) ? PolFile.Read(File.ReadAllBytes(path)) : [];
        var wanted = ours.Select(e => e.Id).ToHashSet();
        var kept = existing.Where(e => !previouslyOurs.Contains(e.Id) && !wanted.Contains(e.Id)).ToList();
        var merged = kept.Concat(ours).ToList();
        var bytes = PolFile.Write(merged);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false;
        if (!File.Exists(path) && ours.Count == 0) return false;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true);
        BumpVersion(machine);
        return true;
    }

    /// <summary>Raises the version Windows uses to notice the change, and registers the registry policy extension.</summary>
    private void BumpVersion(bool machine)
    {
        var ini = Path.Combine(_root, "gpt.ini");
        var lines = File.Exists(ini) ? File.ReadAllLines(ini).ToList() : ["[General]"];
        if (!lines.Any(l => l.Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase))) lines.Insert(0, "[General]");

        string? Get(string name) => lines.FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..];
        void Set(string name, string value)
        {
            var at = lines.FindIndex(l => l.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
            if (at >= 0) lines[at] = $"{name}={value}";
            else lines.Insert(lines.FindIndex(l => l.Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase)) + 1, $"{name}={value}");
        }

        var version = uint.TryParse(Get("Version"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
        var machinePart = version & 0xFFFF;
        var userPart = version >> 16;
        if (machine) machinePart = machinePart >= 0xFFFF ? 1 : machinePart + 1;
        else userPart = userPart >= 0xFFFF ? 1 : userPart + 1;
        Set("Version", ((userPart << 16) | machinePart).ToString(CultureInfo.InvariantCulture));

        var name = machine ? "gPCMachineExtensionNames" : "gPCUserExtensionNames";
        var cse = machine ? RegistryCse : RegistryCseUser;
        var groups = (Get(name) ?? "").Split(']', StringSplitOptions.RemoveEmptyEntries).Select(g => g.Trim() + "]").Where(g => g.StartsWith('[')).ToList();
        if (!groups.Contains(cse, StringComparer.OrdinalIgnoreCase)) groups.Add(cse);
        Set(name, string.Concat(groups.OrderBy(g => g, StringComparer.OrdinalIgnoreCase)));

        File.WriteAllLines(ini, lines, Encoding.ASCII);
    }

    /// <summary>Applies the computer's policy now, the way gpupdate does, in the background.</summary>
    public void Refresh()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "gpupdate.exe"), "/target:computer /force")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using var p = Process.Start(start)!;
                _ = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(180_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } }
                else log.LogInformation("Group Policy refreshed (gpupdate exit code {Code})", p.ExitCode);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                log.LogWarning(ex, "gpupdate couldn't run");
            }
        });
    }
}
