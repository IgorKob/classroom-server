using Classroom.Contracts;
using Classroom.Core;
using Classroom.Manager;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapStaffFiles(WebApplication app)
    {
        app.MapGet("/api/v1/staff-directory", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListStaffDirectory(h.Auth(core))));

        app.MapGet("/api/v1/staff-transfers", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListStaffTransfers(h.Auth(core), h.Query("box"), h.QueryInt("limit") ?? 200)));

        app.MapPost("/api/v1/staff-transfers", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.CreateStaffTransferAsync(h.Auth(core), body, h.RequestAborted));
        });

        app.MapPut("/api/v1/staff-transfers/{id}/content", async (string id, HttpContext h, ServerCore core) =>
        {
            try
            {
                var limit = h.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 55L * 1024 * 1024 * 1024;
                return Results.Json(await core.UploadStaffTransferAsync(h.Auth(core), id, h.Request.Body,
                    h.Request.ContentLength, h.RequestAborted));
            }
            catch (ProtocolException ex)
            {
                return ApiHelpers.Error(ex);
            }
        });

        app.MapPost("/api/v1/staff-transfers/{id}/cancel", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.CancelStaffTransferAsync(h.Auth(core), id, h.RequestAborted)));

        app.MapGet("/api/v1/staff-transfers/{id}/content", async (string id, HttpContext h, ServerCore core) =>
        {
            var auth = h.Auth(core);
            FileStream stream;
            StaffTransferRecord transfer;
            try
            {
                (stream, transfer) = core.OpenStaffTransferContent(auth, id);
            }
            catch (ProtocolException ex)
            {
                return ApiHelpers.Error(ex);
            }
            await using (stream)
            {
                h.Response.ContentType = "application/octet-stream";
                h.Response.ContentLength = transfer.SizeBytes;
                h.Response.Headers.ContentDisposition =
                    new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                    { FileNameStar = transfer.FileName }.ToString();
                try
                {
                    await stream.CopyToAsync(h.Response.Body, h.RequestAborted);
                }
                catch (OperationCanceledException) { return Results.Empty; }
                catch (IOException) { return Results.Empty; }
            }
            await core.CompleteStaffTransferDownloadAsync(auth, id, transfer.SizeBytes, CancellationToken.None);
            return Results.Empty;
        });
    }
}
