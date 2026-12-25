using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Classroom.Agent;

public sealed record DiskInventory(string Name, string? Label, string FileSystem, long TotalBytes, long FreeBytes);
public sealed record MonitorInventory(string DeviceName, bool Primary, int Width, int Height);
public sealed record MotherboardInventory(string? Manufacturer, string? Product);
public sealed record OsInventory(string Name, string Version, string Build, string Architecture);
public sealed record SerialsInventory(string? System, string? Bios, string? BaseBoard);
public sealed record SoftwareInventory(string Name, string? Version, string? Publisher);

public sealed record HardwareInventory(
    string Cpu, int LogicalProcessors, string Architecture, long MemoryTotalBytes,
    IReadOnlyList<DiskInventory> Disks, IReadOnlyList<string> Gpus,
    IReadOnlyList<MonitorInventory> Monitors, MotherboardInventory Motherboard,
    OsInventory Os, SerialsInventory Serials);

public sealed record InventorySnapshot(HardwareInventory Hardware, IReadOnlyList<SoftwareInventory> Software);

public sealed class InventoryCollector
{
    public InventorySnapshot Collect()
    {
        var hardware = new HardwareInventory(
            ReadCpu(), Environment.ProcessorCount, RuntimeInformation.OSArchitecture.ToString(),
            (long)WindowsMetrics.Memory().Total, ReadDisks(), ReadGpus(), ReadMonitors(),
            ReadMotherboard(), ReadOs(), ReadSerials());
        return new InventorySnapshot(hardware, ReadSoftware());
    }

    private static string ReadCpu()
    {
        var value = ReadString(Registry.LocalMachine, @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
        return string.IsNullOrWhiteSpace(value) ? RuntimeInformation.ProcessArchitecture.ToString() : value.Trim();
    }

    private static IReadOnlyList<DiskInventory> ReadDisks()
    {
        var disks = new List<DiskInventory>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                try
                {
                    disks.Add(new DiskInventory(drive.Name, drive.VolumeLabel, drive.DriveFormat,
                        drive.TotalSize, drive.AvailableFreeSpace));
                }
                catch { }
            }
        }
        catch { }
        return disks;
    }

    private static IReadOnlyList<string> ReadGpus()
    {
        var result = new List<string>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root is null) return result;
            foreach (var name in root.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
            {
                using var key = root.OpenSubKey(name);
                var value = ValueAsString(key?.GetValue("DriverDesc"));
                if (!string.IsNullOrWhiteSpace(value) && !result.Contains(value, StringComparer.OrdinalIgnoreCase))
                    result.Add(value.Trim());
            }
        }
        catch { }
        return result;
    }

    private static IReadOnlyList<MonitorInventory> ReadMonitors()
    {
        var result = new List<MonitorInventory>();
        try
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
                result.Add(new MonitorInventory(screen.DeviceName, screen.Primary, screen.Bounds.Width, screen.Bounds.Height));
        }
        catch { }
        return result;
    }

    private static MotherboardInventory ReadMotherboard()
    {
        const string path = @"HARDWARE\DESCRIPTION\System\BIOS";
        var manufacturer = ReadString(Registry.LocalMachine, path, "BaseBoardManufacturer");
        var product = ReadString(Registry.LocalMachine, path, "BaseBoardProduct");
        return new MotherboardInventory(Clean(manufacturer), Clean(product));
    }

    private static OsInventory ReadOs()
    {
        const string path = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        using var key = Registry.LocalMachine.OpenSubKey(path);
        var name = ValueAsString(key?.GetValue("ProductName")) ?? "Windows";
        var version = ValueAsString(key?.GetValue("DisplayVersion")) ??
                      ValueAsString(key?.GetValue("ReleaseId")) ?? "";
        var build = (ValueAsString(key?.GetValue("CurrentBuildNumber")) ?? Environment.OSVersion.Version.Build.ToString()) +
                    "." + (ValueAsString(key?.GetValue("UBR")) ?? "0");
        return new OsInventory(name.Trim(), version, build, RuntimeInformation.OSArchitecture.ToString());
    }

    private static SerialsInventory ReadSerials()
    {
        const string path = @"HARDWARE\DESCRIPTION\System\BIOS";
        return new SerialsInventory(
            Clean(ReadString(Registry.LocalMachine, path, "SystemSerialNumber")),
            Clean(ReadString(Registry.LocalMachine, path, "BIOSSerialNumber")),
            Clean(ReadString(Registry.LocalMachine, path, "BaseBoardSerialNumber")));
    }

    private static IReadOnlyList<SoftwareInventory> ReadSoftware()
    {
        var found = new Dictionary<string, SoftwareInventory>(StringComparer.OrdinalIgnoreCase);
        var paths = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, view, path) in paths)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var root = baseKey.OpenSubKey(path);
                if (root is null) continue;
                foreach (var subName in root.GetSubKeyNames())
                {
                    using var key = root.OpenSubKey(subName);
                    var name = ValueAsString(key?.GetValue("DisplayName"))?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var version = ValueAsString(key?.GetValue("DisplayVersion"));
                    var publisher = ValueAsString(key?.GetValue("Publisher"));
                    name = name.Length > 200 ? name[..200] : name;
                    found[name + "\0" + version] = new SoftwareInventory(name, Clean(version), Clean(publisher));
                }
            }
            catch { }
        }
        return found.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(500).ToList();
    }

    private static string? ReadString(RegistryKey hive, string path, string name)
    {
        try
        {
            using var key = hive.OpenSubKey(path);
            return ValueAsString(key?.GetValue(name));
        }
        catch { return null; }
    }

    private static string? ValueAsString(object? value) => value switch
    {
        string text => text,
        string[] array => string.Join("; ", array),
        _ => null,
    };

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
