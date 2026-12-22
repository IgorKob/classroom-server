using Classroom.Core;

namespace Classroom.Host;

public sealed class MaintenanceWorker(ServerCore core, string backupDirectory, double backupIntervalHours,
    ILogger<MaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastRetention = 0;
        long lastBackupCheck = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = core.Now();
                await core.SweepAsync(stoppingToken);
                if (now - lastRetention >= 3_600_000)
                {
                    lastRetention = now;
                    await core.RunRetentionAsync(stoppingToken);
                }
                if (now - lastBackupCheck >= 3_600_000)
                {
                    lastBackupCheck = now;
                    EnsureBackup();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Фоновое обслуживание завершилось ошибкой");
            }
            try { await Task.Delay(1000, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void EnsureBackup()
    {
        Directory.CreateDirectory(backupDirectory);
        var latest = Directory.GetFiles(backupDirectory, "classroom-*.db").Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue).Max();
        if (DateTime.UtcNow - latest < TimeSpan.FromHours(backupIntervalHours)) return;
        var keep = (int)Math.Clamp(core.Store.GetSettingLong("backup.keep") ?? 7, 1, 1000);
        var path = core.Store.Backup(backupDirectory, keep);
        logger.LogInformation("Создана резервная копия {File}", Path.GetFileName(path));
    }
}
