using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

public sealed class ServerRejectedException(HttpStatusCode status, string? code, string? message)
    : Exception($"Server refused the request ({(int)status} {code}): {message}")
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Talks to the DeviceHaven server over HTTPS, trusting only the
/// certificate whose fingerprint the agent was installed with.
/// </summary>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;

    public ServerClient(string serverUrl, string fingerprint, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Server URL must be an https:// address.", nameof(serverUrl));
        if (Shared.Fingerprint.Normalize(fingerprint).Length != 64)
            throw new ArgumentException("Server fingerprint must be a SHA-256 fingerprint (64 hex characters).", nameof(fingerprint));

        handler ??= new SocketsHttpHandler
        {
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
            SslOptions = new SslClientAuthenticationOptions
            {
                // The server's certificate is self-made, so normal chain checks
                // would fail. Instead, accept it only if it is exactly the one we pinned.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    Shared.Fingerprint.Matches(certificate, fingerprint),
            },
        };

        _http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri(baseUri.GetLeftPart(UriPartial.Authority) + "/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeviceHaven-Agent", AgentInfo.Version));
    }

    public Task<EnrollResponse> EnrollAsync(EnrollRequest request, CancellationToken ct) =>
        PostAsync("api/agent/enroll", request, ProtocolJson.Default.EnrollRequest, ProtocolJson.Default.EnrollResponse, null, ct);

    /// <summary>Downloads a file from the server to <paramref name="destination"/>. Returns the bytes written.</summary>
    public async Task<long> DownloadAsync(string path, string deviceToken, string destination, long maxBytes, CancellationToken ct, string? buildToken = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        if (buildToken is not null) message.Headers.Add("X-Build-Token", buildToken);
        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ServerRejectedException(response.StatusCode, null, "Download refused");
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = File.Create(destination);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            stalled.CancelAfter(TimeSpan.FromMinutes(2));   // a download that stops moving for 2 minutes is given up
            try { read = await source.ReadAsync(buffer, stalled.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The download stopped moving for 2 minutes."); }
            if (read == 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidOperationException("The download is bigger than the server said it would be.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return total;
    }

    /// <summary>Sends JSON for an image build (progress, results).</summary>
    public async Task PostBuildAsync<T>(string path, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string deviceToken, string buildToken, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, type) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        message.Headers.Add("X-Build-Token", buildToken);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new ServerRejectedException(response.StatusCode, null, "The server refused the build update");
    }

    /// <summary>Uploads a built file. Returns what the server received.</summary>
    public async Task<ImageOutputFile> UploadBuildFileAsync(string path, string file, string deviceToken, string buildToken, Action<long> progress, CancellationToken ct)
    {
        await using var stream = new ProgressStream(File.OpenRead(file), progress);
        using var content = new StreamContent(stream, 1 << 20);
        content.Headers.ContentLength = stream.Length;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var message = new HttpRequestMessage(HttpMethod.Put, path) { Content = content };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        message.Headers.Add("X-Build-Token", buildToken);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ServerRejectedException(response.StatusCode, null, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile, ct).ConfigureAwait(false))!;
    }

    /// <summary>Uploads a file with the device token (policy templates). Throws if the server says no.</summary>
    public async Task UploadFileAsync(string path, string file, string contentType, string deviceToken, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        using var content = new StreamContent(stream, 1 << 20);
        content.Headers.ContentLength = stream.Length;
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var message = new HttpRequestMessage(HttpMethod.Put, path) { Content = content };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ServerRejectedException(response.StatusCode, null, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private sealed class ProgressStream(Stream inner, Action<long> progress) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        private int Count(int n) { _read += n; progress(_read); return n; }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>Tells the server a remote session won't happen (said no, nobody there), so the console hears at once.</summary>
    public async Task RefuseRemoteAsync(Guid sessionId, string sessionToken, string deviceToken, string reason, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"api/agent/remote/{sessionId}/refuse")
        {
            Content = new StringContent($$"""{"reason":"{{System.Text.Json.JsonEncodedText.Encode(reason)}}"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        message.Headers.Add("X-Remote-Token", sessionToken);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
    }

    /// <summary>Posts to the server and only checks that it said yes.</summary>
    public async Task PostAsync<T>(string path, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string deviceToken, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, type) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ApiError? error = null;
            try { error = await response.Content.ReadFromJsonAsync(ProtocolJson.Default.ApiError, ct).ConfigureAwait(false); }
            catch (System.Text.Json.JsonException) { }
            catch (NotSupportedException) { }
            throw new ServerRejectedException(response.StatusCode, error?.Code, error?.Message);
        }
    }

    public Task<CheckInResponse> CheckInAsync(string deviceToken, CheckInRequest request, CancellationToken ct) =>
        PostAsync("api/agent/checkin", request, ProtocolJson.Default.CheckInRequest, ProtocolJson.Default.CheckInResponse, deviceToken, ct);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseType,
        string? bearer, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, requestType),
        };
        if (bearer is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ApiError? error = null;
            try { error = await response.Content.ReadFromJsonAsync(ProtocolJson.Default.ApiError, ct).ConfigureAwait(false); }
            catch (System.Text.Json.JsonException) { }
            catch (NotSupportedException) { }
            throw new ServerRejectedException(response.StatusCode, error?.Code, error?.Message);
        }
        return await response.Content.ReadFromJsonAsync(responseType, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty response from server.");
    }

    public void Dispose() => _http.Dispose();
}

public static class AgentInfo
{
    public static string Version { get; } =
        typeof(AgentInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// The build this is (linux-x64, linux-musl-x64, linux-arm64, win-x64), so the server offers the matching one
    /// when the agent updates itself. Native builds know the runtime they were made for.
    /// </summary>
    public static string Runtime { get; } = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;

    /// <summary>
    /// Which build of the agent this computer updates to: null for the Windows installer, else its runtime
    /// (linux-x64 and so on). Tests that act as a Windows PC on another system set it to null.
    /// </summary>
    public static string? UpdateRuntime { get; set; } = OperatingSystem.IsWindows() ? null : Runtime;
}
