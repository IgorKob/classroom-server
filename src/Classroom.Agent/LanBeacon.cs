using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Classroom.Agent;

public static class LanBeaconProtocol
{
    public const int Port = 45871;
    public const string BeaconType = "classroom.agent.beacon";
    public const string DiscoveryType = "classroom.discover";
    public const string Version = "1";
}

public static class LanBeaconPayload
{
    public static object Build(AgentIdentity identity, string hostname, string agentVersion, string os,
        IReadOnlyList<string> ipv4, IReadOnlyList<string> mac, string? replyTo = null) => new
    {
        type = LanBeaconProtocol.BeaconType,
        version = LanBeaconProtocol.Version,
        deviceId = identity.DeviceId,
        hostname,
        ipv4,
        mac,
        agentVersion,
        workstationId = identity.WorkstationId,
        status = identity.WorkstationId is null ? "pending" : identity.RegistrationStatus,
        os,
        replyTo,
    };
}

public sealed class LanBeacon : IAsyncDisposable
{
    private readonly Func<AgentIdentity> _identity;
    private readonly string _agentVersion;
    private readonly string _os;
    private readonly int _port;
    private readonly TimeSpan _broadcastInterval;
    private readonly AgentLogger _logger;
    private readonly Func<IReadOnlyList<LanInterfaceFacts>> _interfaces;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public LanBeacon(Func<AgentIdentity> identity, string agentVersion, string os, AgentLogger logger,
        int port = LanBeaconProtocol.Port, TimeSpan? broadcastInterval = null,
        Func<IReadOnlyList<LanInterfaceFacts>>? interfaces = null)
    {
        _identity = identity;
        _agentVersion = agentVersion;
        _os = os;
        _logger = logger;
        _port = port;
        _broadcastInterval = broadcastInterval ?? TimeSpan.FromSeconds(5);
        _interfaces = interfaces ?? NetworkFacts.GetLanInterfaces;
    }

    public void Start(CancellationToken stoppingToken)
    {
        if (_loop is not null) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _udp = new UdpClient(AddressFamily.InterNetwork);
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.EnableBroadcast = true;
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
        }
        catch (SocketException ex)
        {
            _logger.Warn($"LAN beacon порт {_port} недоступен: {ex.SocketErrorCode}");
            return;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var receive = ReceiveLoopAsync(linked.Token);
            while (!ct.IsCancellationRequested)
            {
                await BroadcastAsync(ct);
                try { await Task.Delay(_broadcastInterval, ct); }
                catch (OperationCanceledException) { break; }
            }
            linked.Cancel();
            try { await receive; } catch (OperationCanceledException) { }
        }
        finally
        {
            _udp?.Dispose();
            _udp = null;
        }
    }

    private async Task BroadcastAsync(CancellationToken ct)
    {
        if (_udp is null) return;
        var interfaces = _interfaces();
        var payload = BuildCurrent(interfaces);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var targets = interfaces.Select(x => x.Broadcast).Append(IPAddress.Broadcast).Distinct();
        foreach (var target in targets)
        {
            try { await _udp.SendAsync(bytes.AsMemory(), new IPEndPoint(target, _port), ct); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return; }
        }
    }

    private object BuildCurrent(IReadOnlyList<LanInterfaceFacts> interfaces, string? replyTo = null) =>
        LanBeaconPayload.Build(_identity(), Environment.MachineName, _agentVersion, _os,
            interfaces.Select(x => x.Address.ToString()).Distinct().ToArray(),
            interfaces.Select(x => x.MacAddress).Where(x => x is not null).Cast<string>().Distinct().ToArray(),
            replyTo);

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            UdpReceiveResult received;
            try { received = await _udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            try
            {
                using var doc = JsonDocument.Parse(received.Buffer);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var type) || type.GetString() != LanBeaconProtocol.DiscoveryType)
                    continue;
                var requestId = root.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString() : null;
                var payload = BuildCurrent(_interfaces(), requestId);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
                await _udp.SendAsync(bytes.AsMemory(), received.RemoteEndPoint, ct);
            }
            catch (JsonException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _cts?.Dispose();
        _udp?.Dispose();
        _loop = null;
    }
}
