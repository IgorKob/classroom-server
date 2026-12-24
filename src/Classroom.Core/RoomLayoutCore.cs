using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private static readonly HashSet<string> LayoutEdges = ["top", "right", "bottom", "left"];
    private static readonly HashSet<string> LayoutOpenings = ["door", "window"];
    private static readonly HashSet<string> LayoutLines = ["passage", "wire"];
    private static readonly HashSet<string> LayoutShapes = ["rect", "ellipse"];

    public object SaveClassroomLayout(AuthContext? auth, string id, JsonElement body)
    {
        var ctx = RequireUser(auth);
        var room = _store.GetClassroom(id);
        if (room is null || room.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
        EnsureClassroomAccess(ctx.Actor, id);

        var expectedVersion = body.LongOr("expectedVersion", -1);
        if (expectedVersion < 1) throw new ProtocolException("VALIDATION_ERROR", "Нужна ожидаемая версия схемы");
        if (!body.TryProp("layout", out var layout) || layout.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("VALIDATION_ERROR", "layout должен быть объектом");
        var workstations = _store.ListWorkstations()
            .Where(w => w.ClassroomId == id)
            .Select(w => w.Id)
            .ToHashSet(StringComparer.Ordinal);
        ValidateRoomLayout(layout, room.Width, room.Height, workstations);
        var now = Now();
        var updated = _store.SaveClassroomLayout(id, expectedVersion, layout.GetRawText(), NewId(), ctx.Actor.Id, now);
        if (updated is null)
        {
            var current = _store.GetClassroom(id);
            if (current is null) throw new ProtocolException("NOT_FOUND", "Аудитория не найдена");
            throw new ProtocolException("VERSION_CONFLICT", $"Схема уже изменена до версии {current.Version}. Загрузите актуальную схему.");
        }
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "classroom.layout.update", "classroom", id, id,
            detailsJson: JsonSerializer.Serialize(new { version = updated.Version }));
        return ViewClassroom(updated);
    }

    public static void ValidateRoomLayout(JsonElement layout, double width, double height, IReadOnlySet<string> workstations)
    {
        if (layout.ValueKind != JsonValueKind.Object) Failed("Схема должна быть объектом");
        if (!layout.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var schemaVersion) || schemaVersion != 3)
            Failed("Поддерживается только схема версии 3");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        if (layout.TryGetProperty("objects", out var objects) && objects.ValueKind != JsonValueKind.Null)
        {
            if (objects.ValueKind != JsonValueKind.Array || objects.GetArrayLength() > 2000)
                Failed("objects должен быть массивом не более 2000 элементов");
            foreach (var item in objects.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) Failed("Объект схемы должен быть объектом");
                var objectId = RequiredText(item, "id", 80);
                if (!ids.Add(objectId)) Failed("Идентификаторы объектов должны быть уникальны");
                switch (RequiredText(item, "type", 24))
                {
                    case "workstation":
                        var workstationId = RequiredText(item, "workstationId", 128);
                        if (!workstations.Contains(workstationId)) Failed("ПК не относится к этой аудитории");
                        if (!placed.Add(workstationId)) Failed("ПК можно разместить только один раз");
                        Point(item, width, height);
                        var pcRotation = Integer(item, "rotation", 0, 270);
                        if (pcRotation % 90 != 0) Failed("Поворот ПК должен быть кратен 90 градусам");
                        break;
                    case "opening":
                        if (!LayoutOpenings.Contains(RequiredText(item, "opening", 16))) Failed("Неизвестный тип проёма");
                        var edge = RequiredText(item, "edge", 16);
                        if (!LayoutEdges.Contains(edge)) Failed("Проём должен находиться на стороне аудитории");
                        var edgeLength = edge is "top" or "bottom" ? width : height;
                        var offset = Number(item, "offset");
                        var length = Number(item, "length");
                        if (length < 16 || length > edgeLength || offset - length / 2 < -0.01 || offset + length / 2 > edgeLength + 0.01)
                            Failed("Проём выходит за сторону аудитории");
                        break;
                    case "line":
                        if (!LayoutLines.Contains(RequiredText(item, "line", 16))) Failed("Неизвестный тип линии");
                        if (!item.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array ||
                            points.GetArrayLength() is < 2 or > 200)
                            Failed("Линия должна состоять из 2–200 точек");
                        foreach (var point in points.EnumerateArray()) Coordinates(point, width, height);
                        if (item.TryGetProperty("line", out var lineKind) && lineKind.GetString() == "passage")
                            Number(item, "width", 4, 200);
                        ValidateAttachment(item, workstations);
                        break;
                    case "piece":
                        if (!LayoutShapes.Contains(RequiredText(item, "shape", 16))) Failed("Неизвестная форма предмета");
                        var x = Number(item, "x");
                        var y = Number(item, "y");
                        var w = Number(item, "w", 4, width);
                        var h = Number(item, "h", 4, height);
                        if (x + w / 2 > width + 0.01 || y + h / 2 > height + 0.01 || x - w / 2 < -0.01 || y - h / 2 < -0.01)
                            Failed("Предмет выходит за границы аудитории");
                        var pieceRotation = Integer(item, "rotation", 0, 359);
                        if (item.TryGetProperty("label", out var label) && label.ValueKind != JsonValueKind.Null &&
                            (label.ValueKind != JsonValueKind.String || label.GetString()!.Length > 80))
                            Failed("Подпись предмета слишком длинная");
                        ValidateAttachment(item, workstations);
                        break;
                    default:
                        Failed("Неизвестный тип объекта схемы");
                        break;
                }
            }
        }
        if (layout.TryGetProperty("groups", out var groups) && groups.ValueKind != JsonValueKind.Null)
        {
            if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() > 200)
                Failed("groups должен быть массивом не более 200 групп");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) Failed("Группа должна быть объектом");
                if (!ids.Add(RequiredText(group, "id", 80))) Failed("Идентификаторы объектов и групп должны быть уникальны");
                var name = RequiredText(group, "name", 80).Trim();
                if (name.Length == 0 || !names.Add(name)) Failed("Имена групп должны быть непустыми и уникальными");
                var color = RequiredText(group, "color", 7);
                if (color.Length != 7 || color[0] != '#' || !color[1..].All(Uri.IsHexDigit))
                    Failed("Цвет группы должен быть в формате #RRGGBB");
                if (!group.TryGetProperty("workstationIds", out var members) || members.ValueKind != JsonValueKind.Array ||
                    members.GetArrayLength() == 0)
                    Failed("Группа должна содержать хотя бы один ПК");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in members.EnumerateArray())
                {
                    var memberId = member.ValueKind == JsonValueKind.String ? member.GetString() : null;
                    if (memberId is null || !workstations.Contains(memberId) || !seen.Add(memberId))
                        Failed("Состав группы содержит неизвестный или повторяющийся ПК");
                }
            }
        }
    }

    private static JsonElement Point(JsonElement item, double width, double height)
    {
        var x = Number(item, "x");
        var y = Number(item, "y");
        if (x < 0 || x > width || y < 0 || y > height) Failed("Точка выходит за границы аудитории");
        return item;
    }

    private static void ValidateAttachment(JsonElement item, IReadOnlySet<string> workstations)
    {
        if (!item.TryGetProperty("workstationId", out var link) || link.ValueKind == JsonValueKind.Null) return;
        if (link.ValueKind != JsonValueKind.String || !workstations.Contains(link.GetString()!))
            Failed("Объект привязан к ПК не из этой аудитории");
    }

    private static double Coordinates(JsonElement point, double width, double height)
    {
        if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2) Failed("Точка должна содержать x и y");
        var x = Finite(point[0], "x");
        var y = Finite(point[1], "y");
        if (x < 0 || x > width || y < 0 || y > height) Failed("Точка выходит за границы аудитории");
        return x;
    }

    private static string RequiredText(JsonElement item, string name, int maxLength)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            Failed($"Поле {name} обязательно");
        var text = value.GetString()!.Trim();
        if (text.Length == 0 || text.Length > maxLength) Failed($"Поле {name} слишком длинное или пустое");
        return text;
    }

    private static double Number(JsonElement item, string name, double min = 0, double max = double.MaxValue)
    {
        if (!item.TryGetProperty(name, out var value)) Failed($"Поле {name} обязательно");
        var number = Finite(value, name);
        if (number < min || number > max) Failed($"Поле {name} вне допустимого диапазона");
        return number;
    }

    private static int Integer(JsonElement item, string name, int min, int max)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
            Failed($"Поле {name} вне допустимого диапазона");
        if (!value.TryGetInt32(out var number) || number < min || number > max)
            Failed($"Поле {name} вне допустимого диапазона");
        return number;
    }

    private static double Finite(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Number) Failed($"Поле {name} должно быть числом");
        var number = value.GetDouble();
        if (!double.IsFinite(number)) Failed($"Поле {name} должно быть числом");
        return number;
    }

    private static void Failed(string message) => throw new ProtocolException("VALIDATION_ERROR", message);
}
