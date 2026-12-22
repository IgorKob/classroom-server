using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;
using Classroom.Manager;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Sdk;
using static Classroom.Tests.JsonTestExtensions;

namespace Classroom.Tests;

/// <summary>Controllable clock. All core timestamps are derived from this value (unix milliseconds).</summary>
public sealed class TestClock
{
    public long Now { get; set; } = 1_800_000_000_000L;

    public void Advance(long milliseconds) => Now += milliseconds;

    public void AdvanceSeconds(long seconds) => Advance(seconds * 1000);

    public void AdvanceMinutes(long minutes) => Advance(minutes * 60_000);

    public void AdvanceDays(long days) => Advance(days * 86_400_000L);
}

/// <summary>
/// Fake transport around the sealed <see cref="ClientConnection"/>. Every outbound envelope is captured in an
/// in-memory queue-like list; Close calls are captured as well. Sends are synchronous so assertions can be made
/// right after awaiting a core call.
/// </summary>
public sealed class FakeConnection
{
    private readonly object _sync = new();
    private readonly List<Envelope> _sent = new();

    public ClientConnection Connection { get; }
    public List<string> CloseReasons { get; } = new();
    public bool FailSends { get; set; }
    public int SendAttempts { get; private set; }

    public FakeConnection(AuthContext auth, string? id = null)
    {
        var self = this;
        Connection = new ClientConnection
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Auth = auth,
            Send = (envelope, _) =>
            {
                lock (self._sync)
                {
                    self.SendAttempts++;
                    if (self.FailSends) throw new IOException("injected send failure");
                    self._sent.Add(envelope);
                }
                return Task.CompletedTask;
            },
            Close = reason =>
            {
                lock (self._sync) self.CloseReasons.Add(reason);
                return Task.CompletedTask;
            },
        };
    }

    public bool Closed => Volatile.Read(ref Connection.Closed) != 0;

    public IReadOnlyList<Envelope> Sent
    {
        get { lock (_sync) return _sent.ToList(); }
    }

    public IReadOnlyList<Envelope> OfType(string type) => Sent.Where(e => e.Type == type).ToList();

    public int Count(string type) => OfType(type).Count;

    public Envelope Last(string type) =>
        TryLast(type) ?? throw new XunitException(
            $"Expected at least one '{type}' envelope but none was sent. Sent: [{string.Join(", ", Sent.Select(e => e.Type))}]");

    public Envelope? TryLast(string type) => OfType(type).LastOrDefault();

    public void Clear()
    {
        lock (_sync) _sent.Clear();
    }
}

/// <summary>Isolated test environment: temp directory, temp SQLite database, controlled clock, real ServerCore.</summary>
public sealed class CoreEnv : IDisposable
{
    public const string AdminUser = "admin";
    public const string AdminLogin = "FixtureAdmin!2345";
    public const string UserLogin = "FixtureUser!2345";

    public string Root { get; }
    public string DatabasePath { get; }
    public string FilesDirectory { get; }
    public string BackupsDirectory { get; }
    public TestClock Clock { get; } = new();
    public ClassroomStore Store { get; }
    public CoreOptions Options { get; }
    public ServerCore Core { get; private set; }
    private AuthContext? _admin;

    public CoreEnv(int sessionTtlMinutes = 60, int heartbeatTimeoutMs = 3_000, int leaseDefaultSeconds = 300,
        bool initialize = true, string bootstrapLogin = AdminLogin)
    {
        Root = Path.Combine(Path.GetTempPath(), "classroom-tests", Guid.NewGuid().ToString("N"));
        DatabasePath = Path.Combine(Root, "classroom.db");
        FilesDirectory = Path.Combine(Root, "files");
        BackupsDirectory = Path.Combine(Root, "backups");
        Directory.CreateDirectory(Root);
        Store = new ClassroomStore(DatabasePath);
        Options = new CoreOptions
        {
            HeartbeatMs = 1_000,
            HeartbeatTimeoutMs = heartbeatTimeoutMs,
            SessionTtlMinutes = sessionTtlMinutes,
            LeaseDefaultSeconds = leaseDefaultSeconds,
            FileDirectory = FilesDirectory,
            BackupDirectory = BackupsDirectory,
        };
        Core = new ServerCore(Store, Options, () => Clock.Now);
        if (initialize) Core.Initialize(AdminUser, bootstrapLogin);
    }

