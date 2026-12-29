using System.Diagnostics;
using System.Text;

namespace DeviceHaven.Agent.Linux;

/// <summary>Running shell scripts as root, the same way on Linux and on a Mac.</summary>
public static class UnixScripts
{
    public static string Home { get; } = OperatingSystem.IsMacOS() ? "/var/root" : "/root";

    /// <summary>Homebrew's folder too, on a Mac, but last: people can write there, so it must never replace one of the system's own tools.</summary>
    public static string SearchPath { get; } = OperatingSystem.IsMacOS()
        ? "/usr/bin:/bin:/usr/sbin:/sbin:/usr/local/bin:/opt/homebrew/bin"
        : "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// Runs a script as root from the agent's own folder, with a time limit, and returns what it printed. A script
    /// with its own first line (#!/usr/bin/env python3) runs with that; anything else runs with bash, or sh where
    /// there's no bash.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static async Task<(int ExitCode, string Output)> RunAsync(string dataDirectory, Guid id, string body, TimeSpan timeout, ILogger log, CancellationToken ct)
    {
        var folder = Path.Combine(dataDirectory, "scripts");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(folder, $"{id:N}.sh");
        await File.WriteAllTextAsync(path, body.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            ProcessStartInfo psi;
            if (body.StartsWith("#!", StringComparison.Ordinal)) psi = new ProcessStartInfo(path);
            else
            {
                psi = new ProcessStartInfo(LinuxFacts.Which("bash") ?? "/bin/sh");
                psi.ArgumentList.Add(path);
            }
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.UseShellExecute = false;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = folder;
            psi.Environment["HOME"] = Home;
            psi.Environment["PATH"] = SearchPath;
            psi.Environment["DEBIAN_FRONTEND"] = "noninteractive";
            psi.Environment["TERM"] = "dumb";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the shell.");
            process.StandardInput.Close();   // nothing to type: a script that asks a question gets an end of input
            var output = new StringBuilder();
            void Append(string? line)
            {
                if (line is null) return;
                lock (output) { if (output.Length < RemoteToolRules.MaxOutputChars + 1000) output.AppendLine(line); }
            }
            process.OutputDataReceived += (_, e) => Append(e.Data);
            process.ErrorDataReceived += (_, e) => Append(e.Data is null ? null : "ERROR: " + e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                Append($"Stopped: the script ran longer than {timeout.TotalSeconds:N0} seconds.");
                return (-1, RemoteToolRules.ClipOutput(output.ToString()));
            }
            process.WaitForExit();
            lock (output) return (process.ExitCode, RemoteToolRules.ClipOutput(output.ToString()));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException ex) { log.LogWarning(ex, "Could not delete script file {Path}", path); }
        }
    }
}
