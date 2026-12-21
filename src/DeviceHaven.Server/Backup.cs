using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server;

public sealed record BackupSchedule(bool Enabled = false, string? Folder = null, int Hour = 2, int Keep = 14, bool IncludePackages = false);

public sealed record BackupFile(string Name, long SizeBytes, DateTimeOffset CreatedAt);

public sealed record BackupManifest(int Format, string ServerVersion, DateTimeOffset CreatedAt, string Machine, bool Packages, int Devices);

/// <summary>How the last test of a backup went.</summary>
public sealed record BackupTest(string File, DateTimeOffset At, bool Ok, string Message, int? Devices = null, DateTimeOffset? BackupMadeAt = null);

public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// Backs up everything the server needs to come back exactly as it was on any machine: the
/// database, the certificate (so agents keep trusting it) and the keys that unlock the secrets
/// inside both. The file is encrypted with a password you choose (AES-256-GCM, key from
/// PBKDF2-SHA256), because it holds BitLocker keys, admin passwords and the certificate's private key.
/// Windows images and ISOs aren't included: they're large and can be rebuilt.
/// </summary>
public sealed class BackupService(string dataDirectory, Store store, TimeProvider time, ILogger<BackupService> log)
{
    public const string Extension = ".dhbackup";
    private const string ScheduleKey = "backup.schedule";
    private const string PasswordKey = "backup.password";
    private const string TestKey = "backup.lastTest";
    private const string PendingFolder = "restore-pending";
    private static readonly byte[] Magic = "DHBK"u8.ToArray();
    private const int Iterations = 600_000;
    private const int ChunkSize = 1024 * 1024;
    private const int FormatVersion = 1;
    private static readonly XNamespace DataProtectionNs = "http://schemas.asp.net/2015/03/dataProtection";

    public static bool IsStrongEnough(string? password) => password is { Length: >= 12 and <= 256 };

    public string DefaultFolder => Path.Combine(dataDirectory, "backups");

    // ---------- Making a backup ----------

    /// <summary>Writes an encrypted backup to <paramref name="output"/>.</summary>
    public async Task CreateAsync(Stream output, string password, bool includePackages, CancellationToken ct)
    {
        if (!IsStrongEnough(password)) throw new BackupException("Backup passwords need at least 12 characters.");
        var work = Path.Combine(dataDirectory, "backup-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var zipPath = Path.Combine(work, "backup.zip");
            await using (var zipFile = File.Create(zipPath))
            using (var zip = new ZipArchive(zipFile, ZipArchiveMode.Create))
            {
                // A consistent copy of the database while the server keeps running.
                var dbCopy = Path.Combine(work, "devicehaven.db");
                // On a connection of its own that really closes. Never ClearAllPools() here: closing pooled connections
                // while others open and copy can deadlock inside SQLite, and then the whole server stands still.
                using (var c = store.Db.OpenAlone())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "VACUUM INTO $p";
                    cmd.Parameters.AddWithValue("$p", dbCopy);
                    cmd.ExecuteNonQuery();
                }
                zip.CreateEntryFromFile(dbCopy, "devicehaven.db", CompressionLevel.Optimal);

                foreach (var name in new[] { "server-cert.pfx", "server-cert.key" })
                    if (File.Exists(Path.Combine(dataDirectory, name))) zip.CreateEntryFromFile(Path.Combine(dataDirectory, name), name);

                // The Data Protection keys, unwrapped from this machine's DPAPI so another machine can use them.
                var keys = Path.Combine(dataDirectory, "keys");
                if (Directory.Exists(keys))
                    foreach (var file in Directory.GetFiles(keys, "*.xml"))
                    {
                        var entry = zip.CreateEntry("keys/" + Path.GetFileName(file));
                        await using var w = entry.Open();
                        UnwrapKey(XDocument.Load(file)).Save(w);
                    }

                var packages = Path.Combine(dataDirectory, "packages");
                if (includePackages && Directory.Exists(packages))
                    foreach (var file in Directory.GetFiles(packages))
                        zip.CreateEntryFromFile(file, "packages/" + Path.GetFileName(file), CompressionLevel.NoCompression);

                var manifest = new BackupManifest(FormatVersion, typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                    time.GetUtcNow(), Environment.MachineName, includePackages && Directory.Exists(packages), store.ListDevices().Count(d => !d.Revoked));
                var me = zip.CreateEntry("manifest.json");
                await using (var w = me.Open()) await JsonSerializer.SerializeAsync(w, manifest, BackupJson.Default.BackupManifest, ct);
            }

            await using var plain = File.OpenRead(zipPath);
            await EncryptAsync(plain, output, password, ct);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static XDocument UnwrapKey(XDocument doc)
    {
        if (!OperatingSystem.IsWindows()) return doc;
        foreach (var secret in doc.Descendants(DataProtectionNs + "encryptedSecret").ToList())
        {
            var type = (string?)secret.Attribute("decryptorType") ?? "";
            if (!type.Contains(nameof(DpapiXmlDecryptor), StringComparison.Ordinal) || secret.Elements().FirstOrDefault() is not { } encrypted) continue;
            secret.ReplaceWith(new DpapiXmlDecryptor().Decrypt(encrypted));
        }
        return doc;
    }

    private static XDocument WrapKey(XDocument doc)
    {
        if (!OperatingSystem.IsWindows()) return doc;
        foreach (var master in doc.Descendants("masterKey").ToList())
        {
            var info = new DpapiXmlEncryptor(protectToLocalMachine: true, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).Encrypt(master);
            master.ReplaceWith(new XElement(DataProtectionNs + "encryptedSecret",
                new XAttribute("decryptorType", info.DecryptorType.AssemblyQualifiedName!), info.EncryptedElement));
        }
        return doc;
    }

    // ---------- Encryption: [DHBK][1][iterations][salt 16][nonce prefix 8] then chunks [last 1][length 4][cipher][tag 16] ----------

    private static async Task EncryptAsync(Stream input, Stream output, string password, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var prefix = RandomNumberGenerator.GetBytes(8);
        var header = new byte[4 + 1 + 4 + 16 + 8];
        Magic.CopyTo(header, 0);
        header[4] = FormatVersion;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), Iterations);
        salt.CopyTo(header, 9);
        prefix.CopyTo(header, 25);
        await output.WriteAsync(header, ct);

