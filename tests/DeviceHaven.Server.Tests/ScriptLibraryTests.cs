using System.Text;
using DeviceHaven.Agent;
using DeviceHaven.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

public sealed class ScriptLibraryTests
{
    [Fact]
    public void Every_ready_made_script_is_complete_and_unique()
    {
        Assert.True(ScriptLibrary.Items.Count >= 30);
        Assert.Equal(ScriptLibrary.Items.Count, ScriptLibrary.Items.Select(s => s.Id).Distinct().Count());
        Assert.Equal(ScriptLibrary.Items.Count, ScriptLibrary.Items.Select(s => s.Title).Distinct().Count());
        foreach (var s in ScriptLibrary.Items)
        {
            Assert.Matches("^[a-z0-9-]+$", s.Id);
            Assert.False(string.IsNullOrWhiteSpace(s.Category));
            Assert.InRange(s.Title.Length, 5, 100);
            Assert.InRange(s.Description.Length, 20, 300);
            Assert.InRange(s.TimeoutSeconds, 10, 3600);
            Assert.False(string.IsNullOrWhiteSpace(s.Body));
            Assert.DoesNotContain("Read-Host", s.Body, StringComparison.OrdinalIgnoreCase);   // nobody is there to answer
            Assert.DoesNotContain("Restart-Computer", s.Body, StringComparison.OrdinalIgnoreCase);   // restarts go through DeviceHaven's own restart, with warnings
            Assert.False(s.Quick && s.Changes && s.Id != "flush-dns", $"{s.Id}: only harmless changes run in the build");
        }
    }

    [Fact]
    public void On_windows_every_script_parses_in_powershell_5()
    {
        if (!OperatingSystem.IsWindows()) return;
        var check = new StringBuilder("$failed = @()\r\n");
        foreach (var s in ScriptLibrary.Items)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Body));
            check.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"$e = $null; [void][System.Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encoded}')), [ref]$null, [ref]$e); if ($e) {{ $failed += '{s.Id}: ' + ($e | ForEach-Object {{ $_.Message }}) -join '; ' }}\r\n");
        }
        check.Append("if ($failed) { $failed; exit 1 } else { 'all parsed' }\r\n");
        var (exit, output) = Run(check.ToString(), 120);
        Assert.True(exit == 0, output);
    }

    [Fact]
    public void On_windows_the_quick_read_only_scripts_run_cleanly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var failures = new List<string>();
        foreach (var s in ScriptLibrary.Items.Where(s => s.Quick && !s.Changes))
        {
            var (exit, output) = Run(s.Body, 180);
            if (exit != 0 || output.Contains("ERROR: ", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(output))
                failures.Add($"{s.Id} (exit {exit}):\n{output}");
        }
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static (int Exit, string Output) Run(string body, int seconds)
    {
        var folder = Path.Combine(Path.GetTempPath(), "dh-lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
#pragma warning disable CA1416 // only reached on Windows
            var tools = new WindowsRemoteTools(folder, NullLogger<WindowsRemoteTools>.Instance);
            return tools.RunScriptAsync(Guid.NewGuid(), body, TimeSpan.FromSeconds(seconds), CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore CA1416
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
