using System.Linq;
using LiteMonitor.Core.Actions.Services; // 模块服务与差异类型(P-B3 阶段一)
using LiteMonitor.src.Core;
using System.Reflection;
using System.Collections.Generic;
namespace LiteMonitor.src.Core.Actions
{
    /// <summary>
    /// 封装所有修改 Settings 对象的逻辑。
    /// 支持草稿/提交 (Draft/Commit) 架构。
    /// 使用反射的简化版本。
    /// </summary>
    public static class SettingsChanger
    {
        /// <summary>
        /// 使用反射将草稿设置 (Draft) 合并到实时设置 (Live) 中。
        /// 保留在黑名单中定义的仅运行时属性。
        /// </summary>
        public static void Merge(Settings live, Settings draft)
        {
            if (live == null || draft == null) return;

            // 不应被草稿覆盖的属性黑名单 (运行时数据)
            //这些值由后台逻辑自动更新。如果不在黑名单中，当你打开设置窗口时（Draft 状态）它们可能已经发生了变化
            var runtimeProps = new HashSet<string>
            {
                
                // 其他运行时状态
                "LastAutoNetwork", "LastAutoDisk",
                "ScreenDevice", "MaxLimitTipShown",
                
                // 流量统计 (累加值)
                "TotalUpload", "TotalDownload",
                "SessionUploadBytes", "SessionDownloadBytes",
                
                // 时间戳
                "LastAutoSaveTime", "LastAlertTime"
            };

            var props = typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var p in props)
            {
                if (!p.CanWrite || !p.CanRead) continue;
                
                // 1. 跳过黑名单中的运行时属性
                if (runtimeProps.Contains(p.Name)) continue;
                
                // 2. 特殊处理集合类型
                if (p.Name == "MonitorItems")
                {
                    UpdateMonitorList(live, draft.MonitorItems, draft.HorizontalFollowsTaskbar);
                    continue;
                }
                if (p.Name == "PluginInstances")
                {
                    // 使用内存克隆选项进行深拷贝，断开引用且不触碰 DPAPI 加密。
                    var json = System.Text.Json.JsonSerializer.Serialize(draft.PluginInstances, SettingsJsonCloning.MemoryCloneOptions);
                    live.PluginInstances = System.Text.Json.JsonSerializer.Deserialize<List<PluginInstanceConfig>>(json, SettingsJsonCloning.MemoryCloneOptions) ?? new List<PluginInstanceConfig>();
                    continue;
                }
                if (p.Name == "Thresholds")
                {
                    CopyThresholds(live, draft.Thresholds);
                    continue;
                }
                // 3. 特殊处理字典类型
                 if (p.Name == "GroupAliases")
                {
                     live.GroupAliases = new Dictionary<string, string>(draft.GroupAliases);
                     continue;
                }

                // 3. 默认：直接复制
                // 处理所有 bool, int, string, enum 等类型
                var val = p.GetValue(draft);
                p.SetValue(live, val);
            }
        }

        private static void CopyThresholds(Settings target, ThresholdsSet? source)
        {
            target.Thresholds ??= new ThresholdsSet();
            if (source == null) return;

            CopyValueRange(target.Thresholds.Load ??= new ValueRange(), source.Load);
            CopyValueRange(target.Thresholds.Temp ??= new ValueRange(), source.Temp);
            CopyValueRange(target.Thresholds.DiskIOMB ??= new ValueRange(), source.DiskIOMB);
            CopyValueRange(target.Thresholds.NetUpMB ??= new ValueRange(), source.NetUpMB);
            CopyValueRange(target.Thresholds.NetDownMB ??= new ValueRange(), source.NetDownMB);
            CopyValueRange(target.Thresholds.DataUpMB ??= new ValueRange(), source.DataUpMB);
            CopyValueRange(target.Thresholds.DataDownMB ??= new ValueRange(), source.DataDownMB);
        }

        private static void CopyValueRange(ValueRange target, ValueRange? source)
        {
            if (source == null) return;
            target.Warn = source.Warn;
            target.Crit = source.Crit;
        }

