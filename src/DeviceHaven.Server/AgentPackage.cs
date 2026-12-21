using System.Security.Cryptography;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// The agent installer this server hands out. Every server release carries
/// the matching DeviceHaven-Agent.msi (in the "agent" folder next to the
/// server), so upgrading the server is all it takes to update every PC.
/// PCs download it from the server itself, never from the internet.
/// </summary>
public sealed class AgentPackage
{
    public const string FileName = "DeviceHaven-Agent.msi";
    /// <summary>The Linux agent: one file per runtime, in agent/{runtime}/ (linux-x64, linux-arm64, linux-musl-x64).</summary>
    public const string LinuxFileName = "devicehaven-agent";
    private readonly string _folder;
    private readonly Lazy<AgentUpdateOffer?> _offer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<AgentUpdateOffer?>> _linux = new(StringComparer.Ordinal);

    public AgentPackage(Microsoft.Extensions.Options.IOptions<ServerOptions> options)
    {
        _folder = string.IsNullOrWhiteSpace(options.Value.AgentPackageFolder)
            ? Path.Combine(AppContext.BaseDirectory, "agent")
            : options.Value.AgentPackageFolder;
        _offer = new Lazy<AgentUpdateOffer?>(Load);
    }

    public string FilePath => Path.Combine(_folder, FileName);

    /// <summary>The version and fingerprint of the bundled agent, or null if there isn't one.</summary>
    public AgentUpdateOffer? Current => _offer.Value;

    /// <summary>Where the Linux agent for this runtime is, or null for a runtime DeviceHaven doesn't build.</summary>
    public string? LinuxFilePath(string? runtime) =>
        AgentRuntimes.IsLinux(runtime) ? Path.Combine(_folder, runtime!, LinuxFileName) : null;

    /// <summary>The Linux agent this server carries for the runtime (same version as the Windows one), or null.</summary>
    public AgentUpdateOffer? Linux(string? runtime) =>
        LinuxFilePath(runtime) is { } path ? _linux.GetOrAdd(runtime!, _ => new Lazy<AgentUpdateOffer?>(() => Load(path))).Value : null;

    /// <summary>The Linux runtimes this server has an agent for.</summary>
    public IReadOnlyList<string> LinuxRuntimes => AgentRuntimes.Linux.Where(r => Linux(r) is not null).ToList();

    /// <summary>What a computer running <paramref name="runtime"/> (null for Windows) would install.</summary>
    public AgentUpdateOffer? For(string? runtime) => string.IsNullOrEmpty(runtime) ? Current : Linux(runtime);

    private AgentUpdateOffer? Load() => Load(FilePath);

    private AgentUpdateOffer? Load(string path)
    {
        var versionFile = Path.Combine(_folder, "version.txt");
        if (!File.Exists(path) || !File.Exists(versionFile)) return null;
        var version = File.ReadAllText(versionFile).Trim();
        if (!Version.TryParse(version, out _)) return null;
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        return new AgentUpdateOffer(version, hash, new FileInfo(path).Length);
    }
}

public static class AgentUpdateModes
{
    public const string Automatic = "auto";   // every PC updates at its next check-in
    public const string Staged = "staged";    // a few PCs first, then the rest (see Data/Rollouts.cs)
    public const string Manual = "manual";    // only PCs you choose ("Update now")
}

public sealed class AgentUpdateRules(Store store, AgentPackage package)
{
    /// <summary>What to offer this PC at check-in, if anything.</summary>
    public AgentUpdateOffer? OfferFor(Guid deviceId, string agentVersion, string? runtime = null)
    {
        if (package.For(runtime) is not { } offer || !AgentUpdateOffer.IsNewer(offer.Version, agentVersion)) return null;
        if (store.AgentUpdateRequested(deviceId)) return offer;   // "Update agent" never waits for a turn
        return store.GetAgentUpdateMode() switch
        {
            AgentUpdateModes.Automatic => offer,
            AgentUpdateModes.Staged when store.AgentRolloutTurn(offer.Version, deviceId, package.LinuxRuntimes.Count > 0) => offer,
            _ => null,
        };
    }
}
