using System.Text.Json;
using System.Net;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private object ViewClassroom(ClassroomRecord x) => new
    {
        id = x.Id, name = x.Name, number = x.Number, width = x.Width, height = x.Height,
        layout = JsonDocument.Parse(x.LayoutJson).RootElement.Clone(), createdAt = x.CreatedAt,
        updatedAt = x.UpdatedAt, deletedAt = x.DeletedAt, version = x.Version,
    };

    public IReadOnlyList<object> ListClassrooms(AuthContext? auth)
    {
        var ctx = RequireUser(auth);
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        return _store.ListClassrooms().Where(c => ctx.Actor.IsAdmin || allowed.Contains(c.Id))
            .Select(c => (object)ViewClassroom(c)).ToList();
    }

    public object GetClassroom(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var room = _store.GetClassroom(id);
        if (room is null || room.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, id);
        return ViewClassroom(room);
    }

    private static string ReadLayout(JsonElement body, string fallback)
    {
        if (!body.TryProp("layout", out var layout)) return fallback;
        if (layout.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("VALIDATION_ERROR", "layout должен быть объектом");
        var raw = layout.GetRawText();
        if (raw.Length > 2_000_000) throw new ProtocolException("VALIDATION_ERROR", "layout слишком большой");
        return raw;
    }

    public object CreateClassroom(AuthContext? auth, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var now = Now();
        var name = body.RequiredText("name").Trim();
        var number = body.RequiredText("number").Trim();
        if (name.Length > 128 || number.Length > 32) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное название или номер");
        var width = body.LongOr("width", 1200);
        var height = body.LongOr("height", 800);
        if (width is < 100 or > 10000 || height is < 100 or > 10000)
            throw new ProtocolException("VALIDATION_ERROR", "Некорректный размер аудитории");
        var room = new ClassroomRecord(NewId(), name, number, width, height, ReadLayout(body, "{}"), now, now, null, 1);
        _store.InsertClassroom(room);
        _store.AddClassroomRevision(NewId(), room.Id, 1, room.LayoutJson, ctx.Actor.Id, now);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.create", "classroom", room.Id, room.Id);
        return ViewClassroom(room);
    }

    public object UpdateClassroom(AuthContext? auth, string id, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var room = _store.GetClassroom(id);
        if (room is null || room.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        var now = Now();
        var name = body.Text("name")?.Trim() ?? room.Name;
        var number = body.Text("number")?.Trim() ?? room.Number;
        var width = body.LongOr("width", (long)room.Width);
        var height = body.LongOr("height", (long)room.Height);
        if (name.Length is < 1 or > 128 || number.Length is < 1 or > 32 || width is < 100 or > 10000 || height is < 100 or > 10000)
            throw new ProtocolException("VALIDATION_ERROR", "Некорректные параметры аудитории");
        var layout = ReadLayout(body, room.LayoutJson);
        var updated = room with { Name = name, Number = number, Width = width, Height = height, LayoutJson = layout, UpdatedAt = now };
        _store.UpdateClassroom(updated);
        if (layout != room.LayoutJson) _store.AddClassroomRevision(NewId(), id, updated.Version + 1, layout, ctx.Actor.Id, now);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.update", "classroom", id, id);
        return ViewClassroom(_store.GetClassroom(id) ?? updated);
    }

    public async Task DeleteClassroomAsync(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var room = _store.GetClassroom(id);
        if (room is null || room.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        var now = Now();
        _store.UpdateClassroom(room with { DeletedAt = now, UpdatedAt = now });
        _store.RemoveClassroomAssignments(id);
        foreach (var lease in _store.ListLeases().Where(l => l.ClassroomId == id))
        {
            var released = _store.ReleaseLease(id, now);
            if (released is not null)
                _store.RecordLeaseHistory(id, released.HolderId, "classroom_deleted", now, ctx.Actor.Id, "{}");
        }
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.delete", "classroom", id, id);
        await PublishEventAsync("classroom.deleted", new { classroomId = id }, id);
    }

    public async Task PurgeClassroomAsync(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var room = _store.GetClassroom(id);
        if (room is null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        var now = Now();
        foreach (var lease in _store.ListLeases().Where(l => l.ClassroomId == id).ToList())
        {
            var released = _store.ReleaseLease(id, now);
            if (released is not null)
                _store.RecordLeaseHistory(id, released.HolderId, "classroom_purged", now, ctx.Actor.Id, "{}");
        }
        _store.PurgeClassroom(id);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.purge", "classroom", id, id);
        await PublishEventAsync("classroom.deleted", new { classroomId = id, permanent = true }, id);
    }

    public object RestoreClassroom(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var room = _store.GetClassroom(id);
        if (room is null || room.DeletedAt is null) throw new ProtocolException("NOT_FOUND", "Удалённая аудитория не найдена");
        var now = Now();
        var restored = room with { DeletedAt = null, UpdatedAt = now };
        _store.UpdateClassroom(restored);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.restore", "classroom", id, id);
        return ViewClassroom(_store.GetClassroom(id) ?? restored);
    }

    public object CreateRegistrationKey(AuthContext? auth, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        var classroomId = body.RequiredText("classroomId");
        if (_store.GetClassroom(classroomId) is not { DeletedAt: null }) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        var now = Now();
        var ttl = body.LongOr("ttlSeconds", 3600);
        var maxUses = body.Int("maxUses") ?? 1;
        if (ttl is < 60 or > 2_592_000) throw new ProtocolException("VALIDATION_ERROR", "ttlSeconds: от 60 до 2592000");
        if (maxUses is < 1 or > 10_000) throw new ProtocolException("VALIDATION_ERROR", "maxUses: от 1 до 10000");
        var keyValue = "rk_" + Credentials.NewSecret(32);
        var key = new RegistrationKeyRecord(NewId(), Credentials.HashToken(keyValue), classroomId, ctx.Actor.Id,
            now + ttl * 1000, maxUses, 0, null, now);
        _store.InsertRegistrationKey(key);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "registration_key.create", "registration_key", key.Id, classroomId,
            detailsJson: JsonSerializer.Serialize(new { expiresAt = key.ExpiresAt, maxUses }));
        return new { id = key.Id, key = keyValue, classroomId, expiresAt = key.ExpiresAt, maxUses };
    }

    public IReadOnlyList<object> ListRegistrationKeys(AuthContext? auth)
    {
        RequireAdmin(auth);
        return _store.ListRegistrationKeys().Select(k => (object)new
        {
            id = k.Id, classroomId = k.ClassroomId, createdBy = k.CreatedBy, expiresAt = k.ExpiresAt,
            maxUses = k.MaxUses, uses = k.Uses, revokedAt = k.RevokedAt, createdAt = k.CreatedAt,
        }).ToList();
    }

    public object EnrollWorkstation(JsonElement body, string? ip)
    {
        var now = Now();
        var name = body.RequiredText("name").Trim();
        if (name.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное имя ПК");
        var displayName = body.Text("displayName")?.Trim();
        if (string.IsNullOrWhiteSpace(displayName)) displayName = name;
        if (displayName.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное отображаемое имя");
        RegistrationKeyRecord? key = null;
        string? classroomId = null;
        var plaintextKey = body.Text("registrationKey");
        if (!string.IsNullOrWhiteSpace(plaintextKey))
        {
            key = _store.ConsumeRegistrationKey(Credentials.HashToken(plaintextKey.Trim()), now)
                  ?? throw new ProtocolException("REGISTRATION_KEY_INVALID", "Ключ регистрации недействителен или исчерпан");
            classroomId = key.ClassroomId;
        }
        if (classroomId is not null && _store.GetClassroom(classroomId) is not { DeletedAt: null })
            throw new ProtocolException("VALIDATION_ERROR", "Аудитория не найдена");
        var id = NewId();
        var credentialValue = "ws_" + Credentials.NewSecret(36);
        var active = key is not null;
        var ws = new WorkstationRecord(id, name, displayName, classroomId, active ? "active" : "pending", "active",
            Credentials.HashToken(credentialValue), active ? "key" : "admin_approval",
            body.Text("clientVersion"), body.Text("osInfo"), ip, now, null, "offline", now, now, null, 1);
        _store.InsertWorkstation(ws);
        _store.Audit(now, "workstation", id, "workstation", "workstation.register", "workstation", id, classroomId,
            detailsJson: JsonSerializer.Serialize(new { method = ws.RegistrationMethod, status = ws.RegistrationStatus }));
        if (body.TryProp("modules", out var modulesArray) && modulesArray.ValueKind == JsonValueKind.Array)
            _store.ReplaceModules(id, ReadModules(id, modulesArray, now));
        return new { workstationId = id, credential = credentialValue, registrationStatus = ws.RegistrationStatus, classroomId };
    }

    private static List<WorkstationModuleRecord> ReadModules(string workstationId, JsonElement array, long now)
    {
        var list = new List<WorkstationModuleRecord>();
        if (array.ValueKind != JsonValueKind.Array) return list;
        foreach (var m in array.EnumerateArray())
        {
            var module = m.Text("module");
            var version = m.Text("version");
            if (string.IsNullOrWhiteSpace(module) || string.IsNullOrWhiteSpace(version)) continue;
            var capabilities = m.TryProp("capabilities", out var caps) ? caps.GetRawText() : "[]";
            list.Add(new WorkstationModuleRecord(workstationId, module, version, capabilities, now));
        }
        return list;
    }

    public async Task<object> ApproveWorkstationAsync(AuthContext? auth, string id, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        var classroomId = body.Text("classroomId") ?? ws.ClassroomId;
        if (classroomId is not null && _store.GetClassroom(classroomId) is not { DeletedAt: null })
            throw new ProtocolException("VALIDATION_ERROR", "Аудитория не найдена");
        var now = Now();
        var updated = ws with { ClassroomId = classroomId, RegistrationStatus = "active", UpdatedAt = now };
        _store.UpdateWorkstation(updated);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.approve", "workstation", id, classroomId);
        await SendToWorkstationAsync(id, Envelope.Create("enrollment.approved",
            new { workstationId = id, classroomId, registrationStatus = "active" }), ct);
        await PublishEventAsync("workstation.approved", new { workstationId = id, classroomId },
            classroomId, id, "info", ct);
        return ViewWorkstation(_store.GetWorkstationById(id) ?? updated, Online(id));
    }

    public async Task<object> UpdateWorkstationAsync(AuthContext? auth, string id, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        var now = Now();
        var registration = body.Text("registrationStatus") ?? ws.RegistrationStatus;
        var adminStatus = body.Text("adminStatus") ?? ws.AdminStatus;
        var classroomId = body.Text("classroomId") ?? ws.ClassroomId;
        var displayName = body.Text("displayName")?.Trim() ?? ws.DisplayName;
        if (registration is not ("pending" or "active" or "rejected" or "revoked"))
            throw new ProtocolException("VALIDATION_ERROR", "Некорректный registrationStatus");
        if (adminStatus is not ("active" or "disabled"))
            throw new ProtocolException("VALIDATION_ERROR", "Некорректный adminStatus");
        if (classroomId is not null && _store.GetClassroom(classroomId) is not { DeletedAt: null })
            throw new ProtocolException("VALIDATION_ERROR", "Аудитория не найдена");
        if (displayName.Length is < 1 or > 128) throw new ProtocolException("VALIDATION_ERROR", "Некорректное имя ПК");
        var updated = ws with
        {
            RegistrationStatus = registration, AdminStatus = adminStatus, ClassroomId = classroomId,
            DisplayName = displayName, UpdatedAt = now,
        };
        _store.UpdateWorkstation(updated);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.update", "workstation", id, classroomId,
            detailsJson: JsonSerializer.Serialize(new { registrationStatus = registration, adminStatus }));
        if (registration is "revoked" or "rejected" || adminStatus == "disabled")
        {
            ClientConnection? conn;
            lock (_gate) _workstationConnections.TryGetValue(id, out conn);
            if (conn is not null) await conn.CloseAsync("Доступ ПК отозван или отключён");
        }
        else if (registration == "active")
        {
            await SendToWorkstationAsync(id, Envelope.Create("workstation.status",
                new { workstationId = id, classroomId, registrationStatus = registration, adminStatus }), ct);
        }
        await PublishEventAsync("workstation.status", new { workstationId = id, classroomId, registrationStatus = registration, adminStatus },
            classroomId, id, "info", ct);
        return ViewWorkstation(_store.GetWorkstationById(id) ?? updated, Online(id));
    }

    public async Task DeleteWorkstationAsync(AuthContext? auth, string id)
    {
        var ctx = RequireAdmin(auth);
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        var now = Now();
        _store.UpdateWorkstation(ws with { DeletedAt = now, RegistrationStatus = "revoked", UpdatedAt = now });
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.delete", "workstation", id, ws.ClassroomId);
        ClientConnection? conn;
        lock (_gate) _workstationConnections.TryGetValue(id, out conn);
        if (conn is not null) await conn.CloseAsync("ПК удалён");
        await PublishEventAsync("workstation.deleted", new { workstationId = id }, ws.ClassroomId, id);
    }

    public async Task<object> RestoreWorkstationAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is null) throw new ProtocolException("NOT_FOUND", "Удалённый ПК не найден");
        var now = Now();
        var restored = ws with { DeletedAt = null, RegistrationStatus = "pending", UpdatedAt = now };
        _store.UpdateWorkstation(restored);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.restore", "workstation", id, ws.ClassroomId);
        await PublishEventAsync("workstation.restored", new { workstationId = id }, ws.ClassroomId, id, "info", ct);
        return ViewWorkstation(_store.GetWorkstationById(id) ?? restored, false);
    }

    public IReadOnlyList<object> ListWorkstations(AuthContext? auth)
    {
        var ctx = RequireUser(auth);
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        return _store.ListWorkstations().Where(w => ctx.Actor.IsAdmin || (w.ClassroomId is not null && allowed.Contains(w.ClassroomId)))
            .Select(w => ViewWorkstation(w, Online(w.Id))).ToList();
    }

    public IReadOnlyList<object> ListUnassignedWorkstations(AuthContext? auth)
    {
        RequireUser(auth);
        return _store.ListWorkstations()
            .Where(w => w.DeletedAt is null && w.RegistrationStatus == "pending" && w.ClassroomId is null)
            .Select(w => ViewWorkstation(w, Online(w.Id))).ToList();
    }

    public async Task<object> ClaimWorkstationAsync(AuthContext? auth, string id, JsonElement body,
        CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var classroomId = body.RequiredText("classroomId").Trim();
        var room = _store.GetClassroom(classroomId);
        if (room is null || room.DeletedAt is not null)
            throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, classroomId);
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is not null)
            throw new ProtocolException("NOT_FOUND", "ПК не найден");
        if (ws.RegistrationStatus != "pending" || ws.AdminStatus != "active")
            throw new ProtocolException("CONFLICT", "ПК уже принят или недоступен для принятия");
        var now = Now();
        if (!_store.TryClaimWorkstation(id, classroomId, now))
            throw new ProtocolException("CONFLICT", "ПК уже принят или недоступен для принятия");
        var updated = _store.GetWorkstationById(id)!;
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.claim", "workstation", id, classroomId);
        await SendToWorkstationAsync(id, Envelope.Create("enrollment.approved",
            new { workstationId = id, classroomId, registrationStatus = "active" }), ct);
        await PublishEventAsync("workstation.approved", new { workstationId = id, classroomId },
            classroomId, id, "info", ct);
        return ViewWorkstation(updated, Online(id));
    }

    public async Task<object> RegisterLanWorkstationAsync(AuthContext? auth, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var classroomId = body.RequiredText("classroomId").Trim();
        var room = _store.GetClassroom(classroomId);
        if (room is null || room.DeletedAt is not null)
            throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, classroomId);
        var rawIp = body.Text("ipAddress")?.Trim();
        if (string.IsNullOrWhiteSpace(rawIp) || !IPAddress.TryParse(rawIp, out var parsedIp) ||
            parsedIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ProtocolException("VALIDATION_ERROR", "Некорректный IP-адрес ПК");
        var ip = parsedIp.ToString();
        var name = body.Text("hostname")?.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "ПК " + ip;
        if (name.Length > 128) name = name[..128];
        var now = Now();
        var requestedId = body.Text("workstationId")?.Trim();
        WorkstationRecord? existing = null;
        if (!string.IsNullOrWhiteSpace(requestedId)) existing = _store.GetWorkstationById(requestedId);
        if (existing is { DeletedAt: not null }) existing = null;
        existing ??= _store.ListWorkstations().FirstOrDefault(w => w.DeletedAt is null &&
            string.Equals(w.IpAddress, ip, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (existing.AdminStatus != "active")
                throw new ProtocolException("CONFLICT", "ПК отключён");
            if (existing.RegistrationStatus == "pending")
            {
                if (existing.ClassroomId is not null)
                    throw new ProtocolException("CONFLICT", "ПК уже привязан к аудитории");
                return await ClaimWorkstationAsync(auth, existing.Id, body, ct);
            }
            if (existing.RegistrationStatus == "active")
            {
                if (existing.ClassroomId == classroomId)
                    return ViewWorkstation(existing, Online(existing.Id));
                var allowed = AllowedClassroomIds(ctx.Actor);
                if (!ctx.Actor.IsAdmin && (existing.ClassroomId is null || !allowed.Contains(existing.ClassroomId)))
                    throw new ProtocolException("FORBIDDEN", "ПК уже привязан к другой аудитории");
                var moved = existing with { ClassroomId = classroomId, UpdatedAt = now };
                _store.UpdateWorkstation(moved);
                _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.lan.move", "workstation",
                    existing.Id, classroomId,
                    detailsJson: JsonSerializer.Serialize(new { fromClassroomId = existing.ClassroomId, ipAddress = ip }));
                await PublishEventAsync("workstation.approved", new { workstationId = existing.Id, classroomId },
                    classroomId, existing.Id, "info", ct);
                await SendToWorkstationAsync(existing.Id, Envelope.Create("workstation.status",
                    new { workstationId = existing.Id, classroomId, registrationStatus = "active", adminStatus = "active" }), ct);
                return ViewWorkstation(_store.GetWorkstationById(existing.Id) ?? moved, Online(existing.Id));
            }
            throw new ProtocolException("CONFLICT", "ПК недоступен для переноса");
        }

        var id = NewId();
        var workstation = new WorkstationRecord(id, name, name, classroomId, "active", "active", null,
            "lan", null, null, ip, now, null, "offline", now, now, null, 1);
        _store.InsertWorkstation(workstation);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "workstation.lan.register", "workstation", id,
            classroomId, detailsJson: JsonSerializer.Serialize(new { ipAddress = ip }));
        await PublishEventAsync("workstation.approved", new { workstationId = id, classroomId }, classroomId, id,
            "info", ct);
        return ViewWorkstation(_store.GetWorkstationById(id) ?? workstation, false);
    }

    public object GetWorkstation(AuthContext? auth, string id)
    {
        if (auth is null) throw new ProtocolException("AUTH_INVALID", "Требуется авторизация");
        AuthContext ctx;
        if (auth.Actor.IsWorkstation)
        {
            if (auth.Actor.Id != id) throw new ProtocolException("FORBIDDEN", "Агент может смотреть только себя");
            ctx = auth;
        }
        else
        {
            ctx = RequireUser(auth);
        }
        var ws = _store.GetWorkstationById(id);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        if (ctx.Actor.IsTeacher)
        {
            if (ws.ClassroomId is null) throw new ProtocolException("FORBIDDEN", "ПК не назначен аудитории");
            EnsureClassroomAccess(ctx.Actor, ws.ClassroomId);
        }
        var modules = _store.GetModules(id).Select(m => new
        {
            module = m.Module, version = m.Version,
            capabilities = JsonDocument.Parse(m.CapabilitiesJson).RootElement.Clone(), reportedAt = m.ReportedAt,
        }).ToList();
        return new
        {
            workstation = ViewWorkstation(ws), modules, lease = ws.ClassroomId is null ? null : _store.GetLease(ws.ClassroomId),
        };
    }
}
