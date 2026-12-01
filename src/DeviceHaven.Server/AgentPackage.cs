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
    private readonly string _folder;
    private readonly Lazy<AgentUpdateOffer?> _offer;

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

    private AgentUpdateOffer? Load()
    {
        var versionFile = Path.Combine(_folder, "version.txt");
        if (!File.Exists(FilePath) || !File.Exists(versionFile)) return null;
        var version = File.ReadAllText(versionFile).Trim();
        if (!Version.TryParse(version, out _)) return null;
        using var stream = File.OpenRead(FilePath);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        return new AgentUpdateOffer(version, hash, new FileInfo(FilePath).Length);
    }
}

public static class AgentUpdateModes
{
    public const string Automatic = "auto";   // every PC updates at its next check-in
    public const string Manual = "manual";    // only PCs you choose ("Update now")
}

public sealed class AgentUpdateRules(Store store, AgentPackage package)
{
    /// <summary>What to offer this PC at check-in, if anything.</summary>
    public AgentUpdateOffer? OfferFor(Guid deviceId, string agentVersion)
    {
        if (package.Current is not { } offer || !AgentUpdateOffer.IsNewer(offer.Version, agentVersion)) return null;
        return store.GetAgentUpdateMode() == AgentUpdateModes.Automatic || store.AgentUpdateRequested(deviceId) ? offer : null;
    }
}
