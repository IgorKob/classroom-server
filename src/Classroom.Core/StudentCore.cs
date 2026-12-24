using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed record StudentAuthContext(StudentRecord Student, StudentSessionRecord Session);

public sealed partial class ServerCore
{
    private object ViewStudent(StudentRecord s, bool activeSession = false) => new
    {
        id = s.Id, username = s.Username, displayName = s.DisplayName, role = "student", status = s.Status,
        createdAt = s.CreatedAt, updatedAt = s.UpdatedAt, lastLoginAt = s.LastLoginAt, activeSession,
        classroomIds = Array.Empty<string>(),
    };

    private static string AuditUsername(string username) => username.Length <= 64 ? username : username[..64];

    public IReadOnlyList<object> ListStudents(AuthContext? auth)
    {
        RequireAdmin(auth);
        var now = Now();
        return _store.ListStudents().Select(s => (object)ViewStudent(s, _store.HasActiveStudentSession(s.Id, now))).ToList();
    }

    public IReadOnlyList<object> ListStudentLogins(AuthContext? auth, int limit = 100)
    {
        RequireAdmin(auth);
        return _store.ListAudit(Math.Clamp(limit, 1, 500), action: "student.login")
            .Select(a => (object)ViewStudentActivity(a)).ToList();
    }

    public IReadOnlyList<object> ListStudentActivity(AuthContext? auth, int limit = 100)
    {
        RequireUser(auth);
        return _store.ListStudentActivity(Math.Clamp(limit, 1, 500))
            .Select(a => (object)ViewStudentActivity(a)).ToList();
    }

    private static object ViewStudentActivity(AuditRecord a) => new
    {
        id = a.Id, at = a.At, actorType = a.ActorType, actorId = a.ActorId, actorRole = a.ActorRole,
        action = a.Action, result = a.Result, error = a.Error, ip = a.Ip, details = ParseJson(a.DetailsJson),
    };

    public object CreateStudent(AuthContext? auth, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var username = body.RequiredText("username").Trim();
        RequireValidUsername(username);
        var displayName = body.Text("displayName")?.Trim();
        if (string.IsNullOrWhiteSpace(displayName)) displayName = username;
        if (displayName.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное имя");
        var initialSecret = body.RequiredText("password");
        RequirePassword(initialSecret);
        if (_store.GetStudentByUsername(username) is not null || _store.GetUserByUsername(username) is not null)
            throw new ProtocolException("CONFLICT", "Такой логин уже используется");
        var now = Now();
        var student = new StudentRecord(Guid.CreateVersion7().ToString(), username, displayName, "active",
            Credentials.HashPassword(initialSecret), now, now, null, ctx.Actor.Id, null, 1);
        _store.InsertStudent(student);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "student.create", "student", student.Id,
            detailsJson: JsonSerializer.Serialize(new { username, displayName }));
        return ViewStudent(student);
    }

    public object UpdateStudent(AuthContext? auth, string id, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var student = _store.GetStudentById(id);
        if (student is null || student.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Студент не найден");
        var now = Now();
        var displayName = body.Text("displayName")?.Trim() ?? student.DisplayName;
        if (displayName.Length is < 1 or > 128) throw new ProtocolException("VALIDATION_ERROR", "Некорректное имя");
        var status = body.Text("status") ?? student.Status;
        if (status is not ("active" or "disabled")) throw new ProtocolException("VALIDATION_ERROR", "Некорректный статус");
        var requestedSecret = body.Text("password");
        var secretChanged = requestedSecret is not null;
        if (secretChanged) RequirePassword(requestedSecret!);
        var updated = student with
        {
            DisplayName = displayName, Status = status, UpdatedAt = now,
            PasswordHash = secretChanged ? Credentials.HashPassword(requestedSecret!) : student.PasswordHash,
        };
        _store.UpdateStudent(updated);
        if (status == "disabled" || secretChanged) _store.RevokeStudentSessions(id, now);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "student.update", "student", id,
            detailsJson: JsonSerializer.Serialize(new { displayName, status, passwordChanged = secretChanged }));
        return ViewStudent(updated, _store.HasActiveStudentSession(id, now));
    }

    public object StudentLogin(string username, string credential, string? ip, string? clientVersion)
    {
        var now = Now();
        username = username.Trim();
        var student = _store.GetStudentByUsername(username);
        if (student is null || student.Status != "active" || student.DeletedAt is not null ||
            !Credentials.VerifyPassword(credential, student.PasswordHash))
        {
            _store.Audit(now, "student", student?.Id, "student", "student.login", "student", student?.Id,
                result: "failure", error: "AUTH_INVALID", ip: ip,
                detailsJson: JsonSerializer.Serialize(new
                {
                    username = AuditUsername(username), displayName = student?.DisplayName,
                }));
            throw new ProtocolException("AUTH_INVALID", "Неверный логин или пароль");
        }
        if (Credentials.IsLegacyPasswordHash(student.PasswordHash))
            student = student with { PasswordHash = Credentials.HashPassword(credential) };
        return IssueStudentSession(student, ip, clientVersion);
    }