    public AuthContext Admin => _admin ??= LoginAuth(AdminUser, AdminLogin);

    /// <summary>Recreates the core over the same database/clock, as a process restart would.</summary>
    public void Restart()
    {
        Core = new ServerCore(Store, Options, () => Clock.Now);
        Core.Initialize(AdminUser, null);
    }

    public AuthContext LoginAuth(string username, string login)
    {
        var result = Json(Core.Login(username, login, "127.0.0.1", "classroom-tests"));
        var token = result.Text("token") ?? throw new XunitException("Login returned no token");
        return Core.Authenticate(token) ?? throw new XunitException("Login issued a token that does not authenticate");
    }

    public string CreateClassroom(string name = "Аудитория 101", string number = "101")
    {
        var result = Json(Core.CreateClassroom(Admin, Json(new { name, number })));
        return result.Text("id")!;
    }

    public string CreateUser(string username, string role = "teacher", params string[] classroomIds)
    {
        var result = Json(Core.CreateUser(Admin, Json(new
        {
            username, displayName = username, role, password = UserLogin, classroomIds,
        })));
        return result.Text("id")!;
    }

    public (string Id, string Key) CreateRegistrationKey(string classroomId, long ttlSeconds = 3600, int maxUses = 1)
    {
        var result = Json(Core.CreateRegistrationKey(Admin, Json(new { classroomId, ttlSeconds, maxUses })));
        return (result.Text("id")!, result.Text("key")!);
    }

    public (string Id, string Token, string Status, string? ClassroomId) Enroll(string name, string? registrationKey = null,
        string? classroomId = null, object[]? modules = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["displayName"] = name,
            ["clientVersion"] = "test-1.0",
            ["osInfo"] = "TestOS",
        };
        if (registrationKey is not null) body["registrationKey"] = registrationKey;
        if (classroomId is not null) body["classroomId"] = classroomId;
        if (modules is not null) body["modules"] = modules;
        var result = Json(Core.EnrollWorkstation(Json(body), "10.0.0.1"));
        return (result.Text("workstationId")!, result.Text("credential")!, result.Text("registrationStatus")!,
            result.Text("classroomId"));
    }

    /// <summary>Enrolls an active workstation through a fresh registration key, logs it in and attaches a fake connection.</summary>
    public async Task<ConnectedWorkstation> ActiveWorkstationAsync(string classroomId, string name = "PC",
        object[]? modules = null)
    {
        var (_, key) = CreateRegistrationKey(classroomId);
        var enrolled = Enroll(name, key, modules: modules);
        var auth = Core.Authenticate(enrolled.Token)
                   ?? throw new XunitException("Workstation credential from enrollment does not authenticate");
        var connection = new FakeConnection(auth);
        await Core.AttachConnectionAsync(connection.Connection);
        connection.Clear(); // drop the initial hello
        return new ConnectedWorkstation(enrolled.Id, enrolled.Token, auth, connection);
    }

    public async Task<FakeConnection> ConnectUserAsync(AuthContext auth)
    {
        var connection = new FakeConnection(auth);
        await Core.AttachConnectionAsync(connection.Connection);
        connection.Clear(); // drop the initial hello
        return connection;
    }

    /// <summary>Runs one SQL scalar against the temporary database with a non-pooled connection.</summary>
    public long Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    public List<string> Column(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
        return values;
    }

    public void Dispose()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // Temp cleanup must never fail a test run.
        }
    }
}

public sealed record ConnectedWorkstation(string Id, string Token, AuthContext Auth, FakeConnection Connection);

/// <summary>A test group pre-populated with two classrooms and a teacher per classroom, plus workstation helpers.</summary>
public sealed class ClassroomFixture
{
    public CoreEnv Env { get; } = new();
    public string RoomA { get; }
    public string RoomB { get; }
    public string TeacherA { get; }
    public string TeacherB { get; }
    public AuthContext TeacherAAuth { get; }
    public AuthContext TeacherBAuth { get; }
    public ConnectedWorkstation WsA1 { get; private set; } = null!;
    public ConnectedWorkstation WsA2 { get; private set; } = null!;
    public ConnectedWorkstation WsB1 { get; private set; } = null!;
    public ServerCore Core => Env.Core;

