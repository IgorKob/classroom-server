using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class StudentAnnouncementTests
{
    [Fact]
    public async Task Student_entrance_is_visible_to_subscribed_staff_without_changing_student_api()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var teacherId = env.CreateUser("announce_teacher", "teacher", room);
        var teacher = env.LoginAuth("announce_teacher", CoreEnv.UserLogin);
        var staff = await env.ConnectUserAsync(teacher);
        await env.Core.HandleMessageAsync(staff.Connection,
            Envelope.Create("subscribe", new { topics = new[] { "student.session.*" } }));
        staff.Clear();

        var registered = Json(await env.Core.StudentRegisterAndAnnounceAsync(
            "announce_student", "StudentCheck!2345", "Анна", "127.0.0.1", "test"));
        Assert.NotNull(registered.Text("token"));
        var live = staff.Last("event");
        Assert.Equal("student.session.started", live.Payload.Text("type"));
        Assert.Equal("Анна", live.Payload.GetProperty("payload").Text("displayName"));

        var events = env.Core.ListEvents(teacher, 0, 100, "student.session.started");
        Assert.Contains(events, item => Json(item).Text("type") == "student.session.started");
        var logout = Json(await env.Core.StudentLoginAndAnnounceAsync(
            "announce_student", "StudentCheck!2345", "127.0.0.1", "test"));
        await env.Core.StudentLogoutAndAnnounceAsync(logout.Text("token"));
        Assert.NotNull(staff.TryLast("event"));
    }
}
