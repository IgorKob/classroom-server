using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

internal static partial class Endpoints
{
    public static void MapStudents(WebApplication app)
    {
        app.MapGet("/api/v1/students", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListStudents(h.Auth(core))));
        app.MapGet("/api/v1/students/logins", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListStudentLogins(h.Auth(core), h.QueryInt("limit") ?? 100)));
        app.MapGet("/api/v1/students/activity", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.ListStudentActivity(h.Auth(core), h.QueryInt("limit") ?? 100)));
        app.MapPost("/api/v1/students", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.CreateStudent(h.Auth(core), body));
        });
        app.MapPatch("/api/v1/students/{id}", async (string id, HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return ApiHelpers.Handle(() => core.UpdateStudent(h.Auth(core), id, body));
        });

        app.MapPost("/api/v1/student/auth/register", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.StudentRegisterAndAnnounceAsync(
                body.RequiredText("username"), body.RequiredText("password"), body.Text("displayName"),
                h.Connection.RemoteIpAddress?.ToString(), h.Request.Headers.UserAgent.ToString(), h.RequestAborted));
        }).RequireRateLimiting("student-register");
        app.MapPost("/api/v1/student/auth/login", async (HttpContext h, ServerCore core) =>
        {
            var body = await h.BodyAsync();
            return await ApiHelpers.HandleAsync(h, () => core.StudentLoginAndAnnounceAsync(
                body.RequiredText("username"), body.RequiredText("password"),
                h.Connection.RemoteIpAddress?.ToString(), h.Request.Headers.UserAgent.ToString(), h.RequestAborted));
        }).RequireRateLimiting("login");
        app.MapGet("/api/v1/student/auth/me", (HttpContext h, ServerCore core) =>
            ApiHelpers.Handle(() => core.GetStudentMe(ApiHelpers.Bearer(h.Request))));
        app.MapPost("/api/v1/student/auth/logout", async (HttpContext h, ServerCore core) =>
        {
            await core.StudentLogoutAndAnnounceAsync(ApiHelpers.Bearer(h.Request),
                h.Connection.RemoteIpAddress?.ToString(), h.RequestAborted);
            return Results.Json(new { ok = true });
        });
    }
}
