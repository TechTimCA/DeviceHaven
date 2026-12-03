using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Big files sent in pieces, so proxies' size limits and dropped connections don't matter.</summary>
public sealed class UploadTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public UploadTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private static byte[] FakeMsi(int size)
    {
        var bytes = new byte[size];
        new Random(7).NextBytes(bytes);
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(bytes, 0);   // what every MSI starts with
        return bytes;
    }

    private async Task<HttpResponseMessage> PutAsync(Guid id, long offset, ReadOnlyMemory<byte> piece)
    {
        var content = new ByteArrayContent(piece.ToArray());
        content.Headers.ContentType = new("application/octet-stream");
        return await _admin.PutAsync($"/api/admin/uploads/{id}?offset={offset}", content);
    }

    [Fact]
    public async Task A_file_sent_in_pieces_becomes_a_package_with_the_right_fingerprint()
    {
        var file = FakeMsi(40 * 1024 * 1024 + 123);
        var start = await (await _admin.PostAsJsonAsync("/api/admin/uploads", new { fileName = "Tool.msi", size = file.Length })).Content.ReadFromJsonAsync<JsonElement>();
        var id = start.GetProperty("id").GetGuid();
        var chunk = start.GetProperty("chunkBytes").GetInt32();
        Assert.Equal(16 * 1024 * 1024, chunk);

        // First piece, then the same piece again (a retry whose answer was lost): the server says where it is.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, 0, file.AsMemory(0, chunk))).StatusCode);
        var again = await PutAsync(id, 0, file.AsMemory(0, chunk));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(chunk, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("received").GetInt64());

        // Asking for the package before the upload is finished is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsync($"/api/admin/packages?upload={id}&name=Tool&version=1.0", null)).StatusCode);
        // (that took the upload away, so start again for the rest of the test)
        start = await (await _admin.PostAsJsonAsync("/api/admin/uploads", new { fileName = "Tool.msi", size = file.Length })).Content.ReadFromJsonAsync<JsonElement>();
        id = start.GetProperty("id").GetGuid();

        for (var at = 0; at < file.Length; at += chunk)
            Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, at, file.AsMemory(at, Math.Min(chunk, file.Length - at)))).StatusCode);
        // A piece past the end is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(id, file.Length, new byte[10])).StatusCode);

        var created = await _admin.PostAsync($"/api/admin/packages?upload={id}&name=Tool&version=1.0", null);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var package = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(file)), package.GetProperty("sha256").GetString());
        Assert.Equal(file.Length, package.GetProperty("sizeBytes").GetInt64());

        // The upload is used up.
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/admin/uploads/{id}")).StatusCode);
    }

    [Fact]
    public async Task Uploads_belong_to_who_started_them_and_bad_starts_are_refused()
    {
        var start = await (await _admin.PostAsJsonAsync("/api/admin/uploads", new { fileName = "Win11.iso", size = 1000 })).Content.ReadFromJsonAsync<JsonElement>();
        var id = start.GetProperty("id").GetGuid();
        using var other = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        other.DefaultRequestHeaders.Authorization = new("Bearer",
            _factory.Services.GetRequiredService<Security.AuthService>().CreateApiKey("another admin", "admin", "tests").Key);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/admin/uploads/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/uploads", new { fileName = "x.iso", size = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/uploads", new { fileName = "x.iso", size = 20L << 40 })).StatusCode);

        using var tech = _factory.CreateAdminClient(Security.Roles.Technician);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/uploads", new { fileName = "x.msi", size = 10 })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/uploads/{id}")).StatusCode);
    }
}
