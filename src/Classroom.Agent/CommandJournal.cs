using System.Text.Json;

namespace Classroom.Agent;

public sealed record CommandJournalEntry
{
    public required string CommandId { get; init; }
    public required string Module { get; init; }
    public required string Action { get; init; }
    public required string Status { get; init; }
    public JsonElement? Result { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public long UpdatedAt { get; init; }
}

public sealed class CommandJournal
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, CommandJournalEntry> _entries;

    public CommandJournal(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (File.Exists(_path))
        {
            try
            {
                _entries = JsonSerializer.Deserialize<Dictionary<string, CommandJournalEntry>>(
                    File.ReadAllText(_path), AgentJson.Options) ?? [];
            }
            catch (JsonException)
            {
                var corrupt = _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Move(_path, corrupt, overwrite: true);
                _entries = [];
            }
        }
        else _entries = [];
    }

    public CommandJournalEntry? Get(string commandId)
    {
        lock (_gate) return _entries.TryGetValue(commandId, out var entry) ? entry : null;
    }

    public void Put(CommandJournalEntry entry)
    {
        lock (_gate)
        {
            _entries[entry.CommandId] = entry;
            Save();
        }
    }

    public int MarkInflightUnknown(long now)
    {
        lock (_gate)
        {
            var changed = 0;
            foreach (var pair in _entries.ToList())
            {
                if (pair.Value.Status is not ("acked" or "running")) continue;
                _entries[pair.Key] = pair.Value with
                {
                    Status = "unknown", ErrorCode = "AGENT_RESTART",
                    ErrorMessage = "Агент перезапущен до подтверждения результата", UpdatedAt = now,
                };
                changed++;
            }
            if (changed > 0) Save();
            return changed;
        }
    }

    public void Prune(long olderThan, int keep = 500)
    {
        lock (_gate)
        {
            var expired = _entries.Values
                .Where(e => e.Status is not ("acked" or "running") && e.UpdatedAt < olderThan)
                .OrderBy(e => e.UpdatedAt).ToList();
            foreach (var entry in expired) _entries.Remove(entry.CommandId);
            foreach (var entry in _entries.Values.OrderByDescending(e => e.UpdatedAt).Skip(keep).ToList())
                _entries.Remove(entry.CommandId);
            Save();
        }
    }

    private void Save()
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, AgentJson.Options));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
