using System.Runtime.InteropServices;

namespace Classroom.Agent;

internal static class WindowsMetrics
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public ulong Value => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    public static (ulong Total, ulong Available, uint LoadPercent) Memory()
    {
        try
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status))
                return (status.TotalPhysical, status.AvailablePhysical, status.MemoryLoad);
        }
        catch { }
        var total = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return (total, 0, 0);
    }

    public static (ulong Idle, ulong Kernel, ulong User)? SystemTimes()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
            return (idle.Value, kernel.Value, user.Value);
        }
        catch { return null; }
    }
}
