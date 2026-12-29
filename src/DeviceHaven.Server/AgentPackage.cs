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
    /// <summary>The Linux and Mac agents: one file per runtime, in agent/{runtime}/ (linux-x64, linux-arm64, linux-musl-x64, osx-arm64).</summary>
    public const string ProgramFileName = "devicehaven-agent";
    private readonly string _folder;
    private readonly Lazy<AgentUpdateOffer?> _offer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<AgentUpdateOffer?>> _programs = new(StringComparer.Ordinal);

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

    /// <summary>Where the Linux or Mac agent for this runtime is, or null for a runtime DeviceHaven doesn't build.</summary>
    public string? ProgramPath(string? runtime) =>
        AgentRuntimes.IsProgram(runtime) ? Path.Combine(_folder, runtime!, ProgramFileName) : null;

    /// <summary>The Linux or Mac agent this server carries for the runtime (same version as the Windows one), or null.</summary>
    public AgentUpdateOffer? Program(string? runtime) =>
        ProgramPath(runtime) is { } path ? _programs.GetOrAdd(runtime!, _ => new Lazy<AgentUpdateOffer?>(() => Load(path))).Value : null;

    /// <summary>The Linux runtimes this server has an agent for.</summary>
    public IReadOnlyList<string> LinuxRuntimes => AgentRuntimes.Linux.Where(r => Program(r) is not null).ToList();

    /// <summary>The systems this server has an agent for.</summary>
    public IReadOnlyCollection<string> Platforms => new[]
    {
        AgentPlatforms.Windows, LinuxRuntimes.Count > 0 ? AgentPlatforms.Linux : null, Program(AgentRuntimes.MacArm64) is not null ? AgentPlatforms.MacOS : null,
    }.OfType<string>().ToList();

    /// <summary>What a computer of this kind of system would install, when its exact build isn't known.</summary>
    public AgentUpdateOffer? ForPlatform(string platform) => platform switch
    {
        AgentPlatforms.Linux => Program(AgentRuntimes.Linux[0]), AgentPlatforms.MacOS => Program(AgentRuntimes.MacArm64), _ => Current,
    };

    /// <summary>What a computer running <paramref name="runtime"/> (null for Windows) would install.</summary>
    public AgentUpdateOffer? For(string? runtime) => string.IsNullOrEmpty(runtime) ? Current : Program(runtime);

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
            AgentUpdateModes.Staged when store.AgentRolloutTurn(offer.Version, deviceId, package.Platforms) => offer,
            _ => null,
        };
    }
}