        /// <summary>
        /// 基于 UI 的工作列表更新目标 Settings 对象中的 MonitorItems 列表。
        /// 处理合并逻辑以保留动态属性 (如 DynamicLabel)。
        /// </summary>
        public static void UpdateMonitorList(Settings target, List<MonitorItemConfig> workingList, bool horizontalFollowsTaskbar)
        {
            if (target == null || workingList == null) return;

            target.HorizontalFollowsTaskbar = horizontalFollowsTaskbar;

            // ★★★ 1. 强类型深拷贝 Draft 列表，断开引用并消除 JSON 往返分配 ★★★
            var safeWorkingList = new List<MonitorItemConfig>(workingList.Count);
            foreach (var src in workingList)
            {
                if (src == null) continue;
                safeWorkingList.Add(CloneMonitorItemConfig(src));
            }

            // ★★★ 2. 恢复运行时状态 (Dynamic Labels) ★★★
            var liveMap = target.MonitorItems.ToDictionary(x => x.Key);
            foreach (var item in safeWorkingList)
            {
                if (liveMap.TryGetValue(item.Key, out var liveItem))
                {
                    item.DynamicLabel = liveItem.DynamicLabel;
                    item.DynamicTaskbarLabel = liveItem.DynamicTaskbarLabel;
                }
            }

            // 合并逻辑
            var activeKeys = new HashSet<string>(target.MonitorItems.Select(x => x.Key));
            
            // 3. 获取配置中存在的项 (保留 UI 排序/更改)
            var mergedList = safeWorkingList.Where(x => activeKeys.Contains(x.Key)).ToList();

            // 4. 添加配置中出现但工作列表中缺失的新项 
            var workingKeys = new HashSet<string>(safeWorkingList.Select(x => x.Key));
            var newItems = target.MonitorItems.Where(x => !workingKeys.Contains(x.Key)).ToList();
            
            if (newItems.Count > 0)
            {
                mergedList.AddRange(newItems);
            }
            
            target.MonitorItems = mergedList;
        }

        private static MonitorItemConfig CloneMonitorItemConfig(MonitorItemConfig src) => new()
        {
            Key = src.Key,
            UserLabel = src.UserLabel,
            TaskbarLabel = src.TaskbarLabel,
            DynamicLabel = src.DynamicLabel,
            DynamicTaskbarLabel = src.DynamicTaskbarLabel,
            UnitPanel = src.UnitPanel,
            UnitTaskbar = src.UnitTaskbar,
            VisibleInPanel = src.VisibleInPanel,
            VisibleInTaskbar = src.VisibleInTaskbar,
            SortIndex = src.SortIndex,
            TaskbarSortIndex = src.TaskbarSortIndex
        };

        /// <summary>
        /// 在应用设置后，将 Live 环境的最新监控项（包含插件生成的新项）回写同步到 Draft。
        /// 必须处理深拷贝和动态属性的恢复。
        /// </summary>
        public static void RebaseDraftMonitorItems(Settings live, Settings draft)
        {
            if (live?.MonitorItems == null || draft == null) return;

            // 1. 通过序列化进行深拷贝，断开引用关联
            // 注意：这会丢失 [JsonIgnore] 的动态属性
            var json = System.Text.Json.JsonSerializer.Serialize(live.MonitorItems);
            var newItems = System.Text.Json.JsonSerializer.Deserialize<List<MonitorItemConfig>>(json) 
                           ?? new List<MonitorItemConfig>();

            // 2. 恢复动态属性 (Runtime State)
            // 因为 Draft 是给 UI 用的，必须包含当前的显示名称
            var liveMap = live.MonitorItems.ToDictionary(x => x.Key);
            
            foreach (var item in newItems)
            {
                if (liveMap.TryGetValue(item.Key, out var liveItem))
                {
                    item.DynamicLabel = liveItem.DynamicLabel;
                    item.DynamicTaskbarLabel = liveItem.DynamicTaskbarLabel;
                }
            }

            draft.MonitorItems = newItems;
        }
        
        /// <summary>
        /// 向设置中添加新的插件实例。
        /// </summary>
        public static void AddPlugin(Settings target, PluginInstanceConfig plugin)
        {
            if (target == null || plugin == null) return;
            target.PluginInstances.Add(plugin);
        }

        /// <summary>
        /// 从设置中移除插件实例。
        /// </summary>
        public static void RemovePlugin(Settings target, PluginInstanceConfig plugin)
        {
            if (target == null || plugin == null) return;
            target.PluginInstances.Remove(plugin);
        }

        // ── P-B3 阶段一：差异清单（纯计算，不改任何既有行为）──────────────────────
        // 供设置应用编排"只重配受影响模块"（Plan B §4.2）；与 Merge 共用运行时黑名单。

