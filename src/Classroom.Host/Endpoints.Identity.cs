using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapIdentity(WebApplication app)
    {
        app.MapGet("/api/v1/auth/me", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetMe(h.Auth(core))));

        app.MapPost("/api/v1/auth/login", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.Login(body.RequiredText("username"), body.RequiredText("password"),
                h.Connection.RemoteIpAddress?.ToString(), h.Request.Headers.UserAgent.ToString()));
        }).RequireRateLimiting("login");

        app.MapPost("/api/v1/auth/refresh", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.RefreshSession(body.RequiredText("refreshToken"),
                h.Connection.RemoteIpAddress?.ToString(), h.Request.Headers.UserAgent.ToString()));
        }).RequireRateLimiting("login");

        app.MapPost("/api/v1/auth/logout", async (HttpContext h, ServerCore core) =>
        {
            var auth = h.Auth(core) ?? throw new ProtocolException("AUTH_INVALID", "Требуется авторизация");
            await core.LogoutAsync(auth);
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/v1/users", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListUsers(h.Auth(core))));
        app.MapPost("/api/v1/users", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.CreateUser(h.Auth(core), body));
        });
        app.MapPatch("/api/v1/users/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.UpdateUserAsync(h.Auth(core), id, body));
        });
        app.MapDelete("/api/v1/users/{id}", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.DeleteUserAsync(h.Auth(core), id);
                return new { ok = true };
            }));
        app.MapDelete("/api/v1/users/{id}/permanent", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.PurgeUserAsync(h.Auth(core), id);
                return new { ok = true };
            }));
        app.MapPost("/api/v1/users/{id}/restore", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.RestoreUser(h.Auth(core), id)));

        app.MapGet("/api/v1/classrooms", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListClassrooms(h.Auth(core))));
        app.MapPost("/api/v1/classrooms", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.CreateClassroom(h.Auth(core), body));
        });
        app.MapGet("/api/v1/classrooms/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetClassroom(h.Auth(core), id)));
        app.MapPatch("/api/v1/classrooms/{id}/layout", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => Task.FromResult(core.SaveClassroomLayout(h.Auth(core), id, body)));
        });
        app.MapPatch("/api/v1/classrooms/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.UpdateClassroom(h.Auth(core), id, body));
        });
        app.MapDelete("/api/v1/classrooms/{id}", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.DeleteClassroomAsync(h.Auth(core), id);
                return new { ok = true };
            }));
        app.MapDelete("/api/v1/classrooms/{id}/permanent", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.PurgeClassroomAsync(h.Auth(core), id);
                return new { ok = true };
            }));
        app.MapPost("/api/v1/classrooms/{id}/restore", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.RestoreClassroom(h.Auth(core), id)));

        app.MapGet("/api/v1/classrooms/{id}/lease", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetLease(h.Auth(core), id)));
        app.MapPost("/api/v1/classrooms/{id}/lease", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync(optional: true);
            return await ApiHelpers.HandleAsync(h, () => core.AcquireLeaseAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapPost("/api/v1/classrooms/{id}/lease/renew", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync(optional: true);
            return ApiHelpers.Handle(() => core.RenewLease(h.Auth(core), id, body));
        });
        app.MapDelete("/api/v1/classrooms/{id}/lease", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.ReleaseLeaseAsync(h.Auth(core), id, h.RequestAborted);
                return new { ok = true };
            }));
        app.MapPost("/api/v1/classrooms/{id}/lease/force-release", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.ForceReleaseLeaseAsync(h.Auth(core), id, h.RequestAborted)));

        app.MapGet("/api/v1/registration-keys", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListRegistrationKeys(h.Auth(core))));
        app.MapPost("/api/v1/registration-keys", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.CreateRegistrationKey(h.Auth(core), body));
        });
        app.MapPost("/api/v1/workstations/enroll", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.EnrollWorkstation(body, h.Connection.RemoteIpAddress?.ToString()));
        }).RequireRateLimiting("enroll");

        app.MapGet("/api/v1/workstations", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListWorkstations(h.Auth(core))));
        app.MapGet("/api/v1/workstations/unassigned", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListUnassignedWorkstations(h.Auth(core))));
        app.MapGet("/api/v1/workstations/{id}", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetWorkstation(h.Auth(core), id)));
        app.MapPost("/api/v1/workstations/{id}/claim", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.ClaimWorkstationAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapPost("/api/v1/workstations/register-lan", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.RegisterLanWorkstationAsync(h.Auth(core), body, h.RequestAborted));
        });
        app.MapPost("/api/v1/workstations/{id}/approve", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync(optional: true);
            return await ApiHelpers.HandleAsync(h, () => core.ApproveWorkstationAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapPatch("/api/v1/workstations/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.UpdateWorkstationAsync(h.Auth(core), id, body, h.RequestAborted));
        });
        app.MapDelete("/api/v1/workstations/{id}", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, async () =>
            {
                await core.DeleteWorkstationAsync(h.Auth(core), id);
                return new { ok = true };
            }));
        app.MapPost("/api/v1/workstations/{id}/restore", async (string id, HttpContext h, ServerCore core) =>
            await ApiHelpers.HandleAsync(h, () => core.RestoreWorkstationAsync(h.Auth(core), id, h.RequestAborted)));
        app.MapGet("/api/v1/workstations/{id}/policies", (string id, HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetPolicyStates(h.Auth(core), id)));
    }
}
