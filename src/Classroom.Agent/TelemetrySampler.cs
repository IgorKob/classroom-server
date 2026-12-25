using System.Net.NetworkInformation;

namespace Classroom.Agent;

public sealed record TelemetrySnapshot(
    long At, double CpuPercent, double MemoryPercent, ulong MemoryTotalBytes,
    long DiskTotalBytes, long DiskFreeBytes, double NetworkSentBytesPerSec,
    double NetworkReceivedBytesPerSec, long UptimeSeconds, string User);

public sealed class TelemetrySampler
{
    private readonly object _gate = new();
    private readonly Func<long> _clock;
    private readonly int _capacity;
    private readonly LinkedList<TelemetrySnapshot> _history = new();
    private (ulong Idle, ulong Kernel, ulong User)? _previousCpu;
    private (ulong Sent, ulong Received, long At)? _previousNetwork;

    public TelemetrySampler(Func<long>? clock = null, int capacity = 360)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _capacity = Math.Clamp(capacity, 1, 10_000);
    }

    public TelemetrySnapshot Capture()
    {
        lock (_gate)
        {
            var now = _clock();
            var cpu = ReadCpu();
            var (total, available, load) = WindowsMetrics.Memory();
            var memoryPercent = total == 0 ? 0
                : Math.Round(100d * (total - available) / total, 1);
            if (memoryPercent is < 0 or > 100) memoryPercent = Math.Clamp(load, 0, 100);
            long diskTotal = 0, diskFree = 0;
            try
            {
                foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                {
                    diskTotal += drive.TotalSize;
                    diskFree += drive.AvailableFreeSpace;
                }
            }
            catch { }
            var (sent, received) = ReadNetwork();
            double sentRate = 0, receivedRate = 0;
            if (_previousNetwork is { } previous && now > previous.At)
            {
                var seconds = (now - previous.At) / 1000d;
                sentRate = Math.Max(0, (sent - previous.Sent) / seconds);
                receivedRate = Math.Max(0, (received - previous.Received) / seconds);
            }
            _previousNetwork = (sent, received, now);
            var snapshot = new TelemetrySnapshot(now, Math.Round(cpu, 1), memoryPercent, total,
                diskTotal, diskFree, Math.Round(sentRate), Math.Round(receivedRate),
                Environment.TickCount64 / 1000, Environment.UserName);
            _history.AddLast(snapshot);
            while (_history.Count > _capacity) _history.RemoveFirst();
            return snapshot;
        }
    }

    public IReadOnlyList<TelemetrySnapshot> History(long? from = null, long? to = null)
    {
        lock (_gate)
            return _history.Where(s => (from is null || s.At >= from) && (to is null || s.At <= to)).ToList();
    }

    private double ReadCpu()
    {
        var current = WindowsMetrics.SystemTimes();
        if (current is null) return 0;
        var previous = _previousCpu;
        _previousCpu = current;
        if (previous is null) return 0;
        var idle = current.Value.Idle - previous.Value.Idle;
        var kernel = current.Value.Kernel - previous.Value.Kernel;
        var user = current.Value.User - previous.Value.User;
        var total = kernel + user;
        if (total == 0) return 0;
        var busy = total > idle ? total - idle : 0;
        return Math.Clamp(100d * busy / total, 0, 100);
    }

    private static (ulong Sent, ulong Received) ReadNetwork()
    {
        ulong sent = 0, received = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                sent += (ulong)Math.Max(0, stats.BytesSent);
                received += (ulong)Math.Max(0, stats.BytesReceived);
            }
        }
        catch { }
        return (sent, received);
    }
}
