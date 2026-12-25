namespace Classroom.Agent;

public sealed class AgentLogger
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _path;
    private const long MaxBytes = 2 * 1024 * 1024;

    public AgentLogger(string directory)
    {
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "agent.log");
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}: {exception.GetType().Name}: {exception.Message}");

    private void Write(string level, string message)
    {
        try
        {
            lock (_gate)
            {
                RotateIfNeeded();
                File.AppendAllText(_path,
                    $"{DateTimeOffset.UtcNow:O} {level} {message.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < MaxBytes) return;
        for (var index = 3; index >= 1; index--)
        {
            var older = Path.Combine(_directory, $"agent.{index}.log");
            var previous = index == 1 ? _path : Path.Combine(_directory, $"agent.{index - 1}.log");
            if (File.Exists(previous)) File.Move(previous, older, overwrite: true);
        }
    }
}