        /// <summary>采样相关字段：触发硬件重配（颜色/语言变化不在此列——它们不应触发硬件重建）。</summary>
        private static readonly HashSet<string> SamplingFields = new()
        {
            "RefreshMs", "ControllerProbeMode", "DiskProbeMode", "MonitorItems", "HorizontalFollowsTaskbar",
        };

        /// <summary>Web 相关字段：单独重启监听（含全部监听范围、反向代理与口令哈希字段）。</summary>
        private static readonly HashSet<string> WebFields = new()
        {
            "WebServerEnabled", "WebServerPort",
            "WebServerPassword", "WebServerPasswordHash", "WebServerPasswordSalt",
            "WebServerBindMode", "WebServerLanAddresses", "WebServerAllowedOrigins",
            "WebServerAllowedHosts", "WebServerTrustedProxies",
            "WebServerTrustProxyHeaders", "WebServerRemoteControlEnabled",
        };

        /// <summary>外观相关字段：主题/语言/布局重绘，不触碰硬件。</summary>
        private static readonly HashSet<string> AppearanceFields = new()
        {
            "Skin", "Language", "SettingThemeMode",
            "PanelLayoutMode", "MetricCardStyle",
            "PowerMode", "AutoEcoOnFullscreen", "FullscreenAutoScenarioId",
        };

        /// <summary>插件相关字段。</summary>
        private static readonly HashSet<string> PluginFields = new()
        {
            "PluginInstances", "MarketPlugins", "Themes",
        };

        /// <summary>
        /// 计算 live → draft 的字段差异并按模块归属分类。
        /// 复杂类型（列表/对象）用 JSON 序列化比较保证语义等价；运行时黑名单字段不算差异。
        /// </summary>
        public static List<SettingsFieldDiff> ComputeDiff(Settings live, Settings draft)
        {
            var diffs = new List<SettingsFieldDiff>();
            if (live == null || draft == null) return diffs;

            var runtimeProps = RuntimePropertyBlacklist();
            var props = typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var p in props)
            {
                if (!p.CanWrite || !p.CanRead) continue;
                if (runtimeProps.Contains(p.Name)) continue;

                object? liveVal = p.Name == nameof(Settings.WebServerPasswordHash)
                    ? live.StoredWebPasswordHash
                    : p.GetValue(live);
                object? draftVal = p.Name == nameof(Settings.WebServerPasswordHash)
                    ? draft.StoredWebPasswordHash
                    : p.GetValue(draft);
                if (ValuesEqual(liveVal, draftVal)) continue;

                diffs.Add(new SettingsFieldDiff(p.Name, Classify(p.Name)));
            }
            return diffs;
        }

        internal static SettingsModule Classify(string field)
        {
            if (SamplingFields.Contains(field)) return SettingsModule.Sampling;
            if (WebFields.Contains(field)) return SettingsModule.WebServer;
            if (AppearanceFields.Contains(field)) return SettingsModule.Appearance;
            if (PluginFields.Contains(field)) return SettingsModule.Plugins;
            if (field.StartsWith("Taskbar", StringComparison.OrdinalIgnoreCase)) return SettingsModule.Taskbar;
            return SettingsModule.Other;
        }

        private static bool ValuesEqual(object? a, object? b)
        {
            if (a is null && b is null) return true;
            if (a is null || b is null) return false;
            var t = a.GetType();
            if (t.IsPrimitive || t == typeof(string) || t.IsEnum) return Equals(a, b);
            try
            {
                var ja = System.Text.Json.JsonSerializer.Serialize(a, SettingsJsonCloning.MemoryCloneOptions);
                var jb = System.Text.Json.JsonSerializer.Serialize(b, SettingsJsonCloning.MemoryCloneOptions);
                return string.Equals(ja, jb, StringComparison.Ordinal);
            }
            catch
            {
                return Equals(a, b);
            }
        }

        private static HashSet<string> RuntimePropertyBlacklist() => new()
        {
            "LastAutoNetwork", "LastAutoDisk",
            "ScreenDevice", "MaxLimitTipShown",
            "TotalUpload", "TotalDownload",
            "SessionUploadBytes", "SessionDownloadBytes",
            "LastAutoSaveTime", "LastAlertTime",
            // R7：内存口令为 [JsonIgnore] 运行态——CloneForDiff 的持久化 JSON 往返拿不到它，
            // 拿它做差异比较必然产生幻影差异（空保存被误判成 Web 变更）。真实凭据变更
            // 由应用编排（AppActions.ApplySettingsSelectively）在快照外显式比对触发。
            "WebServerPassword",
        };
    }
}
