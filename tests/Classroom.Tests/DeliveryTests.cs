using System.Security.Cryptography;
using System.Text;
using Classroom.Contracts;
using Classroom.Core;
using Xunit;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

public sealed class DeliveryTests
{
    private static object[] DeliveryModules => [new { module = "delivery", version = "1.0", capabilities = new[] { "message", "file" } }];

    [Fact]
    public async Task Text_is_delivered_only_after_workstation_ack()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var pc = await env.ActiveWorkstationAsync(room, "PC-1", DeliveryModules);
        var created = Json(await env.Core.CreateDeliveryAsync(env.Admin, Json(new
            { workstationIds = new[] { pc.Id }, text = "Текст для аудитории" }), "delivery-1"));
        var id = created.Text("id")!;
        Assert.Equal("waiting", created.Text("status"));
        var received = pc.Connection.Last("delivery.receive");
        Assert.Equal("Текст для аудитории", received.Payload.Text("text"));

        await env.Core.HandleMessageAsync(pc.Connection.Connection,
            Envelope.Create("delivery.ack", new { deliveryId = id, status = "delivered" }));
        var after = Json(env.Core.GetDeliveryView(env.Admin, id));
        Assert.Equal("delivered", after.Text("status"));

        var same = Json(await env.Core.CreateDeliveryAsync(env.Admin, Json(new
            { workstationIds = new[] { pc.Id }, text = "Текст для аудитории" }), "delivery-1"));
        Assert.Equal(id, same.Text("id"));
    }

    [Fact]
    public async Task File_is_uploaded_verified_and_only_then_sent()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var pc = await env.ActiveWorkstationAsync(room, "PC-1", DeliveryModules);
        var bytes = Encoding.UTF8.GetBytes("abc");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var created = Json(await env.Core.CreateDeliveryAsync(env.Admin, Json(new
        {
            workstationIds = new[] { pc.Id },
            attachment = new { fileName = "task.txt", sizeBytes = bytes.Length, sha256 = digest },
        }), null));
        var id = created.Text("id")!;
        Assert.Equal("draft", created.Text("state"));
        Assert.Empty(pc.Connection.OfType("delivery.receive"));

        await env.Core.UploadDeliveryAsync(env.Admin, id, new MemoryStream(bytes), bytes.Length);
        var sent = pc.Connection.Last("delivery.receive");
        var attachment = sent.Payload.GetProperty("attachment");
        Assert.Equal("task.txt", attachment.GetProperty("fileName").GetString());
        Assert.Equal(digest, attachment.GetProperty("sha256").GetString());
        await env.Core.HandleMessageAsync(pc.Connection.Connection,
            Envelope.Create("delivery.ack", new { deliveryId = id, status = "delivered" }));
        Assert.Equal("delivered", Json(env.Core.GetDeliveryView(env.Admin, id)).Text("status"));
    }

    [Fact]
    public async Task Offline_and_unsupported_targets_are_rejected()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        await env.ActiveWorkstationAsync(room, "plain");
        var unsupported = await env.ActiveWorkstationAsync(room, "unsupported");
        var unsupportedError = await Assert.ThrowsAsync<ProtocolException>(() => env.Core.CreateDeliveryAsync(env.Admin, Json(new
            { workstationIds = new[] { unsupported.Id }, text = "hi" }), null));
        Assert.Equal("MODULE_UNAVAILABLE", unsupportedError.Code);
        var supported = await env.ActiveWorkstationAsync(room, "delivery-pc", DeliveryModules);
        await env.Core.DetachConnectionAsync(supported.Connection.Connection);
        var offlineError = await Assert.ThrowsAsync<ProtocolException>(() => env.Core.CreateDeliveryAsync(env.Admin, Json(new
            { workstationIds = new[] { supported.Id }, text = "hi" }), null));
        Assert.Equal("TARGET_OFFLINE", offlineError.Code);
    }

    [Fact]
    public async Task File_progress_is_persisted_notified_and_exposed_in_delivery_view()
    {
        using var env = new CoreEnv();
        var room = env.CreateClassroom();
        var pc = await env.ActiveWorkstationAsync(room, "PC-1", DeliveryModules);
        var bytes = Encoding.UTF8.GetBytes("0123456789");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var created = Json(await env.Core.CreateDeliveryAsync(env.Admin, Json(new
        {
            workstationIds = new[] { pc.Id },
            attachment = new { fileName = "task.txt", sizeBytes = bytes.Length, sha256 = digest },
        }), null));
        var id = created.Text("id")!;
        await env.Core.UploadDeliveryAsync(env.Admin, id, new MemoryStream(bytes), bytes.Length);
        var adminConn = await env.ConnectUserAsync(env.Admin);
        await env.Core.SendAsync(adminConn, "subscribe", new { topics = new[] { "delivery.*" } });

        var progress = await env.Core.SendAsync(pc.Connection, "delivery.progress",
            new { deliveryId = id, bytesDone = 4 });
        var ack = pc.Connection.Last("delivery.progress.ack");
        Assert.Equal(progress.Id, ack.ReplyTo);
        Assert.Equal(4, ack.Payload.Long("bytesDone"));
        Assert.Equal(40, ack.Payload.Long("progress"));

        var stored = env.Store.GetDeliveryTarget(id, pc.Id)!;
        Assert.Equal(4, stored.BytesDone);
        var view = Json(env.Core.GetDeliveryView(env.Admin, id));
        var target = view.GetProperty("targets")[0];
        Assert.Equal(4, target.Long("bytesDone"));
        Assert.Equal(10, target.Long("sizeBytes"));
        Assert.Equal(40, target.Long("progress"));

        var evt = env.Store.ListEvents(0, 500).SingleOrDefault(e => e.Type == "delivery.progress");
        // progress events are ephemeral; subscribers still receive them over WSS
        Assert.Null(evt);
        Assert.Contains(adminConn.Sent, e => e.Type == "event" &&
            e.Payload.Text("type") == "delivery.progress" &&
            e.Payload.GetProperty("payload").Long("bytesDone") == 4);
        Assert.Contains(adminConn.Sent, e => e.Type == "delivery.updated" &&
            e.Payload.GetProperty("targets")[0].Long("progress") == 40);

        await env.Core.SendAsync(pc.Connection, "delivery.progress", new { deliveryId = id, bytesDone = 11 });
        Assert.Equal("VALIDATION_ERROR", pc.Connection.ErrorCode());
        var foreign = await env.ActiveWorkstationAsync(room, "PC-2", DeliveryModules);
        await env.Core.SendAsync(foreign.Connection, "delivery.progress", new { deliveryId = id, bytesDone = 5 });
        Assert.Equal("FORBIDDEN", foreign.Connection.ErrorCode());

        await env.Core.HandleMessageAsync(pc.Connection.Connection,
            Envelope.Create("delivery.ack", new { deliveryId = id, status = "delivered" }));
        var delivered = Json(env.Core.GetDeliveryView(env.Admin, id));
        Assert.Equal(10, delivered.GetProperty("targets")[0].Long("bytesDone"));
        Assert.Equal(100, delivered.GetProperty("targets")[0].Long("progress"));
    }
}
