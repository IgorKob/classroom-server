using System.Diagnostics;
using System.Text.Json;
using System.Windows.Forms;

namespace Classroom.Agent;

public sealed class TrayApplication : ApplicationContext
{
    private readonly AgentStateStore _store;
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly HashSet<string> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly ToolStripMenuItem _statusItem;

    public TrayApplication(AgentStateStore store, AgentLogger logger)
    {
        _store = store;
        _statusItem = new ToolStripMenuItem("Состояние: запуск…") { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Открыть «Входящие»", null, (_, _) => OpenFolder(_store.ExportDirectory));
        menu.Items.Add("Открыть журнал", null, (_, _) => OpenFolder(_store.LogsDirectory));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitThread());
        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application, Text = "ClassroomAgent", Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => OpenFolder(_store.ExportDirectory);
        _timer = new System.Windows.Forms.Timer { Interval = 1500 };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
        Poll();
    }

    private void Poll()
    {
        try
        {
            var statusPath = Path.Combine(_store.Root, "status.json");
            string state = "нет связи", detail = "Состояние ещё не получено";
            if (File.Exists(statusPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(statusPath));
                var root = document.RootElement;
                state = root.TryGetProperty("state", out var stateValue) ? stateValue.GetString() ?? state : state;
                var reg = root.TryGetProperty("registrationStatus", out var regValue) ? regValue.GetString() : null;
                detail = $"{state} · {reg ?? "—"}";
                if (root.TryGetProperty("lastError", out var error) && error.ValueKind == JsonValueKind.String)
                    detail += " · " + error.GetString();
            }
            var label = state switch
            {
                "connected" => "подключён", "disconnected" => "нет связи",
                "revoked" => "доступ отозван", _ => state,
            };
            _statusItem.Text = "Состояние: " + label;
            _icon.Text = ("ClassroomAgent: " + detail).Length > 63
                ? ("ClassroomAgent: " + detail)[..63] : "ClassroomAgent: " + detail;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _statusItem.Text = "Состояние: файл состояния недоступен";
        }
        try
        {
            foreach (var path in Directory.EnumerateFiles(_store.NotificationsDirectory, "*.json")
                         .OrderBy(File.GetLastWriteTimeUtc))
            {
                if (!_shown.Add(Path.GetFileNameWithoutExtension(path))) continue;
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    var root = document.RootElement;
                    var title = root.TryGetProperty("title", out var titleValue) ? titleValue.GetString() ?? "ClassroomAgent" : "ClassroomAgent";
                    var message = root.TryGetProperty("message", out var messageValue) ? messageValue.GetString() ?? "" : "";
                    _icon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info);
                }
                catch (Exception ex) when (ex is IOException or JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
