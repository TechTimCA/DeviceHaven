using System.Collections.Concurrent;
using System.Net;

namespace DeviceHaven.Server.Imaging;

/// <summary>What happened to one file a PC asked for over the network.</summary>
public enum TftpOutcome { Sending, Received, NotFound, Stopped, Refused }

/// <summary>A PC's start from the network, as the console shows it: how far it got, and the files it asked for.</summary>
public sealed record BootAttemptView(string Ip, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, string State, string Stage, string? Advice,
    IReadOnlyList<BootAttemptFile> Files);

public sealed record BootAttemptFile(string Name, string Outcome, long Size);

/// <summary>
/// Remembers the last network starts, so the console can say how far each PC got without anyone reading the
/// server's log. A new attempt starts when a PC asks for the boot manager again, or after two quiet minutes.
/// </summary>
public sealed class BootAttempts(TimeProvider time)
{
    private const int Keep = 20, FilesPerAttempt = 80;
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2), Forget = TimeSpan.FromDays(1);
    /// <summary>How long without a request before a PC that hasn't reached Windows PE counts as stopped.</summary>
    internal static readonly TimeSpan Stalled = TimeSpan.FromSeconds(30);

    private sealed class Attempt
    {
        public required IPAddress Ip { get; init; }
        public required DateTimeOffset FirstSeen { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public List<(string Name, TftpOutcome Outcome, long Size)> Files { get; } = [];
    }

    private readonly ConcurrentQueue<Attempt> _attempts = new();
    private readonly Lock _lock = new();

    public void Record(IPAddress ip, string file, TftpOutcome outcome, long size)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            var current = _attempts.LastOrDefault(a => a.Ip.Equals(ip));
            var restart = IsBootManager(file) && outcome == TftpOutcome.Sending && current is not null && current.Files.Any(f => IsBootManager(f.Name) && f.Outcome == TftpOutcome.Received);
            if (current is null || now - current.LastSeen > Quiet || restart)
            {
                current = new Attempt { Ip = ip, FirstSeen = now };
                _attempts.Enqueue(current);
                while (_attempts.Count > Keep) _attempts.TryDequeue(out _);
            }
            current.LastSeen = now;
            if (current.Files.Count < FilesPerAttempt) current.Files.Add((file, outcome, size));
        }
    }

    /// <summary>When the newest network start from this address since <paramref name="since"/> began, if there was one.</summary>
    public DateTimeOffset? StartedAt(IPAddress ip, DateTimeOffset since)
    {
        lock (_lock) return _attempts.LastOrDefault(a => a.Ip.Equals(ip) && a.FirstSeen >= since)?.FirstSeen;
    }

    /// <summary>
    /// Newest first. <paramref name="startedPe"/> says whether a PC at that address reached the DeviceHaven
    /// installer between two times: during this attempt, before the same PC's next one.
    /// </summary>
    public IReadOnlyList<BootAttemptView> List(Func<string, DateTimeOffset, DateTimeOffset, bool> startedPe)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            var all = _attempts.ToList();
            return all.Select((a, i) =>
                {
                    var next = all.Skip(i + 1).FirstOrDefault(b => b.Ip.Equals(a.Ip));
                    return (a, started: startedPe(a.Ip.ToString(), a.FirstSeen, next?.FirstSeen ?? DateTimeOffset.MaxValue));
                })
                .Where(x => now - x.a.LastSeen < Forget).Reverse()
                .Select(x => View(x.a, now, x.started)).ToList();
        }
    }

    private static BootAttemptView View(Attempt a, DateTimeOffset now, bool startedPe)
    {
        bool Got(Func<string, bool> which) => a.Files.Any(f => which(f.Name) && f.Outcome == TftpOutcome.Received);
        bool Asked(Func<string, bool> which) => a.Files.Any(f => which(f.Name));
        var quiet = now - a.LastSeen > Stalled;

        string state, stage;
        string? advice = null;
        if (startedPe) (state, stage) = ("ok", "Windows PE started: the PC is in the list above.");
        else if (a.Files.Any(f => f.Outcome == TftpOutcome.Refused))
            (state, stage, advice) = ("stopped", "Ignored: the PC isn't on a network allowed to use the console.",
                "Add its network under Settings, Server, console networks.");
        else if (Got(IsWindowsPe)) (state, stage) = quiet ? ("stopped", "Downloaded Windows PE, but the DeviceHaven installer never contacted the server.") : ("working", "Starting Windows PE…");
        else if (Asked(IsWindowsPe))
            (state, stage, advice) = quiet
                ? ("stopped", "The download of Windows PE stopped part-way.", "Often a network that drops large transfers. Try a cable straight to the router, not Wi-Fi or a hub.")
                : ("working", "Downloading Windows PE…", null);
        else if (Asked(IsRamdisk)) (state, stage) = quiet ? ("stopped", "Stopped while loading Windows PE.") : ("working", "Loading Windows PE…");
        else if (Asked(IsWimboot))
            (state, stage, advice) = quiet
                ? ("stopped", "Loaded wimboot, then stopped before Windows PE.", "Look at the PC's screen: iPXE shows why it stopped.")
                : ("working", "Loading Windows PE…", null);
        else if (Got(IsScript))
            (state, stage, advice) = quiet
                ? ("stopped", "iPXE started, but never fetched Windows PE over HTTP.", "The PC couldn't reach the server's boot HTTP port (8080 unless you changed it). Check the server's firewall.")
                : ("working", "iPXE is starting…", null);
        else if (Got(IsIpxe))
            (state, stage, advice) = quiet
                ? ("stopped", "Got iPXE, but it never asked for its script.", "Look at the PC's screen for an iPXE message.")
                : ("working", "Starting iPXE…", null);
        else if (Got(IsShim))
            (state, stage, advice) = quiet
                ? ("stopped", "Got the signed start-up file, then asked for nothing more.",
                    "With Secure Boot on, the PC must trust Microsoft's third-party UEFI certificate (often called \"Microsoft UEFI CA\" or \"3rd party CA\" in the firmware's Secure Boot settings). Turn that on, or Secure Boot off, and try again.")
                : ("working", "Starting…", null);
        else if (Got(IsBcd))
            (state, stage, advice) = quiet
                ? ("stopped", "Read the boot settings, then stopped before loading Windows PE.", "The PC most likely shows a blue Recovery screen with error 0xc0000225.")
                : ("working", "Reading the boot settings…", null);
        else if (Got(IsBootManager))
            (state, stage, advice) = quiet
                ? ("stopped", "Got Microsoft's boot manager, then asked for nothing more.", "The PC may not be starting in UEFI mode, or the router sent a different file name.")
                : ("working", "Starting Microsoft's boot manager…", null);
        else (state, stage) = quiet ? ("stopped", "Asked for a file, but never got the boot manager.") : ("working", "Starting…");

        // One line per file: the boot manager's size check and the transfer itself are the same file.
        var files = new List<BootAttemptFile>();
        foreach (var (name, outcome, size) in a.Files)
        {
            var label = outcome switch
            {
                TftpOutcome.Received => "received",
                TftpOutcome.NotFound => "not on the server",
                TftpOutcome.Stopped => "stopped part-way",
                TftpOutcome.Refused => "ignored",
                _ => "sending",
            };
            var same = files.FindLastIndex(f => f.Name == name);
            if (same >= 0 && (files[same].Outcome == "sending" || files[same].Outcome == label)) files[same] = new BootAttemptFile(name, label, Math.Max(size, files[same].Size));
            else files.Add(new BootAttemptFile(name, label, size));
        }
        return new BootAttemptView(a.Ip.ToString(), a.FirstSeen, a.LastSeen, state, stage, advice, files);
    }

    private static string Clean(string name) => name.Replace('/', '\\').TrimStart('\\').ToLowerInvariant();
    private static bool IsBootManager(string name) => Clean(name) is "bootmgfw.efi" or @"boot\x64\bootmgfw.efi" or @"efi\boot\bootx64.efi" || IsShim(name);
    private static bool IsShim(string name) => Clean(name) == NetworkBoot.ShimName;
    private static bool IsIpxe(string name) => Clean(name) == NetworkBoot.IpxeName;
    private static bool IsScript(string name) => Clean(name) == NetworkBoot.ScriptName;
    private static bool IsWimboot(string name) => Clean(name) is "wimboot" or "bcd";
    private static bool IsBcd(string name) => Clean(name) == @"boot\bcd";
    private static bool IsRamdisk(string name) => Clean(name).EndsWith("boot.sdi", StringComparison.Ordinal);
    private static bool IsWindowsPe(string name) => Clean(name) is @"sources\boot.wim" or "boot.wim";
}
