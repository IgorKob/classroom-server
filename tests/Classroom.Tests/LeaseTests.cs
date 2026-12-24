using System.Text.Json;
using Classroom.Contracts;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class LeaseTests
{
    private static readonly string[] ExpectedRoomAHistory = ["acquired"];

    [Fact]
    public async Task AcquireLease_Teacher_GrantsExclusiveLease_PublishesEvent_AndRecordsHistory()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.Clock.AdvanceSeconds(5);
        var conn = await env.ConnectUserAsync(f.TeacherAAuth);
        await env.Core.SendAsync(conn, "subscribe", new { topics = new[] { "*" } });
        conn.Clear();

        var lease = Json(await env.Core.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, Json(new { ttlSeconds = 120 })));

        Assert.True(lease.GetProperty("active").GetBoolean());
        Assert.Equal(f.RoomA, lease.Text("classroomId"));
        Assert.Equal(f.TeacherA, lease.Text("holderId"));
        Assert.Equal(env.Clock.Now, lease.Long("acquiredAt"));
        Assert.Equal(env.Clock.Now, lease.Long("renewedAt"));
        Assert.Equal(env.Clock.Now + 120_000, lease.Long("expiresAt"));

        var got = Json(env.Core.GetLease(f.TeacherAAuth, f.RoomA));
        Assert.True(got.GetProperty("active").GetBoolean());
        Assert.Equal(f.TeacherA, got.Text("holderId"));
        Assert.Equal(lease.Long("expiresAt"), got.Long("expiresAt"));

        var stored = env.Store.GetLease(f.RoomA);
        Assert.NotNull(stored);
        Assert.Equal(f.TeacherA, stored!.HolderId);
        Assert.Equal(env.Clock.Now + 120_000, stored.ExpiresAt);

        var evt = env.Store.ListEvents(0, 200, "classroom.lease.acquired").Single(e => e.ClassroomId == f.RoomA);
        Assert.Equal("info", evt.Severity);
        var evtPayload = JsonDocument.Parse(evt.PayloadJson).RootElement;
        Assert.Equal(f.TeacherA, evtPayload.Text("holderId"));
        Assert.Equal(lease.Long("expiresAt"), evtPayload.Loose("expiresAt").GetInt64());
        var delivered = conn.Last("event");
        Assert.Equal("classroom.lease.acquired", delivered.Payload.Text("type"));
        Assert.Equal(f.RoomA, delivered.Payload.Text("classroomId"));

        var audit = env.Store.ListAudit(500).Single(a => a.Action == "classroom.lease.acquire" && a.TargetId == f.RoomA);
        Assert.Equal(f.TeacherA, audit.ActorId);
        Assert.Equal("teacher", audit.ActorRole);
        Assert.Equal("success", audit.Result);

        Assert.Equal(ExpectedRoomAHistory, env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));
    }

    [Fact]
    public async Task AcquireLease_WhenHeldByAnotherTeacher_IsBusy_ButSameTeacherRenews()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);

        var first = await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);
        Assert.Equal(env.Clock.Now + 100_000, first);

        var busy = await env.ThrowsCodeAsync(() => env.Core.AcquireLeaseAsync(teacherC, f.RoomA, Json(new { ttlSeconds = 100 })), "LEASE_BUSY");
        Assert.NotEmpty(busy.Message);
        Assert.Equal(f.TeacherA, env.Store.GetLease(f.RoomA)!.HolderId);
        Assert.Equal(1, env.Scalar("SELECT count(*) FROM lease_history"));

        // the holder may call acquire again while the lease is active: that is a renewal, not a conflict
        env.Clock.AdvanceSeconds(10);
        var again = Json(await env.Core.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, Json(new { ttlSeconds = 200 })));
        Assert.Equal(env.Clock.Now + 200_000, again.Long("expiresAt"));
        Assert.Equal(env.Clock.Now - 10_000, again.Long("acquiredAt"));
        Assert.Equal(env.Clock.Now, again.Long("renewedAt"));
        Assert.Equal(["acquired", "renewed"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));
        Assert.NotEqual(teacherC.Actor.Id, f.TeacherA);
    }

    [Fact]
    public async Task AcquireLease_RoleScopeAndTtlRules()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;

        env.ThrowsCode(() => env.Core.AcquireLeaseAsync(env.Admin, f.RoomA, Json(new { })).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.AcquireLeaseAsync(f.TeacherBAuth, f.RoomA, Json(new { })).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.AcquireLeaseAsync(f.TeacherAAuth, "missing-room", Json(new { })).GetAwaiter().GetResult(), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.GetLease(f.TeacherAAuth, f.RoomB), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.GetLease(null, f.RoomA), "AUTH_INVALID");
        Assert.False(Json(env.Core.GetLease(env.Admin, f.RoomA)).GetProperty("active").GetBoolean()); // admins may inspect any classroom

        // ttlSeconds is clamped to [30, 3600]
        Assert.Equal(env.Clock.Now + 30_000, await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 1));
        Assert.Equal(env.Clock.Now + 3_600_000, await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 999_999));
        Assert.Equal(env.Clock.Now + 300_000, Json(await env.Core.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, Json(new { }))).Long("expiresAt"));

        // a deleted classroom can not be leased
        await env.Core.DeleteClassroomAsync(env.Admin, f.RoomB);
        env.ThrowsCode(() => env.Core.AcquireLeaseAsync(f.TeacherBAuth, f.RoomB, Json(new { })).GetAwaiter().GetResult(), "NOT_FOUND");
    }

    [Fact]
    public async Task AcquireLease_AfterExpiry_AllowsTakeoverByAnotherTeacher()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);

        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 30);
        env.Clock.AdvanceSeconds(30); // exactly at expiresAt
        Assert.Equal(f.TeacherA, env.Store.GetLease(f.RoomA)!.HolderId); // stale row is still there before sweep
        Assert.False(Json(env.Core.GetLease(f.TeacherAAuth, f.RoomA)).GetProperty("active").GetBoolean());

        var taken = Json(await env.Core.AcquireLeaseAsync(teacherC, f.RoomA, Json(new { ttlSeconds = 60 })));
        Assert.Equal(teacherC.Actor.Id, taken.Text("holderId"));
        Assert.Equal(env.Clock.Now, taken.Long("acquiredAt"));
        Assert.Equal(env.Clock.Now + 60_000, taken.Long("expiresAt"));
        Assert.Equal(["acquired", "acquired"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));
        Assert.Equal(["acquired"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' AND holder_id='{teacherC.Actor.Id}' ORDER BY id"));

        // the previous holder can no longer renew
        env.ThrowsCode(() => env.Core.RenewLease(f.TeacherAAuth, f.RoomA, Json(new { ttlSeconds = 60 })), "LEASE_EXPIRED");
    }

    [Fact]
    public async Task RenewLease_ExtendsOnlyTheHoldersActiveLease()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);

        var acquiredAt = env.Clock.Now;
        var initialExpiry = await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);
        env.Clock.AdvanceSeconds(10);
        var renewed = Json(env.Core.RenewLease(f.TeacherAAuth, f.RoomA, Json(new { ttlSeconds = 200 })));

        Assert.True(renewed.GetProperty("active").GetBoolean());
        Assert.Equal(acquiredAt, renewed.Long("acquiredAt"));
        Assert.Equal(env.Clock.Now, renewed.Long("renewedAt"));
        Assert.Equal(env.Clock.Now + 200_000, renewed.Long("expiresAt"));
        Assert.True(renewed.Long("expiresAt") > initialExpiry);
        Assert.Equal(["acquired", "renewed"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));

        env.ThrowsCode(() => env.Core.RenewLease(teacherC, f.RoomA, Json(new { ttlSeconds = 50 })), "LEASE_EXPIRED");
        env.ThrowsCode(() => env.Core.RenewLease(f.TeacherBAuth, f.RoomB, Json(new { ttlSeconds = 50 })), "LEASE_EXPIRED");
        env.ThrowsCode(() => env.Core.RenewLease(env.Admin, f.RoomA, Json(new { ttlSeconds = 50 })), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.RenewLease(f.TeacherBAuth, f.RoomA, Json(new { ttlSeconds = 50 })), "FORBIDDEN");

        env.Clock.AdvanceSeconds(200);
        env.ThrowsCode(() => env.Core.RenewLease(f.TeacherAAuth, f.RoomA, Json(new { ttlSeconds = 50 })), "LEASE_EXPIRED");
    }

    [Fact]
    public async Task ReleaseLease_OnlyHolderOrAdmin_AndFreesTheClassroom()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);

        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);
        env.ThrowsCode(() => env.Core.ReleaseLeaseAsync(teacherC, f.RoomA).GetAwaiter().GetResult(), "LEASE_NOT_HELD");
        env.ThrowsCode(() => env.Core.ReleaseLeaseAsync(f.TeacherBAuth, f.RoomA).GetAwaiter().GetResult(), "LEASE_NOT_HELD");
        Assert.NotNull(env.Store.GetLease(f.RoomA));

        await env.Core.ReleaseLeaseAsync(f.TeacherAAuth, f.RoomA);
        Assert.Null(env.Store.GetLease(f.RoomA));
        Assert.False(Json(env.Core.GetLease(f.TeacherAAuth, f.RoomA)).GetProperty("active").GetBoolean());
        var evt = env.Store.ListEvents(0, 500, "classroom.lease.released").Last(e => e.ClassroomId == f.RoomA);
        var payload = JsonDocument.Parse(evt.PayloadJson).RootElement;
        Assert.Equal(f.TeacherA, payload.Text("holderId"));
        Assert.Equal("released", payload.Text("reason"));
        Assert.Equal(["acquired", "released"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "classroom.lease.release");
        Assert.Equal(f.TeacherA, audit.ActorId);
        env.ThrowsCode(() => env.Core.ReleaseLeaseAsync(f.TeacherAAuth, f.RoomA).GetAwaiter().GetResult(), "LEASE_NOT_HELD");

        // an administrator can release somebody else's lease
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);
        await env.Core.ReleaseLeaseAsync(env.Admin, f.RoomA);
        Assert.Null(env.Store.GetLease(f.RoomA));
        var lastReleased = env.Store.ListEvents(0, 500, "classroom.lease.released").Last(e => e.ClassroomId == f.RoomA);
        Assert.Equal("released", JsonDocument.Parse(lastReleased.PayloadJson).RootElement.Text("reason"));
        var adminAudit = env.Store.ListAudit(500).First(a => a.Action == "classroom.lease.release" && a.ActorId == env.Admin.Actor.Id);
        Assert.Equal("admin", adminAudit.ActorRole);
    }

    [Fact]
    public async Task ForceRelease_AdminOnly_NotifiesHolder_AndAudits()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);

        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);
        var holderConn = await env.ConnectUserAsync(f.TeacherAAuth);

        env.ThrowsCode(() => env.Core.ForceReleaseLeaseAsync(teacherC, f.RoomA).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.ForceReleaseLeaseAsync(f.TeacherAAuth, f.RoomA).GetAwaiter().GetResult(), "FORBIDDEN");

        var result = Json(await env.Core.ForceReleaseLeaseAsync(env.Admin, f.RoomA));
        Assert.True(result.GetProperty("released").GetBoolean());
        Assert.Equal(f.RoomA, result.Text("classroomId"));
        Assert.Equal(f.TeacherA, result.Text("holderId"));
        Assert.Null(env.Store.GetLease(f.RoomA));

        var revoked = holderConn.Last("classroom.lease.revoked");
        Assert.Equal(f.RoomA, revoked.Payload.Text("classroomId"));
        Assert.Equal("force", revoked.Payload.Text("reason"));

        var evt = env.Store.ListEvents(0, 500, "classroom.lease.released").Last(e => e.ClassroomId == f.RoomA);
        Assert.Equal("force", JsonDocument.Parse(evt.PayloadJson).RootElement.Text("reason"));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "classroom.lease.forceRelease");
        Assert.Equal(env.Admin.Actor.Id, audit.ActorId);
        Assert.Contains(f.TeacherA, audit.DetailsJson);
        Assert.Equal(["acquired", "force_released"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));

        env.ThrowsCode(() => env.Core.ForceReleaseLeaseAsync(env.Admin, f.RoomA).GetAwaiter().GetResult(), "LEASE_NOT_HELD");
    }

    [Fact]
    public async Task Disconnect_ReleasesLeases_OnlyWhenTheLastUserConnectionIsGone()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var first = await env.ConnectUserAsync(f.TeacherAAuth);
        var second = await env.ConnectUserAsync(f.TeacherAAuth);
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);

        await env.Core.DetachConnectionAsync(first.Connection);
        Assert.NotNull(env.Store.GetLease(f.RoomA));
        Assert.DoesNotContain(env.Store.ListEvents(0, 500, "classroom.lease.released"), e => e.ClassroomId == f.RoomA);

        await env.Core.DetachConnectionAsync(second.Connection);
        Assert.Null(env.Store.GetLease(f.RoomA));
        var evt = env.Store.ListEvents(0, 500, "classroom.lease.released").Single(e => e.ClassroomId == f.RoomA);
        Assert.Equal("disconnect", JsonDocument.Parse(evt.PayloadJson).RootElement.Text("reason"));
        Assert.Equal(["acquired", "disconnect_release"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));

        // detaching twice is a no-op
        await env.Core.DetachConnectionAsync(second.Connection);
        Assert.Equal(2, env.Scalar("SELECT count(*) FROM lease_history"));
    }

    [Fact]
    public async Task Sweep_ExpiresLeases_AndPublishesExpiredEvent()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 30);
        env.Clock.AdvanceSeconds(29);
        await env.Core.SweepAsync();
        Assert.NotNull(env.Store.GetLease(f.RoomA));

        env.Clock.AdvanceSeconds(1);
        await env.Core.SweepAsync();

        Assert.Null(env.Store.GetLease(f.RoomA));
        var evt = env.Store.ListEvents(0, 500, "classroom.lease.expired").Single();
        Assert.Equal(f.RoomA, evt.ClassroomId);
        Assert.Equal(f.TeacherA, JsonDocument.Parse(evt.PayloadJson).RootElement.Text("holderId"));
        Assert.Equal(["acquired", "expired"], env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}' ORDER BY id"));
        Assert.Equal("system", env.Column($"SELECT actor_id FROM lease_history WHERE classroom_id='{f.RoomA}' AND action='expired'")[0]);

        // sweeping again does not duplicate the event
        env.Clock.AdvanceSeconds(5);
        await env.Core.SweepAsync();
        Assert.Single(env.Store.ListEvents(0, 500, "classroom.lease.expired"));
    }

    [Fact]
    public async Task DeleteClassroom_ReleasesLeases_HidesClassroom_AndPublishesEvent()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 100);

        await env.Core.DeleteClassroomAsync(env.Admin, f.RoomA);

        Assert.NotNull(env.Store.GetClassroom(f.RoomA)!.DeletedAt);
        Assert.DoesNotContain(f.RoomA, env.Store.GetUserClassroomIds(f.TeacherA));
        Assert.Contains(f.RoomB, env.Store.GetUserClassroomIds(f.TeacherB));
        Assert.Null(env.Store.GetLease(f.RoomA));
        Assert.Contains("classroom_deleted", env.Column($"SELECT action FROM lease_history WHERE classroom_id='{f.RoomA}'"));
        var evt = env.Store.ListEvents(0, 500, "classroom.deleted").Single();
        Assert.Equal(f.RoomA, evt.ClassroomId);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "classroom.delete" && a.TargetId == f.RoomA);

        Assert.DoesNotContain(Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray(), c => c.Text("id") == f.RoomA);
        Assert.DoesNotContain(Json(env.Core.ListClassrooms(f.TeacherAAuth)).EnumerateArray(), c => c.Text("id") == f.RoomA);
        env.ThrowsCode(() => env.Core.GetClassroom(env.Admin, f.RoomA), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.GetLease(f.TeacherAAuth, f.RoomA), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, Json(new { })).GetAwaiter().GetResult(), "NOT_FOUND");
        env.ThrowsCode(() => env.Core.DeleteClassroomAsync(env.Admin, f.RoomA).GetAwaiter().GetResult(), "NOT_FOUND");

        // the other classroom is untouched
        Assert.Single(Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray());
        Assert.Equal(f.RoomB, Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray().Single().Text("id"));
    }

    [Fact]
    public async Task PurgeClassroom_RemovesRoomKeysWorkstationsAndUserLinks_OnlyAdmin()
    {
        var withPcs = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = withPcs.Env;
        env.ThrowsCode(() => env.Core.PurgeClassroomAsync(withPcs.TeacherAAuth, withPcs.RoomA)
            .GetAwaiter().GetResult(), "FORBIDDEN");
        Assert.Equal(2, env.Scalar($"SELECT COUNT(*) FROM workstations WHERE classroom_id='{withPcs.RoomA}'"));

        await env.Core.PurgeClassroomAsync(env.Admin, withPcs.RoomA);

        Assert.Null(env.Store.GetClassroom(withPcs.RoomA));
        Assert.Equal(0, env.Scalar($"SELECT COUNT(*) FROM workstations WHERE classroom_id='{withPcs.RoomA}'"));
        Assert.Contains(Json(env.Core.ListClassrooms(env.Admin)).EnumerateArray(), c => c.Text("id") == withPcs.RoomB);

        using var fresh = new CoreEnv();
        var room = fresh.CreateClassroom("Purge room", "P-1");
        var teacher = fresh.CreateUser("purge_room_teacher", "teacher", room);
        fresh.CreateRegistrationKey(room);

        await fresh.Core.PurgeClassroomAsync(fresh.Admin, room);

        Assert.Null(fresh.Store.GetClassroom(room));
        Assert.DoesNotContain(room, fresh.Store.GetUserClassroomIds(teacher));
        Assert.Equal(0, fresh.Scalar($"SELECT COUNT(*) FROM registration_keys WHERE classroom_id='{room}'"));
        Assert.Equal(0, fresh.Scalar($"SELECT COUNT(*) FROM classroom_revisions WHERE classroom_id='{room}'"));
        Assert.Contains(fresh.Store.ListAudit(500), a => a.Action == "classroom.purge" && a.TargetId == room);
    }
}
