using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using Classroom.Contracts;
using Classroom.Core;
using Classroom.Host;
using Classroom.Manager;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;

var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
    .ToDictionary(e => e.Key.ToString()!, e => e.Value?.ToString(), StringComparer.OrdinalIgnoreCase);

string? Env(string name) => env.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

int EnvInt(string name, int fallback)
{
    var raw = Env(name);
    return raw is null ? fallback : int.TryParse(raw, out var value) && value > 0 ? value :
        throw new InvalidOperationException($"Некорректное значение {name}");
}

var bind = Env("CLASSROOM_BIND") ?? "0.0.0.0";
var port = EnvInt("CLASSROOM_PORT", 7443);
var dbPath = Path.GetFullPath(Env("CLASSROOM_DB") ?? Path.Combine("data", "manager.db"));
var fileDir = Path.GetFullPath(Env("CLASSROOM_FILE_DIR") ?? Path.Combine("data", "files"));
var backupDir = Path.GetFullPath(Env("CLASSROOM_BACKUP_DIR") ?? Path.Combine("data", "backups"));
var certPath = Env("CLASSROOM_CERT");
var keyPath = Env("CLASSROOM_KEY");
var insecure = Env("CLASSROOM_TLS_MODE")?.Equals("http", StringComparison.OrdinalIgnoreCase) == true ||
               Env("CLASSROOM_HTTP_INSECURE") == "1";
if (!insecure && (certPath is null || keyPath is null || !File.Exists(certPath) || !File.Exists(keyPath)))
    throw new InvalidOperationException("Для TLS нужны CLASSROOM_CERT и CLASSROOM_KEY; HTTP допустим только в dev-режиме");
var tlsCertificate = insecure ? null : X509Certificate2.CreateFromPemFile(certPath!, keyPath!);
var legacyCertificate = tlsCertificate;
if (tlsCertificate is not null && OperatingSystem.IsWindows())
{
    // Schannel cannot use an ephemeral PEM key for a raw SslStream; persist it in the user's key store.
    var pfx = tlsCertificate.Export(X509ContentType.Pkcs12, "classroom-server");
    legacyCertificate = X509CertificateLoader.LoadPkcs12(pfx, "classroom-server",
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
}
var legacyPortRaw = Env("CLASSROOM_LEGACY_PORT");
var legacyPort = legacyPortRaw is null ? 7444 :
    int.TryParse(legacyPortRaw, out var parsedLegacyPort) && parsedLegacyPort >= 0 ? parsedLegacyPort :
    throw new InvalidOperationException("Некорректное значение CLASSROOM_LEGACY_PORT");
var bindAddress = bind switch
{
    "0.0.0.0" or "*" => IPAddress.Any,
    "::" => IPAddress.IPv6Any,
    _ => IPAddress.Parse(bind),
};

var options = new CoreOptions
{
    HeartbeatMs = EnvInt("CLASSROOM_HEARTBEAT_MS", Protocol.DefaultHeartbeatMs),
    HeartbeatTimeoutMs = EnvInt("CLASSROOM_HEARTBEAT_TIMEOUT_MS", Protocol.DefaultHeartbeatTimeoutMs),
    SessionTtlMinutes = EnvInt("CLASSROOM_SESSION_TTL_MINUTES", 720),
    MaxFrameBytes = EnvInt("CLASSROOM_MAX_FRAME_BYTES", (int)Protocol.DefaultFrameLimit),
    LeaseDefaultSeconds = EnvInt("CLASSROOM_LEASE_SECONDS", 300),
    FileDirectory = fileDir,
    BackupDirectory = backupDir,
};
var store = new ClassroomStore(dbPath);
var core = new ServerCore(store, options);
var bootstrapUser = Env("CLASSROOM_BOOTSTRAP_USER") ?? "admin";
var bootstrapSecret = Env("CLASSROOM_BOOTSTRAP_SECRET");
if (OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(bootstrapSecret))
{
    store.Migrate();
    if (store.CountUsers() == 0)
    {
        bootstrapSecret = Credentials.NewSecret(24);
        var passwordFile = Path.Combine(Path.GetDirectoryName(dbPath)!, "bootstrap-admin-password.txt");
        File.WriteAllText(passwordFile, bootstrapSecret + Environment.NewLine);
        Console.WriteLine("Первый запуск: создана учётная запись администратора.");
    }
}
core.Initialize(bootstrapUser, bootstrapSecret);
var backupIntervalHours = double.TryParse(Env("CLASSROOM_BACKUP_INTERVAL_HOURS"), out var bi) && bi > 0 ? bi : 24;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
    kestrel.Listen(bindAddress, port, listen => { if (legacyCertificate is not null) listen.UseHttps(legacyCertificate); });
});
if (legacyCertificate is not null && legacyPort > 0)
    builder.Services.AddHostedService(sp => new LegacyCoreBridge(core, legacyCertificate, bindAddress, legacyPort,
        sp.GetRequiredService<ILogger<LegacyCoreBridge>>()));
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(core);
builder.Services.AddHostedService(sp => new MaintenanceWorker(core, backupDir, backupIntervalHours,
    sp.GetRequiredService<ILogger<MaintenanceWorker>>()));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
    o.AddPolicy("student-register", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(10),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
    o.AddPolicy("enroll", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 200,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
});
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DictionaryKeyPolicy = null;
});

