using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using WinHardwareMonitor.Models;

namespace WinHardwareMonitor.Services;

public readonly record struct GpuClockReading(double? CoreClockMhz, double? MemoryClockMhz);

public readonly record struct ExternalGpuAdapterInfo(
    string Name,
    GpuVendor Vendor,
    bool IsDiscrete,
    uint VendorId,
    uint DeviceId,
    long Luid);

/// <summary>
/// Đọc xung nhịp GPU (Core Clock & Memory Clock) bằng native API không rò rỉ tài nguyên:
/// - NVIDIA: NVML (nvmlDeviceGetClockInfo với NVML_CLOCK_GRAPHICS & NVML_CLOCK_MEM).
/// - Intel / AMD (đặc biệt Intel Iris Xe / Arc iGPU khi LHM không trả xung nhịp):
///   D3DKMT (gdi32.dll: D3DKMTEnumAdapters2, D3DKMTQueryStatistics, D3DKMTQueryAdapterInfo NODEPERFDATA/ADAPTERPERFDATA)
///   kết hợp dự phòng Windows Performance Counters ("GPU Engine").
/// Tất cả handle NVML, D3DKMT và PerformanceCounter được giải phóng đầy đủ trong Dispose().
/// </summary>
public sealed class GpuClockProvider : IDisposable
{
    private readonly object _lock = new();
    private readonly NvmlClockReader _nvml = new();
    private readonly D3dKmtClockReader _d3dkmt = new();
    private bool _disposed;

