using System.Text.Json;
using System.Text.Json.Nodes;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private long _lastLanReconcile;

    private async Task ReconcileLanPlaceholdersAsync(long now, CancellationToken ct)
    {
        var workstations = _store.ListWorkstations().Where(w => w.DeletedAt is null &&
            w.RegistrationStatus == "active" && w.AdminStatus == "active" && w.ClassroomId is not null).ToList();
        var agents = workstations.Where(w => w.RegistrationMethod != "lan").ToList();
        foreach (var manual in workstations.Where(w => w.RegistrationMethod == "lan"))
        {
            var agent = agents
                .Where(a => a.ClassroomId == manual.ClassroomId && a.Id != manual.Id &&
                    (string.Equals(a.Name, manual.Name, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a.DisplayName, manual.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrWhiteSpace(manual.IpAddress) &&
                      string.Equals(a.IpAddress, manual.IpAddress, StringComparison.OrdinalIgnoreCase))))
                .OrderByDescending(a => Online(a.Id))
                .ThenByDescending(a => a.LastSeenAt ?? 0)
                .FirstOrDefault();
            if (agent is null) continue;
            await MergeLanPlaceholderAsync(manual, agent, now, ct);
        }
    }

    private async Task MergeLanPlaceholderAsync(WorkstationRecord manual, WorkstationRecord agent, long now,
        CancellationToken ct)
    {
        var room = _store.GetClassroom(manual.ClassroomId!);
        if (room is not null && TryReassignLayout(room, manual.Id, agent.Id, out var layout) && layout is not null)
        {
            var revisionAuthor = _store.ListUsers().FirstOrDefault(u => u.Role == "admin" && u.Status == "active")?.Id;
            if (revisionAuthor is null) return;
            var saved = _store.SaveClassroomLayout(room.Id, room.Version, layout, NewId(), revisionAuthor, now);
            if (saved is null) return;
            _store.Audit(now, "system", "system", "system", "classroom.layout.reconcile", "classroom", room.Id,
                room.Id, detailsJson: JsonSerializer.Serialize(new { fromWorkstationId = manual.Id, toWorkstationId = agent.Id }));
        }
        _store.UpdateWorkstation(manual with
        {
            DeletedAt = now, RegistrationStatus = "revoked", UpdatedAt = now,
        });
        _store.Audit(now, "system", "system", "system", "workstation.lan.merge", "workstation", manual.Id,
            manual.ClassroomId,
            detailsJson: JsonSerializer.Serialize(new { mergedInto = agent.Id }));
        await PublishEventAsync("workstation.deleted", new { workstationId = manual.Id }, manual.ClassroomId,
            manual.Id, "info", ct);
        await PublishEventAsync("workstation.approved", new { workstationId = agent.Id, classroomId = agent.ClassroomId },
            agent.ClassroomId, agent.Id, "info", ct);
    }

    private static bool TryReassignLayout(ClassroomRecord room, string fromId, string toId, out string? layout)
    {
        layout = null;
        if (string.IsNullOrWhiteSpace(room.LayoutJson)) return false;
        JsonObject root;
        try
        {
            if (JsonNode.Parse(room.LayoutJson) is not JsonObject parsed) return false;
            root = parsed;
        }
        catch (JsonException) { return false; }
        if (root["schemaVersion"] is not JsonValue schema || !schema.TryGetValue<int>(out var version) || version != 3)
            return false;
        if (root["objects"] is not JsonArray objects) return false;
        var agentPlaced = objects.OfType<JsonObject>().Any(item => string.Equals(Text(item, "workstationId"), toId,
            StringComparison.Ordinal));
        var changed = false;
        for (var i = objects.Count - 1; i >= 0; i--)
        {
            if (objects[i] is not JsonObject item || !string.Equals(Text(item, "workstationId"), fromId,
                    StringComparison.Ordinal)) continue;
            if (string.Equals(Text(item, "type"), "workstation", StringComparison.Ordinal) && agentPlaced)
            {
                objects.RemoveAt(i);
                changed = true;
                continue;
            }
            item["workstationId"] = toId;
            changed = true;
        }
        if (root["groups"] is JsonArray groups)
        {
            for (var i = groups.Count - 1; i >= 0; i--)
            {
                if (groups[i] is not JsonObject group || group["workstationIds"] is not JsonArray members) continue;
                for (var j = members.Count - 1; j >= 0; j--)
                {
                    if (members[j] is not JsonValue value || !value.TryGetValue<string>(out var id) || id != fromId) continue;
                    var hasAgent = members.Any(member => member is JsonValue memberValue &&
                        memberValue.TryGetValue<string>(out var memberId) && memberId == toId);
                    if (hasAgent) members.RemoveAt(j);
                    else members[j] = toId;
                    changed = true;
                }
                var seen = false;
                for (var j = members.Count - 1; j >= 0; j--)
                {
                    if (members[j] is not JsonValue value || !value.TryGetValue<string>(out var id) || id != toId) continue;
                    if (seen) members.RemoveAt(j);
                    else seen = true;
                }
                if (members.Count == 0)
                {
                    groups.RemoveAt(i);
                    changed = true;
                }
            }
        }
        if (!changed) return false;
        layout = root.ToJsonString();
        return true;
    }

    private static string? Text(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
