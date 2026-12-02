using System.Security.Cryptography;
using System.Text;

namespace DeviceHaven.Server;

/// <summary>
/// The console's index.html, with its script and styles named by a fingerprint of their contents
/// (js/app.js?v=…). After an update a browser or a proxy in front of the server (such as a
/// Cloudflare tunnel) can't pair the new page with an old cached script and show a blank page.
/// </summary>
public sealed class ConsolePage
{
    private readonly byte[] _body;
    private readonly string _etag;

    private ConsolePage(byte[] body)
    {
        _body = body;
        _etag = $"\"{Convert.ToHexString(SHA256.HashData(body))[..16]}\"";
    }

    public static ConsolePage? Load(string? webRoot)
    {
        if (webRoot is null) return null;
        var page = Path.Combine(webRoot, "index.html");
        if (!File.Exists(page)) return null;
        var html = File.ReadAllText(page);
        foreach (var asset in new[] { "css/app.css", "js/app.js" })
        {
            var file = Path.Combine(webRoot, asset.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file)) continue;
            var stamp = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))[..12].ToLowerInvariant();
            html = html.Replace($"\"{asset}\"", $"\"{asset}?v={stamp}\"", StringComparison.Ordinal);
        }
        return new ConsolePage(Encoding.UTF8.GetBytes(html));
    }

    public static bool IsPage(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && request.Path.Value is "/" or "/index.html";

    public async Task WriteAsync(HttpContext context)
    {
        context.Response.Headers.ETag = _etag;
        if (context.Request.Headers.IfNoneMatch.Contains(_etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = _body.Length;
        if (HttpMethods.IsHead(context.Request.Method)) return;
        await context.Response.Body.WriteAsync(_body, context.RequestAborted);
    }
}