var app = builder.Build();

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.CacheControl = "no-store";
    try
    {
        await next(context);
    }
    catch (ProtocolException ex) when (!context.Response.HasStarted)
    {
        await ApiHelpers.Error(ex).ExecuteAsync(context);
    }
    catch (JsonException) when (!context.Response.HasStarted)
    {
        await ApiHelpers.Error(new ProtocolException("VALIDATION_ERROR", "Некорректный JSON")).ExecuteAsync(context);
    }
    catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
    {
        await ApiHelpers.Error(new ProtocolException("VALIDATION_ERROR", ex.Message)).ExecuteAsync(context);
    }
});
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

var uiRoot = new[]
{
    Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    Path.Combine(builder.Environment.ContentRootPath, "wwwroot"),
}.FirstOrDefault(Directory.Exists);
if (uiRoot is not null)
{
    var uiFiles = new PhysicalFileProvider(uiRoot);
    app.UseStaticFiles(new StaticFileOptions { FileProvider = uiFiles, RequestPath = "/ui" });
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.Value == "/ui")
        {
            context.Response.Redirect("/ui/", permanent: false);
            return;
        }
        if (context.Request.Path.Value == "/ui/")
        {
            if (context.Request.QueryString.HasValue)
            {
                context.Response.Redirect("/ui/", permanent: false);
                return;
            }
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.SendFileAsync(Path.Combine(uiRoot, "index.html"));
            return;
        }
        await next(context);
    });
}

app.MapGet("/", () => Results.Json(new
{
    service = "classroom-core", protocolVersion = Protocol.Version, transport = insecure ? "ws" : "wss", endpoint = "/ws",
}));
app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", (ServerCore service) =>
{
    try
    {
        _ = service.Store.GetSettings();
        return Results.Json(new { status = "ready" });
    }
    catch
    {
        return Results.Json(new { status = "unavailable" }, statusCode: 503);
    }
});

Endpoints.MapIdentity(app);
Endpoints.MapStudents(app);
Endpoints.MapControl(app);
Endpoints.MapFiles(app);
Endpoints.MapDeliveries(app);
Endpoints.MapStaffFiles(app);
Endpoints.MapActivity(app);

app.Map("/ws", async (HttpContext http, ServerCore service) =>
{
    if (!http.WebSockets.IsWebSocketRequest)
    {
        http.Response.StatusCode = 400;
        await http.Response.WriteAsJsonAsync(new { error = new { code = "VALIDATION_ERROR", message = "Ожидается WebSocket" } });
        return;
    }
    var auth = service.Authenticate(ApiHelpers.Bearer(http.Request));
    if (auth is null)
    {
        http.Response.StatusCode = 401;
        await http.Response.WriteAsJsonAsync(new { error = new { code = "AUTH_INVALID", message = "Требуется авторизация" } });
        return;
    }
    using var socket = await http.WebSockets.AcceptWebSocketAsync();
    var peer = new WebSocketPeer(socket, service.Options.MaxFrameBytes);
    var connection = new ClientConnection
    {
        Id = Guid.CreateVersion7().ToString(), Auth = auth, LastSeen = service.Now(),
        Send = (envelope, ct) => peer.SendAsync(envelope, ct),
        Close = reason => peer.CloseAsync(reason),
    };
    try
    {
        await service.AttachConnectionAsync(connection, http.RequestAborted);
        await peer.ReceiveLoopAsync(connection, service, http.RequestAborted);
    }
    catch (ProtocolException ex)
    {
        try { await peer.SendAsync(Envelope.Create("error", new { code = ex.Code, message = ex.Message })); }
        catch { }
        await peer.CloseAsync(ex.Message);
    }
    catch (OperationCanceledException) { }
    catch (System.Net.WebSockets.WebSocketException) { }
    finally
    {
        await service.DetachConnectionAsync(connection);
        await peer.CloseAsync("disconnected");
    }
});

await app.RunAsync();

public partial class Program;
