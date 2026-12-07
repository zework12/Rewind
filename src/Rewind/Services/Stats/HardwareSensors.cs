using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Rewind.Services.Stats;

/// <summary>Windows performance counters (PDH): GPU engines, CPU, video memory, package power. No admin rights needed.</summary>
internal sealed class PdhQuery : IDisposable
{
    private const uint FmtDouble = 0x200;
    private const uint FmtNoCap100 = 0x8000;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public IntPtr Name;
        public CounterValue Value;
    }

    private readonly IntPtr _query;

    public PdhQuery()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) _query = IntPtr.Zero;
    }

    /// <summary>Adds a counter (wildcards allowed); IntPtr.Zero when this machine has no such counter.</summary>
    public IntPtr Add(string path) =>
        _query != IntPtr.Zero && PdhAddEnglishCounter(_query, path, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;

    public void Collect()
    {
        if (_query != IntPtr.Zero) PdhCollectQueryData(_query);
    }

    public static double? Value(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return null;
        return PdhGetFormattedCounterValue(counter, FmtDouble | FmtNoCap100, out _, out var v) == 0 && v.Status <= 1 ? v.Value : null;
    }

    /// <summary>All instances of a wildcard counter as (instance name, value).</summary>
    public static List<(string Name, double Value)> Values(IntPtr counter)
    {
        var list = new List<(string, double)>();
        if (counter == IntPtr.Zero) return list;
        uint size = 0;
        var rc = PdhGetFormattedCounterArray(counter, FmtDouble | FmtNoCap100, ref size, out _, IntPtr.Zero);
        if (rc != 0x800007D2 || size == 0) return list; // PDH_MORE_DATA
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, FmtDouble | FmtNoCap100, ref size, out var count, buf) != 0) return list;
            var itemSize = Marshal.SizeOf<CounterItem>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buf + i * itemSize);
                if (item.Value.Status > 1) continue;
                list.Add((Marshal.PtrToStringUni(item.Name) ?? "", item.Value.Value));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return list;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
    }
}

/// <summary>NVIDIA GPU through NVML (ships with the driver). Every call is optional: missing values stay null.</summary>
internal sealed class NvidiaGpu : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryInfo { public ulong Total, Free, Used; }

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlShutdown();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization u);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int clock, out uint mhz);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo info);

    private readonly IntPtr _device;
    private readonly NvApiVoltage? _voltage;

    private NvidiaGpu(IntPtr device, string name)
    {
        _device = device;
        Name = name;
        _voltage = NvApiVoltage.TryCreate();
    }

    public string Name { get; }

    public static NvidiaGpu? TryCreate()
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            if (nvmlDeviceGetHandleByIndex_v2(0, out var dev) != 0)
            {
                nvmlShutdown();
                return null;
            }
            var sb = new StringBuilder(96);
            nvmlDeviceGetName(dev, sb, 96);
            return new NvidiaGpu(dev, sb.ToString());
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public double? Load => nvmlDeviceGetUtilizationRates(_device, out var u) == 0 ? u.Gpu : null;
    public double? Temperature => nvmlDeviceGetTemperature(_device, 0, out var t) == 0 ? t : null;
    public double? CoreClock => nvmlDeviceGetClockInfo(_device, 0, out var c) == 0 ? c : null;
    public double? MemoryClock => nvmlDeviceGetClockInfo(_device, 2, out var c) == 0 ? c : null;
    public double? PowerWatts => nvmlDeviceGetPowerUsage(_device, out var p) == 0 ? p / 1000.0 : null;
    public double? Fan => nvmlDeviceGetFanSpeed(_device, out var f) == 0 ? f : null;
    public double? MemoryUsedMb => nvmlDeviceGetMemoryInfo(_device, out var m) == 0 ? m.Used / 1048576.0 : null;
    public double? Voltage => _voltage?.Read();

    public void Dispose()
    {
        try { nvmlShutdown(); } catch { /* driver gone */ }
    }
}

/// <summary>Core voltage of the first NVIDIA GPU via NVAPI (not part of NVML). Best effort; null when unsupported.</summary>
internal sealed unsafe class NvApiVoltage
{
    private const uint IdInitialize = 0x0150E828;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdClientVoltRailsGetStatus = 0x465F9BCF;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface")] private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitializeFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnumGpusFn(IntPtr* handles, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int VoltFn(IntPtr gpu, ref VoltageStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct VoltageStatus
    {
        public uint Version;
        public uint Flags;
        public fixed uint Reserved1[8];
        public uint MicroVolts;
        public fixed uint Reserved2[8];
    }

    private readonly IntPtr _gpu;
    private readonly VoltFn _read;

    private NvApiVoltage(IntPtr gpu, VoltFn read)
    {
        _gpu = gpu;
        _read = read;
    }

    public static NvApiVoltage? TryCreate()
    {
        try
        {
            var init = QueryInterface(IdInitialize);
            var enumGpus = QueryInterface(IdEnumPhysicalGpus);
            var volt = QueryInterface(IdClientVoltRailsGetStatus);
            if (init == IntPtr.Zero || enumGpus == IntPtr.Zero || volt == IntPtr.Zero) return null;
            if (Marshal.GetDelegateForFunctionPointer<InitializeFn>(init)() != 0) return null;
            var handles = stackalloc IntPtr[64];
            if (Marshal.GetDelegateForFunctionPointer<EnumGpusFn>(enumGpus)(handles, out var count) != 0 || count < 1) return null;
            var reader = new NvApiVoltage(handles[0], Marshal.GetDelegateForFunctionPointer<VoltFn>(volt));
            return reader.Read() is null ? null : reader;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public double? Read()
    {
        var s = new VoltageStatus { Version = (uint)sizeof(VoltageStatus) | (1u << 16) };
        if (_read(_gpu, ref s) != 0) return null;
        var v = s.MicroVolts / 1_000_000.0;
        return v is > 0.2 and < 2 ? v : null;
    }
}

internal static class CpuInfo
{
    /// <summary>Nominal clock from the registry, used with "% Processor Performance" like Task Manager does.</summary>
    public static double BaseMhz { get; } = ReadBase();

    private static double ReadBase()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("~MHz") is int mhz ? mhz : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    /// <summary>Used and total physical memory in GB.</summary>
    public static (double Used, double Total)? Memory()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref s)) return null;
        const double gb = 1024.0 * 1024 * 1024;
        return ((s.TotalPhys - s.AvailPhys) / gb, s.TotalPhys / gb);
    }
}
