using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DeviceHaven.Server;

/// <summary>
/// Big files (Windows ISOs, driver packs, update packages, installers) sent in pieces. Proxies in front
/// of the console limit how much one request may carry (Cloudflare 100 MB, Nginx Proxy Manager 2 GB),
/// and a dropped connection shouldn't mean starting a 7 GB upload again. The console asks for an
/// upload, sends pieces of up to <see cref="ChunkBytes"/> in order, and then names the upload in the
/// usual request (?upload=id) instead of sending the file in it. The fingerprint is worked out as the
/// pieces arrive. Unfinished uploads are deleted after a day.
/// </summary>
public sealed class Uploads
{
    public const int ChunkBytes = 16 * 1024 * 1024;
    public const long MaxBytes = 16L * 1024 * 1024 * 1024;
    private static readonly TimeSpan Life = TimeSpan.FromHours(24);

    private readonly string _folder;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public Uploads(string folder, TimeProvider time)
    {
        _folder = folder;
        _time = time;
        // Pieces of uploads from before a restart can't be finished (their fingerprint is gone).
        try { if (Directory.Exists(folder)) foreach (var f in Directory.GetFiles(folder, "*.part")) File.Delete(f); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class Session(Guid id, string fileName, long size, string actor, string path, DateTimeOffset started) : IDisposable
    {
        public Guid Id => id;
        public string FileName => fileName;
        public long Size => size;
        public string Actor => actor;
        public string Path => path;
        public DateTimeOffset Started => started;
        public long Received { get; set; }
        public IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public string? Sha256 { get; set; }
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public void Dispose()
        {
            Hash.Dispose();
            Lock.Dispose();
        }
    }

    public sealed record Status(Guid Id, string FileName, long Size, long Received, int ChunkBytes);

    /// <summary>A finished upload, ready to be taken by the request that names it.</summary>
    public sealed record Finished(string Path, string FileName, long Size, string Sha256);

    public long FreeBytes()
    {
        Directory.CreateDirectory(_folder);
        try { return new DriveInfo(System.IO.Path.GetFullPath(_folder)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return long.MaxValue; }
    }

    public (Status? Status, string? Problem) Start(string? fileName, long size, string actor)
    {
        Prune();
        var name = System.IO.Path.GetFileName(fileName ?? "");
        if (name.Length is 0 or > 200) return (null, "The file needs a name.");
        if (size <= 0) return (null, "The file is empty.");
        if (size > MaxBytes) return (null, $"Files can be up to {MaxBytes >> 30} GB.");
        if (size + (1L << 30) > FreeBytes()) return (null, "The server doesn't have enough free space for that file.");
        if (_sessions.Values.Count(s => s.Actor == actor) >= 4) return (null, "Finish or cancel your other uploads first.");
        Directory.CreateDirectory(_folder);
        var id = Guid.NewGuid();
        var path = System.IO.Path.Combine(_folder, $"{id:N}.part");
        File.Create(path).Dispose();
        var session = new Session(id, name, size, actor, path, _time.GetUtcNow());
        _sessions[id] = session;
        return (Describe(session), null);
    }

    public Status? Get(Guid id, string actor) =>
        _sessions.TryGetValue(id, out var s) && s.Actor == actor ? Describe(s) : null;

    /// <summary>
    /// Adds one piece at <paramref name="offset"/>. A piece for the wrong place (a retry of one that did
    /// arrive, say) changes nothing; the answer says where the server is, so the console carries on from there.
    /// </summary>
    public async Task<(Status? Status, string? Problem, bool Resync)> AppendAsync(Guid id, string actor, long offset, Stream body, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.Actor != actor) return (null, "That upload has expired. Start it again.", false);
        await s.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (offset != s.Received) return (Describe(s), null, true);
            // Read the whole piece first: a piece cut short changes nothing and can simply be sent again.
            var piece = new MemoryStream(ChunkBytes);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (piece.Length + read > ChunkBytes || s.Received + piece.Length + read > s.Size)
                    return (Describe(s), "That piece is bigger than expected.", false);
                piece.Write(buffer, 0, read);
            }
            var added = piece.Length;
            if (added == 0) return (Describe(s), "That piece was empty.", false);
            try
            {
                await using var file = new FileStream(s.Path, FileMode.Open, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                file.Position = s.Received;
                await file.WriteAsync(piece.GetBuffer().AsMemory(0, (int)added), ct).ConfigureAwait(false);
                file.SetLength(s.Received + added);
            }
            catch
            {
                // Put the file back to what was confirmed, so the piece can be sent again.
                try { using var f = new FileStream(s.Path, FileMode.Open, FileAccess.Write); f.SetLength(s.Received); } catch (IOException) { }
                throw;
            }
            s.Hash.AppendData(piece.GetBuffer(), 0, (int)added);
            s.Received += added;
            if (s.Received == s.Size) s.Sha256 = Convert.ToHexStringLower(s.Hash.GetHashAndReset());
            return (Describe(s), null, false);
        }
        finally
        {
            s.Lock.Release();
        }
    }

    /// <summary>Takes a complete upload: the caller moves or reads the file, then it's forgotten.</summary>
    public Finished? Take(Guid id, string actor)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.Actor != actor || s.Received != s.Size || s.Sha256 is null) return null;
        if (!_sessions.TryRemove(id, out _)) return null;
        var done = new Finished(s.Path, s.FileName, s.Size, s.Sha256);
        s.Dispose();
        return done;
    }

    public bool Cancel(Guid id, string actor)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.Actor != actor || !_sessions.TryRemove(id, out _)) return false;
        Delete(s.Path);
        s.Dispose();
        return true;
    }

    /// <summary>Deletes a taken upload's file if the request that took it didn't keep it.</summary>
    public static void Discard(Finished upload) => Delete(upload.Path);

    private void Prune()
    {
        var cutoff = _time.GetUtcNow() - Life;
        foreach (var s in _sessions.Values.Where(s => s.Started < cutoff).ToList())
            if (_sessions.TryRemove(s.Id, out _))
            {
                Delete(s.Path);
                s.Dispose();
            }
    }

    private static Status Describe(Session s) => new(s.Id, s.FileName, s.Size, s.Received, ChunkBytes);

    private static void Delete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