    public ClassroomFixture()
    {
        RoomA = Env.CreateClassroom("Аудитория A", "101");
        RoomB = Env.CreateClassroom("Аудитория B", "202");
        TeacherA = Env.CreateUser("teacher_a", "teacher", RoomA);
        TeacherB = Env.CreateUser("teacher_b", "teacher", RoomB);
        TeacherAAuth = Env.LoginAuth("teacher_a", CoreEnv.UserLogin);
        TeacherBAuth = Env.LoginAuth("teacher_b", CoreEnv.UserLogin);
    }

    public async Task<ClassroomFixture> WithWorkstationsAsync(bool connectA1 = true, bool connectA2 = true, bool connectB1 = true)
    {
        var keyA = Env.CreateRegistrationKey(RoomA, maxUses: 3).Key;
        var e1 = Env.Enroll("A-01", keyA);
        var e2 = Env.Enroll("A-02", keyA);
        var e3 = Env.Enroll("B-01", Env.CreateRegistrationKey(RoomB).Key);
        WsA1 = await ConnectAsync(e1, connectA1);
        WsA2 = await ConnectAsync(e2, connectA2);
        WsB1 = await ConnectAsync(e3, connectB1);
        return this;
    }

    private async Task<ConnectedWorkstation> ConnectAsync((string Id, string Token, string Status, string? ClassroomId) enrolled, bool connect)
    {
        var auth = Env.Core.Authenticate(enrolled.Token)!;
        var conn = new FakeConnection(auth);
        if (connect) await Env.Core.AttachConnectionAsync(conn.Connection);
        conn.Clear();
        return new ConnectedWorkstation(enrolled.Id, enrolled.Token, auth, conn);
    }

    /// <summary>Acquires a lease for the given teacher and returns its expiry.</summary>
    public async Task<long> AcquireLeaseAsync(AuthContext teacher, string roomId, long ttlSeconds = 3600)
    {
        var result = Json(await Core.AcquireLeaseAsync(teacher, roomId, Json(new { ttlSeconds })));
        return result.GetProperty("expiresAt").GetInt64();
    }
}

public static class JsonTestExtensions
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Options);

    public static string? Text(this JsonElement element, string name) => JsonRead.Text(element, name);

    public static long Long(this JsonElement element, string name) => element.GetProperty(name).GetInt64();

    /// <summary>Case-insensitive property access (tolerates legacy PascalCase in event payloads / batch targets).</summary>
    public static JsonElement Loose(this JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var exact)) return exact;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new XunitException($"Property '{name}' not found in {element.GetRawText()}");
    }

    public static JsonElement Array(this JsonElement element, string name) => element.GetProperty(name);

    public static ProtocolException ThrowsCode(this CoreEnv env, Action action, string code)
    {
        var exception = Assert.Throws<ProtocolException>(action);
        Assert.Equal(code, exception.Code);
        return exception;
    }

    public static async Task<ProtocolException> ThrowsCodeAsync(this CoreEnv env, Func<Task> action, string code)
    {
        var exception = await Assert.ThrowsAsync<ProtocolException>(action);
        Assert.Equal(code, exception.Code);
        return exception;
    }

    public static async Task<ProtocolException> ThrowsCodeAsync(Func<Task> action, string code)
    {
        var exception = await Assert.ThrowsAsync<ProtocolException>(action);
        Assert.Equal(code, exception.Code);
        return exception;
    }

    public static async Task<ProtocolException> ThrowsCodeAsync<T>(Func<Task<T>> action, string code)
    {
        var exception = await Assert.ThrowsAsync<ProtocolException>(() => action());
        Assert.Equal(code, exception.Code);
        return exception;
    }

    /// <summary>Sends one envelope over a fake connection through the normal message handler.</summary>
    public static async Task<Envelope> SendAsync(this ServerCore core, FakeConnection connection, string type,
        object? payload = null, string? replyTo = null, string? idempotencyKey = null)
    {
        var envelope = Envelope.Create(type, payload, replyTo, idempotencyKey: idempotencyKey);
        await core.HandleMessageAsync(connection.Connection, envelope);
        return envelope;
    }

    public static string ErrorCode(this FakeConnection connection)
    {
        var error = connection.Last("error");
        return error.Payload.Text("code") ?? throw new XunitException("Error envelope has no code");
    }
}
