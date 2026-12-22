using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    public object GetLease(AuthContext? auth, string classroomId)
    {
        var ctx = RequireUser(auth);
        if (_store.GetClassroom(classroomId) is not { DeletedAt: null }) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, classroomId);
        var lease = _store.GetLease(classroomId);
        if (lease is not null && lease.ExpiresAt <= Now()) lease = null;
        return lease is null
            ? new { active = false }
            : new { active = true, lease.ClassroomId, lease.HolderId, lease.AcquiredAt, lease.RenewedAt, lease.ExpiresAt };
    }

    public async Task<object> AcquireLeaseAsync(AuthContext? auth, string classroomId, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsTeacher) throw new ProtocolException("FORBIDDEN", "Аренду получает преподаватель");
        if (_store.GetClassroom(classroomId) is not { DeletedAt: null }) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, classroomId);
        var now = Now();
        var ttl = Math.Clamp(body.LongOr("ttlSeconds", _options.LeaseDefaultSeconds), 30, 3600);
        var before = _store.GetLease(classroomId);
        var lease = _store.TryAcquireLease(classroomId, ctx.Actor.Id, now, now + ttl * 1000);
        if (lease is null) throw new ProtocolException("LEASE_BUSY", "Аудитория уже занята другим преподавателем");
        var action = before?.HolderId == ctx.Actor.Id && before.ExpiresAt > now ? "renewed" : "acquired";
        _store.RecordLeaseHistory(classroomId, ctx.Actor.Id, action, now, ctx.Actor.Id, "{}");
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.lease.acquire", "classroom", classroomId, classroomId);
        await PublishEventAsync("classroom.lease.acquired",
            new { classroomId, holderId = ctx.Actor.Id, lease.ExpiresAt }, classroomId, null, "info", ct);
        return new { active = true, lease.ClassroomId, lease.HolderId, lease.AcquiredAt, lease.RenewedAt, lease.ExpiresAt };
    }

    public object RenewLease(AuthContext? auth, string classroomId, JsonElement body)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsTeacher) throw new ProtocolException("FORBIDDEN", "Аренду продлевает преподаватель");
        EnsureClassroomAccess(ctx.Actor, classroomId);
        var now = Now();
        var ttl = Math.Clamp(body.LongOr("ttlSeconds", _options.LeaseDefaultSeconds), 30, 3600);
        var lease = _store.RenewLease(classroomId, ctx.Actor.Id, now, now + ttl * 1000)
                    ?? throw new ProtocolException("LEASE_EXPIRED", "Активная аренда не найдена");
        _store.RecordLeaseHistory(classroomId, ctx.Actor.Id, "renewed", now, ctx.Actor.Id, "{}");
        return new { active = true, lease.ClassroomId, lease.HolderId, lease.AcquiredAt, lease.RenewedAt, lease.ExpiresAt };
    }

    public async Task ReleaseLeaseAsync(AuthContext? auth, string classroomId, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var now = Now();
        var released = _store.ReleaseLease(classroomId, now, ctx.Actor.IsAdmin ? null : ctx.Actor.Id);
        if (released is null) throw new ProtocolException("LEASE_NOT_HELD", "Активная аренда не найдена");
        _store.RecordLeaseHistory(classroomId, released.HolderId, "released", now, ctx.Actor.Id, "{}");
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.lease.release", "classroom", classroomId, classroomId);
        await PublishEventAsync("classroom.lease.released",
            new { classroomId, holderId = released.HolderId, reason = "released" }, classroomId, null, "info", ct);
    }

    public async Task<object> ForceReleaseLeaseAsync(AuthContext? auth, string classroomId, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var now = Now();
        var released = _store.ReleaseLease(classroomId, now, null)
                       ?? throw new ProtocolException("LEASE_NOT_HELD", "Активная аренда не найдена");
        _store.RecordLeaseHistory(classroomId, released.HolderId, "force_released", now, ctx.Actor.Id, "{}");
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.lease.forceRelease",
            "classroom", classroomId, classroomId, detailsJson: JsonSerializer.Serialize(new { holderId = released.HolderId }));
        await SendToUserAsync(released.HolderId, Envelope.Create("classroom.lease.revoked",
            new { classroomId, reason = "force" }), ct);
        await PublishEventAsync("classroom.lease.released",
            new { classroomId, holderId = released.HolderId, reason = "force" }, classroomId, null, "info", ct);
        return new { released = true, classroomId, holderId = released.HolderId };
    }
}
