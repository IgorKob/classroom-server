using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class AdminSecurityTests
{
    [Fact]
    public async Task Teacher_CannotSendOrRetryTerminalCommands_AdminCan()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var targets = new { workstationIds = new[] { f.WsA1.Id } };

        foreach (var (module, action) in new[]
                 {
                     ("terminal", "exec"), ("Terminal", "run"), ("terminal.shell", "run"),
                     ("shell", "exec"), ("powershell", "invoke"), ("cmd", "run"),
                     ("cmd.exe", "run"), ("powershell.exe", "exec"), ("pwsh", "exec"), ("bash", "exec"),
                     ("test", "terminal.exec"),
                 })
        {
            await env.ThrowsCodeAsync(() => env.Core.CreateCommandsAsync(f.TeacherAAuth, Json(new
            {
                module, action, parameters = new { command = "whoami" }, targets,
            }), null), "FORBIDDEN");
        }
        Assert.Empty(env.Store.ListBatches(1000));

        // An old terminal batch created before the restriction must not be retried by a teacher either.
        var oldBatchId = "old-terminal-batch";
        var now = env.Clock.Now;
        env.Store.InsertBatchWithCommands(new BatchRecord
        {
            Id = oldBatchId, InitiatorId = f.TeacherAAuth.Actor.Id, Kind = "command",
            IdempotencyKey = "old-terminal", Mode = "immediate", CreatedAt = now, ExpiresAt = now + 60_000,
            CompletedAt = now, Status = "failed", TargetJson = "{}", Version = 1,
        }, new[]
        {
            new CommandRecord
            {
                Id = "old-terminal-command", BatchId = oldBatchId, WorkstationId = f.WsA1.Id,
                Module = "terminal", Action = "exec", ParametersJson = "{\"command\":\"whoami\"}",
                Mode = "immediate", Status = "failed", IssuedAt = now, ExpiresAt = now + 60_000,
                CompletedAt = now, ErrorCode = "TARGET_OFFLINE", ErrorMessage = "ПК не в сети", UpdatedAt = now,
            },
        });
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherAAuth, oldBatchId,
            Json(new { }), null), "FORBIDDEN");
        Assert.Single(env.Store.ListBatches(1000, f.TeacherAAuth.Actor.Id));

        // The same command is allowed for an administrator.
        var adminBatch = Json(await env.Core.CreateCommandsAsync(env.Admin, Json(new
        {
            module = "terminal", action = "exec", parameters = new { command = "whoami" }, targets,
        }), null));
        var adminCommand = Assert.Single(adminBatch.GetProperty("commands").EnumerateArray());
        Assert.Equal("dispatched", adminCommand.Text("status"));
        Assert.Equal(env.Admin.Actor.Id, adminBatch.Text("initiatorId"));
        var adminAudit = env.Store.ListAudit(500).First(a => a.Action == "command.send" && a.ActorId == env.Admin.Actor.Id);
        Assert.Contains("parametersSha256", adminAudit.DetailsJson);

        // Admin can retry the historical batch as well.
        var retried = Json(await env.Core.RetryBatchAsync(env.Admin, oldBatchId, Json(new { }), "admin-retry-terminal"));
        Assert.Equal(env.Admin.Actor.Id, retried.Text("initiatorId"));
        Assert.Equal("terminal", Assert.Single(retried.GetProperty("commands").EnumerateArray()).Text("module"));
    }

    [Fact]
    public async Task AuditFilters_WorkForAdmin_AndCannotWidenTeacherScope()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var ownBatch = await env.Core.CreateCommandsAsync(f.TeacherAAuth, Json(new
        {
            module = "maintenance", action = "clean", targets = new { workstationIds = new[] { f.WsA1.Id } },
        }), null);
        Assert.NotNull(ownBatch);

        var cutoff = env.Clock.Now;
        env.Clock.AdvanceSeconds(5);
        env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = 42 }));
        env.Store.Audit(env.Clock.Now, "anonymous", null, null, "auth.login", "user", null, result: "failure",
            error: "AUTH_INVALID", detailsJson: "{\"username\":\"ghost\"}");

        // action / actor / target / result filters for admin
        var sent = Json(env.Core.ListAudit(env.Admin, 1000, action: "command.send")).EnumerateArray().ToList();
        var teacherSend = Assert.Single(sent, a => a.Text("actorId") == f.TeacherAAuth.Actor.Id);
        Assert.Equal("user", teacherSend.Text("actorType"));
        Assert.Equal("success", teacherSend.Text("result"));
        var byActor = Json(env.Core.ListAudit(env.Admin, 1000, actorId: f.TeacherAAuth.Actor.Id)).EnumerateArray().ToList();
        Assert.NotEmpty(byActor);
        Assert.All(byActor, a => Assert.Equal(f.TeacherAAuth.Actor.Id, a.Text("actorId")));
        Assert.Contains(byActor, a => a.Text("action") == "auth.login");
        Assert.Contains(byActor, a => a.Text("action") == "classroom.lease.acquire");
        Assert.Contains(byActor, a => a.Text("action") == "command.send");
        Assert.DoesNotContain(byActor, a => a.Text("action") is "user.create" or "settings.update");

        var failed = Json(env.Core.ListAudit(env.Admin, 1000, result: "failure")).EnumerateArray().ToList();
        var failedLogin = Assert.Single(failed);
        Assert.Equal("AUTH_INVALID", failedLogin.Text("error"));
        Assert.Equal("anonymous", failedLogin.Text("actorType"));
        var settings = Json(env.Core.ListAudit(env.Admin, 1000, targetType: "setting")).EnumerateArray().ToList();
        Assert.Contains(settings, a => a.Text("targetId") == "command.default_ttl_seconds");
        Assert.All(settings, a => Assert.Equal("setting", a.Text("targetType")));

        // category filters: exact action list is combined with OR; teacher scope still applies
        var prefixed = Json(env.Core.ListAudit(env.Admin, 1000, actionPrefix: "user.,registration_key."))
            .EnumerateArray().ToList();
        Assert.NotEmpty(prefixed);
        Assert.All(prefixed, a => Assert.True(a.Text("action")!.StartsWith("user.", StringComparison.Ordinal) ||
                                              a.Text("action")!.StartsWith("registration_key.", StringComparison.Ordinal)));
        Assert.Contains(prefixed, a => a.Text("action") == "user.create");
        Assert.Contains(prefixed, a => a.Text("action") == "registration_key.create");
        Assert.DoesNotContain(prefixed, a => a.Text("action") == "settings.update");

        // search covers action/target/details/error and escapes LIKE wildcards
        var byAction = Json(env.Core.ListAudit(env.Admin, 1000, search: "settings.update")).EnumerateArray().ToList();
        Assert.NotEmpty(byAction);
        Assert.All(byAction, a => Assert.Contains("settings.update", a.GetRawText(), StringComparison.OrdinalIgnoreCase));
        var byDetails = Json(env.Core.ListAudit(env.Admin, 1000, search: "ghost")).EnumerateArray().ToList();
        Assert.Equal("AUTH_INVALID", Assert.Single(byDetails).Text("error"));
        Assert.Empty(Json(env.Core.ListAudit(env.Admin, 1000, search: "%")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(env.Admin, 1000, search: "___")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(env.Admin, 1000, search: "no-such-audit-token")).EnumerateArray());

        // time range is inclusive
        var newer = Json(env.Core.ListAudit(env.Admin, 1000, from: cutoff + 1)).EnumerateArray().ToList();
        Assert.NotEmpty(newer);
        Assert.All(newer, a => Assert.True(a.Long("at") > cutoff));
        Assert.Contains(newer, a => a.Text("action") == "settings.update");
        var older = Json(env.Core.ListAudit(env.Admin, 1000, to: cutoff)).EnumerateArray().ToList();
        Assert.NotEmpty(older);
        Assert.All(older, a => Assert.True(a.Long("at") <= cutoff));
        Assert.DoesNotContain(older, a => a.Text("action") == "settings.update");
        env.ThrowsCode(() => env.Core.ListAudit(env.Admin, 1000, from: 2, to: 1), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.ListAudit(env.Admin, 1000, from: -1), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.ListAudit(env.Admin, 1000, search: new string('x', 201)), "VALIDATION_ERROR");

        // teacher gets only own rows even when filters name the administrator or another action
        var teacher = f.TeacherAAuth;
        var own = Json(env.Core.ListAudit(teacher, 1000)).EnumerateArray().ToList();
        Assert.NotEmpty(own);
        Assert.All(own, a =>
        {
            Assert.Equal(teacher.Actor.Id, a.Text("actorId"));
            Assert.Equal("user", a.Text("actorType"));
            Assert.Equal("teacher", a.Text("actorRole"));
        });
        Assert.Contains(own, a => a.Text("action") == "command.send");
        Assert.DoesNotContain(own, a => a.Text("action") is ("user.create" or "settings.update" or "auth.login")
            && a.Text("actorId") == env.Admin.Actor.Id);
        var forgedActor = Json(env.Core.ListAudit(teacher, 1000, actorId: env.Admin.Actor.Id))
            .EnumerateArray().ToList();
        Assert.All(forgedActor, a => Assert.Equal(teacher.Actor.Id, a.Text("actorId")));
        Assert.DoesNotContain(forgedActor, a => a.Text("action") == "settings.update");
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, action: "user.create")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, targetType: "setting")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, result: "failure")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, search: "ghost")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, search: env.Admin.Actor.Id)).EnumerateArray());
        var ownLogin = Json(env.Core.ListAudit(teacher, 1000, actionPrefix: "auth.")).EnumerateArray().ToList();
        Assert.NotEmpty(ownLogin);
        Assert.All(ownLogin, a => Assert.Equal(teacher.Actor.Id, a.Text("actorId")));
        Assert.Empty(Json(env.Core.ListAudit(teacher, 1000, actionPrefix: "settings.,user.")).EnumerateArray());
        var ownPage = Json(env.Core.ListAudit(teacher, 1)).EnumerateArray().ToList();
        Assert.Single(ownPage);
        var ownNext = Json(env.Core.ListAudit(teacher, 1, beforeId: ownPage[0].Long("id"),
            actorId: env.Admin.Actor.Id)).EnumerateArray().ToList();
        Assert.All(ownNext, a => Assert.Equal(teacher.Actor.Id, a.Text("actorId")));
        Assert.True(ownNext[0].Long("id") < ownPage[0].Long("id"));

        // workstation and anonymous callers are refused
        env.ThrowsCode(() => env.Core.ListAudit(f.WsA1.Auth), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.ListAudit(null), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.ListAudit(env.Admin, 1000, actionPrefix: "%"), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.ListAudit(env.Admin, 1000,
            actionPrefix: string.Join(",", Enumerable.Repeat("user.", 13))), "VALIDATION_ERROR");
    }

    [Fact]
    public async Task RetentionAndBackup_RequireAdmin_WorkerRetentionStillWorks()
    {
        using var env = new CoreEnv();
        env.CreateUser("retention_teacher", "teacher");
        var teacher = env.LoginAuth("retention_teacher", CoreEnv.UserLogin);

        await env.ThrowsCodeAsync(() => env.Core.RunRetentionAsync(teacher), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.RunRetentionAsync(null), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.CreateBackup(teacher), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.CreateBackup(null), "AUTH_INVALID");

        var manual = Json(await env.Core.RunRetentionAsync(env.Admin));
        Assert.Equal(0, manual.GetProperty("retention").GetProperty("audit").GetInt32());
        var backup = Json(env.Core.CreateBackup(env.Admin));
        Assert.NotEmpty(backup.Text("file")!);
        Assert.True(File.Exists(backup.Text("path")));

        // maintenance worker uses the unauthenticated overload
        var workerResult = Json(await env.Core.RunRetentionAsync());
        Assert.True(workerResult.TryGetProperty("retention", out _));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "backup.create");
    }
}
