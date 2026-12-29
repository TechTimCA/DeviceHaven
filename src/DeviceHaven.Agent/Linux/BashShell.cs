using System.Diagnostics;
using System.Text;

namespace DeviceHaven.Agent.Linux;

/// <summary>
/// bash (or sh where there's no bash) as root, kept running between commands, for the console's shell. Each command
/// is sent inside a quoted here-document and run with eval, so any text works and nothing is half-typed, and the
/// folder and variables carry over. A marker line after each command says it's finished and where it is.
/// Programs that need a full terminal (vim, top) won't work: like the Windows PowerShell, it's line by line.
/// </summary>
public sealed class BashShell(ILogger log) : IShellProcess
{
    private readonly string _id = Guid.NewGuid().ToString("N");
    private Process? _process;
    private bool _disposed;

    public string Name => "The shell";

    public event Action<string, bool>? Output;
    public event Action<string>? Ready;
    public event Action? Exited;

    private string Marker => "\u0002DH" + _id;

    public void Start()
    {
        var bash = LinuxFacts.Which("bash");
        var psi = new ProcessStartInfo(bash ?? "/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(UnixScripts.Home) ? UnixScripts.Home : "/",
        };
        if (bash is not null) { psi.ArgumentList.Add("--noprofile"); psi.ArgumentList.Add("--norc"); }
        psi.Environment["HOME"] = UnixScripts.Home;
        psi.Environment["PATH"] = UnixScripts.SearchPath;
        psi.Environment["TERM"] = "dumb";
        psi.Environment["PAGER"] = "cat";
        psi.Environment["SYSTEMD_PAGER"] = "";
        psi.Environment["DEBIAN_FRONTEND"] = "noninteractive";
        psi.Environment["LANG"] = OperatingSystem.IsMacOS() ? "en_US.UTF-8" : "C.UTF-8";
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            var at = line.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0) { Output?.Invoke(line, false); return; }
            // A command that printed no final newline leaves its last text in front of the marker.
            if (at > 0) Output?.Invoke(line[..at], false);
            Ready?.Invoke(line[(at + Marker.Length + 1)..]);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) Output?.Invoke(line, true); };
        process.Exited += (_, _) => { if (!_disposed) Exited?.Invoke(); };
        if (!process.Start()) throw new InvalidOperationException("The shell didn't start.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        Write(PrintMarker());
        log.LogDebug("Shell {Pid} started", process.Id);
    }

    private string PrintMarker() => $"printf '\\002DH{_id}|%s\\n' \"$PWD\"";

    public void Run(string text)
    {
        var body = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        if (OperatingSystem.IsMacOS())
        {
            Write(Encoded(body) + "\n" + PrintMarker());
            return;
        }
        var end = "DH_END_" + Guid.NewGuid().ToString("N");
        // </dev/null: a command waiting for typed input gets none, instead of reading the next command.
        Write($"eval \"$(cat <<'{end}'\n{body}\n{end}\n)\" </dev/null\n{PrintMarker()}");
    }

    /// <summary>The Mac's bash is 3.2, which trips over a lone quote in a here-document inside $( ), so the command goes over as base64.</summary>
    public static string Encoded(string body) =>
        $"eval \"$(printf %s '{Convert.ToBase64String(Encoding.UTF8.GetBytes(body))}' | base64 --decode)\" </dev/null";

    private void Write(string text)
    {
        if (_process is not { HasExited: false } p) return;
        p.StandardInput.Write(text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        p.StandardInput.Flush();
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_process is { } p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
            _process = null;
        }
        return ValueTask.CompletedTask;
    }
}
