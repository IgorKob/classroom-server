using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class WorkstationClaimTests
{
    [Fact]
    public async Task Unassigned_ListsOnlyUnassignedPending_AndRequiresStaff()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "101");
        var roomB = env.CreateClassroom("B", "202");
        var pending = env.Enroll("pending");
        var pendingInRoom = env.Enroll("pending-in-room");
        var pendingInRoomRecord = env.Store.GetWorkstationById(pendingInRoom.Id)!;
        env.Store.UpdateWorkstation(pendingInRoomRecord with { ClassroomId = roomA });
        var active = await env.ActiveWorkstationAsync(roomA, "active");

        var listed = Json(env.Core.ListUnassignedWorkstations(env.Admin)).EnumerateArray().ToList();
        Assert.Single(listed);
        Assert.Equal(pending.Id, listed[0].Text("id"));
        Assert.Equal("pending", listed[0].Text("registrationStatus"));
        Assert.Equal(JsonValueKind.Null, listed[0].GetProperty("classroomId").ValueKind);
        Assert.False(listed[0].TryGetProperty("credential", out _));
        Assert.False(listed[0].TryGetProperty("tokenHash", out _));
        Assert.DoesNotContain(pending.Token, listed[0].GetRawText());

        env.CreateUser("list_teacher", "teacher", roomB);
        var teacher = env.LoginAuth("list_teacher", CoreEnv.UserLogin);
        Assert.Equal(pending.Id, Json(env.Core.ListUnassignedWorkstations(teacher)).EnumerateArray().Single().Text("id"));
        env.ThrowsCode(() => env.Core.ListUnassignedWorkstations(active.Auth), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.ListUnassignedWorkstations(null), "AUTH_INVALID");
    }

    [Fact]
    public async Task Teacher_ClaimsOnlyOwnClassroom_AndAgentReceivesApproval()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "101");
        var roomB = env.CreateClassroom("B", "202");
        env.CreateUser("claim_teacher", "teacher", roomA);
        var teacherId = env.Store.ListUsers().Single(u => u.Username == "claim_teacher").Id;
        var teacher = env.LoginAuth("claim_teacher", CoreEnv.UserLogin);
        var pending = env.Enroll("pending-teacher");
        var auth = env.Core.Authenticate(pending.Token)!;
        var conn = new FakeConnection(auth);
        await env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();

        await env.ThrowsCodeAsync(() =>
            env.Core.ClaimWorkstationAsync(teacher, pending.Id, Json(new { classroomId = roomB })), "FORBIDDEN");
        Assert.Equal("pending", env.Store.GetWorkstationById(pending.Id)!.RegistrationStatus);
        Assert.Null(env.Store.GetWorkstationById(pending.Id)!.ClassroomId);

        env.Clock.AdvanceSeconds(2);
        var claimed = Json(await env.Core.ClaimWorkstationAsync(teacher, pending.Id,
            Json(new { classroomId = roomA })));
        Assert.Equal("active", claimed.Text("registrationStatus"));
        Assert.Equal(roomA, claimed.Text("classroomId"));
        var stored = env.Store.GetWorkstationById(pending.Id)!;
        Assert.Equal("active", stored.RegistrationStatus);
        Assert.Equal(roomA, stored.ClassroomId);
        Assert.Equal(env.Clock.Now, stored.UpdatedAt);
        Assert.Equal(2, stored.Version);

        var approval = conn.Last("enrollment.approved");
        Assert.Equal(pending.Id, approval.Payload.Text("workstationId"));
        Assert.Equal(roomA, approval.Payload.Text("classroomId"));
        Assert.Equal("active", approval.Payload.Text("registrationStatus"));
        var evt = env.Store.ListEvents(0, 500, "workstation.approved").Single();
        Assert.Equal(roomA, evt.ClassroomId);
        Assert.Equal(pending.Id, evt.WorkstationId);
        Assert.Contains(env.Store.ListAudit(500), a =>
            a.Action == "workstation.claim" && a.TargetId == pending.Id &&
            a.ClassroomId == roomA && a.ActorId == teacherId && a.ActorRole == "teacher");

        // after the claim the agent is allowed to perform the regular hello handshake
        conn.Clear();
        await env.Core.SendAsync(conn, "client.hello", new { clientVersion = "1.0" });
        Assert.NotNull(conn.TryLast("ready"));
        Assert.DoesNotContain(Json(env.Core.ListUnassignedWorkstations(env.Admin)).EnumerateArray(),
            w => w.Text("id") == pending.Id);
    }

    [Fact]
    public async Task Claim_RejectsInvalidTargets_AndAdminCanAssignAnyRoom()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "101");
        var roomB = env.CreateClassroom("B", "202");
        env.CreateUser("claim_other_teacher", "teacher", roomA);
        var teacher = env.LoginAuth("claim_other_teacher", CoreEnv.UserLogin);
        var pending = env.Enroll("pending-admin");

        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(teacher, pending.Id,
            Json(new { classroomId = "missing" })), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = "missing" })), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, "missing",
            Json(new { classroomId = roomA })), "NOT_FOUND");
        Assert.Equal("pending", env.Store.GetWorkstationById(pending.Id)!.RegistrationStatus);

        var adminClaim = Json(await env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = roomB })));
        Assert.Equal(roomB, adminClaim.Text("classroomId"));
        Assert.Equal("active", adminClaim.Text("registrationStatus"));
        Assert.Contains(env.Store.ListAudit(500), a =>
            a.Action == "workstation.claim" && a.TargetId == pending.Id && a.ActorRole == "admin");

        // active workstations cannot be stolen or reassigned through claim
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = roomA })), "CONFLICT");
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(teacher, pending.Id,
            Json(new { classroomId = roomA })), "CONFLICT");
        Assert.Equal(roomB, env.Store.GetWorkstationById(pending.Id)!.ClassroomId);
    }

    [Fact]
    public async Task Claim_RejectsDeletedRoomAndDeletedWorkstation()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("A", "101");
        var pending = env.Enroll("pending-deleted");
        await env.Core.DeleteClassroomAsync(env.Admin, room);
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = room })), "NOT_FOUND");
        var room2 = env.CreateClassroom("B", "202");
        await env.Core.DeleteWorkstationAsync(env.Admin, pending.Id);
        await env.ThrowsCodeAsync(() => env.Core.ClaimWorkstationAsync(env.Admin, pending.Id,
            Json(new { classroomId = room2 })), "NOT_FOUND");
    }
}
