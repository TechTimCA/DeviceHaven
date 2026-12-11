using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Imaging;

/// <summary>The network install program (DeviceHaven.Boot.exe) this server puts into network boot images.</summary>
public sealed class BootHelper
{
    public const string FileName = "DeviceHaven.Boot.exe";
    private (DateTime Written, long Length, string Sha256)? _cached;
    private readonly Lock _lock = new();

    public BootHelper(IOptions<ServerOptions> options)
    {
        Folder = options.Value.BootHelperFolder ?? Path.Combine(AppContext.BaseDirectory, "boot");
    }

    public string Folder { get; }
    public string FilePath => Path.Combine(Folder, FileName);

    /// <summary>The boot configuration for starting Windows PE from the network, made with bcdedit when the server is built.</summary>
    public string BcdPath => Path.Combine(Folder, "pxe.bcd");

    /// <summary>
    /// iPXE's network start, put in when the server is built (see boot/ipxe/README.txt): the shim Microsoft
    /// signed, iPXE signed by the iPXE project (the shim trusts it), and wimboot, which Microsoft signed. So a
    /// PC starts with Secure Boot on, and Windows PE comes over HTTP instead of the boot manager's TFTP.
    /// </summary>
    public string IpxeFolder => Path.Combine(Folder, "ipxe");
    public string ShimPath => Path.Combine(IpxeFolder, "shimx64.efi");
    public string IpxePath => Path.Combine(IpxeFolder, "snponly.efi");
    public string WimbootPath => Path.Combine(IpxeFolder, "wimboot");
    public bool HasIpxe => File.Exists(ShimPath) && File.Exists(IpxePath) && File.Exists(WimbootPath);
    /// <summary>The installer's hash and size, read again whenever the file changes (an upgrade puts in a new one).</summary>
    public (string Sha256, long Size)? Current
    {
        get
        {
            var file = new FileInfo(FilePath);
            if (!file.Exists) return null;
            lock (_lock)
            {
                if (_cached is not { } c || c.Written != file.LastWriteTimeUtc || c.Length != file.Length)
                {
                    using var stream = file.OpenRead();
                    _cached = c = (file.LastWriteTimeUtc, file.Length, Convert.ToHexStringLower(SHA256.HashData(stream)));
                }
                return (c.Sha256, c.Length);
            }
        }
    }
}
