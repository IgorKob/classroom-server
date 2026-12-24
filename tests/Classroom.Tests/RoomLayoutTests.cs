using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class RoomLayoutTests
{
    [Fact]
    public async Task Layout_is_saved_with_version_and_rejects_stale_copy()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var pc = await env.ActiveWorkstationAsync(room, "PC-1");
        var layout = new
        {
            schemaVersion = 3,
            objects = new object[]
            {
                new { id = "pc1", type = "workstation", workstationId = pc.Id, x = 120, y = 120, rotation = 0 },
                new { id = "door1", type = "opening", opening = "door", edge = "bottom", offset = 200, length = 90 },
                new { id = "wire1", type = "line", line = "wire", points = new[] { new[] { 10.0, 10.0 }, new[] { 90.0, 10.0 } } },
            },
            groups = new object[]
            {
                new { id = "g1", name = "Первая", color = "#2A7F7A", workstationIds = new[] { pc.Id } },
            },
        };
        var saved = Json(env.Core.SaveClassroomLayout(env.Admin, room, Json(new { expectedVersion = 1, layout })));
        Assert.Equal(2, saved.Int("version"));
        env.ThrowsCode(() => env.Core.SaveClassroomLayout(env.Admin, room, Json(new { expectedVersion = 1, layout })), "VERSION_CONFLICT");
    }

    [Fact]
    public async Task Layout_rejects_door_off_the_outer_edge()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        await env.ActiveWorkstationAsync(room);
        var layout = new
        {
            schemaVersion = 3,
            objects = new object[]
            {
                new { id = "door1", type = "opening", opening = "door", edge = "bottom", offset = 1190, length = 90 },
            },
            groups = Array.Empty<object>(),
        };
        env.ThrowsCode(() => env.Core.SaveClassroomLayout(env.Admin, room, Json(new { expectedVersion = 1, layout })), "VALIDATION_ERROR");
    }
}
