using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Sysoptimizer.Services;

/// <summary>A disk as Windows' storage stack describes it: "Samsung SSD 990 PRO 2TB", SSD over NVMe, 1.8 TB.</summary>
public sealed record DiskSpec(int Number, string Model, string Kind, double SizeTB);

/// <summary>
/// What the performance page lists beside the curves: the processor's cores and caches,
/// the memory's type, speed and slots, each disk's model and kind, the graphics card's driver and memory.
/// Read once, in the background — none of it changes while Windows runs.
/// </summary>
public sealed class HardwareSpecs
{
    public int Sockets, Cores, PerformanceCores, LogicalProcessors;
    public long L1Bytes, L2Bytes, L3Bytes;
    public bool? Virtualization;
    public double MemoryGB;
    public string? MemoryType, MemoryFormFactor;
    public int MemorySpeedMTs, MemorySticks, MemorySlots;
    public List<DiskSpec> Disks = new();
    public string? GpuDriver;
    public double GpuMemoryGB;
    public double BatteryDesignWh, BatteryFullWh; // a laptop's battery: what it held new, what it holds now
    public int BatteryCycles;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref int length);
    [DllImport("kernel32.dll")]
    private static extern bool IsProcessorFeaturePresent(int feature);
    private const int RelationAll = 0xFFFF, RelationProcessorCore = 0, RelationCache = 2, RelationProcessorPackage = 3;
    private const int PF_VIRT_FIRMWARE_ENABLED = 21;

    /// <summary>Everything it can find; a part that can't be read (WMI off, an odd driver) is just left out.</summary>
    public static HardwareSpecs Read()
    {
        var specs = new HardwareSpecs { LogicalProcessors = Environment.ProcessorCount };
        Try(() => ReadProcessor(specs));
        Try(() => ReadMemory(specs));
        Try(() => ReadDisks(specs));
        Try(() => ReadGpu(specs));
        Try(() => ReadBattery(specs));
        return specs;
    }

    /// <summary>The battery's wear, from the driver's own figures in root\wmi (mWh); a desktop has none, and many batteries give no cycle count.</summary>
    private static void ReadBattery(HardwareSpecs specs)
    {
        static double Sum(string query, string field)
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", query);
            return searcher.Get().Cast<ManagementObject>().Sum(o => Convert.ToDouble(o[field] ?? 0));
        }
        specs.BatteryDesignWh = Sum("SELECT DesignedCapacity FROM BatteryStaticData", "DesignedCapacity") / 1000;
        if (specs.BatteryDesignWh <= 0) return;
        specs.BatteryFullWh = Sum("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity") / 1000;
        specs.BatteryCycles = (int)Sum("SELECT CycleCount FROM BatteryCycleCount", "CycleCount");
    }

    private static void Try(Action read)
    {
        try { read(); }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AppLog.Write($"Hardware details: {ex.Message}");
        }
    }

    /// <summary>
    /// Cores, P/E split and cache sizes from GetLogicalProcessorInformationEx. A hybrid CPU's performance cores carry
    /// the higher EfficiencyClass; Windows gives Intel's E and LP-E cores the same class (per Microsoft's notes), so it's P + E.
    /// </summary>
    private static void ReadProcessor(HardwareSpecs specs)
    {
        int length = 0;
        GetLogicalProcessorInformationEx(RelationAll, IntPtr.Zero, ref length);
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationAll, buffer, ref length)) throw new System.ComponentModel.Win32Exception();
            var classes = new List<byte>();
            for (int offset = 0; offset < length;)
            {
                IntPtr entry = buffer + offset;
                int relationship = Marshal.ReadInt32(entry);
                int size = Marshal.ReadInt32(entry, 4);
                switch (relationship)
                {
                    case RelationProcessorCore: classes.Add(Marshal.ReadByte(entry, 9)); break;
                    case RelationProcessorPackage: specs.Sockets++; break;
                    case RelationCache:
                        long bytes = (uint)Marshal.ReadInt32(entry, 12);
                        switch (Marshal.ReadByte(entry, 8))
                        {
                            case 1: specs.L1Bytes += bytes; break;
                            case 2: specs.L2Bytes += bytes; break;
                            case 3: specs.L3Bytes += bytes; break;
                        }
                        break;
                }
                offset += size;
            }
            specs.Cores = classes.Count;
            if (classes.Distinct().Count() > 1) specs.PerformanceCores = classes.Count(c => c == classes.Max());
        }
        finally { Marshal.FreeHGlobal(buffer); }
        specs.Virtualization = IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED);
    }

    private static void ReadMemory(HardwareSpecs specs)
    {
        using (var sticks = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, Speed, SMBIOSMemoryType, FormFactor FROM Win32_PhysicalMemory"))
            foreach (ManagementObject stick in sticks.Get())
            {
                specs.MemorySticks++;
                specs.MemoryGB += Convert.ToDouble(stick["Capacity"] ?? 0) / 1073741824.0;
                int speed = Convert.ToInt32(stick["ConfiguredClockSpeed"] ?? stick["Speed"] ?? 0);
                if (speed > specs.MemorySpeedMTs) specs.MemorySpeedMTs = speed;
                specs.MemoryType ??= Convert.ToInt32(stick["SMBIOSMemoryType"] ?? 0) switch
                {
                    24 => "DDR3", 26 => "DDR4", 29 => "LPDDR3", 30 => "LPDDR4", 34 => "DDR5", 35 => "LPDDR5", _ => null,
                };
                specs.MemoryFormFactor ??= Convert.ToInt32(stick["FormFactor"] ?? 0) switch { 8 => "DIMM", 12 => "SODIMM", _ => null };
            }
        using var arrays = new ManagementObjectSearcher("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray");
        foreach (ManagementObject array in arrays.Get()) specs.MemorySlots += Convert.ToInt32(array["MemoryDevices"] ?? 0);
    }

    private static void ReadDisks(HardwareSpecs specs)
    {
        using var disks = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, FriendlyName, MediaType, BusType, Size FROM MSFT_PhysicalDisk");
        foreach (ManagementObject disk in disks.Get())
        {
            if (!int.TryParse(disk["DeviceId"]?.ToString(), out int number)) continue;
            string media = Convert.ToInt32(disk["MediaType"] ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Disk" };
            string? bus = Convert.ToInt32(disk["BusType"] ?? 0) switch { 7 => "USB", 8 => "RAID", 11 => "SATA", 17 => "NVMe", 3 => "ATA", 10 => "SAS", 12 => "SD", _ => null };
            specs.Disks.Add(new DiskSpec(number, disk["FriendlyName"]?.ToString()?.Trim() ?? "", bus == null ? media : $"{media} ({bus})",
                Convert.ToDouble(disk["Size"] ?? 0) / 1e12));
        }
    }

    /// <summary>The first real graphics card's driver, and its memory from the driver's own registry entry (WMI's figure stops at 4 GB).</summary>
    private static void ReadGpu(HardwareSpecs specs)
    {
        using var cards = new ManagementObjectSearcher("SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController");
        foreach (ManagementObject card in cards.Get())
        {
            if (card["PNPDeviceID"]?.ToString()?.StartsWith("PCI", StringComparison.OrdinalIgnoreCase) != true) continue; // not a remote-desktop or virtual adapter
            specs.GpuDriver = card["DriverVersion"]?.ToString();
            using var classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var sub in classKey?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var key = classKey!.OpenSubKey(sub);
                if (key?.GetValue("DriverDesc") as string != card["Name"]?.ToString()) continue;
                if (key?.GetValue("HardwareInformation.qwMemorySize") is long bytes) specs.GpuMemoryGB = bytes / 1073741824.0;
                break;
            }
            return;
        }
    }

    public static string Bytes(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576.0:0.#} MB" : $"{bytes / 1024} KB";
}
