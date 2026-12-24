using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapDeliveries(WebApplication app)
    {
        app.MapGet("/api/v1/deliveries", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListDeliveries(h.Auth(core), h.QueryInt("limit") ?? 100)));
        app.MapGet("/api/v1/deliveries/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetDeliveryView(h.Auth(core), id)));
        app.MapPost("/api/v1/deliveries", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            var key = body.Text("idempotencyKey") ?? h.Request.Headers["Idempotency-Key"].FirstOrDefault();
            return await ApiHelpers.HandleAsync(h, () => core.CreateDeliveryAsync(h.Auth(core), body, key, h.RequestAborted));
        });
        app.MapPut("/api/v1/deliveries/{id}/attachment", async (string id, HttpContext h, ServerCore core) =>
        {
            try
            {
                var limit = h.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 55L * 1024 * 1024 * 1024;
                return Results.Json(await core.UploadDeliveryAsync(h.Auth(core), id, h.Request.Body,
                    h.Request.ContentLength, h.RequestAborted));
            }
            catch (ProtocolException ex)
            {
                return ApiHelpers.Error(ex);
            }
        });
        app.MapPost("/api/v1/deliveries/{id}/cancel", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.CancelDeliveryAsync(h.Auth(core), id, h.RequestAborted)));
        app.MapPost("/api/v1/deliveries/{id}/retry", async (string id, HttpContext h, ServerCore core) =>
        {
            var key = h.Request.Headers["Idempotency-Key"].FirstOrDefault();
            return await ApiHelpers.HandleAsync(h, () => core.RetryDeliveryAsync(h.Auth(core), id, key, h.RequestAborted));
        });
        app.MapGet("/api/v1/deliveries/{id}/attachment", async (string id, HttpContext h, ServerCore core) =>
        {
            FileStream stream;
            Classroom.Manager.DeliveryRecord delivery;
            try
            {
                var capability = ApiHelpers.FileToken(h.Request)
                                 ?? throw new ProtocolException("AUTH_INVALID", "Нужен заголовок Authorization: File <token>");
                var workstationId = h.Query("workstationId")
                                    ?? throw new ProtocolException("VALIDATION_ERROR", "Нужен workstationId");
                (stream, delivery) = core.OpenDeliveryFile(id, workstationId, capability);
            }
            catch (ProtocolException ex)
            {
                return ApiHelpers.Error(ex);
            }
            await using (stream)
            {
                h.Response.ContentType = "application/octet-stream";
                h.Response.ContentLength = delivery.SizeBytes;
                h.Response.Headers.ContentDisposition =
                    new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileNameStar = delivery.FileName }.ToString();
                await stream.CopyToAsync(h.Response.Body, h.RequestAborted);
            }
            return Results.Empty;
        });
    }
}
