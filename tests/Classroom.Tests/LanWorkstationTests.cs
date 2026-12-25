using System.Text.Json;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class LanWorkstationTests
{
    [Fact]
    public async Task RegisterLanPc_CreatesActiveWorkstation_AndIsIdempotentByIp()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("A", "101");
        var created = Json(await env.Core.RegisterLanWorkstationAsync(env.Admin, Json(new
        {
            classroomId = room, ipAddress = "192.168.50.70", hostname = "PC-LAB-70",
        })));
        var id = created.Text("id")!;
        Assert.Equal("active", created.Text("registrationStatus"));
        Assert.Equal(room, created.Text("classroomId"));
        Assert.Equal("lan", created.Text("registrationMethod"));
        Assert.Equal("192.168.50.70", created.Text("ipAddress"));
        Assert.Equal("PC-LAB-70", created.Text("displayName"));
        var stored = env.Store.GetWorkstationById(id)!;
        Assert.Null(stored.TokenHash);
        Assert.Equal("192.168.50.70", stored.IpAddress);
        Assert.Equal("lan", stored.RegistrationMethod);
        Assert.Contains(env.Store.ListAudit(500), item =>
            item.Action == "workstation.lan.register" && item.TargetId == id && item.ClassroomId == room);
        Assert.Contains(env.Store.ListEvents(0, 500, "workstation.approved"),
            item => item.WorkstationId == id && item.ClassroomId == room);

        var again = Json(await env.Core.RegisterLanWorkstationAsync(env.Admin, Json(new
        {
            classroomId = room, ipAddress = "192.168.50.70", hostname = "PC-LAB-70-renamed",
        })));
        Assert.Equal(id, again.Text("id"));
        Assert.Single(env.Store.ListWorkstations(), item => item.IpAddress == "192.168.50.70");
    }

    [Fact]
    public async Task RegisterLanPc_RequiresOwnClassroom_ValidIp_AndAuthentication()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "101");
        var roomB = env.CreateClassroom("B", "202");
        env.CreateUser("lan_teacher", "teacher", roomA);
        var teacher = env.LoginAuth("lan_teacher", CoreEnv.UserLogin);

        await env.ThrowsCodeAsync(() => env.Core.RegisterLanWorkstationAsync(teacher, Json(new
        {
            classroomId = roomB, ipAddress = "192.168.50.71",
        })), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.RegisterLanWorkstationAsync(teacher, Json(new
        {
            classroomId = roomA, ipAddress = "not-an-ip",
        })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.RegisterLanWorkstationAsync(null, Json(new
        {
            classroomId = roomA, ipAddress = "192.168.50.71",
        })), "AUTH_INVALID");
        Assert.Empty(env.Store.ListWorkstations());
    }

    [Fact]
    public async Task RegisterLanPc_ClaimsPendingAgentById_EvenWhenAgentIpDiffers()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("A", "101");
        env.CreateUser("lan_claim_teacher", "teacher", room);
        var teacher = env.LoginAuth("lan_claim_teacher", CoreEnv.UserLogin);
        var pending = env.Enroll("SELF-PC");

        var claimed = Json(await env.Core.RegisterLanWorkstationAsync(teacher, Json(new
        {
            classroomId = room, ipAddress = "192.168.50.72", hostname = "SELF-PC",
            workstationId = pending.Id,
        })));

        Assert.Equal(pending.Id, claimed.Text("id"));
        Assert.Equal("active", claimed.Text("registrationStatus"));
        Assert.Equal(room, claimed.Text("classroomId"));
        Assert.Single(env.Store.ListWorkstations(), item => item.Name == "SELF-PC");
        Assert.Contains(env.Store.ListAudit(500), item =>
            item.Action == "workstation.claim" && item.TargetId == pending.Id);
    }

    [Fact]
    public async Task RegisterLanPc_MovesActivePc_WhenTeacherHasBothClassrooms()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "101");
        var roomB = env.CreateClassroom("B", "202");
        env.CreateUser("lan_move_teacher", "teacher", roomA, roomB);
        var teacher = env.LoginAuth("lan_move_teacher", CoreEnv.UserLogin);
        var pc = await env.ActiveWorkstationAsync(roomA, "MOVE-PC");

        var moved = Json(await env.Core.RegisterLanWorkstationAsync(teacher, Json(new
        {
            classroomId = roomB, ipAddress = "192.168.50.73", workstationId = pc.Id,
        })));

        Assert.Equal(pc.Id, moved.Text("id"));
        Assert.Equal(roomB, moved.Text("classroomId"));
        Assert.Equal(roomB, env.Store.GetWorkstationById(pc.Id)!.ClassroomId);
        Assert.Contains(env.Store.ListAudit(500), item =>
            item.Action == "workstation.lan.move" && item.TargetId == pc.Id && item.ClassroomId == roomB);
    }

    [Fact]
    public async Task Sweep_ReplacesManualLanPlaceholderWithOnlineAgent_AndKeepsLayoutAndGroups()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom("A", "101");
        var manual = Json(await env.Core.RegisterLanWorkstationAsync(env.Admin, Json(new
        {
            classroomId = room, ipAddress = "192.168.50.74", hostname = "SELF-PC",
        })));
        var manualId = manual.Text("id")!;
        var current = env.Store.GetClassroom(room)!;
        env.Core.SaveClassroomLayout(env.Admin, room, Json(new
        {
            expectedVersion = current.Version,
            layout = new
            {
                schemaVersion = 3,
                objects = new object[]
                {
                    new { id = "pc-" + manualId, type = "workstation", workstationId = manualId,
                        x = 100.0, y = 120.0, rotation = 0 },
                },
                groups = new object[]
                {
                    new { id = "group-1", name = "Group 1", color = "#112233",
                        workstationIds = new[] { manualId } },
                },
            },
        }));
        var agent = await env.ActiveWorkstationAsync(room, "SELF-PC");

        await env.Core.SweepAsync();

        var placeholder = env.Store.GetWorkstationById(manualId)!;
        Assert.NotNull(placeholder.DeletedAt);
        Assert.Equal("revoked", placeholder.RegistrationStatus);
        Assert.Equal(room, env.Store.GetWorkstationById(agent.Id)!.ClassroomId);
        Assert.DoesNotContain(env.Store.ListWorkstations(), item => item.Id == manualId);
        var layout = Json(env.Core.GetClassroom(env.Admin, room)).GetProperty("layout");
        var objects = layout.GetProperty("objects").EnumerateArray().ToList();
        var placed = Assert.Single(objects, item => item.Text("type") == "workstation");
        Assert.Equal(agent.Id, placed.Text("workstationId"));
        var group = Assert.Single(layout.GetProperty("groups").EnumerateArray());
        Assert.Equal(agent.Id, Assert.Single(group.GetProperty("workstationIds").EnumerateArray()).GetString());
        Assert.Contains(env.Store.ListAudit(500), item =>
            item.Action == "workstation.lan.merge" && item.TargetId == manualId);
        Assert.Contains(env.Store.ListAudit(500), item =>
            item.Action == "classroom.layout.reconcile" && item.TargetId == room);
    }
}
