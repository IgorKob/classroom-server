using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapControl(WebApplication app)
    {
        app.MapPost("/api/v1/commands", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            var key = body.Text("idempotencyKey") ?? h.Request.Headers["Idempotency-Key"].FirstOrDefault();
            return await ApiHelpers.HandleAsync(h, () => core.CreateCommandsAsync(h.Auth(core), body, key, h.RequestAborted));
        });
        app.MapGet("/api/v1/commands", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListCommands(h.Auth(core), h.Query("workstationId"), h.Query("status"),
                h.Query("batchId"), h.QueryInt("limit") ?? 200)));
        app.MapGet("/api/v1/commands/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetCommand(h.Auth(core), id)));
        app.MapPost("/api/v1/commands/{id}/cancel", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.CancelCommandAsync(h.Auth(core), id, h.RequestAborted)));

        app.MapGet("/api/v1/batches", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListBatches(h.Auth(core), h.QueryInt("limit") ?? 100)));
        app.MapGet("/api/v1/batches/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetBatch(h.Auth(core), id)));
        app.MapPost("/api/v1/batches/{id}/cancel", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.CancelBatchAsync(h.Auth(core), id, h.RequestAborted)));
        app.MapPost("/api/v1/batches/{id}/retry", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync(optional: true);
            var key = body.Text("idempotencyKey") ?? h.Request.Headers["Idempotency-Key"].FirstOrDefault();
            return await ApiHelpers.HandleAsync(h, () => core.RetryBatchAsync(h.Auth(core), id, body, key, h.RequestAborted));
        });

        app.MapGet("/api/v1/policies", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListPolicies(h.Auth(core), h.Query("includeDeleted") == "true")));
        app.MapPost("/api/v1/policies", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.CreatePolicyAsync(h.Auth(core), body, h.RequestAborted));
        });
        app.MapGet("/api/v1/policies/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetPolicy(h.Auth(core), id)));
        app.MapPatch("/api/v1/policies/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.UpdatePolicyAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapDelete("/api/v1/policies/{id}", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.DeletePolicyAsync(h.Auth(core), id, h.RequestAborted);
                return new { ok = true };
            }));
        app.MapPost("/api/v1/policies/{id}/restore", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.RestorePolicyAsync(h.Auth(core), id, h.RequestAborted)));
        app.MapGet("/api/v1/policies/{id}/assignments", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListAssignments(h.Auth(core), id)));
        app.MapPost("/api/v1/policies/{id}/assignments", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.AssignPolicyAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapGet("/api/v1/assignments", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListAssignments(h.Auth(core), h.Query("policyId"))));
        app.MapDelete("/api/v1/assignments/{id}", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.RevokeAssignmentAsync(h.Auth(core), id, h.RequestAborted);
                return new { ok = true };
            }));
    }

    public static void MapFiles(WebApplication app)
    {
        app.MapGet("/api/v1/file-transfers", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListFileTransfers(h.Auth(core), h.Query("batchId"), h.Query("workstationId"))));
        app.MapPost("/api/v1/file-transfers", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.CreateFileTransfersAsync(h.Auth(core), body, h.RequestAborted));
        });
        app.MapPut("/api/v1/file-batches/{batchId}/content", async (string batchId, HttpContext h, ServerCore core) =>
        {
            try
            {
                var limit = h.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 55L * 1024 * 1024 * 1024;
                var capability = ApiHelpers.FileToken(h.Request)
                                 ?? throw new ProtocolException("AUTH_INVALID", "Нужен заголовок Authorization: File <token>");
                var result = await core.UploadFileAsync(batchId, capability, h.Request.Body, h.Request.ContentLength, h.RequestAborted);
                return Results.Json(result);
            }
            catch (ProtocolException ex)
            {
                return ApiHelpers.Error(ex);
            }
        });
        app.MapGet("/api/v1/file-transfers/{id}/content", async (string id, HttpContext h, ServerCore core) =>
        {
            FileStream stream;
            Classroom.Manager.FileTransferRecord transfer;
            try
            {
                var capability = ApiHelpers.FileToken(h.Request)
                                 ?? throw new ProtocolException("AUTH_INVALID", "Нужен заголовок Authorization: File <token>");
                (stream, transfer) = core.OpenDownload(id, capability);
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
                    new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileNameStar = transfer.FileName }.ToString();
                await stream.CopyToAsync(h.Response.Body, h.RequestAborted);
            }
            return Results.Empty;
        });
    }
}
