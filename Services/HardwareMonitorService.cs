using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using WinHardwareMonitor.Models;
using Wpf.Ui.Controls;

namespace WinHardwareMonitor.Services;

public sealed class HardwareSensorSnapshot
{
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, double?> RawClocksMhz { get; init; } = new Dictionary<string, double?>();
}

public sealed class HardwareMonitorService : IDisposable
{
    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                sub.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }

    private sealed class GpuDescriptor
    {
        public int Index { get; init; }
        public int NvidiaOrdinal { get; init; } = -1;
        public IHardware? Hardware { get; init; }
        public GpuVendor Vendor { get; init; }
        public bool IsDiscrete { get; init; }
        public string ShortName { get; init; } = string.Empty;
        public string ShortPrefix { get; init; } = string.Empty;
        public string GroupTitle { get; init; } = string.Empty;
    }

    private sealed class PhysicalDiskDescriptor : IDisposable
    {
        public int DiskIndex { get; init; }
        public string ModelName { get; init; } = string.Empty;
        public bool HasRealModelName { get; init; }
        public string DriveLetters { get; init; } = string.Empty;
        public IHardware? LhmHardware { get; set; }
        public PerformanceCounter? ReadCounter { get; set; }
        public PerformanceCounter? WriteCounter { get; set; }

        public string GetLocalizedModelName() => HasRealModelName
            ? ModelName
            : LocalizationService.Instance.Format("DiskPhysicalFallback", DiskIndex);

        public string GetLocalizedShortTag() => BuildLocalizedDiskTag(DiskIndex, DriveLetters);

        public void Dispose()
        {
            try { ReadCounter?.Dispose(); } catch { }
            try { WriteCounter?.Dispose(); } catch { }
            ReadCounter = null;
            WriteCounter = null;
        }
    }

    private readonly UpdateVisitor _visitor = new();
    private readonly GpuClockProvider _gpuClockProvider = new();
    private readonly object _activeLock = new();
    private HashSet<string> _activeMetricIds = new(StringComparer.OrdinalIgnoreCase);

    private Computer? _computer;
    private readonly List<GpuDescriptor> _gpus = new();
    private readonly List<DetectedGpuInfo> _detectedGpus = new();
    private readonly List<PhysicalDiskDescriptor> _disks = new();
    private readonly List<MetricItem> _discoveredMetrics = new();

    private PerformanceCounter? _totalDiskReadCounter;
    private PerformanceCounter? _totalDiskWriteCounter;
    private PerformanceCounter? _cpuPerfPerformanceCounter;
    private PerformanceCounter? _cpuUtilityCounter;
    private double _cpuBaseClockMhz;

    private CancellationTokenSource? _cts;
    private Task? _pollingTask;

    // Fallback network speed measurement via .NET NetworkInterface
    private long _lastNetRxBytes;
    private long _lastNetTxBytes;
    private long _lastNetTimestamp;

    public IReadOnlyList<MetricItem> DiscoveredMetrics => _discoveredMetrics;
    public IReadOnlyList<DetectedGpuInfo> DetectedGpus => _detectedGpus;
    public IReadOnlyList<string> DefaultMetricIds { get; private set; } = Array.Empty<string>();
    public bool IsInitialized { get; private set; }
    public string? InitError { get; private set; }

    public event Action<HardwareSensorSnapshot>? SnapshotReady;
    public event Action<IReadOnlyList<GpuRuntimeActivity>>? GpuActivityUpdated;

    public void SetActiveMetricIds(IEnumerable<string> activeMetricIds)
    {
        var next = new HashSet<string>(
            activeMetricIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        lock (_activeLock)
        {
            _activeMetricIds = next;
        }
    }

    public void Initialize()
    {
        if (IsInitialized)
            return;

        try
        {
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = true,
                IsNetworkEnabled = true,
                IsStorageEnabled = true,
                IsMotherboardEnabled = false,
                IsControllerEnabled = false,
                IsBatteryEnabled = false,
                IsPsuEnabled = false
            };

            _computer.Open();
            _computer.Accept(_visitor);
        }
        catch (Exception ex)
        {
            InitError = ex.Message;
        }

        _gpuClockProvider.Initialize();
        _cpuBaseClockMhz = QueryCpuBaseClockMhz();
        _cpuPerfPerformanceCounter = TryCreateCounter("Processor Information", "% Processor Performance", "_Total");
        _cpuUtilityCounter = TryCreateCounter("Processor Information", "% Processor Utility", "_Total")
                             ?? TryCreateCounter("Processor", "% Processor Time", "_Total");

        SampleFallbackNetworkTotals(out _lastNetRxBytes, out _lastNetTxBytes);
        _lastNetTimestamp = Stopwatch.GetTimestamp();

        BuildMetricCatalog();
        IsInitialized = true;
    }

    public void Start()
    {
        if (!IsInitialized)
            Initialize();

        if (_pollingTask != null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _pollingTask = Task.Run(async () =>
        {
            PushSnapshotSafe();

            // Chu kỳ cập nhật 750ms (trong khoảng tối ưu 500ms–1000ms), chỉ gọi hardware.Update() cho thành phần đang bật trên OSD
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(750));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    PushSnapshotSafe();
                }
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown
            }
        }, token);
    }

    private void PushSnapshotSafe()
    {
        try
        {
            var snapshot = ReadSnapshot();
            SnapshotReady?.Invoke(snapshot);
        }
        catch
        {
            // Avoid crashing background thread on transient sensor errors
        }
    }

    private void BuildMetricCatalog()
    {
        _discoveredMetrics.Clear();
        _gpus.Clear();
        _detectedGpus.Clear();
        DisposeDiskCounters();
        _disks.Clear();

        var hardwareList = _computer?.Hardware ?? new List<IHardware>();

        // 1. CPU
        var cpuHw = hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        string rawCpuName = CleanHardwareName(cpuHw?.Name, string.Empty);
        Func<string> cpuGroupTitle = () => LocalizationService.Instance["GrpCpu"];
        Func<string> cpuGroupSub = () => string.IsNullOrWhiteSpace(rawCpuName)
            ? LocalizationService.Instance["GrpCpuFallbackSub"]
            : rawCpuName;

        _discoveredMetrics.Add(new MetricItem
        {
            Id = "cpu_load",
            Category = MetricCategory.Cpu,
            GroupKey = "cpu",
            GroupTitleProvider = cpuGroupTitle,
            GroupSubtitleProvider = cpuGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_CpuLoad_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_CpuLoad_Short"],
            DefaultSymbol = SymbolRegular.DeveloperBoard24,
            DescriptionProvider = () => LocalizationService.Instance["M_CpuLoad_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "cpu_temp",
            Category = MetricCategory.Cpu,
            GroupKey = "cpu",
            GroupTitleProvider = cpuGroupTitle,
            GroupSubtitleProvider = cpuGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_CpuTemp_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_CpuTemp_Short"],
            DefaultSymbol = SymbolRegular.Temperature24,
            DescriptionProvider = () => LocalizationService.Instance["M_CpuTemp_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "cpu_clock",
            Category = MetricCategory.Cpu,
            GroupKey = "cpu",
            GroupTitleProvider = cpuGroupTitle,
            GroupSubtitleProvider = cpuGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_CpuClock_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_CpuClock_Short"],
            DefaultSymbol = SymbolRegular.TopSpeed24,
            DescriptionProvider = () => LocalizationService.Instance["M_CpuClock_Desc"],
            IsClockMetric = true,
            DefaultClockUnit = ClockDisplayUnit.GHz
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "cpu_power",
            Category = MetricCategory.Cpu,
            GroupKey = "cpu",
            GroupTitleProvider = cpuGroupTitle,
            GroupSubtitleProvider = cpuGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_CpuPower_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_CpuPower_Short"],
            DefaultSymbol = SymbolRegular.Flash24,
            DescriptionProvider = () => LocalizationService.Instance["M_CpuPower_Desc"]
        });

        // 2. GPUs (Hỗ trợ tách biệt card tích hợp và card rời — kết hợp LHM + D3DKMT cho Hybrid/Optimus)
        var gpuHardwares = hardwareList
            .Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
            .ToList();

        var gpuCandidates = gpuHardwares
            .Select(h => (
                Hardware: (IHardware?)h,
                Name: CleanHardwareName(h.Name, string.Empty),
                Vendor: DetectGpuVendor(h.HardwareType, h.Name),
                IsDiscrete: IsDiscreteGpu(h.HardwareType, h.Name)))
            .ToList();

        // Bổ sung các GPU vật lý (đặc biệt Intel Iris Xe / Arc iGPU) từ D3DKMT nếu LibreHardwareMonitor bỏ sót
        foreach (var d3dAdapter in _gpuClockProvider.GetD3dKmtAdapters())
        {
            bool alreadyInLhm = gpuCandidates.Any(c =>
                c.Vendor == d3dAdapter.Vendor &&
                c.IsDiscrete == d3dAdapter.IsDiscrete &&
                (string.Equals(c.Name, d3dAdapter.Name, StringComparison.OrdinalIgnoreCase) ||
                 c.Name.Contains(d3dAdapter.Name, StringComparison.OrdinalIgnoreCase) ||
                 d3dAdapter.Name.Contains(c.Name, StringComparison.OrdinalIgnoreCase)));

            if (!alreadyInLhm)
            {
                gpuCandidates.Add((
                    Hardware: null,
                    Name: d3dAdapter.Name,
                    Vendor: d3dAdapter.Vendor,
                    IsDiscrete: d3dAdapter.IsDiscrete));
            }
        }

        var classifiedGpus = gpuCandidates
            .OrderByDescending(x => x.IsDiscrete)
            .ToList();

        int discreteCount = classifiedGpus.Count(x => x.IsDiscrete);
        int integratedCount = classifiedGpus.Count(x => !x.IsDiscrete);
        int discreteIdx = 0;
        int integratedIdx = 0;
        int nvidiaIdx = 0;
        bool isSingleGpu = classifiedGpus.Count == 1;

        for (int i = 0; i < classifiedGpus.Count; i++)
        {
            var (hw, rawName, vendor, isDiscrete) = classifiedGpus[i];
            string shortName = string.IsNullOrWhiteSpace(rawName) ? $"GPU {i + 1}" : rawName;
            int currentNvidiaOrdinal = vendor == GpuVendor.Nvidia ? nvidiaIdx++ : -1;

            string suffix = string.Empty;
            if (!isSingleGpu)
            {
                if (isDiscrete)
                {
                    discreteIdx++;
                    suffix = discreteCount > 1 ? $" {discreteIdx}" : string.Empty;
                }
                else
                {
                    integratedIdx++;
                    suffix = integratedCount > 1 ? $" {integratedIdx}" : string.Empty;
                }
            }

            bool capturedDiscrete = isDiscrete;
            string capturedSuffix = suffix;
            string capturedShortName = shortName;

            Func<string> gpuGroupTitle = () =>
            {
                var loc = LocalizationService.Instance;
                if (isSingleGpu)
                    return capturedDiscrete ? loc["GrpGpuSingleDiscrete"] : loc["GrpGpuSingleIntegrated"];
                return capturedDiscrete
                    ? loc.Format("GrpGpuDiscrete", capturedSuffix)
                    : loc.Format("GrpGpuIntegrated", capturedSuffix);
            };

            Func<string> gpuShortPrefix = () =>
            {
                var loc = LocalizationService.Instance;
                if (isSingleGpu)
                    return loc["ShortGpuSingle"];
                return capturedDiscrete
                    ? loc.Format("ShortGpuDiscrete", capturedSuffix)
                    : loc.Format("ShortGpuIntegrated", capturedSuffix);
            };

            Func<string> gpuVramShort = () =>
            {
                var loc = LocalizationService.Instance;
                if (isSingleGpu)
                    return loc["ShortVramSingle"];
                return capturedDiscrete
                    ? loc.Format("ShortVramDiscrete", capturedSuffix)
                    : loc.Format("ShortVramIntegrated", capturedSuffix);
            };

            var desc = new GpuDescriptor
            {
                Index = i,
                NvidiaOrdinal = currentNvidiaOrdinal,
                Hardware = hw,
                Vendor = vendor,
                IsDiscrete = isDiscrete,
                ShortName = shortName,
                ShortPrefix = gpuShortPrefix(),
                GroupTitle = gpuGroupTitle()
            };
            _gpus.Add(desc);

            _detectedGpus.Add(new DetectedGpuInfo
            {
                Id = $"gpu_{i}",
                Name = shortName,
                Vendor = vendor,
                IsDiscrete = isDiscrete
            });

            string groupKey = $"gpu_{i}";
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_load",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuLoad_Title", gpuShortPrefix()),
                ShortLabelProvider = gpuShortPrefix,
                DefaultSymbol = SymbolRegular.Games24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuLoad_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_temp",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuTemp_Title", gpuShortPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuTemp_Short", gpuShortPrefix()),
                DefaultSymbol = SymbolRegular.Temperature24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuTemp_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_clock",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuClock_Title", gpuShortPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuClock_Short", gpuShortPrefix()),
                DefaultSymbol = SymbolRegular.TopSpeed24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuClock_Desc"],
                IsClockMetric = true,
                DefaultClockUnit = ClockDisplayUnit.MHz
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_mem_clock",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuMemClock_Title", gpuShortPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuMemClock_Short", gpuShortPrefix()),
                DefaultSymbol = SymbolRegular.TopSpeed24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuMemClock_Desc"],
                IsClockMetric = true,
                DefaultClockUnit = ClockDisplayUnit.MHz
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_vram",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuVram_Title", gpuShortPrefix()),
                ShortLabelProvider = gpuVramShort,
                DefaultSymbol = SymbolRegular.DesktopPulse24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuVram_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"gpu_{i}_power",
                Category = MetricCategory.Gpu,
                GroupKey = groupKey,
                GroupTitleProvider = gpuGroupTitle,
                GroupSubtitleProvider = () => capturedShortName,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuPower_Title", gpuShortPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuPower_Short", gpuShortPrefix()),
                DefaultSymbol = SymbolRegular.Flash24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuPower_Desc"]
            });
        }

        // Bổ sung quét WMI Win32_VideoController để không bỏ sót card tích hợp/rời khi đang ngủ
        SupplementDetectedGpusFromWmi();

        if (_gpus.Count == 0)
        {
            Func<string> noGpuTitle = () => LocalizationService.Instance["GrpGpuNone"];
            Func<string> noGpuSub = () => LocalizationService.Instance["GrpGpuNoneSub"];
            Func<string> singleGpuPrefix = () => LocalizationService.Instance["ShortGpuSingle"];

            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_load",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuLoad_Title", singleGpuPrefix()),
                ShortLabelProvider = singleGpuPrefix,
                DefaultSymbol = SymbolRegular.Games24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuLoad_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_temp",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuTemp_Title", singleGpuPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuTemp_Short", singleGpuPrefix()),
                DefaultSymbol = SymbolRegular.Temperature24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuTemp_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_clock",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuClock_Title", singleGpuPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuClock_Short", singleGpuPrefix()),
                DefaultSymbol = SymbolRegular.TopSpeed24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuClock_Desc"],
                IsClockMetric = true,
                DefaultClockUnit = ClockDisplayUnit.MHz
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_mem_clock",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuMemClock_Title", singleGpuPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuMemClock_Short", singleGpuPrefix()),
                DefaultSymbol = SymbolRegular.TopSpeed24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuMemClock_Desc"],
                IsClockMetric = true,
                DefaultClockUnit = ClockDisplayUnit.MHz
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_vram",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuVram_Title", singleGpuPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance["ShortVramSingle"],
                DefaultSymbol = SymbolRegular.DesktopPulse24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuVram_Desc"]
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = "gpu_0_power",
                Category = MetricCategory.Gpu,
                GroupKey = "gpu_0",
                GroupTitleProvider = noGpuTitle,
                GroupSubtitleProvider = noGpuSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_GpuPower_Title", singleGpuPrefix()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_GpuPower_Short", singleGpuPrefix()),
                DefaultSymbol = SymbolRegular.Flash24,
                DescriptionProvider = () => LocalizationService.Instance["M_GpuPower_Desc"]
            });
        }

        // 3. RAM
        bool hasRamSize = Win32Helper.TryGetPhysicalMemory(out _, out double totalGb, out _);
        string totalRamStr = $"{totalGb:F0}";
        Func<string> ramGroupTitle = () => LocalizationService.Instance["GrpRam"];
        Func<string> ramGroupSub = () => hasRamSize
            ? LocalizationService.Instance.Format("GrpRamSubSize", totalRamStr)
            : LocalizationService.Instance["GrpRamSub"];

        _discoveredMetrics.Add(new MetricItem
        {
            Id = "ram_usage",
            Category = MetricCategory.Ram,
            GroupKey = "ram",
            GroupTitleProvider = ramGroupTitle,
            GroupSubtitleProvider = ramGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_RamUsage_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_RamUsage_Short"],
            DefaultSymbol = SymbolRegular.Ram20,
            DescriptionProvider = () => LocalizationService.Instance["M_RamUsage_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "ram_percent",
            Category = MetricCategory.Ram,
            GroupKey = "ram",
            GroupTitleProvider = ramGroupTitle,
            GroupSubtitleProvider = ramGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_RamPercent_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_RamPercent_Short"],
            DefaultSymbol = SymbolRegular.Memory16,
            DescriptionProvider = () => LocalizationService.Instance["M_RamPercent_Desc"]
        });

        // 4. Mạng
        Func<string> netGroupTitle = () => LocalizationService.Instance["GrpNetwork"];
        Func<string> netGroupSub = () => LocalizationService.Instance["GrpNetworkSub"];

        _discoveredMetrics.Add(new MetricItem
        {
            Id = "net_down",
            Category = MetricCategory.Network,
            GroupKey = "network",
            GroupTitleProvider = netGroupTitle,
            GroupSubtitleProvider = netGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_NetDown_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_NetDown_Short"],
            DefaultSymbol = SymbolRegular.ArrowDownload28,
            DescriptionProvider = () => LocalizationService.Instance["M_NetDown_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "net_up",
            Category = MetricCategory.Network,
            GroupKey = "network",
            GroupTitleProvider = netGroupTitle,
            GroupSubtitleProvider = netGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_NetUp_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_NetUp_Short"],
            DefaultSymbol = SymbolRegular.ArrowUpload24,
            DescriptionProvider = () => LocalizationService.Instance["M_NetUp_Desc"]
        });

        // 5. Ổ cứng (Tổng tất cả ổ + từng ổ vật lý)
        DiscoverStorageMetrics(hardwareList);

        // 6. FPS & Hiệu năng game (Intel PresentMon 2.x ETW — không chèn DLL, an toàn Anti-Cheat)
        Func<string> fpsGroupTitle = () => LocalizationService.Instance["GrpFps"];
        Func<string> fpsGroupSub = () => LocalizationService.Instance["GrpFpsSub"];

        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_base",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_FpsBase_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_FpsBase_Short"],
            DefaultSymbol = SymbolRegular.Games24,
            DescriptionProvider = () => LocalizationService.Instance["M_FpsBase_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_framegen",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_FpsFg_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_FpsFg_Short"],
            DefaultSymbol = SymbolRegular.TopSpeed24,
            DescriptionProvider = () => LocalizationService.Instance["M_FpsFg_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_avg",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_FpsAvg_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_FpsAvg_Short"],
            DefaultSymbol = SymbolRegular.Gauge24,
            DescriptionProvider = () => LocalizationService.Instance["M_FpsAvg_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_1low",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_Fps1Low_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_Fps1Low_Short"],
            DefaultSymbol = SymbolRegular.DataUsage24,
            DescriptionProvider = () => LocalizationService.Instance["M_Fps1Low_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_01low",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_Fps01Low_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_Fps01Low_Short"],
            DefaultSymbol = SymbolRegular.ClockAlarm24,
            DescriptionProvider = () => LocalizationService.Instance["M_Fps01Low_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "fps_graph",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_FpsGraph_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_FpsGraph_Short"],
            DefaultSymbol = SymbolRegular.ChartMultiple24,
            DescriptionProvider = () => LocalizationService.Instance["M_FpsGraph_Desc"],
            IsGraphMetric = true
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "gpu_tech_badges",
            Category = MetricCategory.Fps,
            GroupKey = "fps",
            GroupTitleProvider = fpsGroupTitle,
            GroupSubtitleProvider = fpsGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_GpuBadges_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_GpuBadges_Short"],
            DefaultSymbol = SymbolRegular.Games24,
            DescriptionProvider = () => LocalizationService.Instance["M_GpuBadges_Desc"],
            IsGpuBadgesMetric = true
        });

        var defaults = new List<string> { "cpu_load", "cpu_temp", "cpu_clock" };
        if (_gpus.Count > 0)
        {
            defaults.Add("gpu_0_load");
            defaults.Add("gpu_0_temp");
        }
        defaults.Add("ram_usage");
        defaults.Add("disk_total_read");
        defaults.Add("disk_total_write");
        defaults.Add("net_down");
        defaults.Add("net_up");
        DefaultMetricIds = defaults;
    }

    private void DiscoverStorageMetrics(IList<IHardware> hardwareList)
    {
        var lhmStorages = hardwareList
            .Where(h => h.HardwareType == HardwareType.Storage)
            .ToList();

        var wmiDiskModels = QueryWmiDiskModels();

        // Khởi tạo PerformanceCounter cho tổng _Total và từng ổ vật lý
        string[] perfInstances = Array.Empty<string>();
        try
        {
            if (PerformanceCounterCategory.Exists("PhysicalDisk"))
            {
                var cat = new PerformanceCounterCategory("PhysicalDisk");
                perfInstances = cat.GetInstanceNames();

                if (perfInstances.Any(n => string.Equals(n, "_Total", StringComparison.OrdinalIgnoreCase)))
                {
                    _totalDiskReadCounter = TryCreateCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
                    _totalDiskWriteCounter = TryCreateCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
                }
            }
        }
        catch
        {
            // Bỏ qua nếu hệ thống tắt PerformanceCounter
        }

        // Xây dựng danh sách ổ vật lý từ PerformanceCounter instances ("0 C:", "1 D: E:", ...)
        var usedLhm = new HashSet<IHardware>();
        var physicalInstances = perfInstances
            .Where(name => !string.Equals(name, "_Total", StringComparison.OrdinalIgnoreCase))
            .Select(ParsePhysicalDiskInstance)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .OrderBy(x => x.DiskIndex)
            .ToList();

        foreach (var inst in physicalInstances)
        {
            bool hasWmiModel = wmiDiskModels.TryGetValue(inst.DiskIndex, out var wmiModel) && !string.IsNullOrWhiteSpace(wmiModel);
            string model = hasWmiModel ? wmiModel! : string.Empty;

            // Khớp với LibreHardwareMonitor Storage hardware tương ứng nếu có
            var matchedLhm = lhmStorages.FirstOrDefault(h =>
                !usedLhm.Contains(h) &&
                !string.IsNullOrWhiteSpace(h.Name) &&
                !string.IsNullOrWhiteSpace(model) &&
                (model.Contains(h.Name, StringComparison.OrdinalIgnoreCase) ||
                 h.Name.Contains(model, StringComparison.OrdinalIgnoreCase)));

            if (matchedLhm == null && inst.DiskIndex < lhmStorages.Count && !usedLhm.Contains(lhmStorages[inst.DiskIndex]))
                matchedLhm = lhmStorages[inst.DiskIndex];

            if (matchedLhm != null)
            {
                usedLhm.Add(matchedLhm);
                if (string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(matchedLhm.Name))
                    model = CleanHardwareName(matchedLhm.Name, string.Empty);
            }

            string cleanModel = CleanHardwareName(model, string.Empty);
            string letters = inst.DriveLetters;

            var desc = new PhysicalDiskDescriptor
            {
                DiskIndex = inst.DiskIndex,
                ModelName = cleanModel,
                HasRealModelName = !string.IsNullOrWhiteSpace(cleanModel),
                DriveLetters = letters,
                LhmHardware = matchedLhm,
                ReadCounter = TryCreateCounter("PhysicalDisk", "Disk Read Bytes/sec", inst.InstanceName),
                WriteCounter = TryCreateCounter("PhysicalDisk", "Disk Write Bytes/sec", inst.InstanceName)
            };
            _disks.Add(desc);
        }

        // Nếu không lấy được PerformanceCounter instances, dùng trực tiếp danh sách Storage từ LibreHardwareMonitor
        if (_disks.Count == 0)
        {
            for (int i = 0; i < lhmStorages.Count; i++)
            {
                var hw = lhmStorages[i];
                string cleanModel = CleanHardwareName(hw.Name, string.Empty);
                _disks.Add(new PhysicalDiskDescriptor
                {
                    DiskIndex = i,
                    ModelName = cleanModel,
                    HasRealModelName = !string.IsNullOrWhiteSpace(cleanModel),
                    DriveLetters = string.Empty,
                    LhmHardware = hw
                });
            }
        }

        // Nhóm 1: Tổng tất cả ổ cứng
        int diskCount = _disks.Count;
        Func<string> totalGroupTitle = () => LocalizationService.Instance["GrpStorageTotal"];
        Func<string> totalGroupSub = () => diskCount > 0
            ? LocalizationService.Instance.Format("GrpStorageTotalSubCount", diskCount)
            : LocalizationService.Instance["GrpStorageTotalSub"];

        _discoveredMetrics.Add(new MetricItem
        {
            Id = "disk_total_read",
            Category = MetricCategory.Storage,
            GroupKey = "storage_total",
            GroupTitleProvider = totalGroupTitle,
            GroupSubtitleProvider = totalGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_DiskTotalRead_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_DiskTotalRead_Short"],
            DefaultSymbol = SymbolRegular.HardDrive24,
            DescriptionProvider = () => LocalizationService.Instance["M_DiskTotalRead_Desc"]
        });
        _discoveredMetrics.Add(new MetricItem
        {
            Id = "disk_total_write",
            Category = MetricCategory.Storage,
            GroupKey = "storage_total",
            GroupTitleProvider = totalGroupTitle,
            GroupSubtitleProvider = totalGroupSub,
            TitleProvider = () => LocalizationService.Instance["M_DiskTotalWrite_Title"],
            ShortLabelProvider = () => LocalizationService.Instance["M_DiskTotalWrite_Short"],
            DefaultSymbol = SymbolRegular.Storage24,
            DescriptionProvider = () => LocalizationService.Instance["M_DiskTotalWrite_Desc"]
        });

        // Nhóm 2+: Riêng từng ổ vật lý trên máy
        foreach (var disk in _disks)
        {
            var capturedDisk = disk;
            string letterSuffix = string.IsNullOrWhiteSpace(disk.DriveLetters) ? string.Empty : $" ({disk.DriveLetters})";
            string groupKey = $"storage_{disk.DiskIndex}";
            Func<string> diskGroupTitle = () => LocalizationService.Instance.Format("GrpStorageDisk", capturedDisk.DiskIndex, letterSuffix);
            Func<string> diskGroupSub = () => capturedDisk.GetLocalizedModelName();

            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"disk_{disk.DiskIndex}_read",
                Category = MetricCategory.Storage,
                GroupKey = groupKey,
                GroupTitleProvider = diskGroupTitle,
                GroupSubtitleProvider = diskGroupSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_DiskRead_Title", capturedDisk.GetLocalizedShortTag()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_DiskRead_Short", capturedDisk.GetLocalizedShortTag()),
                DefaultSymbol = SymbolRegular.HardDrive24,
                DescriptionProvider = () => LocalizationService.Instance.Format("M_DiskRead_Desc", capturedDisk.GetLocalizedModelName())
            });
            _discoveredMetrics.Add(new MetricItem
            {
                Id = $"disk_{disk.DiskIndex}_write",
                Category = MetricCategory.Storage,
                GroupKey = groupKey,
                GroupTitleProvider = diskGroupTitle,
                GroupSubtitleProvider = diskGroupSub,
                TitleProvider = () => LocalizationService.Instance.Format("M_DiskWrite_Title", capturedDisk.GetLocalizedShortTag()),
                ShortLabelProvider = () => LocalizationService.Instance.Format("M_DiskWrite_Short", capturedDisk.GetLocalizedShortTag()),
                DefaultSymbol = SymbolRegular.Storage24,
                DescriptionProvider = () => LocalizationService.Instance.Format("M_DiskWrite_Desc", capturedDisk.GetLocalizedModelName())
            });
        }
    }

    private void SupplementDetectedGpusFromWmi()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterCompatibility FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                string rawName = obj["Name"]?.ToString() ?? string.Empty;
                string compat = obj["AdapterCompatibility"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                if (rawName.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("Indirect", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("Remote", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string cleanName = CleanHardwareName(rawName, rawName);
                bool alreadyPresent = _detectedGpus.Any(g =>
                    g.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ||
                    g.Name.Contains(cleanName, StringComparison.OrdinalIgnoreCase) ||
                    cleanName.Contains(g.Name, StringComparison.OrdinalIgnoreCase));

                if (alreadyPresent)
                    continue;

                var vendor = DetectGpuVendorFromStrings(cleanName, compat);
                if (vendor == GpuVendor.Other)
                    continue;

                var hwType = vendor switch
                {
                    GpuVendor.Nvidia => HardwareType.GpuNvidia,
                    GpuVendor.Amd => HardwareType.GpuAmd,
                    GpuVendor.Intel => HardwareType.GpuIntel,
                    _ => HardwareType.GpuIntel
                };

                _detectedGpus.Add(new DetectedGpuInfo
                {
                    Id = $"wmi_gpu_{_detectedGpus.Count}",
                    Name = cleanName,
                    Vendor = vendor,
                    IsDiscrete = IsDiscreteGpu(hwType, cleanName)
                });
            }
        }
        catch
        {
            // Ignore WMI query errors
        }
    }

    private HardwareSensorSnapshot ReadSnapshot()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rawClocks = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);

        HashSet<string> activeIds;
        lock (_activeLock)
        {
            activeIds = new HashSet<string>(_activeMetricIds, StringComparer.OrdinalIgnoreCase);
        }

        // Chỉ gọi hardware.Update() cho các thành phần đang được bật hiển thị trên OSD
        // (tránh nghẽn/khóa thanh ghi MSR trên CPU Intel và tránh đánh thức dGPU đang ngủ)
        bool updateCpu = activeIds.Any(id => id.StartsWith("cpu_", StringComparison.OrdinalIgnoreCase));
        bool needGpuTechActivity = activeIds.Contains("gpu_tech_badges");
        bool updateRam = activeIds.Any(id => id.StartsWith("ram_", StringComparison.OrdinalIgnoreCase));
        bool updateNet = activeIds.Any(id => id.StartsWith("net_", StringComparison.OrdinalIgnoreCase));
        bool updateDisk = activeIds.Any(id => id.StartsWith("disk_", StringComparison.OrdinalIgnoreCase));

        var hardwareList = _computer?.Hardware ?? new List<IHardware>();

        // --- CPU (Hỗ trợ kiến trúc Intel Hybrid P-Core/E-Core + Fallback HVCI Win11) ---
        if (updateCpu)
        {
            var cpuHw = hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (cpuHw != null)
            {
                UpdateHardwareTree(cpuHw);
                var sensors = GetAllSensors(cpuHw);

                double? cpuLoad = ReadCpuLoad(sensors);
                result["cpu_load"] = cpuLoad.HasValue ? $"{cpuLoad.Value:F0}%" : "--";

                double? cpuTemp = ReadCpuTemperature(sensors);
                result["cpu_temp"] = cpuTemp.HasValue ? $"{cpuTemp.Value:F0}°C" : "--";

                double? cpuClockMhz = ReadCpuClockMhz(sensors);
                rawClocks["cpu_clock"] = cpuClockMhz;
                result["cpu_clock"] = MetricItem.FormatClock(cpuClockMhz, ClockDisplayUnit.GHz);

                double? cpuPower = ReadCpuPower(sensors);
                result["cpu_power"] = cpuPower.HasValue ? $"{cpuPower.Value:F1} W" : "--";
            }
            else
            {
                double? fallbackLoad = ReadFallbackCpuLoad();
                double? fallbackClockMhz = ReadFallbackCpuClockMhz();
                result["cpu_load"] = fallbackLoad.HasValue ? $"{fallbackLoad.Value:F0}%" : "--";
                result["cpu_temp"] = "--";
                rawClocks["cpu_clock"] = fallbackClockMhz;
                result["cpu_clock"] = MetricItem.FormatClock(fallbackClockMhz, ClockDisplayUnit.GHz);
                result["cpu_power"] = "--";
            }
        }

        // --- GPUs (Đọc độc lập dGPU NVIDIA/AMD và iGPU Intel/AMD: Load, Temp, Core Clock, Mem Clock, VRAM, Power) ---
        var gpuActivities = new List<GpuRuntimeActivity>(_gpus.Count);
        foreach (var gpu in _gpus)
        {
            string prefix = $"gpu_{gpu.Index}_";
            bool updateThisGpu = needGpuTechActivity ||
                                 activeIds.Any(id => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (!updateThisGpu)
                continue;

            List<ISensor> sensors;
            if (gpu.Hardware != null)
            {
                UpdateHardwareTree(gpu.Hardware);
                sensors = GetAllSensors(gpu.Hardware);
            }
            else
            {
                sensors = new List<ISensor>();
            }

            var gpuLoad = FindSensor(sensors, SensorType.Load, "GPU Core", "D3D 3D")
                          ?? FirstValidSensor(sensors, SensorType.Load, s =>
                              s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("3D", StringComparison.OrdinalIgnoreCase));
            result[$"gpu_{gpu.Index}_load"] = gpuLoad.HasValue ? $"{gpuLoad.Value:F0}%" : "--";

            var gpuTemp = FindSensor(sensors, SensorType.Temperature, "GPU Core", "GPU Hot Spot", "GPU VR SoC")
                          ?? MaxPositiveSensor(sensors, SensorType.Temperature);
            result[$"gpu_{gpu.Index}_temp"] = gpuTemp.HasValue ? $"{gpuTemp.Value:F0}°C" : "--";

            var clocks = ReadGpuClocks(gpu, sensors);
            rawClocks[$"gpu_{gpu.Index}_clock"] = clocks.CoreClockMhz;
            result[$"gpu_{gpu.Index}_clock"] = MetricItem.FormatClock(clocks.CoreClockMhz, ClockDisplayUnit.MHz);
            rawClocks[$"gpu_{gpu.Index}_mem_clock"] = clocks.MemoryClockMhz;
            result[$"gpu_{gpu.Index}_mem_clock"] = MetricItem.FormatClock(clocks.MemoryClockMhz, ClockDisplayUnit.MHz);

            result[$"gpu_{gpu.Index}_vram"] = FormatGpuVram(sensors, out double vramUsedMb);

            var gpuPower = FindSensor(sensors, SensorType.Power, "GPU Package", "GPU Power", "GPU Core", "GPU Total")
                           ?? FirstValidSensor(sensors, SensorType.Power);
            result[$"gpu_{gpu.Index}_power"] = gpuPower.HasValue ? $"{gpuPower.Value:F1} W" : "--";

            gpuActivities.Add(new GpuRuntimeActivity(
                $"gpu_{gpu.Index}",
                gpu.ShortName,
                gpu.Vendor,
                gpu.IsDiscrete,
                gpuLoad ?? 0,
                vramUsedMb,
                clocks.CoreClockMhz,
                clocks.MemoryClockMhz));
        }

        if (gpuActivities.Count > 0)
            GpuActivityUpdated?.Invoke(gpuActivities);

        if (_gpus.Count == 0 && activeIds.Any(id => id.StartsWith("gpu_0_", StringComparison.OrdinalIgnoreCase)))
        {
            result["gpu_0_load"] = "--";
            result["gpu_0_temp"] = "--";
            rawClocks["gpu_0_clock"] = null;
            result["gpu_0_clock"] = "--";
            rawClocks["gpu_0_mem_clock"] = null;
            result["gpu_0_mem_clock"] = "--";
            result["gpu_0_vram"] = "--";
            result["gpu_0_power"] = "--";
        }

        // --- RAM ---
        if (updateRam)
        {
            var ramHw = hardwareList.FirstOrDefault(h =>
                            h.HardwareType == HardwareType.Memory &&
                            !h.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                        ?? hardwareList.FirstOrDefault(h => h.HardwareType == HardwareType.Memory);

            double? ramUsed = null;
            double? ramTotal = null;
            double? ramPercent = null;

            if (ramHw != null)
            {
                UpdateHardwareTree(ramHw);
                var sensors = GetAllSensors(ramHw);
                var usedSensor = FindSensor(sensors, SensorType.Data, "Memory Used");
                var availSensor = FindSensor(sensors, SensorType.Data, "Memory Available");
                var loadSensor = FindSensor(sensors, SensorType.Load, "Memory");

                if (usedSensor.HasValue && availSensor.HasValue && (usedSensor.Value + availSensor.Value) > 0.1)
                {
                    ramUsed = usedSensor.Value;
                    ramTotal = usedSensor.Value + availSensor.Value;
                    ramPercent = loadSensor ?? (ramUsed.Value / ramTotal.Value * 100.0);
                }
            }

            if ((!ramUsed.HasValue || !ramTotal.HasValue) &&
                Win32Helper.TryGetPhysicalMemory(out double winUsed, out double winTotal, out double winPct))
            {
                ramUsed = winUsed;
                ramTotal = winTotal;
                ramPercent = winPct;
            }

            if (ramUsed.HasValue && ramTotal.HasValue && ramPercent.HasValue)
            {
                result["ram_usage"] = $"{ramUsed.Value:F1}/{ramTotal.Value:F0} GB ({ramPercent.Value:F0}%)";
                result["ram_percent"] = $"{ramPercent.Value:F0}%";
            }
            else
            {
                result["ram_usage"] = "--";
                result["ram_percent"] = "--";
            }
        }

        // --- Network ---
        if (updateNet)
        {
            double downBps = 0;
            double upBps = 0;
            bool hasLhmNet = false;

            var netHardwares = hardwareList
                .Where(h => h.HardwareType == HardwareType.Network &&
                            !h.Name.Contains("Loopback", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var net in netHardwares)
            {
                UpdateHardwareTree(net);
                var sensors = GetAllSensors(net);
                var down = FindSensor(sensors, SensorType.Throughput, "Download Speed");
                var up = FindSensor(sensors, SensorType.Throughput, "Upload Speed");

                if (down.HasValue)
                {
                    hasLhmNet = true;
                    downBps += Math.Max(0, down.Value);
                }
                if (up.HasValue)
                {
                    hasLhmNet = true;
                    upBps += Math.Max(0, up.Value);
                }
            }

            if (!hasLhmNet)
            {
                ReadFallbackNetworkSpeed(out downBps, out upBps);
            }
            else
            {
                SampleFallbackNetworkTotals(out _lastNetRxBytes, out _lastNetTxBytes);
                _lastNetTimestamp = Stopwatch.GetTimestamp();
            }

            result["net_down"] = $"↓ {FormatSpeed(downBps)}";
            result["net_up"] = $"↑ {FormatSpeed(upBps)}";
        }

        // --- Storage Read / Write (MB/s) ---
        if (updateDisk)
        {
            bool needTotalDisk = activeIds.Contains("disk_total_read") || activeIds.Contains("disk_total_write");
            double sumLhmReadBps = 0;
            double sumLhmWriteBps = 0;
            int lhmDiskCountWithSensors = 0;
            double sumAnyReadBps = 0;
            double sumAnyWriteBps = 0;

            foreach (var disk in _disks)
            {
                bool needThisDisk = needTotalDisk ||
                                    activeIds.Contains($"disk_{disk.DiskIndex}_read") ||
                                    activeIds.Contains($"disk_{disk.DiskIndex}_write");
                if (!needThisDisk)
                    continue;

                double? readBps = null;
                double? writeBps = null;

                if (disk.LhmHardware != null)
                {
                    UpdateHardwareTree(disk.LhmHardware);
                    var sensors = GetAllSensors(disk.LhmHardware);
                    var lhmRead = FindSensor(sensors, SensorType.Throughput, "Read Rate");
                    var lhmWrite = FindSensor(sensors, SensorType.Throughput, "Write Rate");

                    if (lhmRead.HasValue)
                        readBps = Math.Max(0, lhmRead.Value);
                    if (lhmWrite.HasValue)
                        writeBps = Math.Max(0, lhmWrite.Value);

                    if (readBps.HasValue && writeBps.HasValue)
                    {
                        lhmDiskCountWithSensors++;
                        sumLhmReadBps += readBps.Value;
                        sumLhmWriteBps += writeBps.Value;
                    }
                }

                // Fallback sang Windows PerformanceCounter nếu cảm biến LibreHardwareMonitor chưa có
                if (!readBps.HasValue)
                    readBps = TryReadCounter(disk.ReadCounter);
                if (!writeBps.HasValue)
                    writeBps = TryReadCounter(disk.WriteCounter);

                if (readBps.HasValue) sumAnyReadBps += readBps.Value;
                if (writeBps.HasValue) sumAnyWriteBps += writeBps.Value;

                result[$"disk_{disk.DiskIndex}_read"] = readBps.HasValue ? FormatMegabytesPerSec(readBps.Value) : "--";
                result[$"disk_{disk.DiskIndex}_write"] = writeBps.HasValue ? FormatMegabytesPerSec(writeBps.Value) : "--";
            }

            if (needTotalDisk)
            {
                double? totalReadBps;
                double? totalWriteBps;

                if (_disks.Count > 0 && lhmDiskCountWithSensors == _disks.Count)
                {
                    totalReadBps = sumLhmReadBps;
                    totalWriteBps = sumLhmWriteBps;
                }
                else
                {
                    totalReadBps = TryReadCounter(_totalDiskReadCounter) ?? (_disks.Count > 0 ? sumAnyReadBps : null);
                    totalWriteBps = TryReadCounter(_totalDiskWriteCounter) ?? (_disks.Count > 0 ? sumAnyWriteBps : null);
                }

                result["disk_total_read"] = totalReadBps.HasValue ? FormatMegabytesPerSec(totalReadBps.Value) : "--";
                result["disk_total_write"] = totalWriteBps.HasValue ? FormatMegabytesPerSec(totalWriteBps.Value) : "--";
            }
        }

        return new HardwareSensorSnapshot
        {
            Values = result,
            RawClocksMhz = rawClocks
        };
    }

    private static void UpdateHardwareTree(IHardware hardware)
    {
        try
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                UpdateHardwareTree(sub);
        }
        catch { }
    }

    /// <summary>
    /// Đọc tải CPU hỗ trợ kiến trúc Hybrid P-Core / E-Core và dự phòng PerformanceCounter khi LHM bị chặn.
    /// </summary>
    private double? ReadCpuLoad(List<ISensor> sensors)
    {
        var total = FindSensor(sensors, SensorType.Load, "CPU Total");
        if (total.HasValue && !float.IsNaN(total.Value) && total.Value >= 0f)
            return Math.Clamp(total.Value, 0.0, 100.0);

        // Gom nhóm mọi nhân (kể cả P-Core, E-Core, LP E-Core, Thread), loại trừ Core Max / Bus / Memory
        var coreLoads = sensors
            .Where(s => s.SensorType == SensorType.Load &&
                        s.Value.HasValue &&
                        !float.IsNaN(s.Value.Value) &&
                        s.Value.Value >= 0f &&
                        !s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Max", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
                        (s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                         s.Name.Contains("P-Core", StringComparison.OrdinalIgnoreCase) ||
                         s.Name.Contains("E-Core", StringComparison.OrdinalIgnoreCase) ||
                         s.Name.Contains("Thread", StringComparison.OrdinalIgnoreCase)))
            .Select(s => (double)s.Value!.Value)
            .ToList();

        if (coreLoads.Count > 0)
            return Math.Clamp(coreLoads.Average(), 0.0, 100.0);

        return ReadFallbackCpuLoad();
    }

    private double? ReadFallbackCpuLoad()
    {
        var pct = TryReadCounter(_cpuUtilityCounter);
        return pct.HasValue ? Math.Clamp(pct.Value, 0.0, 100.0) : null;
    }

    /// <summary>
    /// Đọc nhiệt độ CPU: ưu tiên CPU Package / Tctl/Tdie; nếu bị ẩn thì lấy Max các nhân P-Core/E-Core
    /// và luôn loại trừ cảm biến "Distance to TjMax" để tránh hiển thị sai trên CPU Intel.
    /// </summary>
    private static double? ReadCpuTemperature(List<ISensor> sensors)
    {
        static bool IsRealTemp(ISensor s) =>
            s.SensorType == SensorType.Temperature &&
            s.Value.HasValue &&
            !float.IsNaN(s.Value.Value) &&
            s.Value.Value > 0f &&
            s.Value.Value < 130f &&
            !s.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("TjMax", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("Critical", StringComparison.OrdinalIgnoreCase);

        var validTemps = sensors.Where(IsRealTemp).ToList();
        if (validTemps.Count == 0)
            return null;

        var preferred = FindSensor(validTemps, SensorType.Temperature,
            "CPU Package", "Package", "Core (Tctl/Tdie)", "Tctl/Tdie", "CPU (Tctl/Tdie)",
            "Core Max", "CPU Core Max", "Core Average");
        if (preferred.HasValue)
            return preferred.Value;

        var coreTemps = validTemps
            .Where(s => s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("P-Core", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("E-Core", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("CCD", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("Die", StringComparison.OrdinalIgnoreCase))
            .Select(s => (double)s.Value!.Value)
            .ToList();

        return coreTemps.Count > 0
            ? coreTemps.Max()
            : validTemps.Max(s => (double)s.Value!.Value);
    }

    /// <summary>
    /// Đọc xung nhịp CPU hỗ trợ mọi tên nhân Intel Hybrid (P-Core / E-Core / Core Ultra):
    /// gom nhóm tất cả SensorType.Clock (trừ Bus Speed / Ring / Uncore), lấy Max() phản ánh đúng xung boost hoạt động.
    /// Nếu driver MSR bị chặn bởi Windows 11 Core Isolation (HVCI), tự động fallback sang PerformanceCounter × BaseClock.
    /// </summary>
    private double? ReadCpuClockMhz(List<ISensor> sensors)
    {
        static bool IsCoreClockSensor(ISensor s, bool excludeEffective) =>
            s.SensorType == SensorType.Clock &&
            s.Value.HasValue &&
            !float.IsNaN(s.Value.Value) &&
            !float.IsInfinity(s.Value.Value) &&
            s.Value.Value > 100f &&
            s.Value.Value < 12000f &&
            !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("Ring", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("Uncore", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
            !s.Name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) &&
            (!excludeEffective || !s.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase));

        var coreClocks = sensors
            .Where(s => IsCoreClockSensor(s, excludeEffective: true))
            .Select(s => (double)s.Value!.Value)
            .ToList();

        if (coreClocks.Count == 0)
        {
            coreClocks = sensors
                .Where(s => IsCoreClockSensor(s, excludeEffective: false))
                .Select(s => (double)s.Value!.Value)
                .ToList();
        }

        if (coreClocks.Count > 0)
            return coreClocks.Max();

        // Fallback khi Windows 11 Core Isolation (HVCI / Memory Integrity) chặn driver đọc thanh ghi MSR
        return ReadFallbackCpuClockMhz();
    }

    private double? ReadFallbackCpuClockMhz()
    {
        if (_cpuBaseClockMhz <= 100)
            return null;

        double? perfPercent = TryReadCounter(_cpuPerfPerformanceCounter);
        if (perfPercent.HasValue && perfPercent.Value > 1.0)
        {
            double mhz = _cpuBaseClockMhz * (perfPercent.Value / 100.0);
            if (mhz > 100.0 && mhz < 12000.0)
                return mhz;
        }

        return null;
    }

    /// <summary>
    /// Đọc công suất CPU: ưu tiên CPU Package; nếu bị ẩn thì tổng hợp từ CPU Cores / IA Cores / từng nhân.
    /// </summary>
    private static double? ReadCpuPower(List<ISensor> sensors)
    {
        var validPower = sensors
            .Where(s => s.SensorType == SensorType.Power &&
                        s.Value.HasValue &&
                        !float.IsNaN(s.Value.Value) &&
                        s.Value.Value >= 0f &&
                        s.Value.Value < 1000f &&
                        !s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("PL1", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("PL2", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("TDP", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (validPower.Count == 0)
            return null;

        var pkg = FindSensor(validPower, SensorType.Power, "CPU Package", "Package Power", "Package", "CPU Total");
        if (pkg.HasValue)
            return pkg.Value;

        var coresGroup = FindSensor(validPower, SensorType.Power, "CPU Cores", "IA Cores");
        if (coresGroup.HasValue)
        {
            // Cộng thêm phần iGPU/DRAM nếu có mà không trùng Package
            var gfx = FindSensor(validPower, SensorType.Power, "CPU Graphics", "GT Cores");
            return coresGroup.Value + (gfx ?? 0f);
        }

        var perCorePowers = validPower
            .Where(s => s.Name.Contains("Core #", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("P-Core", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("E-Core", StringComparison.OrdinalIgnoreCase))
            .Select(s => (double)s.Value!.Value)
            .ToList();

        if (perCorePowers.Count > 0)
            return perCorePowers.Sum();

        return validPower[0].Value;
    }

    /// <summary>
    /// Đọc độc lập Core Clock & Memory Clock cho từng loại GPU (NVIDIA dGPU, AMD dGPU/iGPU, Intel Iris Xe/Arc iGPU).
    /// </summary>
    private GpuClockReading ReadGpuClocks(GpuDescriptor gpu, List<ISensor> sensors)
    {
        double? coreMhz = null;
        double? memMhz = null;

        if (gpu.Vendor == GpuVendor.Nvidia)
        {
            // NVIDIA dGPU: ưu tiên NVML (nvmlDeviceGetClockInfo: NVML_CLOCK_GRAPHICS & NVML_CLOCK_MEM)
            if (_gpuClockProvider.TryReadNvidiaClocks(gpu.ShortName, gpu.NvidiaOrdinal, out var nvml))
            {
                coreMhz = nvml.CoreClockMhz;
                memMhz = nvml.MemoryClockMhz;
            }

            // Dự phòng từ LibreHardwareMonitor HardwareType.GpuNvidia -> SensorType.Clock
            if (!coreMhz.HasValue)
                coreMhz = FindPositiveClock(sensors, "GPU Core", "Core", "Graphics");
            if (!memMhz.HasValue)
                memMhz = FindPositiveClock(sensors, "GPU Memory", "Memory");
        }
        else if (gpu.Vendor == GpuVendor.Amd)
        {
            // AMD dGPU & AMD Radeon iGPU: ưu tiên LibreHardwareMonitor ("GPU Core", "GFX", "GPU Memory")
            coreMhz = FindPositiveClock(sensors, "GPU Core", "GFX", "GPU GFX", "Core", "Graphics");
            memMhz = FindPositiveClock(sensors, "GPU Memory", "Memory", "Mem", "UMC");
        }
        else if (gpu.Vendor == GpuVendor.Intel)
        {
            // Intel Iris Xe / Arc iGPU & Arc dGPU: thử LHM trước
            coreMhz = FindPositiveClock(sensors, "GPU Core", "Core", "Graphics", "GT", "GPU");
            memMhz = FindPositiveClock(sensors, "GPU Memory", "Memory");
        }

        // Nếu LHM/NVML không trả xung nhịp (đặc biệt trên Intel iGPU driver mới), dùng D3DKMT + PerformanceCounters
        if (!coreMhz.HasValue || !memMhz.HasValue)
        {
            if (_gpuClockProvider.TryReadD3dKmtClocks(gpu.Vendor, gpu.ShortName, gpu.IsDiscrete, out var d3d))
            {
                coreMhz ??= d3d.CoreClockMhz;
                memMhz ??= d3d.MemoryClockMhz;
            }
        }

        return new GpuClockReading(coreMhz, memMhz);
    }

    private static double? FindPositiveClock(List<ISensor> sensors, params string[] preferredNames)
    {
        var validClocks = sensors
            .Where(s => s.SensorType == SensorType.Clock &&
                        s.Value.HasValue &&
                        !float.IsNaN(s.Value.Value) &&
                        s.Value.Value > 10f &&
                        s.Value.Value < 25000f)
            .ToList();

        if (validClocks.Count == 0)
            return null;

        bool searchingMemory = preferredNames.Any(n => n.Contains("Mem", StringComparison.OrdinalIgnoreCase) || n.Contains("UMC", StringComparison.OrdinalIgnoreCase));

        foreach (var name in preferredNames)
        {
            var exact = validClocks.FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact?.Value != null)
                return exact.Value.Value;
        }

        foreach (var name in preferredNames)
        {
            var partial = validClocks.FirstOrDefault(s =>
                s.Name.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                (searchingMemory || !s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)));
            if (partial?.Value != null)
                return partial.Value.Value;
        }

        return null;
    }

    private static double QueryCpuBaseClockMhz()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["MaxClockSpeed"] != null &&
                    double.TryParse(obj["MaxClockSpeed"].ToString(), out double mhz) &&
                    mhz > 500 && mhz < 10000)
                {
                    return mhz;
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int regMhz && regMhz > 500 && regMhz < 10000)
                return regMhz;
        }
        catch { }

        return 0;
    }

    private static string FormatMegabytesPerSec(double bytesPerSec)
    {
        double mbps = Math.Max(0, bytesPerSec) / (1024.0 * 1024.0);
        return mbps >= 100 ? $"{mbps:F0} MB/s" : $"{mbps:F1} MB/s";
    }

    private static PerformanceCounter? TryCreateCounter(string category, string counterName, string instanceName)
    {
        try
        {
            var pc = new PerformanceCounter(category, counterName, instanceName, readOnly: true);
            _ = pc.NextValue(); // Prime first reading
            return pc;
        }
        catch
        {
            return null;
        }
    }

    private static double? TryReadCounter(PerformanceCounter? counter)
    {
        if (counter == null)
            return null;
        try
        {
            return Math.Max(0, counter.NextValue());
        }
        catch
        {
            return null;
        }
    }

    private static (int DiskIndex, string DriveLetters, string InstanceName)? ParsePhysicalDiskInstance(string instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName))
            return null;

        var parts = instanceName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out int idx))
            return null;

        string letters = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        return (idx, letters, instanceName);
    }

    private static string BuildLocalizedDiskTag(int diskIndex, string driveLetters)
    {
        if (!string.IsNullOrWhiteSpace(driveLetters))
        {
            var tokens = driveLetters.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 1)
                return tokens[0]; // e.g., "C:"
            if (tokens.Length > 1)
                return $"{LocalizationService.Instance.Format("DiskTagPrefix", diskIndex)} ({tokens[0]})";
        }
        return LocalizationService.Instance.Format("DiskTagPrefix", diskIndex);
    }

    private static Dictionary<int, string> QueryWmiDiskModels()
    {
        var map = new Dictionary<int, string>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Index, Model FROM Win32_DiskDrive");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["Index"] != null && int.TryParse(obj["Index"].ToString(), out int idx))
                {
                    string model = obj["Model"]?.ToString()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(model))
                        map[idx] = model;
                }
            }
        }
        catch
        {
            // Ignore WMI query errors
        }
        return map;
    }

    private static string FormatGpuVram(List<ISensor> sensors, out double usedMbOut)
    {
        usedMbOut = 0;
        double? usedMb = FindSensor(sensors, SensorType.SmallData,
            "GPU Memory Used", "D3D Dedicated Memory Used", "D3D Shared Memory Used");
        double? totalMb = FindSensor(sensors, SensorType.SmallData, "GPU Memory Total");

        if (usedMb.HasValue)
        {
            usedMbOut = Math.Max(0, usedMb.Value);
            if (totalMb.HasValue && totalMb.Value > 0)
                return $"{usedMb.Value / 1024.0:F1}/{totalMb.Value / 1024.0:F0} GB";

            return usedMb.Value >= 1024
                ? $"{usedMb.Value / 1024.0:F2} GB"
                : $"{usedMb.Value:F0} MB";
        }

        double? usedGb = FindSensor(sensors, SensorType.Data,
            "GPU Memory Used", "D3D Dedicated Memory Used", "D3D Shared Memory Used");
        double? totalGb = FindSensor(sensors, SensorType.Data, "GPU Memory Total");

        if (usedGb.HasValue)
        {
            usedMbOut = Math.Max(0, usedGb.Value * 1024.0);
            if (totalGb.HasValue && totalGb.Value > 0)
                return $"{usedGb.Value:F1}/{totalGb.Value:F0} GB";
            return $"{usedGb.Value:F2} GB";
        }

        return "--";
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024)
            return $"{bytesPerSec:F0} B/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024)
            return kb >= 100 ? $"{kb:F0} KB/s" : $"{kb:F1} KB/s";
        double mb = kb / 1024.0;
        if (mb < 1024)
            return mb >= 100 ? $"{mb:F0} MB/s" : $"{mb:F1} MB/s";
        double gb = mb / 1024.0;
        return $"{gb:F2} GB/s";
    }

    private void ReadFallbackNetworkSpeed(out double downBps, out double upBps)
    {
        long now = Stopwatch.GetTimestamp();
        SampleFallbackNetworkTotals(out long rx, out long tx);

        double elapsedSec = (now - _lastNetTimestamp) / (double)Stopwatch.Frequency;
        if (elapsedSec > 0.1 && _lastNetTimestamp > 0)
        {
            downBps = Math.Max(0, (rx - _lastNetRxBytes) / elapsedSec);
            upBps = Math.Max(0, (tx - _lastNetTxBytes) / elapsedSec);
        }
        else
        {
            downBps = 0;
            upBps = 0;
        }

        _lastNetRxBytes = rx;
        _lastNetTxBytes = tx;
        _lastNetTimestamp = now;
    }

    private static void SampleFallbackNetworkTotals(out long totalRx, out long totalTx)
    {
        totalRx = 0;
        totalTx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var stats = nic.GetIPStatistics();
                totalRx += stats.BytesReceived;
                totalTx += stats.BytesSent;
            }
        }
        catch { }
    }

    private static GpuVendor DetectGpuVendor(HardwareType hardwareType, string? name) => hardwareType switch
    {
        HardwareType.GpuNvidia => GpuVendor.Nvidia,
        HardwareType.GpuAmd => GpuVendor.Amd,
        HardwareType.GpuIntel => GpuVendor.Intel,
        _ => DetectGpuVendorFromStrings(name ?? string.Empty, string.Empty)
    };

    private static GpuVendor DetectGpuVendorFromStrings(string name, string compat)
    {
        string combined = $"{name} {compat}";
        if (combined.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("RTX", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Nvidia;

        if (combined.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("ATI", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Amd;

        if (combined.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("UHD", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Intel;

        return GpuVendor.Other;
    }

    private static bool IsDiscreteGpu(HardwareType hardwareType, string? rawName)
    {
        string name = rawName ?? string.Empty;

        if (hardwareType == HardwareType.GpuNvidia)
            return true;

        if (hardwareType == HardwareType.GpuIntel)
        {
            if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase) &&
                (name.Contains("A3", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("A5", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("A7", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("B5", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains("Pro ", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return false;
        }

        if (hardwareType == HardwareType.GpuAmd)
        {
            if (name.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radeon PRO", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("R9 ", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("R7 ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        return false;
    }

    private static string CleanHardwareName(string? rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        return rawName
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("  ", " ")
            .Trim();
    }

    private static List<ISensor> GetAllSensors(IHardware hardware)
    {
        var list = new List<ISensor>();
        CollectSensorsRecursive(hardware, list);
        return list;
    }

    private static void CollectSensorsRecursive(IHardware hardware, List<ISensor> target)
    {
        target.AddRange(hardware.Sensors);
        foreach (var sub in hardware.SubHardware)
            CollectSensorsRecursive(sub, target);
    }

    private static float? FindSensor(List<ISensor> sensors, SensorType type, params string[] preferredNames)
    {
        foreach (var name in preferredNames)
        {
            var exact = sensors.FirstOrDefault(s =>
                s.SensorType == type &&
                s.Value.HasValue &&
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact?.Value != null)
                return exact.Value;
        }

        foreach (var name in preferredNames)
        {
            var partial = sensors.FirstOrDefault(s =>
                s.SensorType == type &&
                s.Value.HasValue &&
                s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (partial?.Value != null)
                return partial.Value;
        }

        return null;
    }

    private static float? FirstValidSensor(List<ISensor> sensors, SensorType type, Func<ISensor, bool>? predicate = null)
    {
        var match = sensors.FirstOrDefault(s =>
            s.SensorType == type &&
            s.Value.HasValue &&
            (predicate == null || predicate(s)));
        return match?.Value;
    }

    private static float? AverageSensors(List<ISensor> sensors, SensorType type, Func<ISensor, bool> predicate)
    {
        var values = sensors
            .Where(s => s.SensorType == type && s.Value.HasValue && predicate(s))
            .Select(s => s.Value!.Value)
            .ToList();
        return values.Count > 0 ? values.Average() : null;
    }

    private static float? MaxPositiveSensor(List<ISensor> sensors, SensorType type)
    {
        var values = sensors
            .Where(s => s.SensorType == type && s.Value.HasValue && s.Value.Value > 0)
            .Select(s => s.Value!.Value)
            .ToList();
        return values.Count > 0 ? values.Max() : null;
    }

    private void DisposeDiskCounters()
    {
        try { _totalDiskReadCounter?.Dispose(); } catch { }
        try { _totalDiskWriteCounter?.Dispose(); } catch { }
        _totalDiskReadCounter = null;
        _totalDiskWriteCounter = null;

        foreach (var d in _disks)
            d.Dispose();
    }

    public void Dispose()
    {
        if (_cts != null)
        {
            _cts.Cancel();
            try
            {
                _pollingTask?.Wait(TimeSpan.FromSeconds(1.5));
            }
            catch { }
            _cts.Dispose();
            _cts = null;
            _pollingTask = null;
        }

        DisposeDiskCounters();

        try { _cpuPerfPerformanceCounter?.Dispose(); } catch { }
        try { _cpuUtilityCounter?.Dispose(); } catch { }
        _cpuPerfPerformanceCounter = null;
        _cpuUtilityCounter = null;

        try { _gpuClockProvider.Dispose(); } catch { }

        try
        {
            _computer?.Close();
        }
        catch { }
        _computer = null;
    }
}
