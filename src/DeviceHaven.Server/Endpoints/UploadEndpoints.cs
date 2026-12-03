namespace DeviceHaven.Server.Endpoints;

public sealed record UploadStartRequest(string? FileName, long Size);

/// <summary>Uploads in pieces (see <see cref="Uploads"/>).</summary>
public static class UploadEndpoints
{
    public static void MapUploadAdmin(RouteGroupBuilder admin)
    {
        admin.MapPost("/uploads", (UploadStartRequest request, Uploads uploads) =>
        {
            var (status, problem) = uploads.Start(request.FileName, request.Size, AdminEndpoints.Actor);
            return status is null ? AgentEndpoints.Error(400, "upload", problem!) : Results.Ok(status);
        });

        admin.MapGet("/uploads/{id:guid}", (Guid id, Uploads uploads) =>
            uploads.Get(id, AdminEndpoints.Actor) is { } status ? Results.Ok(status) : Results.NotFound());

        admin.MapPut("/uploads/{id:guid}", async (Guid id, long offset, HttpContext http, Uploads uploads) =>
        {
            if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = Uploads.ChunkBytes + 1;
            var (status, problem, resync) = await uploads.AppendAsync(id, AdminEndpoints.Actor, offset, http.Request.Body, http.RequestAborted);
            if (status is null) return AgentEndpoints.Error(404, "upload", problem!);
            if (problem is not null) return AgentEndpoints.Error(400, "upload", problem);
            return resync ? Results.Json(status, statusCode: 409) : Results.Ok(status);
        });

        admin.MapDelete("/uploads/{id:guid}", (Guid id, Uploads uploads) =>
            uploads.Cancel(id, AdminEndpoints.Actor) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>
    /// The upload a request names with ?upload=id, if it names one. Error is set when it names one
    /// that isn't finished (or isn't this person's).
    /// </summary>
    public static (Uploads.Finished? Upload, IResult? Error) Named(HttpContext http, Uploads uploads)
    {
        var text = http.Request.Query["upload"].ToString();
        if (text.Length == 0) return (null, null);
        if (!Guid.TryParse(text, out var id)) return (null, AgentEndpoints.Error(400, "upload", "That upload isn't valid."));
        return uploads.Take(id, AdminEndpoints.Actor) is { } done
            ? (done, null)
            : (null, AgentEndpoints.Error(400, "upload", "That upload isn't finished or has expired. Upload the file again."));
    }
}

/// <summary>A finished upload read as a request body; its file is deleted afterwards.</summary>
public sealed class UploadedBody(Uploads.Finished upload) : IDisposable
{
    public Stream Stream { get; } = new FileStream(upload.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.DeleteOnClose);
    public void Dispose() => Stream.Dispose();
}
