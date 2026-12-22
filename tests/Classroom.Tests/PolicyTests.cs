using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class PolicyTests
{
    private static async Task<string> CreatePolicyAsync(CoreEnv env, string type, string name, object parameters,
        int schemaVersion = 1)
    {
        var policy = Json(await env.Core.CreatePolicyAsync(env.Admin, Json(new
        {
            type, name, description = "test policy", parameters, schemaVersion,
        })));
        return policy.Text("id")!;
    }

    private static async Task<string> AssignAsync(CoreEnv env, AuthContext auth, string policyId, string targetType,
        string targetId, int priority = 0, long? validFrom = null, long? expiresAt = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["targetType"] = targetType, ["targetId"] = targetId, ["priority"] = priority,
        };
        if (validFrom is not null) body["validFrom"] = validFrom;
        if (expiresAt is not null) body["expiresAt"] = expiresAt;
        var assignment = Json(await env.Core.AssignPolicyAsync(auth, policyId, Json(body)));
        return assignment.Text("id")!;
    }

    private static string HashOf(object parameters) => CanonicalJson.Hash(CanonicalJson.Normalize(Json(parameters).GetRawText()));

    private static JsonElement? StateOf(CoreEnv env, string workstationId, string policyType = "wallpaper") =>
        Json(env.Core.GetPolicyStates(env.Admin, workstationId)).EnumerateArray()
            .Where(s => s.Text("policyType") == policyType).Select(s => (JsonElement?)s).SingleOrDefault();

    private static async Task HeartbeatAllAsync(ClassroomFixture f)
    {
        foreach (var ws in new[] { f.WsA1, f.WsA2, f.WsB1 })
            if (ws.Connection.Connection.Closed == 0)
                await f.Core.SendAsync(ws.Connection, "heartbeat", new { });
    }

    private static async Task<FakeConnection> ReconnectAsync(CoreEnv env, ConnectedWorkstation ws)
    {
        var conn = new FakeConnection(ws.Auth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();
        await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "test-1.0" });
        return conn;
    }

    [Fact]
    public async Task CreatePolicy_StoresCanonicalRevision_HashAndAudit_AndValidatesInput()
    {
        using var env = new CoreEnv();
        var created = Json(await env.Core.CreatePolicyAsync(env.Admin, Json(new
        {
            type = "wallpaper", name = "Обои по умолчанию", description = "desc",
            parameters = new { b = 2, a = 1 }, schemaVersion = 2,
        })));
        var id = created.Text("id")!;
        var hash = HashOf(new { a = 1, b = 2 });
        Assert.Equal("wallpaper", created.Text("type"));
        Assert.Equal("Обои по умолчанию", created.Text("name"));
        Assert.Equal("desc", created.Text("description"));
        Assert.Equal(env.Admin.Actor.Id, created.Text("authorId"));
        Assert.Equal(1, created.GetProperty("currentRevision").GetInt32());
        Assert.Equal(2, created.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("{\"a\":1,\"b\":2}", created.GetProperty("parameters").GetRawText());
        Assert.Equal(hash, created.Text("sha256"));
        Assert.Equal(env.Clock.Now, created.Long("createdAt"));
        Assert.Equal(1, created.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("deletedAt").ValueKind);

        var detail = Json(env.Core.GetPolicy(env.Admin, id));
        Assert.Equal(hash, detail.GetProperty("policy").Text("sha256"));
        var revisions = detail.GetProperty("revisions").EnumerateArray().ToList();
        var revision = Assert.Single(revisions);
        Assert.Equal(1, revision.GetProperty("revision").GetInt32());
        Assert.Equal(2, revision.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(hash, revision.Text("sha256"));
        Assert.Equal("{\"a\":1,\"b\":2}", revision.GetProperty("parameters").GetRawText());
        Assert.Equal(env.Admin.Actor.Id, revision.Text("createdBy"));
        Assert.Equal(env.Clock.Now, revision.Long("createdAt"));

        Assert.Single(Json(env.Core.ListPolicies(env.Admin)).EnumerateArray());
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.create" && a.TargetId == id);

        // validation and authorization
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { name = "x" })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { type = "wallpaper" })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { type = "wallpaper", name = "x", parameters = new[] { 1 } })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { type = "wallpaper", name = "x", schemaVersion = 0 })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { type = new string('t', 65), name = "x" })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(env.Admin, Json(new { type = "wallpaper", name = new string('n', 129) })), "VALIDATION_ERROR");
        env.CreateUser("policy_teacher", "teacher");
        var teacher = env.LoginAuth("policy_teacher", CoreEnv.UserLogin);
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(teacher, Json(new { type = "wallpaper", name = "x" })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.CreatePolicyAsync(null, Json(new { type = "wallpaper", name = "x" })), "AUTH_INVALID");

        // the default parameter set is an empty object
        var empty = Json(await env.Core.CreatePolicyAsync(env.Admin, Json(new { type = "lockdown", name = "Empty" })));
        Assert.Equal("{}", empty.GetProperty("parameters").GetRawText());
        Assert.Equal(CanonicalJson.Hash("{}"), empty.Text("sha256"));
    }

    [Fact]
    public async Task AssignClassroomPolicy_SendsDesiredToActiveWorkstations_AndAppliedReportClosesTheLoop()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var parameters = new { url = "a.png", mode = "fill" };
        var hash = HashOf(parameters);
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Wallpaper A", parameters);
        var now = env.Clock.Now;

        var assignmentId = await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);

        var desired = f.WsA1.Connection.Last("policy.desired");
        Assert.Equal("wallpaper", desired.Payload.Text("policyType"));
        Assert.Equal(hash, desired.Payload.Text("desiredHash"));
        Assert.False(desired.Payload.GetProperty("conflict").GetBoolean());
        Assert.False(desired.Payload.GetProperty("unassigned").GetBoolean());
        Assert.Equal(policyId, desired.Payload.Text("policyId"));
        Assert.Equal(now, desired.Payload.Long("at"));
        Assert.Equal(parameters.url, desired.Payload.GetProperty("desired").Text("url"));
        Assert.Equal(parameters.mode, desired.Payload.GetProperty("desired").Text("mode"));
        Assert.Equal(hash, f.WsA2.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        Assert.Empty(f.WsB1.Connection.OfType("policy.desired")); // classroom B is not targeted

        var state = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("pending", state.Text("status"));
        Assert.Equal(hash, state.Text("desiredHash"));
        Assert.Equal("{\"mode\":\"fill\",\"url\":\"a.png\"}", state.GetProperty("desired").GetRawText());
        Assert.Equal(now, state.Long("desiredAt"));
        Assert.Equal(JsonValueKind.Null, state.GetProperty("reported").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("reportedHash").ValueKind);
        Assert.Null(StateOf(env, f.WsB1.Id));

        var assignments = Json(env.Core.ListAssignments(env.Admin, policyId)).EnumerateArray().ToList();
        var assignment = Assert.Single(assignments);
        Assert.Equal(assignmentId, assignment.Text("id"));
        Assert.Equal("classroom", assignment.Text("targetType"));
        Assert.Equal(f.RoomA, assignment.Text("targetId"));
        Assert.Equal(now, assignment.Long("createdAt"));
        Assert.Equal(JsonValueKind.Null, assignment.GetProperty("revokedAt").ValueKind);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.assign" && a.TargetId == assignmentId);

        // the agent confirms it applied exactly the desired state
        env.Clock.AdvanceSeconds(1);
        var reportEnv = await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new
        {
            policyType = "wallpaper", desiredHash = hash, reported = new { mode = "fill", url = "a.png" },
        });
        var ack = f.WsA1.Connection.Last("policy.report.ack");
        Assert.Equal(reportEnv.Id, ack.ReplyTo);
        Assert.Equal("applied", ack.Payload.Text("status"));
        Assert.Equal(hash, ack.Payload.Text("reportedHash"));
        Assert.Equal(hash, ack.Payload.Text("desiredHash"));

        var applied = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("applied", applied.Text("status"));
        Assert.Equal(hash, applied.Text("reportedHash"));
        Assert.Equal(env.Clock.Now, applied.Long("reportedAt"));
        Assert.Equal(JsonValueKind.Null, applied.GetProperty("error").ValueKind);
        var evt = env.Store.ListEvents(0, 500, "policy.report").Single(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal(f.RoomA, evt.ClassroomId);
        Assert.Equal("info", evt.Severity);
        var evtPayload = JsonDocument.Parse(evt.PayloadJson).RootElement;
        Assert.Equal("applied", evtPayload.Text("status"));
        Assert.Equal("wallpaper", evtPayload.Text("policyType"));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "policy.report" && a.TargetId == f.WsA1.Id);
        Assert.Equal("success", audit.Result);
        Assert.Equal("workstation", audit.ActorType);

        // a periodic recompute with an unchanged desired state does not spam the workstation
        f.WsA1.Connection.Clear();
        env.Clock.AdvanceSeconds(2);
        await HeartbeatAllAsync(f);
        await env.Core.SweepAsync();
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
    }

    [Fact]
    public async Task PolicyReport_DriftAndError_BecomeWarningEvents_ThenCanBecomeAppliedAgain()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var parameters = new { url = "a.png" };
        var hash = HashOf(parameters);
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Wallpaper", parameters);
        await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        var ws = f.WsA1.Connection;
        ws.Clear();

        // reported state differs from desired -> drift
        await env.Core.SendAsync(ws, "policy.report", new { policyType = "wallpaper", desiredHash = hash, reported = new { url = "b.png" } });
        Assert.Equal("drift", ws.Last("policy.report.ack").Payload.Text("status"));
        var drift = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("drift", drift.Text("status"));
        Assert.NotEqual(hash, drift.Text("reportedHash"));
        Assert.Equal("{\"url\":\"b.png\"}", drift.GetProperty("reported").GetRawText());
        Assert.Equal(hash, drift.Text("desiredHash")); // desired is not overwritten by drift
        var driftEvent = env.Store.ListEvents(0, 500, "policy.report").Last(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal("warning", driftEvent.Severity);
        Assert.Equal("drift", JsonDocument.Parse(driftEvent.PayloadJson).RootElement.Text("status"));

        // reporting the desired state again makes it applied
        env.Clock.AdvanceSeconds(1);
        await env.Core.SendAsync(ws, "policy.report", new { policyType = "wallpaper", desiredHash = hash, reported = new { url = "a.png" } });
        Assert.Equal("applied", ws.Last("policy.report.ack").Payload.Text("status"));
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));

        // an explicit error wins over the reported hash comparison
        env.Clock.AdvanceSeconds(1);
        await env.Core.SendAsync(ws, "policy.report", new
        {
            policyType = "wallpaper", desiredHash = hash, reported = new { url = "a.png" }, error = "access denied",
        });
        var errorAck = ws.Last("policy.report.ack");
        Assert.Equal("error", errorAck.Payload.Text("status"));
        var errored = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("error", errored.Text("status"));
        Assert.Equal("access denied", errored.Text("error"));
        var errorEvent = env.Store.ListEvents(0, 500, "policy.report").Last(e => e.WorkstationId == f.WsA1.Id);
        Assert.Equal("warning", errorEvent.Severity);
        var failedAudit = env.Store.ListAudit(500).First(a => a.Action == "policy.report" && a.Result == "failed");
        Assert.Equal("access denied", failedAudit.Error);
    }

    [Fact]
    public async Task PolicyReport_RejectsStaleOrUnknownDesiredState()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var parameters = new { url = "a.png" };
        var hash = HashOf(parameters);
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Wallpaper", parameters);
        await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        var ws = f.WsA1.Connection;

        async Task ExpectError(object payload, string code)
        {
            var before = ws.Count("error");
            await env.Core.SendAsync(ws, "policy.report", payload);
            Assert.Equal(before + 1, ws.Count("error"));
            Assert.Equal(code, ws.Last("error").Payload.Text("code"));
        }

        await ExpectError(new { policyType = "wallpaper", desiredHash = "", reported = new { url = "a.png" } }, "DESIRED_MISMATCH");
        await ExpectError(new { policyType = "wallpaper", desiredHash = new string('f', 64), reported = new { url = "a.png" } }, "DESIRED_MISMATCH");
        await ExpectError(new { policyType = "no-such-type", desiredHash = hash, reported = new { } }, "NOT_FOUND");
        await ExpectError(new { desiredHash = hash, reported = new { } }, "VALIDATION_ERROR");
        Assert.Equal("pending", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        Assert.Equal(JsonValueKind.Null, StateOf(env, f.WsA1.Id)!.Value.GetProperty("reportedAt").ValueKind);

        // a workstation from another classroom has no desired state at all
        await env.Core.SendAsync(f.WsB1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = hash, reported = new { url = "a.png" } });
        Assert.Equal("NOT_FOUND", f.WsB1.Connection.ErrorCode());
    }

    [Fact]
    public async Task UpdatePolicy_AddsRevision_SendsNewDesired_AndResetsStateToPending()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var first = new { url = "a.png", mode = "fill" };
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Wallpaper", first);
        await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        var hash1 = HashOf(first);
        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = hash1, reported = first });
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        f.WsA1.Connection.Clear();
        f.WsA2.Connection.Clear();
        env.Clock.AdvanceSeconds(1);

        var second = new { url = "b.png", mode = "fit" };
        var updated = Json(await env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { name = "Wallpaper v2", parameters = second })));
        var hash2 = HashOf(second);
        Assert.Equal(2, updated.GetProperty("currentRevision").GetInt32());
        Assert.Equal("Wallpaper v2", updated.Text("name"));
        Assert.Equal(hash2, updated.Text("sha256"));
        Assert.Equal(env.Store.GetPolicy(policyId)!.Version, updated.GetProperty("version").GetInt32()); // response must carry the fresh version
        Assert.NotEqual(hash1, hash2);

        var desired = f.WsA1.Connection.Last("policy.desired");
        Assert.Equal(hash2, desired.Payload.Text("desiredHash"));
        Assert.Equal("b.png", desired.Payload.GetProperty("desired").Text("url"));
        Assert.Equal(policyId, desired.Payload.Text("policyId"));
        Assert.Equal(hash2, f.WsA2.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        var pending = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("pending", pending.Text("status"));
        Assert.Equal(hash2, pending.Text("desiredHash"));
        Assert.Equal(env.Clock.Now, pending.Long("desiredAt"));

        var detail = Json(env.Core.GetPolicy(env.Admin, policyId));
        var revisions = detail.GetProperty("revisions").EnumerateArray().ToList();
        Assert.Equal(2, revisions.Count);
        Assert.Equal(2, revisions[0].GetProperty("revision").GetInt32());
        Assert.Equal(hash2, revisions[0].Text("sha256"));
        Assert.Equal(1, revisions[1].GetProperty("revision").GetInt32());
        Assert.Equal(hash1, revisions[1].Text("sha256"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.update" && a.TargetId == policyId);

        // report against the old revision is rejected, against the new one accepted
        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = hash1, reported = first });
        Assert.Equal("DESIRED_MISMATCH", f.WsA1.Connection.ErrorCode());
        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = hash2, reported = second });
        Assert.Equal("applied", f.WsA1.Connection.Last("policy.report.ack").Payload.Text("status"));

        // renaming without touching parameters neither adds a revision nor re-sends desired state
        f.WsA1.Connection.Clear();
        env.Clock.AdvanceSeconds(1);
        var renamed = Json(await env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { name = "Renamed" })));
        Assert.Equal(2, renamed.GetProperty("currentRevision").GetInt32());
        Assert.Equal(2, Json(env.Core.GetPolicy(env.Admin, policyId)).GetProperty("revisions").GetArrayLength());
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));

        // type is immutable, unknown policies are 404, everyone non-admin is forbidden
        await env.ThrowsCodeAsync(() => env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { type = "lockdown" })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.UpdatePolicyAsync(env.Admin, "missing-policy", Json(new { name = "x" })), "NOT_FOUND");
        env.CreateUser("policy_teacher", "teacher", f.RoomA);
        var teacher = env.LoginAuth("policy_teacher", CoreEnv.UserLogin);
        await env.ThrowsCodeAsync(() => env.Core.UpdatePolicyAsync(teacher, policyId, Json(new { name = "x" })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.DeletePolicyAsync(teacher, policyId), "FORBIDDEN");
    }

    [Fact]
    public async Task PolicyPriority_AndWorkstationOverrides_SelectTheRightDesiredState()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var low = new { v = "classroom-low" };
        var high = new { v = "classroom-high" };
        var workstation = new { v = "workstation" };
        var workstationHigh = new { v = "workstation-high" };
        var pHigh = await CreatePolicyAsync(env, "wallpaper", "High", high);
        var pLow = await CreatePolicyAsync(env, "wallpaper", "Low", low);
        var pWorkstation = await CreatePolicyAsync(env, "wallpaper", "Workstation", workstation);
        var pWorkstationHigh = await CreatePolicyAsync(env, "wallpaper", "WorkstationHigh", workstationHigh);

        await AssignAsync(env, env.Admin, pLow, "classroom", f.RoomA, priority: 0);
        Assert.Equal(HashOf(low), f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));

        // higher priority among classroom-level assignments wins
        await AssignAsync(env, env.Admin, pHigh, "classroom", f.RoomA, priority: 50);
        Assert.Equal(HashOf(high), f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        Assert.Equal(pHigh, f.WsA1.Connection.Last("policy.desired").Payload.Text("policyId"));
        Assert.Equal(HashOf(high), StateOf(env, f.WsA1.Id)!.Value.Text("desiredHash"));
        Assert.Equal(HashOf(high), StateOf(env, f.WsA2.Id)!.Value.Text("desiredHash"));

        // a workstation-level assignment beats any classroom-level assignment, even with lower priority
        await AssignAsync(env, env.Admin, pWorkstation, "workstation", f.WsA1.Id, priority: -100);
        Assert.Equal(HashOf(workstation), f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        Assert.Equal(pWorkstation, f.WsA1.Connection.Last("policy.desired").Payload.Text("policyId"));
        Assert.Equal(HashOf(workstation), StateOf(env, f.WsA1.Id)!.Value.Text("desiredHash"));
        // the other workstation in the same classroom is unaffected
        Assert.Equal(HashOf(high), StateOf(env, f.WsA2.Id)!.Value.Text("desiredHash"));

        // priority applies among workstation-level assignments too
        await AssignAsync(env, env.Admin, pWorkstationHigh, "workstation", f.WsA1.Id, priority: 100);
        Assert.Equal(HashOf(workstationHigh), f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        Assert.Equal(pWorkstationHigh, f.WsA1.Connection.Last("policy.desired").Payload.Text("policyId"));

        // different policy types are computed independently
        var otherParameters = new { enabled = true };
        var other = await CreatePolicyAsync(env, "lockdown", "Lockdown", otherParameters);
        await AssignAsync(env, env.Admin, other, "classroom", f.RoomA);
        Assert.Equal(HashOf(otherParameters), StateOf(env, f.WsA1.Id, "lockdown")!.Value.Text("desiredHash"));
        Assert.Equal(HashOf(workstationHigh), StateOf(env, f.WsA1.Id, "wallpaper")!.Value.Text("desiredHash"));
        Assert.Equal(HashOf(otherParameters), StateOf(env, f.WsA2.Id, "lockdown")!.Value.Text("desiredHash"));
    }

    [Fact]
    public async Task SamePriorityConflictingPolicies_CreateConflictState_ThenRevokingOneResolvesIt()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var a = new { v = "a" };
        var b = new { v = "b" };
        var pa = await CreatePolicyAsync(env, "wallpaper", "A", a);
        var pb = await CreatePolicyAsync(env, "wallpaper", "B", b);
        await AssignAsync(env, env.Admin, pa, "classroom", f.RoomA, priority: 5);
        f.WsA1.Connection.Clear();

        var conflictAssignment = await AssignAsync(env, env.Admin, pb, "classroom", f.RoomA, priority: 5);

        var conflict = f.WsA1.Connection.Last("policy.desired");
        Assert.True(conflict.Payload.GetProperty("conflict").GetBoolean());
        Assert.False(conflict.Payload.GetProperty("unassigned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, conflict.Payload.GetProperty("desired").ValueKind);
        Assert.Equal("", conflict.Payload.Text("desiredHash"));
        var candidates = conflict.Payload.GetProperty("candidates").EnumerateArray().ToList();
        Assert.Equal(2, candidates.Count);
        Assert.Equal(new[] { pa, pb }.OrderBy(x => x), candidates.Select(c => c.Text("policyId")!).OrderBy(x => x));

        var state = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("conflict", state.Text("status"));
        Assert.Equal("", state.Text("desiredHash"));
        Assert.Equal("{}", state.GetProperty("desired").GetRawText());
        Assert.Equal("conflict", StateOf(env, f.WsA2.Id)!.Value.Text("status"));

        // conflict is not re-broadcast on every recompute
        f.WsA1.Connection.Clear();
        env.Clock.AdvanceSeconds(2);
        await HeartbeatAllAsync(f);
        await env.Core.SweepAsync();
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));

        // a report while in conflict is rejected (there is no desired hash to confirm)
        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = "", reported = a });
        Assert.Equal("DESIRED_MISMATCH", f.WsA1.Connection.ErrorCode());

        // revoking one of the conflicting assignments resolves the conflict in favour of the remaining policy
        await env.Core.RevokeAssignmentAsync(env.Admin, conflictAssignment);
        var resolved = f.WsA1.Connection.Last("policy.desired");
        Assert.False(resolved.Payload.GetProperty("conflict").GetBoolean());
        Assert.Equal(HashOf(a), resolved.Payload.Text("desiredHash"));
        Assert.Equal(pa, resolved.Payload.Text("policyId"));
        var pending = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("pending", pending.Text("status"));
        Assert.Equal(HashOf(a), pending.Text("desiredHash"));

        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = HashOf(a), reported = a });
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));

        // same priority with identical parameters is not a conflict and does not change the applied state
        f.WsA1.Connection.Clear();
        var aCopy = await CreatePolicyAsync(env, "wallpaper", "A copy", a);
        await AssignAsync(env, env.Admin, aCopy, "classroom", f.RoomA, priority: 5);
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
    }

    [Fact]
    public async Task PolicyValidityWindow_DefersDesiredUntilValidFrom_AndUnassignsAfterExpiry()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var parameters = new { v = "timed" };
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Timed", parameters);
        var t0 = env.Clock.Now;
        var hash = HashOf(parameters);

        var assignmentId = await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA, validFrom: t0 + 10_000, expiresAt: t0 + 20_000);
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));
        Assert.Null(StateOf(env, f.WsA1.Id));

        env.Clock.AdvanceSeconds(9);
        await HeartbeatAllAsync(f);
        await env.Core.SweepAsync();
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));
        Assert.Null(StateOf(env, f.WsA1.Id));

        env.Clock.AdvanceSeconds(1); // validFrom reached
        await HeartbeatAllAsync(f);
        await env.Core.SweepAsync();
        var desired = f.WsA1.Connection.Last("policy.desired");
        Assert.Equal(hash, desired.Payload.Text("desiredHash"));
        Assert.Equal(policyId, desired.Payload.Text("policyId"));
        Assert.Equal("pending", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        Assert.Equal(env.Clock.Now, StateOf(env, f.WsA1.Id)!.Value.Long("desiredAt"));

        await env.Core.SendAsync(f.WsA1.Connection, "policy.report", new { policyType = "wallpaper", desiredHash = hash, reported = parameters });
        Assert.Equal("applied", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        f.WsA1.Connection.Clear();

        env.Clock.AdvanceSeconds(10); // expiresAt reached
        await HeartbeatAllAsync(f);
        await env.Core.SweepAsync();
        var unassigned = f.WsA1.Connection.Last("policy.desired");
        Assert.True(unassigned.Payload.GetProperty("unassigned").GetBoolean());
        Assert.False(unassigned.Payload.GetProperty("conflict").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unassigned.Payload.GetProperty("desired").ValueKind);
        Assert.Equal("", unassigned.Payload.Text("desiredHash"));
        var state = StateOf(env, f.WsA1.Id)!.Value;
        Assert.Equal("unassigned", state.Text("status"));
        Assert.Equal("", state.Text("desiredHash"));
        Assert.Equal("{}", state.GetProperty("desired").GetRawText());
        // the expired assignment row is retained for history and still reports its validity window
        var assignment = Json(env.Core.ListAssignments(env.Admin, policyId)).EnumerateArray().Single(a => a.Text("id") == assignmentId);
        Assert.Equal(t0 + 10_000, assignment.Long("validFrom"));
        Assert.Equal(t0 + 20_000, assignment.Long("expiresAt"));
        Assert.Equal(JsonValueKind.Null, assignment.GetProperty("revokedAt").ValueKind);
    }

    [Fact]
    public async Task AssignPolicy_Validation_AndTeacherLeaseRules()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("policy_teacher", "teacher", f.RoomA);
        var teacher = env.LoginAuth("policy_teacher", CoreEnv.UserLogin);
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Policy", new { v = 1 });
        var now = env.Clock.Now;

        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = f.RoomA, priority = 1001 })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = f.RoomA, priority = -1001 })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = f.RoomA, expiresAt = now })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = f.RoomA, validFrom = now + 1000, expiresAt = now + 1000 })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "user", targetId = f.RoomA })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = "missing-room" })), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, "missing-policy", Json(new { targetType = "classroom", targetId = f.RoomA })), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(teacher, policyId, Json(new { targetType = "classroom", targetId = f.RoomA })), "LEASE_REQUIRED");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(teacher, policyId, Json(new { targetType = "classroom", targetId = f.RoomB })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(teacher, policyId, Json(new { targetType = "workstation", targetId = f.WsA1.Id })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(f.TeacherBAuth, policyId, Json(new { targetType = "classroom", targetId = f.RoomA })), "FORBIDDEN");

        // an admin may assign to any workstation or classroom without a lease
        await AssignAsync(env, env.Admin, policyId, "workstation", f.WsA2.Id, priority: 7);
        var adminAssignment = await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        Assert.NotEmpty(adminAssignment);

        // a teacher with a lease on the classroom can assign and revoke
        await f.AcquireLeaseAsync(teacher, f.RoomA, 3600);
        var teacherPolicy = await CreatePolicyAsync(env, "lockdown", "Teacher policy", new { locked = true });
        var teacherAssignment = await AssignAsync(env, teacher, teacherPolicy, "classroom", f.RoomA);
        Assert.NotEmpty(teacherAssignment);

        await env.Core.ReleaseLeaseAsync(teacher, f.RoomA);
        await env.ThrowsCodeAsync(() => env.Core.RevokeAssignmentAsync(teacher, teacherAssignment), "LEASE_REQUIRED");
        await f.AcquireLeaseAsync(teacher, f.RoomA, 3600);
        await env.Core.RevokeAssignmentAsync(teacher, teacherAssignment);
        await env.Core.RevokeAssignmentAsync(teacher, teacherAssignment); // idempotent
        var revoked = Json(env.Core.ListAssignments(env.Admin, teacherPolicy)).EnumerateArray().Single(a => a.Text("id") == teacherAssignment);
        Assert.Equal(env.Clock.Now, revoked.Long("revokedAt"));
        await env.ThrowsCodeAsync(() => env.Core.RevokeAssignmentAsync(env.Admin, "missing-assignment"), "NOT_FOUND");
    }

    [Fact]
    public async Task RevokeAndDeletePolicy_Unassigns_AndRestorePolicy_Reapplies()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA2: false, connectB1: false);
        using var env = f.Env;
        var parameters = new { v = "x" };
        var hash = HashOf(parameters);
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Policy", parameters);
        var assignmentId = await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        Assert.Equal(hash, f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        f.WsA1.Connection.Clear();

        // revoke: the workstation is told to drop the policy
        env.Clock.AdvanceSeconds(1);
        await env.Core.RevokeAssignmentAsync(env.Admin, assignmentId);
        var revokeMsg = f.WsA1.Connection.Last("policy.desired");
        Assert.True(revokeMsg.Payload.GetProperty("unassigned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, revokeMsg.Payload.GetProperty("desired").ValueKind);
        Assert.Equal("unassigned", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        var storedAssignment = Json(env.Core.ListAssignments(env.Admin, policyId)).EnumerateArray().Single(a => a.Text("id") == assignmentId);
        Assert.Equal(env.Clock.Now, storedAssignment.Long("revokedAt"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.unassign" && a.TargetId == assignmentId);
        f.WsA1.Connection.Clear();
        await env.Core.RevokeAssignmentAsync(env.Admin, assignmentId); // idempotent, no second unassign message
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));
        // ListAssignments without policy filter only returns allowed/visible rows (include revocations for admin)
        Assert.Contains(Json(env.Core.ListAssignments(env.Admin)).EnumerateArray(), a => a.Text("id") == assignmentId && a.Text("revokedAt") is not null);

        // assign again, then delete the policy entirely
        await AssignAsync(env, env.Admin, policyId, "classroom", f.RoomA);
        Assert.Equal(hash, f.WsA1.Connection.Last("policy.desired").Payload.Text("desiredHash"));
        f.WsA1.Connection.Clear();
        env.Clock.AdvanceSeconds(1);
        await env.Core.DeletePolicyAsync(env.Admin, policyId);

        var deleted = Json(env.Core.GetPolicy(env.Admin, policyId)).GetProperty("policy");
        Assert.Equal(env.Clock.Now, deleted.Long("deletedAt"));
        Assert.True(Json(env.Core.ListPolicies(env.Admin)).EnumerateArray().All(p => p.Text("id") != policyId));
        Assert.Contains(Json(env.Core.ListPolicies(env.Admin, includeDeleted: true)).EnumerateArray(), p => p.Text("id") == policyId);
        Assert.True(f.WsA1.Connection.Last("policy.desired").Payload.GetProperty("unassigned").GetBoolean());
        Assert.Equal("unassigned", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        await env.ThrowsCodeAsync(() => env.Core.DeletePolicyAsync(env.Admin, policyId), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { name = "x" })), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.AssignPolicyAsync(env.Admin, policyId, Json(new { targetType = "classroom", targetId = f.RoomA })), "NOT_FOUND");
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.delete" && a.TargetId == policyId);

        // restoring the policy re-applies it to the still-existing assignment
        f.WsA1.Connection.Clear();
        env.Clock.AdvanceSeconds(1);
        var restored = Json(await env.Core.RestorePolicyAsync(env.Admin, policyId));
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("deletedAt").ValueKind);
        var reapplied = f.WsA1.Connection.Last("policy.desired");
        Assert.Equal(hash, reapplied.Payload.Text("desiredHash"));
        Assert.Equal(policyId, reapplied.Payload.Text("policyId"));
        Assert.Equal("pending", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "policy.restore" && a.TargetId == policyId);
        await env.ThrowsCodeAsync(() => env.Core.RestorePolicyAsync(env.Admin, policyId), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.RestorePolicyAsync(env.Admin, "missing-policy"), "NOT_FOUND");
        env.CreateUser("policy_teacher", "teacher");
        var teacher = env.LoginAuth("policy_teacher", CoreEnv.UserLogin);
        await env.ThrowsCodeAsync(() => env.Core.RestorePolicyAsync(teacher, policyId), "FORBIDDEN");
    }

    [Fact]
    public async Task PolicyState_IsResentOnClientHello_AndMissingModulesOnHelloDoNotResendConflicts()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectA1: false, connectA2: false, connectB1: false);
        using var env = f.Env;
        var paramsA = new { v = "a" };
        var paramsB = new { v = "b" };
        var pa = await CreatePolicyAsync(env, "wallpaper", "A", paramsA);
        var pb = await CreatePolicyAsync(env, "wallpaper", "B", paramsB);

        // wsA1 is offline when the policy is assigned: state is computed and stored, no frame is lost
        await AssignAsync(env, env.Admin, pa, "classroom", f.RoomA);
        Assert.Equal("pending", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        Assert.Empty(f.WsA1.Connection.OfType("policy.desired"));

        // on hello the server re-sends the desired state for the pending policy
        var conn = await ReconnectAsync(env, f.WsA1);
        var desired = conn.Last("policy.desired");
        Assert.Equal(HashOf(paramsA), desired.Payload.Text("desiredHash"));
        Assert.Equal("wallpaper", desired.Payload.Text("policyType"));
        Assert.False(desired.Payload.GetProperty("conflict").GetBoolean());
        Assert.False(desired.Payload.GetProperty("unassigned").GetBoolean());
        Assert.Equal(paramsA.v, desired.Payload.GetProperty("desired").Text("v"));

        // a conflicting assignment is broadcast immediately, but is not re-sent on the next hello
        await AssignAsync(env, env.Admin, pb, "classroom", f.RoomA, priority: 0);
        Assert.Equal("conflict", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
        await env.Core.DetachConnectionAsync(conn.Connection);
        var second = await ReconnectAsync(env, f.WsA1);
        Assert.Empty(second.OfType("policy.desired"));

        // a report against a conflict is rejected
        await env.Core.SendAsync(second, "policy.report", new { policyType = "wallpaper", desiredHash = "", reported = paramsA });
        Assert.Equal("DESIRED_MISMATCH", second.ErrorCode());
        Assert.Equal("conflict", StateOf(env, f.WsA1.Id)!.Value.Text("status"));
    }

    [Fact]
    public async Task PolicyStatesAndAssignments_AreScopedToTeacherClassrooms()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("policy_teacher", "teacher", f.RoomA);
        var teacher = env.LoginAuth("policy_teacher", CoreEnv.UserLogin);
        var pA = await CreatePolicyAsync(env, "wallpaper", "A", new { v = "a" });
        var pB = await CreatePolicyAsync(env, "wallpaper", "B", new { v = "b" });

        var aRoom = await AssignAsync(env, env.Admin, pA, "classroom", f.RoomA);
        var aWorkstation = await AssignAsync(env, env.Admin, pA, "workstation", f.WsA1.Id);
        var bRoom = await AssignAsync(env, env.Admin, pB, "classroom", f.RoomB);
        var bWorkstation = await AssignAsync(env, env.Admin, pB, "workstation", f.WsB1.Id);

        Assert.Single(Json(env.Core.GetPolicyStates(teacher, f.WsA1.Id)).EnumerateArray());
        env.ThrowsCode(() => env.Core.GetPolicyStates(teacher, f.WsB1.Id), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.GetPolicyStates(teacher, "missing-ws"), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.GetPolicyStates(null, f.WsA1.Id), "AUTH_INVALID");

        var teacherAssignments = Json(env.Core.ListAssignments(teacher)).EnumerateArray().Select(a => a.Text("id")!).OrderBy(x => x).ToList();
        Assert.Equal(new[] { aRoom, aWorkstation }.OrderBy(x => x), teacherAssignments);
        var bAssignments = Json(env.Core.ListAssignments(f.TeacherBAuth)).EnumerateArray().Select(a => a.Text("id")!).OrderBy(x => x).ToList();
        Assert.Equal(new[] { bRoom, bWorkstation }.OrderBy(x => x), bAssignments);
        var adminAssignments = Json(env.Core.ListAssignments(env.Admin)).EnumerateArray().Select(a => a.Text("id")!).OrderBy(x => x).ToList();
        Assert.Equal(new[] { aRoom, aWorkstation, bRoom, bWorkstation }.OrderBy(x => x), adminAssignments);
        Assert.Empty(Json(env.Core.ListAssignments(teacher, pB)).EnumerateArray());
        Assert.Equal(new[] { bRoom, bWorkstation }.OrderBy(x => x),
            Json(env.Core.ListAssignments(env.Admin, pB)).EnumerateArray().Select(a => a.Text("id")!).OrderBy(x => x));
    }

    [Fact]
    public async Task PolicyHistoryRetention_PurgesOldRevisionsButKeepsTheCurrentOne()
    {
        using var env = new CoreEnv();
        var policyId = await CreatePolicyAsync(env, "wallpaper", "Policy", new { v = 0 });
        for (var i = 1; i <= 3; i++)
            await env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { parameters = new { v = i } }));
        Assert.Equal(4, Json(env.Core.GetPolicy(env.Admin, policyId)).GetProperty("revisions").GetArrayLength());

        env.Clock.AdvanceDays(100);
        await env.Core.UpdatePolicyAsync(env.Admin, policyId, Json(new { parameters = new { v = 4 } }));

        var result = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(4, result.GetProperty("retention").GetProperty("policyRevisions").GetInt32());
        var remaining = Json(env.Core.GetPolicy(env.Admin, policyId)).GetProperty("revisions").EnumerateArray().ToList();
        var current = Assert.Single(remaining);
        Assert.Equal(5, current.GetProperty("revision").GetInt32());
        Assert.Equal("{\"v\":4}", current.GetProperty("parameters").GetRawText());
        Assert.Equal(5, Json(env.Core.GetPolicy(env.Admin, policyId)).GetProperty("policy").GetProperty("currentRevision").GetInt32());
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "maintenance.retention");

        // a second run has nothing left to purge
        Assert.Equal(0, Json(await env.Core.RunRetentionAsync()).GetProperty("retention").GetProperty("policyRevisions").GetInt32());
    }
}
