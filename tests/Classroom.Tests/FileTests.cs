using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class FileTests
{
    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static async Task<JsonElement> CreateTransferAsync(CoreEnv env, AuthContext auth, string sender,
        IEnumerable<string> recipients, long size = 5, string? sha256 = null, string transport = "auto",
        string fileName = "file.bin")
    {
        var body = new Dictionary<string, object?>
        {
            ["senderWorkstationId"] = sender,
            ["recipientWorkstationIds"] = recipients.ToArray(),
            ["sourcePath"] = "C:/src/" + fileName,
            ["targetPath"] = "C:/dst/" + fileName,
            ["fileName"] = fileName,
            ["sizeBytes"] = size,
            ["transport"] = transport,
        };
        if (sha256 is not null) body["sha256"] = sha256;
        return Json(await env.Core.CreateFileTransfersAsync(auth, Json(body)));
    }

    private static async Task<JsonElement> UploadAsync(CoreEnv env, string batchId, string token, byte[] data,
        long? contentLength = null)
    {
        return Json(await env.Core.UploadFileAsync(batchId, token, new MemoryStream(data), contentLength ?? data.Length));
    }

    private static string UploadToken(FakeConnection sender, string batchId) =>
        sender.OfType("file.upload").Last(m => m.Payload.Text("batchId") == batchId).Payload.Text("token")!;

    private static string DownloadToken(FakeConnection recipient, string transferId) =>
        recipient.OfType("file.download").Last(m => m.Payload.Text("transferId") == transferId).Payload.Text("token")!;

    private static async Task<byte[]> DownloadBytesAsync(CoreEnv env, string transferId, string token)
    {
        var (stream, _) = env.Core.OpenDownload(transferId, token);
        await using (stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }

    private static Task SetAsync(CoreEnv env, string key, object value)
    {
        env.Core.UpdateSettingAsync(env.Admin, key, Json(new { value }));
        return Task.CompletedTask;
    }

    private static string StoredPath(CoreEnv env, string batchId) => Path.Combine(env.FilesDirectory, batchId + ".bin");

    private static string FlipLastChar(string token)
    {
        var index = token.Length / 2;
        var replacement = token[index] == 'A' ? 'B' : 'A';
        return token[..index] + replacement + token[(index + 1)..];
    }

    [Fact]
    public async Task VpsTransfer_SmallFile_UploadDownloadResult_FullFlow()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var now = env.Clock.Now;
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var digest = Sha256Hex(data);

        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, transport: "vps");
        var batchId = created.Text("batchId")!;
        Assert.Equal("vps", created.Text("transport"));
        var transfer = Assert.Single(created.GetProperty("transfers").EnumerateArray());
        var tid = transfer.Text("id")!;
        Assert.Equal(batchId, transfer.Text("batchId"));
        Assert.Equal(f.WsA1.Id, transfer.Text("senderWorkstationId"));
        Assert.Equal(f.WsA2.Id, transfer.Text("recipientWorkstationId"));
        Assert.Equal("C:/src/file.bin", transfer.Text("sourcePath"));
        Assert.Equal("C:/dst/file.bin", transfer.Text("targetPath"));
        Assert.Equal("file.bin", transfer.Text("fileName"));
        Assert.Equal(5, transfer.Long("sizeBytes"));
        Assert.Equal(JsonValueKind.Null, transfer.GetProperty("sha256").ValueKind);
        Assert.Equal("awaiting_upload", transfer.Text("status"));
        Assert.Equal(now + 24 * 3_600_000L, transfer.Long("expiresAt"));
        Assert.Equal(0, transfer.Long("bytesDone"));
        Assert.Equal(0, transfer.GetProperty("progress").GetInt32());
        Assert.Equal(now, transfer.Long("createdAt"));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "file.transfer.create" && a.TargetId == batchId);

        // the sender is instructed to PUT the content; recipients get nothing until the upload is verified
        var uploadMsg = f.WsA1.Connection.Last("file.upload");
        Assert.Equal(batchId, uploadMsg.Payload.Text("batchId"));
        Assert.Equal(new[] { tid }, uploadMsg.Payload.GetProperty("transferIds").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("file.bin", uploadMsg.Payload.Text("fileName"));
        Assert.Equal(5, uploadMsg.Payload.Long("sizeBytes"));
        Assert.Equal(JsonValueKind.Null, uploadMsg.Payload.GetProperty("sha256").ValueKind);
        Assert.Equal("PUT", uploadMsg.Payload.Text("method"));
        Assert.Equal($"/api/v1/file-batches/{batchId}/content", uploadMsg.Payload.Text("url"));
        Assert.False(string.IsNullOrWhiteSpace(uploadMsg.Payload.Text("token")));
        var uploadToken = uploadMsg.Payload.Text("token")!;
        Assert.Empty(f.WsA2.Connection.OfType("file.download"));

        // upload: content is stored under the batch key and hashed
        var uploaded = await UploadAsync(env, batchId, uploadToken, data);
        Assert.True(uploaded.GetProperty("uploaded").GetBoolean());
        Assert.Equal(digest, uploaded.Text("sha256"));
        Assert.Equal(5, uploaded.Long("sizeBytes"));
        var ready = uploaded.GetProperty("transfers").EnumerateArray().Single();
        Assert.Equal("ready", ready.Text("status"));
        Assert.Equal(digest, ready.Text("sha256"));
        Assert.Equal(5, ready.Long("bytesDone"));
        Assert.Equal(100, ready.GetProperty("progress").GetInt32());
        Assert.Equal(data, await File.ReadAllBytesAsync(StoredPath(env, batchId)));
        Assert.Empty(Directory.GetFiles(env.FilesDirectory, "*.upload"));
        Assert.Equal(batchId, env.Store.GetFileTransfer(tid)!.StorageKey);
        Assert.Equal("ready", env.Store.GetFileTransfer(tid)!.Status);

        // the recipient is told to GET the stored content
        var downloadMsg = f.WsA2.Connection.Last("file.download");
        Assert.Equal(tid, downloadMsg.Payload.Text("transferId"));
        Assert.Equal(batchId, downloadMsg.Payload.Text("batchId"));
        Assert.Equal("file.bin", downloadMsg.Payload.Text("fileName"));
        Assert.Equal(5, downloadMsg.Payload.Long("sizeBytes"));
        Assert.Equal(digest, downloadMsg.Payload.Text("sha256"));
        Assert.Equal("GET", downloadMsg.Payload.Text("method"));
        Assert.Equal($"/api/v1/file-transfers/{tid}/content", downloadMsg.Payload.Text("url"));
        var downloadToken = downloadMsg.Payload.Text("token")!;
        Assert.Empty(f.WsA1.Connection.OfType("file.download"));

        // download marks the transfer as downloading and streams the exact bytes
        Assert.Equal(data, await DownloadBytesAsync(env, tid, downloadToken));
        Assert.Equal("downloading", env.Store.GetFileTransfer(tid)!.Status);
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "file.download" && a.TargetId == tid);

        // the recipient reports completion with the sha256 it observed
        env.Clock.AdvanceSeconds(2);
        var resultEnv = await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = digest });
        var ack = f.WsA2.Connection.Last("file.result.ack");
        Assert.Equal(resultEnv.Id, ack.ReplyTo);
        Assert.Equal("completed", ack.Payload.Text("status"));
        var completed = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("completed", completed.Status);
        Assert.Equal(digest, completed.Sha256);
        Assert.Equal(5, completed.BytesDone);
        Assert.Null(completed.Error);
        Assert.Equal(env.Clock.Now, completed.UpdatedAt);
        Assert.Equal("completed", Json(env.Core.ListFileTransfers(env.Admin, batchId: batchId)).EnumerateArray().Single().Text("status"));
        Assert.Single(Json(env.Core.ListFileTransfers(f.TeacherAAuth, batchId: batchId)).EnumerateArray());
        Assert.Single(Json(env.Core.ListFileTransfers(env.Admin, workstationId: f.WsA2.Id)).EnumerateArray());

        var uploadedEvent = env.Store.ListEvents(0, 500, "file.uploaded").Single();
        Assert.Equal(f.RoomA, uploadedEvent.ClassroomId);
        Assert.Equal(digest, JsonDocument.Parse(uploadedEvent.PayloadJson).RootElement.Loose("sha256").GetString());
        var completedEvent = env.Store.ListEvents(0, 500, "file.completed").Single(e => e.WorkstationId == f.WsA2.Id);
        Assert.Equal(f.RoomA, completedEvent.ClassroomId);
        Assert.Equal(tid, JsonDocument.Parse(completedEvent.PayloadJson).RootElement.Loose("transferId").GetString());
        var audit = env.Store.ListAudit(500).First(a => a.Action == "file.result" && a.TargetId == tid);
        Assert.Equal("success", audit.Result);

        // a duplicate completion is acknowledged idempotently and does not create a second event
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = digest });
        Assert.Equal("completed", f.WsA2.Connection.Last("file.result.ack").Payload.Text("status"));
        Assert.Single(env.Store.ListEvents(0, 500, "file.completed").Where(e => e.WorkstationId == f.WsA2.Id));
    }

    [Fact]
    public async Task VpsTransfer_MultipleRecipients_ShareOneStoredFile_AndReuploadIsIdempotent()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var extra = await env.ActiveWorkstationAsync(f.RoomA, "A-03");
        var data = Encoding.UTF8.GetBytes("shared");
        var digest = Sha256Hex(data);

        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id, extra.Id }, size: data.Length);
        var batchId = created.Text("batchId")!;
        var transfers = created.GetProperty("transfers").EnumerateArray().ToList();
        Assert.Equal(2, transfers.Count);
        Assert.Equal(new[] { f.WsA2.Id, extra.Id }.OrderBy(x => x), transfers.Select(t => t.Text("recipientWorkstationId")!).OrderBy(x => x));
        var token = UploadToken(f.WsA1.Connection, batchId);

        var uploaded = await UploadAsync(env, batchId, token, data);
        Assert.True(uploaded.GetProperty("uploaded").GetBoolean());
        Assert.Equal(2, uploaded.GetProperty("transfers").EnumerateArray().Count(t => t.Text("status") == "ready"));
        Assert.Single(Directory.GetFiles(env.FilesDirectory, "*.bin"));
        Assert.Equal(data, await File.ReadAllBytesAsync(StoredPath(env, batchId)));

        // re-uploading the same content while all rows are still "ready" is idempotent
        var again = await UploadAsync(env, batchId, token, data);
        Assert.True(again.GetProperty("alreadyUploaded").GetBoolean());
        Assert.Equal(1, f.WsA2.Connection.Count("file.download"));
        Assert.Equal(1, extra.Connection.Count("file.download"));

        // each recipient receives its own transfer id and capability
        var dlA2 = f.WsA2.Connection.Last("file.download");
        var dlExtra = extra.Connection.Last("file.download");
        Assert.NotEqual(dlA2.Payload.Text("transferId"), dlExtra.Payload.Text("transferId"));
        Assert.Equal(batchId, dlA2.Payload.Text("batchId"));
        Assert.Equal(batchId, dlExtra.Payload.Text("batchId"));
        Assert.NotEqual(dlA2.Payload.Text("token"), dlExtra.Payload.Text("token"));
        Assert.Equal(data, await DownloadBytesAsync(env, dlA2.Payload.Text("transferId")!, dlA2.Payload.Text("token")!));
        Assert.Equal(data, await DownloadBytesAsync(env, dlExtra.Payload.Text("transferId")!, dlExtra.Payload.Text("token")!));

        // the first recipient completes while the other row is still downloading
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = dlA2.Payload.Text("transferId")!, status = "completed", sha256 = digest });
        Assert.Equal("completed", env.Store.GetFileTransfer(dlA2.Payload.Text("transferId")!)!.Status);
        Assert.Equal("downloading", env.Store.GetFileTransfer(dlExtra.Payload.Text("transferId")!)!.Status);
        await env.Core.SendAsync(extra.Connection, "file.result", new { transferId = dlExtra.Payload.Text("transferId")!, status = "completed", sha256 = digest });
        Assert.Equal("completed", env.Store.GetFileTransfer(dlExtra.Payload.Text("transferId")!)!.Status);
        Assert.Equal(2, env.Store.ListFileTransfers(batchId: batchId).Count(t => t.Status == "completed"));
    }

    [Fact]
    public async Task Upload_HashMismatch_FailsTheWholeBatch_DeletesTempFile_AndFreesQuota()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var good = Encoding.UTF8.GetBytes("good");
        var bad = Encoding.UTF8.GetBytes("evil"); // same length, different hash
        var expected = Sha256Hex(good);

        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: bad.Length, sha256: expected, transport: "vps");
        var batchId = created.Text("batchId")!;
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;
        var token = UploadToken(f.WsA1.Connection, batchId);

        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batchId, token, new MemoryStream(bad), bad.Length), "HASH_MISMATCH");

        var failed = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("failed", failed.Status);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));
        Assert.Equal(0, failed.BytesDone);
        Assert.False(File.Exists(StoredPath(env, batchId)));
        Assert.Empty(Directory.GetFiles(env.FilesDirectory, "*.upload"));
        Assert.Empty(f.WsA2.Connection.OfType("file.download"));
        Assert.Equal(0, env.Store.GetVpsReservedBytes(env.Clock.Now));
        var failedEvent = env.Store.ListEvents(0, 500, "file.failed").Single();
        Assert.Equal("warning", failedEvent.Severity);
        Assert.Contains(batchId, failedEvent.PayloadJson);

        // a failed upload cannot be retried with the same batch
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batchId, token, new MemoryStream(good), good.Length), "CONFLICT");
        Assert.Equal("failed", env.Store.GetFileTransfer(tid)!.Status);

        // the freed quota allows a fresh transfer
        var replacement = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: good.Length, sha256: expected, transport: "vps");
        Assert.Equal("vps", replacement.Text("transport"));
        Assert.Equal(expected, replacement.GetProperty("transfers")[0].Text("sha256"));
    }

    [Fact]
    public async Task Upload_SizeMismatch_FailsBatch_WhileContentLengthMismatch_IsRejectedWithoutFailingIt()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;

        // shorter stream than declared
        var shortBatch = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 5, transport: "vps");
        var shortId = shortBatch.Text("batchId")!;
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(shortId, UploadToken(f.WsA1.Connection, shortId), new MemoryStream(new byte[4]), 5), "SIZE_MISMATCH");
        Assert.Equal("failed", env.Store.GetFileTransfer(Assert.Single(shortBatch.GetProperty("transfers").EnumerateArray()).Text("id")!)!.Status);
        Assert.False(File.Exists(StoredPath(env, shortId)));

        // longer stream than declared
        var longBatch = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 5, transport: "vps");
        var longId = longBatch.Text("batchId")!;
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(longId, UploadToken(f.WsA1.Connection, longId), new MemoryStream(new byte[6]), 5), "SIZE_MISMATCH");
        Assert.Equal("failed", env.Store.GetFileTransfer(Assert.Single(longBatch.GetProperty("transfers").EnumerateArray()).Text("id")!)!.Status);
        Assert.False(File.Exists(StoredPath(env, longId)));

        // Content-Length disagreement is rejected before the transfer is touched, so a correct upload can follow
        var clBatch = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 5, transport: "vps");
        var clId = clBatch.Text("batchId")!;
        var clTid = Assert.Single(clBatch.GetProperty("transfers").EnumerateArray()).Text("id")!;
        var token = UploadToken(f.WsA1.Connection, clId);
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(clId, token, new MemoryStream(new byte[5]), 4), "VALIDATION_ERROR");
        Assert.Equal("awaiting_upload", env.Store.GetFileTransfer(clTid)!.Status);
        Assert.DoesNotContain(env.Store.ListEvents(0, 500, "file.failed"), e => e.PayloadJson.Contains(clId));

        var data = new byte[] { 9, 8, 7, 6, 5 };
        var ok = await UploadAsync(env, clId, token, data, contentLength: 5);
        Assert.Equal(Sha256Hex(data), ok.Text("sha256"));
        Assert.Equal("ready", env.Store.GetFileTransfer(clTid)!.Status);
    }

    [Fact]
    public async Task Upload_ZeroByteFile_IsSupported_AndProducesHashOfEmptyInput()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var digest = Sha256Hex(Array.Empty<byte>());

        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 0, transport: "vps");
        var batchId = created.Text("batchId")!;
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;

        var uploaded = await UploadAsync(env, batchId, UploadToken(f.WsA1.Connection, batchId), Array.Empty<byte>());
        Assert.Equal(digest, uploaded.Text("sha256"));
        Assert.Equal(0, uploaded.Long("sizeBytes"));
        Assert.Equal("ready", env.Store.GetFileTransfer(tid)!.Status);
        Assert.Equal(0, File.ReadAllBytes(StoredPath(env, batchId)).Length);
        Assert.Equal(0, Assert.Single(uploaded.GetProperty("transfers").EnumerateArray()).GetProperty("progress").GetInt32());

        var downloaded = await DownloadBytesAsync(env, tid, DownloadToken(f.WsA2.Connection, tid));
        Assert.Empty(downloaded);
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = digest });
        Assert.Equal("completed", env.Store.GetFileTransfer(tid)!.Status);
    }

    [Fact]
    public async Task FileCapability_RejectsMalformedTamperedForeignAndExpiredTokens()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;

        var first = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 3, transport: "vps");
        var batch1 = first.Text("batchId")!;
        var token1 = UploadToken(f.WsA1.Connection, batch1);
        var data = new byte[] { 1, 2, 3 };

        // malformed base64 in the signature must be a protocol error, not an unhandled FormatException
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch1, "YWJj.!!!", new MemoryStream(data), 3), "AUTH_INVALID");
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch1, "no-dot-at-all", new MemoryStream(data), 3), "AUTH_INVALID");
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch1, "", new MemoryStream(data), 3), "AUTH_INVALID");
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch1, FlipLastChar(token1), new MemoryStream(data), 3), "AUTH_INVALID");

        // a valid token for another batch is refused
        var second = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: 3, transport: "vps");
        var batch2 = second.Text("batchId")!;
        var token2 = UploadToken(f.WsA1.Connection, batch2);
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch1, token2, new MemoryStream(data), 3), "FORBIDDEN");
        Assert.Equal("awaiting_upload", env.Store.GetFileTransfer(Assert.Single(first.GetProperty("transfers").EnumerateArray()).Text("id")!)!.Status);

        // the capability expires after file.token_ttl_seconds (900s) even though the transfer lives 24h
        env.Clock.AdvanceSeconds(899);
        var uploaded = await UploadAsync(env, batch1, token1, data);
        Assert.True(uploaded.GetProperty("uploaded").GetBoolean());
        Assert.Equal("ready", env.Store.GetFileTransfer(Assert.Single(first.GetProperty("transfers").EnumerateArray()).Text("id")!)!.Status);

        env.Clock.AdvanceSeconds(1); // exactly at token expiry
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch2, token2, new MemoryStream(data), 3), "EXPIRED");
        Assert.Equal("awaiting_upload", env.Store.GetFileTransfer(Assert.Single(second.GetProperty("transfers").EnumerateArray()).Text("id")!)!.Status);

        // advancing beyond the transfer TTL yields EXPIRED as well
        env.Clock.AdvanceSeconds(24 * 3600);
        await env.ThrowsCodeAsync(() => env.Core.UploadFileAsync(batch2, token2, new MemoryStream(data), 3), "EXPIRED");
    }

    [Fact]
    public async Task Download_RequiresDownloadCapability_AndReportsMissingStoredFile()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var data = Encoding.UTF8.GetBytes("payload");
        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, transport: "vps");
        var batchId = created.Text("batchId")!;
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;
        var uploadToken = UploadToken(f.WsA1.Connection, batchId);
        await UploadAsync(env, batchId, uploadToken, data);
        var downloadToken = DownloadToken(f.WsA2.Connection, tid);

        // purpose and object scope are enforced
        env.ThrowsCode(() => env.Core.OpenDownload(tid, uploadToken), "FORBIDDEN");
        env.ThrowsCode(() => env.Core.OpenDownload(tid, FlipLastChar(downloadToken)), "AUTH_INVALID");
        env.ThrowsCode(() => env.Core.OpenDownload("another-transfer", downloadToken), "FORBIDDEN");

        var (stream, transfer) = env.Core.OpenDownload(tid, downloadToken);
        await using (stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            Assert.Equal(data, buffer.ToArray());
        }
        Assert.Equal("downloading", transfer.Status);
        Assert.Equal("downloading", env.Store.GetFileTransfer(tid)!.Status);

        // if the temporary file disappeared, the download is a clean NOT_FOUND
        File.Delete(StoredPath(env, batchId));
        env.ThrowsCode(() => env.Core.OpenDownload(tid, downloadToken), "NOT_FOUND");
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "file.download" && a.TargetId == tid);
    }

    [Fact]
    public async Task TransportSelection_RespectsThresholdQuotaAndLanSetting()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var sender = await env.ActiveWorkstationAsync(room, "sender");
        var recipient = await env.ActiveWorkstationAsync(room, "recipient");
        async Task<string> Transport(long size, string requested)
        {
            var created = await CreateTransferAsync(env, env.Admin, sender.Id, new[] { recipient.Id }, size: size, transport: requested);
            return created.Text("transport")!;
        }
        async Task<string> ExpectCode(long size, string requested, string code)
        {
            var ex = await env.ThrowsCodeAsync(() => CreateTransferAsync(env, env.Admin, sender.Id, new[] { recipient.Id }, size: size, transport: requested), code);
            return ex.Code;
        }

        await SetAsync(env, "file.vps_quota_bytes", 200L);
        await SetAsync(env, "file.vps_threshold_bytes", 100L);
        await SetAsync(env, "file.allow_lan", true);

        Assert.Equal("vps", await Transport(100, "auto")); // exactly at threshold, fits
        Assert.Equal("lan", await Transport(101, "auto")); // above threshold
        Assert.Equal("vps", await Transport(80, "auto")); // 100 + 80 <= 200 reserved
        Assert.Equal("QUOTA_EXCEEDED", await ExpectCode(50, "vps", "QUOTA_EXCEEDED")); // 180 + 50 > 200
        Assert.Equal("lan", await Transport(50, "auto")); // quota does not fit -> LAN fallback
        Assert.Equal("lan", await Transport(500, "lan")); // explicit LAN ignores VPS quota

        await SetAsync(env, "file.allow_lan", false);
        Assert.Equal("TRANSPORT_UNAVAILABLE", await ExpectCode(50, "lan", "TRANSPORT_UNAVAILABLE"));
        Assert.Equal("NO_TRANSPORT", await ExpectCode(50, "auto", "NO_TRANSPORT")); // neither quota nor LAN
        Assert.Equal("vps", await Transport(10, "auto")); // 180 + 10 = 190 <= 200, fits without LAN
        Assert.Equal("QUOTA_EXCEEDED", await ExpectCode(50, "vps", "QUOTA_EXCEEDED"));

        // with LAN disabled, auto falls back to VPS when the file is over the threshold but still fits the quota
        await SetAsync(env, "file.vps_threshold_bytes", 5L);
        await SetAsync(env, "file.vps_quota_bytes", 1000L);
        Assert.Equal("vps", await Transport(100, "auto"));

        // zero quota disables VPS entirely
        await SetAsync(env, "file.vps_quota_bytes", 0L);
        await SetAsync(env, "file.allow_lan", true);
        await SetAsync(env, "file.vps_threshold_bytes", 1000L);
        Assert.Equal("QUOTA_EXCEEDED", await ExpectCode(10, "vps", "QUOTA_EXCEEDED"));
        Assert.Equal("lan", await Transport(10, "auto"));
    }

    [Fact]
    public async Task LanTransfer_OffersToBothSides_CoordinatesProgressAndHashMismatch()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var teacherConn = await env.ConnectUserAsync(f.TeacherAAuth);
        await env.Core.SendAsync(teacherConn, "subscribe", new { topics = new[] { "*" } });
        teacherConn.Clear();
        var data = Encoding.UTF8.GetBytes("lan-data");
        var digest = Sha256Hex(data);

        var created = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, sha256: digest, transport: "lan");
        var batchId = created.Text("batchId")!;
        Assert.Equal("lan", created.Text("transport"));
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;
        Assert.Equal("awaiting_lan", env.Store.GetFileTransfer(tid)!.Status);
        Assert.False(File.Exists(StoredPath(env, batchId))); // LAN transfers never touch VPS storage

        // both sides receive the LAN offer with paths and expected hash
        var offerSender = f.WsA1.Connection.Last("file.lan.offer");
        var offerRecipient = f.WsA2.Connection.Last("file.lan.offer");
        foreach (var offer in new[] { offerSender, offerRecipient })
        {
            Assert.Equal(tid, offer.Payload.Text("transferId"));
            Assert.Equal(batchId, offer.Payload.Text("batchId"));
            Assert.Equal(f.WsA1.Id, offer.Payload.Text("senderWorkstationId"));
            Assert.Equal(f.WsA2.Id, offer.Payload.Text("recipientWorkstationId"));
            Assert.Equal("C:/src/file.bin", offer.Payload.Text("sourcePath"));
            Assert.Equal("C:/dst/file.bin", offer.Payload.Text("targetPath"));
            Assert.Equal("file.bin", offer.Payload.Text("fileName"));
            Assert.Equal(data.Length, offer.Payload.Long("sizeBytes"));
            Assert.Equal(digest, offer.Payload.Text("sha256"));
        }

        // progress from either side moves the transfer to "transferring"; out-of-range and foreign updates are rejected
        await env.Core.SendAsync(f.WsA1.Connection, "file.progress", new { transferId = tid, bytesDone = 4 });
        var half = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("transferring", half.Status);
        Assert.Equal(4, half.BytesDone);
        Assert.Empty(env.Store.ListEvents(0, 500, "file.progress")); // progress events are ephemeral
        var progressEvent = teacherConn.OfType("event").Last(e => e.Payload.Text("type") == "file.progress");
        Assert.Equal(50, progressEvent.Payload.GetProperty("payload").Loose("progress").GetInt32());

        await env.Core.SendAsync(f.WsA2.Connection, "file.progress", new { transferId = tid, bytesDone = 8 });
        Assert.Equal(8, env.Store.GetFileTransfer(tid)!.BytesDone);
        var before = f.WsB1.Connection.Count("error");
        await env.Core.SendAsync(f.WsB1.Connection, "file.progress", new { transferId = tid, bytesDone = 1 });
        Assert.Equal("FORBIDDEN", f.WsB1.Connection.Last("error").Payload.Text("code"));
        Assert.Equal(before + 1, f.WsB1.Connection.Count("error"));
        await env.Core.SendAsync(f.WsA1.Connection, "file.progress", new { transferId = tid, bytesDone = (long)data.Length + 1 });
        Assert.Equal("VALIDATION_ERROR", f.WsA1.Connection.ErrorCode());
        await env.Core.SendAsync(f.WsA1.Connection, "file.progress", new { transferId = tid, bytesDone = -1 });
        Assert.Equal("VALIDATION_ERROR", f.WsA1.Connection.ErrorCode());
        Assert.Equal(8, env.Store.GetFileTransfer(tid)!.BytesDone);
        Assert.Equal("transferring", env.Store.GetFileTransfer(tid)!.Status);

        // wrong hash reported by the recipient fails the transfer
        var wrong = Sha256Hex(Encoding.UTF8.GetBytes("something-else"));
        var wrongEnv = await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = wrong });
        var wrongAck = f.WsA2.Connection.Last("file.result.ack");
        Assert.Equal(wrongEnv.Id, wrongAck.ReplyTo);
        Assert.Equal("failed", wrongAck.Payload.Text("status"));
        Assert.Equal("HASH_MISMATCH", wrongAck.Payload.Text("code"));
        var failed = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("failed", failed.Status);
        Assert.Equal("HASH_MISMATCH", failed.Error);
        Assert.Equal(8, failed.BytesDone); // not advanced to full size on hash mismatch
        var failedEvent = env.Store.ListEvents(0, 500, "file.failed").Last(e => e.WorkstationId == f.WsA2.Id);
        Assert.Equal("warning", failedEvent.Severity);
        Assert.Equal("HASH_MISMATCH", JsonDocument.Parse(failedEvent.PayloadJson).RootElement.Loose("error").GetString());
        Assert.False(File.Exists(StoredPath(env, batchId)));

        // a conflicting late result is rejected (same status would be an idempotent ack, a different one is a conflict)
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = digest });
        Assert.Equal("CONFLICT", f.WsA2.Connection.ErrorCode());
        Assert.Equal("failed", env.Store.GetFileTransfer(tid)!.Status);
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "failed", error = "late" });
        Assert.Equal("failed", f.WsA2.Connection.Last("file.result.ack").Payload.Text("status"));
        Assert.Equal("HASH_MISMATCH", env.Store.GetFileTransfer(tid)!.Error);
    }

    [Fact]
    public async Task LanTransfer_CompletedResult_AcceptsAndLearnsReportedHash()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var data = Encoding.UTF8.GetBytes("lan-ok");
        var digest = Sha256Hex(data);

        // no hash was supplied at creation: the first completed report teaches the batch its hash
        var created = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, transport: "lan");
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;
        Assert.Null(env.Store.GetFileTransfer(tid)!.Sha256);

        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = digest });
        Assert.Equal("completed", f.WsA2.Connection.Last("file.result.ack").Payload.Text("status"));
        var completed = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("completed", completed.Status);
        Assert.Equal(digest, completed.Sha256);
        Assert.Equal(data.Length, completed.BytesDone);
        Assert.Null(completed.Error);
        Assert.Single(env.Store.ListEvents(0, 500, "file.completed").Where(e => e.WorkstationId == f.WsA2.Id));
        var audit = env.Store.ListAudit(500).First(a => a.Action == "file.result" && a.TargetId == tid);
        Assert.Equal("success", audit.Result);

        // completed requires a well-formed sha256 and a known transfer
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = "missing-transfer", status = "completed", sha256 = digest });
        Assert.Equal("NOT_FOUND", f.WsA2.Connection.ErrorCode());
        var second = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: 2, transport: "lan");
        var secondTid = Assert.Single(second.GetProperty("transfers").EnumerateArray()).Text("id")!;
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = secondTid, status = "completed", sha256 = "short" });
        Assert.Equal("VALIDATION_ERROR", f.WsA2.Connection.ErrorCode());
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = secondTid, status = "ok", sha256 = digest });
        Assert.Equal("VALIDATION_ERROR", f.WsA2.Connection.ErrorCode());
        Assert.Equal("awaiting_lan", env.Store.GetFileTransfer(secondTid)!.Status);

        // explicit client failure is recorded with its message
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = secondTid, status = "failed", error = "disk full" });
        Assert.Equal("failed", f.WsA2.Connection.Last("file.result.ack").Payload.Text("status"));
        Assert.Equal("failed", env.Store.GetFileTransfer(secondTid)!.Status);
        Assert.Equal("disk full", env.Store.GetFileTransfer(secondTid)!.Error);
        Assert.Contains(env.Store.ListEvents(0, 500, "file.failed"), e => e.WorkstationId == f.WsA2.Id);
    }

    [Fact]
    public async Task Reconnect_ReissuesFileInstructions_ForVpsAndLan()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);

        // LAN: the offer is repeated on hello while the transfer is awaiting/transferring
        var lan = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: 5, transport: "lan");
        var lanTid = Assert.Single(lan.GetProperty("transfers").EnumerateArray()).Text("id")!;
        await f.Core.DetachConnectionAsync(f.WsA1.Connection.Connection);
        var senderConn = new FakeConnection(f.WsA1.Auth);
        await f.Core.AttachConnectionAsync(senderConn.Connection);
        senderConn.Clear();
        await f.Core.SendAsync(senderConn, "client.hello", new { clientVersion = "test" });
        var reoffer = senderConn.OfType("file.lan.offer").Single(o => o.Payload.Text("transferId") == lanTid);
        Assert.Equal(f.RoomA, env.Store.GetWorkstationById(f.WsA1.Id)!.ClassroomId);
        Assert.NotNull(reoffer);

        // VPS: after a reconnect the sender receives a fresh upload capability, the recipient a fresh download one
        var vps = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: 5, transport: "vps");
        var vpsBatch = vps.Text("batchId")!;
        var vpsTid = Assert.Single(vps.GetProperty("transfers").EnumerateArray()).Text("id")!;
        var firstUpload = senderConn.OfType("file.upload").Last(u => u.Payload.Text("batchId") == vpsBatch).Payload.Text("token")!;
        env.Clock.AdvanceSeconds(1); // a fresh capability gets a fresh expiry
        await f.Core.DetachConnectionAsync(senderConn.Connection);
        var sender2 = new FakeConnection(f.WsA1.Auth);
        await f.Core.AttachConnectionAsync(sender2.Connection);
        sender2.Clear();
        await f.Core.SendAsync(sender2, "client.hello", new { clientVersion = "test" });
        var reupload = sender2.OfType("file.upload").Last(u => u.Payload.Text("batchId") == vpsBatch);
        var freshUpload = reupload.Payload.Text("token")!;
        Assert.NotEqual(firstUpload, freshUpload);
        var data = Encoding.UTF8.GetBytes("hello");
        var uploaded = await UploadAsync(env, vpsBatch, freshUpload, data);
        Assert.True(uploaded.GetProperty("uploaded").GetBoolean());

        Assert.Equal(1, f.WsA2.Connection.Count("file.download"));
        await f.Core.DetachConnectionAsync(f.WsA2.Connection.Connection);
        var recipient = new FakeConnection(f.WsA2.Auth);
        await f.Core.AttachConnectionAsync(recipient.Connection);
        recipient.Clear();
        await f.Core.SendAsync(recipient, "client.hello", new { clientVersion = "test" });
        var redownload = recipient.OfType("file.download").Single(d => d.Payload.Text("transferId") == vpsTid);
        Assert.False(string.IsNullOrWhiteSpace(redownload.Payload.Text("token")));
        Assert.Equal(data, await DownloadBytesAsync(env, vpsTid, redownload.Payload.Text("token")!));
    }

    [Fact]
    public async Task FileExpiry_CleanupDeletesStoredFile_MarksExpired_AndFreesQuota()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var created = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, transport: "vps");
        var batchId = created.Text("batchId")!;
        var tid = Assert.Single(created.GetProperty("transfers").EnumerateArray()).Text("id")!;
        var uploadToken = UploadToken(f.WsA1.Connection, batchId);
        await UploadAsync(env, batchId, uploadToken, data);
        var downloadToken = DownloadToken(f.WsA2.Connection, tid);
        var expiresAt = env.Store.GetFileTransfer(tid)!.ExpiresAt;
        Assert.True(File.Exists(StoredPath(env, batchId)));

        env.Clock.AdvanceSeconds(24 * 3600 - 1);
        Assert.Equal(5, env.Store.GetVpsReservedBytes(env.Clock.Now));
        env.Clock.AdvanceSeconds(1);
        Assert.Equal(0, env.Store.GetVpsReservedBytes(env.Clock.Now)); // expired rows no longer reserve quota
        env.ThrowsCode(() => env.Core.OpenDownload(tid, downloadToken), "EXPIRED");

        var result = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(1, result.GetProperty("cleanedFiles").GetInt32());
        var expired = env.Store.GetFileTransfer(tid)!;
        Assert.Equal("expired", expired.Status);
        Assert.Equal("EXPIRED", expired.Error);
        Assert.Equal(env.Clock.Now, expired.UpdatedAt);
        Assert.False(File.Exists(StoredPath(env, batchId)));
        var evt = env.Store.ListEvents(0, 500, "file.expired").Single();
        Assert.Equal(1, JsonDocument.Parse(evt.PayloadJson).RootElement.Loose("count").GetInt32());
        Assert.NotNull(env.Store.GetFileTransfer(tid)); // row kept for history until retention.commands_days passes

        // second run is a no-op
        Assert.Equal(0, Json(await env.Core.RunRetentionAsync()).GetProperty("cleanedFiles").GetInt32());
        // a brand new VPS transfer fits the quota again
        var next = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, size: data.Length, transport: "vps");
        Assert.Equal("vps", next.Text("transport"));
        Assert.True(expiresAt <= env.Clock.Now);
    }

    [Fact]
    public async Task FileRetention_PurgesOldTerminalTransferRows()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync(connectB1: false);
        using var env = f.Env;
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);
        var lan = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: 3, transport: "lan");
        var tid = Assert.Single(lan.GetProperty("transfers").EnumerateArray()).Text("id")!;
        await env.Core.SendAsync(f.WsA2.Connection, "file.result", new { transferId = tid, status = "completed", sha256 = Sha256Hex(new byte[3]) });
        Assert.Equal("completed", env.Store.GetFileTransfer(tid)!.Status);

        // first the expiry sweep marks the transfer as expired (its 24h TTL has passed)
        env.Clock.AdvanceSeconds(24 * 3600);
        var cleanup = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(1, cleanup.GetProperty("cleanedFiles").GetInt32());
        Assert.Equal("expired", env.Store.GetFileTransfer(tid)!.Status);
        Assert.Equal(env.Clock.Now, env.Store.GetFileTransfer(tid)!.UpdatedAt);
        Assert.NotNull(env.Store.GetFileTransfer(tid)); // still kept: terminal rows are purged only after retention.commands_days

        // once the terminal row itself is older than retention.commands_days it is removed
        env.Clock.AdvanceDays(31);
        var result = Json(await env.Core.RunRetentionAsync());
        Assert.Equal(1, result.GetProperty("retention").GetProperty("fileTransfers").GetInt32());
        Assert.Empty(env.Store.ListFileTransfers(batchId: lan.Text("batchId")!));
        Assert.Contains(env.Store.ListAudit(500), a => a.Action == "maintenance.retention");

        // a transfer that is only awaiting LAN is expired by the sweep but its fresh row is not purged
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600); // the original 1h lease expired long ago
        var pending = await CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA2.Id }, size: 3, transport: "lan");
        var pendingTid = Assert.Single(pending.GetProperty("transfers").EnumerateArray()).Text("id")!;
        env.Clock.AdvanceDays(40);
        await env.Core.RunRetentionAsync();
        var stale = env.Store.GetFileTransfer(pendingTid);
        Assert.NotNull(stale);
        Assert.Equal("expired", stale!.Status);
        Assert.Equal(env.Clock.Now, stale.UpdatedAt);
    }

    [Fact]
    public async Task CreateTransfer_Validation_RbacAndScope()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        env.CreateUser("teacher_c", "teacher", f.RoomA);
        var teacherC = env.LoginAuth("teacher_c", CoreEnv.UserLogin);
        var recipients = new[] { f.WsA2.Id };
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var hash = Sha256Hex(data);

        // teacher needs a lease on every classroom involved
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients), "LEASE_REQUIRED");
        await f.AcquireLeaseAsync(f.TeacherAAuth, f.RoomA, 3600);

        await env.ThrowsCodeAsync(() => env.Core.CreateFileTransfersAsync(f.TeacherAAuth, Json(new { senderWorkstationId = f.WsA1.Id, recipientWorkstationIds = Array.Empty<string>(), sourcePath = "a", targetPath = "b", fileName = "f", sizeBytes = 1 })), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsA1.Id }), "VALIDATION_ERROR");
        foreach (var badName in new[] { "../x", "a/b", "a\\b", "..", ".", "bad\u0001name" })
            await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, fileName: badName), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, size: -1), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, size: 50L * 1024 * 1024 * 1024 + 1), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, sha256: "xyz"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, sha256: new string('z', 64)), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, recipients, transport: "ftp"), "VALIDATION_ERROR");
        await env.ThrowsCodeAsync(() => env.Core.CreateFileTransfersAsync(f.TeacherAAuth, Json(new { senderWorkstationId = f.WsA1.Id, recipientWorkstationIds = recipients, fileName = "f", sizeBytes = 1 })), "VALIDATION_ERROR");

        // cross-classroom transfers are forbidden for a teacher, allowed for an admin
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { f.WsB1.Id }), "FORBIDDEN");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherBAuth, f.WsA1.Id, new[] { f.WsB1.Id }), "FORBIDDEN");
        var cross = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsB1.Id });
        Assert.Equal("vps", cross.Text("transport"));

        // a teacher who is assigned both classrooms still needs leases in both
        var roomC = env.CreateClassroom("Аудитория C", "303");
        var wsC = await env.ActiveWorkstationAsync(roomC, "C-01");
        env.CreateUser("teacher_two_rooms", "teacher", f.RoomB, roomC);
        var twoRooms = env.LoginAuth("teacher_two_rooms", CoreEnv.UserLogin);
        await f.AcquireLeaseAsync(twoRooms, f.RoomB, 3600);
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, twoRooms, f.WsB1.Id, new[] { wsC.Id }), "LEASE_REQUIRED");
        await f.AcquireLeaseAsync(twoRooms, roomC, 3600);
        var allowed = await CreateTransferAsync(env, twoRooms, f.WsB1.Id, new[] { wsC.Id });
        Assert.Equal("vps", allowed.Text("transport"));

        // unknown and unavailable workstations
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, "missing-ws", recipients), "NOT_FOUND");
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, f.TeacherAAuth, f.WsA1.Id, new[] { "missing-ws" }), "NOT_FOUND");
        var pending = env.Enroll("pending-pc");
        var pendingRecord = env.Store.GetWorkstationById(pending.Id)!;
        env.Store.UpdateWorkstation(pendingRecord with { ClassroomId = f.RoomA });
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, env.Admin, pending.Id, new[] { f.WsA2.Id }), "TARGET_OFFLINE");
        await env.Core.UpdateWorkstationAsync(env.Admin, f.WsA1.Id, Json(new { adminStatus = "disabled" }));
        await env.ThrowsCodeAsync(() => CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }), "TARGET_OFFLINE");
        Assert.NotEmpty(teacherC.Actor.Id);
    }

    [Fact]
    public async Task ListFileTransfers_IsScopedToBothEndpoints_AndSupportsFilters()
    {
        var f = await new ClassroomFixture().WithWorkstationsAsync();
        using var env = f.Env;
        var aToA = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsA2.Id }, transport: "lan");
        var aToB = await CreateTransferAsync(env, env.Admin, f.WsA1.Id, new[] { f.WsB1.Id }, transport: "lan");

        // a teacher only sees transfers whose sender AND recipient are in assigned classrooms
        var teacherA = Json(env.Core.ListFileTransfers(f.TeacherAAuth)).EnumerateArray().ToList();
        var onlyA = Assert.Single(teacherA);
        Assert.Equal(aToA.Text("batchId"), onlyA.Text("batchId"));
        Assert.Empty(Json(env.Core.ListFileTransfers(f.TeacherBAuth)).EnumerateArray()); // the cross-classroom transfer is not visible to B either
        Assert.Equal(2, Json(env.Core.ListFileTransfers(env.Admin)).EnumerateArray().Count());

        // filters are applied after scoping
        Assert.Empty(Json(env.Core.ListFileTransfers(f.TeacherAAuth, batchId: aToB.Text("batchId"))).EnumerateArray());
        Assert.Single(Json(env.Core.ListFileTransfers(f.TeacherAAuth, batchId: aToA.Text("batchId"))).EnumerateArray());
        Assert.Single(Json(env.Core.ListFileTransfers(f.TeacherAAuth, workstationId: f.WsA2.Id)).EnumerateArray());
        Assert.Empty(Json(env.Core.ListFileTransfers(f.TeacherAAuth, workstationId: f.WsB1.Id)).EnumerateArray());
        Assert.Single(Json(env.Core.ListFileTransfers(env.Admin, batchId: aToB.Text("batchId"))).EnumerateArray());
        Assert.Equal(2, Json(env.Core.ListFileTransfers(env.Admin, workstationId: f.WsA1.Id)).EnumerateArray().Count());
        env.ThrowsCode(() => env.Core.ListFileTransfers(null), "AUTH_INVALID");
    }
}
