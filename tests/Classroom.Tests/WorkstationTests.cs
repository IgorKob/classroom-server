using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class WorkstationTests
{
    [Fact]
    public async Task Enroll_WithRegistrationKey_IsActiveInKeyClassroom_AndStoresOnlyTokenHash()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "1");
        var roomB = env.CreateClassroom("B", "2");
        var (keyId, key) = env.CreateRegistrationKey(roomA, ttlSeconds: 600, maxUses: 2);
        Assert.StartsWith("rk_", key);

        // the classroom is taken from the key, not from the (attacker supplied) body
        var enrolled = env.Enroll("pc-keyed", key, classroomId: roomB);
        Assert.Equal("active", enrolled.Status);
        Assert.Equal(roomA, enrolled.ClassroomId);
        Assert.StartsWith("ws_", enrolled.Token);

        var ws = env.Store.GetWorkstationById(enrolled.Id)!;
        Assert.Equal("active", ws.RegistrationStatus);
        Assert.Equal("active", ws.AdminStatus);
        Assert.Equal("key", ws.RegistrationMethod);
        Assert.Equal(roomA, ws.ClassroomId);
        Assert.Equal(Credentials.HashToken(enrolled.Token), ws.TokenHash);
        Assert.DoesNotContain(enrolled.Token, ws.TokenHash);
        Assert.Equal("10.0.0.1", ws.IpAddress);
        Assert.Equal("test-1.0", ws.ClientVersion);

        var listed = Json(env.Core.ListWorkstations(env.Admin)).EnumerateArray().Single(x => x.Text("id") == enrolled.Id);
        Assert.Equal("active", listed.Text("registrationStatus"));
        Assert.Equal(roomA, listed.Text("classroomId"));
        Assert.Equal("offline", listed.Text("availability"));

        var keyRecord = env.Store.ListRegistrationKeys().Single(k => k.Id == keyId);
        Assert.Equal(1, keyRecord.Uses);
        Assert.Equal(2, keyRecord.MaxUses);
        Assert.Equal(Credentials.HashToken(key), keyRecord.KeyHash);
        Assert.DoesNotContain(key, keyRecord.KeyHash);

        var auth = env.Core.Authenticate(enrolled.Token);
        Assert.NotNull(auth);
        Assert.True(auth!.Actor.IsWorkstation);
        Assert.Equal(enrolled.Id, auth.Actor.Id);

        // the key is multi-use, the second enrollment also succeeds and the third is rejected
        Assert.Equal("active", env.Enroll("pc-keyed-2", key).Status);
        env.ThrowsCode(() => env.Core.EnrollWorkstation(Json(new { name = "pc-keyed-3", registrationKey = key }), "10.0.0.2"),
            "REGISTRATION_KEY_INVALID");
    }

    [Fact]
    public void RegistrationKey_Expiry_UsesAndCreationValidation()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        env.ThrowsCode(() => env.Core.CreateRegistrationKey(env.Admin, Json(new { classroomId = room, ttlSeconds = 59 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateRegistrationKey(env.Admin, Json(new { classroomId = room, ttlSeconds = 2_592_001 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateRegistrationKey(env.Admin, Json(new { classroomId = room, maxUses = 0 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateRegistrationKey(env.Admin, Json(new { classroomId = room, maxUses = 10_001 })), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateRegistrationKey(env.Admin, Json(new { classroomId = "missing-room" })), "NOT_FOUND");

        var (keyId, key) = env.CreateRegistrationKey(room, ttlSeconds: 60, maxUses: 1);
        env.Clock.AdvanceSeconds(60); // expiresAt <= now
        env.ThrowsCode(() => env.Core.EnrollWorkstation(Json(new { name = "late-pc", registrationKey = key }), null), "REGISTRATION_KEY_INVALID");

        var listed = Json(env.Core.ListRegistrationKeys(env.Admin)).EnumerateArray().Single(k => k.Text("id") == keyId);
        Assert.Equal(0, listed.GetProperty("uses").GetInt32());
        Assert.Equal(env.Clock.Now, listed.Long("expiresAt"));

        // a fresh key is usable and accepts a whitespace-padded copy of the secret
        var fresh = env.CreateRegistrationKey(room, ttlSeconds: 60).Key;
        var enrolled = env.Enroll("padded-pc", "  " + fresh + "  ");
        Assert.Equal("active", enrolled.Status);

        env.ThrowsCode(() => env.Core.EnrollWorkstation(Json(new { name = "bogus-pc", registrationKey = "rk_not-a-real-key" }), null),
            "REGISTRATION_KEY_INVALID");
    }

    [Fact]
    public async Task Enroll_WithoutKey_IsPending_AndCannotUseWorkstationMessagesUntilApproved()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();

        var pending = env.Enroll("pending-pc", classroomId: room);
        Assert.Equal("pending", pending.Status);
        // an unkeyed agent cannot choose a classroom by putting it in the enrollment body
        Assert.Null(pending.ClassroomId);

        var ws = env.Store.GetWorkstationById(pending.Id)!;
        Assert.Equal("pending", ws.RegistrationStatus);
        Assert.Null(ws.ClassroomId);
        Assert.Equal("admin_approval", ws.RegistrationMethod);
        Assert.Equal("active", ws.AdminStatus);

        // a pending workstation can authenticate and connect, but gets the pending notice and is barred from work
        var auth = env.Core.Authenticate(pending.Token);
        Assert.NotNull(auth);
        Assert.True(auth!.Actor.IsWorkstation);
        var conn = new FakeConnection(auth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        var hello = conn.Last("hello");
        Assert.Equal("pending", hello.Payload.Text("registrationStatus"));
        Assert.Equal(ws.Id, hello.Payload.Text("subjectId"));
        Assert.Equal("workstation", hello.Payload.Text("subjectType"));
        conn.Clear();

        var helloEnvelope = await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "9.9" });
        Assert.Equal(ws.Id, conn.Last("enrollment.pending").Payload.Text("workstationId"));
        Assert.Equal(helloEnvelope.Id, conn.Last("enrollment.pending").ReplyTo);
        Assert.Equal(0, conn.Count("ready"));

        await env.Core.SendAsync(conn, "command.ack", new { commandId = "any" });
        Assert.Equal("ENROLLMENT_PENDING", conn.ErrorCode());

        await env.Core.SendAsync(conn, "heartbeat", new { });
        Assert.Single(conn.OfType("heartbeat.ack"));

        // the legacy approve endpoint stays admin-only; unknown ids are reported as not found
        env.CreateUser("approver_teacher", "teacher", room);
        var teacher = env.LoginAuth("approver_teacher", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.ApproveWorkstationAsync(teacher, pending.Id, Json(new { })).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.ApproveWorkstationAsync(env.Admin, "missing-ws", Json(new { })).GetAwaiter().GetResult(), "NOT_FOUND");

        conn.Clear();
        var approved = Json(await env.Core.ApproveWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = room })));
        Assert.Equal("active", approved.Text("registrationStatus"));
        Assert.Equal(room, approved.Text("classroomId"));
        Assert.Equal(1, conn.Count("enrollment.approved"));
        Assert.Equal(ws.Id, conn.Last("enrollment.approved").Payload.Text("workstationId"));
        Assert.Equal("active", conn.Last("enrollment.approved").Payload.Text("registrationStatus"));

        var evt = env.Store.ListEvents(0, 500, "workstation.approved").Single();
        Assert.Equal(room, evt.ClassroomId);
        Assert.Equal(ws.Id, evt.WorkstationId);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "workstation.approve" && a.TargetId == ws.Id);

        // after approval the workstation is fully usable: client.hello gets "ready"
        conn.Clear();
        await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "2.0", osInfo = "TestOS-2" });
        Assert.NotNull(conn.TryLast("ready"));
        Assert.Equal(0, conn.Count("enrollment.pending"));
        var updated = env.Store.GetWorkstationById(pending.Id)!;
        Assert.Equal("2.0", updated.ClientVersion);
        Assert.Equal("TestOS-2", updated.OsInfo);

        await env.Core.SendAsync(conn, "command.ack", new { commandId = "still-unknown" });
        Assert.Equal("NOT_FOUND", conn.ErrorCode());
    }

    [Fact]
    public async Task Approve_CanAssignClassroom_AndMakesPolicyEligible()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "1");
        var roomB = env.CreateClassroom("B", "2");
        var pending = env.Enroll("unassigned-pc"); // pending, no classroom at all

        var approved = Json(await env.Core.ApproveWorkstationAsync(env.Admin, pending.Id, Json(new { classroomId = roomB })));
        Assert.Equal("active", approved.Text("registrationStatus"));
        Assert.Equal(roomB, approved.Text("classroomId"));
        Assert.Equal(roomB, env.Store.GetWorkstationById(pending.Id)!.ClassroomId);
        Assert.NotNull(env.Core.Authenticate(pending.Token));

        // approving again with a different classroom reassigns it
        var moved = Json(await env.Core.ApproveWorkstationAsync(env.Admin, pending.Id, Json(new { classroomId = roomA })));
        Assert.Equal(roomA, moved.Text("classroomId"));
        env.ThrowsCode(() => env.Core.ApproveWorkstationAsync(env.Admin, pending.Id, Json(new { classroomId = "nope" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
    }

    [Fact]
    public void Enroll_ValidationFailure_MustNotBurnSingleUseRegistrationKey()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var key = env.CreateRegistrationKey(room, maxUses: 1).Key;

        // the body is invalid (no required "name"), so enrollment is rejected ...
        env.ThrowsCode(() => env.Core.EnrollWorkstation(Json(new { registrationKey = key, displayName = "NoName" }), "1.2.3.4"), "VALIDATION_ERROR");
        Assert.Equal(0, env.Store.ListRegistrationKeys().Single().Uses);

        // ... and the single-use key must still be redeemable by a valid enrollment
        var enrolled = env.Enroll("valid-after-failed-attempt", key);
        Assert.Equal("active", enrolled.Status);
        Assert.Equal(room, enrolled.ClassroomId);
    }

    [Fact]
    public async Task AttachConnection_ReplacesPreviousConnection_AndMarksWorkstationOnline()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-replace");
        env.Clock.AdvanceSeconds(4);

        var second = new FakeConnection(ws.Auth);
        await env.Core.AttachConnectionAsync(second.Connection);

        Assert.NotEmpty(ws.Connection.CloseReasons);
        Assert.Contains("заменён", ws.Connection.CloseReasons.Single());
        Assert.NotNull(second.TryLast("hello"));
        var hello = second.Last("hello");
        Assert.Equal("1.0", hello.Payload.Text("protocolVersion"));
        Assert.Equal(env.Clock.Now, hello.Payload.Long("serverTime"));
        Assert.Equal(1_000, hello.Payload.GetProperty("heartbeatIntervalMs").GetInt32());
        Assert.Equal(3_000, hello.Payload.GetProperty("heartbeatTimeoutMs").GetInt32());
        Assert.Equal(second.Connection.Id, hello.Payload.Text("connectionId"));
        Assert.Equal("active", hello.Payload.Text("registrationStatus"));

        var stored = env.Store.GetWorkstationById(ws.Id)!;
        Assert.Equal("online", stored.LastAvailability);
        Assert.Equal(env.Clock.Now, stored.LastSeenAt);
        var listed = Json(env.Core.ListWorkstations(env.Admin)).EnumerateArray().Single(x => x.Text("id") == ws.Id);
        Assert.Equal("online", listed.Text("availability"));
        Assert.Contains(env.Store.ListEvents(0, 200, "workstation.online"), e => e.WorkstationId == ws.Id);

        // detaching the superseded connection must not flip the live one offline
        await env.Core.DetachConnectionAsync(ws.Connection.Connection);
        Assert.Equal("online", env.Store.GetWorkstationById(ws.Id)!.LastAvailability);

        // detaching the current connection marks it offline and records history
        await env.Core.DetachConnectionAsync(second.Connection);
        Assert.Equal("offline", env.Store.GetWorkstationById(ws.Id)!.LastAvailability);
        Assert.Contains(env.Store.ListEvents(0, 500, "workstation.offline"), e => e.WorkstationId == ws.Id && e.ClassroomId == room);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "workstation.disconnect" && a.TargetId == ws.Id);

        // a fresh connection works again
        var third = new FakeConnection(ws.Auth);
        await env.Core.AttachConnectionAsync(third.Connection);
        Assert.Equal("online", env.Store.GetWorkstationById(ws.Id)!.LastAvailability);
    }

    [Fact]
    public async Task ClientHello_ReplacesModules_UpdatesClientInfo_AndPublishesEvent()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-modules");
        env.Clock.AdvanceSeconds(10);

        await env.Core.SendAsync(ws.Connection, "client.hello", new
        {
            clientVersion = "3.1.4",
            osInfo = "Windows 11",
            modules = new object[]
            {
                new { module = "power", version = "1.2.0", capabilities = new[] { "shutdown", "reboot" } },
                new { module = "inventory", version = "0.9.1" },
                new { module = "", version = "ignored-empty-module" },
                new { module = "no-version" },
            },
        });

        Assert.NotNull(ws.Connection.TryLast("ready"));
        var detail = Json(env.Core.GetWorkstation(env.Admin, ws.Id));
        Assert.Equal("3.1.4", detail.GetProperty("workstation").Text("clientVersion"));
        Assert.Equal("Windows 11", detail.GetProperty("workstation").Text("osInfo"));

        var modules = detail.GetProperty("modules").EnumerateArray().ToList();
        Assert.Equal(2, modules.Count);
        var power = modules.Single(m => m.Text("module") == "power");
        Assert.Equal("1.2.0", power.Text("version"));
        Assert.Equal(new[] { "shutdown", "reboot" }, power.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(env.Clock.Now, power.Long("reportedAt"));
        Assert.Equal("0.9.1", modules.Single(m => m.Text("module") == "inventory").Text("version"));

        var moduleEvent = env.Store.ListEvents(0, 500, "workstation.modules").Single(e => e.WorkstationId == ws.Id);
        Assert.Equal(room, moduleEvent.ClassroomId);
        Assert.Contains("\"power\"", moduleEvent.PayloadJson);

        // a second hello with a different module list replaces the first one completely
        await env.Core.SendAsync(ws.Connection, "client.hello", new
        {
            modules = new object[] { new { module = "inventory", version = "1.0.0" } },
        });
        var replaced = env.Store.GetModules(ws.Id);
        Assert.Single(replaced);
        Assert.Equal("inventory", replaced[0].Module);
        Assert.Equal("1.0.0", replaced[0].Version);
        Assert.Equal("3.1.4", env.Store.GetWorkstationById(ws.Id)!.ClientVersion); // omitted fields keep old values
        Assert.Equal(2, env.Store.ListEvents(0, 500, "workstation.modules").Count(e => e.WorkstationId == ws.Id));

        // modules are also visible for an authorized teacher and for the workstation itself
        var teacherId = env.CreateUser("modules_teacher", "teacher", room);
        var teacher = env.LoginAuth("modules_teacher", CoreEnv.UserLogin);
        Assert.Single(Json(env.Core.GetWorkstation(teacher, ws.Id)).GetProperty("modules").EnumerateArray());
        Assert.Single(Json(env.Core.GetWorkstation(ws.Auth, ws.Id)).GetProperty("modules").EnumerateArray());
        Assert.NotNull(teacherId);
    }

    [Fact]
    public async Task Heartbeat_UpdatesPresence_Acknowledges_AndTouchesSessions()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-heartbeat");
        var login = Json(env.Core.Login("admin", CoreEnv.AdminLogin, null, null));
        var adminToken = login.Text("token")!;
        var adminAuth = env.Core.Authenticate(adminToken)!;
        var userConn = await env.ConnectUserAsync(adminAuth);
        env.Clock.AdvanceSeconds(7);

        var wsBeat = await env.Core.SendAsync(ws.Connection, "heartbeat", new { });
        var wsAck = ws.Connection.Last("heartbeat.ack");
        Assert.Equal(wsBeat.Id, wsAck.ReplyTo);
        Assert.Equal(env.Clock.Now, wsAck.Payload.Long("at"));
        Assert.Equal(env.Clock.Now, ws.Connection.Connection.LastSeen);
        Assert.Equal(env.Clock.Now, env.Store.GetWorkstationById(ws.Id)!.LastSeenAt);
        Assert.Equal("online", env.Store.GetWorkstationById(ws.Id)!.LastAvailability);

        env.Clock.AdvanceSeconds(5);
        var userBeat = await env.Core.SendAsync(userConn, "heartbeat", new { });
        var userAck = userConn.Last("heartbeat.ack");
        Assert.Equal(userBeat.Id, userAck.ReplyTo);
        Assert.Equal(env.Clock.Now, userAck.Payload.Long("at"));
        Assert.Equal(env.Clock.Now, env.Store.GetSessionByTokenHash(Credentials.HashToken(adminToken))!.LastSeenAt);

        // a user client.hello returns ready and echoes the envelope id
        var hello = await env.Core.SendAsync(userConn, "client.hello", new { });
        Assert.Equal(hello.Id, userConn.Last("ready").ReplyTo);
        Assert.Equal(env.Clock.Now, userConn.Last("ready").Payload.Long("serverTime"));
    }

    [Fact]
    public async Task UpdateWorkstation_RevokeOrDisable_ClosesConnection_AndInvalidatesCredential()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-revoke");

        var revoked = Json(await env.Core.UpdateWorkstationAsync(env.Admin, ws.Id, Json(new { registrationStatus = "revoked" })));
        Assert.Equal("revoked", revoked.Text("registrationStatus"));
        Assert.NotEmpty(ws.Connection.CloseReasons);
        Assert.Null(env.Core.Authenticate(ws.Token));
        await env.ThrowsCodeAsync(() => env.Core.AttachConnectionAsync(new FakeConnection(ws.Auth).Connection), "FORBIDDEN");

        // a disabled workstation keeps its registration but cannot authenticate or connect
        var ws2 = await env.ActiveWorkstationAsync(room, "pc-disable");
        var disabled = Json(await env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { adminStatus = "disabled" })));
        Assert.Equal("disabled", disabled.Text("adminStatus"));
        Assert.NotEmpty(ws2.Connection.CloseReasons);
        Assert.Null(env.Core.Authenticate(ws2.Token));
        await env.ThrowsCodeAsync(() => env.Core.AttachConnectionAsync(new FakeConnection(ws2.Auth).Connection), "FORBIDDEN");

        // enabling it again restores authentication
        var enabled = Json(await env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { adminStatus = "active" })));
        Assert.Equal("active", enabled.Text("adminStatus"));
        Assert.NotNull(env.Core.Authenticate(ws2.Token));

        // validation and authorization
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { registrationStatus = "bogus" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { adminStatus = "bogus" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { classroomId = "missing" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, ws2.Id, Json(new { displayName = "" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, "missing", Json(new { displayName = "x" })).GetAwaiter().GetResult(), "NOT_FOUND");
        env.CreateUser("ws_admin_only", "teacher", room);
        var teacher = env.LoginAuth("ws_admin_only", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(teacher, ws2.Id, Json(new { adminStatus = "disabled" })).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.DeleteWorkstationAsync(teacher, ws2.Id).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.ApproveWorkstationAsync(teacher, ws2.Id, Json(new { })).GetAwaiter().GetResult(), "FORBIDDEN");
    }

    [Fact]
    public async Task DeleteWorkstation_ClosesConnection_AndRemovesItFromAllLists()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-delete");

        await env.Core.DeleteWorkstationAsync(env.Admin, ws.Id);

        Assert.NotEmpty(ws.Connection.CloseReasons);
        Assert.Null(env.Core.Authenticate(ws.Token));
        var stored = env.Store.GetWorkstationById(ws.Id)!;
        Assert.NotNull(stored.DeletedAt);
        Assert.Equal("revoked", stored.RegistrationStatus);
        Assert.DoesNotContain(Json(env.Core.ListWorkstations(env.Admin)).EnumerateArray(), w => w.Text("id") == ws.Id);
        env.ThrowsCode(() => env.Core.GetWorkstation(env.Admin, ws.Id), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.DeleteWorkstationAsync(env.Admin, ws.Id).GetAwaiter().GetResult(), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.UpdateWorkstationAsync(env.Admin, ws.Id, Json(new { displayName = "zombie" })).GetAwaiter().GetResult(), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.ApproveWorkstationAsync(env.Admin, ws.Id, Json(new { })).GetAwaiter().GetResult(), "NOT_FOUND");
        Assert.Contains(env.Store.ListEvents(0, 500, "workstation.deleted"), e => e.WorkstationId == ws.Id);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "workstation.delete" && a.TargetId == ws.Id);
    }

    [Fact]
    public async Task UnknownMessages_AndProtocolMismatch_ProduceProtocolErrors()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-errors");

        var unknown = await env.Core.SendAsync(ws.Connection, "does.not.exist", new { a = 1 });
        var error = ws.Connection.Last("error");
        Assert.Equal(unknown.Id, error.ReplyTo);
        Assert.Equal("UNKNOWN_MESSAGE", error.Payload.Text("code"));
        Assert.False(error.Payload.GetProperty("retryable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(error.Payload.Text("message")));

        // workstation connections cannot use user-only message types and vice versa
        await env.Core.SendAsync(ws.Connection, "subscribe", new { topics = new[] { "*" } });
        Assert.Equal("UNKNOWN_MESSAGE", ws.Connection.ErrorCode());

        var userConn = await env.ConnectUserAsync(env.Admin);
        await env.Core.SendAsync(userConn, "command.ack", new { commandId = "x" });
        Assert.Equal("UNKNOWN_MESSAGE", userConn.ErrorCode());
        await env.Core.SendAsync(userConn, "inventory.report", new { });
        Assert.Equal("UNKNOWN_MESSAGE", userConn.ErrorCode());

        // protocol version check happens before dispatch
        var badVersion = Envelope.Create("heartbeat") with { V = "0.9" };
        await env.Core.HandleMessageAsync(ws.Connection.Connection, badVersion);
        var versionError = ws.Connection.Last("error");
        Assert.Equal(badVersion.Id, versionError.ReplyTo);
        Assert.Equal("UNSUPPORTED_PROTOCOL", versionError.Payload.Text("code"));

        // payload validation errors use the same error envelope; command lookups happen before field validation
        await env.Core.SendAsync(ws.Connection, "command.progress", new { commandId = "x", progress = "not-a-number" });
        Assert.Equal("NOT_FOUND", ws.Connection.ErrorCode());
        await env.Core.SendAsync(ws.Connection, "diagnostic.report", new { message = "no code" });
        Assert.Equal("VALIDATION_ERROR", ws.Connection.ErrorCode());
    }

    [Fact]
    public async Task InventoryAndDiagnosticReports_ArePersisted_Acknowledged_AndPublishedAsEvents()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws = await env.ActiveWorkstationAsync(room, "pc-inventory");
        env.Clock.AdvanceSeconds(12);

        var hardware = Json(new { cpu = "x86_64", ramGb = 16 });
        var software = Json(new[] { new { name = "App", version = "1.0" } });
        var report = await env.Core.SendAsync(ws.Connection, "inventory.report", new { hardware, software });

        var ack = ws.Connection.Last("inventory.ack");
        Assert.Equal(report.Id, ack.ReplyTo);
        Assert.Equal(env.Clock.Now, ack.Payload.Long("receivedAt"));
        var expectedDigest = CanonicalJson.Hash(CanonicalJson.Normalize(
            "{\"hardware\":" + hardware.GetRawText() + ",\"software\":" + software.GetRawText() + "}"));
        Assert.Equal(expectedDigest, ack.Payload.Text("sha256"));

        var inventory = env.Store.GetInventory(ws.Id);
        Assert.NotNull(inventory);
        Assert.Equal(expectedDigest, inventory!.Sha256);
        Assert.Equal(env.Clock.Now, inventory.ReceivedAt);
        Assert.Equal(hardware.GetRawText(), inventory.HardwareJson);
        Assert.Equal(software.GetRawText(), inventory.SoftwareJson);
        var inventoryEvent = env.Store.ListEvents(0, 500, "inventory.updated").Single(e => e.WorkstationId == ws.Id);
        Assert.Equal(room, inventoryEvent.ClassroomId);
        Assert.Equal(expectedDigest, JsonDocument.Parse(inventoryEvent.PayloadJson).RootElement.Text("sha256"));

        // a new report overwrites the snapshot and yields a different digest
        env.Clock.AdvanceSeconds(1);
        await env.Core.SendAsync(ws.Connection, "inventory.report", new { hardware = new { cpu = "arm64" }, software = Array.Empty<object>() });
        var second = env.Store.GetInventory(ws.Id)!;
        Assert.NotEqual(expectedDigest, second.Sha256);
        Assert.Equal(env.Clock.Now, second.ReceivedAt);
        Assert.Equal(2, env.Store.ListEvents(0, 500, "inventory.updated").Count(e => e.WorkstationId == ws.Id));

        // diagnostic reports: severity defaults to warning, data is stored and echoed in the event
        var diagnostic = await env.Core.SendAsync(ws.Connection, "diagnostic.report",
            new { severity = "error", code = "DISK_FULL", message = "no space left", data = new { freeBytes = 0 } });
        var diagAck = ws.Connection.Last("diagnostic.ack");
        Assert.Equal(diagnostic.Id, diagAck.ReplyTo);
        Assert.Equal(env.Clock.Now, diagAck.Payload.Long("receivedAt"));
        var diagEvent = env.Store.ListEvents(0, 500, "diagnostic.warning").Last();
        Assert.Equal("error", diagEvent.Severity);
        Assert.Equal(ws.Id, diagEvent.WorkstationId);
        Assert.Equal(room, diagEvent.ClassroomId);
        var diagPayload = JsonDocument.Parse(diagEvent.PayloadJson).RootElement;
        Assert.Equal("DISK_FULL", diagPayload.Text("code"));
        Assert.Equal("no space left", diagPayload.Text("message"));
        Assert.Equal("error", diagPayload.Text("severity"));
        Assert.Equal(0, diagPayload.GetProperty("data").GetProperty("freeBytes").GetInt32());
        Assert.Equal(1, env.Scalar($"SELECT count(*) FROM diagnostic_events WHERE workstation_id='{ws.Id}'"));

        await env.Core.SendAsync(ws.Connection, "diagnostic.report", new { code = "LOW_BATTERY" });
        var defaultEvent = env.Store.ListEvents(0, 500, "diagnostic.warning").Last();
        Assert.Equal("warning", defaultEvent.Severity);
        Assert.Equal(2, env.Scalar($"SELECT count(*) FROM diagnostic_events WHERE workstation_id='{ws.Id}'"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "inventory.report" && a.TargetId == ws.Id);
    }

    [Fact]
    public async Task GetWorkstation_ForWorkstationAuth_IsRestrictedToItself_AndIncludesModulesAndLease()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var ws1 = await env.ActiveWorkstationAsync(room, "pc-self");
        var ws2 = await env.ActiveWorkstationAsync(room, "pc-other");

        var own = Json(env.Core.GetWorkstation(ws1.Auth, ws1.Id));
        Assert.Equal(ws1.Id, own.GetProperty("workstation").Text("id"));
        Assert.Equal(JsonValueKind.Null, own.GetProperty("lease").ValueKind);
        Assert.True(own.GetProperty("modules").GetArrayLength() == 0);

        env.ThrowsCode(() => env.Core.GetWorkstation(ws1.Auth, ws2.Id), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.GetWorkstation(null, ws1.Id), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.GetWorkstation(ws1.Auth, "missing"), "FORBIDDEN");
    }
}
