using System;
using System.Collections.Generic;
using LibreHardwareMonitor.Hardware;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.SystemServices
{
    /// <summary>
    /// 采集层的单调截止时间调度：同一到期时间最多消费一次，两次执行之间至少间隔各自周期。
    /// </summary>
    public sealed class HardwareSamplingSchedule
    {
        public static readonly TimeSpan SlowScanInterval = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan DiskBackgroundScanInterval = TimeSpan.FromSeconds(10);

        private readonly MinGapTrigger _slowScan;
        private readonly MinGapTrigger _diskBackgroundScan;

        public HardwareSamplingSchedule(TimeProvider? timeProvider = null)
        {
            var time = timeProvider ?? TimeProvider.System;
            _slowScan = new MinGapTrigger(time, SlowScanInterval);
            _diskBackgroundScan = new MinGapTrigger(time, DiskBackgroundScanInterval);
        }

        public bool TryConsumeSlowScan() => _slowScan.TryConsume();

        public bool TryConsumeDiskBackgroundScan() => _diskBackgroundScan.TryConsume();

        private sealed class MinGapTrigger
        {
            private readonly TimeProvider _time;
            private readonly long _periodTicks;
            private readonly object _gate = new object();
            private long _nextDue;
            private bool _armed;

            public MinGapTrigger(TimeProvider time, TimeSpan period)
            {
                _time = time;
                long frequency = time.TimestampFrequency > 0 ? time.TimestampFrequency : TimeSpan.TicksPerSecond;
                _periodTicks = (long)Math.Round(frequency * period.TotalSeconds);
                if (_periodTicks <= 0) _periodTicks = 1;
            }

            public bool TryConsume()
            {
                long now = _time.GetTimestamp();

                lock (_gate)
                {
                    if (_armed && now < _nextDue) return false;

                    _nextDue = now > long.MaxValue - _periodTicks ? long.MaxValue : now + _periodTicks;
                    _armed = true;
                    return true;
                }
            }
        }
    }

    /// <summary>
    /// 一轮硬件采集的更新需求，由本地面板/任务栏启用项与有效 Web 数据需求共同决定。
    /// </summary>
    public readonly struct HardwareUpdateRequirements
    {
        public HardwareUpdateRequirements(
            bool forceAll,
            bool needCpu,
            bool needGpu,
            bool needMem,
            bool needNet,
            bool needDisk,
            bool needBat,
            bool needMobo)
        {
            ForceAll = forceAll;
            NeedCpu = needCpu;
            NeedGpu = needGpu;
            NeedMem = needMem;
            NeedNet = needNet;
            NeedDisk = needDisk;
            NeedBat = needBat;
            NeedMobo = needMobo;
        }

        public bool ForceAll { get; }
        public bool NeedCpu { get; }
        public bool NeedGpu { get; }
        public bool NeedMem { get; }
        public bool NeedNet { get; }
        public bool NeedDisk { get; }
        public bool NeedBat { get; }
        public bool NeedMobo { get; }

        public static HardwareUpdateRequirements Compute(
            Settings cfg,
            bool hasWebDataDemand,
            bool usePerformanceCounters,
            bool cpuVoltageNeedsMotherboard = false)
        {
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));

            bool forceAll = hasWebDataDemand;
            bool needCpu = forceAll || cfg.IsAnyEnabled("CPU");
            bool needGpu = forceAll || cfg.IsAnyEnabled("GPU");
            bool needMem = forceAll || (cfg.IsAnyPhysicalMemoryEnabled() && !usePerformanceCounters);
            bool needNet = forceAll || cfg.IsAnyEnabled("NET") || cfg.IsAnyEnabled("DATA");
            bool needBat = forceAll || cfg.IsAnyEnabled("BAT");

            bool needDiskTemp = cfg.IsAnyEnabled("DISK.Temp");
            bool hasSpecificDisk = !string.IsNullOrEmpty(cfg.PreferredDisk);
            bool needDiskSpeed = cfg.IsAnyEnabled("DISK") && (!usePerformanceCounters || hasSpecificDisk);
            bool needDisk = forceAll || needDiskSpeed || needDiskTemp;

            bool needMobo = forceAll ||
                cfg.IsAnyEnabled("MOBO") ||
                cfg.IsAnyEnabled("CPU.Fan") ||
                cfg.IsAnyEnabled("CPU.Pump") ||
                cfg.IsAnyEnabled("CASE.Fan") ||
                cpuVoltageNeedsMotherboard;

            return new HardwareUpdateRequirements(
                forceAll, needCpu, needGpu, needMem, needNet, needDisk, needBat, needMobo);
        }
    }

    /// <summary>
    /// 显卡更新选择规则：只更新纳入监控集合与首选卡的显卡。
    /// </summary>
    public static class GpuUpdateSelection
    {
        public static bool ShouldUpdate(IHardware hw, IHardware? preferredGpu, IReadOnlyList<IHardware>? monitoredGpus)
        {
            if (hw == null) return false;

            bool noMapping = preferredGpu == null && (monitoredGpus == null || monitoredGpus.Count == 0);
            if (noMapping) return true;

            if (preferredGpu != null && ReferenceEquals(hw, preferredGpu)) return true;

            if (monitoredGpus != null)
            {
                foreach (var g in monitoredGpus)
                {
                    if (ReferenceEquals(g, hw)) return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 采集层设备 Update 计数入口（忽略由 NetworkManager / DiskManager 独立计数的 Network 与 Storage）。
    /// </summary>
    public sealed class HardwareDeviceUpdateCounter
    {
        public const string NetworkCategory = "Network";
        public const string StorageCategory = "Storage";

        private readonly HardwareSamplingStatistics? _statistics;

        public HardwareDeviceUpdateCounter(HardwareSamplingStatistics? statistics)
        {
            _statistics = statistics;
        }

        public static bool IsCollectLayerOwned(string category)
        {
            if (string.IsNullOrEmpty(category)) return false;
            return !string.Equals(category, NetworkCategory, StringComparison.Ordinal)
                && !string.Equals(category, StorageCategory, StringComparison.Ordinal);
        }

        public void Record(string deviceKey, string category)
        {
            if (_statistics == null) return;
            if (!IsCollectLayerOwned(category)) return;
            _statistics.RecordDeviceUpdate(deviceKey, category);
        }
    }
}
