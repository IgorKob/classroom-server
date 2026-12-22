using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class CommandTests
{
    private static async Task<JsonElement> CreateAsync(CoreEnv env, AuthContext auth, object targets,
        string module = "maintenance", string action = "clean", string mode = "immediate", long ttlSeconds = 120,
        object? parameters = null, string? key = null, string? envelopeKey = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["module"] = module, ["action"] = action, ["mode"] = mode, ["ttlSeconds"] = ttlSeconds, ["targets"] = targets,
        };
        if (parameters is not null) body["parameters"] = parameters;
        if (key is not null) body["idempotencyKey"] = key;
        return Json(await env.Core.CreateCommandsAsync(auth, Json(body), envelopeKey));
    }

    private static JsonElement CommandOf(JsonElement batch, string workstationId) =>
        batch.GetProperty("commands").EnumerateArray().Single(c => c.Text("workstationId") == workstationId);

    private static JsonElement OnlyCommand(JsonElement batch) => Assert.Single(batch.GetProperty("commands").EnumerateArray());

    private static List<string> Transitions(CoreEnv env, string commandId) =>
        env.Column($"SELECT to_status FROM command_transitions WHERE command_id='{commandId}' ORDER BY id");

    private static async Task DetachAsync(CoreEnv env, ConnectedWorkstation ws) =>
        await env.Core.DetachConnectionAsync(ws.Connection.Connection);

    private static async Task<FakeConnection> ReconnectAsync(CoreEnv env, ConnectedWorkstation ws, bool hello = true)
    {
        var conn = new FakeConnection(ws.Auth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();
        if (hello) await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "test-1.0" });
        return conn;
    }

    private static async Task<JsonElement> StartLeasedAsync(ClassroomFixture f)
    {
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        return Json(await f.Core.CreateCommandsAsync(f.TeacherAAuth,
            Json(new { module = "maintenance", action = "clean", targets = new { workstationIds = new[] { f.WsA1.Id } }, ttlSeconds = 120 }), null));
    }

    [Fact]
    public async Task SingleImmediate_Online_FullLifecycle_DispatchesAcksProgressesAndCompletes()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.Clock.AdvanceSeconds(2);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var teacherConn = await env.ConnectUserAsync(f.TeacherAAuth);
        await env.Core.SendAsync(teacherConn, "subscribe", new { topics = new[] { "*" } });
        teacherConn.Clear();
        var now = env.Clock.Now;

        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } },
            parameters: new { b = "x", a = 1 });

        var batchId = batch.Text("id")!;
        Assert.Equal("command", batch.Text("kind"));
        Assert.Equal("immediate", batch.Text("mode"));
        Assert.Equal("running", batch.Text("status"));
        Assert.Equal("running", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(now, batch.Long("createdAt"));
        Assert.Equal(now + 120_000, batch.Long("expiresAt"));

        var cmd = OnlyCommand(batch);
        var cmdId = cmd.Text("id")!;
        Assert.Equal(f.WsA1.Id, cmd.Text("workstationId"));
        Assert.Equal("maintenance", cmd.Text("module"));
        Assert.Equal("clean", cmd.Text("action"));
        Assert.Equal("immediate", cmd.Text("mode"));
        Assert.Equal("dispatched", cmd.Text("status"));
        Assert.Equal(0, cmd.GetProperty("progress").GetInt32());
        Assert.Equal(1, cmd.GetProperty("attempt").GetInt32());
        Assert.Equal(JsonValueKind.Null, cmd.GetProperty("retryOf").ValueKind);
        Assert.Equal(now, cmd.Long("issuedAt"));
        Assert.Equal(now + 120_000, cmd.Long("expiresAt"));
        Assert.Equal("{\"a\":1,\"b\":\"x\"}", cmd.GetProperty("parameters").GetRawText());

        var dispatch = f.WsA1.Connection.Last("command.dispatch");
        Assert.Equal(cmdId, dispatch.CorrelationId);
        Assert.Equal(cmdId, dispatch.Payload.Text("commandId"));
        Assert.Equal(batchId, dispatch.Payload.Text("batchId"));
        Assert.Equal("immediate", dispatch.Payload.Text("mode"));
        Assert.Equal("maintenance", dispatch.Payload.Text("module"));
        Assert.Equal("clean", dispatch.Payload.Text("action"));
        Assert.Equal(1, dispatch.Payload.GetProperty("parameters").GetProperty("a").GetInt32());
        Assert.Equal(now, dispatch.Payload.Long("issuedAt"));
        Assert.Equal(now + 120_000, dispatch.Payload.Long("expiresAt"));
        Assert.Equal(1, dispatch.Payload.GetProperty("attempt").GetInt32());

        // the initiator gets live updates and a non-persisted status event, both delivered over the user connection
        var updated = teacherConn.OfType("command.updated").Last();
        Assert.Equal(cmdId, updated.Payload.GetProperty("command").Text("id"));
        Assert.Equal("dispatched", updated.Payload.GetProperty("command").Text("status"));
        Assert.Equal("running", updated.Payload.Text("batchStatus"));
        var statusEvent = teacherConn.OfType("event").Last(e => e.Payload.Text("type") == "command.status");
        Assert.Equal(cmdId, statusEvent.Payload.GetProperty("payload").Loose("commandId").GetString());
        Assert.Empty(env.Store.ListEvents(0, 500, "command.status")); // non-terminal status events are ephemeral

        // --- ack ---
        env.Clock.AdvanceSeconds(1);
        var ackEnv = await env.Core.SendAsync(f.WsA1.Connection, "command.ack", new { commandId = cmdId });
        var ack = f.WsA1.Connection.Last("command.acknowledged");
        Assert.Equal(ackEnv.Id, ack.ReplyTo);
        Assert.Equal(cmdId, ack.Payload.Text("commandId"));
        Assert.Equal("delivered", ack.Payload.Text("status"));
        var afterAck = env.Store.GetCommand(cmdId)!;
        Assert.Equal("delivered", afterAck.Status);
        Assert.Equal(env.Clock.Now, afterAck.DeliveredAt);
        Assert.Equal(env.Clock.Now, afterAck.AcknowledgedAt);
        Assert.Equal("delivered", teacherConn.OfType("command.updated").Last().Payload.GetProperty("command").Text("status"));
        Assert.Equal(["dispatched", "delivered"], Transitions(env, cmdId));

        // --- progress ---
        env.Clock.AdvanceSeconds(1);
        var progressEnv = await env.Core.SendAsync(f.WsA1.Connection, "command.progress", new { commandId = cmdId, progress = 40 });
        var progressAck = f.WsA1.Connection.Last("command.progress.ack");
        Assert.Equal(progressEnv.Id, progressAck.ReplyTo);
        Assert.Equal(40, progressAck.Payload.GetProperty("progress").GetInt32());
        var afterProgress = env.Store.GetCommand(cmdId)!;
        Assert.Equal("running", afterProgress.Status);
        Assert.Equal(40, afterProgress.Progress);
        Assert.Equal(env.Clock.Now, afterProgress.StartedAt);
        Assert.Equal(["dispatched", "delivered", "running"], Transitions(env, cmdId));
        var progressUpdated = teacherConn.OfType("command.updated").Last();
        Assert.Equal("running", progressUpdated.Payload.GetProperty("command").Text("status"));
        Assert.Equal(40, progressUpdated.Payload.GetProperty("command").GetProperty("progress").GetInt32());
        Assert.Equal("running", env.Store.GetBatch(batchId)!.Status);

        // --- result ---
        env.Clock.AdvanceSeconds(1);
        var resultEnv = await env.Core.SendAsync(f.WsA1.Connection, "command.result",
            new { commandId = cmdId, status = "succeeded", result = new { output = "ok", exitCode = 0 } });
        var resultAck = f.WsA1.Connection.Last("command.result.ack");
        Assert.Equal(resultEnv.Id, resultAck.ReplyTo);
        Assert.Equal("succeeded", resultAck.Payload.Text("status"));
        var final = env.Store.GetCommand(cmdId)!;
        Assert.Equal("succeeded", final.Status);
        Assert.Equal(100, final.Progress);
        Assert.Equal(env.Clock.Now, final.CompletedAt);
        Assert.Equal("{\"output\":\"ok\",\"exitCode\":0}", final.ResultJson);
        Assert.Null(final.ErrorCode);
        var finalBatch = env.Store.GetBatch(batchId)!;
        Assert.Equal("succeeded", finalBatch.Status);
        Assert.Equal(env.Clock.Now, finalBatch.CompletedAt);
        Assert.Equal(["dispatched", "delivered", "running", "succeeded"], Transitions(env, cmdId));

        var completed = env.Store.ListEvents(0, 500, "command.completed").Single(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal(f.RoomA, completed.ClassroomId);
        Assert.Equal("info", completed.Severity);
        var completedPayload = JsonDocument.Parse(completed.PayloadJson).RootElement;
        Assert.Equal(cmdId, completedPayload.Loose("commandId").GetString());
        Assert.Equal("result", completedPayload.Loose("eventSuffix").GetString());
        Assert.Equal("succeeded", completedPayload.Loose("status").GetString());
        var audit = env.Store.ListAudit(500).First(a => a.Action == "command.result" && a.TargetId == cmdId);
        Assert.Equal("success", audit.Result);

        var finalUpdated = teacherConn.OfType("command.updated").Last();
        Assert.Equal("succeeded", finalUpdated.Payload.GetProperty("command").Text("status"));
        Assert.Equal("succeeded", finalUpdated.Payload.Text("batchStatus"));
        Assert.Equal(env.Clock.Now, finalUpdated.Payload.GetProperty("batchCompletedAt").GetInt64());
        Assert.Contains(teacherConn.OfType("batch.updated"), e => e.Payload.Text("status") == "succeeded");

        var view = Json(env.Core.GetCommand(f.TeacherAAuth, cmdId));
        Assert.Equal("succeeded", view.Text("status"));
        Assert.Equal("ok", view.GetProperty("result").Text("output"));
        Assert.Equal("succeeded", Json(env.Core.GetBatch(f.TeacherAAuth, batchId)).Text("status"));
        Assert.Contains(Json(env.Core.ListCommands(f.TeacherAAuth, f.WsA1.Id, "succeeded", batchId)).EnumerateArray(), c => c.Text("id") == cmdId);
    }

    [Fact]
    public async Task AckProgressResult_AreIdempotent_Validated_AndRejectConflictingTerminalStates()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var ws = f.WsA1.Connection;
        var batch = await StartLeasedAsync(f);
        var cmdId = OnlyCommand(batch).Text("id")!;

        async Task Exec(string type, object payload)
        {
            await env.Core.SendAsync(ws, type, payload);
        }
        async Task ExpectError(string type, object payload, string code)
        {
            var before = ws.Count("error");
            await env.Core.SendAsync(ws, type, payload);
            Assert.Equal(before + 1, ws.Count("error"));
            Assert.Equal(code, ws.Last("error").Payload.Text("code"));
            ws.Clear();
        }

        // ack is idempotent and only recorded once
        await Exec("command.ack", new { commandId = cmdId });
        Assert.Equal("delivered", ws.Last("command.acknowledged").Payload.Text("status"));
        await Exec("command.ack", new { commandId = cmdId });
        Assert.Equal(2, ws.Count("command.acknowledged"));
        Assert.Equal("delivered", ws.Last("command.acknowledged").Payload.Text("status"));
        Assert.Equal(["dispatched", "delivered"], Transitions(env, cmdId));
        ws.Clear();

        // progress validation
        await ExpectError("command.progress", new { commandId = cmdId, progress = -1 }, "VALIDATION_ERROR");
        await ExpectError("command.progress", new { commandId = cmdId, progress = 101 }, "VALIDATION_ERROR");
        await ExpectError("command.progress", new { commandId = cmdId }, "VALIDATION_ERROR");
        await ExpectError("command.progress", new { commandId = cmdId, progress = "many" }, "VALIDATION_ERROR");
        await ExpectError("command.progress", new { commandId = "missing", progress = 10 }, "NOT_FOUND");
        Assert.Equal("delivered", env.Store.GetCommand(cmdId)!.Status);

        await Exec("command.progress", new { commandId = cmdId, progress = 0 });
        Assert.Equal("running", env.Store.GetCommand(cmdId)!.Status);
        Assert.Equal(0, env.Store.GetCommand(cmdId)!.Progress);
        Assert.Equal(["dispatched", "delivered", "running"], Transitions(env, cmdId));
        await Exec("command.progress", new { commandId = cmdId, progress = 55 });
        Assert.Equal(55, env.Store.GetCommand(cmdId)!.Progress);
        Assert.Equal(["dispatched", "delivered", "running"], Transitions(env, cmdId)); // running -> running adds no transition

        // result validation
        ws.Clear();
        await ExpectError("command.result", new { commandId = cmdId, status = "ok" }, "VALIDATION_ERROR");
        await ExpectError("command.result", new { commandId = cmdId }, "VALIDATION_ERROR");

        // first terminal result wins
        await Exec("command.result", new { commandId = cmdId, status = "succeeded", result = new { ok = true } });
        Assert.Equal("succeeded", ws.Last("command.result.ack").Payload.Text("status"));
        var completedAt = env.Store.GetCommand(cmdId)!.CompletedAt;
        ws.Clear();

        // duplicate of the same terminal status is acknowledged as a duplicate and changes nothing
        await Exec("command.result", new { commandId = cmdId, status = "succeeded", result = new { ok = false } });
        var duplicateAck = ws.Last("command.result.ack");
        Assert.True(duplicateAck.Payload.GetProperty("duplicate").GetBoolean());
        Assert.Equal("succeeded", duplicateAck.Payload.Text("status"));
        Assert.Equal(completedAt, env.Store.GetCommand(cmdId)!.CompletedAt);
        Assert.Equal("{\"ok\":true}", env.Store.GetCommand(cmdId)!.ResultJson); // original result kept

        // contradicting terminal status is a conflict
        await ExpectError("command.result", new { commandId = cmdId, status = "failed" }, "CONFLICT");
        Assert.Equal("succeeded", env.Store.GetCommand(cmdId)!.Status);

        // progress/unknown/ack after a terminal state are ignored (ack still answers); nothing changes
        await Exec("command.progress", new { commandId = cmdId, progress = 5 });
        Assert.Equal(100, env.Store.GetCommand(cmdId)!.Progress);
        Assert.Equal(0, ws.Count("command.progress.ack"));
        await Exec("command.unknown", new { commandId = cmdId });
        Assert.Equal("succeeded", env.Store.GetCommand(cmdId)!.Status);
        ws.Clear();
        await Exec("command.ack", new { commandId = cmdId });
        Assert.Equal("succeeded", ws.Last("command.acknowledged").Payload.Text("status"));
        Assert.Equal(["dispatched", "delivered", "running", "succeeded"], Transitions(env, cmdId));
    }

    [Fact]
    public async Task Immediate_OfflineTarget_FailsAtCreation_AndUpdatesBatch()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var teacherConn = await env.ConnectUserAsync(f.TeacherAAuth);
        await env.Core.SendAsync(teacherConn, "subscribe", new { topics = new[] { "*" } });
        teacherConn.Clear();
        var now = env.Clock.Now;

        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } });
        var batchId = batch.Text("id")!;
        Assert.Equal("failed", batch.Text("status"));
        var cmd = OnlyCommand(batch);
        Assert.Equal("failed", cmd.Text("status"));
        Assert.Equal("TARGET_OFFLINE", cmd.GetProperty("error").Text("code"));
        Assert.Equal(now, cmd.Long("completedAt"));
        Assert.Equal(JsonValueKind.Null, cmd.GetProperty("result").ValueKind);

        var stored = env.Store.GetCommand(cmd.Text("id")!)!;
        Assert.Equal("failed", stored.Status);
        Assert.Equal("TARGET_OFFLINE", stored.ErrorCode);
        Assert.Equal(now, stored.CompletedAt);
        Assert.Equal(0, f.WsA2.Connection.Count("command.dispatch")); // never dispatched
        Assert.Equal("failed", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(now, env.Store.GetBatch(batchId)!.CompletedAt);

        var batchUpdated = teacherConn.OfType("batch.updated").Last();
        Assert.Equal("failed", batchUpdated.Payload.Text("status"));
        Assert.Equal(now, batchUpdated.Payload.GetProperty("completedAt").GetInt64());
    }

    [Fact]
    public async Task Immediate_DispatchFailure_MustBeReportedAsDispatchFailed()
    {
        // Regression: ServerCore.SendAsync used to swallow transport exceptions, so this command stayed
        // "dispatched"/batch "running" forever instead of failing with DISPATCH_FAILED.
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var now = env.Clock.Now;
        f.WsA1.Connection.FailSends = true;

        var batch = await CreateAsync(env, env.Admin, new { workstationIds = new[] { f.WsA1.Id } }, ttlSeconds: 60);
        var cmdId = OnlyCommand(batch).Text("id")!;
        var stored = env.Store.GetCommand(cmdId)!;

        Assert.Equal("failed", stored.Status);
        Assert.Equal("DISPATCH_FAILED", stored.ErrorCode);
        Assert.Equal(now, stored.CompletedAt);
        Assert.Equal("failed", env.Store.GetBatch(batch.Text("id")!)!.Status);
        Assert.Contains("failed", Transitions(env, cmdId));
        Assert.Contains(env.Store.ListEvents(0, 500, "command.completed"), e => e.WorkstationId == f.WsA1.Id);
    }

    [Fact]
    public async Task Deferred_DispatchFailure_MustRequeue_AndRedispatchAfterReconnect()
    {
        // Regression for the same swallowed send exception: a deferred command must return to the queue.
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await DetachAsync(env, f.WsA1);
        var failing = new FakeConnection(f.WsA1.Auth);
        await env.Core.AttachConnectionAsync(failing.Connection);
        failing.Clear();
        failing.FailSends = true;

        var batch = await CreateAsync(env, env.Admin, new { workstationIds = new[] { f.WsA1.Id } }, mode: "deferred", ttlSeconds: 120);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;

        Assert.Equal("queued", env.Store.GetCommand(cmdId)!.Status);
        Assert.Equal("queued", env.Store.GetBatch(batchId)!.Status);
        Assert.Null(env.Store.GetCommand(cmdId)!.ErrorCode);
        Assert.Null(env.Store.GetCommand(cmdId)!.CompletedAt);

        // reconnect: the queued command is dispatched again and can complete normally
        await env.Core.DetachConnectionAsync(failing.Connection);
        var conn = await ReconnectAsync(env, f.WsA1);
        var dispatch = conn.OfType("command.dispatch").Single(d => d.Payload.Text("commandId") == cmdId);
        Assert.NotNull(dispatch);
        Assert.Equal("dispatched", env.Store.GetCommand(cmdId)!.Status);
        await env.Core.SendAsync(conn, "command.ack", new { commandId = cmdId });
        await env.Core.SendAsync(conn, "command.result", new { commandId = cmdId, status = "succeeded" });
        Assert.Equal("succeeded", env.Store.GetCommand(cmdId)!.Status);
        Assert.Equal("succeeded", env.Store.GetBatch(batchId)!.Status);
    }

    [Fact]
    public async Task Deferred_ToOfflineWorkstation_StaysQueued_ThenDispatchesOnReconnect()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await DetachAsync(env, f.WsA2);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var created = env.Clock.Now;

        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, mode: "deferred", ttlSeconds: 300);
        var batchId = batch.Text("id")!;
        var cmd = OnlyCommand(batch);
        var cmdId = cmd.Text("id")!;

        Assert.Equal("queued", batch.Text("status"));
        Assert.Equal("queued", cmd.Text("status"));
        Assert.Equal(JsonValueKind.Null, cmd.GetProperty("completedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, cmd.GetProperty("deliveredAt").ValueKind);
        Assert.Equal("deferred", cmd.Text("mode"));
        Assert.Equal(created, batch.Long("createdAt"));
        Assert.Equal(created + 300_000, batch.Long("expiresAt"));
        Assert.Equal(0, f.WsA2.Connection.Count("command.dispatch"));
        Assert.Equal("queued", env.Store.GetCommand(cmdId)!.Status);

        env.Clock.AdvanceSeconds(5);
        var conn = await ReconnectAsync(env, f.WsA2);

        var types = conn.Sent.Select(e => e.Type).ToList();
        Assert.Contains("ready", types);
        Assert.Contains("command.dispatch", types);
        Assert.True(types.IndexOf("ready") < types.IndexOf("command.dispatch"), "ready must precede queued dispatch");
        var dispatch = conn.Last("command.dispatch");
        Assert.Equal(cmdId, dispatch.Payload.Text("commandId"));
        Assert.Equal(batchId, dispatch.Payload.Text("batchId"));
        Assert.Equal("deferred", dispatch.Payload.Text("mode"));
        Assert.Equal(1, conn.Count("command.dispatch"));

        var dispatched = env.Store.GetCommand(cmdId)!;
        Assert.Equal("dispatched", dispatched.Status);
        Assert.Equal("running", env.Store.GetBatch(batchId)!.Status);

        await env.Core.SendAsync(conn, "command.ack", new { commandId = cmdId });
        await env.Core.SendAsync(conn, "command.progress", new { commandId = cmdId, progress = 60 });
        await env.Core.SendAsync(conn, "command.result", new { commandId = cmdId, status = "succeeded", result = new { done = true } });

        Assert.Equal("succeeded", env.Store.GetCommand(cmdId)!.Status);
        Assert.Equal("succeeded", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(env.Clock.Now, env.Store.GetBatch(batchId)!.CompletedAt);
        Assert.Equal(["dispatched", "delivered", "running", "succeeded"], Transitions(env, cmdId));
    }

    [Fact]
    public async Task Deferred_ForbiddenForInteractiveActions_PowerCanBeOptedIn()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var targets = new { workstationIds = new[] { f.WsA1.Id } };

        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "power", action: "shutdown", mode: "deferred"), "DEFERRED_NOT_ALLOWED");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "screenshot", action: "capture", mode: "deferred"), "DEFERRED_NOT_ALLOWED");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "system", action: "process.list", mode: "deferred"), "DEFERRED_NOT_ALLOWED");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "system", action: "screen.capture", mode: "deferred"), "DEFERRED_NOT_ALLOWED");

        // "power" module is never deferrable unless explicitly enabled
        var denied = await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "power", action: "lock", mode: "deferred"), "DEFERRED_NOT_ALLOWED");
        Assert.NotEmpty(denied.Message);
        // a different module/action is fine in deferred mode and is dispatched because the workstation is online
        var allowed = await CreateAsync(env, f.TeacherAAuth, targets, module: "maintenance", action: "update", mode: "deferred");
        Assert.Equal("deferred", OnlyCommand(allowed).Text("mode"));
        Assert.Equal("dispatched", OnlyCommand(allowed).Text("status"));

        var now = env.Clock.Now;
        var setting = Json(env.Core.UpdateSettingAsync(env.Admin, "command.power_deferral_allowed", Json(new { value = true })));
        Assert.Equal("command.power_deferral_allowed", setting.Text("key"));
        Assert.True(setting.GetProperty("value").GetBoolean());
        Assert.Equal(now, setting.Long("updatedAt"));

        await DetachAsync(env, f.WsA2);
        var power = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, module: "power", action: "shutdown", mode: "deferred");
        Assert.Equal("queued", OnlyCommand(power).Text("status"));
        Assert.Equal("power", OnlyCommand(power).Text("module"));
        // interactive actions stay forbidden even when power deferral is enabled
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targets, module: "screenshot", action: "capture", mode: "deferred"), "DEFERRED_NOT_ALLOWED");
    }

    [Fact]
    public async Task Restart_MarksInflightUnknown_AndReconnectReconcilesByQueryWithoutAutomaticRedelivery()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;
        var ws = f.WsA1.Connection;

        await env.Core.SendAsync(ws, "command.ack", new { commandId = cmdId });
        await env.Core.SendAsync(ws, "command.progress", new { commandId = cmdId, progress = 30 });
        Assert.Equal("running", env.Store.GetCommand(cmdId)!.Status);

        env.Restart(); // simulated crash: the running command was in flight

        var unknown = env.Store.GetCommand(cmdId)!;
        Assert.Equal("unknown", unknown.Status);
        Assert.Null(unknown.CompletedAt);
        Assert.Equal(30, unknown.Progress);
        var view = Json(env.Core.GetCommand(env.Admin, cmdId));
        Assert.Equal("unknown", view.Text("status"));
        // an outcome that could not be confirmed must be flagged, not silently treated as success/failure
        Assert.Equal("UNKNOWN_OUTCOME", view.GetProperty("error").Text("code"));

        var conn = await ReconnectAsync(env, f.WsA1);
        var query = conn.Last("command.query");
        Assert.Equal(cmdId, query.Payload.Text("commandId"));
        Assert.Equal(batchId, query.Payload.Text("batchId"));
        Assert.Equal(0, conn.Count("command.dispatch")); // never auto-replayed: reconciliation must be explicit
        Assert.Equal("unknown", env.Store.GetCommand(cmdId)!.Status);

        // the agent answers the reconciliation query with the real result
        await env.Core.SendAsync(conn, "command.result", new { commandId = cmdId, status = "succeeded", result = new { recovered = true } });
        Assert.Equal("succeeded", env.Store.GetCommand(cmdId)!.Status);
        Assert.Equal("succeeded", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(["dispatched", "delivered", "running", "unknown", "succeeded"], Transitions(env, cmdId));
        Assert.Equal(env.Clock.Now, env.Store.GetBatch(batchId)!.CompletedAt);
    }

    [Fact]
    public async Task Unknown_NotReconciled_ExpiresAsTimedOut_WithTimeoutUnknown_AndIsNotRetriedAutomatically()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } }, ttlSeconds: 60);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;
        var expiresAt = OnlyCommand(batch).Long("expiresAt");
        await env.Core.SendAsync(f.WsA1.Connection, "command.ack", new { commandId = cmdId });
        env.Restart();
        Assert.Equal("unknown", env.Store.GetCommand(cmdId)!.Status);

        env.Clock.Advance(60_000);
        await env.Core.SweepAsync();

        var expired = env.Store.GetCommand(cmdId)!;
        Assert.Equal("timed_out", expired.Status);
        Assert.Equal("TIMEOUT_UNKNOWN", expired.ErrorCode);
        Assert.Equal(expiresAt, expired.CompletedAt);
        Assert.Equal("timed_out", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(["dispatched", "delivered", "unknown", "timed_out"], Transitions(env, cmdId));
        var evt = env.Store.ListEvents(0, 500, "command.completed").Single(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal("TIMEOUT_UNKNOWN", JsonDocument.Parse(evt.PayloadJson).RootElement.Loose("errorCode").GetString());
        Assert.Equal(1, env.Store.ListBatches(100, null).Count); // no automatic retry batch was created

        // a late reconnect does not redeliver or reconcile an expired command
        var conn = await ReconnectAsync(env, f.WsA1);
        Assert.Equal(0, conn.Count("command.query"));
        Assert.Equal(0, conn.Count("command.dispatch"));
        Assert.Equal(1, env.Store.ListBatches(100, null).Count);
    }

    [Fact]
    public async Task QueuedCommand_ExpiresWithoutDispatch_OnSweep()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await DetachAsync(env, f.WsA2);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, mode: "deferred", ttlSeconds: 10);
        var batchId = batch.Text("id")!;
        var cmd = OnlyCommand(batch);
        var cmdId = cmd.Text("id")!;

        env.Clock.AdvanceSeconds(9);
        await env.Core.SweepAsync();
        Assert.Equal("queued", env.Store.GetCommand(cmdId)!.Status);

        env.Clock.AdvanceSeconds(1);
        await env.Core.SweepAsync();

        var expired = env.Store.GetCommand(cmdId)!;
        Assert.Equal("expired", expired.Status);
        Assert.Equal("EXPIRED", expired.ErrorCode);
        Assert.Equal(cmd.Long("expiresAt"), expired.CompletedAt);
        Assert.Null(expired.DeliveredAt);
        Assert.Equal("expired", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(cmd.Long("expiresAt"), env.Store.GetBatch(batchId)!.CompletedAt);
        Assert.Contains("expired", Transitions(env, cmdId));
        var evt = env.Store.ListEvents(0, 500, "command.completed").Single(e => e.WorkstationId == f.WsA2.Id);
        Assert.Equal("EXPIRED", JsonDocument.Parse(evt.PayloadJson).RootElement.Loose("errorCode").GetString());

        var conn = await ReconnectAsync(env, f.WsA2);
        Assert.Equal(0, conn.Count("command.dispatch"));
        Assert.Equal(0, conn.Count("command.query"));

        // sweeping again is a no-op
        env.Clock.AdvanceSeconds(5);
        await env.Core.SweepAsync();
        Assert.Equal("expired", env.Store.GetCommand(cmdId)!.Status);
        Assert.Single(env.Store.ListEvents(0, 500, "command.completed").Where(e => e.WorkstationId == f.WsA2.Id));
    }

    [Fact]
    public async Task DispatchedCommand_ExpiresAsTimedOut_AndGroupBatchBecomesPartial()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await CreateAsync(env, f.TeacherAAuth, new { classroomIds = new[] { f.RoomA } }, ttlSeconds: 30);
        var batchId = batch.Text("id")!;
        var healthy = CommandOf(batch, f.WsA1.Id);
        var stalled = CommandOf(batch, f.WsA2.Id);
        var expiresAt = stalled.Long("expiresAt");

        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = healthy.Text("id")!, status = "succeeded" });
        Assert.Equal("running", env.Store.GetBatch(batchId)!.Status);
        Assert.Null(env.Store.GetBatch(batchId)!.CompletedAt);

        env.Clock.AdvanceSeconds(29);
        await env.Core.SweepAsync();
        Assert.Equal("dispatched", env.Store.GetCommand(stalled.Text("id")!)!.Status);

        env.Clock.AdvanceSeconds(1);
        await env.Core.SweepAsync();

        var timedOut = env.Store.GetCommand(stalled.Text("id")!)!;
        Assert.Equal("timed_out", timedOut.Status);
        Assert.Equal("TIMEOUT", timedOut.ErrorCode);
        Assert.Equal(expiresAt, timedOut.CompletedAt);
        var finalBatch = env.Store.GetBatch(batchId)!;
        Assert.Equal("partial", finalBatch.Status);
        Assert.Equal(expiresAt, finalBatch.CompletedAt);
        Assert.Equal(["dispatched", "timed_out"], Transitions(env, stalled.Text("id")!));
        Assert.Contains(env.Store.ListEvents(0, 500, "command.completed"), e => e.WorkstationId == f.WsA2.Id);
    }

    [Fact]
    public async Task Cancel_QueuedCommand_CancelsImmediately_AndIsNeverDispatchedAfterReconnect()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await DetachAsync(env, f.WsA2);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, mode: "deferred", ttlSeconds: 300);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;
        var now = env.Clock.Now;

        var cancelled = Json(await env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId));
        Assert.Equal("cancelled", cancelled.Text("status"));
        Assert.Equal(now, cancelled.Long("completedAt"));
        Assert.False(cancelled.GetProperty("cancelRequested").GetBoolean());
        var stored = env.Store.GetCommand(cmdId)!;
        Assert.Equal("cancelled", stored.Status);
        Assert.Equal(now, stored.CompletedAt);
        Assert.False(stored.CancelRequested);
        Assert.Equal("cancelled", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(now, env.Store.GetBatch(batchId)!.CompletedAt);
        Assert.Equal(["cancelled"], Transitions(env, cmdId)); // never dispatched, so the only recorded transition is the cancel
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "command.cancel" && a.TargetId == cmdId);
        var evt = env.Store.ListEvents(0, 500, "command.completed").Single(e => e.WorkstationId == f.WsA2.Id);
        Assert.Equal("cancelled", JsonDocument.Parse(evt.PayloadJson).RootElement.Loose("eventSuffix").GetString());

        // queued cancel never talks to the (offline) agent and a later reconnect has nothing to do
        var conn = await ReconnectAsync(env, f.WsA2);
        Assert.Equal(0, conn.Count("command.dispatch"));
        Assert.Equal(0, conn.Count("command.query"));

        // a late result for an already cancelled command is a conflict
        await env.Core.SendAsync(conn, "command.result", new { commandId = cmdId, status = "succeeded" });
        Assert.Equal("CONFLICT", conn.ErrorCode());
        Assert.Equal("cancelled", env.Store.GetCommand(cmdId)!.Status);
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId), "CONFLICT");
    }

    [Fact]
    public async Task Cancel_DispatchedCommand_RequestsCancellation_ClientReject_ThenCancelledResult()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var teacherConn = await env.ConnectUserAsync(f.TeacherAAuth);
        await env.Core.SendAsync(teacherConn, "subscribe", new { topics = new[] { "*" } });
        teacherConn.Clear();
        var batch = await StartLeasedAsync(f);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;
        var ws = f.WsA1.Connection;
        ws.Clear();

        var requested = Json(await env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId));
        Assert.Equal("dispatched", requested.Text("status"));
        Assert.True(requested.GetProperty("cancelRequested").GetBoolean());
        var cancelMsg = ws.Last("command.cancel");
        Assert.Equal(cmdId, cancelMsg.Payload.Text("commandId"));
        Assert.Equal(batchId, cancelMsg.Payload.Text("batchId"));
        Assert.Equal(cmdId, cancelMsg.CorrelationId);
        Assert.True(env.Store.GetCommand(cmdId)!.CancelRequested);
        Assert.Empty(env.Store.ListEvents(0, 500, "command.cancel.requested")); // ephemeral
        Assert.Contains(teacherConn.OfType("event"), e => e.Payload.Text("type") == "command.cancel.requested");

        // a repeated cancel request is idempotent and does not re-send the frame
        var repeated = Json(await env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId));
        Assert.True(repeated.GetProperty("cancelRequested").GetBoolean());
        Assert.Equal(1, ws.Count("command.cancel"));

        // the agent refuses to cancel
        await env.Core.SendAsync(ws, "command.cancel.reject", new { commandId = cmdId, reason = "busy" });
        Assert.False(env.Store.GetCommand(cmdId)!.CancelRequested);
        Assert.Equal("dispatched", env.Store.GetCommand(cmdId)!.Status);
        Assert.Empty(env.Store.ListEvents(0, 500, "command.cancel.rejected")); // ephemeral
        var rejectedEvent = teacherConn.OfType("event").Last(e => e.Payload.Text("type") == "command.cancel.rejected");
        Assert.Equal("busy", rejectedEvent.Payload.GetProperty("payload").Loose("reason").GetString());
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "command.cancel" && a.Result == "requested");

        // cancelling again re-sends the request, and the agent then confirms by reporting "cancelled"
        var again = Json(await env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId));
        Assert.True(again.GetProperty("cancelRequested").GetBoolean());
        Assert.Equal(2, ws.Count("command.cancel"));
        await env.Core.SendAsync(ws, "command.result", new { commandId = cmdId, status = "cancelled" });

        var cancelled = env.Store.GetCommand(cmdId)!;
        Assert.Equal("cancelled", cancelled.Status);
        Assert.False(cancelled.CancelRequested);
        Assert.Null(cancelled.ErrorCode);
        Assert.Equal(env.Clock.Now, cancelled.CompletedAt);
        Assert.Equal("cancelled", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(["dispatched", "cancelled"], Transitions(env, cmdId));
        var updated = teacherConn.OfType("command.updated").Last();
        Assert.Equal("cancelled", updated.Payload.GetProperty("command").Text("status"));
        Assert.Equal("cancelled", updated.Payload.Text("batchStatus"));
    }

    [Fact]
    public async Task Cancel_RequiresInitiatorOrAdmin_OfflineTargetIsReported_AndTerminalIsConflict()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var cmdId = OnlyCommand(batch).Text("id")!;

        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(f.TeacherBAuth, cmdId), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(teacherC, cmdId), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(null, cmdId), "AUTH_INVALID");
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(f.TeacherAAuth, "missing-command"), "NOT_FOUND");
        Assert.False(env.Store.GetCommand(cmdId)!.CancelRequested);

        // the agent disappears before the cancel can be delivered
        await DetachAsync(env, f.WsA1);
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId), "TARGET_OFFLINE");
        Assert.Equal("dispatched", env.Store.GetCommand(cmdId)!.Status);
        Assert.False(env.Store.GetCommand(cmdId)!.CancelRequested);

        // reconnect reconciles by query; the command completes normally, after which cancel is a conflict
        var conn = await ReconnectAsync(env, f.WsA1);
        Assert.Equal(1, conn.Count("command.query"));
        await env.Core.SendAsync(conn, "command.result", new { commandId = cmdId, status = "succeeded" });
        await env.ThrowsCodeAsync(() => env.Core.CancelCommandAsync(f.TeacherAAuth, cmdId), "CONFLICT");

        // an admin can cancel someone else's queued command
        await DetachAsync(env, f.WsA2);
        var queued = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, mode: "deferred");
        var queuedId = OnlyCommand(queued).Text("id")!;
        var adminCancelled = Json(await env.Core.CancelCommandAsync(env.Admin, queuedId));
        Assert.Equal("cancelled", adminCancelled.Text("status"));
        Assert.Equal("cancelled", env.Store.GetBatch(queued.Text("id")!)!.Status);
    }

    [Fact]
    public async Task CancelBatch_CancelsQueued_RequestsDispatched_AndCollectsOfflineErrors()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        await DetachAsync(env, f.WsA2);

        var first = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id, f.WsA2.Id } }, mode: "deferred");
        var firstBatchId = first.Text("id")!;
        var firstOnline = CommandOf(first, f.WsA1.Id);
        var firstOffline = CommandOf(first, f.WsA2.Id);
        f.WsA1.Connection.Clear();

        var result1 = Json(await env.Core.CancelBatchAsync(f.TeacherAAuth, firstBatchId));
        Assert.Equal(firstBatchId, result1.Text("batchId"));
        Assert.Equal(2, result1.GetProperty("cancelled").GetInt32());
        Assert.Empty(result1.GetProperty("errors").EnumerateArray());
        Assert.True(env.Store.GetCommand(firstOnline.Text("id")!)!.CancelRequested);
        Assert.Equal("dispatched", env.Store.GetCommand(firstOnline.Text("id")!)!.Status);
        Assert.Equal("cancelled", env.Store.GetCommand(firstOffline.Text("id")!)!.Status);
        Assert.Equal(1, f.WsA1.Connection.Count("command.cancel"));
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = firstOnline.Text("id")!, status = "cancelled" });
        Assert.Equal("cancelled", env.Store.GetBatch(firstBatchId)!.Status);

        // second batch: the dispatched workstation goes offline before cancelBatch -> one error, one cancellation
        f.WsA1.Connection.Clear();
        var second = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id, f.WsA2.Id } }, mode: "deferred");
        var secondBatchId = second.Text("id")!;
        var secondOnline = CommandOf(second, f.WsA1.Id);
        var secondOffline = CommandOf(second, f.WsA2.Id);
        await DetachAsync(env, f.WsA1);

        var result2 = Json(await env.Core.CancelBatchAsync(f.TeacherAAuth, secondBatchId));
        Assert.Equal(1, result2.GetProperty("cancelled").GetInt32());
        var error = Assert.Single(result2.GetProperty("errors").EnumerateArray());
        Assert.Equal(secondOnline.Text("id"), error.Text("commandId"));
        Assert.Equal("TARGET_OFFLINE", error.Text("code"));
        Assert.False(string.IsNullOrWhiteSpace(error.Text("message")));
        Assert.Equal("dispatched", env.Store.GetCommand(secondOnline.Text("id")!)!.Status);
        Assert.False(env.Store.GetCommand(secondOnline.Text("id")!)!.CancelRequested);
        Assert.Equal("cancelled", env.Store.GetCommand(secondOffline.Text("id")!)!.Status);

        await env.ThrowsCodeAsync(() => env.Core.CancelBatchAsync(f.TeacherBAuth, secondBatchId), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.CancelBatchAsync(f.TeacherAAuth, "missing-batch"), "NOT_FOUND");
    }

    [Fact]
    public async Task Retry_FailedCommand_CreatesNewAttempt_WithRetryOfAndAttemptMetadata()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        await DetachAsync(env, f.WsA2);
        var failed = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA2.Id } }, ttlSeconds: 60);
        var oldBatchId = failed.Text("id")!;
        var oldCmdId = OnlyCommand(failed).Text("id")!;
        Assert.Equal("failed", env.Store.GetBatch(oldBatchId)!.Status);

        var conn = await ReconnectAsync(env, f.WsA2);
        var retried = Json(await env.Core.RetryBatchAsync(f.TeacherAAuth, oldBatchId, Json(new { }), null));

        var newBatchId = retried.Text("id")!;
        Assert.NotEqual(oldBatchId, newBatchId);
        Assert.Equal("immediate", retried.Text("mode"));
        Assert.Equal("running", retried.Text("status"));
        var retriedCmd = OnlyCommand(retried);
        Assert.NotEqual(oldCmdId, retriedCmd.Text("id"));
        Assert.Equal(oldCmdId, retriedCmd.Text("retryOf"));
        Assert.Equal(2, retriedCmd.GetProperty("attempt").GetInt32());
        Assert.Equal("dispatched", retriedCmd.Text("status"));
        Assert.Equal(f.WsA2.Id, retriedCmd.Text("workstationId"));
        Assert.Equal("maintenance", retriedCmd.Text("module"));
        Assert.Equal("clean", retriedCmd.Text("action"));
        Assert.Equal(oldBatchId, env.Store.GetCommand(oldCmdId)!.BatchId);
        Assert.Equal(1, env.Store.GetCommand(oldCmdId)!.Attempt);

        var dispatch = conn.Last("command.dispatch");
        Assert.Equal(retriedCmd.Text("id"), dispatch.Payload.Text("commandId"));
        Assert.Equal(oldCmdId, dispatch.Payload.Text("retryOf"));
        Assert.Equal(2, dispatch.Payload.GetProperty("attempt").GetInt32());

        await env.Core.SendAsync(conn, "command.ack", new { commandId = retriedCmd.Text("id")! });
        await env.Core.SendAsync(conn, "command.result", new { commandId = retriedCmd.Text("id")!, status = "succeeded" });
        Assert.Equal("succeeded", env.Store.GetBatch(newBatchId)!.Status);
        Assert.Equal("failed", env.Store.GetBatch(oldBatchId)!.Status);
        Assert.Equal("succeeded", Json(env.Core.GetCommand(f.TeacherAAuth, retriedCmd.Text("id")!)).Text("status"));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "command.retry");
        Assert.Equal(newBatchId, audit.TargetId);
        Assert.Contains(oldBatchId, audit.DetailsJson);
        Assert.Equal(2, env.Store.ListBatches(100, null).Count);
    }

    [Fact]
    public async Task Retry_DispatchEnvelope_MustCarryRetryOfAndAttempt()
    {
        // Regression: retry metadata was written only after CreateCommandsAsync had already dispatched,
        // so the agent received attempt=1/retryOf=null while the database said attempt=2/retryOf=source.
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var oldBatchId = batch.Text("id")!;
        var oldCmdId = OnlyCommand(batch).Text("id")!;
        var ws = f.WsA1.Connection;
        await env.Core.SendAsync(ws, "command.ack", new { commandId = oldCmdId });
        await env.Core.SendAsync(ws, "command.result", new { commandId = oldCmdId, status = "failed", errorCode = "E_TEST" });
        ws.Clear();

        var retried = Json(await env.Core.RetryBatchAsync(f.TeacherAAuth, oldBatchId, Json(new { }), null));
        var newCmdId = OnlyCommand(retried).Text("id")!;
        var dispatch = ws.OfType("command.dispatch").Last();
        Assert.Equal(newCmdId, dispatch.Payload.Text("commandId"));
        Assert.Equal(oldCmdId, dispatch.Payload.Text("retryOf"));
        Assert.Equal(2, dispatch.Payload.GetProperty("attempt").GetInt32());
    }

    [Fact]
    public async Task Retry_Selection_IsScopedToFailedCommands_AndRespectsIdempotencyAndPermissions()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        await DetachAsync(env, f.WsA2);
        var batch = await CreateAsync(env, f.TeacherAAuth, new { classroomIds = new[] { f.RoomA } }, ttlSeconds: 120);
        var batchId = batch.Text("id")!;
        var online = CommandOf(batch, f.WsA1.Id);
        var offline = CommandOf(batch, f.WsA2.Id);
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = online.Text("id")!, status = "succeeded" });
        Assert.Equal("partial", env.Store.GetBatch(batchId)!.Status);

        // default retry picks only the failed target; the succeeded one is never re-sent
        var retried = Json(await env.Core.RetryBatchAsync(f.TeacherAAuth, batchId, Json(new { }), null));
        var retriedCmd = OnlyCommand(retried);
        Assert.Equal(f.WsA2.Id, retriedCmd.Text("workstationId"));
        Assert.Equal(offline.Text("id"), retriedCmd.Text("retryOf"));
        Assert.Equal(2, retriedCmd.GetProperty("attempt").GetInt32());
        Assert.Equal("failed", retried.Text("status")); // target is still offline -> immediate failure
        Assert.Equal("TARGET_OFFLINE", retriedCmd.GetProperty("error").Text("code"));

        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherAAuth, batchId, Json(new { commandIds = new[] { online.Text("id") } }), null), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherAAuth, batchId, Json(new { commandIds = new[] { "nope" } }), null), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherAAuth, "missing-batch", Json(new { }), null), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherBAuth, batchId, Json(new { }), null), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(teacherC, batchId, Json(new { }), null), "FORBIDDEN");

        // retrying a succeeded batch is not possible
        var succeeded = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } }, ttlSeconds: 60);
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = OnlyCommand(succeeded).Text("id")!, status = "succeeded" });
        await env.ThrowsCodeAsync(() => env.Core.RetryBatchAsync(f.TeacherAAuth, succeeded.Text("id")!, Json(new { }), null), "NO_RETRYABLE_COMMANDS");

        // an explicit retry idempotency key makes repeated retries return the same new batch
        var batchesBefore = env.Store.ListBatches(100, null).Count;
        var keyed = Json(await env.Core.RetryBatchAsync(f.TeacherAAuth, batchId, Json(new { idempotencyKey = "retry-key-1" }), null));
        var keyedAgain = Json(await env.Core.RetryBatchAsync(f.TeacherAAuth, batchId, Json(new { idempotencyKey = "retry-key-1" }), null));
        Assert.Equal(keyed.Text("id"), keyedAgain.Text("id"));
        Assert.Equal(batchesBefore + 1, env.Store.ListBatches(100, null).Count);

        // an admin may retry somebody else's batch
        var byAdmin = Json(await env.Core.RetryBatchAsync(env.Admin, batchId, Json(new { }), null));
        Assert.NotEqual(keyed.Text("id"), byAdmin.Text("id"));
        Assert.Equal(offline.Text("id"), OnlyCommand(byAdmin).Text("retryOf"));
    }

    [Fact]
    public async Task Group_ClassroomTargets_ResolveOnlyEligibleWorkstations_AndBatchStatusReflectsOutcomes()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var offlineKey = env.CreateRegistrationKey(f.RoomA).Key;
        var offline = env.Enroll("A-03", offlineKey); // active through key, but never connected
        var offlineId = offline.Id;

        var batch = await CreateAsync(env, f.TeacherAAuth, new { classroomIds = new[] { f.RoomA } }, ttlSeconds: 120);
        var batchId = batch.Text("id")!;
        Assert.Equal(3, batch.GetProperty("commands").GetArrayLength());
        var resolved = batch.GetProperty("targets").Loose("resolvedWorkstationIds").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x).ToList();
        Assert.Equal(new[] { f.WsA1.Id, f.WsA2.Id, offlineId }.OrderBy(x => x), resolved);
        Assert.Equal(new[] { f.RoomA }, batch.GetProperty("targets").Loose("requestedClassroomIds").EnumerateArray().Select(x => x.GetString()!));
        Assert.DoesNotContain(batch.GetProperty("commands").EnumerateArray(), c => c.Text("workstationId") == f.WsB1.Id);

        var c1 = CommandOf(batch, f.WsA1.Id);
        var c2 = CommandOf(batch, f.WsA2.Id);
        var c3 = CommandOf(batch, offlineId);
        Assert.Equal("dispatched", c1.Text("status"));
        Assert.Equal("dispatched", c2.Text("status"));
        Assert.Equal("failed", c3.Text("status"));
        Assert.Equal("TARGET_OFFLINE", c3.GetProperty("error").Text("code"));
        Assert.Equal("running", batch.Text("status"));

        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = c1.Text("id")!, status = "succeeded" });
        await env.Core.SendAsync(f.WsA2.Connection, "command.result", new { commandId = c2.Text("id")!, status = "failed", errorCode = "E_DENIED" });
        var partial = env.Store.GetBatch(batchId)!;
        Assert.Equal("partial", partial.Status);
        Assert.NotNull(partial.CompletedAt);
        Assert.Equal("succeeded", env.Store.GetCommand(c1.Text("id")!)!.Status);
        Assert.Equal("failed", env.Store.GetCommand(c2.Text("id")!)!.Status);
        Assert.Equal("E_DENIED", env.Store.GetCommand(c2.Text("id")!)!.ErrorCode);

        // explicit workstationIds + classroomIds are de-duplicated into a single command per workstation
        var dedup = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id }, classroomIds = new[] { f.RoomA } });
        Assert.Equal(3, dedup.GetProperty("commands").GetArrayLength());
        Assert.Equal(3, dedup.GetProperty("targets").Loose("resolvedWorkstationIds").GetArrayLength());

        // allAllowed for a teacher is restricted to assigned classrooms, for an admin it covers everything
        var teacherAll = await CreateAsync(env, f.TeacherAAuth, new { allAllowed = true });
        Assert.Equal(new[] { f.WsA1.Id, f.WsA2.Id, offlineId }.OrderBy(x => x), teacherAll.GetProperty("commands").EnumerateArray().Select(c => c.Text("workstationId")!).OrderBy(x => x));
        Assert.True(teacherAll.GetProperty("targets").Loose("allAllowed").GetBoolean());

        await f.AcquireLeaseAsync(f.TeacherBAuth, f.RoomB, 3600);
        var teacherBAll = await CreateAsync(env, f.TeacherBAuth, new { allAllowed = true });
        Assert.Equal(new[] { f.WsB1.Id }, teacherBAll.GetProperty("commands").EnumerateArray().Select(c => c.Text("workstationId")!));
        var adminAll = await CreateAsync(env, env.Admin, new { allAllowed = true });
        Assert.Equal(4, adminAll.GetProperty("commands").GetArrayLength());

        // a fully successful online group ends as succeeded
        var ok = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id, f.WsA2.Id } }, ttlSeconds: 60);
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = CommandOf(ok, f.WsA1.Id).Text("id")!, status = "succeeded" });
        await env.Core.SendAsync(f.WsA2.Connection, "command.result", new { commandId = CommandOf(ok, f.WsA2.Id).Text("id")!, status = "succeeded" });
        var okStored = env.Store.GetBatch(ok.Text("id")!)!;
        Assert.Equal("succeeded", okStored.Status);
        Assert.Equal(env.Clock.Now, okStored.CompletedAt);
    }

    [Fact]
    public async Task Targeting_LeaseAndScopeRules()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var targetsA1 = new { workstationIds = new[] { f.WsA1.Id } };

        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1), "LEASE_REQUIRED");

        // read-only actions are allowed without a lease
        var readOnly = await CreateAsync(env, f.TeacherAAuth, targetsA1, module: "system", action: "status");
        Assert.Equal("dispatched", OnlyCommand(readOnly).Text("status"));
        var readOnly2 = await CreateAsync(env, f.TeacherAAuth, targetsA1, module: "inventory", action: "inventory.get");
        Assert.Equal("dispatched", OnlyCommand(readOnly2).Text("status"));
        var readOnly3 = await CreateAsync(env, f.TeacherAAuth, targetsA1, module: "files", action: "files.list");
        Assert.Equal("dispatched", OnlyCommand(readOnly3).Text("status"));

        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsB1.Id } }), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, new { classroomIds = new[] { f.RoomB } }), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { "missing-ws" } }), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, new { classroomIds = new[] { "missing-room" } }), "NOT_FOUND");

        // admin needs no lease and may target any classroom
        var byAdmin = await CreateAsync(env, env.Admin, new { workstationIds = new[] { f.WsB1.Id } }, ttlSeconds: 60);
        Assert.Equal("dispatched", OnlyCommand(byAdmin).Text("status"));
        Assert.Equal(f.WsB1.Id, OnlyCommand(byAdmin).Text("workstationId"));
    }

    [Fact]
    public async Task CommandValidation_TargetsAndPayloads()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var targetsA1 = new { workstationIds = new[] { f.WsA1.Id } };

        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, module: "bad module"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, action: "bad/action"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, mode: "eventually"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, ttlSeconds: 0), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, ttlSeconds: 2_592_001), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, parameters: new[] { 1, 2 }), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, "not-an-object"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, new { }), "NO_TARGETS");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, new { }), "NO_TARGETS");
        await env.ThrowsCodeAsync(() => CreateAsync(env, f.TeacherAAuth, targetsA1, key: new string('k', 129)), "VALIDATION_ERROR");
        Assert.Empty(env.Store.ListBatches(100, null));

        // a pending workstation produces a failed TARGET_INACTIVE command even for an admin
        var pending = env.Enroll("pending-in-a", classroomId: f.RoomA);
        var pendingBatch = await CreateAsync(env, env.Admin, new { workstationIds = new[] { pending.Id } }, ttlSeconds: 60);
        Assert.Equal("failed", pendingBatch.Text("status"));
        var pendingCmd = OnlyCommand(pendingBatch);
        Assert.Equal("TARGET_INACTIVE", pendingCmd.GetProperty("error").Text("code"));

        // a disabled workstation produces TARGET_DISABLED
        await env.Core.UpdateWorkstationAsync(env.Admin, f.WsA2.Id, Json(new { adminStatus = "disabled" }));
        var disabledBatch = await CreateAsync(env, env.Admin, new { workstationIds = new[] { f.WsA2.Id } }, ttlSeconds: 60);
        var disabledCmd = OnlyCommand(disabledBatch);
        Assert.Equal("failed", disabledCmd.Text("status"));
        Assert.Equal("TARGET_DISABLED", disabledCmd.GetProperty("error").Text("code"));
        Assert.Equal(2, env.Store.ListBatches(100, null).Count);
    }

    [Fact]
    public async Task ModuleAvailability_IsCheckedAgainstReportedModules()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-modules", modules: new object[]
        {
            new { module = "power", version = "1.0", capabilities = new[] { "shutdown" } },
        });
        await env.Core.SendAsync(ws.Connection, "client.hello", new { clientVersion = "test", modules = new object[]
        {
            new { module = "power", version = "1.0", capabilities = new[] { "shutdown" } },
        } });

        var targets = new { workstationIds = new[] { ws.Id } };
        var ok = await CreateAsync(env, env.Admin, targets, module: "power", action: "lock");
        Assert.Equal("dispatched", OnlyCommand(ok).Text("status"));
        var unavailable = await CreateAsync(env, env.Admin, targets, module: "maintenance", action: "clean");
        Assert.Equal("failed", OnlyCommand(unavailable).Text("status"));
        Assert.Equal("MODULE_UNAVAILABLE", OnlyCommand(unavailable).GetProperty("error").Text("code"));
        Assert.Contains("maintenance", OnlyCommand(unavailable).GetProperty("error").Text("message"));
        // module names are matched exactly
        var wrongCase = await CreateAsync(env, env.Admin, targets, module: "Power", action: "lock");
        Assert.Equal("MODULE_UNAVAILABLE", OnlyCommand(wrongCase).GetProperty("error").Text("code"));
        // deferred commands run the same module check (and are not queued if the module is missing)
        var deferred = await CreateAsync(env, env.Admin, targets, module: "maintenance", action: "clean", mode: "deferred");
        Assert.Equal("failed", OnlyCommand(deferred).Text("status"));
        Assert.Equal("MODULE_UNAVAILABLE", OnlyCommand(deferred).GetProperty("error").Text("code"));
    }

    [Fact]
    public async Task ListAndGet_RespectVisibility_AndFilters()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;

        // the other classroom's teacher sees nothing; a same-classroom teacher can read, but does not own the batch
        env.ThrowsCode(() => env.Core.GetBatch(f.TeacherBAuth, batchId), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.GetCommand(f.TeacherBAuth, cmdId), "FORBIDDEN");
        Assert.Empty(Json(env.Core.ListCommands(f.TeacherBAuth, f.WsA1.Id, null, null)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListBatches(f.TeacherBAuth)).EnumerateArray());
        Assert.Equal(batchId, Json(env.Core.GetBatch(teacherC, batchId)).Text("id"));
        Assert.Equal(cmdId, Json(env.Core.GetCommand(teacherC, cmdId)).Text("id"));
        Assert.Single(Json(env.Core.ListCommands(teacherC, f.WsA1.Id, null, null)).EnumerateArray());
        Assert.Single(Json(env.Core.ListCommands(teacherC, null, null, batchId)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListCommands(teacherC, null, null, null)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListBatches(teacherC)).EnumerateArray());

        // the initiator and the admin see their batch
        Assert.Equal(batchId, Json(env.Core.GetBatch(f.TeacherAAuth, batchId)).Text("id"));
        Assert.Single(Json(env.Core.ListBatches(f.TeacherAAuth)).EnumerateArray());
        Assert.Single(Json(env.Core.ListBatches(env.Admin)).EnumerateArray());
        Assert.Single(Json(env.Core.ListCommands(env.Admin, null, null, null)).EnumerateArray());

        // filters
        Assert.Single(Json(env.Core.ListCommands(env.Admin, f.WsA1.Id, "dispatched", batchId)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListCommands(env.Admin, f.WsA1.Id, "succeeded", batchId)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListCommands(env.Admin, f.WsA2.Id, null, null)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListCommands(f.TeacherAAuth, null, "succeeded", null)).EnumerateArray());
        Assert.Single(Json(env.Core.ListCommands(f.TeacherAAuth, f.WsA1.Id, "dispatched", null)).EnumerateArray());

        env.ThrowsCode(() => env.Core.GetBatch(f.TeacherAAuth, "missing-batch"), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.GetCommand(f.TeacherAAuth, "missing-command"), "NOT_FOUND");
    }

    [Fact]
    public async Task IdempotencyKey_ReusesTheSameBatch_PerInitiator_WithBodyAndEnvelopeFallbacks()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        await f.AcquireLeaseAsync(f.TeacherBAuth, f.RoomB, 3600);
        var targetsA1 = new { workstationIds = new[] { f.WsA1.Id } };
        var now = env.Clock.Now;

        var first = await CreateAsync(env, f.TeacherAAuth, targetsA1, key: "k-1");
        var firstId = first.Text("id")!;
        Assert.Equal("k-1", first.Text("idempotencyKey"));
        Assert.Equal(1, f.WsA1.Connection.Count("command.dispatch"));
        env.Clock.AdvanceSeconds(3);

        var replay = await CreateAsync(env, f.TeacherAAuth, targetsA1, key: "k-1");
        Assert.Equal(firstId, replay.Text("id"));
        Assert.Equal(now, replay.Long("createdAt"));
        Assert.Equal(1, replay.GetProperty("commands").GetArrayLength());
        Assert.Equal("dispatched", replay.GetProperty("commands")[0].Text("status"));
        Assert.Equal(1, f.WsA1.Connection.Count("command.dispatch")); // no duplicate dispatch
        Assert.Equal(1, env.Store.ListBatches(100, null).Count);
        Assert.Equal(1, env.Scalar("SELECT count(*) FROM commands"));
        Assert.Equal(1, env.Store.ListAudit(500).Count(a => a.Action == "command.send"));

        // the key is scoped to the initiator: another teacher with the same key gets their own batch
        var other = await CreateAsync(env, f.TeacherBAuth, new { workstationIds = new[] { f.WsB1.Id } }, key: "k-1");
        Assert.NotEqual(firstId, other.Text("id"));
        Assert.Equal("k-1", other.Text("idempotencyKey"));
        Assert.Equal(2, env.Store.ListBatches(100, null).Count);

        // envelope-level key is used when the body has none, and the body key takes precedence
        var fromEnvelope = await CreateAsync(env, f.TeacherAAuth, targetsA1, envelopeKey: "env-key");
        Assert.Equal("env-key", fromEnvelope.Text("idempotencyKey"));
        var envelopeReplay = await CreateAsync(env, f.TeacherAAuth, targetsA1, envelopeKey: "env-key");
        Assert.Equal(fromEnvelope.Text("id"), envelopeReplay.Text("id"));
        var bodyWins = await CreateAsync(env, f.TeacherAAuth, targetsA1, key: "body-key", envelopeKey: "ignored-key");
        Assert.Equal("body-key", bodyWins.Text("idempotencyKey"));
        Assert.Equal(3, f.WsA1.Connection.Count("command.dispatch")); // first, env-key, body-key

        // no key at all -> a fresh auto key per call, so two batches are created
        var auto1 = await CreateAsync(env, f.TeacherAAuth, targetsA1);
        var auto2 = await CreateAsync(env, f.TeacherAAuth, targetsA1);
        Assert.StartsWith("auto-", auto1.Text("idempotencyKey"));
        Assert.StartsWith("auto-", auto2.Text("idempotencyKey"));
        Assert.NotEqual(auto1.Text("idempotencyKey"), auto2.Text("idempotencyKey"));
        Assert.NotEqual(auto1.Text("id"), auto2.Text("id"));
        Assert.Equal(5, f.WsA1.Connection.Count("command.dispatch"));
        Assert.Equal(6, env.Store.ListBatches(100, null).Count);

        // replaying after the command finished returns the same (now succeeded) batch and does not re-dispatch
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = first.GetProperty("commands")[0].Text("id")!, status = "succeeded" });
        var afterFinish = await CreateAsync(env, f.TeacherAAuth, targetsA1, key: "k-1");
        Assert.Equal(firstId, afterFinish.Text("id"));
        Assert.Equal("succeeded", afterFinish.Text("status"));
        Assert.Equal(5, f.WsA1.Connection.Count("command.dispatch"));
        Assert.Equal(6, env.Store.ListBatches(100, null).Count);
    }

    [Fact]
    public async Task Parameters_AreCanonicalized_AndDefaultToEmptyObject()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        const string expected = "{\"a\":[2,1],\"b\":\"text\",\"z\":{\"x\":1,\"y\":2}}";
        var batch = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } },
            parameters: new { z = new { y = 2, x = 1 }, a = new[] { 2, 1 }, b = "text" });
        var cmd = OnlyCommand(batch);
        Assert.Equal(expected, cmd.GetProperty("parameters").GetRawText());
        Assert.Equal(expected, f.WsA1.Connection.Last("command.dispatch").Payload.GetProperty("parameters").GetRawText());
        Assert.Equal(expected, Json(env.Core.GetCommand(f.TeacherAAuth, cmd.Text("id")!)).GetProperty("parameters").GetRawText());

        var empty = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } });
        Assert.Equal("{}", OnlyCommand(empty).GetProperty("parameters").GetRawText());
        Assert.Equal("{}", f.WsA1.Connection.Last("command.dispatch").Payload.GetProperty("parameters").GetRawText());

        // the same parameters in a different JSON member order still canonicalize to the same stored form
        var replay = await CreateAsync(env, f.TeacherAAuth, new { workstationIds = new[] { f.WsA1.Id } },
            parameters: new { b = "text", z = new { x = 1, y = 2 }, a = new[] { 2, 1 } }, key: "canon-key");
        Assert.Equal("canon-key", replay.Text("idempotencyKey"));
        Assert.Equal(expected, OnlyCommand(replay).GetProperty("parameters").GetRawText());
        Assert.Equal(expected, f.WsA1.Connection.Last("command.dispatch").Payload.GetProperty("parameters").GetRawText());
    }

    [Fact]
    public async Task ResultFailure_RecordsClientError_AndMarksBatchFailed()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var cmdId = OnlyCommand(batch).Text("id")!;
        var now = env.Clock.Now;

        await env.Core.SendAsync(f.WsA1.Connection, "command.result",
            new { commandId = cmdId, status = "failed", errorCode = "E_DENIED", errorMessage = "access denied" });

        var failed = env.Store.GetCommand(cmdId)!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal("E_DENIED", failed.ErrorCode);
        Assert.Equal("access denied", failed.ErrorMessage);
        Assert.Equal(now, failed.CompletedAt);
        Assert.Equal("failed", env.Store.GetBatch(batch.Text("id")!)!.Status);
        var evt = env.Store.ListEvents(0, 500, "command.completed").Single(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal("warning", evt.Severity);
        var audit = env.Store.ListAudit(500).First(a => a.Action == "command.result" && a.TargetId == cmdId);
        Assert.Equal("failed", audit.Result);
        Assert.Equal("E_DENIED", audit.Error);

        // failed without an explicit code falls back to CLIENT_ERROR with a default message
        var second = await StartLeasedAsync(f);
        var secondId = OnlyCommand(second).Text("id")!;
        await env.Core.SendAsync(f.WsA1.Connection, "command.result", new { commandId = secondId, status = "failed" });
        var defaulted = env.Store.GetCommand(secondId)!;
        Assert.Equal("CLIENT_ERROR", defaulted.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(defaulted.ErrorMessage));
        Assert.Equal("failed", env.Store.GetBatch(second.Text("id")!)!.Status);
    }

    [Fact]
    public async Task Workstation_ReportedUnknownOutcome_BlocksResultUntilTheAgentReportsTheRealOne()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var batchId = batch.Text("id")!;
        var cmdId = OnlyCommand(batch).Text("id")!;
        var ws = f.WsA1.Connection;
        await env.Core.SendAsync(ws, "command.ack", new { commandId = cmdId });
        env.Clock.AdvanceSeconds(1);

        await env.Core.SendAsync(ws, "command.unknown", new { commandId = cmdId });

        var unknown = env.Store.GetCommand(cmdId)!;
        Assert.Equal("unknown", unknown.Status);
        Assert.Equal("UNKNOWN_OUTCOME", unknown.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(unknown.ErrorMessage));
        Assert.Null(unknown.CompletedAt);
        Assert.Equal("unknown", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(["dispatched", "delivered", "unknown"], Transitions(env, cmdId));

        // the unknown outcome is not terminal: a late real result is accepted and closes the command
        env.Clock.AdvanceSeconds(1);
        await env.Core.SendAsync(ws, "command.result", new { commandId = cmdId, status = "succeeded", result = new { late = true } });
        var final = env.Store.GetCommand(cmdId)!;
        Assert.Equal("succeeded", final.Status);
        Assert.Equal(env.Clock.Now, final.CompletedAt);
        Assert.Equal("UNKNOWN_OUTCOME", final.ErrorCode); // informational code is not cleared by a success result
        Assert.Equal("succeeded", env.Store.GetBatch(batchId)!.Status);
        Assert.Equal(["dispatched", "delivered", "unknown", "succeeded"], Transitions(env, cmdId));
        Assert.Contains(env.Store.ListEvents(0, 500, "command.completed"), e => e.WorkstationId == f.WsA1.Id);
    }

    [Fact]
    public async Task Workstation_CannotReportOnForeignCommand()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var batch = await StartLeasedAsync(f);
        var cmdId = OnlyCommand(batch).Text("id")!;
        var foreign = f.WsA2.Connection;

        foreach (var type in new[] { "command.ack", "command.progress", "command.result", "command.unknown", "command.cancel.reject" })
        {
            var before = foreign.Count("error");
            await env.Core.SendAsync(foreign, type, new { commandId = cmdId, progress = 10, status = "succeeded" });
            Assert.Equal(before + 1, foreign.Count("error"));
            Assert.Equal("FORBIDDEN", foreign.Last("error").Payload.Text("code"));
        }
        var untouched = env.Store.GetCommand(cmdId)!;
        Assert.Equal("dispatched", untouched.Status);
        Assert.Equal(0, untouched.Progress);
        Assert.Null(untouched.AcknowledgedAt);
        Assert.False(untouched.CancelRequested);
    }
}
