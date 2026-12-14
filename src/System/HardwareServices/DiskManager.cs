using System;
using LiteMonitor.SystemServices;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LibreHardwareMonitor.Hardware;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices
{
    public class DiskManager
    {
        /// <summary>活跃后台磁盘的最快更新间隔（秒）——不快于每 3 秒一次。</summary>
        public const double ActiveBackgroundIntervalSeconds = 3.0;
        /// <summary>冷却中后台磁盘的最快更新间隔（秒）——不快于每 10 秒一次。</summary>
        public const double CoolingBackgroundIntervalSeconds = 10.0;
        /// <summary>空闲超过该时长（分钟）进入冷却模式。</summary>
        public const double CoolingIdleMinutes = 1.0;
        /// <summary>空闲超过该时长（分钟）进入深睡模式（不再更新）。</summary>
        public const double SleepIdleMinutes = 5.0;

        /// <summary>
        /// 单个磁盘的调度状态。
        /// 时间全部用**单调时钟**记录，不受系统墙上时间回拨影响。
        /// </summary>
        private sealed class DiskState
        {
            /// <summary>最后一次检测到读写活动的单调时间戳。</summary>
            public long LastActiveTimestamp;
            /// <summary>是否已经记录过活跃时间。</summary>
            public bool HasActive;
            /// <summary>最后一次**真正执行 Update** 的单调时间戳。</summary>
            public long LastUpdateTimestamp;
            /// <summary>是否已经更新过。</summary>
            public bool HasUpdate;
        }

        // ★★★ [新增] 2. 记录每个硬盘最后一次活跃/更新的时间 (用于判断是否深睡与限频)
        private readonly Dictionary<IHardware, DiskState> _diskStates = new();
        // 磁盘智能缓存
        private IHardware? _cachedDiskHw;
        private long _lastDiskScan = 0;      // 单调时间戳
        private bool _hasDiskScan;
        // ★★★ [新增] 静态缓存：避免 DriveInfo 重复创建 ★★★
        private static readonly Dictionary<string, DriveInfo> _driveInfoCache = new();

        // ★★★ [限频] 单调时钟 ★★★
        private readonly TimeProvider _time;

        // ★ [F08a] 磁盘探测策略（null = 不施加任何限制，仅供兼容调用点/单元测试）。
        //   产品路径**必须**显式传入：只有它知道"能不能碰存储设备"。
        private readonly DiskProbePolicy? _policy;

        // ★ [F08a] Windows 磁盘计数器来源（仅计数器模式下提供速度/活动率）。
        private readonly IDiskCounterSource? _counters;

        // ★ [F07] 身份解析器（磁盘选择按**稳定身份**匹配，不再按显示名）。
        private readonly DeviceIdentityResolver _identityResolver;

        /// <summary>
        /// 采集统计计数器。
        /// 由拥有 <see cref="HardwareSamplingStatistics"/> 的服务（HardwareMonitor）在构造后接线，
        /// 接线后这里记录的是**真实执行了 Update 的设备次数**。
        /// </summary>
        public HardwareSamplingStatistics? SamplingStatistics { get; set; }

        /// <param name="timeProvider">可注入的单调时钟，默认 <see cref="TimeProvider.System"/>。</param>
        /// <param name="policy">
        /// 磁盘探测策略。**null 表示不施加任何限制**（保持改动前的行为，仅供兼容调用点与单元测试）；
        /// 产品路径必须显式传入 —— 否则"仅计数器"这条止血规则会静默失效。
        /// </param>
        /// <param name="counters">Windows 磁盘计数器来源（仅计数器模式下提供速度/活动率）。</param>
        /// <param name="identityResolver">
        /// [F07] 身份解析器（null = 默认）。可注入，便于测试模拟"同型号双盘 / 设备消失"。
        /// </param>
        public DiskManager(
            TimeProvider? timeProvider = null,
            DiskProbePolicy? policy = null,
            IDiskCounterSource? counters = null,
            DeviceIdentityResolver? identityResolver = null)
        {
            _time = timeProvider ?? TimeProvider.System;
            _policy = policy;
            _counters = counters;
            _identityResolver = identityResolver ?? new DeviceIdentityResolver();
        }

        public void ClearCache()
        {
            _diskStates.Clear();
            _cachedDiskHw = null;
            _hasDiskScan = false;
            // 可以选择清理 DriveInfo 缓存，也可以保留（因为它通常不变）
            _driveInfoCache.Clear();
        }

        // ===========================================================
        // 更新逻辑 (原 UpdateAll 中的部分)
        // ===========================================================
        /// <summary>
        /// 处理单个磁盘的更新。
        /// </summary>
        /// <param name="hw">磁盘硬件对象。</param>
        /// <param name="cfg">当前设置。</param>
        /// <param name="isSlowScanTick">
        /// 调用方的"慢扫描轮"标志。**已不再作为限频依据**（保留仅为兼容既有调用点）：
        /// 后台磁盘的更新节奏改由本类内部的单调截止时间决定（活跃 3 秒 / 冷却 10 秒）。
        /// </param>
        /// <param name="needDiskBgScan">
        /// 调用方的"后台扫描轮"标志。**已不再作为限频依据**（保留仅为兼容既有调用点）。
        /// </param>
        public void ProcessUpdate(IHardware hw, Settings cfg, bool isSlowScanTick, bool needDiskBgScan)
        {
            // ★ [F08a] 仅计数器模式下**不对存储设备发起任何 Update**：
            //   Update 会重新读取设备（等价于再次触碰设备句柄），与"不占用可移动磁盘"的止血目标冲突。
            if (_policy != null && !_policy.AllowsSmart) return;

            // 1. 严格遵守首选磁盘锁定（手动指定设备的语义保持不变）
            // ★ [F07] 口径从"显示名"改成"设备身份"：同型号的两块盘可以**分别**选中（#538）。
            //   旧配置里存的是显示名，这里仍然兼容（名称唯一命中即可）。
            if (!string.IsNullOrEmpty(cfg.PreferredDisk) &&
                !DeviceIdentityMatcher.Matches(hw, cfg.PreferredDisk, DeviceKind.Storage, _identityResolver))
            {
                return;
            }

            // 初始化活跃时间记录
            var state = GetOrCreateState(hw);
            long now = _time.GetTimestamp();

            // 判断是否是当前 UI 上显示的那个盘
            bool isTarget = (_cachedDiskHw != null && hw == _cachedDiskHw) ||
                            (hw.Name == cfg.LastAutoDisk) ||
                            (!string.IsNullOrEmpty(cfg.PreferredDisk) &&
                             DeviceIdentityMatcher.Matches(hw, cfg.PreferredDisk, DeviceKind.Storage, _identityResolver));
            
            bool shouldUpdate = false;
            // 空闲时长：从「首次被观测」或「最后一次检测到流量」算起（单调时钟）
            double idleSeconds = state.HasActive
                ? _time.GetElapsedTime(state.LastActiveTimestamp, now).TotalSeconds
                : 0;

            // === 🧠 智能退避核心逻辑（限频改由单调截止时间驱动） ===
            if (isTarget)
            {
                // 目标磁盘跟随采集周期更新（不再额外限频）
                shouldUpdate = true;
            }
            else
            {
                // B. 如果是后台盘（比如你的 E 盘）：
                if (idleSeconds > SleepIdleMinutes * 60) shouldUpdate = false; // [💤 深睡模式]
                else if (idleSeconds > CoolingIdleMinutes * 60)
                {
                    // [❄️ 冷却模式] 不快于每 10 秒一次
                    shouldUpdate = IsDueForUpdate(state, now, CoolingBackgroundIntervalSeconds);
                }
                else
                {
                    // [🔥 活跃模式] 不快于每 3 秒一次
                    shouldUpdate = IsDueForUpdate(state, now, ActiveBackgroundIntervalSeconds);
                }
            }

            // 执行更新
            if (shouldUpdate)
            {
                hw.Update();
                state.LastUpdateTimestamp = now;
                state.HasUpdate = true;
                // ★★★ [真实计数] 只有真的执行了 Update 才计数 ★★★
                RecordDeviceUpdate(hw, "Storage");

                // ★★★ 检查是否有流量，如果有，重置活跃计时器 ★★★
                bool hasTraffic = false;
                foreach (var s in hw.Sensors)
                {
                    if (s.SensorType == SensorType.Throughput && s.Value.HasValue && s.Value.Value > 1024) // > 1KB/s
                    {
                        hasTraffic = true;
                        break;
                    }
                }
                if (hasTraffic)
                {
                    state.LastActiveTimestamp = now;
                    state.HasActive = true;
                }
            }
        }

        /// <summary>
        /// 后台磁盘是否到达下一次允许更新的时间点。
        /// 从未更新过的设备允许第一次更新。
        /// </summary>
        private bool IsDueForUpdate(DiskState state, long now, double intervalSeconds)
        {
            if (!state.HasUpdate) return true;
            double elapsed = _time.GetElapsedTime(state.LastUpdateTimestamp, now).TotalSeconds;
            return elapsed >= intervalSeconds;
        }

        private DiskState GetOrCreateState(IHardware hw)
        {
            if (!_diskStates.TryGetValue(hw, out var state))
            {
                state = new DiskState
                {
                    // ★ 空闲计时从**首次被观测**起算（等价于旧实现的
                    //   `_diskLastActiveTime[hw] = DateTime.Now`）。
                    //   这一步很关键：没有它，从未观测到流量的磁盘（无 Throughput 传感器、
                    //   空盘、长期静默的数据盘）idleSeconds 会恒为 0，
                    //   永远落在「活跃」分支 → 每 3 秒被轮询一次，永远进不了冷却/深睡。
                    LastActiveTimestamp = _time.GetTimestamp(),
                    HasActive = true
                };
                _diskStates[hw] = state;
            }
            return state;
        }

        /// <summary>记录一次磁盘扫描时刻（单调时钟）。</summary>
        private void MarkDiskScanned()
        {
            _lastDiskScan = _time.GetTimestamp();
            _hasDiskScan = true;
        }

        /// <summary>距上次磁盘扫描是否还在 10 秒缓存期内（单调时钟判断）。</summary>
        private bool IsDiskScanFresh()
        {
            if (!_hasDiskScan) return false;
            return _time.GetElapsedTime(_lastDiskScan, _time.GetTimestamp()).TotalSeconds < 10;
        }

        /// <summary>
        /// 记录一次**真实发生**的设备更新。
        /// Key 格式与 HardwareMonitor.BuildDeviceKey 保持一致（"类型:名称"）。
        /// </summary>
        private void RecordDeviceUpdate(IHardware hw, string category)
        {
            var statistics = SamplingStatistics;
            if (statistics == null) return;
            statistics.RecordDeviceUpdate(hw.HardwareType + ":" + hw.Name, category);
        }

        // ===========================================================
        // 获取最佳磁盘数值 (已简化：Preferred 逻辑已移至 ValueProvider 静态缓存)
        // ===========================================================
        public float? GetBestValue(string key, Computer computer, Settings cfg, Dictionary<string, float> lastValidMap, object syncLock)
        {
            // 逻辑盘使用率独立于物理盘传感器，不能被物理盘的新鲜缓存提前返回。
            // 只有完整的 DISK.<盘符>.Used 才访问 DriveInfo。
            var parts = key.Split('.');
            if (parts.Length == 3 && parts[0] == "DISK" && parts[2] == "Used" &&
                parts[1].Length == 1 && char.IsAsciiLetter(parts[1][0]))
            {
                string driveLetter = parts[1]; // "C"
                string root = driveLetter + ":\\";

                // ★★★ 优先查缓存 ★★★
                // ★ 用 out var：TryGetValue 的 out 形参标注了 [MaybeNullWhen(false)]，
                //   交给编译器接管 null-state，避免把「可能为 null」的值写进非空变量（CS8600）。
                if (!_driveInfoCache.TryGetValue(root, out var di))
                {
                    try 
                    { 
                        di = new DriveInfo(root); 
                        _driveInfoCache[root] = di; // 存入缓存
                    } 
                    catch { return null; }
                }

                try
                {
                    // IsReady 不会产生 Volume 字符串垃圾
                    if (di.IsReady) return (100f - (float)((double)di.TotalFreeSpace / di.TotalSize * 100.0));
                }
                catch { return 0f; }
            }

            // ★ [F08a] 仅计数器模式：速度/活动率走 **Windows 计数器**，温度/SMART **缺失**。
            //   - 缺失 = 返回 null（界面显示 "--"），**绝不显示 0**，也绝不回退到上一代的旧温度；
            //   - 这里不读任何 LHM 存储传感器（仅计数器模式下硬件树里本来就没有存储设备）。
            if (_policy != null && !_policy.AllowsSmart)
            {
                if (key == "DISK.Temp") return null;
                if (key == "DISK.Read" || key == "DISK.Write" || key == "DISK.Activity")
                    return ReadCounterValue(key, cfg);
            }

            // 1. 运行时缓存 (针对自动选择模式)
            if (_cachedDiskHw != null)
            {
                // ★★★ 【修复 2】存活检查：防止持有僵尸对象的引用 ★★★
                if (!computer.Hardware.Contains(_cachedDiskHw))
                {
                    _cachedDiskHw = null;
                }
                else
                {
                    float? cachedVal = ReadDiskSensor(_cachedDiskHw, key, lastValidMap, syncLock);
                    // 有读写活动或冷却期内，直接返回
                    // ★★★ [新增] 温度支持 ★★★
                    if ((cachedVal.HasValue && cachedVal.Value > 0.1f) || key.Contains("Temp") || IsDiskScanFresh())
                        return cachedVal;
                }
            }
            // ★★★ [新增] B. 尝试启动时缓存 (Settings 记忆) ★★★
            if (_cachedDiskHw == null && !string.IsNullOrEmpty(cfg.LastAutoDisk))
            {
                var savedHw = FindDiskByConfig(computer, cfg.LastAutoDisk);
                if (savedHw != null)
                {
                    _cachedDiskHw = savedHw;
                    MarkDiskScanned();
                    return ReadDiskSensor(savedHw, key, lastValidMap, syncLock);
                }
            }

            // C. 全盘扫描
            string sysPrefix = "";
            try { sysPrefix = Path.GetPathRoot(Environment.SystemDirectory)?.Substring(0, 2) ?? ""; } catch { }

            IHardware? bestHw = null;
            double bestScore = double.MinValue;
            ISensor? bestTarget = null;

            foreach (var hw in computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage))
            {
                bool isSystem = !string.IsNullOrEmpty(sysPrefix) && (SensorMap.Has(hw.Name, sysPrefix) || hw.Sensors.Any(s => SensorMap.Has(s.Name, sysPrefix)));
                ISensor? read = null, write = null;
                foreach (var s in hw.Sensors)
                {
                    if (s.SensorType != SensorType.Throughput) continue;
                    if (SensorMap.Has(s.Name, "read")) read ??= s;
                    if (SensorMap.Has(s.Name, "write")) write ??= s;
                }
                if (read == null && write == null) continue;

                double score = (read?.Value ?? 0) + (write?.Value ?? 0);
                if (isSystem) score += 1e9; // 系统盘优先

                if (score > bestScore)
                {
                    bestScore = score;
                    bestHw = hw;
                    bestTarget = (key == "DISK.Read") ? read : write;
                }
            }

            // D. 更新缓存
            if (bestHw != null)
            {
                _cachedDiskHw = bestHw;
                MarkDiskScanned();
                
                // ★★★ [新增] 记住这次的选择 ★★★
                // ★ [F07] 这里**保持既有语义**（存显示名）：LastAutoDisk 只是"自动模式下的热缓存线索"，
                //   不是用户的选择（用户的选择在 PreferredDisk，按稳定身份匹配）。
                //   读回时走 FindDiskByConfig：优先身份，名称**唯一命中**才认 —— 同型号多盘不会张冠李戴。
                if (cfg.LastAutoDisk != bestHw.Name)
                {
                    cfg.LastAutoDisk = bestHw.Name;
                }
            }

            if (bestTarget?.Value is float v && !float.IsNaN(v))
            {
                lock (syncLock) lastValidMap[key] = v;
                return v;
            }
            
            // ★★★ [新增] 温度支持补漏 ★★★
            if (key == "DISK.Temp" && bestHw != null) return ReadDiskSensor(bestHw, key, lastValidMap, syncLock);

            lock (syncLock) { if (lastValidMap.TryGetValue(key, out var last)) return last; }
            return null;
        }

        /// <summary>
        /// [F07] 按配置里保存的取值找回磁盘。
        /// <para>★ 口径：稳定身份 → 运行时标识 → 显示名（旧配置的遗留值）。</para>
        /// <para>★ 同名多盘时，稳定身份/运行时标识能唯一定位；只剩显示名这一条路时**不猜**，
        /// 返回 null（宁可没有缓存，也不把 A 盘的数据挂到 B 盘上）。</para>
        /// </summary>
        private IHardware? FindDiskByConfig(Computer computer, string configValue)
        {
            var disks = computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage).ToList();

            var byStable = disks.Where(d => string.Equals(
                _identityResolver.Resolve(d, DeviceKind.Storage).StableId,
                configValue, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byStable.Count == 1) return byStable[0];

            var byRuntime = disks.Where(d => string.Equals(
                _identityResolver.Resolve(d, DeviceKind.Storage).RuntimeId,
                configValue, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byRuntime.Count == 1) return byRuntime[0];

            var byName = disks.Where(d =>
                string.Equals(d.Name, configValue, StringComparison.OrdinalIgnoreCase)).ToList();
            return byName.Count == 1 ? byName[0] : null;
        }

        /// <summary>
        /// 读 Windows 磁盘计数器（仅计数器模式下的速度/活动率来源）。
        /// <para>★ 用户关掉"优先使用系统计数器"时返回 null（缺失），**不伪造 0**。</para>
        /// </summary>
        private float? ReadCounterValue(string key, Settings cfg)
        {
            if (_counters == null) return null;
            if (!cfg.UseWinPerCounters) return null;

            switch (key)
            {
                case "DISK.Read": return _counters.GetDiskRead();
                case "DISK.Write": return _counters.GetDiskWrite();
                case "DISK.Activity": return _counters.GetDiskActive();
                default: return null;
            }
        }

        public static ISensor? FindBestTempSensor(IHardware hw)
        {
            ISensor? best = null;
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Temperature)
                {
                    // 排除干扰项
                    if (s.Name.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        s.Name.IndexOf("critical", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;

                    if (s.Name == "Temperature") return s;
                    if (best == null) best = s;
                }
            }
            return best;
        }

        private float? ReadDiskSensor(IHardware hw, string key, Dictionary<string, float> lastValidMap, object syncLock)
        {
            // ★★★ [新增] 温度支持 ★★★
            if (key == "DISK.Temp")
            {
                var best = FindBestTempSensor(hw);
                if (best != null) return SafeRead(best, key, lastValidMap, syncLock);
                return null;
            }

            foreach (var s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Throughput) continue;
                if (key == "DISK.Read" && SensorMap.Has(s.Name, "read")) return SafeRead(s, key, lastValidMap, syncLock);
                if (key == "DISK.Write" && SensorMap.Has(s.Name, "write")) return SafeRead(s, key, lastValidMap, syncLock);
            }
            return SafeRead(null, key, lastValidMap, syncLock);
        }

        private float? SafeRead(ISensor? s, string key, Dictionary<string, float> lastValidMap, object syncLock)
        {
            if (s?.Value is float v && !float.IsNaN(v))
            {
                lock (syncLock) lastValidMap[key] = v;
                return v;
            }
            lock (syncLock) { if (lastValidMap.TryGetValue(key, out var last)) return last; }
            return null;
        }
    }
}