    public object StudentRegister(string username, string credential, string? displayName, string? ip, string? clientVersion)
    {
        var now = Now();
        username = username.Trim();
        RequireValidUsername(username);
        var name = displayName?.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = username;
        if (name.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное имя");
        RequirePassword(credential);
        if (_store.GetStudentByUsername(username) is not null || _store.GetUserByUsername(username) is not null)
            throw new ProtocolException("CONFLICT", "Такой логин уже занят");
        var student = new StudentRecord(Guid.CreateVersion7().ToString(), username, name, "active",
            Credentials.HashPassword(credential), now, now, null, null, null, 1);
        _store.InsertStudent(student);
        _store.Audit(now, "student", student.Id, "student", "student.register", "student", student.Id, ip: ip,
            detailsJson: JsonSerializer.Serialize(new { username = student.Username, displayName = student.DisplayName }));
        return IssueStudentSession(student, ip, clientVersion);
    }

    private object IssueStudentSession(StudentRecord student, string? ip, string? clientVersion)
    {
        var now = Now();
        var accessValue = Credentials.NewSecret(36);
        var expiresAt = now + _options.SessionTtlMinutes * 60_000L;
        _store.InsertStudentSession(Guid.CreateVersion7().ToString(), student.Id, Credentials.HashToken(accessValue),
            now, expiresAt, now, ip, clientVersion);
        var updated = student with { LastLoginAt = now, UpdatedAt = now };
        _store.UpdateStudent(updated);
        _store.Audit(now, "student", updated.Id, "student", "student.login", "student", updated.Id,
            result: "success", ip: ip,
            detailsJson: JsonSerializer.Serialize(new { username = updated.Username, displayName = updated.DisplayName }));
        return new { token = accessValue, expiresAt, student = ViewStudent(updated, true) };
    }

    public StudentAuthContext? AuthenticateStudent(string? accessValue)
    {
        if (string.IsNullOrWhiteSpace(accessValue)) return null;
        var session = _store.GetStudentSessionByTokenHash(Credentials.HashToken(accessValue));
        if (session is null || session.RevokedAt is not null || session.ExpiresAt <= Now()) return null;
        var student = _store.GetStudentById(session.StudentId);
        if (student is null || student.DeletedAt is not null || student.Status != "active") return null;
        _store.TouchStudentSession(session.Id, Now());
        return new StudentAuthContext(student, session);
    }

    public object GetStudentMe(string? accessValue)
    {
        var auth = AuthenticateStudent(accessValue) ?? throw new ProtocolException("AUTH_INVALID", "Требуется вход студента");
        return new { kind = "student", student = ViewStudent(auth.Student, true), expiresAt = auth.Session.ExpiresAt };
    }

    public void StudentLogout(string? accessValue, string? ip = null)
    {
        var auth = AuthenticateStudent(accessValue) ?? throw new ProtocolException("AUTH_INVALID", "Требуется вход студента");
        var now = Now();
        _store.RevokeStudentSession(auth.Session.Id, now);
        _store.Audit(now, "student", auth.Student.Id, "student", "student.logout", "student", auth.Student.Id,
            result: "success", ip: ip,
            detailsJson: JsonSerializer.Serialize(new
            {
                username = auth.Student.Username, displayName = auth.Student.DisplayName,
                sessionId = auth.Session.Id,
            }));
    }

    public async Task<object> StudentLoginAndAnnounceAsync(string username, string credential, string? ip,
        string? clientVersion, CancellationToken ct = default)
    {
        var result = StudentLogin(username, credential, ip, clientVersion);
        await AnnounceStudentSessionAsync(result, "student.session.started", ct);
        return result;
    }

    public async Task<object> StudentRegisterAndAnnounceAsync(string username, string credential, string? displayName,
        string? ip, string? clientVersion, CancellationToken ct = default)
    {
        var result = StudentRegister(username, credential, displayName, ip, clientVersion);
        await AnnounceStudentSessionAsync(result, "student.session.started", ct);
        return result;
    }

    public async Task StudentLogoutAndAnnounceAsync(string? accessValue, string? ip = null,
        CancellationToken ct = default)
    {
        var auth = AuthenticateStudent(accessValue) ?? throw new ProtocolException("AUTH_INVALID", "Требуется вход студента");
        StudentLogout(accessValue, ip);
        await PublishEventAsync("student.session.ended", new
        {
            studentId = auth.Student.Id, username = auth.Student.Username, displayName = auth.Student.DisplayName,
            reason = "logout",
        }, null, null, "info", ct);
    }

    private async Task AnnounceStudentSessionAsync(object result, string type, CancellationToken ct)
    {
        var auth = AuthenticateStudent(JsonSerializer.SerializeToElement(result).Text("token"));
        if (auth is null) return;
        await PublishEventAsync(type, new
        {
            studentId = auth.Student.Id, username = auth.Student.Username, displayName = auth.Student.DisplayName,
            reason = "login",
        }, null, null, "info", ct);
    }
}
