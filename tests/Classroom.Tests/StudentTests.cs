using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class StudentTests
{
    private const string RosterCredential = "StudentFixture!2345";
    private const string ReplacementCredential = "StudentChanged!2345";
    private const string LegacyCredential = "LegacyUser!2345";
    private const string LegacyHash =
        "pbkdf2_sha256$210000$AAECAwQFBgcICQoLDA0ODw==$0AiT2Sm+kEoayTstAvnvhjDu2wyotFCz75nxsd/Q/WY=";

    private static JsonElement Fields(string username, string? secret = null, string? status = null, string? displayName = null)
    {
        var fields = new Dictionary<string, object?> { ["username"] = username };
        if (secret is not null) fields["password"] = secret;
        if (status is not null) fields["status"] = status;
        if (displayName is not null) fields["displayName"] = displayName;
        return Json(fields);
    }

    private static string AddStudent(CoreEnv env, string username = "study_one")
    {
        var created = Json(env.Core.CreateStudent(env.Admin, Fields(username, RosterCredential, displayName: "Анна Студентова")));
        return created.Text("id")!;
    }

    private static JsonElement Logins(CoreEnv env) => Json(env.Core.ListStudentLogins(env.Admin, 100));

    private static JsonElement Activity(CoreEnv env, AuthContext? auth = null) =>
        Json(env.Core.ListStudentActivity(auth ?? env.Admin, 100));

    [Fact]
    public void CreateAndLogin_RecordsVisibleLoginEvent_AndMarksStudentOnline()
    {
        using var env = new CoreEnv();
        var studentId = AddStudent(env);
        env.Clock.AdvanceSeconds(3);

        var login = Json(env.Core.StudentLogin("study_one", RosterCredential, "10.20.30.40", "student-test"));
        var accessValue = login.Text("token")!;
        Assert.NotEmpty(accessValue);
        Assert.Equal("student", login.GetProperty("student").Text("role"));
        Assert.Equal("study_one", login.GetProperty("student").Text("username"));

        var studentAuth = env.Core.AuthenticateStudent(accessValue);
        Assert.NotNull(studentAuth);
        Assert.Equal(studentId, studentAuth!.Student.Id);
        Assert.True(studentAuth.Session.ExpiresAt > env.Clock.Now);
        Assert.Null(env.Core.Authenticate(accessValue));

        var listed = Json(env.Core.ListStudents(env.Admin)).EnumerateArray().Single(item => item.Text("id") == studentId);
        Assert.True(listed.GetProperty("activeSession").GetBoolean());
        Assert.Equal(env.Clock.Now, listed.Long("lastLoginAt"));

        var record = Assert.Single(Logins(env).EnumerateArray());
        Assert.Equal("student.login", record.Text("action"));
        Assert.Equal("success", record.Text("result"));
        Assert.Equal("student", record.Text("actorRole"));
        Assert.Equal(studentId, record.Text("actorId"));
        Assert.Equal("10.20.30.40", record.Text("ip"));
        Assert.Equal("Анна Студентова", record.GetProperty("details").Text("displayName"));
        Assert.Equal("study_one", record.GetProperty("details").Text("username"));
        Assert.DoesNotContain(RosterCredential, record.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void WrongCredential_IsAudited_WithoutIssuingSession()
    {
        using var env = new CoreEnv();
        var studentId = AddStudent(env);
        var staffSessionsBefore = env.Scalar("SELECT count(*) FROM sessions");

        env.ThrowsCode(() => env.Core.StudentLogin("study_one", "DefinitelyWrong!2345", "10.20.30.41", "student-test"), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.StudentLogin("no_such_student", RosterCredential, "10.20.30.41", "student-test"), "AUTH_INVALID");

        var records = Logins(env).EnumerateArray().ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, item =>
        {
            Assert.Equal("failure", item.Text("result"));
            Assert.Equal("AUTH_INVALID", item.Text("error"));
        });
        Assert.Equal(studentId, records.Single(item => item.Text("actorId") == studentId).Text("actorId"));
        Assert.Null(records.Single(item => item.Text("actorId") is null).Text("actorId"));
        Assert.Equal(0L, env.Scalar("SELECT count(*) FROM student_sessions"));
        Assert.Equal(staffSessionsBefore, env.Scalar("SELECT count(*) FROM sessions"));
    }

    [Fact]
    public void DisableAndSecretChange_RevokeExistingStudentSessions()
    {
        using var env = new CoreEnv();
        var studentId = AddStudent(env);
        var first = Json(env.Core.StudentLogin("study_one", RosterCredential, null, null)).Text("token")!;
        Assert.NotNull(env.Core.AuthenticateStudent(first));

        env.Core.UpdateStudent(env.Admin, studentId, Fields("study_one", status: "disabled"));
        Assert.Null(env.Core.AuthenticateStudent(first));
        env.ThrowsCode(() => env.Core.StudentLogin("study_one", RosterCredential, null, null), "AUTH_INVALID");

        env.Core.UpdateStudent(env.Admin, studentId, Fields("study_one", status: "active"));
        var second = Json(env.Core.StudentLogin("study_one", RosterCredential, null, null)).Text("token")!;
        env.Core.UpdateStudent(env.Admin, studentId, Fields("study_one", ReplacementCredential));
        Assert.Null(env.Core.AuthenticateStudent(second));
        env.ThrowsCode(() => env.Core.StudentLogin("study_one", RosterCredential, null, null), "AUTH_INVALID");
        Assert.NotNull(env.Core.AuthenticateStudent(Json(env.Core.StudentLogin("study_one", ReplacementCredential, null, null)).Text("token")));
    }

    [Fact]
    public void Logout_RevokesOnlyTheCurrentStudentSession()
    {
        using var env = new CoreEnv();
        AddStudent(env);
        var first = Json(env.Core.StudentLogin("study_one", RosterCredential, null, null)).Text("token")!;
        var second = Json(env.Core.StudentLogin("study_one", RosterCredential, null, null)).Text("token")!;

        env.Core.StudentLogout(first, "10.20.30.42");

        Assert.Null(env.Core.AuthenticateStudent(first));
        Assert.NotNull(env.Core.AuthenticateStudent(second));
        env.ThrowsCode(() => env.Core.GetStudentMe(first), "AUTH_INVALID");
        Assert.Equal("study_one", Json(env.Core.GetStudentMe(second)).GetProperty("student").Text("username"));

        var activityJson = Activity(env);
        var activity = activityJson.EnumerateArray().ToList();
        Assert.Equal(["student.logout", "student.login", "student.login"], activity.Select(a => a.Text("action")).ToArray());
        var logout = activity[0];
        Assert.Equal("success", logout.Text("result"));
        Assert.Equal("student", logout.Text("actorRole"));
        Assert.Equal("10.20.30.42", logout.Text("ip"));
        Assert.Equal("study_one", logout.GetProperty("details").Text("username"));
        Assert.Equal("Анна Студентова", logout.GetProperty("details").Text("displayName"));
        Assert.NotEmpty(logout.GetProperty("details").Text("sessionId")!);
        Assert.DoesNotContain(RosterCredential, activityJson.GetRawText(), StringComparison.Ordinal);
        Assert.True(Json(env.Core.ListStudents(env.Admin)).EnumerateArray()
            .Single(s => s.Text("username") == "study_one").GetProperty("activeSession").GetBoolean());
    }

    [Fact]
    public void Activity_IsVisibleToTeacher_ButNotAnonymous()
    {
        using var env = new CoreEnv();
        AddStudent(env);
        env.CreateUser("activity_teacher");
        var teacher = env.LoginAuth("activity_teacher", CoreEnv.UserLogin);
        var accessValue = Json(env.Core.StudentLogin("study_one", RosterCredential, "10.20.30.43", null)).Text("token")!;
        env.Core.StudentLogout(accessValue, "10.20.30.43");

        var activity = Activity(env, teacher).EnumerateArray().ToList();
        Assert.Equal(["student.logout", "student.login"], activity.Select(a => a.Text("action")).ToArray());
        Assert.All(activity, item => Assert.Equal("study_one", item.GetProperty("details").Text("username")));
        env.ThrowsCode(() => env.Core.ListStudentActivity(null), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.ListStudentLogins(teacher), "FORBIDDEN");
    }

    [Fact]
    public void StudentSessions_Expire_AndAreNotAcceptedByStaffAuthentication()
    {
        using var env = new CoreEnv(sessionTtlMinutes: 10);
        AddStudent(env);
        var accessValue = Json(env.Core.StudentLogin("study_one", RosterCredential, null, null)).Text("token")!;
        Assert.NotNull(env.Core.AuthenticateStudent(accessValue));
        Assert.Null(env.Core.Authenticate(accessValue));
        env.ThrowsCode(() => env.Core.ListUsers(env.Core.Authenticate(accessValue)), "AUTH_INVALID");

        env.Clock.AdvanceMinutes(10);
        Assert.Null(env.Core.AuthenticateStudent(accessValue));
    }

    [Fact]
    public void StudentManagement_IsAdminOnly_AndUsernameCollisionsAreRejected()
    {
        using var env = new CoreEnv();
        var staffId = env.CreateUser("shared_name");
        env.ThrowsCode(() => env.Core.CreateStudent(env.Admin, Fields("shared_name", RosterCredential)), "CONFLICT");
        env.Core.CreateStudent(env.Admin, Fields("another_student", RosterCredential));
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Fields("another_student", RosterCredential)), "CONFLICT");
        env.ThrowsCode(() => env.Core.CreateStudent(env.Admin, Fields("student2", "short")), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateStudent(env.Admin, Fields("bad name", RosterCredential)), "VALIDATION_ERROR");

        var teacherAuth = env.LoginAuth("shared_name", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.ListStudents(teacherAuth), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.ListStudentLogins(teacherAuth), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.CreateStudent(teacherAuth, Fields("sneaky_student", RosterCredential)), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.UpdateStudent(teacherAuth, staffId, Fields("shared_name", status: "disabled")), "FORBIDDEN");
    }

    [Fact]
    public void SelfRegistration_CreatesProfileSignsInAndIsAudited()
    {
        using var env = new CoreEnv();

        var signup = Json(env.Core.StudentRegister("new_student", RosterCredential, "Новый Студент", "10.30.40.50", "student-test"));
        var accessValue = signup.Text("token")!;
        Assert.NotEmpty(accessValue);
        Assert.Equal("student", signup.GetProperty("student").Text("role"));
        Assert.Equal("Новый Студент", signup.GetProperty("student").Text("displayName"));
        Assert.NotNull(env.Core.AuthenticateStudent(accessValue));

        var student = Assert.Single(Json(env.Core.ListStudents(env.Admin)).EnumerateArray());
        Assert.Equal("new_student", student.Text("username"));
        Assert.True(student.GetProperty("activeSession").GetBoolean());
        var entry = Assert.Single(Logins(env).EnumerateArray());
        Assert.Equal("success", entry.Text("result"));
        Assert.Equal("student", entry.Text("actorRole"));
        Assert.Equal("10.30.40.50", entry.Text("ip"));

        var registration = Json(env.Core.ListAudit(env.Admin, 100)).EnumerateArray()
            .Single(item => item.Text("action") == "student.register");
        Assert.Equal("student", registration.Text("actorType"));
        Assert.Equal("student", registration.Text("actorRole"));
        Assert.Equal("new_student", registration.GetProperty("details").Text("username"));
        Assert.DoesNotContain(RosterCredential, registration.GetRawText(), StringComparison.Ordinal);

        env.ThrowsCode(() => env.Core.StudentRegister("new_student", RosterCredential, null, null, null), "CONFLICT");
        env.ThrowsCode(() => env.Core.StudentRegister("invalid-registration", "short", null, null, null), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.StudentRegister("admin", RosterCredential, null, null, null), "CONFLICT");
    }

    [Fact]
    public void LegacyStudentHash_IsUpgradedAfterSuccessfulLogin()
    {
        using var env = new CoreEnv();
        var studentId = AddStudent(env);
        var student = env.Store.GetStudentById(studentId)!;
        env.Store.UpdateStudent(student with { PasswordHash = LegacyHash });

        var login = Json(env.Core.StudentLogin("study_one", LegacyCredential, null, null));

        Assert.NotEmpty(login.Text("token")!);
        Assert.StartsWith("pbkdf2-sha512$", env.Store.GetStudentById(studentId)!.PasswordHash);
        Assert.NotNull(env.Core.AuthenticateStudent(login.Text("token")));
    }
}
