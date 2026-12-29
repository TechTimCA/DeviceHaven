using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>Starts the agent installer. On Windows: msiexec, quietly, in its own process.</summary>
public interface IAgentInstaller
{
    void Start(string msiPath, string logPath);
}

[SupportedOSPlatform("windows")]
public sealed class MsiAgentInstaller : IAgentInstaller
{
    public void Start(string msiPath, string logPath)
    {
        // msiexec stops this service, replaces the files and starts it again, so it must
        // outlive us: a separate process, not waited on.
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        var psi = new ProcessStartInfo(msiexec) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "/i", msiPath, "/qn", "/norestart", "DHSELFUPDATE=1", "/l*v", logPath }) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }
}

/// <summary>
/// Linux and Mac: the new program replaces this one in place (a rename, so a half-written file is never run), and the agent
/// exits. systemd (Restart=always), OpenRC's supervisor or launchd (KeepAlive) starts the new one straight away.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class UnixAgentInstaller(ILogger log) : IAgentInstaller
{
    public void Start(string msiPath, string logPath)
    {
        var path = msiPath;   // here, the downloaded program
        var target = Environment.ProcessPath ?? throw new InvalidOperationException("Where this agent runs from isn't known.");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var staged = target + ".new";
        File.Copy(path, staged, overwrite: true);
        File.SetUnixFileMode(staged, File.GetUnixFileMode(path));
        File.Move(staged, target, overwrite: true);
        try { File.Delete(path); } catch (IOException) { }
        log.LogInformation("New agent in place; restarting");
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
    }
}

/// <summary>
/// Updates the agent when the server offers a newer one: downloads it from
/// the server (over the pinned connection), refuses it unless the SHA-256
/// and size match what the server said, then installs it quietly. No
/// restart, no prompts. A version that fails three times is left alone for
/// a day, so a bad package can't loop.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed class SelfUpdater(AgentStore store, IAgentInstaller? installer, ILogger log)
#pragma warning restore CA1001
{
    private const long MaxPackageBytes = 300L * 1024 * 1024;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public async Task<bool> TryUpdateAsync(AgentUpdateOffer offer, ServerClient client, string token, CancellationToken ct)
    {
        if (installer is null || !AgentUpdateOffer.IsNewer(offer.Version, AgentInfo.Version)) return false;
        if (!System.Version.TryParse(offer.Version, out _) || offer.SizeBytes is <= 0 or > MaxPackageBytes || offer.Sha256.Length != 64) return false;
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        string? msi = null;
        try
        {
            var state = store.ReadState();
            if (state.AgentUpdateVersion == offer.Version && state.AgentUpdateAttempts >= 3
                && state.AgentUpdateAt is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(24))
                return false;
            if (state.AgentUpdating && state.AgentUpdateAt is { } started && DateTimeOffset.UtcNow - started < TimeSpan.FromMinutes(30))
                return false;   // an install is already running
            if (state.ImageBuilding) return false;   // wait for the image build to finish

            var folder = Path.Combine(store.DataDirectory, "updates");
            Directory.CreateDirectory(folder);
            var runtime = AgentInfo.UpdateRuntime;
            var windows = runtime is null;
            foreach (var old in Directory.GetFiles(folder, windows ? "*.msi" : "devicehaven-agent-*")) TryDelete(old);
            msi = Path.Combine(folder, windows ? $"DeviceHaven-Agent-{offer.Version}.msi" : $"devicehaven-agent-{offer.Version}");

            log.LogInformation("Downloading agent {Version} from the server", offer.Version);
            var url = $"api/agent/update/{Uri.EscapeDataString(offer.Version)}" + (windows ? "" : $"?runtime={Uri.EscapeDataString(runtime!)}");
            var size = await client.DownloadAsync(url, token, msi, offer.SizeBytes, ct).ConfigureAwait(false);
            string hash;
            await using (var file = File.OpenRead(msi)) hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
            if (size != offer.SizeBytes || !string.Equals(hash, offer.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(msi);
                log.LogError("Agent {Version} didn't match what the server described (size {Size}, SHA-256 {Hash}); not installing", offer.Version, size, hash);
                return false;
            }

            store.Update(s =>
            {
                s.AgentUpdateAttempts = s.AgentUpdateVersion == offer.Version ? s.AgentUpdateAttempts + 1 : 1;
                s.AgentUpdateVersion = offer.Version;
                s.AgentUpdateAt = DateTimeOffset.UtcNow;
                s.AgentUpdating = true;   // the tray closes itself; the new agent starts it again
            });
            log.LogInformation("Installing agent {Version} (currently {Current})", offer.Version, AgentInfo.Version);
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);   // let the tray see "updating" and close
            installer.Start(msi, Path.Combine(folder, $"install-{offer.Version}.log"));
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or ServerRejectedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Agent update to {Version} failed", offer.Version);
            if (msi is not null) TryDelete(msi);   // never leave a partial download behind
            store.Update(s => s.AgentUpdating = false);
            return false;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Called when the agent starts: notices a finished update and tidies up.</summary>
    public bool NoteStartup()
    {
        var updated = false;
        store.Update(s =>
        {
            updated = s.LastRunVersion is not null && s.LastRunVersion != AgentInfo.Version;
            if (updated) log.LogInformation("Agent updated from {Old} to {New}", s.LastRunVersion, AgentInfo.Version);
            s.LastRunVersion = AgentInfo.Version;
            if (s.AgentUpdateVersion == AgentInfo.Version || (s.AgentUpdateAt is { } at && DateTimeOffset.UtcNow - at > TimeSpan.FromMinutes(30)))
                s.AgentUpdating = false;
            if (s.AgentUpdateVersion == AgentInfo.Version) s.AgentUpdateAttempts = 0;
        });
        return updated;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
