using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class IdentityTests
{
    private static JsonElement GetUser(CoreEnv env, string id) =>
        Json(env.Core.ListUsers(env.Admin)).EnumerateArray().Single(u => u.Text("id") == id);

    [Fact]
    public async Task PurgeUser_RemovesAccountAndDependencies_ButOnlyAdminCanDoIt()
    {
        using var env = new CoreEnv();
        var roomId = env.CreateClassroom();
        var id = env.CreateUser("purge_teacher", "teacher", roomId);
        env.LoginAuth("purge_teacher", CoreEnv.UserLogin);
        env.Scalar(
            $"INSERT INTO command_batches(id,initiator_id,kind,idempotency_key,mode,created_at,expires_at,status,target_json) " +
            $"VALUES('batch-purge','{id}','test','key-purge','immediate',1,2,'completed','{{}}')");

        await env.Core.PurgeUserAsync(env.Admin, id);

        Assert.Null(env.Store.GetUserById(id));
        Assert.Equal(0, env.Scalar($"SELECT COUNT(*) FROM sessions WHERE subject_type='user' AND subject_id='{id}'"));
        Assert.Equal(0, env.Scalar($"SELECT COUNT(*) FROM command_batches WHERE initiator_id='{id}'"));
        Assert.Equal(0, env.Scalar($"SELECT COUNT(*) FROM user_classrooms WHERE user_id='{id}'"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "user.purge" && a.TargetId == id);

        env.ThrowsCode(() => env.Core.PurgeUserAsync(env.Admin, env.Admin.Actor.Id).GetAwaiter().GetResult(), "CONFLICT");
        env.CreateUser("purge_teacher_two");
        var teacherAuth = env.LoginAuth("purge_teacher_two", CoreEnv.UserLogin);
        env.ThrowsCode(() => env.Core.PurgeUserAsync(teacherAuth, env.Admin.Actor.Id).GetAwaiter().GetResult(), "FORBIDDEN");
    }

    private static JsonElement LoginRaw(CoreEnv env, string username, string login) =>
        Json(env.Core.Login(username, login, "127.0.0.1", "classroom-tests"));

    private const string LegacyPassword = "LegacyUser!2345";
    private const string LegacyHash =
        "pbkdf2_sha256$210000$AAECAwQFBgcICQoLDA0ODw==$0AiT2Sm+kEoayTstAvnvhjDu2wyotFCz75nxsd/Q/WY=";

    [Fact]
    public void Credentials_VerifyLegacyPrototypeHash_WithItsOriginalPassword()
    {
        Assert.True(Credentials.VerifyPassword(LegacyPassword, LegacyHash));
        Assert.False(Credentials.VerifyPassword("definitely-wrong", LegacyHash));
    }

    [Fact]
    public void Login_LegacyPrototypeHash_IsUpgradedAfterSuccess()
    {
        using var env = new CoreEnv();
        var teacherId = env.CreateUser("legacy_teacher", "teacher");
        var before = env.Store.GetUserById(teacherId)!;
        env.Store.UpdateUser(before with { PasswordHash = LegacyHash, Version = before.Version });

        var login = LoginRaw(env, "legacy_teacher", LegacyPassword);

        Assert.NotEmpty(login.Text("token")!);
        var after = env.Store.GetUserById(teacherId)!;
        Assert.StartsWith("pbkdf2-sha512$", after.PasswordHash);
        Assert.NotEqual(LegacyHash, after.PasswordHash);
        Assert.True(Credentials.VerifyPassword(LegacyPassword, after.PasswordHash));
        Assert.NotNull(env.Core.Authenticate(login.Text("token")));
    }

    [Fact]
    public void Bootstrap_OnEmptyDatabase_CreatesActiveAdmin_AndAuditsIt()
    {
        using var env = new CoreEnv();
        Assert.Equal(1, env.Store.CountUsers());

        var users = env.Core.ListUsers(env.Admin);
        var admin = Json(Assert.Single(users));
        Assert.Equal("admin", admin.Text("username"));
        Assert.Equal("admin", admin.Text("role"));
        Assert.Equal("active", admin.Text("status"));
        Assert.Equal("Администратор", admin.Text("displayName"));
        Assert.True(admin.GetProperty("classroomIds").GetArrayLength() == 0);

        var audit = env.Store.ListAudit(100).Single(a => a.Action == "user.bootstrap");
        Assert.Equal("system", audit.ActorType);
        Assert.Equal("success", audit.Result);
        Assert.Equal(env.Clock.Now, audit.At);
    }

    [Fact]
    public void Bootstrap_EmptyDatabase_WithoutSecret_Fails_AndCanBeRetriedWithSecret()
    {
        using var env = new CoreEnv(initialize: false);
        Assert.Throws<InvalidOperationException>(() => env.Core.Initialize("admin", null));
        Assert.Equal(0, env.Store.CountUsers());

        env.Core.Initialize("admin", CoreEnv.AdminLogin);
        Assert.Equal(1, env.Store.CountUsers());
        Assert.NotNull(env.LoginAuth("admin", CoreEnv.AdminLogin));
    }

    [Fact]
    public void Initialize_NonEmptyDatabase_DoesNotRequireSecret_AndDoesNotDuplicateAdmin()
    {
        using var env = new CoreEnv();
        var adminId = env.Admin.Actor.Id;
        env.Clock.AdvanceSeconds(5);

        env.Restart();

        Assert.Equal(1, env.Store.CountUsers());
        Assert.Equal(adminId, env.LoginAuth("admin", CoreEnv.AdminLogin).Actor.Id);
        Assert.Equal(1, env.Store.ListAudit(500).Count(a => a.Action == "user.bootstrap"));
    }

    [Fact]
    public void Login_ValidCredentials_ReturnsSession_AndRecordsMetadata()
    {
        using var env = new CoreEnv();
        env.Clock.AdvanceSeconds(17);
        var result = LoginRaw(env, "admin", CoreEnv.AdminLogin);

        var token = result.Text("token")!;
        var refresh = result.Text("refreshToken")!;
        Assert.True(token.Length >= 32);
        Assert.True(refresh.Length >= 32);
        Assert.NotEqual(token, refresh);
        Assert.Equal(env.Clock.Now + 60 * 60_000L, result.Long("expiresAt"));
        Assert.Equal(env.Clock.Now, result.GetProperty("user").Long("lastLoginAt"));

        var session = env.Store.GetSessionByTokenHash(Credentials.HashToken(token));
        Assert.NotNull(session);
        Assert.NotEqual(token, session!.TokenHash);
        Assert.Equal("127.0.0.1", session.Ip);
        Assert.Equal("classroom-tests", session.ClientVersion);
        Assert.Equal(env.Clock.Now, session.LastSeenAt);
        Assert.Null(session.RevokedAt);

        var auth = env.Core.Authenticate(token);
        Assert.NotNull(auth);
        Assert.True(auth!.Actor.IsUser);
        Assert.True(auth.Actor.IsAdmin);
        Assert.Equal("admin", auth.Actor.Username);
        Assert.Equal(session.Id, auth.UserSessionId);

        var audit = env.Store.ListAudit(100).Single(a => a.Action == "auth.login" && a.Result == "success");
        Assert.Equal("user", audit.ActorType);
        Assert.Equal(auth.Actor.Id, audit.ActorId);
        Assert.Equal("127.0.0.1", audit.Ip);
        Assert.Equal(session.Id, audit.TargetId);
    }

    [Fact]
    public void Login_TrimsUsername_AndIsCaseInsensitive()
    {
        using var env = new CoreEnv();
        Assert.NotNull(env.Core.Authenticate(LoginRaw(env, "  admin  ", CoreEnv.AdminLogin).Text("token")));
        Assert.NotNull(env.Core.Authenticate(LoginRaw(env, "ADMIN", CoreEnv.AdminLogin).Text("token")));
    }

    [Fact]
    public void Login_WrongPasswordOrUnknownUser_IsRejectedAudited_AndDoesNotIssueSession()
    {
        using var env = new CoreEnv();
        _ = env.Admin; // one legitimate session exists before the failed attempts
        var sessionsBefore = env.Scalar("SELECT count(*) FROM sessions");
        var bad = env.ThrowsCode(() => env.Core.Login("admin", "definitely-wrong", "10.1.2.3", "agent-x"), "AUTH_INVALID");
        Assert.NotEmpty(bad.Message);
        env.ThrowsCode(() => env.Core.Login("no_such_user", CoreEnv.AdminLogin, "10.1.2.3", "agent-x"), "AUTH_INVALID");

        var failures = env.Store.ListAudit(100).Where(a => a.Action == "auth.login" && a.Result == "failure").ToList();
        Assert.Equal(2, failures.Count);
        Assert.All(failures, f => Assert.Equal("anonymous", f.ActorType));
        Assert.All(failures, f => Assert.Equal("AUTH_INVALID", f.Error));
        Assert.All(failures, f => Assert.Equal("10.1.2.3", f.Ip));
        var forAdmin = failures.Single(f => f.TargetId == env.Admin.Actor.Id);
        Assert.Contains("\"username\":\"admin\"", forAdmin.DetailsJson);
        Assert.Equal(sessionsBefore, env.Scalar("SELECT count(*) FROM sessions"));
    }

    [Fact]
    public void Login_DisabledUser_IsRejected_AndExistingTokenStopsWorking()
    {
        using var env = new CoreEnv();
        var teacherId = env.CreateUser("disable_me");
        var login = LoginRaw(env, "disable_me", CoreEnv.UserLogin);
        var token = login.Text("token")!;
        Assert.NotNull(env.Core.Authenticate(token));

        env.Clock.AdvanceSeconds(1);
        env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { status = "disabled" })).GetAwaiter().GetResult();

        Assert.Null(env.Core.Authenticate(token));
        env.ThrowsCode(() => env.Core.Login("disable_me", CoreEnv.UserLogin, null, null), "AUTH_INVALID");
    }

    [Fact]
    public void Authenticate_ExpiredSession_ReturnsNull()
    {
        using var env = new CoreEnv(sessionTtlMinutes: 10);
        var token = LoginRaw(env, "admin", CoreEnv.AdminLogin).Text("token")!;

        env.Clock.AdvanceMinutes(10);
        env.Clock.Advance(-1);
        Assert.NotNull(env.Core.Authenticate(token));
        env.Clock.Advance(1); // exactly at expiresAt -> expired
        Assert.Null(env.Core.Authenticate(token));
    }

    [Fact]
    public void Authenticate_TouchesSessionLastSeen_AndRejectsBlankTokens()
    {
        using var env = new CoreEnv();
        var token = LoginRaw(env, "admin", CoreEnv.AdminLogin).Text("token")!;
        var before = env.Store.GetSessionByTokenHash(Credentials.HashToken(token))!.LastSeenAt;

        env.Clock.AdvanceSeconds(42);
        Assert.NotNull(env.Core.Authenticate(token));
        Assert.Equal(before + 42_000, env.Store.GetSessionByTokenHash(Credentials.HashToken(token))!.LastSeenAt);

        Assert.Null(env.Core.Authenticate(null));
        Assert.Null(env.Core.Authenticate(""));
        Assert.Null(env.Core.Authenticate("   "));
        Assert.Null(env.Core.Authenticate("not-a-real-token"));
    }

    [Fact]
    public void Refresh_RotatesBothTokens_AndInvalidatesThePreviousPair()
    {
        using var env = new CoreEnv();
        env.Clock.AdvanceSeconds(3);
        var first = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        var oldToken = first.Text("token")!;
        var oldRefresh = first.Text("refreshToken")!;

        env.Clock.AdvanceSeconds(7);
        var second = Json(env.Core.RefreshSession(oldRefresh, "10.0.0.9", "classroom-tests"));
        var newToken = second.Text("token")!;
        var newRefresh = second.Text("refreshToken")!;

        Assert.NotEqual(oldToken, newToken);
        Assert.NotEqual(oldRefresh, newRefresh);
        Assert.NotEqual(newToken, newRefresh);
        Assert.Equal(env.Clock.Now + 60 * 60_000L, second.Long("expiresAt"));
        Assert.Equal("admin", second.GetProperty("user").Text("username"));

        Assert.Null(env.Core.Authenticate(oldToken));
        Assert.NotNull(env.Core.Authenticate(newToken));
        env.ThrowsCode(() => env.Core.RefreshSession(oldRefresh, null, null), "AUTH_INVALID");

        // the rotated refresh token can be used again and rotates the pair once more
        var third = Json(env.Core.RefreshSession(newRefresh, null, null));
        Assert.NotEqual(newToken, third.Text("token"));
        Assert.Null(env.Core.Authenticate(newToken));
        Assert.NotNull(env.Core.Authenticate(third.Text("token")));
    }

    [Fact]
    public void Refresh_RejectsRevokedAndExpiredSessions()
    {
        using var env = new CoreEnv(sessionTtlMinutes: 1);
        var login = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        var auth = env.Core.Authenticate(login.Text("token")!)!;
        env.Core.LogoutAsync(auth).GetAwaiter().GetResult();
        env.ThrowsCode(() => env.Core.RefreshSession(login.Text("refreshToken")!, null, null), "AUTH_INVALID");

        var second = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        env.Clock.AdvanceMinutes(1);
        env.ThrowsCode(() => env.Core.RefreshSession(second.Text("refreshToken")!, null, null), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.RefreshSession("garbage", null, null), "AUTH_INVALID");
    }

    [Fact]
    public async Task Logout_RevokesOnlyItsOwnSession_AndClosesOnlyItsConnections()
    {
        using var env = new CoreEnv();
        var loginA = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        var loginB = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        var tokenA = loginA.Text("token")!;
        var tokenB = loginB.Text("token")!;
        var authA = env.Core.Authenticate(tokenA)!;
        var authB = env.Core.Authenticate(tokenB)!;
        Assert.NotEqual(authA.UserSessionId, authB.UserSessionId);

        var connA = new FakeConnection(authA);
        var connB = new FakeConnection(authB);
        await env.Core.AttachConnectionAsync(connA.Connection);
        await env.Core.AttachConnectionAsync(connB.Connection);

        await env.Core.LogoutAsync(authA);

        Assert.NotEmpty(connA.CloseReasons);
        Assert.Empty(connB.CloseReasons);
        Assert.Null(env.Core.Authenticate(tokenA));
        Assert.NotNull(env.Core.Authenticate(tokenB));
        env.ThrowsCode(() => env.Core.RefreshSession(loginA.Text("refreshToken")!, null, null), "AUTH_INVALID");
        Assert.NotNull(env.Core.RefreshSession(loginB.Text("refreshToken")!, null, null));
    }

    [Fact]
    public void CreateUser_ValidatesInput_AndRejectsDuplicates()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();

        JsonElement Body(string username, string role = "teacher", string login = CoreEnv.UserLogin, params string[] rooms) =>
            Json(new { username, displayName = username, role, password = login, classroomIds = rooms });

        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("ab")), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("bad name")), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("valid_name", "student")), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("valid_name", login: "short")), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("valid_name", rooms: "no-such-room")), "VALIDATION_ERROR");

        var id = env.CreateUser("valid_name", "teacher", room);
        Assert.False(string.IsNullOrEmpty(id));
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("VALID_NAME")), "CONFLICT");
        env.ThrowsCode(() => env.Core.CreateUser(env.Admin, Body("valid_name")), "CONFLICT");
        env.ThrowsCode(() => env.Core.CreateUser(null, Body("anon_user")), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.CreateUser(env.LoginAuth("valid_name", CoreEnv.UserLogin), Body("by_teacher")), "FORBIDDEN");
    }

    [Fact]
    public void CreateUser_Teacher_GetsAssignedClassrooms_AdminGetsNone()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "1");
        var roomB = env.CreateClassroom("B", "2");

        var teacherId = env.CreateUser("scoped_teacher", "teacher", roomA, roomB);
        var teacher = GetUser(env, teacherId);
        Assert.Equal("teacher", teacher.Text("role"));
        Assert.Equal(new[] { roomA, roomB }.OrderBy(x => x), teacher.GetProperty("classroomIds").EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x));

        var adminId = env.CreateUser("second_admin", "admin", roomA);
        var secondAdmin = GetUser(env, adminId);
        Assert.Equal("admin", secondAdmin.Text("role"));
        Assert.Empty(secondAdmin.GetProperty("classroomIds").EnumerateArray());

        // the created teacher can log in and sees only the assigned classrooms
        var auth = env.LoginAuth("scoped_teacher", CoreEnv.UserLogin);
        var rooms = Json(env.Core.ListClassrooms(auth)).EnumerateArray().Select(r => r.Text("id")).ToList();
        Assert.Equal(2, rooms.Count);
        Assert.Contains(roomA, rooms);
        Assert.Contains(roomB, rooms);
    }

    [Fact]
    public async Task UpdateUser_ProtectsLastActiveAdmin_FromDemotionDisableAndDelete()
    {
        using var env = new CoreEnv();
        var adminId = env.Admin.Actor.Id;
        var oldLogin = LoginRaw(env, "admin", CoreEnv.AdminLogin);
        var oldToken = oldLogin.Text("token")!;

        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, adminId, Json(new { role = "teacher" })).GetAwaiter().GetResult(), "CONFLICT");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, adminId, Json(new { status = "disabled" })).GetAwaiter().GetResult(), "CONFLICT");
        env.ThrowsCode(() => env.Core.DeleteUserAsync(env.Admin, adminId).GetAwaiter().GetResult(), "CONFLICT");

        env.CreateUser("admin_two", "admin");
        var adminTwoAuth = env.LoginAuth("admin_two", CoreEnv.UserLogin);
        await env.Core.UpdateUserAsync(adminTwoAuth, adminId, Json(new { role = "teacher" }));

        // the demoted admin lost the role and the previous session was revoked
        Assert.Null(env.Core.Authenticate(oldToken));
        var demoted = env.LoginAuth("admin", CoreEnv.AdminLogin);
        Assert.Equal("teacher", demoted.Actor.Role);
        env.ThrowsCode(() => env.Core.ListUsers(demoted), "FORBIDDEN");

        // now the only remaining active admin is admin_two and cannot be removed either
        env.ThrowsCode(() => env.Core.DeleteUserAsync(adminTwoAuth, adminTwoAuth.Actor.Id).GetAwaiter().GetResult(), "CONFLICT");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(adminTwoAuth, adminTwoAuth.Actor.Id, Json(new { status = "disabled" })).GetAwaiter().GetResult(), "CONFLICT");
    }

    [Fact]
    public async Task UpdateUser_Disable_RevokesSessions_ClosesConnections_AndCanBeUndone()
    {
        using var env = new CoreEnv();
        var teacherId = env.CreateUser("blocked_teacher");
        var login = LoginRaw(env, "blocked_teacher", CoreEnv.UserLogin);
        var token = login.Text("token")!;
        var auth = env.Core.Authenticate(token)!;
        var conn = await env.ConnectUserAsync(auth);

        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { status = "disabled" }));
        Assert.NotEmpty(conn.CloseReasons);
        Assert.Null(env.Core.Authenticate(token));
        env.ThrowsCode(() => env.Core.Login("blocked_teacher", CoreEnv.UserLogin, null, null), "AUTH_INVALID");

        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { status = "active" }));
        Assert.NotNull(env.LoginAuth("blocked_teacher", CoreEnv.UserLogin));
    }

    [Fact]
    public async Task UpdateUser_PasswordChange_RevokesSessions_AndMakesOldLoginInvalid()
    {
        using var env = new CoreEnv();
        var teacherId = env.CreateUser("rotating_teacher");
        var login = LoginRaw(env, "rotating_teacher", CoreEnv.UserLogin);
        var token = login.Text("token")!;
        var auth = env.Core.Authenticate(token)!;
        var conn = await env.ConnectUserAsync(auth);

        var newLogin = string.Concat("Rotated", "!2345x");
        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { password = newLogin }));

        Assert.NotEmpty(conn.CloseReasons);
        Assert.Null(env.Core.Authenticate(token));
        env.ThrowsCode(() => env.Core.Login("rotating_teacher", CoreEnv.UserLogin, null, null), "AUTH_INVALID");
        Assert.NotNull(env.LoginAuth("rotating_teacher", newLogin));
    }

    [Fact]
    public async Task UpdateUser_ClassroomScope_OnlyReplacedWhenProvided_AndClearedForAdmins()
    {
        using var env = new CoreEnv();
        var roomA = env.CreateClassroom("A", "1");
        var roomB = env.CreateClassroom("B", "2");
        var teacherId = env.CreateUser("moved_teacher", "teacher", roomA);
        var teacherAuth = env.LoginAuth("moved_teacher", CoreEnv.UserLogin);

        // a rename must not touch the classroom scope
        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { displayName = "Новое имя" }));
        var afterRename = GetUser(env, teacherId);
        Assert.Equal("Новое имя", afterRename.Text("displayName"));
        Assert.Equal(new[] { roomA }, afterRename.GetProperty("classroomIds").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(roomA, Json(env.Core.GetClassroom(teacherAuth, roomA)).Text("id"));

        // an explicit list replaces the scope
        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { classroomIds = new[] { roomB } }));
        var afterMove = GetUser(env, teacherId);
        Assert.Equal(new[] { roomB }, afterMove.GetProperty("classroomIds").EnumerateArray().Select(x => x.GetString()!));
        env.ThrowsCode(() => env.Core.GetClassroom(teacherAuth, roomA), "FORBIDDEN");
        Assert.Equal(roomB, Json(env.Core.GetClassroom(teacherAuth, roomB)).Text("id"));

        // promoting to admin clears the classroom scope
        await env.Core.UpdateUserAsync(env.Admin, teacherId, Json(new { role = "admin", classroomIds = new[] { roomA } }));
        Assert.Empty(GetUser(env, teacherId).GetProperty("classroomIds").EnumerateArray());
        var promoted = env.LoginAuth("moved_teacher", CoreEnv.UserLogin);
        Assert.Equal(roomA, Json(env.Core.GetClassroom(promoted, roomA)).Text("id"));
        Assert.Equal(roomB, Json(env.Core.GetClassroom(promoted, roomB)).Text("id"));
    }

    [Fact]
    public async Task UpdateUser_ValidationErrors()
    {
        using var env = new CoreEnv();
        var id = env.CreateUser("patch_target");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { role = "superuser" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { status = "deleted" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { displayName = "" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { username = "x" })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { classroomIds = new[] { "missing" } })).GetAwaiter().GetResult(), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, "missing-user", Json(new { displayName = "x" })).GetAwaiter().GetResult(), "NOT_FOUND");

        var second = env.CreateUser("other_user");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(env.Admin, id, Json(new { username = "other_user" })).GetAwaiter().GetResult(), "CONFLICT");
        Assert.NotEqual(id, second);
    }

    [Fact]
    public async Task DeleteUser_ClosesConnections_RevokesSessions_AndRestoreBringsTheUserBack()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var id = env.CreateUser("deletable", "teacher", room);
        var login = LoginRaw(env, "deletable", CoreEnv.UserLogin);
        var token = login.Text("token")!;
        var auth = env.Core.Authenticate(token)!;
        var conn = await env.ConnectUserAsync(auth);

        await env.Core.DeleteUserAsync(env.Admin, id);

        Assert.NotEmpty(conn.CloseReasons);
        Assert.Null(env.Core.Authenticate(token));
        env.ThrowsCode(() => env.Core.Login("deletable", CoreEnv.UserLogin, null, null), "AUTH_INVALID");
        Assert.DoesNotContain(Json(env.Core.ListUsers(env.Admin)).EnumerateArray(), u => u.Text("id") == id);
        var deleted = env.Store.GetUserById(id)!;
        Assert.NotNull(deleted.DeletedAt);
        Assert.Equal("disabled", deleted.Status);
        Assert.Contains(env.Store.ListUsers(includeDeleted: true), u => u.Id == id);

        env.ThrowsCode(() => env.Core.RestoreUser(env.Admin, "missing"), "NOT_FOUND");
        var restored = Json(env.Core.RestoreUser(env.Admin, id));
        Assert.Equal("active", restored.Text("status"));
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("deletedAt").ValueKind);
        Assert.NotNull(env.LoginAuth("deletable", CoreEnv.UserLogin));
        Assert.Contains(Json(env.Core.ListUsers(env.Admin)).EnumerateArray(), u => u.Text("id") == id);
        env.ThrowsCode(() => env.Core.RestoreUser(env.Admin, id), "NOT_FOUND");
    }

    [Fact]
    public async Task RestoreUser_ConflictsWhenUsernameWasReused()
    {
        using var env = new CoreEnv();
        var oldId = env.CreateUser("reused_name");
        await env.Core.DeleteUserAsync(env.Admin, oldId);
        var newId = env.CreateUser("reused_name");
        Assert.NotEqual(oldId, newId);

        env.ThrowsCode(() => env.Core.RestoreUser(env.Admin, oldId), "CONFLICT");
        Assert.Equal("active", env.Store.GetUserById(newId)!.Status);
        Assert.NotNull(env.Store.GetUserById(oldId)!.DeletedAt);
    }

    [Fact]
    public void CreateUser_RequiresAdmin_AndUserListingIsAdminOnly()
    {
        using var env = new CoreEnv();
        env.CreateUser("plain_teacher", "teacher");
        var teacher = env.LoginAuth("plain_teacher", CoreEnv.UserLogin);

        env.ThrowsCode(() => env.Core.ListUsers(teacher), "FORBIDDEN");
        Assert.NotEmpty(Json(env.Core.ListAudit(teacher)).EnumerateArray());
        env.ThrowsCode(() => env.Core.GetSettings(teacher), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.CreateBackup(teacher), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.CreateUser(teacher, Json(new { username = "sneaky", password = CoreEnv.UserLogin })), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.UpdateUserAsync(teacher, teacher.Actor.Id, Json(new { role = "admin" })).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.DeleteUserAsync(teacher, env.Admin.Actor.Id).GetAwaiter().GetResult(), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.RestoreUser(teacher, env.Admin.Actor.Id), "FORBIDDEN");
    }

    [Fact]
    public void GetMe_ReturnsDifferentShapesForUsersAndWorkstations()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var me = Json(env.Core.GetMe(env.Admin));
        Assert.Equal("user", me.Text("kind"));
        Assert.Equal(env.Admin.Actor.Id, me.GetProperty("user").Text("id"));
        Assert.Equal("admin", me.GetProperty("user").Text("role"));

        env.ThrowsCode(() => env.Core.GetMe(null), "AUTH_INVALID");

        var enrolled = env.Enroll("self-pc", classroomId: room); // no registration key -> pending, classroom is ignored
        var wsAuth = env.Core.Authenticate(enrolled.Token)!;
        var wsMe = Json(env.Core.GetMe(wsAuth));
        Assert.Equal("workstation", wsMe.Text("kind"));
        Assert.Equal(enrolled.Id, wsMe.Text("id"));
        Assert.Equal("pending", wsMe.GetProperty("workstation").Text("registrationStatus"));
        Assert.Equal(JsonValueKind.Null, wsMe.GetProperty("workstation").GetProperty("classroomId").ValueKind);
    }
}
