using System.Security.Cryptography;
using DeviceHaven.Server.Data;

namespace DeviceHaven.Server;

/// <summary>Where uploaded MSI/EXE files are kept: the server's data folder, one file per package.</summary>
public sealed class PackageFiles(string folder, long maxBytes)
{
    public sealed record Saved(string TempPath, string Sha256, long SizeBytes);

    public long MaxBytes => maxBytes;

    public string PathFor(Guid id) => Path.Combine(folder, id.ToString("N") + ".bin");

    /// <summary>
    /// Streams an upload to a temporary file, hashing it as it goes. Returns null (and keeps nothing)
    /// if it's empty, too big, or doesn't start the way an MSI or EXE must.
    /// </summary>
    public async Task<(Saved? File, string? Problem)> ReceiveAsync(Stream body, string kind, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $"upload-{Guid.NewGuid():N}.tmp");
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var head = new byte[8];
            var headLength = 0;
            long size = 0;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    size += read;
                    if (size > maxBytes) { Delete(temp); return (null, $"The file is bigger than the {maxBytes / (1024 * 1024)} MB limit."); }
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(head.Length - headLength, read);
                        Array.Copy(buffer, 0, head, headLength, take);
                        headLength += take;
                    }
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (size == 0) { Delete(temp); return (null, "The file is empty."); }
            if (!PackageKinds.LooksRight(kind, head.AsSpan(0, headLength)))
            {
                Delete(temp);
                return (null, kind == PackageKinds.Msi ? "That isn't a Windows Installer (.msi) file." : "That isn't a Windows program (.exe) file.");
            }
            return (new Saved(temp, Convert.ToHexStringLower(sha.GetHashAndReset()), size), null);
        }
        catch
        {
            Delete(temp);
            throw;
        }
    }

    public void Keep(Saved saved, Guid id) => File.Move(saved.TempPath, PathFor(id), overwrite: true);

    public void Discard(Saved saved) => Delete(saved.TempPath);

    public void Remove(Guid id) => Delete(PathFor(id));

    private static void Delete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
