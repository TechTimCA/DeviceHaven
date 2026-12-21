using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>Encrypted backups, scheduled backups and restoring onto a server.</summary>
public sealed class BackupTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var f in _folders) try { Directory.Delete(f, recursive: true); } catch (IOException) { }
    }

    private static async Task<byte[]> DownloadBackupAsync(HttpClient admin, string password = Password)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/backup", new { password, includePackages = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.EndsWith(".dhbackup", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<HttpResponseMessage> RestoreAsync(HttpClient admin, byte[] backup, string password)
    {
        var content = new ByteArrayContent(backup);
        content.Headers.ContentType = new("application/octet-stream");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/admin/backup/restore") { Content = content };
        message.Headers.Add("X-Backup-Password", password);
        return await admin.SendAsync(message);
    }

    [Fact]
    public async Task Backups_are_encrypted_and_need_a_strong_password()
    {
        using var factory = new TestServerFactory();
        using var admin = factory.CreateAdminClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/backup", new { password = "short" })).StatusCode);

        var backup = await DownloadBackupAsync(admin);
        Assert.Equal("DHBK"u8.ToArray(), backup[..4]);
        Assert.DoesNotContain("SQLite format", System.Text.Encoding.ASCII.GetString(backup));

        var wrong = await RestoreAsync(admin, backup, "not the right password");
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("Wrong password", await wrong.Content.ReadAsStringAsync());

        backup[^20] ^= 0xFF;   // damaged
        Assert.Equal(HttpStatusCode.BadRequest, (await RestoreAsync(admin, backup, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RestoreAsync(admin, backup[..(backup.Length / 2)], Password)).StatusCode);
    }

    [Fact]
    public async Task Restore_brings_back_the_database_certificate_and_secrets_after_a_restart()
    {
        var folder = Path.Combine(Path.GetTempPath(), "devicehaven-tests", Guid.NewGuid().ToString("N"));
        _folders.Add(folder);
        string fingerprint;
        Guid deviceId;
        byte[] backup;
        using (var first = new TestServerFactory(folder, keepData: true))
        {
            using var admin = first.CreateAdminClient();
            fingerprint = (await admin.GetFromJsonAsync<JsonElement>("/api/admin/server")).GetProperty("fingerprint").GetString()!;
            Assert.True((await admin.PostAsJsonAsync("/api/admin/groups", new { name = "Before" })).IsSuccessStatusCode);

            // A PC with a BitLocker key: an encrypted secret that must survive the move.
            var code = await first.CreateCodeAsync();
            var enrolled = await (await admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "PC-1", "Windows 11 Pro", "10.0.26200", "0.10.0")))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
            deviceId = enrolled!.DeviceId;
            using (var checkIn = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
            {
                Content = JsonContent.Create(new CheckInRequest("0.10.0", DateTimeOffset.UtcNow, null, null, EscrowHash: "H",
                    RecoveryKeys: [new RecoveryKey("C:", "{6A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}", "111111-222222-333333-444444-555555-666666-777777-888888")]), ProtocolJson.Default.CheckInRequest),
            })
            {
                checkIn.Headers.Authorization = new("Bearer", enrolled.DeviceToken);
                Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(checkIn)).StatusCode);
            }

            backup = await DownloadBackupAsync(admin);

            // Changes after the backup are undone by the restore.
            await admin.PostAsJsonAsync("/api/admin/groups", new { name = "After" });
            var staged = await RestoreAsync(admin, backup, Password);
            Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
            Assert.Equal(1, (await staged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        }

        // "Restart": a new server on the same folder applies the restore before starting.
        using (var second = new TestServerFactory(folder, keepData: true))
        {
            using var admin = second.CreateAdminClient();
            Assert.Equal(fingerprint, (await admin.GetFromJsonAsync<JsonElement>("/api/admin/server")).GetProperty("fingerprint").GetString());
            var groups = await admin.GetStringAsync("/api/admin/groups");
            Assert.Contains("Before", groups);
            Assert.False(groups.Contains("\"After\"", StringComparison.Ordinal), string.Join(", ", Directory.GetFileSystemEntries(folder).Select(Path.GetFileName)));
            var key = await (await admin.PostAsync($"/api/admin/devices/{deviceId}/recovery-keys/{Uri.EscapeDataString("{6A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}")}/reveal", null))
                .Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("111111-222222-333333-444444-555555-666666-777777-888888", key.GetProperty("password").GetString());
            Assert.Contains("backup.restored", await admin.GetStringAsync("/api/admin/audit"));
            Assert.Single(Directory.GetDirectories(folder, "before-restore-*"));
        }
    }

    [Fact]
    public async Task Scheduled_backups_go_to_a_folder_and_keep_only_the_newest()
    {
        using var factory = new TestServerFactory();
        using var admin = factory.CreateAdminClient();
        var folder = Path.Combine(factory.DataDirectory, "my-backups");

        var noPassword = await admin.PutAsJsonAsync("/api/admin/backup/schedule", new { enabled = true, folder, hour = 2, keep = 2, includePackages = false });
        Assert.Equal(HttpStatusCode.BadRequest, noPassword.StatusCode);
        var relative = await admin.PutAsJsonAsync("/api/admin/backup/schedule", new { enabled = true, folder = "backups", hour = 2, keep = 2, includePackages = false, password = Password });
        Assert.Equal(HttpStatusCode.BadRequest, relative.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.PutAsJsonAsync("/api/admin/backup/schedule", new { enabled = true, folder, hour = 2, keep = 2, includePackages = false, password = Password })).StatusCode);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/admin/backup/run", null)).StatusCode);
            factory.Time.Advance(TimeSpan.FromMinutes(2));
            File.SetLastWriteTimeUtc(Directory.GetFiles(folder).OrderBy(f => f).Last(), DateTime.UtcNow.AddMinutes(i));
        }
        var info = await admin.GetFromJsonAsync<JsonElement>("/api/admin/backup/schedule");
        var files = info.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(2, files.Count);
        Assert.True(info.GetProperty("hasPassword").GetBoolean());
        var name = files[0].GetProperty("name").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/admin/backup/files/{name}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/admin/backup/files/..%2Fdevicehaven.db")).StatusCode);

        // Read-only accounts can't make or restore backups.
        using var viewer = factory.CreateAdminClient("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/backup", new { password = Password })).StatusCode);
    }

    [Fact]
    public async Task Two_backups_in_the_same_minute_dont_write_over_each_other()
    {
        using var factory = new TestServerFactory();
        using var admin = factory.CreateAdminClient();
        await admin.GetAsync("/api/admin/server");   // makes the certificate, as listening does on a real server
        var folder = Path.Combine(factory.DataDirectory, "saved");
        await admin.PutAsJsonAsync("/api/admin/backup/schedule", new { enabled = false, folder, hour = 3, keep = 5, includePackages = false, password = Password });
        var made = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            var r = await admin.PostAsync("/api/admin/backup/run", null);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<BackupFile>())!.Name;
        }));
        Assert.Equal(3, made.Distinct().Count());
        Assert.Equal(3, Directory.GetFiles(folder).Length);
        foreach (var name in made)
        {
            var test = await (await admin.PostAsJsonAsync($"/api/admin/backup/files/{name}/test", new { })).Content.ReadFromJsonAsync<BackupTest>();
            Assert.True(test!.Ok, test.Message);
        }
    }

    [Fact]
    public async Task A_saved_backup_can_be_tested_without_touching_the_server()
    {
        using var factory = new TestServerFactory();
        using var admin = factory.CreateAdminClient();
        var fingerprint = (await admin.GetFromJsonAsync<JsonElement>("/api/admin/server")).GetProperty("fingerprint").GetString();
        var enrolled = await (await admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(await factory.CreateCodeAsync(), "PC-1", "Windows 11 Pro", "10.0.26200", "0.10.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        using (var checkIn = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.10.0", DateTimeOffset.UtcNow, null, null, EscrowHash: "H",
                RecoveryKeys: [new RecoveryKey("C:", "{6A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}", "111111-222222-333333-444444-555555-666666-777777-888888")]), ProtocolJson.Default.CheckInRequest),
        })
        {
            checkIn.Headers.Authorization = new("Bearer", enrolled!.DeviceToken);
            Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(checkIn)).StatusCode);
        }
        var folder = Path.Combine(factory.DataDirectory, "saved");
        await admin.PutAsJsonAsync("/api/admin/backup/schedule", new { enabled = true, folder, hour = 18, keep = 5, includePackages = false, password = Password });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/admin/backup/run", null)).StatusCode);
        var file = Directory.GetFiles(folder).Single();
        var name = Path.GetFileName(file);

        async Task<BackupTest> TestAsync(string n, string? password = null)
        {
            var response = await admin.PostAsJsonAsync($"/api/admin/backup/files/{n}/test", new { password });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<BackupTest>())!;
        }

        var good = await TestAsync(name);
        Assert.True(good.Ok, good.Message);
        Assert.Equal(1, good.Devices);
        Assert.Contains("Wrong password", (await TestAsync(name, "some other password")).Message);
        Assert.Empty(Directory.GetDirectories(factory.DataDirectory, "backup-test-*"));      // nothing left behind
        Assert.Empty(Directory.GetDirectories(factory.DataDirectory, "restore-pending*"));   // and nothing about to be restored
        Assert.Equal(fingerprint, (await admin.GetFromJsonAsync<JsonElement>("/api/admin/server")).GetProperty("fingerprint").GetString());

        // Backups made before a server update can be tested and downloaded too.
        var before = "DeviceHaven-2026-11-25-1800-before-0.13.150.dhbackup";
        var bytes = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(Path.Combine(folder, before), bytes);
        Assert.True((await TestAsync(before)).Ok);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/admin/backup/files/{before}")).StatusCode);

        // A damaged one fails, and the page remembers it.
        bytes[^20] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(folder, before), bytes);
        Assert.False((await TestAsync(before)).Ok);
        Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/admin/backup/schedule")).GetProperty("lastTest").GetProperty("ok").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/admin/backup/files/..%2Fdevicehaven.db/test", new { })).StatusCode);

        // A backup whose certificate doesn't belong to its keys is caught: agents wouldn't trust the restored server.
        await File.WriteAllTextAsync(Path.Combine(factory.DataDirectory, "server-cert.key"), "not a password these keys made");
        factory.Time.Advance(TimeSpan.FromMinutes(5));
        var broken = await (await admin.PostAsync("/api/admin/backup/run", null)).Content.ReadFromJsonAsync<BackupFile>();
        Assert.Contains("certificate", (await TestAsync(broken!.Name)).Message);

        using var viewer = factory.CreateAdminClient("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/admin/backup/files/{name}/test", new { })).StatusCode);
    }
}
