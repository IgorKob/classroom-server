using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Contracts;

namespace Classroom.Agent;

public sealed class DeliveryReceiver
{
    private readonly AgentStateStore _store;
    private readonly CoreApiClient _api;
    private readonly AgentLogger _logger;
    private readonly Func<long> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DeliveryReceiver(AgentStateStore store, CoreApiClient api, AgentLogger logger, Func<long>? clock = null)
    {
        _store = store;
        _api = api;
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task ReceiveAsync(JsonElement payload,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = payload.RequiredText("deliveryId");
            if (id.Length > 128 || id.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
                throw new AgentCommandException("VALIDATION_ERROR", "Некорректный deliveryId");
            var directory = Path.Combine(_store.InboxDirectory, id);
            var receiptPath = Path.Combine(directory, "receipt.json");
            if (File.Exists(receiptPath))
            {
                // A lost delivery.ack is retried by Core; acknowledge the already stored message again.
                await send("delivery.ack", new { deliveryId = id, status = "delivered" }, ct);
                return;
            }

            Directory.CreateDirectory(directory);
            var text = payload.Text("text")?.Trim() ?? "";
            if (text.Length > 4000) throw new AgentCommandException("VALIDATION_ERROR", "Текст доставки слишком длинный");
            JsonElement attachment = default;
            var hasAttachment = payload.TryProp("attachment", out attachment) &&
                                attachment.ValueKind == JsonValueKind.Object;
            string? savedFile = null;
            long sizeBytes = 0;
            string? digest = null;
            if (hasAttachment)
            {
                var originalName = attachment.RequiredText("fileName");
                var fileName = SafeFileName(originalName);
                sizeBytes = attachment.Long("sizeBytes") ?? throw new AgentCommandException("VALIDATION_ERROR", "Не указан размер вложения");
                if (sizeBytes is < 0 or > 53_687_091_200) throw new AgentCommandException("VALIDATION_ERROR", "Недопустимый размер вложения");
                digest = attachment.Text("sha256");
                if (digest is { Length: not 64 }) throw new AgentCommandException("VALIDATION_ERROR", "Некорректный SHA-256");
                var url = attachment.RequiredText("downloadUrl");
                var downloadGrant = attachment.RequiredText("downloadToken");
                var finalPath = Path.GetFullPath(Path.Combine(directory, fileName));
                if (!finalPath.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new AgentCommandException("VALIDATION_ERROR", "Путь вложения выходит за каталог входящих");
                var temporary = finalPath + "." + Guid.NewGuid().ToString("N") + ".part";
                long lastReported = 0;
                long lastAt = 0;
                try
                {
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                     65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        await _api.DownloadAttachmentAsync(url, downloadGrant, sizeBytes, output, async total =>
                        {
                            // Progress is throttled by bytes and time to keep the WS responsive on large files.
                            var now = _clock();
                            if (total - lastReported < 131072 && now - lastAt < 500 && total < sizeBytes) return;
                            lastReported = total;
                            lastAt = now;
                            await send("delivery.progress", new { deliveryId = id, bytesDone = total }, ct);
                        }, ct);
                    }
                    using (var downloaded = File.OpenRead(temporary))
                    using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        var buffer = new byte[65536];
                        int read;
                        while ((read = await downloaded.ReadAsync(buffer, ct)) > 0) hash.AppendData(buffer, 0, read);
                        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                        if (digest is not null && !string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
                            throw new AgentCommandException("HASH_MISMATCH", "SHA-256 вложения не совпадает");
                        digest = actual;
                    }
                    File.Move(temporary, finalPath, overwrite: true);
                    savedFile = finalPath;
                    await ExportToDesktopAsync(finalPath, fileName, ct);
                }
                catch
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                    throw;
                }
                if (sizeBytes > 0)
                    await send("delivery.progress", new { deliveryId = id, bytesDone = sizeBytes }, ct);
            }
            if (!string.IsNullOrWhiteSpace(text) || savedFile is null)
                await File.WriteAllTextAsync(Path.Combine(directory, "message.txt"), text, ct);
            var receipt = new
            {
                deliveryId = id, text, fileName = hasAttachment ? Path.GetFileName(savedFile) : null,
                sizeBytes, sha256 = digest, receivedAt = _clock(),
            };
            await AgentJson.WriteAtomicAsync(receiptPath, receipt, ct);
            await WriteNotificationAsync(id, text, hasAttachment, savedFile is null ? null : Path.GetFileName(savedFile), ct);
            await send("delivery.ack", new { deliveryId = id, status = "delivered" }, ct);
            _logger.Info($"Доставка {id} сохранена во входящие");
        }
        catch (Exception ex)
        {
            var id = payload.TryProp("deliveryId", out var idElement) ? idElement.GetString() : null;
            if (!string.IsNullOrWhiteSpace(id) && id.Length <= 128)
            {
                var message = ex is AgentCoreException or InvalidDataException or IOException or AgentCommandException
                    ? ex.Message : "Не удалось принять вложение";
                if (message.Length > 500) message = message[..500];
                _logger.Error($"Доставка {id} не принята", ex);
                try { await send("delivery.ack", new { deliveryId = id, status = "failed", error = message }, ct); }
                catch { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteNotificationAsync(string id, string text, bool hasFile, string? fileName, CancellationToken ct)
    {
        var title = hasFile ? $"Получен файл: {fileName}" : "Новое сообщение";
        var message = text.Length > 300 ? text[..300] + "…" : text;
        if (string.IsNullOrWhiteSpace(message)) message = hasFile ? "Файл сохранён на рабочем столе." : "Открыта папка входящих.";
        await AgentJson.WriteAtomicAsync(Path.Combine(_store.NotificationsDirectory, id + ".json"),
            new { id, title, message, hasFile, at = _clock() }, ct);
    }

    private static string SafeFileName(string name)
    {
        name = Path.GetFileName(name.Trim());
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        name = name.Trim().TrimEnd('.');
        if (name is "" or "." or "..") throw new AgentCommandException("VALIDATION_ERROR", "Недопустимое имя файла");
        if (name.Length > 150)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 20) extension = "";
            name = name[..(150 - extension.Length)] + extension;
        }
        return name;
    }

    private async Task ExportToDesktopAsync(string sourcePath, string fileName, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_store.ExportDirectory);
            var destination = UniqueExportPath(_store.ExportDirectory, fileName);
            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous);
            await source.CopyToAsync(target, ct);
            _logger.Info($"Файл доставки сохранён на рабочем столе: {Path.GetFileName(destination)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"Не удалось сохранить файл доставки на рабочий стол: {ex.Message}");
        }
    }

    private static string UniqueExportPath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; ; index++)
        {
            candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
