using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Classroom.Manager;
using Microsoft.Data.Sqlite;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class ActivityTests
{
    [Fact]
    public async Task Events_ArePersisted_DeliveredByTopic_AndScopedToTeacherClassrooms()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "1");
        var roomB = env.CreateClassroom("B", "2");
        env.CreateUser("events_teacher_a", "teacher", roomA);
        env.CreateUser("events_teacher_b", "teacher", roomB);
        var teacherA = env.LoginAuth("events_teacher_a", CoreEnv.UserLogin);
        var teacherB = env.LoginAuth("events_teacher_b", CoreEnv.UserLogin);

        var adminConn = await env.ConnectUserAsync(env.Admin);
        var aConn = await env.ConnectUserAsync(teacherA);
        var aExactConn = await env.ConnectUserAsync(teacherA);
        var bConn = await env.ConnectUserAsync(teacherB);
        var silentConn = await env.ConnectUserAsync(teacherA); // no subscription at all

        var sub = await env.Core.SendAsync(adminConn, "subscribe", new { topics = new[] { "*" } });
        Assert.Equal(sub.Id, adminConn.Last("subscribed").ReplyTo);
        Assert.Equal(new[] { "*" }, adminConn.Last("subscribed").Payload.GetProperty("topics").EnumerateArray().Select(x => x.GetString()!));
        await env.Core.SendAsync(aConn, "subscribe", new { topics = new[] { "classroom.*" } });
        await env.Core.SendAsync(aExactConn, "subscribe", new { topics = new[] { "system.maintenance" } });
        await env.Core.SendAsync(bConn, "subscribe", new { topics = new[] { "classroom.*" } });
        foreach (var c in new[] { adminConn, aConn, aExactConn, bConn }) c.Clear();

        env.Clock.AdvanceSeconds(3);
        await env.Core.PublishEventAsync("classroom.lease.acquired", new { holderId = "holder-x" }, roomA, "ws-1", "warning");
        await env.Core.PublishEventAsync("system.maintenance", new { ok = true }, roomA);
        await env.Core.PublishEventAsync("classroom.test", new { n = 7 }, roomB);
        await env.Core.PublishEventAsync("classroom.orphan", new { n = 8 }, null);

        // wildcard subscriber receives every persisted event with the full envelope shape
        var adminEvents = adminConn.OfType("event");
        Assert.Equal(4, adminEvents.Count);
        var first = adminEvents.First();
        Assert.Equal("classroom.lease.acquired", first.Payload.Text("type"));
        Assert.Equal(roomA, first.Payload.Text("classroomId"));
        Assert.Equal("ws-1", first.Payload.Text("workstationId"));
        Assert.Equal("warning", first.Payload.Text("severity"));
        Assert.Equal(env.Clock.Now, first.Payload.Long("at"));
        Assert.True(first.Payload.GetProperty("eventId").GetInt64() > 0);
        Assert.Equal("holder-x", first.Payload.GetProperty("payload").Loose("holderId").GetString());

        // classroom.* + classroom scope: teacher A gets only events of room A with a non-null classroom
        var aEvents = aConn.OfType("event");
        Assert.Equal(["classroom.lease.acquired"], aEvents.Select(e => e.Payload.Text("type")).ToArray());
        var bEvents = bConn.OfType("event");
        Assert.Equal(["classroom.test"], bEvents.Select(e => e.Payload.Text("type")).ToArray());
        Assert.Equal(0, silentConn.Count("event")); // no topics -> no delivery
        // exact-topic subscriber gets only its type in its own classroom
        Assert.Equal(["system.maintenance"], aExactConn.OfType("event").Select(e => e.Payload.Text("type")).ToArray());

        // all events are persisted, including those with a null classroom
        Assert.Equal(4, env.Store.ListEvents(0, 100).Count);
        var adminList = Json(env.Core.ListEvents(env.Admin)).EnumerateArray().ToList();
        Assert.Equal(4, adminList.Count);
        var leaseView = adminList.Single(e => e.Text("type") == "classroom.lease.acquired");
        Assert.Equal("holder-x", leaseView.GetProperty("payload").Text("holderId"));
        Assert.Equal("warning", leaseView.Text("severity"));
        Assert.Equal("ws-1", leaseView.Text("workstationId"));
        Assert.True(leaseView.Long("id") > 0);
        var teacherAList = Json(env.Core.ListEvents(teacherA)).EnumerateArray().ToList();
        Assert.Equal(2, teacherAList.Count);
        Assert.All(teacherAList, e => Assert.Equal(roomA, e.Text("classroomId")));
        Assert.DoesNotContain(teacherAList, e => e.Text("type") == "classroom.orphan");
        var teacherBList = Json(env.Core.ListEvents(teacherB)).EnumerateArray().ToList();
        var teacherBEvent = Assert.Single(teacherBList);
        Assert.Equal("classroom.test", teacherBEvent.Text("type"));

        // filters
        Assert.Single(Json(env.Core.ListEvents(env.Admin, type: "system.maintenance")).EnumerateArray());
        Assert.Equal(2, Json(env.Core.ListEvents(env.Admin, classroomId: roomA)).EnumerateArray().Count());
        Assert.Single(Json(env.Core.ListEvents(env.Admin, limit: 1)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListEvents(env.Admin, afterId: leaseView.Long("id"), type: "classroom.lease.acquired")).EnumerateArray());
        Assert.Single(Json(env.Core.ListEvents(env.Admin, afterId: leaseView.Long("id"), classroomId: roomA)).EnumerateArray());
        env.ThrowsCode(() => env.Core.ListEvents(teacherA, classroomId: roomB), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.ListEvents(null), "AUTH_INVALID");

        // unsubscribe stops delivery and is acknowledged
        aConn.Clear();
        var unsub = await env.Core.SendAsync(aConn, "unsubscribe", new { topics = new[] { "classroom.*" } });
        Assert.Equal(unsub.Id, aConn.Last("unsubscribed").ReplyTo);
        Assert.Empty(aConn.Last("unsubscribed").Payload.GetProperty("topics").EnumerateArray());
        await env.Core.PublishEventAsync("classroom.after.unsubscribe", new { }, roomA);
        Assert.Empty(aConn.OfType("event"));
        Assert.Contains(adminConn.OfType("event"), e => e.Payload.Text("type") == "classroom.after.unsubscribe");

        // user-only message types and unknown messages
        await env.Core.SendAsync(aConn, "no.such.message", new { });
        Assert.Equal("UNKNOWN_MESSAGE", aConn.ErrorCode());
    }

    [Fact]
    public async Task Telemetry_SubscribersStartStopWorkstation_AndReceiveSamples()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var conn1 = await env.ConnectUserAsync(f.TeacherAAuth);
        var conn2 = await env.ConnectUserAsync(f.TeacherAAuth); // second connection of the same teacher
        var ws = f.WsA1.Connection;
        ws.Clear();
        env.Clock.AdvanceSeconds(2);

        // first subscriber starts the stream with the clamped interval and requested metrics
        var subEnv = await env.Core.SendAsync(conn1, "telemetry.subscribe", new { workstationId = f.WsA1.Id, intervalMs = 500, metrics = new[] { "cpu", "ram" } });
        var subAck = conn1.Last("telemetry.subscribed");
        Assert.Equal(subEnv.Id, subAck.ReplyTo);
        Assert.Equal(f.WsA1.Id, subAck.Payload.Text("workstationId"));
        var start = ws.Last("telemetry.start");
        Assert.Equal("tm-" + f.WsA1.Id, start.Payload.Text("requestId"));
        Assert.Equal(f.WsA1.Id, start.Payload.Text("workstationId"));
        Assert.Equal(500, start.Payload.GetProperty("intervalMs").GetInt32());
        Assert.Equal(new[] { "cpu", "ram" }, start.Payload.GetProperty("metrics").EnumerateArray().Select(x => x.GetString()!).ToArray());

        // a second subscriber does not restart the workstation stream
        await env.Core.SendAsync(conn2, "telemetry.subscribe", new { workstationId = f.WsA1.Id, intervalMs = 5000 });
        Assert.NotNull(conn2.TryLast("telemetry.subscribed"));
        Assert.Equal(1, ws.Count("telemetry.start"));

        // samples are fanned out to every subscriber and are not persisted as events
        env.Clock.AdvanceSeconds(1);
        var sample = await env.Core.SendAsync(ws, "telemetry.sample", new { data = new { cpu = 42, ram = 60 } });
        foreach (var c in new[] { conn1, conn2 })
        {
            var received = c.Last("telemetry.sample");
            Assert.Equal(f.WsA1.Id, received.Payload.Text("workstationId"));
            Assert.Equal(env.Clock.Now, received.Payload.Long("at"));
            Assert.Equal(42, received.Payload.GetProperty("data").GetProperty("cpu").GetInt32());
            Assert.Equal(60, received.Payload.GetProperty("data").GetProperty("ram").GetInt32());
        }
        Assert.Empty(env.Store.ListEvents(0, 500, "telemetry.sample"));
        // the workstation does not receive its own sample back
        Assert.DoesNotContain(sample.Id, ws.Sent.Select(e => e.Id));

        // a teacher from another classroom is refused
        var foreign = await env.ConnectUserAsync(f.TeacherBAuth);
        await env.Core.SendAsync(foreign, "telemetry.subscribe", new { workstationId = f.WsA1.Id });
        Assert.Equal("FORBIDDEN", foreign.ErrorCode());

        // unsubscribing one subscriber keeps the stream alive; the last one stops it
        conn1.Clear();
        var unsub1 = await env.Core.SendAsync(conn1, "telemetry.unsubscribe", new { workstationId = f.WsA1.Id });
        Assert.Equal(unsub1.Id, conn1.Last("telemetry.unsubscribed").ReplyTo);
        Assert.Equal(0, ws.Count("telemetry.stop"));
        await env.Core.SendAsync(conn2, "telemetry.unsubscribe", new { workstationId = f.WsA1.Id });
        Assert.Equal(1, ws.Count("telemetry.stop"));
        Assert.Equal("tm-" + f.WsA1.Id, ws.Last("telemetry.stop").Payload.Text("requestId"));
        conn1.Clear();
        await env.Core.SendAsync(ws, "telemetry.sample", new { data = new { cpu = 1 } });
        Assert.Equal(2, ws.Count("telemetry.stop")); // a sample without subscribers triggers another stop
        Assert.Empty(conn1.OfType("telemetry.sample"));

        // interval is clamped to [250, 60000] and unknown workstations are 404
        await env.Core.SendAsync(conn1, "telemetry.subscribe", new { workstationId = f.WsA1.Id, intervalMs = 1 });
        Assert.Equal(250, ws.Last("telemetry.start").Payload.GetProperty("intervalMs").GetInt32());
        await env.Core.SendAsync(conn1, "telemetry.unsubscribe", new { workstationId = f.WsA1.Id });
        await env.Core.SendAsync(conn1, "telemetry.subscribe", new { workstationId = f.WsA1.Id, intervalMs = 999_999 });
        Assert.Equal(60_000, ws.Last("telemetry.start").Payload.GetProperty("intervalMs").GetInt32());
        await env.Core.SendAsync(conn1, "telemetry.subscribe", new { workstationId = "missing-ws" });
        Assert.Equal("NOT_FOUND", conn1.ErrorCode());
        await env.Core.SendAsync(conn1, "telemetry.subscribe", new { });
        Assert.Equal("VALIDATION_ERROR", conn1.ErrorCode());
    }

    [Fact]
    public async Task Telemetry_FailedOfflineSubscribe_DoesNotPoisonALaterSubscription()
    {
        // Regression: the topic used to be registered before the Online check, so after the workstation
        // reconnected a repeated subscribe returned "subscribed" but never sent telemetry.start.
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        await DetachAsync(env, f.WsA2);
        var conn = await env.ConnectUserAsync(f.TeacherAAuth);

        await env.Core.SendAsync(conn, "telemetry.subscribe", new { workstationId = f.WsA2.Id, intervalMs = 500 });
        Assert.Equal("TARGET_OFFLINE", conn.ErrorCode());
        Assert.Equal(0, f.WsA2.Connection.Count("telemetry.start"));

        var wsConn = await ReconnectAsync(env, f.WsA2);
        conn.Clear();
        wsConn.Clear();
        await env.Core.SendAsync(conn, "telemetry.subscribe", new { workstationId = f.WsA2.Id, intervalMs = 500 });
        Assert.NotNull(conn.TryLast("telemetry.subscribed"));
        var start = wsConn.Last("telemetry.start");
        Assert.Equal("tm-" + f.WsA2.Id, start.Payload.Text("requestId"));
        Assert.Equal(500, start.Payload.GetProperty("intervalMs").GetInt32());
        Assert.Equal(0, conn.Count("error"));

        await env.Core.SendAsync(wsConn, "telemetry.sample", new { data = new { cpu = 7 } });
        Assert.Equal(7, conn.Last("telemetry.sample").Payload.GetProperty("data").GetProperty("cpu").GetInt32());
    }

    [Fact]
    public async Task Telemetry_HistoryRequest_IsRoutedToTheRequester_AndWaitersAreSingleUse()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var conn = await env.ConnectUserAsync(f.TeacherAAuth);
        var ws = f.WsA1.Connection;
        ws.Clear();
        env.Clock.AdvanceSeconds(2);

        var req = await env.Core.SendAsync(conn, "telemetry.history.request", new
        {
            workstationId = f.WsA1.Id, from = 100, to = 200, metrics = new[] { "cpu" },
        });
        var accepted = conn.Last("telemetry.history.accepted");
        Assert.Equal(req.Id, accepted.ReplyTo);
        var requestId = accepted.Payload.Text("requestId")!;
        Assert.False(string.IsNullOrWhiteSpace(requestId));
        Assert.Equal(f.WsA1.Id, accepted.Payload.Text("workstationId"));

        var forwarded = ws.Last("telemetry.history.request");
        Assert.Equal(requestId, forwarded.Payload.Text("requestId"));
        Assert.Equal(f.WsA1.Id, forwarded.Payload.Text("workstationId"));
        Assert.Equal(100, forwarded.Payload.Long("from"));
        Assert.Equal(200, forwarded.Payload.Long("to"));
        Assert.Equal(new[] { "cpu" }, forwarded.Payload.GetProperty("metrics").EnumerateArray().Select(x => x.GetString()!));

        // the workstation answers: the response is wrapped and delivered to the requesting connection only
        env.Clock.AdvanceSeconds(1);
        await env.Core.SendAsync(ws, "telemetry.history.response", new { requestId, data = new object[] { new { t = 150, cpu = 33 } } });
        var history = conn.Last("telemetry.history");
        Assert.Equal(requestId, history.ReplyTo);
        Assert.Equal(f.WsA1.Id, history.Payload.Text("workstationId"));
        Assert.Equal(requestId, history.Payload.Text("requestId"));
        Assert.Equal(33, history.Payload.GetProperty("data")[0].GetProperty("cpu").GetInt32());
        Assert.Equal(JsonValueKind.Null, history.Payload.GetProperty("error").ValueKind);

        // the waiter is single-use: a duplicate response is ignored
        conn.Clear();
        await env.Core.SendAsync(ws, "telemetry.history.response", new { requestId, data = new object[] { new { t = 150, cpu = 99 } } });
        Assert.Empty(conn.OfType("telemetry.history"));
        // unknown request ids are ignored as well
        await env.Core.SendAsync(ws, "telemetry.history.response", new { requestId = "unknown", data = new object[] { } });
        Assert.Empty(conn.OfType("telemetry.history"));

        // a second request can be answered by the proper workstation only: another workstation's response is ignored
        await env.Core.SendAsync(conn, "telemetry.history.request", new { workstationId = f.WsA1.Id, metrics = new[] { "ram" } });
        var secondId = conn.Last("telemetry.history.accepted").Payload.Text("requestId")!;
        await env.Core.SendAsync(f.WsA2.Connection, "telemetry.history.response", new { requestId = secondId, data = new object[] { new { ram = 1 } } });
        Assert.Equal(0, conn.OfType("telemetry.history").Count(h => h.Payload.Text("requestId") == secondId));
        await env.Core.SendAsync(ws, "telemetry.history.response", new { requestId = secondId, data = new object[] { new { ram = 64 } } });
        Assert.Equal(64, conn.Last("telemetry.history").Payload.GetProperty("data")[0].GetProperty("ram").GetInt32());

        // permissions and availability
        var foreign = await env.ConnectUserAsync(f.TeacherBAuth);
        await env.Core.SendAsync(foreign, "telemetry.history.request", new { workstationId = f.WsA1.Id });
        Assert.Equal("FORBIDDEN", foreign.ErrorCode());
        await env.Core.SendAsync(conn, "telemetry.history.request", new { workstationId = "missing-ws" });
        Assert.Equal("NOT_FOUND", conn.ErrorCode());
        await DetachAsync(env, f.WsA2);
        await env.Core.SendAsync(conn, "telemetry.history.request", new { workstationId = f.WsA2.Id });
        Assert.Equal("TARGET_OFFLINE", conn.ErrorCode());
    }

    [Fact]
    public async Task Telemetry_Disconnect_CleansSubscriptions_AndStopsOnlyWhenTheLastOneLeaves()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var conn1 = await env.ConnectUserAsync(f.TeacherAAuth);
        var conn2 = await env.ConnectUserAsync(f.TeacherAAuth);
        var ws = f.WsA1.Connection;
        ws.Clear();

        await env.Core.SendAsync(conn1, "telemetry.subscribe", new { workstationId = f.WsA1.Id });
        await env.Core.SendAsync(conn2, "telemetry.subscribe", new { workstationId = f.WsA1.Id });
        Assert.Equal(1, ws.Count("telemetry.start"));

        await env.Core.DetachConnectionAsync(conn1.Connection);
        Assert.Equal(0, ws.Count("telemetry.stop")); // conn2 still subscribed

        await env.Core.DetachConnectionAsync(conn2.Connection);
        Assert.Equal(1, ws.Count("telemetry.stop"));

        // after both subscribers are gone a sample produces no user event, only another stop
        conn1.Clear();
        conn2.Clear();
        await env.Core.SendAsync(ws, "telemetry.sample", new { data = new { cpu = 1 } });
        Assert.Empty(conn1.OfType("telemetry.sample"));
        Assert.Empty(ws.OfType("telemetry.sample"));
        Assert.Equal(2, ws.Count("telemetry.stop"));
    }

    [Fact]
    public async Task HelpRequests_FlowThroughAcceptComplete_WithRbacAndConflictRules()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        env.CreateUser("help_teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("help_teacher_c", CoreEnv.UserLogin);
        var ws = f.WsA1.Connection;
        ws.Clear();

        var request = await env.Core.SendAsync(ws, "help.request", new { message = "Проектор не работает" });
        var acceptedAck = ws.Last("help.accepted");
        Assert.Equal(request.Id, acceptedAck.ReplyTo);
        var helpId = acceptedAck.Payload.Text("id")!;
        Assert.False(string.IsNullOrWhiteSpace(helpId));

        var evt = env.Store.ListEvents(0, 500, "help.requested").Single();
        Assert.Equal(f.RoomA, evt.ClassroomId);
        Assert.Equal(f.WsA1.Id, evt.WorkstationId);
        Assert.Equal("warning", evt.Severity);
        Assert.Equal("Проектор не работает", JsonDocument.Parse(evt.PayloadJson).RootElement.Text("message"));

        var teacherView = Json(env.Core.ListHelpRequests(f.TeacherAAuth)).EnumerateArray().Single();
        Assert.Equal(helpId, teacherView.Text("id"));
        Assert.Equal("new", teacherView.Text("status"));
        Assert.Equal("Проектор не работает", teacherView.Text("message"));
        Assert.Equal(f.RoomA, teacherView.Text("classroomId"));
        Assert.Empty(Json(env.Core.ListHelpRequests(f.TeacherBAuth)).EnumerateArray());
        Assert.Single(Json(env.Core.ListHelpRequests(env.Admin)).EnumerateArray());

        // a teacher in the classroom accepts it
        env.Clock.AdvanceSeconds(2);
        var accepted = Json(await env.Core.UpdateHelpRequestAsync(teacherC, helpId, Json(new { status = "accepted" })));
        Assert.Equal("accepted", accepted.Text("status"));
        Assert.Equal(teacherC.Actor.Id, accepted.Text("acceptedBy"));
        Assert.Equal(env.Clock.Now, accepted.Long("acceptedAt"));
        Assert.Equal(JsonValueKind.Null, accepted.GetProperty("completedAt").ValueKind);
        Assert.Single(env.Store.ListEvents(0, 500, "help.accepted"));

        // another teacher cannot hijack or close a request accepted by somebody else
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(f.TeacherAAuth, helpId, Json(new { status = "completed" })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(f.TeacherBAuth, helpId, Json(new { status = "completed" })), "FORBIDDEN");

        // the accepting teacher completes it
        env.Clock.AdvanceSeconds(3);
        var completed = Json(await env.Core.UpdateHelpRequestAsync(teacherC, helpId, Json(new { status = "completed" })));
        Assert.Equal("completed", completed.Text("status"));
        Assert.Equal(teacherC.Actor.Id, completed.Text("acceptedBy"));
        Assert.Equal(env.Clock.Now, completed.Long("completedAt"));
        Assert.Single(env.Store.ListEvents(0, 500, "help.completed"));
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(teacherC, helpId, Json(new { status = "cancelled" })), "CONFLICT");
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(teacherC, helpId, Json(new { status = "bogus" })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(teacherC, "missing-help", Json(new { status = "accepted" })), "NOT_FOUND");

        // an admin can accept and cancel a fresh request
        await env.Core.SendAsync(ws, "help.request", new { message = "second" });
        var secondId = ws.Last("help.accepted").Payload.Text("id")!;
        var adminAccepted = Json(await env.Core.UpdateHelpRequestAsync(env.Admin, secondId, Json(new { status = "accepted" })));
        Assert.Equal(env.Admin.Actor.Id, adminAccepted.Text("acceptedBy"));
        var cancelled = Json(await env.Core.UpdateHelpRequestAsync(env.Admin, secondId, Json(new { status = "cancelled" })));
        Assert.Equal("cancelled", cancelled.Text("status"));
        Assert.Equal(env.Admin.Actor.Id, cancelled.Text("acceptedBy"));
        Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("completedAt").ValueKind); // only "completed" stamps completedAt
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "help.cancelled" && a.TargetId == secondId);

        // invalid payloads on the wire are rejected
        await env.Core.SendAsync(ws, "help.request", new { message = new string('x', 1001) });
        Assert.Equal("VALIDATION_ERROR", ws.ErrorCode());

        // a workstation without a classroom is visible only to admins
        var homeless = env.Enroll("homeless-pc");
        await env.Core.ApproveWorkstationAsync(env.Admin, homeless.Id, Json(new { }));
        var homelessAuth = env.Core.Authenticate(homeless.Token)!;
        var homelessConn = new FakeConnection(homelessAuth);
        await env.Core.AttachConnectionAsync(homelessConn.Connection);
        homelessConn.Clear();
        await env.Core.SendAsync(homelessConn, "help.request", new { message = "no room" });
        var homelessId = homelessConn.Last("help.accepted").Payload.Text("id")!;
        var adminAll = Json(env.Core.ListHelpRequests(env.Admin)).EnumerateArray().ToList();
        Assert.Contains(adminAll, h => h.Text("id") == homelessId && h.Text("classroomId") is null);
        Assert.DoesNotContain(Json(env.Core.ListHelpRequests(f.TeacherAAuth)).EnumerateArray(), h => h.Text("id") == homelessId);
        await env.ThrowsCodeAsync(() => env.Core.UpdateHelpRequestAsync(f.TeacherAAuth, homelessId, Json(new { status = "accepted" })), "FORBIDDEN");
    }

    [Fact]
    public async Task Settings_Defaults_UpdateValidation_AndAudit()
    {
        using var env = new CoreEnv();
        var settings = Json(env.Core.GetSettings(env.Admin));
        Assert.Equal(300, settings.GetProperty("command.default_ttl_seconds").GetInt64());
        Assert.Equal(500, settings.GetProperty("command.max_batch_targets").GetInt64());
        Assert.False(settings.GetProperty("command.power_deferral_allowed").GetBoolean());
        Assert.True(settings.GetProperty("file.allow_lan").GetBoolean());
        Assert.Equal(1L * 1024 * 1024 * 1024, settings.GetProperty("file.vps_quota_bytes").GetInt64());
        Assert.Equal(10L * 1024 * 1024, settings.GetProperty("file.vps_threshold_bytes").GetInt64());
        Assert.Equal(900, settings.GetProperty("file.token_ttl_seconds").GetInt64());
        Assert.Equal(180, settings.GetProperty("retention.audit_days").GetInt64());
        Assert.Equal(30, settings.GetProperty("retention.commands_days").GetInt64());
        Assert.Equal(30, settings.GetProperty("retention.events_days").GetInt64());
        Assert.Equal(24, settings.GetProperty("retention.files_hours").GetInt64());
        Assert.Equal(90, settings.GetProperty("retention.policy_history_days").GetInt64());
        Assert.Equal(14, settings.GetProperty("retention.logs_days").GetInt64());
        Assert.Equal(7, settings.GetProperty("backup.keep").GetInt64());
        Assert.False(settings.TryGetProperty("core.signing_secret", out _));

        env.Clock.AdvanceSeconds(4);
        var updated = Json(env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = 60 })));
        Assert.Equal("command.default_ttl_seconds", updated.Text("key"));
        Assert.Equal(60, updated.GetProperty("value").GetInt64());
        Assert.Equal(env.Clock.Now, updated.Long("updatedAt"));
        Assert.Equal("60", env.Store.GetSetting("command.default_ttl_seconds"));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "settings.update" && a.TargetId == "command.default_ttl_seconds");
        Assert.Equal(env.Admin.Actor.Id, audit.ActorId);
        Assert.Contains("60", audit.DetailsJson);

        // booleans accept true/false and 0/1
        foreach (var (value, expected, stored) in new (object, bool, string)[]
                 {
                     (false, false, "false"), (true, true, "true"), (0, false, "false"), (1, true, "true"),
                 })
        {
            var result = Json(env.Core.UpdateSettingAsync(env.Admin, "file.allow_lan", Json(new { value })));
            Assert.Equal(expected, result.GetProperty("value").GetBoolean());
            Assert.Equal(stored, env.Store.GetSetting("file.allow_lan"));
        }
        Assert.True(Json(env.Core.GetSettings(env.Admin)).GetProperty("file.allow_lan").GetBoolean());

        // validation
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "file.allow_lan", Json(new { value = "yes" })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = 0 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = 2_592_001 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = true })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "backup.keep", Json(new { value = 0 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "backup.keep", Json(new { value = 1001 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "file.token_ttl_seconds", Json(new { value = 29 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "retention.files_hours", Json(new { value = 0 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "no.such.setting", Json(new { value = 1 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "core.signing_secret", Json(new { value = "x" })), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(env.Admin, "backup.keep", Json(new { other = 1 })), "VALIDATION_ERROR");

        // non-admins cannot read or write settings
        env.CreateUser("settings_teacher", "teacher");
        var teacher = env.LoginAuth("settings_teacher", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.GetSettings(teacher), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.UpdateSettingAsync(teacher, "backup.keep", Json(new { value = 5 })), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.GetSettings(null), "AUTH_INVALID");
    }

    [Fact]
    public async Task Settings_MaxBatchTargets_LimitsCommandFanOut()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        env.Core.UpdateSettingAsync(env.Admin, "command.max_batch_targets", Json(new { value = 1 }));

        var tooMany = await env.ThrowsCodeAsync(() => env.Core.CreateCommandsAsync(f.TeacherAAuth, Json(new
        {
            module = "maintenance", action = "clean", targets = new { classroomIds = new[] { f.RoomA } },
        }), null), "VALIDATION_ERROR");
        Assert.Contains("1", tooMany.Message);
        Assert.Empty(env.Store.ListBatches(100, null));

        var single = Json(await env.Core.CreateCommandsAsync(f.TeacherAAuth, Json(new
        {
            module = "maintenance", action = "clean", targets = new { workstationIds = new[] { f.WsA1.Id } },
        }), null));
        Assert.Equal("dispatched", OnlyCommand(single).Text("status"));

        env.Core.UpdateSettingAsync(env.Admin, "command.max_batch_targets", Json(new { value = 2 }));
        var group = Json(await env.Core.CreateCommandsAsync(f.TeacherAAuth, Json(new
        {
            module = "maintenance", action = "clean", targets = new { classroomIds = new[] { f.RoomA } },
        }), null));
        Assert.Equal(2, group.GetProperty("commands").GetArrayLength());
    }

    [Fact]
    public async Task Retention_PurgesOldEventsDiagnosticsAndAudit_ButKeepsFreshOnes()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "retention-pc");
        env.Clock.AdvanceSeconds(10);

        // old data at t0
        await env.Core.PublishEventAsync("retention.old", new { n = 1 }, room);
        await env.Core.SendAsync(ws.Connection, "diagnostic.report", new { code = "OLD_DIAG" });
        var oldAuditCount = env.Store.ListAudit(1000).Count;

        // set a short retention policy and let time pass
        env.Core.UpdateSettingAsync(env.Admin, "retention.events_days", Json(new { value = 1 }));
        env.Core.UpdateSettingAsync(env.Admin, "retention.audit_days", Json(new { value = 1 }));
        env.Clock.AdvanceDays(2);

        // fresh data after the cutoff
        await env.Core.PublishEventAsync("retention.new", new { n = 2 }, room);
        await env.Core.SendAsync(ws.Connection, "diagnostic.report", new { code = "NEW_DIAG" });
        await env.Core.SendAsync(ws.Connection, "help.request", new { message = "fresh" });
        var beforeRetention = env.Store.ListAudit(1000).Count;

        var result = Json(await env.Core.RunRetentionAsync());
        Assert.True(result.GetProperty("retention").GetProperty("events").GetInt32() >= 2);
        Assert.Equal(1, result.GetProperty("retention").GetProperty("diagnostics").GetInt32());
        Assert.True(result.GetProperty("retention").GetProperty("audit").GetInt32() >= 6);
        Assert.True(oldAuditCount < beforeRetention);

        var eventTypes = env.Store.ListEvents(0, 1000).Select(e => e.Type).ToList();
        Assert.DoesNotContain("retention.old", eventTypes);
        Assert.Contains("retention.new", eventTypes);
        Assert.Contains("help.requested", eventTypes);
        Assert.DoesNotContain(env.Store.ListEvents(0, 1000, "diagnostic.warning"), e => e.PayloadJson.Contains("OLD_DIAG"));
        Assert.Equal(1, env.Scalar("SELECT count(*) FROM diagnostic_events WHERE code='NEW_DIAG'"));
        Assert.Equal(0, env.Scalar("SELECT count(*) FROM diagnostic_events WHERE code='OLD_DIAG'"));

        // old audits are gone, fresh ones remain, and the maintenance run itself is audited
        var audits = env.Store.ListAudit(1000);
        Assert.True(audits.Count < beforeRetention);
        Assert.Contains(audits, a => a.Action == "maintenance.retention");
        Assert.DoesNotContain(audits, a => a.Action == "user.bootstrap");
        Assert.DoesNotContain(audits, a => a.Action == "settings.update");
    }

    [Fact]
    public async Task Retention_ZeroDays_DisablesPurging()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        await env.Core.PublishEventAsync("retention.keep", new { n = 1 }, room);
        env.Core.UpdateSettingAsync(env.Admin, "retention.events_days", Json(new { value = 0 }));
        env.Core.UpdateSettingAsync(env.Admin, "retention.audit_days", Json(new { value = 0 }));
        env.Core.UpdateSettingAsync(env.Admin, "retention.commands_days", Json(new { value = 0 }));
        env.Core.UpdateSettingAsync(env.Admin, "retention.policy_history_days", Json(new { value = 0 }));
        env.Clock.AdvanceDays(100);
        var auditBefore = env.Store.ListAudit(1000).Count;

        var result = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(0, result.GetProperty("retention").GetProperty("events").GetInt32());
        Assert.Equal(0, result.GetProperty("retention").GetProperty("audit").GetInt32());
        Assert.Equal(0, result.GetProperty("retention").GetProperty("commandBatches").GetInt32());
        Assert.Equal(0, result.GetProperty("retention").GetProperty("commands").GetInt32());
        Assert.Equal(0, result.GetProperty("retention").GetProperty("policyRevisions").GetInt32());
        Assert.Contains(env.Store.ListEvents(0, 1000).Select(e => e.Type), t => t == "retention.keep");
        Assert.Equal(auditBefore, env.Store.ListAudit(1000).Count);
    }

    [Fact]
    public async Task Retention_CommandHistory_PurgesOnlyOldCompletedBatches_AndDetachesRetryReferences()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var online = await env.ActiveWorkstationAsync(room, "cmd-online");
        var offlineKey = env.CreateRegistrationKey(room).Key;
        var offline = env.Enroll("cmd-offline", offlineKey);

        // old batch: immediate command to an offline workstation -> failed and completed at t0
        var oldBatch = Json(await env.Core.CreateCommandsAsync(env.Admin, Json(new
        {
            module = "maintenance", action = "clean", targets = new { workstationIds = new[] { offline.Id } }, ttlSeconds = 60,
        }), null));
        var oldBatchId = oldBatch.Text("id")!;
        var oldCmdId = Assert.Single(oldBatch.GetProperty("commands").EnumerateArray()).Text("id")!;
        Assert.Equal("failed", env.Store.GetBatch(oldBatchId)!.Status);

        // connect the offline workstation and retry: a new, non-completed batch references the old command
        var offlineAuth = env.Core.Authenticate(offline.Token)!;
        var conn = new FakeConnection(offlineAuth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();
        await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "test" });
        var retried = Json(await env.Core.RetryBatchAsync(env.Admin, oldBatchId, Json(new { }), null));
        var newBatchId = retried.Text("id")!;
        var newCmdId = Assert.Single(retried.GetProperty("commands").EnumerateArray()).Text("id")!;
        Assert.Equal(oldCmdId, env.Store.GetCommand(newCmdId)!.RetryOf);
        Assert.Equal(2, env.Store.GetCommand(newCmdId)!.Attempt);
        Assert.Equal("dispatched", env.Store.GetCommand(newCmdId)!.Status);
        Assert.Null(env.Store.GetBatch(newBatchId)!.CompletedAt);
        Assert.True(env.Scalar($"SELECT count(*) FROM command_transitions WHERE command_id='{newCmdId}'") > 0);

        // one day past retention.commands_days
        env.Clock.AdvanceDays(31);
        var result = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(1, result.GetProperty("retention").GetProperty("commandBatches").GetInt32());
        Assert.Equal(1, result.GetProperty("retention").GetProperty("commands").GetInt32());

        Assert.Null(env.Store.GetBatch(oldBatchId));
        Assert.Empty(env.Store.ListCommandsByBatch(oldBatchId));
        Assert.Equal(0, env.Scalar($"SELECT count(*) FROM command_transitions WHERE command_id='{oldCmdId}'"));
        // the new batch is not completed, so it is kept, but its dangling retry_of link was detached
        Assert.NotNull(env.Store.GetBatch(newBatchId));
        var kept = env.Store.GetCommand(newCmdId)!;
        Assert.Null(kept.RetryOf);
        Assert.Equal(2, kept.Attempt);
        Assert.Equal(newBatchId, kept.BatchId);
        // a second run purges nothing more
        Assert.Equal(0, Json(await env.Core.RunRetentionAsync()).GetProperty("retention").GetProperty("commands").GetInt32());
        Assert.NotNull(env.Store.GetCommand(newCmdId));
        Assert.NotNull(online);
    }

    [Fact]
    public async Task Backup_CreatesIntegrityCheckedSnapshot_PrunesOldCopies_AndIsRestorable()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("Резервная аудитория", "77");
        env.CreateUser("backup_teacher", "teacher", room);
        env.Clock.AdvanceSeconds(5);

        // only admins may create backups
        env.CreateUser("backup_nonadmin", "teacher");
        var teacher = env.LoginAuth("backup_nonadmin", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.CreateBackup(teacher), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.CreateBackup(null), "AUTH_INVALID");

        var first = Json(env.Core.CreateBackup(env.Admin));
        var firstPath = first.Text("path")!;
        Assert.StartsWith("classroom-", first.Text("file"));
        Assert.EndsWith(".db", first.Text("file"));
        Assert.True(File.Exists(firstPath));
        Assert.Equal(Path.Combine(env.BackupsDirectory, first.Text("file")!), firstPath);
        Assert.Equal(env.Clock.Now, first.Long("createdAt"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "backup.create" && a.DetailsJson.Contains(first.Text("file")!));

        // the snapshot is a valid SQLite database with the data present at backup time
        using (var check = new SqliteConnection($"Data Source={firstPath};Mode=ReadOnly;Pooling=False"))
        {
            check.Open();
            using var integrity = check.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", integrity.ExecuteScalar() as string);
            using var rooms = check.CreateCommand();
            rooms.CommandText = "SELECT count(*) FROM classrooms WHERE name='Резервная аудитория';";
            Assert.Equal(1L, Convert.ToInt64(rooms.ExecuteScalar()));
        }

        // keep=2 and four distinct backups: only the two newest files remain
        env.Core.UpdateSettingAsync(env.Admin, "backup.keep", Json(new { value = 2 }));
        var created = new List<string> { firstPath };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (created.Count < 4 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25); // backup file names have millisecond resolution based on the wall clock
            var path = Json(env.Core.CreateBackup(env.Admin)).Text("path")!;
            if (!created.Contains(path)) created.Add(path);
        }
        Assert.Equal(4, created.Count);
        var remaining = Directory.GetFiles(env.BackupsDirectory, "classroom-*.db").OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(2, remaining.Count);
        Assert.Equal(created.Skip(2).OrderBy(x => x, StringComparer.Ordinal).ToList(), remaining);
        Assert.False(File.Exists(created[0]));
        Assert.False(File.Exists(created[1]));
        Assert.True(File.Exists(created[2]));
        Assert.True(File.Exists(created[3]));
        Assert.Empty(Directory.GetFiles(env.BackupsDirectory, "*.tmp"));

        // restoring a snapshot works: copy the newest backup into a fresh location and start a new core on it
        var restoreDir = Path.Combine(env.Root, "restore");
        Directory.CreateDirectory(restoreDir);
        var restoredPath = Path.Combine(restoreDir, "restored.db");
        File.Copy(remaining[^1], restoredPath);
        var restoredStore = new ClassroomStore(restoredPath);
        Assert.NotNull(restoredStore.GetClassroom(room));
        Assert.Equal(room, restoredStore.GetClassroom(room)!.Id);
        Assert.Equal(3, restoredStore.CountUsers());
        var restoredCore = new ServerCore(restoredStore, new CoreOptions { FileDirectory = Path.Combine(restoreDir, "files") }, () => env.Clock.Now);
        restoredCore.Initialize("admin", null);
        var restoredAuth = restoredCore.Authenticate(
            Json(restoredCore.Login("admin", CoreEnv.AdminLogin, null, null)).Text("token"))!;
        Assert.Equal("admin", restoredAuth.Actor.Role);
        Assert.Contains(Json(restoredCore.ListClassrooms(restoredAuth)).EnumerateArray(), c => c.Text("id") == room);
    }

    [Fact]
    public async Task AuditLog_AdminSeesAll_TeacherSeesOwn_AndSupportsBeforeIdPagination()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("Audit room", "9");
        env.Clock.AdvanceSeconds(3);
        env.CreateUser("audit_teacher", "teacher", room);
        env.Core.UpdateSettingAsync(env.Admin, "command.default_ttl_seconds", Json(new { value = 77 }));
        env.Clock.AdvanceSeconds(2);
        await env.Core.PublishEventAsync("audit.test", new { }, room);

        var all = env.Store.ListAudit(1000);
        Assert.True(all.Count >= 5);
        Assert.True(all.Zip(all.Skip(1), (a, b) => a.Id > b.Id).All(x => x)); // newest first
        var adminPage = Json(env.Core.ListAudit(env.Admin, 2)).EnumerateArray().ToList();
        Assert.Equal(2, adminPage.Count);
        Assert.Equal(all[0].Id, adminPage[0].Long("id"));
        Assert.Equal(all[1].Id, adminPage[1].Long("id"));
        var nextPage = Json(env.Core.ListAudit(env.Admin, 3, beforeId: adminPage[^1].Long("id"))).EnumerateArray().ToList();
        Assert.Equal(3, nextPage.Count);
        Assert.All(nextPage, a => Assert.True(a.Long("id") < adminPage[^1].Long("id")));
        Assert.DoesNotContain(nextPage, a => a.Long("id") == adminPage[0].Long("id"));
        Assert.Empty(Json(env.Core.ListAudit(env.Admin, 10, beforeId: 1)).EnumerateArray());

        // fields of a known entry
        var createUser = Json(env.Core.ListAudit(env.Admin, 1000)).EnumerateArray()
            .First(a => a.Text("action") == "user.create" && a.Text("targetId") == env.Store.GetUserByUsername("audit_teacher")!.Id);
        Assert.Equal("user", createUser.Text("actorType"));
        Assert.Equal(env.Admin.Actor.Id, createUser.Text("actorId"));
        Assert.Equal("admin", createUser.Text("actorRole"));
        Assert.Equal("user", createUser.Text("targetType"));
        Assert.Equal("success", createUser.Text("result"));
        Assert.True(createUser.Long("at") > 0);
        Assert.Equal(JsonValueKind.Null, createUser.GetProperty("error").ValueKind);
        Assert.Equal(room, createUser.GetProperty("details").GetProperty("classroomIds")[0].GetString());

        // teacher sees only own actions and cannot widen the scope through actorId
        var teacher = env.LoginAuth("audit_teacher", CoreEnv.UserLogin);
        var own = Json(env.Core.ListAudit(teacher, 1000)).EnumerateArray().ToList();
        Assert.NotEmpty(own);
        Assert.All(own, a =>
        {
            Assert.Equal(teacher.Actor.Id, a.Text("actorId"));
            Assert.Equal("user", a.Text("actorType"));
        });
        Assert.DoesNotContain(own, a => a.Text("action") is "user.create" or "settings.update");
        var forged = Json(env.Core.ListAudit(teacher, 1000, actorId: env.Admin.Actor.Id)).EnumerateArray().ToList();
        Assert.All(forged, a => Assert.Equal(teacher.Actor.Id, a.Text("actorId")));
        Assert.DoesNotContain(forged, a => a.Text("action") is "user.create" or "settings.update");
        var foreignAction = Json(env.Core.ListAudit(teacher, 1000, action: "user.create")).EnumerateArray().ToList();
        Assert.Empty(foreignAction);
        env.ThrowsCode(() => env.Core.ListAudit(null), "AUTH_INVALID");
    }

    [Fact]
    public async Task ClassroomCrud_ValidationRevisionsAndRestore()
    {
        using var env = new CoreEnv();
        env.Clock.AdvanceSeconds(4);
        var created = Json(env.Core.CreateClassroom(env.Admin, Json(new
        {
            name = "  Кабинет физики  ", number = " 204 ", width = 1600, height = 900, layout = new { seats = 30, board = new { x = 10, y = 20 } },
        })));
        var id = created.Text("id")!;
        Assert.Equal("Кабинет физики", created.Text("name"));
        Assert.Equal("204", created.Text("number"));
        Assert.Equal(1600, created.GetProperty("width").GetInt32());
        Assert.Equal(900, created.GetProperty("height").GetInt32());
        Assert.Equal("{\"seats\":30,\"board\":{\"x\":10,\"y\":20}}", created.GetProperty("layout").GetRawText());
        Assert.Equal(env.Clock.Now, created.Long("createdAt"));
        Assert.Equal(env.Clock.Now, created.Long("updatedAt"));
        Assert.Equal(1, created.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("deletedAt").ValueKind);
        Assert.Equal(1, env.Scalar($"SELECT count(*) FROM classroom_revisions WHERE classroom_id='{id}'"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "classroom.create" && a.TargetId == id);

        // defaults and validation
        var defaults = Json(env.Core.CreateClassroom(env.Admin, Json(new { name = "D", number = "1" })));
        Assert.Equal(1200, defaults.GetProperty("width").GetInt32());
        Assert.Equal(800, defaults.GetProperty("height").GetInt32());
        Assert.Equal("{}", defaults.GetProperty("layout").GetRawText());
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "", number = "1" })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "x", number = "" })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "x", number = "1", width = 99 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "x", number = "1", height = 10_001 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "x", number = "1", layout = new[] { 1 } })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = new string('n', 129), number = "1" })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateClassroom(env.Admin, Json(new { name = "x", number = new string('9', 33) })), "VALIDATION_ERROR");

        // update: values, revision bump, and fresh response version
        env.Clock.AdvanceSeconds(10);
        var updated = Json(env.Core.UpdateClassroom(env.Admin, id, Json(new { name = "Кабинет физики 2", layout = new { seats = 32 } })));
        Assert.Equal("Кабинет физики 2", updated.Text("name"));
        Assert.Equal("204", updated.Text("number"));
        Assert.Equal("{\"seats\":32}", updated.GetProperty("layout").GetRawText());
        Assert.Equal(env.Clock.Now, updated.Long("updatedAt"));
        Assert.Equal(env.Store.GetClassroom(id)!.Version, updated.GetProperty("version").GetInt32()); // regression #5
        Assert.Equal(2, env.Scalar($"SELECT count(*) FROM classroom_revisions WHERE classroom_id='{id}'"));
        var rev2 = env.Scalar($"SELECT revision FROM classroom_revisions WHERE classroom_id='{id}' ORDER BY revision DESC LIMIT 1");
        Assert.Equal(2, rev2);
        var fromList = Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray().Single(c => c.Text("id") == id);
        Assert.Equal("Кабинет физики 2", fromList.Text("name"));
        env.ThrowsCode(() => env.Core.UpdateClassroom(env.Admin, id, Json(new { width = 5 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateClassroom(env.Admin, "missing-room", Json(new { name = "x" })), "NOT_FOUND");

        // a rename without a layout change does not add a revision
        var renamed = Json(env.Core.UpdateClassroom(env.Admin, id, Json(new { name = "Только имя" })));
        Assert.Equal("{\"seats\":32}", renamed.GetProperty("layout").GetRawText());
        Assert.Equal(2, env.Scalar($"SELECT count(*) FROM classroom_revisions WHERE classroom_id='{id}'"));

        // delete + restore
        env.Clock.AdvanceSeconds(5);
        await env.Core.DeleteClassroomAsync(env.Admin, id);
        env.ThrowsCode(() => env.Core.GetClassroom(env.Admin, id), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.UpdateClassroom(env.Admin, id, Json(new { name = "zombie" })), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.DeleteClassroomAsync(env.Admin, id).GetAwaiter().GetResult(), "NOT_FOUND");
        var deleted = env.Store.GetClassroom(id)!;
        Assert.NotNull(deleted.DeletedAt);
        Assert.Equal(env.Clock.Now, deleted.UpdatedAt);
        Assert.DoesNotContain(Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray(), c => c.Text("id") == id);

        var restored = Json(env.Core.RestoreClassroom(env.Admin, id));
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("deletedAt").ValueKind);
        Assert.Equal("Только имя", restored.Text("name"));
        Assert.Equal(id, Json(env.Core.GetClassroom(env.Admin, id)).Text("id"));
        Assert.Equal(id, env.Core.ListClassrooms(env.Admin).Select(c => Json(c).Text("id")!).Single(x => x == id));
        env.ThrowsCode(() => env.Core.RestoreClassroom(env.Admin, id), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.RestoreClassroom(env.Admin, "missing-room"), "NOT_FOUND");
        env.CreateUser("classroom_teacher", "teacher", id);
        var teacher = env.LoginAuth("classroom_teacher", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.RestoreClassroom(teacher, id), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.DeleteClassroomAsync(teacher, id).GetAwaiter().GetResult(), "FORBIDDEN");
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "classroom.restore" && a.TargetId == id);
    }

    private static JsonElement OnlyCommand(JsonElement batch) => Assert.Single(batch.GetProperty("commands").EnumerateArray());

    private static async Task DetachAsync(CoreEnv env, ConnectedWorkstation ws) =>
        await env.Core.DetachConnectionAsync(ws.Connection.Connection);

    private static async Task<FakeConnection> ReconnectAsync(CoreEnv env, ConnectedWorkstation ws)
    {
        var conn = new FakeConnection(ws.Auth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();
        await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "test-1.0" });
        return conn;
    }
}
