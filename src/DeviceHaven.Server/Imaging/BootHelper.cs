using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Imaging;

/// <summary>The network install program (DeviceHaven.Boot.exe) this server puts into network boot images.</summary>
public sealed class BootHelper
{
    public const string FileName = "DeviceHaven.Boot.exe";
    private readonly Lazy<(string Sha256, long Size)?> _info;

    public BootHelper(IOptions<ServerOptions> options)
    {
        Folder = options.Value.BootHelperFolder ?? Path.Combine(AppContext.BaseDirectory, "boot");
        _info = new Lazy<(string, long)?>(() =>
        {
            if (!File.Exists(FilePath)) return null;
            using var stream = File.OpenRead(FilePath);
            return (Convert.ToHexStringLower(SHA256.HashData(stream)), stream.Length);
        });
    }

    public string Folder { get; }
    public string FilePath => Path.Combine(Folder, FileName);
    public (string Sha256, long Size)? Current => _info.Value;
}
