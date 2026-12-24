using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NexoraAI.Telemetry;

public sealed record HardwareSample(
    string GpuName, double VramUsedGb, double VramTotalGb,
    double RamUsedGb, double RamTotalGb,
    double CpuPercent, int LogicalProcessors);

/// <summary>Telemetría real del equipo mediante DXGI, GlobalMemoryStatusEx y contadores de rendimiento.</summary>
public sealed unsafe class HardwareMonitor : IDisposable
{
    private readonly PerformanceCounter? _cpu;
    private readonly GpuInfo? _gpu;
    private readonly PerformanceCounterCategory? _gpuMemoryCategory;

    public HardwareMonitor()
    {
        try
        {
            _cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
            _cpu.NextValue();
        }
        catch
        {
            try { _cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true); _cpu.NextValue(); }
            catch { _cpu = null; }
        }
        _gpu = QueryPrimaryGpu();
        try
        {
            if (PerformanceCounterCategory.Exists("GPU Adapter Memory"))
                _gpuMemoryCategory = new PerformanceCounterCategory("GPU Adapter Memory");
        }
        catch { _gpuMemoryCategory = null; }
    }

    public HardwareSample Sample()
    {
        var (ramUsed, ramTotal) = ReadMemory();
        var cpu = 0d;
        try { cpu = Math.Clamp(_cpu?.NextValue() ?? 0, 0, 100); } catch { }
        var vramUsed = 0d;
        if (_gpu is { } gpu)
        {
            vramUsed = ReadDedicatedUsage(gpu) ?? QueryProcessVram(gpu) ?? 0;
        }
        return new HardwareSample(
            _gpu?.Name ?? "GPU no detectada",
            vramUsed / (1024d * 1024 * 1024), (_gpu?.DedicatedBytes ?? 0) / (1024d * 1024 * 1024),
            ramUsed / (1024d * 1024 * 1024), ramTotal / (1024d * 1024 * 1024),
            cpu, Environment.ProcessorCount);
    }

    /// <summary>Uso global de VRAM dedicada del adaptador (contador "GPU Adapter Memory" filtrado por LUID).</summary>
    // Los contadores por instancia se reutilizan; la lista de instancias solo se relee cada ~30 s.
    private readonly List<PerformanceCounter> _gpuCounters = [];
    private int _samplesSinceRefresh = int.MaxValue;

    private double? ReadDedicatedUsage(GpuInfo gpu)
    {
        if (_gpuMemoryCategory is null) return null;
        try
        {
            if (_samplesSinceRefresh++ >= 15 || _gpuCounters.Count == 0)
            {
                _samplesSinceRefresh = 0;
                foreach (var old in _gpuCounters) old.Dispose();
                _gpuCounters.Clear();
                var luid = $"luid_0x{gpu.LuidHigh:X8}_0x{gpu.LuidLow:X8}";
                foreach (var instance in _gpuMemoryCategory.GetInstanceNames())
                    if (instance.StartsWith(luid, StringComparison.OrdinalIgnoreCase))
                        _gpuCounters.Add(new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", instance, readOnly: true));
            }
            if (_gpuCounters.Count == 0) return null;
            double total = 0;
            foreach (var counter in _gpuCounters) total += counter.RawValue;
            return total;
        }
        catch
        {
            _samplesSinceRefresh = int.MaxValue;
            return null;
        }
    }

    private static (double Used, double Total) ReadMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
        if (!GlobalMemoryStatusEx(ref status)) return (0, 0);
        return (status.TotalPhys - status.AvailPhys, status.TotalPhys);
    }

    // ---------------- DXGI (llamadas por vtable, compatibles con trimming/AOT) ----------------

    private sealed record GpuInfo(string Name, ulong DedicatedBytes, uint LuidLow, int LuidHigh, int AdapterIndex);

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");

    private static GpuInfo? QueryPrimaryGpu()
    {
        try
        {
            var iid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(&iid, out var factory) < 0 || factory == IntPtr.Zero) return null;
            try
            {
                GpuInfo? best = null;
                for (uint i = 0; i < 16; i++)
                {
                    IntPtr adapter;
                    // IDXGIFactory1::EnumAdapters1 = vtable slot 12
                    var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)factory)[12])(factory, i, &adapter);
                    if (hr < 0) break;
                    try
                    {
                        AdapterDesc1 desc;
                        // IDXGIAdapter1::GetDesc1 = vtable slot 10
                        if (((delegate* unmanaged[Stdcall]<IntPtr, AdapterDesc1*, int>)(*(void***)adapter)[10])(adapter, &desc) < 0) continue;
                        if ((desc.Flags & 2) != 0) continue; // DXGI_ADAPTER_FLAG_SOFTWARE
                        var name = new string(desc.Description).TrimEnd('\0').Trim();
                        var info = new GpuInfo(name, (ulong)desc.DedicatedVideoMemory, desc.LuidLow, desc.LuidHigh, (int)i);
                        if (best is null || info.DedicatedBytes > best.DedicatedBytes) best = info;
                    }
                    finally { Marshal.Release(adapter); }
                }
                return best;
            }
            finally { Marshal.Release(factory); }
        }
        catch { return null; }
    }

    /// <summary>Respaldo: IDXGIAdapter3::QueryVideoMemoryInfo (uso del proceso actual en el segmento local).</summary>
    private static double? QueryProcessVram(GpuInfo gpu)
    {
        try
        {
            var iid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(&iid, out var factory) < 0) return null;
            try
            {
                IntPtr adapter;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)factory)[12])(factory, (uint)gpu.AdapterIndex, &adapter) < 0) return null;
                try
                {
                    var adapterIid = IID_IDXGIAdapter3;
                    if (Marshal.QueryInterface(adapter, in adapterIid, out var adapter3) < 0) return null;
                    try
                    {
                        VideoMemoryInfo info;
                        // IDXGIAdapter3::QueryVideoMemoryInfo = vtable slot 14
                        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, int, VideoMemoryInfo*, int>)(*(void***)adapter3)[14])(adapter3, 0, 0, &info);
                        return hr < 0 ? null : info.CurrentUsage;
                    }
                    finally { Marshal.Release(adapter3); }
                }
                finally { Marshal.Release(adapter); }
            }
            finally { Marshal.Release(factory); }
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoMemoryInfo
    {
        public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(Guid* riid, out IntPtr factory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public void Dispose()
    {
        _cpu?.Dispose();
        foreach (var counter in _gpuCounters) counter.Dispose();
    }
}
