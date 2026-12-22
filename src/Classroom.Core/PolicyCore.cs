using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private object ViewPolicy(PolicyRecord p)
    {
        var revision = _store.GetPolicyRevision(p.Id, p.CurrentRevision);
        return new
        {
            id = p.Id, type = p.Type, name = p.Name, description = p.Description, authorId = p.AuthorId,
            currentRevision = p.CurrentRevision, schemaVersion = revision?.SchemaVersion,
            parameters = revision is null ? (object?)null : ParseJson(revision.ParametersJson), sha256 = revision?.Sha256,
            createdAt = p.CreatedAt, updatedAt = p.UpdatedAt, deletedAt = p.DeletedAt, version = p.Version,
        };
    }

    public IReadOnlyList<object> ListPolicies(AuthContext? auth, bool includeDeleted = false)
    {
        var ctx = RequireUser(auth);
        return _store.ListPolicies(includeDeleted && ctx.Actor.IsAdmin).Select(p => (object)ViewPolicy(p)).ToList();
    }

    public object GetPolicy(AuthContext? auth, string id)
    {
        RequireUser(auth);
        var p = _store.GetPolicy(id);
        if (p is null) throw new ProtocolException("NOT_FOUND", "Политика не найдена");
        var revs = _store.ListPolicyRevisions(id).Select(r => new
        {
            id = r.Id, revision = r.Revision, schemaVersion = r.SchemaVersion,
            parameters = ParseJson(r.ParametersJson), sha256 = r.Sha256, createdBy = r.CreatedBy, createdAt = r.CreatedAt,
        });
        return new { policy = ViewPolicy(p), revisions = revs.ToList() };
    }

    private static (string Json, string Hash, int SchemaVersion) ReadPolicyParameters(JsonElement body)
    {
        var parameters = body.ObjectOrEmpty("parameters");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("VALIDATION_ERROR", "parameters должен быть объектом");
        var json = CanonicalJson.Normalize(parameters);
        if (json.Length > 262_144) throw new ProtocolException("VALIDATION_ERROR", "parameters слишком большие");
        var schemaVersion = body.Int("schemaVersion") ?? 1;
        if (schemaVersion < 1) throw new ProtocolException("VALIDATION_ERROR", "schemaVersion должен быть положительным");
        return (json, CanonicalJson.Hash(json), schemaVersion);
    }

    public async Task<object> CreatePolicyAsync(AuthContext? auth, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var now = Now();
        var type = body.RequiredText("type").Trim();
        var name = body.RequiredText("name").Trim();
        if (type.Length > 64 || name.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинный type или name");
        var description = body.Text("description") ?? "";
        if (description.Length > 2000) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное описание");
        var (json, hash, schemaVersion) = ReadPolicyParameters(body);
        var id = NewId();
        var policy = new PolicyRecord(id, type, name, description, ctx.Actor.Id, 1, now, now, null, 1);
        var revision = new PolicyRevisionRecord(NewId(), id, 1, schemaVersion, json, hash, ctx.Actor.Id, now);
        _store.InsertPolicy(policy, revision);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.create", "policy", id);
        await RecomputePoliciesAsync(null, now, ct);
        return ViewPolicy(policy);
    }

    public async Task<object> UpdatePolicyAsync(AuthContext? auth, string id, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var policy = _store.GetPolicy(id);
        if (policy is null || policy.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Политика не найдена");
        if (body.Text("type") is { } newType && newType != policy.Type)
            throw new ProtocolException("VALIDATION_ERROR", "Тип политики менять нельзя");
        var now = Now();
        var name = body.Text("name")?.Trim() ?? policy.Name;
        if (name.Length is < 1 or > 128) throw new ProtocolException("VALIDATION_ERROR", "Некорректное имя политики");
        var description = body.Text("description") ?? policy.Description;
        if (description.Length > 2000) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинное описание");
        var updated = policy with { Name = name, Description = description, UpdatedAt = now };
        if (body.TryProp("parameters", out _))
        {
            var (json, hash, schemaVersion) = ReadPolicyParameters(body);
            var next = policy.CurrentRevision + 1;
            var revision = new PolicyRevisionRecord(NewId(), id, next, schemaVersion, json, hash, ctx.Actor.Id, now);
            updated = updated with { CurrentRevision = next };
            _store.SavePolicyWithRevision(updated, revision);
        }
        else
        {
            _store.SavePolicy(updated);
        }
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.update", "policy", id);
        await RecomputePoliciesAsync(null, now, ct);
        return ViewPolicy(_store.GetPolicy(id) ?? updated);
    }

    public async Task DeletePolicyAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var policy = _store.GetPolicy(id);
        if (policy is null || policy.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Политика не найдена");
        var now = Now();
        _store.SavePolicy(policy with { DeletedAt = now, UpdatedAt = now });
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.delete", "policy", id);
        await RecomputePoliciesAsync(null, now, ct);
    }

    public async Task<object> RestorePolicyAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        var ctx = RequireAdmin(auth);
        var policy = _store.GetPolicy(id);
        if (policy is null || policy.DeletedAt is null) throw new ProtocolException("NOT_FOUND", "Удалённая политика не найдена");
        var now = Now();
        var restored = policy with { DeletedAt = null, UpdatedAt = now };
        _store.SavePolicy(restored);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.restore", "policy", id);
        await RecomputePoliciesAsync(null, now, ct);
        return ViewPolicy(_store.GetPolicy(id) ?? restored);
    }

    public IReadOnlyList<object> ListAssignments(AuthContext? auth, string? policyId = null)
    {
        var ctx = RequireUser(auth);
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        return _store.ListAssignments(policyId, includeRevoked: true).Where(a =>
                ctx.Actor.IsAdmin || a.TargetType == "classroom" && allowed.Contains(a.TargetId) ||
                a.TargetType == "workstation" && _store.GetWorkstationById(a.TargetId)?.ClassroomId is { } cid && allowed.Contains(cid))
            .Select(a => (object)new
            {
                id = a.Id, policyId = a.PolicyId, targetType = a.TargetType, targetId = a.TargetId,
                priority = a.Priority, validFrom = a.ValidFrom, expiresAt = a.ExpiresAt, createdBy = a.CreatedBy,
                createdAt = a.CreatedAt, revokedAt = a.RevokedAt,
            }).ToList();
    }

    private void EnsurePolicyTargetAccess(Actor actor, string targetType, string targetId)
    {
        if (actor.IsAdmin) return;
        if (!actor.IsTeacher || targetType != "classroom")
            throw new ProtocolException("FORBIDDEN", "Преподаватель назначает политику только своей аудитории");
        EnsureClassroomAccess(actor, targetId);
        EnsureLease(actor, targetId);
    }

    public async Task<object> AssignPolicyAsync(AuthContext? auth, string policyId, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsAdmin && !ctx.Actor.IsTeacher) throw new ProtocolException("FORBIDDEN", "Недостаточно прав");
        var policy = _store.GetPolicy(policyId);
        if (policy is null || policy.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Политика не найдена");
        var targetType = body.RequiredText("targetType");
        if (targetType is not ("workstation" or "classroom")) throw new ProtocolException("VALIDATION_ERROR", "targetType: workstation или classroom");
        var targetId = body.RequiredText("targetId");
        var targetExists = targetType == "classroom"
            ? _store.GetClassroom(targetId) is { DeletedAt: null }
            : _store.GetWorkstationById(targetId) is { DeletedAt: null };
        if (!targetExists) throw new ProtocolException("NOT_FOUND", "Цель назначения не найдена");
        EnsurePolicyTargetAccess(ctx.Actor, targetType, targetId);
        var now = Now();
        var priority = body.Int("priority") ?? 0;
        if (priority is < -1000 or > 1000) throw new ProtocolException("VALIDATION_ERROR", "priority: от -1000 до 1000");
        var validFrom = body.Long("validFrom");
        var expiresAt = body.Long("expiresAt");
        if (expiresAt is not null && expiresAt <= now) throw new ProtocolException("VALIDATION_ERROR", "expiresAt должен быть в будущем");
        if (validFrom is not null && expiresAt is not null && validFrom >= expiresAt)
            throw new ProtocolException("VALIDATION_ERROR", "validFrom должен быть раньше expiresAt");
        var assignment = new PolicyAssignmentRecord(NewId(), policyId, targetType, targetId, priority,
            validFrom, expiresAt, ctx.Actor.Id, now, null);
        _store.InsertAssignment(assignment);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.assign", "policy_assignment", assignment.Id,
            targetType == "classroom" ? targetId : null,
            detailsJson: JsonSerializer.Serialize(new { policyId, targetType, targetId, priority, validFrom, expiresAt }));
        await RecomputePoliciesAsync(null, now, ct);
        return new
        {
            id = assignment.Id, policyId, targetType, targetId, priority, validFrom, expiresAt,
            createdBy = assignment.CreatedBy, createdAt = assignment.CreatedAt, revokedAt = assignment.RevokedAt,
        };
    }

    public async Task RevokeAssignmentAsync(AuthContext? auth, string assignmentId, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var assignment = _store.ListAssignments(includeRevoked: true).FirstOrDefault(a => a.Id == assignmentId)
                         ?? throw new ProtocolException("NOT_FOUND", "Назначение не найдено");
        if (assignment.RevokedAt is not null) return;
        EnsurePolicyTargetAccess(ctx.Actor, assignment.TargetType, assignment.TargetId);
        var now = Now();
        if (!_store.RevokeAssignment(assignmentId, now)) return;
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "policy.unassign", "policy_assignment", assignmentId,
            assignment.TargetType == "classroom" ? assignment.TargetId : null,
            detailsJson: JsonSerializer.Serialize(new { assignment.PolicyId, assignment.TargetType, assignment.TargetId }));
        await RecomputePoliciesAsync(null, now, ct);
    }

    public IReadOnlyList<object> GetPolicyStates(AuthContext? auth, string workstationId)
    {
        var ctx = RequireUser(auth);
        var ws = _store.GetWorkstationById(workstationId);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        if (!ctx.Actor.IsAdmin)
        {
            if (ws.ClassroomId is null) throw new ProtocolException("FORBIDDEN", "ПК не назначен аудитории");
            EnsureClassroomAccess(ctx.Actor, ws.ClassroomId);
        }
        return _store.ListPolicyStates(workstationId).Select(s => (object)new
        {
            workstationId = s.WorkstationId, policyType = s.PolicyType, desired = ParseJson(s.DesiredJson),
            desiredHash = s.DesiredHash, reported = s.ReportedJson is null ? (object?)null : ParseJson(s.ReportedJson),
            reportedHash = s.ReportedHash, status = s.Status, error = s.Error, desiredAt = s.DesiredAt, reportedAt = s.ReportedAt,
        }).ToList();
    }

    private async Task SendPolicyDesiredAsync(ClientConnection connection, PolicyStateRecord state, CancellationToken ct)
    {
        var active = state.Status is not ("unassigned" or "conflict");
        await SendAsync(connection, "policy.desired", new
        {
            policyType = state.PolicyType, desired = active ? (object?)ParseJson(state.DesiredJson) : null,
            desiredHash = state.DesiredHash, conflict = state.Status == "conflict",
            unassigned = state.Status == "unassigned", at = Now(),
        }, ct);
    }

    public async Task RecomputePoliciesAsync(string? onlyWorkstationId, long now, CancellationToken ct = default)
    {
        await _policyGate.WaitAsync(ct);
        try
        {
            var candidates = _store.GetEffectivePolicyCandidates(now);
            var workstations = _store.ListWorkstations().Where(w => w.RegistrationStatus == "active" &&
                (onlyWorkstationId is null || w.Id == onlyWorkstationId));
            foreach (var ws in workstations)
            {
                var relevant = candidates.Where(c =>
                    c.TargetType == "workstation" && c.TargetId == ws.Id ||
                    c.TargetType == "classroom" && c.TargetId == ws.ClassroomId).ToList();
                var existing = _store.ListPolicyStates(ws.Id).ToDictionary(s => s.PolicyType, StringComparer.Ordinal);
                var types = relevant.Select(c => c.PolicyType).Concat(existing.Keys).Distinct(StringComparer.Ordinal);
                foreach (var type in types)
                {
                    existing.TryGetValue(type, out var old);
                    var choices = relevant.Where(c => c.PolicyType == type).ToList();
                    if (choices.Count == 0)
                    {
                        if (old is not null && (old.Status != "unassigned" || old.DesiredHash.Length > 0))
                        {
                            _store.SavePolicyDesired(ws.Id, type, "{}", "", "unassigned", now);
                            await SendToWorkstationAsync(ws.Id, Envelope.Create("policy.desired", new
                            {
                                policyType = type, desired = (object?)null, desiredHash = "", conflict = false, unassigned = true, at = now,
                            }), ct);
                        }
                        continue;
                    }
                    var specificity = choices.Max(c => c.TargetType == "workstation" ? 1 : 0);
                    var top = choices.Where(c => (c.TargetType == "workstation" ? 1 : 0) == specificity).ToList();
                    var maxPriority = top.Max(c => c.Priority);
                    top = top.Where(c => c.Priority == maxPriority).ToList();
                    var hashes = top.Select(c => c.ParametersHash).Distinct(StringComparer.Ordinal).ToList();
                    if (hashes.Count > 1)
                    {
                        if (old is null || old.Status != "conflict" || old.DesiredHash.Length > 0)
                        {
                            _store.SavePolicyDesired(ws.Id, type, "{}", "", "conflict", now);
                            await SendToWorkstationAsync(ws.Id, Envelope.Create("policy.desired", new
                            {
                                policyType = type, desired = (object?)null, desiredHash = "", conflict = true,
                                unassigned = false, at = now,
                                candidates = top.Select(c => new { c.PolicyId, c.Priority }).ToList(),
                            }), ct);
                        }
                        continue;
                    }
                    var selected = top[0];
                    var desiredJson = CanonicalJson.Normalize(selected.ParametersJson);
                    if (old is null || old.DesiredHash != selected.ParametersHash ||
                        old.Status is "unassigned" or "conflict")
                    {
                        _store.SavePolicyDesired(ws.Id, type, desiredJson, selected.ParametersHash, "pending", now);
                        await SendToWorkstationAsync(ws.Id, Envelope.Create("policy.desired", new
                        {
                            policyType = type, desired = (object?)ParseJson(desiredJson),
                            desiredHash = selected.ParametersHash, conflict = false, unassigned = false, at = now,
                            policyId = selected.PolicyId,
                        }), ct);
                    }
                }
            }
        }
        finally
        {
            _policyGate.Release();
        }
    }

    private async Task PolicyReportAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var policyType = e.Payload.RequiredText("policyType");
        var desiredHash = e.Payload.Text("desiredHash") ?? "";
        var state = _store.GetPolicyState(ws.Id, policyType)
                    ?? throw new ProtocolException("NOT_FOUND", "Желаемое состояние не найдено");
        if (desiredHash != state.DesiredHash || desiredHash.Length == 0)
            throw new ProtocolException("DESIRED_MISMATCH", "Отчёт относится к другой редакции политики");
        var now = Now();
        var reported = e.Payload.ObjectOrEmpty("reported");
        var reportedJson = CanonicalJson.Normalize(reported);
        var reportedHash = CanonicalJson.Hash(reportedJson);
        var error = e.Payload.Text("error");
        var status = !string.IsNullOrWhiteSpace(error) ? "error" : reportedHash == state.DesiredHash ? "applied" : "drift";
        if (!_store.SavePolicyReport(ws.Id, policyType, desiredHash, reportedJson, reportedHash, status, error, now))
            throw new ProtocolException("DESIRED_MISMATCH", "Желаемое состояние уже изменилось");
        _store.Audit(now, "workstation", ws.Id, "workstation", "policy.report", "workstation", ws.Id, ws.ClassroomId,
            status == "error" ? "failed" : "success", error, detailsJson: JsonSerializer.Serialize(new { policyType, status }));
        await SendAsync(connection, "policy.report.ack", new { policyType, status, reportedHash, desiredHash }, ct, e.Id);
        await PublishEventAsync("policy.report", new { workstationId = ws.Id, policyType, status, reportedHash, desiredHash, error },
            ws.ClassroomId, ws.Id, status is "drift" or "error" ? "warning" : "info", ct);
    }
}
