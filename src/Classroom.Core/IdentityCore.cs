using System.Text.Json;
using System.Text.RegularExpressions;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private static readonly Regex UsernamePattern = new("^[A-Za-z0-9_.-]{3,64}$", RegexOptions.Compiled);

    public object Login(string username, string password, string? ip, string? clientVersion)
    {
        var now = Now();
        var user = _store.GetUserByUsername(username.Trim());
        if (user is null || user.Status != "active" || user.DeletedAt is not null ||
            !Credentials.VerifyPassword(password, user.PasswordHash))
        {
            _store.Audit(now, "anonymous", null, null, "auth.login", "user", user?.Id, result: "failure",
                error: "AUTH_INVALID", ip: ip, detailsJson: JsonSerializer.Serialize(new { username = username.Length <= 64 ? username : username[..64] }));
            throw new ProtocolException("AUTH_INVALID", "Неверный логин или пароль");
        }
        if (Credentials.IsLegacyPasswordHash(user.PasswordHash))
            user = user with { PasswordHash = Credentials.HashPassword(password) };
        return IssueSession(user, now, ip, clientVersion);
    }

    private object IssueSession(UserRecord user, long now, string? ip, string? clientVersion)
    {
        var accessValue = Credentials.NewSecret(36);
        var refreshValue = Credentials.NewSecret(36);
        var sessionId = NewId();
        var expiresAt = now + _options.SessionTtlMinutes * 60_000L;
        _store.InsertSession(sessionId, user.Id, Credentials.HashToken(accessValue), Credentials.HashToken(refreshValue),
            now, expiresAt, ip, clientVersion);
        var updated = user with { LastLoginAt = now, UpdatedAt = now };
        _store.UpdateUser(updated);
        _store.Audit(now, "user", user.Id, user.Role, "auth.login", "session", sessionId, result: "success", ip: ip);
        return new
        {
            token = accessValue, refreshToken = refreshValue, expiresAt, user = ViewUser(updated),
        };
    }

    public object RefreshSession(string refreshInput, string? ip, string? clientVersion)
    {
        var now = Now();
        var session = _store.GetSessionByRefreshHash(Credentials.HashToken(refreshInput));
        if (session is null || session.RevokedAt is not null || session.ExpiresAt <= now)
            throw new ProtocolException("AUTH_INVALID", "Сессия истекла");
        var user = _store.GetUserById(session.UserId);
        if (user is null || user.Status != "active" || user.DeletedAt is not null)
            throw new ProtocolException("AUTH_INVALID", "Учётная запись недоступна");
        var accessValue = Credentials.NewSecret(36);
        var refreshValue = Credentials.NewSecret(36);
        var expiresAt = now + _options.SessionTtlMinutes * 60_000L;
        _store.RotateSession(session.Id, Credentials.HashToken(accessValue), Credentials.HashToken(refreshValue), expiresAt, now);
        return new { token = accessValue, refreshToken = refreshValue, expiresAt, user = ViewUser(user) };
    }

    public async Task LogoutAsync(AuthContext auth)
    {
        var ctx = RequireUser(auth);
        if (ctx.UserSessionId is null) return;
        _store.RevokeSession(ctx.UserSessionId, Now());
        List<ClientConnection> targets;
        lock (_gate)
            targets = _userConnections.TryGetValue(ctx.Actor.Id, out var set)
                ? set.Where(c => c.Auth.UserSessionId == ctx.UserSessionId).ToList() : [];
        foreach (var c in targets) await c.CloseAsync("Выход из сессии");
    }

    public IReadOnlyList<object> ListUsers(AuthContext? auth)
    {
        RequireAdmin(auth);
        return _store.ListUsers().Select(u => (object)ViewUser(u)).ToList();
    }

    private static void RequireValidUsername(string username)
    {
        if (!UsernamePattern.IsMatch(username))
            throw new ProtocolException("VALIDATION_ERROR", "Логин: 3–64 символа A-Z, a-z, 0-9, точка, дефис, подчёркивание");
    }

    private static void RequirePassword(string value)
    {
        if (value.Length is < 8 or > 256)
            throw new ProtocolException("VALIDATION_ERROR", "Пароль должен быть от 8 до 256 символов");
    }

    private void ValidateClassroomsExist(IEnumerable<string> ids)
    {
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            if (_store.GetClassroom(id) is not { DeletedAt: null })
                throw new ProtocolException("VALIDATION_ERROR", $"Аудитория не найдена: {id}");
    }

    public object CreateUser(AuthContext? auth, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var username = body.RequiredText("username").Trim();
        RequireValidUsername(username);
        var displayName = body.Text("displayName")?.Trim();
        if (string.IsNullOrWhiteSpace(displayName)) displayName = username;
        if (displayName.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное имя");
        var role = body.Text("role") ?? "teacher";
        if (role is not ("admin" or "teacher")) throw new ProtocolException("VALIDATION_ERROR", "Роль: admin или teacher");
        var value = body.RequiredText("password");
        RequirePassword(value);
        if (_store.GetUserByUsername(username) is not null || _store.GetStudentByUsername(username) is not null)
            throw new ProtocolException("CONFLICT", "Такой логин уже используется");
        var classroomIds = body.Texts("classroomIds").ToList();
        ValidateClassroomsExist(classroomIds);
        var now = Now();
        var user = new UserRecord(NewId(), username, displayName, role, "active", Credentials.HashPassword(value),
            now, now, null, null, 1);
        _store.InsertUser(user);
        _store.SetUserClassrooms(user.Id, role == "teacher" ? classroomIds : []);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "user.create", "user", user.Id,
            detailsJson: JsonSerializer.Serialize(new { role, classroomIds = role == "teacher" ? classroomIds : [] }));
        return ViewUser(user);
    }

    public async Task<object> UpdateUserAsync(AuthContext? auth, string id, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var user = _store.GetUserById(id);
        if (user is null || user.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Пользователь не найден");
        var now = Now();
        var newRole = body.Text("role") ?? user.Role;
        var newStatus = body.Text("status") ?? user.Status;
        if (newRole is not ("admin" or "teacher")) throw new ProtocolException("VALIDATION_ERROR", "Некорректная роль");
        if (newStatus is not ("active" or "disabled")) throw new ProtocolException("VALIDATION_ERROR", "Некорректный статус");
        var displayName = body.Text("displayName")?.Trim() ?? user.DisplayName;
        if (displayName.Length is < 1 or > 128) throw new ProtocolException("VALIDATION_ERROR", "Некорректное имя");
        var username = body.Text("username")?.Trim() ?? user.Username;
        RequireValidUsername(username);
        var duplicate = _store.ListUsers().Any(u => u.Id != id && string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        if (duplicate) throw new ProtocolException("CONFLICT", "Такой логин уже используется");
        if ((user.Role == "admin" && user.Status == "active") &&
            (newRole != "admin" || newStatus != "active") &&
            _store.ListUsers().Count(u => u.Role == "admin" && u.Status == "active") <= 1)
            throw new ProtocolException("CONFLICT", "Нельзя отключить последнего активного администратора");
        var hash = user.PasswordHash;
        if (body.Text("password") is { } newPassword)
        {
            RequirePassword(newPassword);
            hash = Credentials.HashPassword(newPassword);
        }
        var updated = user with
        {
            Username = username, DisplayName = displayName, Role = newRole, Status = newStatus,
            PasswordHash = hash, UpdatedAt = now,
        };
        _store.UpdateUser(updated);
        if (body.TryProp("classroomIds", out _))
        {
            var ids = body.Texts("classroomIds").ToList();
            ValidateClassroomsExist(ids);
            _store.SetUserClassrooms(id, newRole == "teacher" ? ids : []);
        }
        if (newStatus == "disabled" || newRole != user.Role || hash != user.PasswordHash)
        {
            _store.RevokeUserSessions(id, now);
            await CloseUserConnectionsAsync(id, "Права или пароль изменены");
        }
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "user.update", "user", id,
            detailsJson: JsonSerializer.Serialize(new { role = newRole, status = newStatus, passwordChanged = hash != user.PasswordHash }));
        return ViewUser(updated);
    }

    public async Task DeleteUserAsync(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var user = _store.GetUserById(id);
        if (user is null || user.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Пользователь не найден");
        if (id == ctx.Actor.Id) throw new ProtocolException("CONFLICT", "Нельзя удалить собственную учётную запись");
        if (user.Role == "admin" && user.Status == "active" &&
            _store.ListUsers().Count(u => u.Role == "admin" && u.Status == "active") <= 1)
            throw new ProtocolException("CONFLICT", "Нельзя удалить последнего активного администратора");
        var now = Now();
        _store.UpdateUser(user with { DeletedAt = now, Status = "disabled", UpdatedAt = now });
        _store.RevokeUserSessions(id, now);
        await CloseUserConnectionsAsync(id, "Учётная запись удалена");
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "user.delete", "user", id);
    }

    public async Task PurgeUserAsync(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var user = _store.GetUserById(id);
        if (user is null) throw new ProtocolException("NOT_FOUND", "Пользователь не найден");
        if (id == ctx.Actor.Id) throw new ProtocolException("CONFLICT", "Нельзя удалить собственную учётную запись");
        if (user.Role == "admin" && user.DeletedAt is null && user.Status == "active" &&
            _store.ListUsers().Count(u => u.Role == "admin" && u.Status == "active" &&
                                         !string.Equals(u.Id, id, StringComparison.Ordinal)) == 0)
            throw new ProtocolException("CONFLICT", "Нельзя удалить последнего активного администратора");
        if (_store.CountUserPolicyReferences(id) > 0)
            throw new ProtocolException("CONFLICT",
                "У сотрудника есть созданные политики. Сначала удалите или переназначьте их.");
        var now = Now();
        foreach (var transfer in _store.ListStaffTransfersForUser(id))
            TryDelete(StoredFilePath(transfer.StorageKey));
        _store.PurgeUser(id, ctx.Actor.Id, now);
        await CloseUserConnectionsAsync(id, "Учётная запись удалена навсегда");
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "user.purge", "user", id);
    }

    public object RestoreUser(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var user = _store.GetUserById(id);
        if (user is null || user.DeletedAt is null) throw new ProtocolException("NOT_FOUND", "Удалённый пользователь не найден");
        if (_store.ListUsers().Any(u => u.Id != id && string.Equals(u.Username, user.Username, StringComparison.OrdinalIgnoreCase)))
            throw new ProtocolException("CONFLICT", "Логин уже занят другим пользователем");
        var now = Now();
        var restored = user with { DeletedAt = null, Status = "active", UpdatedAt = now };
        _store.UpdateUser(restored);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "user.restore", "user", id);
        return ViewUser(restored);
    }

    private async Task CloseUserConnectionsAsync(string userId, string reason)
    {
        List<ClientConnection> targets;
        lock (_gate) targets = _userConnections.TryGetValue(userId, out var set) ? set.ToList() : [];
        foreach (var c in targets) await c.CloseAsync(reason);
    }
}
