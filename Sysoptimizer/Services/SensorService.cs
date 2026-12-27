using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace Sysoptimizer.Services;

/// <param name="Fans">Each fan that is spinning, by name: the board's headers ("Fan 2") and the graphics card's ("GPU").</param>
/// <param name="BatteryWatts">How fast the battery charges or drains, when the laptop reports it.</param>
/// <param name="CpuLimitC">Where the CPU slows itself down, as it reports it; NaN when it doesn't.</param>
/// <param name="CpuHeatFlag">An Intel CPU says heat is slowing it now.</param>
public sealed record SensorReading(double CpuC, double GpuC, double CpuWatts, double GpuWatts, List<(string Name, double Rpm)> Fans, double BatteryWatts, string? GpuName,
    double CpuLimitC, bool CpuHeatFlag);

/// <summary>
/// Temperatures, power draw and fan speeds via LibreHardwareMonitor. GPU readings come from the vendor
/// library (no driver); the CPU's and the motherboard's (fans) need the PawnIO kernel driver — without it
/// they read NaN / no fans.
/// Not thread-safe: ResourceMonitor calls Read() from one sampling task at a time.
/// </summary>
public sealed class SensorService : IDisposable
{
    private static readonly string[] CpuPreference = { "Core (Tctl/Tdie)", "CPU Package", "Core (Tdie)", "Core Average" };
    private static readonly string[] GpuPreference = { "GPU Core", "GPU Hot Spot" };
    private static readonly string[] CpuPowerPreference = { "Package", "CPU Package" };
    private static readonly string[] GpuPowerPreference = { "GPU Package", "GPU Power", "GPU Core" };

    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMotherboardEnabled = true, IsBatteryEnabled = true };

    private readonly IntelMsr? _intel;
    private double _cpuLimit = double.NaN;
    private bool _amdAsked;

    public SensorService()
    {
        _computer.Open();
        if (_computer.Hardware.Any(h => h.Identifier.ToString().StartsWith("/intelcpu"))) _intel = new IntelMsr();
    }

    /// <summary>IA32_TEMPERATURE_TARGET: the temperature the CPU slows down at (bits 16-23), less the offset the board set (24-29).</summary>
    internal static double IntelLimit(ulong target) => (target >> 16 & 0xFF) is > 0 and var max ? max - (target >> 24 & 0x3F) : double.NaN;

    /// <summary>The limit and whether heat slows the CPU now. Without PawnIO neither is known.</summary>
    private (double Limit, bool Flag) ReadCpuLimit(double cpuC)
    {
        if (_intel != null)
        {
            if (double.IsNaN(_cpuLimit) && _intel.ReadMsr(0x1A2, out ulong target)) _cpuLimit = IntelLimit(target);
            return (_cpuLimit, _intel.ReadMsr(0x1B1 /* IA32_PACKAGE_THERM_STATUS */, out ulong status) && (status & 1) != 0);
        }
        if (!_amdAsked && !double.IsNaN(cpuC) && _computer.Hardware.Any(h => h.Identifier.ToString().StartsWith("/amdcpu")))
        {
            _amdAsked = true;
            // A limit that can't be read is only a missing line on the Stress test page; the temperatures must go on.
            try { _cpuLimit = AmdLimit(cpuC); } catch (Exception) { }
        }
        return (_cpuLimit, false);
    }

    /// <summary>
    /// From the table the Ryzen's own controller keeps (limit, value pairs: PPT, TDC, THM). Its layout changes between
    /// generations: only the desktop Ryzen 3000 and 5000 ones are read, and only when the temperature beside the limit is the CPU's.
    /// </summary>
    private static double AmdLimit(double cpuC)
    {
        using var pci = new Mutex(false, @"Global\Access_PCI"); // shared by every monitoring program: one at a time on this bus
        try { if (!pci.WaitOne(500)) return double.NaN; }
        catch (AbandonedMutexException) { } // its holder died; it is ours now
        var smu = new RyzenSmu();
        try
        {
            smu.ResolvePmTable(out uint version, out _);
            if (version >> 16 is not (0x24 or 0x38)) return double.NaN;
            smu.UpdatePmTable();
            long pair = smu.ReadPmTable(3)[2];
            float limit = BitConverter.Int32BitsToSingle((int)pair), value = BitConverter.Int32BitsToSingle((int)(pair >> 32));
            return limit is >= 60 and <= 115 && Math.Abs(value - cpuC) < 10 ? limit : double.NaN;
        }
        finally
        {
            smu.Close();
            pci.ReleaseMutex();
        }
    }

    public SensorReading Read()
    {
        double cpu = double.NaN, gpu = double.NaN, cpuW = double.NaN, gpuW = double.NaN, batteryW = double.NaN;
        string? gpuName = null;
        var fans = new List<(string, double)>();
        foreach (var hardware in _computer.Hardware)
        {
            if (GpuWatch.Lost(hardware.Identifier)) continue;
            hardware.ReadNow();
            switch (hardware.HardwareType)
            {
                case HardwareType.Cpu when double.IsNaN(cpu):
                    cpu = Pick(hardware, SensorType.Temperature, CpuPreference);
                    cpuW = Pick(hardware, SensorType.Power, CpuPowerPreference);
                    break;
                case HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel when double.IsNaN(gpu):
                    // first GPU wins — the discrete card is listed before an iGPU
                    gpuName = hardware.Name;
                    gpu = Pick(hardware, SensorType.Temperature, GpuPreference);
                    gpuW = Pick(hardware, SensorType.Power, GpuPowerPreference);
                    fans.AddRange(Spinning(hardware).Select(f => (hardware.Sensors.Count(s => s.SensorType == SensorType.Fan) > 1 ? $"GPU {f.Name}" : "GPU", f.Rpm)));
                    break;
                case HardwareType.Motherboard:
                    // The fan headers live on the board's Super I/O chip, a sub-device.
                    foreach (var chip in hardware.SubHardware)
                    {
                        chip.ReadNow();
                        fans.AddRange(Spinning(chip).Select(f => (f.Name.Replace("#", "").Replace("  ", " "), f.Rpm)));
                    }
                    break;
                case HardwareType.Battery:
                    batteryW = hardware.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power && s.Value is > 0)?.Value ?? double.NaN;
                    break;
            }
        }
        var (limit, flag) = ReadCpuLimit(cpu);
        return new SensorReading(cpu, gpu, cpuW, gpuW, fans, batteryW, gpuName, limit, flag);
    }

    /// <summary>Fans turning now; a header with nothing plugged in reads 0 and isn't a fan worth listing.</summary>
    private static IEnumerable<(string Name, double Rpm)> Spinning(IHardware hardware) =>
        hardware.Sensors.Where(s => s.SensorType == SensorType.Fan && s.Value is > 0).Select(s => (s.Name, (double)s.Value!.Value));

    private static double Pick(IHardware hardware, SensorType type, string[] preference)
    {
        var sensors = hardware.Sensors.Where(s => s.SensorType == type && s.Value is > 0).ToList();
        foreach (var name in preference)
        {
            var match = sensors.FirstOrDefault(s => s.Name == name);
            if (match != null) return match.Value!.Value;
        }
        // Any temperature beats none; for power, only the named totals (a single core's figure isn't the CPU's).
        return type == SensorType.Temperature && sensors.Count > 0 ? sensors[0].Value!.Value : double.NaN;
    }

    public void Dispose() { _intel?.Close(); if (!GpuWatch.Gone) _computer.Close(); } // closing calls the graphics driver's library too
}
