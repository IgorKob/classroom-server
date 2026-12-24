using Classroom.Core;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapActivity(WebApplication app)
    {
        app.MapGet("/api/v1/events", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListEvents(h.Auth(core), h.QueryLong("afterId") ?? 0,
                h.QueryInt("limit") ?? 200, h.Query("type"), h.Query("classroomId"))));
        app.MapGet("/api/v1/audit", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListAudit(h.Auth(core), h.QueryInt("limit") ?? 200, h.QueryLong("beforeId"),
                h.Query("action"), h.Query("actorId"), h.Query("result"), h.Query("targetType"), h.Query("search"),
                h.QueryLong("from"), h.QueryLong("to"), h.Query("actionPrefix"))));
        app.MapGet("/api/v1/settings", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetSettings(h.Auth(core))));
        app.MapPatch("/api/v1/settings/{key}", async (string key, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.UpdateSettingAsync(h.Auth(core), key, body));
        });
        app.MapPost("/api/v1/maintenance/retention", async (HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.RunRetentionAsync(h.Auth(core), h.RequestAborted)));
        app.MapPost("/api/v1/maintenance/backup", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.CreateBackup(h.Auth(core))));
        app.MapGet("/api/v1/help-requests", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListHelpRequests(h.Auth(core))));
        app.MapPatch("/api/v1/help-requests/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.UpdateHelpRequestAsync(h.Auth(core), id, body, h.RequestAborted));
        });
    }
}