        using var aes = new AesGcm(DeriveKey(password, salt, Iterations), 16);
        var plain = new byte[ChunkSize];
        var next = new byte[ChunkSize];
        var read = await FillAsync(input, plain, ct);
        uint index = 0;
        while (true)
        {
            var nextRead = read == ChunkSize ? await FillAsync(input, next, ct) : 0;
            var last = nextRead == 0;
            var cipher = new byte[read];
            var tag = new byte[16];
            aes.Encrypt(Nonce(prefix, index), plain.AsSpan(0, read), cipher, tag, Aad(header, index, last));
            var chunkHeader = new byte[5];
            chunkHeader[0] = last ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32BigEndian(chunkHeader.AsSpan(1), read);
            await output.WriteAsync(chunkHeader, ct);
            await output.WriteAsync(cipher, ct);
            await output.WriteAsync(tag, ct);
            if (last) break;
            (plain, next) = (next, plain);
            read = nextRead;
            index++;
        }
    }

    private static async Task DecryptAsync(Stream input, Stream output, string password, CancellationToken ct)
    {
        var header = new byte[33];
        if (await FillAsync(input, header, ct) != header.Length || !header.AsSpan(0, 4).SequenceEqual(Magic))
            throw new BackupException("That isn't a DeviceHaven backup file.");
        if (header[4] != FormatVersion) throw new BackupException("This backup was made by a newer DeviceHaven. Update the server first.");
        var iterations = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
        if (iterations is < 100_000 or > 10_000_000) throw new BackupException("That backup file is damaged.");
        using var aes = new AesGcm(DeriveKey(password, header.AsSpan(9, 16).ToArray(), iterations), 16);
        var prefix = header.AsSpan(25, 8).ToArray();
        uint index = 0;
        var chunkHeader = new byte[5];
        var tag = new byte[16];
        while (true)
        {
            if (await FillAsync(input, chunkHeader, ct) != 5) throw new BackupException("That backup file is incomplete.");
            var last = chunkHeader[0] == 1;
            var length = BinaryPrimitives.ReadInt32BigEndian(chunkHeader.AsSpan(1));
            if (length is < 0 or > ChunkSize) throw new BackupException("That backup file is damaged.");
            var cipher = new byte[length];
            if (await FillAsync(input, cipher, ct) != length || await FillAsync(input, tag, ct) != 16) throw new BackupException("That backup file is incomplete.");
            var plain = new byte[length];
            try { aes.Decrypt(Nonce(prefix, index), cipher, tag, plain, Aad(header, index, last)); }
            catch (AuthenticationTagMismatchException)
            {
                throw new BackupException(index == 0 ? "Wrong password, or the file isn't a DeviceHaven backup." : "That backup file is damaged.");
            }
            await output.WriteAsync(plain, ct);
            if (last) return;
            index++;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static byte[] Nonce(byte[] prefix, uint index)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), index);
        return nonce;
    }

    private static byte[] Aad(byte[] header, uint index, bool last)
    {
        var aad = new byte[header.Length + 5];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteUInt32BigEndian(aad.AsSpan(header.Length), index);
        aad[^1] = last ? (byte)1 : (byte)0;
        return aad;
    }

    private static async Task<int> FillAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // ---------- Restoring ----------

    /// <summary>
    /// Checks a backup and gets it ready. The server then restarts, and swaps it in before
    /// anything else starts (see <see cref="ApplyPendingRestore"/>). Returns what's in it.
    /// </summary>
    public async Task<BackupManifest> StageRestoreAsync(Stream input, string password, CancellationToken ct)
    {
        var pending = Path.Combine(dataDirectory, PendingFolder);
        if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        var staging = pending + ".tmp";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            var manifest = await OpenAsync(input, staging, password, ct);
            Directory.Move(staging, pending);
            log.LogWarning("Restore of a backup from {Machine} ({At:u}) is ready; it is applied when the server restarts", manifest.Machine, manifest.CreatedAt);
            return manifest;
        }
        finally
        {
            if (Directory.Exists(staging)) try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Decrypts a backup into <paramref name="folder"/> and checks its files and database. Nothing else is touched.</summary>
    private static async Task<BackupManifest> OpenAsync(Stream input, string folder, string password, CancellationToken ct)
    {
        try
        {
            var zipPath = Path.Combine(folder, "backup.zip");
            await using (var zipFile = File.Create(zipPath)) await DecryptAsync(input, zipFile, password, ct);
            BackupManifest manifest;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
                foreach (var entry in zip.Entries.Where(e => e.Name.Length > 0))
                {
                    var target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.Ordinal) || entry.FullName.Contains("..", StringComparison.Ordinal))
                        throw new BackupException("That backup file is damaged.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target);
                }
                await using var m = File.OpenRead(Path.Combine(folder, "manifest.json"));
                manifest = await JsonSerializer.DeserializeAsync(m, BackupJson.Default.BackupManifest, ct) ?? throw new BackupException("That backup file is damaged.");
            }
            File.Delete(zipPath);
            if (!File.Exists(Path.Combine(folder, "devicehaven.db"))) throw new BackupException("That backup has no database in it.");

            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "devicehaven.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check";
                if (cmd.ExecuteScalar() as string != "ok") throw new BackupException("The database in that backup is damaged.");
            }
            return manifest;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FileNotFoundException or SqliteException)
        {
            throw new BackupException("That backup file is damaged.");
        }
    }

    // ---------- Testing a backup ----------

    /// <summary>
    /// Proves a backup can be restored, without touching this server: opens it in a folder of its own, brings its
    /// database up to this version, and unlocks its certificate and secrets with its own keys. The folder is deleted after.
    /// </summary>
    public async Task<BackupTest> TestAsync(Stream input, string name, string password, CancellationToken ct)
    {
        var work = Path.Combine(dataDirectory, "backup-test-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(work);
        else Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        BackupTest result;
        try
        {
            var manifest = await OpenAsync(input, work, password, ct);
            var devices = OpenAsServer(work);
            result = new BackupTest(name, time.GetUtcNow(), true, "Opened, and its database, certificate and saved secrets all work.", devices, manifest.CreatedAt);
        }
        catch (BackupException ex) { result = new BackupTest(name, time.GetUtcNow(), false, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = new BackupTest(name, time.GetUtcNow(), false, $"The test couldn't run: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        store.SetSettingJson(TestKey, JsonSerializer.Serialize(result, BackupJson.Default.BackupTest));
        if (!result.Ok) log.LogError("The test of backup {Name} failed: {Message}", name, result.Message);
        return result;
    }

    public BackupTest? LastTest =>
        store.GetSettingJson(TestKey) is { } json ? JsonSerializer.Deserialize(json, BackupJson.Default.BackupTest) : null;

    /// <summary>What a server started on these files would do first. Returns how many devices it would have.</summary>
    private int OpenAsServer(string folder)
    {
        int devices;
        Store copy;
        try
        {
            var db = new Database(folder, pooling: false);
            db.Migrate();
            copy = new Store(db, time);
            devices = copy.ListDevices().Count(d => !d.Revoked);
        }
        catch (SqliteException ex) { throw new BackupException($"This version of DeviceHaven can't open the backup's database: {ex.Message}"); }

        var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(folder, "keys")),
            b => b.SetApplicationName("DeviceHaven.Server").DisableAutomaticKeyGeneration());
        try { Security.CertificateProvider.Check(folder, protection); }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            throw new BackupException("The backup's certificate can't be opened with its keys, so agents wouldn't trust a server restored from it.");
        }
        try
        {
            var escrow = new Security.EscrowService(copy, protection, Microsoft.Extensions.Logging.Abstractions.NullLogger<Security.EscrowService>.Instance);
            foreach (var d in copy.ListDevices())
                if (copy.ListRecoveryKeys(d.Id) is [var key, ..] && escrow.RevealRecoveryKey(d.Id, key.ProtectorId) is null)
                    throw new BackupException("The BitLocker keys in the backup can't be unlocked.");
        }
        catch (CryptographicException) { throw new BackupException("The saved secrets in the backup can't be unlocked with its keys."); }
        return devices;
    }

    /// <summary>
    /// Run first thing at start-up: if a restore is waiting, set the current files aside in a
    /// before-restore folder and put the backup's files in their place.
    /// </summary>
    public static string? ApplyPendingRestore(string dataDirectory)
    {
        var pending = Path.Combine(dataDirectory, PendingFolder);
        if (!Directory.Exists(pending) || !File.Exists(Path.Combine(pending, "devicehaven.db"))) return null;
        new Database(dataDirectory).ClosePool();   // nothing may keep the old database open
        var aside = Path.Combine(dataDirectory, "before-restore-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(aside);
        foreach (var name in new[] { "devicehaven.db", "devicehaven.db-wal", "devicehaven.db-shm", "server-cert.pfx", "server-cert.key" })
            if (File.Exists(Path.Combine(dataDirectory, name))) File.Move(Path.Combine(dataDirectory, name), Path.Combine(aside, name));
        if (Directory.Exists(Path.Combine(dataDirectory, "keys"))) Directory.Move(Path.Combine(dataDirectory, "keys"), Path.Combine(aside, "keys"));

        foreach (var name in new[] { "devicehaven.db", "server-cert.pfx", "server-cert.key" })
            if (File.Exists(Path.Combine(pending, name))) File.Move(Path.Combine(pending, name), Path.Combine(dataDirectory, name));
        var keys = Path.Combine(dataDirectory, "keys");
        Directory.CreateDirectory(keys);
        if (Directory.Exists(Path.Combine(pending, "keys")))
            foreach (var file in Directory.GetFiles(Path.Combine(pending, "keys"), "*.xml"))
                WrapKey(XDocument.Load(file)).Save(Path.Combine(keys, Path.GetFileName(file)));
        if (Directory.Exists(Path.Combine(pending, "packages")))
        {
            var packages = Path.Combine(dataDirectory, "packages");
            Directory.CreateDirectory(packages);
            foreach (var file in Directory.GetFiles(Path.Combine(pending, "packages")))
                File.Move(file, Path.Combine(packages, Path.GetFileName(file)), overwrite: true);
        }
        Directory.Delete(pending, recursive: true);
        return aside;
    }

    // ---------- Scheduled backups ----------

    public BackupSchedule GetSchedule() =>
        (store.GetSettingJson(ScheduleKey) is { } json ? JsonSerializer.Deserialize(json, BackupJson.Default.BackupSchedule) : null) ?? new BackupSchedule();

    public bool HasSavedPassword => store.GetSettingJson(PasswordKey) is not null;

    public void SaveSchedule(BackupSchedule schedule, string? protectedPassword)
    {
        store.SetSettingJson(ScheduleKey, JsonSerializer.Serialize(schedule with
        {
            Hour = Math.Clamp(schedule.Hour, 0, 23),
            Keep = Math.Clamp(schedule.Keep, 1, 365),
            Folder = string.IsNullOrWhiteSpace(schedule.Folder) ? null : schedule.Folder.Trim(),
        }, BackupJson.Default.BackupSchedule));
        if (protectedPassword is not null) store.SetSettingJson(PasswordKey, protectedPassword);
    }

    public string? GetProtectedPassword() => store.GetSettingJson(PasswordKey);

    public string FolderFor(BackupSchedule schedule) => schedule.Folder ?? DefaultFolder;

    public IReadOnlyList<BackupFile> List(BackupSchedule schedule)
    {
        var folder = FolderFor(schedule);
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).GetFiles("DeviceHaven-*" + Extension)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupFile(f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero))).ToList();
    }

    /// <summary>The backup made before a server update, in the scheduled backups' folder (so it shows in the list).</summary>
    public async Task<BackupFile> CreateBeforeUpdateAsync(string version, string password, CancellationToken ct)
    {
        var schedule = GetSchedule();
        var folder = FolderFor(schedule);
        Directory.CreateDirectory(folder);
        var name = $"DeviceHaven-{time.GetLocalNow():yyyy-MM-dd-HHmm}-before-{version}{Extension}";
        var path = Path.Combine(folder, name);
        await using (var file = File.Create(path + ".tmp")) await CreateAsync(file, password, includePackages: false, ct);
        File.Move(path + ".tmp", path, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new BackupFile(name, new FileInfo(path).Length, time.GetUtcNow());
    }

    /// <summary>Makes a backup into the folder and removes the oldest ones beyond the number to keep.</summary>
    public async Task<BackupFile> RunScheduledAsync(BackupSchedule schedule, string password, CancellationToken ct)
    {
        // One at a time: "Back up now" and the scheduled one can come in the same minute.
        while (Interlocked.CompareExchange(ref _running, 1, 0) != 0) await Task.Delay(100, ct);
        try
        {
            var folder = FolderFor(schedule);
            Directory.CreateDirectory(folder);
            var stamp = $"DeviceHaven-{time.GetLocalNow():yyyy-MM-dd-HHmm}";
            var name = stamp + Extension;
            // Never over one made this minute: it may be being tested or downloaded.
            for (var n = 2; File.Exists(Path.Combine(folder, name)); n++) name = $"{stamp}-{n}{Extension}";
            var path = Path.Combine(folder, name);
            await using (var file = File.Create(path + ".tmp")) await CreateAsync(file, password, schedule.IncludePackages, ct);
            File.Move(path + ".tmp", path);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            foreach (var old in List(schedule).Where(b => b.Name != name).Skip(schedule.Keep - 1))
            {
                try { File.Delete(Path.Combine(folder, old.Name)); }
                catch (IOException) { }   // in use on Windows: the next backup deletes it
            }
            return new BackupFile(name, new FileInfo(path).Length, time.GetUtcNow());
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private int _running;
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(BackupManifest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(BackupSchedule))]
[System.Text.Json.Serialization.JsonSerializable(typeof(BackupTest))]
internal sealed partial class BackupJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>
/// Runs the scheduled backup once a day at the chosen hour (server time), then tests that it can be restored.
/// A backup or test that fails goes to your alert destinations.
/// </summary>
public sealed class BackupScheduler(BackupService backups, IDataProtectionProvider protection, Store store, AlertDestinations destinations, IAlertSender sender,
    ServerAddresses addresses, TimeProvider time, ILogger<BackupScheduler> log) : BackgroundService
{
    public static string Purpose => "DeviceHaven.BackupPassword.v1";
    private DateOnly? _lastRun;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunIfDueAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduled backup failed");
                store.Audit("backup", "backup.failed", null, ex.Message);
                await AlertAsync("The scheduled backup failed", ex.Message, stoppingToken);
            }
            try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task AlertAsync(string title, string message, CancellationToken ct)
    {
        try
        {
            var alert = new AlertMessage("problem", null, "DeviceHaven server", "backup_failed", title, message, time.GetUtcNow(), addresses.HomeUrl + "/#backup");
            foreach (var (info, config) in destinations.ListWithSecrets())
                if (info.Enabled) await sender.SendAsync(info.Kind, config, alert, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Couldn't send the backup alert"); }
    }

    internal async Task RunIfDueAsync(CancellationToken ct)
    {
        var schedule = backups.GetSchedule();
        var now = time.GetLocalNow();
        var today = DateOnly.FromDateTime(now.DateTime);
        if (!schedule.Enabled || now.Hour != schedule.Hour || _lastRun == today || backups.GetProtectedPassword() is not { } secret) return;
        _lastRun = today;
        var password = protection.CreateProtector(Purpose).Unprotect(secret);
        var file = await backups.RunScheduledAsync(schedule, password, ct);
        store.Audit("backup", "backup.created", file.Name, $"{file.SizeBytes / 1024 / 1024} MB in {backups.FolderFor(schedule)}");

        await using var made = File.OpenRead(Path.Combine(backups.FolderFor(schedule), file.Name));
        var test = await backups.TestAsync(made, file.Name, password, ct);
        store.Audit("backup", test.Ok ? "backup.tested" : "backup.test_failed", file.Name, test.Message);
        if (!test.Ok) await AlertAsync("The last backup can't be restored", $"{file.Name}: {test.Message}", ct);
    }
}
