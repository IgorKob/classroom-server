using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class StaffTransferTests
{
    private static Task<object> CreateAsync(CoreEnv env, AuthContext sender, string recipientId, string fileName,
        long sizeBytes, string? sha256 = null, string comment = "Для проверки") =>
        env.Core.CreateStaffTransferAsync(sender, Json(new
        {
            recipientId, fileName, sizeBytes, comment, sha256,
        }), CancellationToken.None);

    private static async Task<JsonElement> CreateAndUploadAsync(CoreEnv env, AuthContext sender, string recipientId,
        string fileName, byte[] bytes)
    {
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var created = Json(await CreateAsync(env, sender, recipientId, fileName, bytes.Length, digest));
        var id = created.Text("id")!;
        var uploaded = Json(await env.Core.UploadStaffTransferAsync(sender, id, new MemoryStream(bytes),
            bytes.Length));
        Assert.Equal("ready", uploaded.Text("status"));
        return uploaded;
    }

    private static async Task<byte[]> ReadAndCompleteAsync(CoreEnv env, AuthContext auth, string id)
    {
        var (stream, transfer) = env.Core.OpenStaffTransferContent(auth, id);
        byte[] bytes;
        await using (stream)
        {
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            bytes = memory.ToArray();
        }
        await env.Core.CompleteStaffTransferDownloadAsync(auth, id, transfer.SizeBytes);
        return bytes;
    }

    [Fact]
    public async Task StaffDirectory_ReturnsOnlyOtherActiveStaff_WithoutSecrets()
    {
        using var env = new CoreEnv();
        var activeTeacher = env.CreateUser("active_teacher", "teacher");
        var disabled = env.CreateUser("disabled_teacher", "teacher");
        var deleted = env.CreateUser("deleted_teacher", "teacher");
        await env.Core.UpdateUserAsync(env.Admin, disabled, Json(new { status = "disabled" }));
        await env.Core.DeleteUserAsync(env.Admin, deleted);

        var adminDirectory = Json(env.Core.ListStaffDirectory(env.Admin)).EnumerateArray().ToList();
        Assert.Single(adminDirectory);
        Assert.Equal(activeTeacher, adminDirectory[0].Text("id"));
        Assert.Equal("active_teacher", adminDirectory[0].Text("displayName"));
        Assert.Equal("teacher", adminDirectory[0].Text("role"));
        Assert.Equal(["id", "displayName", "role"], adminDirectory[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.DoesNotContain("password", adminDirectory[0].GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", adminDirectory[0].GetRawText(), StringComparison.OrdinalIgnoreCase);

        var teacher = env.LoginAuth("active_teacher", CoreEnv.UserLogin);
        var teacherDirectory = Json(env.Core.ListStaffDirectory(teacher)).EnumerateArray().ToList();
        Assert.Single(teacherDirectory);
        Assert.Equal(env.Admin.Actor.Id, teacherDirectory[0].Text("id"));
        env.ThrowsCode(() => env.Core.ListStaffDirectory(null), "AUTH_INVALID");
    }

    [Fact]
    public async Task UploadToVps_PublishesPrivateUpdateToBothSides_AndPersistsShaAndAudit()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("recipient_teacher", "teacher");
        var thirdId = env.CreateUser("third_teacher", "teacher");
        var recipient = env.LoginAuth("recipient_teacher", CoreEnv.UserLogin);
        var third = env.LoginAuth("third_teacher", CoreEnv.UserLogin);
        var recipientConnection = await env.ConnectUserAsync(recipient);
        var senderConnection = await env.ConnectUserAsync(env.Admin);
        var thirdConnection = await env.ConnectUserAsync(third);
        var bytes = Encoding.UTF8.GetBytes("отчёт для коллеги");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var created = Json(await CreateAsync(env, env.Admin, recipientId, "report.txt", bytes.Length, digest,
            "Проверьте, пожалуйста"));
        var id = created.Text("id")!;
        Assert.Equal("uploading", created.Text("status"));
        Assert.False(created.GetProperty("uploaded").GetBoolean());
        Assert.Empty(recipientConnection.OfType("staff_transfer.updated"));
        Assert.Empty(senderConnection.OfType("staff_transfer.updated"));

        env.Clock.AdvanceSeconds(3);
        var uploaded = Json(await env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream(bytes), bytes.Length));
        Assert.Equal("ready", uploaded.Text("status"));
        Assert.Equal("ready", uploaded.Text("state"));
        Assert.True(uploaded.GetProperty("uploaded").GetBoolean());
        Assert.Equal(digest, uploaded.Text("sha256"));
        Assert.Equal("Проверьте, пожалуйста", uploaded.Text("comment"));
        var path = Path.Combine(env.FilesDirectory, "staff-" + id + ".bin");
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        var recipientUpdate = recipientConnection.Last("staff_transfer.updated");
        Assert.Equal(id, recipientUpdate.Payload.Text("id"));
        Assert.Equal(env.Admin.Actor.Id, recipientUpdate.Payload.Text("senderId"));
        Assert.Equal(recipientId, recipientUpdate.Payload.Text("recipientId"));
        Assert.Equal("ready", recipientUpdate.Payload.Text("status"));
        Assert.NotNull(senderConnection.TryLast("staff_transfer.updated"));
        Assert.Empty(thirdConnection.OfType("staff_transfer.updated"));

        var inbox = Json(env.Core.ListStaffTransfers(recipient, "inbox")).EnumerateArray().ToList();
        var outbox = Json(env.Core.ListStaffTransfers(env.Admin, "outbox")).EnumerateArray().ToList();
        Assert.Equal(id, Assert.Single(inbox).Text("id"));
        Assert.Equal(id, Assert.Single(outbox).Text("id"));
        Assert.Empty(Json(env.Core.ListStaffTransfers(recipient, "outbox")).EnumerateArray());
        Assert.Empty(Json(env.Core.ListStaffTransfers(env.Admin, "inbox")).EnumerateArray());

        var audit = Assert.Single(env.Store.ListAudit(500), a => a.Action == "staff_file.send");
        Assert.Equal(env.Admin.Actor.Id, audit.ActorId);
        Assert.Equal("staff_transfer", audit.TargetType);
        Assert.Equal(id, audit.TargetId);
        Assert.Equal("success", audit.Result);
        Assert.Contains(recipientId, audit.DetailsJson);
        Assert.Contains(digest, audit.DetailsJson);
    }

    [Fact]
    public async Task Download_RequiresParticipantOrAdmin_AndOnlyRecipientMarksDelivered()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("download_recipient", "teacher");
        env.CreateUser("download_third", "teacher");
        var recipient = env.LoginAuth("download_recipient", CoreEnv.UserLogin);
        var third = env.LoginAuth("download_third", CoreEnv.UserLogin);
        var senderConnection = await env.ConnectUserAsync(env.Admin);
        var bytes = Encoding.UTF8.GetBytes("секретный учебный файл");
        var uploaded = await CreateAndUploadAsync(env, env.Admin, recipientId, "task.bin", bytes);
        var id = uploaded.Text("id")!;
        senderConnection.Clear();

        env.ThrowsCode(() => env.Core.OpenStaffTransferContent(third, id), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.OpenStaffTransferContent(null, id), "AUTH_INVALID");
        await env.ThrowsCodeAsync(() => env.Core.CompleteStaffTransferDownloadAsync(third, id, bytes.Length), "FORBIDDEN");

        // sender/admin download is allowed but does not change the recipient delivery state
        Assert.Equal(bytes, await ReadAndCompleteAsync(env, env.Admin, id));
        var afterSender = env.Store.GetStaffTransfer(id)!;
        Assert.Equal("ready", afterSender.State);
        Assert.Null(afterSender.DownloadedAt);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "staff_file.download" &&
            a.TargetId == id && a.ActorId == env.Admin.Actor.Id && a.DetailsJson.Contains("false"));

        env.Clock.AdvanceSeconds(5);
        Assert.Equal(bytes, await ReadAndCompleteAsync(env, recipient, id));
        var delivered = env.Store.GetStaffTransfer(id)!;
        Assert.Equal("downloaded", delivered.State);
        Assert.Equal(env.Clock.Now, delivered.DownloadedAt);
        var view = Json(env.Core.ListStaffTransfers(env.Admin, "outbox")).EnumerateArray().Single();
        Assert.Equal("downloaded", view.Text("status"));
        Assert.Equal(env.Clock.Now, view.Long("downloadedAt"));
        Assert.NotNull(senderConnection.TryLast("staff_transfer.updated"));
        Assert.Equal("downloaded", senderConnection.Last("staff_transfer.updated").Payload.Text("status"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "staff_file.download" &&
            a.TargetId == id && a.ActorId == recipient.Actor.Id && a.DetailsJson.Contains("true"));

        // A recipient may download the already delivered file again; it stays delivered.
        Assert.Equal(bytes, await ReadAndCompleteAsync(env, recipient, id));
        Assert.Equal("downloaded", env.Store.GetStaffTransfer(id)!.State);
        Assert.Equal(env.Clock.Now, env.Store.GetStaffTransfer(id)!.DownloadedAt);
    }

    [Fact]
    public async Task Create_RejectsSelfInactiveRecipientInvalidInputAndQuota()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("valid_recipient", "teacher");
        var disabledId = env.CreateUser("disabled_recipient", "teacher");
        var deletedId = env.CreateUser("deleted_recipient", "teacher");
        await env.Core.UpdateUserAsync(env.Admin, disabledId, Json(new { status = "disabled" }));
        await env.Core.DeleteUserAsync(env.Admin, deletedId);

        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, env.Admin.Actor.Id, "self.txt", 1),
            "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, "missing", "x.txt", 1), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, disabledId, "x.txt", 1), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, deletedId, "x.txt", 1), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "x.txt", -1), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "x.txt", 50L * 1024 * 1024 * 1024 + 1),
            "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "x.txt", 1, "abc"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreateStaffTransferAsync(env.Admin, Json(new
            { recipientId, fileName = "x.txt", sizeBytes = 1, comment = new string('x', 2001) })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "bad/name.txt", 1), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.ListStaffTransfers(env.Admin, "other"), "VALIDATION_ERROR");
        env.ThrowsCode(() => env.Core.ListStaffTransfers(null, "inbox"), "AUTH_INVALID");

        env.Core.UpdateSettingAsync(env.Admin, "file.vps_quota_bytes", Json(new { value = 10 }));
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "big.bin", 11), "QUOTA_EXCEEDED");
        var fits = Json(await CreateAsync(env, env.Admin, recipientId, "fits.bin", 10));
        Assert.Equal("uploading", fits.Text("status"));
        env.Core.UpdateSettingAsync(env.Admin, "file.vps_quota_bytes", Json(new { value = 0 }));
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "zero.bin", 0), "QUOTA_EXCEEDED");
    }

    [Fact]
    public async Task Upload_RejectsForeignSenderWrongSizeWrongHashAndSecondUpload()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("upload_recipient", "teacher");
        env.CreateUser("upload_other", "teacher");
        var other = env.LoginAuth("upload_other", CoreEnv.UserLogin);
        var bytes = Encoding.UTF8.GetBytes("abcdef");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var created = Json(await CreateAsync(env, env.Admin, recipientId, "file.bin", bytes.Length, digest));
        var id = created.Text("id")!;

        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(other, id,
            new MemoryStream(bytes), bytes.Length), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream(bytes), bytes.Length - 1), "SIZE_MISMATCH");
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream(bytes[..4]), null), "SIZE_MISMATCH");
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream([.. bytes, 1]), null), "SIZE_MISMATCH");
        Assert.Equal("ready", env.Store.GetStaffTransfer(id)!.State);
        Assert.False(File.Exists(Path.Combine(env.FilesDirectory, "staff-" + id + ".bin")));
        Assert.Empty(Directory.GetFiles(env.FilesDirectory, "*.upload"));
        // Wrong declared SHA is rejected atomically and never exposed as a ready file.
        var badSha = new string('0', 64);
        var wrong = Json(await CreateAsync(env, env.Admin, recipientId, "wrong.bin", bytes.Length, badSha));
        var wrongId = wrong.Text("id")!;
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, wrongId,
            new MemoryStream(bytes), bytes.Length), "HASH_MISMATCH");
        Assert.False(File.Exists(Path.Combine(env.FilesDirectory, "staff-" + wrongId + ".bin")));
        Assert.Empty(Directory.GetFiles(env.FilesDirectory, "*.upload"));

        var uploaded = await env.Core.UploadStaffTransferAsync(env.Admin, id, new MemoryStream(bytes), bytes.Length);
        Assert.Equal("ready", Json(uploaded).Text("status"));
        var original = await File.ReadAllBytesAsync(Path.Combine(env.FilesDirectory, "staff-" + id + ".bin"));
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream([1, 2, 3, 4, 5, 6]), 6), "CONFLICT");
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(env.FilesDirectory, "staff-" + id + ".bin")));
    }

    [Fact]
    public async Task Cancel_IsSenderOnlyBeforeDownload_DeletesContentAndNotifiesRecipient()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("cancel_recipient", "teacher");
        env.CreateUser("cancel_third", "teacher");
        var recipient = env.LoginAuth("cancel_recipient", CoreEnv.UserLogin);
        var third = env.LoginAuth("cancel_third", CoreEnv.UserLogin);
        var recipientConnection = await env.ConnectUserAsync(recipient);
        var bytes = Encoding.UTF8.GetBytes("to be cancelled");
        var uploaded = await CreateAndUploadAsync(env, env.Admin, recipientId, "cancel.bin", bytes);
        var id = uploaded.Text("id")!;
        recipientConnection.Clear();

        await env.ThrowsCodeAsync(() => env.Core.CancelStaffTransferAsync(recipient, id), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => env.Core.CancelStaffTransferAsync(third, id), "FORBIDDEN");
        var cancelled = Json(await env.Core.CancelStaffTransferAsync(env.Admin, id));
        Assert.Equal("cancelled", cancelled.Text("state"));
        Assert.Equal("cancelled", cancelled.Text("status"));
        Assert.False(File.Exists(Path.Combine(env.FilesDirectory, "staff-" + id + ".bin")));
        Assert.Equal("cancelled", recipientConnection.Last("staff_transfer.updated").Payload.Text("status"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "staff_file.cancel" && a.TargetId == id);
        env.ThrowsCode(() => env.Core.OpenStaffTransferContent(recipient, id), "EXPIRED");
        await env.ThrowsCodeAsync(() => env.Core.CancelStaffTransferAsync(env.Admin, id), "CONFLICT");
        await env.ThrowsCodeAsync(() => env.Core.UploadStaffTransferAsync(env.Admin, id,
            new MemoryStream(bytes), bytes.Length), "CONFLICT");

        var delivered = await CreateAndUploadAsync(env, env.Admin, recipientId, "done.bin", bytes);
        var deliveredId = delivered.Text("id")!;
        await ReadAndCompleteAsync(env, recipient, deliveredId);
        await env.ThrowsCodeAsync(() => env.Core.CancelStaffTransferAsync(env.Admin, deliveredId), "CONFLICT");
        Assert.Equal("downloaded", env.Store.GetStaffTransfer(deliveredId)!.State);
    }

    [Fact]
    public async Task ExpirySweepAndRetention_DeleteContentMarkExpiredAndPurgeRow()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("expire_recipient", "teacher");
        var recipient = env.LoginAuth("expire_recipient", CoreEnv.UserLogin);
        var recipientConnection = await env.ConnectUserAsync(recipient);
        var bytes = Encoding.UTF8.GetBytes("expires");
        var uploaded = await CreateAndUploadAsync(env, env.Admin, recipientId, "old.bin", bytes);
        var id = uploaded.Text("id")!;
        var path = Path.Combine(env.FilesDirectory, "staff-" + id + ".bin");
        Assert.True(File.Exists(path));
        Assert.Equal(env.Clock.Now + 24 * 3_600_000L, uploaded.Long("expiresAt"));
        recipientConnection.Clear();

        env.Clock.AdvanceSeconds(24 * 3600);
        await env.Core.SweepAsync();
        Assert.False(File.Exists(path));
        Assert.Equal("expired", env.Store.GetStaffTransfer(id)!.State);
        Assert.Equal("expired", recipientConnection.Last("staff_transfer.updated").Payload.Text("status"));
        Assert.Equal("expired", Json(env.Core.ListStaffTransfers(recipient, "inbox")).EnumerateArray().Single().Text("status"));
        env.ThrowsCode(() => env.Core.OpenStaffTransferContent(recipient, id), "EXPIRED");
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "staff_file.expire" && a.TargetId == id);

        var retention = Json(await env.Core.RunRetentionAsync());
        Assert.True(retention.Long("cleanedFiles") >= 1);
        Assert.Null(env.Store.GetStaffTransfer(id));
        Assert.Empty(Json(env.Core.ListStaffTransfers(recipient, "inbox")).EnumerateArray());
    }

    [Fact]
    public async Task Quota_IsSharedWithDeliveriesAndFileTransfers_AndPurgeUserRemovesStaffFiles()
    {
        using var env = new CoreEnv();
        var recipientId = env.CreateUser("purge_recipient", "teacher");
        var bytes = Encoding.UTF8.GetBytes("payload");
        env.Core.UpdateSettingAsync(env.Admin, "file.vps_quota_bytes", Json(new { value = bytes.Length }));
        var uploaded = await CreateAndUploadAsync(env, env.Admin, recipientId, "quota.bin", bytes);
        var id = uploaded.Text("id")!;
        await env.ThrowsCodeAsync(() => CreateAsync(env, env.Admin, recipientId, "extra.bin", 1), "QUOTA_EXCEEDED");

        var path = Path.Combine(env.FilesDirectory, "staff-" + id + ".bin");
        Assert.True(File.Exists(path));
        await env.Core.PurgeUserAsync(env.Admin, recipientId);
        Assert.Null(env.Store.GetStaffTransfer(id));
        Assert.False(File.Exists(path));
    }
}