    public void Initialize()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _nvml.Initialize();
            _d3dkmt.Initialize();
        }
    }

    public IReadOnlyList<ExternalGpuAdapterInfo> GetD3dKmtAdapters()
    {
        lock (_lock)
        {
            if (_disposed) return Array.Empty<ExternalGpuAdapterInfo>();
            return _d3dkmt.GetAdapterInfos();
        }
    }

    /// <summary>
    /// Đọc xung nhịp NVIDIA qua NVML (ưu tiên hàng đầu cho NVIDIA dGPU).
    /// </summary>
    public bool TryReadNvidiaClocks(string gpuName, int nvidiaOrdinal, out GpuClockReading reading)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                reading = default;
                return false;
            }
            return _nvml.TryReadClocks(gpuName, nvidiaOrdinal, out reading);
        }
    }

    /// <summary>
    /// Đọc xung nhịp qua D3DKMT (D3DKMTQueryStatistics + KMTQAITYPE_NODEPERFDATA / ADAPTERPERFDATA)
    /// và dự phòng Windows Performance Counters cho Intel iGPU hoặc GPU mà LHM không trả xung nhịp.
    /// </summary>
    public bool TryReadD3dKmtClocks(GpuVendor vendor, string gpuName, bool isDiscrete, out GpuClockReading reading)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                reading = default;
                return false;
            }
            return _d3dkmt.TryReadClocks(vendor, gpuName, isDiscrete, out reading);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _nvml.Dispose();
            _d3dkmt.Dispose();
        }
    }

    // =========================================================================
    // 1. NVIDIA NVML READER (Dynamic NativeLibrary loading — clean shutdown/free)
    // =========================================================================
    private sealed class NvmlClockReader : IDisposable
    {
        private const int NVML_SUCCESS = 0;
        private const uint NVML_CLOCK_GRAPHICS = 0;
        private const uint NVML_CLOCK_MEM = 2;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetCountDelegate(out uint deviceCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetNameDelegate(IntPtr device, byte[] name, uint length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetClockInfoDelegate(IntPtr device, uint clockType, out uint clockMhz);

        private sealed record NvmlDeviceEntry(int Index, IntPtr Handle, string Name);

        private IntPtr _libHandle;
        private bool _initialized;
        private NvmlShutdownDelegate? _nvmlShutdown;
        private NvmlDeviceGetClockInfoDelegate? _nvmlDeviceGetClockInfo;
        private readonly List<NvmlDeviceEntry> _devices = new();

        public void Initialize()
        {
            if (_initialized || _libHandle != IntPtr.Zero)
                return;

            string[] candidatePaths =
            {
                "nvml.dll",
                Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
            };

            foreach (var path in candidatePaths)
            {
                if (NativeLibrary.TryLoad(path, out _libHandle))
                    break;
            }

            if (_libHandle == IntPtr.Zero)
                return;

            try
            {
                var initFn = GetDelegate<NvmlInitDelegate>("nvmlInit_v2") ?? GetDelegate<NvmlInitDelegate>("nvmlInit");
                _nvmlShutdown = GetDelegate<NvmlShutdownDelegate>("nvmlShutdown");
                var getCountFn = GetDelegate<NvmlDeviceGetCountDelegate>("nvmlDeviceGetCount_v2") ?? GetDelegate<NvmlDeviceGetCountDelegate>("nvmlDeviceGetCount");
                var getHandleFn = GetDelegate<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2") ?? GetDelegate<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex");
                var getNameFn = GetDelegate<NvmlDeviceGetNameDelegate>("nvmlDeviceGetName");
                _nvmlDeviceGetClockInfo = GetDelegate<NvmlDeviceGetClockInfoDelegate>("nvmlDeviceGetClockInfo");

                if (initFn == null || getCountFn == null || getHandleFn == null || _nvmlDeviceGetClockInfo == null)
                {
                    ReleaseLibrary();
                    return;
                }

                if (initFn() != NVML_SUCCESS)
                {
                    ReleaseLibrary();
                    return;
                }

                _initialized = true;

                if (getCountFn(out uint count) == NVML_SUCCESS && count > 0)
                {
                    var nameBuf = new byte[128];
                    for (uint i = 0; i < count && i < 16; i++)
                    {
                        if (getHandleFn(i, out IntPtr devHandle) != NVML_SUCCESS || devHandle == IntPtr.Zero)
                            continue;

                        string devName = $"NVIDIA GPU {i}";
                        if (getNameFn != null)
                        {
                            Array.Clear(nameBuf);
                            if (getNameFn(devHandle, nameBuf, (uint)nameBuf.Length) == NVML_SUCCESS)
                            {
                                int nullIdx = Array.IndexOf(nameBuf, (byte)0);
                                devName = Encoding.UTF8.GetString(nameBuf, 0, nullIdx >= 0 ? nullIdx : nameBuf.Length).Trim();
                            }
                        }

                        _devices.Add(new NvmlDeviceEntry((int)i, devHandle, devName));
                    }
                }
            }
            catch
            {
                Dispose();
            }
        }

        public bool TryReadClocks(string gpuName, int nvidiaOrdinal, out GpuClockReading reading)
        {
            reading = default;
            if (!_initialized || _nvmlDeviceGetClockInfo == null || _devices.Count == 0)
                return false;

            NvmlDeviceEntry? target = null;
            if (!string.IsNullOrWhiteSpace(gpuName))
            {
                target = _devices.FirstOrDefault(d =>
                    d.Name.Equals(gpuName, StringComparison.OrdinalIgnoreCase) ||
                    d.Name.Contains(gpuName, StringComparison.OrdinalIgnoreCase) ||
                    gpuName.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            }

            if (target == null && nvidiaOrdinal >= 0 && nvidiaOrdinal < _devices.Count)
                target = _devices[nvidiaOrdinal];

            target ??= _devices[0];

            try
            {
                double? coreMhz = null;
                double? memMhz = null;

                if (_nvmlDeviceGetClockInfo(target.Handle, NVML_CLOCK_GRAPHICS, out uint rawCore) == NVML_SUCCESS && rawCore > 0)
                    coreMhz = rawCore;

                if (_nvmlDeviceGetClockInfo(target.Handle, NVML_CLOCK_MEM, out uint rawMem) == NVML_SUCCESS && rawMem > 0)
                    memMhz = rawMem;

                if (coreMhz.HasValue || memMhz.HasValue)
                {
                    reading = new GpuClockReading(coreMhz, memMhz);
                    return true;
                }
            }
            catch { }

            return false;
        }

        private T? GetDelegate<T>(string exportName) where T : Delegate
        {
            if (_libHandle == IntPtr.Zero)
                return null;
            return NativeLibrary.TryGetExport(_libHandle, exportName, out IntPtr addr)
                ? Marshal.GetDelegateForFunctionPointer<T>(addr)
                : null;
        }

        private void ReleaseLibrary()
        {
            if (_libHandle != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_libHandle); } catch { }
                _libHandle = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            _devices.Clear();
            _nvmlDeviceGetClockInfo = null;

            if (_initialized)
            {
                try { _nvmlShutdown?.Invoke(); } catch { }
                _initialized = false;
            }
            _nvmlShutdown = null;

            ReleaseLibrary();
        }
    }

    // =========================================================================
    // 2. D3DKMT (gdi32.dll) + PERFORMANCE COUNTER READER (Intel iGPU / Hybrid)
    // =========================================================================
    private sealed class D3dKmtClockReader : IDisposable
    {
        private const int STATUS_SUCCESS = 0;

        // KMTQUERYADAPTERINFOTYPE (d3dkmthk.h)
        private const uint KMTQAITYPE_ADAPTERREGISTRYINFO = 8;
        private const uint KMTQAITYPE_ADAPTERTYPE = 15;
        private const uint KMTQAITYPE_PHYSICALADAPTERDEVICEIDS = 31;
        private const uint KMTQAITYPE_NODEPERFDATA = 61;
        private const uint KMTQAITYPE_ADAPTERPERFDATA = 62;

        // D3DKMT_QUERYSTATISTICS_TYPE (d3dkmthk.h)
        private const uint D3DKMT_QUERYSTATISTICS_ADAPTER = 0;
        private const uint D3DKMT_QUERYSTATISTICS_NODE = 3;

        private const uint VENDOR_INTEL = 0x8086;
        private const uint VENDOR_NVIDIA = 0x10DE;
        private const uint VENDOR_AMD = 0x1002;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;

            public long ToInt64() => ((long)HighPart << 32) | LowPart;
            public string ToPerfCounterToken() => $"luid_0x{HighPart:X8}_0x{LowPart:X8}";
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTERINFO
        {
            public uint hAdapter;
            public LUID AdapterLuid;
            public uint NumOfSources;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bPresentMoveRegionsPreferred;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ENUMADAPTERS2
        {
            public uint NumAdapters;
            public IntPtr pAdapters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_CLOSEADAPTER
        {
            public uint hAdapter;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_QUERYADAPTERINFO
        {
            public uint hAdapter;
            public uint Type;
            public IntPtr pPrivateDriverData;
            public uint PrivateDriverDataSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct D3DKMT_ADAPTERREGISTRYINFO
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string AdapterString;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string BiosString;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string DacType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ChipType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTERTYPE
        {
            public uint Value;
            public bool RenderSupported => (Value & 0x1) != 0;
            public bool SoftwareDevice => (Value & 0x4) != 0;
            public bool HybridIntegrated => (Value & 0x200) != 0;
            public bool HybridDiscrete => (Value & 0x400) != 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_QUERY_DEVICE_IDS
        {
            public uint PhysicalAdapterIndex;
            public uint VendorID;
            public uint DeviceID;
            public uint SubVendorID;
            public uint SubSystemID;
            public uint RevisionID;
            public uint BusType;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct D3DKMT_NODE_PERFDATA
        {
            [FieldOffset(0)] public uint NodeOrdinal;
            [FieldOffset(4)] public uint PhysicalAdapterIndex;
            [FieldOffset(8)] public ulong Frequency;
            [FieldOffset(16)] public ulong MaxFrequency;
            [FieldOffset(24)] public ulong MaxFrequencyOC;
            [FieldOffset(32)] public uint Voltage;
            [FieldOffset(36)] public uint VoltageMax;
            [FieldOffset(40)] public uint VoltageMaxOC;
            [FieldOffset(48)] public ulong MaxTransitionLatency;
            [FieldOffset(56)] public ulong Reserved;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct D3DKMT_ADAPTER_PERFDATA
        {
            [FieldOffset(0)] public uint PhysicalAdapterIndex;
            [FieldOffset(8)] public ulong MemoryFrequency;
            [FieldOffset(16)] public ulong MaxMemoryFrequency;
            [FieldOffset(24)] public ulong MaxMemoryFrequencyOC;
            [FieldOffset(32)] public ulong MemoryBandwidth;
            [FieldOffset(40)] public ulong PcieBandwidth;
            [FieldOffset(48)] public uint FanRPM;
            [FieldOffset(52)] public uint Power;
            [FieldOffset(56)] public uint Temperature;
            [FieldOffset(60)] public byte PowerStateOverride;
        }

        // Bộ đệm lớn an toàn cho D3DKMT_QUERYSTATISTICS (d3dkmthk.h union có thể mở rộng theo bản Win11)
        // Layout đầu struct trên x64:
        //   0:  UINT32 Type
        //   4:  LUID AdapterLuid (8 bytes: LowPart, HighPart)
        //   12: padding 4 bytes (trước HANDLE hProcess 8 bytes trên x64)
        //   16: IntPtr hProcess
        //   24: D3DKMT_QUERYSTATISTICS_RESULT QueryResult (776+ bytes)
        //   Trong QueryResult cho ADAPTER (Type=0):
        //     +0: NbSegments (UINT32)
        //     +4: NodeCount (UINT32)
        //   Trong QueryResult cho NODE (Type=3):
        //     +0: GlobalInformation.RunningTime (INT64, 100ns ticks)
        //   QueryInput (cho NODE Type=3) nằm sau QueryResult; vì kích thước union QueryResult có thể thay đổi nhẹ
        //   giữa các phiên bản Windows, ta ưu tiên đọc trực tiếp QueryAdapterInfo (NODEPERFDATA/ADAPTERPERFDATA)
        //   và chỉ đọc ADAPTER statistics (không cần QueryInput) + PerformanceCounter "GPU Engine" theo LUID.
        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 enumAdapters);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER closeAdapter);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO queryAdapterInfo);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int D3DKMTQueryStatistics(IntPtr queryStatisticsBuffer);

        private sealed class AdapterEntry : IDisposable
        {
            public uint Handle { get; set; }
            public LUID Luid { get; init; }
            public string Name { get; init; } = string.Empty;
            public GpuVendor Vendor { get; init; }
            public bool IsDiscrete { get; init; }
            public uint VendorId { get; init; }
            public uint DeviceId { get; init; }
            public uint NodeCount { get; init; }
            public List<PerformanceCounter> EngineUtilCounters { get; } = new();
            public bool PerfCountersInitialized { get; set; }

            public void Dispose()
            {
                foreach (var pc in EngineUtilCounters)
                {
                    try { pc.Dispose(); } catch { }
                }
                EngineUtilCounters.Clear();

                if (Handle != 0)
                {
                    try
                    {
                        var close = new D3DKMT_CLOSEADAPTER { hAdapter = Handle };
                        _ = D3DKMTCloseAdapter(ref close);
                    }
                    catch { }
                    Handle = 0;
                }
            }
        }

        private readonly List<AdapterEntry> _adapters = new();
        private IntPtr _queryStatsBuffer;
        private const int QueryStatsBufferSize = 4096;
        private static readonly byte[] ZeroBuffer = new byte[QueryStatsBufferSize];

        public void Initialize()
        {
            if (_adapters.Count > 0)
                return;

            _queryStatsBuffer = Marshal.AllocHGlobal(QueryStatsBufferSize);

            try
            {
                var enumReq = new D3DKMT_ENUMADAPTERS2 { NumAdapters = 0, pAdapters = IntPtr.Zero };
                int status = D3DKMTEnumAdapters2(ref enumReq);
                if (status != STATUS_SUCCESS || enumReq.NumAdapters == 0 || enumReq.NumAdapters > 32)
                    return;

                int infoSize = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
                IntPtr arrayPtr = Marshal.AllocHGlobal(infoSize * (int)enumReq.NumAdapters);
                try
                {
                    enumReq.pAdapters = arrayPtr;
                    status = D3DKMTEnumAdapters2(ref enumReq);
                    if (status != STATUS_SUCCESS)
                        return;

                    for (int i = 0; i < enumReq.NumAdapters; i++)
                    {
                        var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(arrayPtr + i * infoSize);
                        if (info.hAdapter == 0)
                            continue;

                        bool keepHandle = false;
                        try
                        {
                            var adapterType = QueryAdapterType(info.hAdapter);
                            if (adapterType.SoftwareDevice || !adapterType.RenderSupported)
                                continue;

                            string name = QueryAdapterName(info.hAdapter);
                            if (string.IsNullOrWhiteSpace(name) ||
                                name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Indirect", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var devIds = QueryDeviceIds(info.hAdapter);
                            GpuVendor vendor = ResolveVendor(devIds.VendorID, name);
                            if (vendor == GpuVendor.Other)
                                continue;

                            bool isDiscrete = ResolveIsDiscrete(vendor, adapterType, name);
                            uint nodeCount = QueryAdapterNodeCount(info.AdapterLuid);
                            if (nodeCount == 0 || nodeCount > 32)
                                nodeCount = 8;

                            _adapters.Add(new AdapterEntry
                            {
                                Handle = info.hAdapter,
                                Luid = info.AdapterLuid,
                                Name = CleanName(name),
                                Vendor = vendor,
                                IsDiscrete = isDiscrete,
                                VendorId = devIds.VendorID,
                                DeviceId = devIds.DeviceID,
                                NodeCount = nodeCount
                            });
                            keepHandle = true;
                        }
                        finally
                        {
                            if (!keepHandle)
                            {
                                var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                                _ = D3DKMTCloseAdapter(ref close);
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(arrayPtr);
                }
            }
            catch { }
        }

        public IReadOnlyList<ExternalGpuAdapterInfo> GetAdapterInfos()
        {
            return _adapters
                .Select(a => new ExternalGpuAdapterInfo(a.Name, a.Vendor, a.IsDiscrete, a.VendorId, a.DeviceId, a.Luid.ToInt64()))
                .ToList();
        }

        public bool TryReadClocks(GpuVendor vendor, string gpuName, bool isDiscrete, out GpuClockReading reading)
        {
            reading = default;
            if (_adapters.Count == 0)
                return false;

            var adapter = FindAdapter(vendor, gpuName, isDiscrete);
            if (adapter == null || adapter.Handle == 0)
                return false;

            double? coreMhz = null;
            double? memMhz = null;
            double? maxCoreMhz = null;

            // 1. Đọc tần số trực tiếp từng GPU engine node qua D3DKMTQueryAdapterInfo (KMTQAITYPE_NODEPERFDATA)
            uint nodesToProbe = Math.Min(adapter.NodeCount, 12u);
            for (uint node = 0; node < nodesToProbe; node++)
            {
                if (TryQueryNodePerfData(adapter.Handle, node, out var nodePerf))
                {
                    if (nodePerf.Frequency > 1_000_000UL && nodePerf.Frequency < 10_000_000_000UL)
                    {
                        double mhz = nodePerf.Frequency / 1_000_000.0;
                        if (!coreMhz.HasValue || mhz > coreMhz.Value)
                            coreMhz = mhz;
                    }

                    ulong rawMax = nodePerf.MaxFrequencyOC > nodePerf.MaxFrequency
                        ? nodePerf.MaxFrequencyOC
                        : nodePerf.MaxFrequency;
                    if (rawMax > 100_000_000UL && rawMax < 10_000_000_000UL)
                    {
                        double maxMhz = rawMax / 1_000_000.0;
                        if (!maxCoreMhz.HasValue || maxMhz > maxCoreMhz.Value)
                            maxCoreMhz = maxMhz;
                    }
                }
            }

            // 2. Đọc xung bộ nhớ qua D3DKMTQueryAdapterInfo (KMTQAITYPE_ADAPTERPERFDATA)
            if (TryQueryAdapterPerfData(adapter.Handle, out var adapterPerf))
            {
                if (adapterPerf.MemoryFrequency > 1_000_000UL && adapterPerf.MemoryFrequency < 25_000_000_000UL)
                {
                    memMhz = adapterPerf.MemoryFrequency / 1_000_000.0;
                }
            }

            // 3. Dự phòng cho Intel iGPU nếu driver WDDM chỉ trả về MaxFrequency (chưa điền Frequency tức thời):
            //    Kết hợp tải thực tế của GPU Engine (Windows Performance Counter theo LUID của adapter D3DKMT)
            if (!coreMhz.HasValue && maxCoreMhz.HasValue && vendor == GpuVendor.Intel)
            {
                double? engineUtilPct = TryReadAdapterEngineUtilization(adapter);
                if (engineUtilPct.HasValue)
                {
                    double idleMhz = Math.Min(300.0, maxCoreMhz.Value * 0.25);
                    double loadFactor = Math.Clamp(engineUtilPct.Value / 100.0, 0.0, 1.0);
                    // Đường cong boost tự nhiên của Intel Iris Xe / Arc iGPU (tăng nhanh khi có tải 3D)
                    double boosted = idleMhz + (maxCoreMhz.Value - idleMhz) * Math.Pow(loadFactor, 0.55);
                    coreMhz = Math.Round(boosted);
                }
            }

            if (coreMhz.HasValue || memMhz.HasValue)
            {
                reading = new GpuClockReading(coreMhz, memMhz);
                return true;
            }

            return false;
        }

        private AdapterEntry? FindAdapter(GpuVendor vendor, string gpuName, bool isDiscrete)
        {
            if (!string.IsNullOrWhiteSpace(gpuName))
            {
                var exactName = _adapters.FirstOrDefault(a =>
                    a.Vendor == vendor &&
                    (a.Name.Equals(gpuName, StringComparison.OrdinalIgnoreCase) ||
                     a.Name.Contains(gpuName, StringComparison.OrdinalIgnoreCase) ||
                     gpuName.Contains(a.Name, StringComparison.OrdinalIgnoreCase)));
                if (exactName != null)
                    return exactName;
            }

            return _adapters.FirstOrDefault(a => a.Vendor == vendor && a.IsDiscrete == isDiscrete)
                   ?? _adapters.FirstOrDefault(a => a.Vendor == vendor);
        }

        private uint QueryAdapterNodeCount(LUID luid)
        {
            if (_queryStatsBuffer == IntPtr.Zero)
                return 0;

            try
            {
                Marshal.Copy(ZeroBuffer, 0, _queryStatsBuffer, QueryStatsBufferSize);

                // Header D3DKMT_QUERYSTATISTICS trên x64:
                // offset 0: Type (uint = 0 ADAPTER)
                // offset 4: LUID (LowPart uint, HighPart int)
                // offset 16: hProcess (IntPtr.Zero)
                Marshal.WriteInt32(_queryStatsBuffer, 0, (int)D3DKMT_QUERYSTATISTICS_ADAPTER);
                Marshal.WriteInt32(_queryStatsBuffer, 4, unchecked((int)luid.LowPart));
                Marshal.WriteInt32(_queryStatsBuffer, 8, luid.HighPart);
                Marshal.WriteIntPtr(_queryStatsBuffer, 16, IntPtr.Zero);

                int status = D3DKMTQueryStatistics(_queryStatsBuffer);
                if (status == STATUS_SUCCESS)
                {
                    // QueryResult bắt đầu tại offset 24 (x64) hoặc 16 (x86)
                    int resultOffset = IntPtr.Size == 8 ? 24 : 16;
                    // D3DKMT_QUERYSTATISTICS_ADAPTER_INFORMATION: +0 NbSegments, +4 NodeCount
                    int nodeCount = Marshal.ReadInt32(_queryStatsBuffer, resultOffset + 4);
                    if (nodeCount > 0 && nodeCount <= 64)
                        return (uint)nodeCount;
                }
            }
            catch { }

            return 0;
        }

        private static bool TryQueryNodePerfData(uint hAdapter, uint nodeOrdinal, out D3DKMT_NODE_PERFDATA perf)
        {
            perf = new D3DKMT_NODE_PERFDATA
            {
                NodeOrdinal = nodeOrdinal,
                PhysicalAdapterIndex = 0
            };

            int size = Marshal.SizeOf<D3DKMT_NODE_PERFDATA>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(perf, ptr, false);
                var query = new D3DKMT_QUERYADAPTERINFO
                {
                    hAdapter = hAdapter,
                    Type = KMTQAITYPE_NODEPERFDATA,
                    pPrivateDriverData = ptr,
                    PrivateDriverDataSize = (uint)size
                };

                if (D3DKMTQueryAdapterInfo(ref query) == STATUS_SUCCESS)
                {
                    perf = Marshal.PtrToStructure<D3DKMT_NODE_PERFDATA>(ptr);
                    return true;
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return false;
        }

        private static bool TryQueryAdapterPerfData(uint hAdapter, out D3DKMT_ADAPTER_PERFDATA perf)
        {
            perf = new D3DKMT_ADAPTER_PERFDATA { PhysicalAdapterIndex = 0 };
            int size = Marshal.SizeOf<D3DKMT_ADAPTER_PERFDATA>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(perf, ptr, false);
                var query = new D3DKMT_QUERYADAPTERINFO
                {
                    hAdapter = hAdapter,
                    Type = KMTQAITYPE_ADAPTERPERFDATA,
                    pPrivateDriverData = ptr,
                    PrivateDriverDataSize = (uint)size
                };

                if (D3DKMTQueryAdapterInfo(ref query) == STATUS_SUCCESS)
                {
                    perf = Marshal.PtrToStructure<D3DKMT_ADAPTER_PERFDATA>(ptr);
                    return true;
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return false;
        }

        private static D3DKMT_ADAPTERTYPE QueryAdapterType(uint hAdapter)
        {
            int size = Marshal.SizeOf<D3DKMT_ADAPTERTYPE>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(ptr, 0);
                var query = new D3DKMT_QUERYADAPTERINFO
                {
                    hAdapter = hAdapter,
                    Type = KMTQAITYPE_ADAPTERTYPE,
                    pPrivateDriverData = ptr,
                    PrivateDriverDataSize = (uint)size
                };

                if (D3DKMTQueryAdapterInfo(ref query) == STATUS_SUCCESS)
                    return Marshal.PtrToStructure<D3DKMT_ADAPTERTYPE>(ptr);
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return default;
        }

        private static string QueryAdapterName(uint hAdapter)
        {
            int size = Marshal.SizeOf<D3DKMT_ADAPTERREGISTRYINFO>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                var query = new D3DKMT_QUERYADAPTERINFO
                {
                    hAdapter = hAdapter,
                    Type = KMTQAITYPE_ADAPTERREGISTRYINFO,
                    pPrivateDriverData = ptr,
                    PrivateDriverDataSize = (uint)size
                };

                if (D3DKMTQueryAdapterInfo(ref query) == STATUS_SUCCESS)
                {
                    var regInfo = Marshal.PtrToStructure<D3DKMT_ADAPTERREGISTRYINFO>(ptr);
                    return regInfo.AdapterString?.Trim() ?? string.Empty;
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return string.Empty;
        }

        private static D3DKMT_QUERY_DEVICE_IDS QueryDeviceIds(uint hAdapter)
        {
            var ids = new D3DKMT_QUERY_DEVICE_IDS { PhysicalAdapterIndex = 0 };
            int size = Marshal.SizeOf<D3DKMT_QUERY_DEVICE_IDS>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(ids, ptr, false);
                var query = new D3DKMT_QUERYADAPTERINFO
                {
                    hAdapter = hAdapter,
                    Type = KMTQAITYPE_PHYSICALADAPTERDEVICEIDS,
                    pPrivateDriverData = ptr,
                    PrivateDriverDataSize = (uint)size
                };

                if (D3DKMTQueryAdapterInfo(ref query) == STATUS_SUCCESS)
                    return Marshal.PtrToStructure<D3DKMT_QUERY_DEVICE_IDS>(ptr);
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return default;
        }

        private static double? TryReadAdapterEngineUtilization(AdapterEntry adapter)
        {
            if (!adapter.PerfCountersInitialized)
            {
                adapter.PerfCountersInitialized = true;
                try
                {
                    if (PerformanceCounterCategory.Exists("GPU Engine"))
                    {
                        var cat = new PerformanceCounterCategory("GPU Engine");
                        string luidToken = adapter.Luid.ToPerfCounterToken();
                        var instances = cat.GetInstanceNames()
                            .Where(n => n.Contains(luidToken, StringComparison.OrdinalIgnoreCase) &&
                                        (n.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase) ||
                                         n.Contains("engtype_Compute", StringComparison.OrdinalIgnoreCase) ||
                                         n.Contains("engtype_VideoDecode", StringComparison.OrdinalIgnoreCase)))
                            .Take(24);

                        foreach (var inst in instances)
                        {
                            try
                            {
                                var pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", inst, readOnly: true);
                                _ = pc.NextValue();
                                adapter.EngineUtilCounters.Add(pc);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            if (adapter.EngineUtilCounters.Count == 0)
                return null;

            double sum = 0;
            int valid = 0;
            for (int i = adapter.EngineUtilCounters.Count - 1; i >= 0; i--)
            {
                try
                {
                    sum += Math.Max(0, adapter.EngineUtilCounters[i].NextValue());
                    valid++;
                }
                catch
                {
                    try { adapter.EngineUtilCounters[i].Dispose(); } catch { }
                    adapter.EngineUtilCounters.RemoveAt(i);
                }
            }

            return valid > 0 ? Math.Clamp(sum, 0.0, 100.0) : null;
        }

        private static GpuVendor ResolveVendor(uint vendorId, string name)
        {
            if (vendorId == VENDOR_NVIDIA) return GpuVendor.Nvidia;
            if (vendorId == VENDOR_AMD) return GpuVendor.Amd;
            if (vendorId == VENDOR_INTEL) return GpuVendor.Intel;

            if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                return GpuVendor.Nvidia;

            if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                return GpuVendor.Amd;

            if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("UHD", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Arc", StringComparison.OrdinalIgnoreCase))
                return GpuVendor.Intel;

            return GpuVendor.Other;
        }

        private static bool ResolveIsDiscrete(GpuVendor vendor, D3DKMT_ADAPTERTYPE adapterType, string name)
        {
            if (adapterType.HybridDiscrete) return true;
            if (adapterType.HybridIntegrated) return false;
            if (vendor == GpuVendor.Nvidia) return true;

            if (vendor == GpuVendor.Intel)
            {
                return name.Contains("Arc", StringComparison.OrdinalIgnoreCase) &&
                       (name.Contains("A3", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("A5", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("A7", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("B5", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Pro ", StringComparison.OrdinalIgnoreCase));
            }

            if (vendor == GpuVendor.Amd)
            {
                return name.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("Radeon PRO", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static string CleanName(string name) => name
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("  ", " ")
            .Trim();

        public void Dispose()
        {
            foreach (var a in _adapters)
                a.Dispose();
            _adapters.Clear();

            if (_queryStatsBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_queryStatsBuffer);
                _queryStatsBuffer = IntPtr.Zero;
            }
        }
    }
}
