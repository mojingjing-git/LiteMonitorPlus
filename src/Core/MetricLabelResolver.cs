using System;
using System.Collections.Concurrent;
using System.Threading;

namespace LiteMonitor.src.Core
{
    public static class MetricLabelResolver
    {
        /// <summary>
        /// 组合根注入的运行时动态标签查询委托（例如 InfoService.Instance.GetValue）。
        /// 未注入时安全返回空串，确保 Core 层不反向依赖 SystemServices。
        /// </summary>
        public static Func<string, string?>? DefaultRuntimeLabelResolver { get; set; }
        private static int _invalidationGeneration;
        private sealed record GpuLabelCacheSnapshot(int Generation, ConcurrentDictionary<(string Key, bool SplitPerCard, bool IsShort), string?> Entries);
        private static volatile GpuLabelCacheSnapshot _gpuLabelCache = new(0, new ConcurrentDictionary<(string Key, bool SplitPerCard, bool IsShort), string?>());

        internal static void InvalidateCache() => Interlocked.Increment(ref _invalidationGeneration);

        private static ConcurrentDictionary<(string Key, bool SplitPerCard, bool IsShort), string?> GetCacheEntries()
        {
            int gen = Volatile.Read(ref _invalidationGeneration);
            GpuLabelCacheSnapshot snapshot = _gpuLabelCache;
            if (snapshot.Generation == gen) return snapshot.Entries;

            var next = new GpuLabelCacheSnapshot(gen, new ConcurrentDictionary<(string Key, bool SplitPerCard, bool IsShort), string?>());
            _gpuLabelCache = next;
            return next.Entries;
        }

        /// <summary>
        /// 统一解析监控项的主标签 (Name)
        /// 优先级：UserLabel > InfoService(Runtime) > DynamicLabel(Config)
        /// </summary>
        public static string ResolveLabel(MonitorItemConfig? config)
        {
            if (config == null) return "";

            // 1. 用户自定义 (最高优先级)
            if (!string.IsNullOrEmpty(config.UserLabel)) 
                return config.UserLabel;

            // 2. [多显卡] 显卡项的标签
            if (config.Key.StartsWith(GpuKey.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                var cache = GetCacheEntries();
                var cacheKey = (config.Key, GpuGroupPolicy.SplitPerCard, false);
                if (!cache.TryGetValue(cacheKey, out string? cachedGpuLabel))
                {
                    cachedGpuLabel = ComputeGpuLabel(config.Key);
                    cache[cacheKey] = cachedGpuLabel;
                }
                if (cachedGpuLabel != null) return cachedGpuLabel;
            }

            // 3. 运行时动态注入 (高优先级)
            string dynKey = !string.IsNullOrEmpty(config.CachedPropLabelKey) 
                ? config.CachedPropLabelKey 
                : "PROP.Label." + config.Key;

            string dynVal = DefaultRuntimeLabelResolver?.Invoke(dynKey) ?? "";
            
            if (!string.IsNullOrEmpty(dynVal)) 
                return dynVal;

            // 3. 配置中的动态标签 (中优先级)
            if (!string.IsNullOrEmpty(config.DynamicLabel)) 
                return config.DynamicLabel;

            // 4. 默认/失败
            return ""; 
        }

        private static string? ComputeGpuLabel(string key)
        {
            if (!GpuKey.TryParse(key, out int gpuIndex, out string metric)) return null;

            string baseKey = GpuKey.BaseKey(metric);
            string baseLabel = LanguageManager.T(UIUtils.Intern("Items." + baseKey));
            bool translated = !string.Equals(baseLabel, baseKey, StringComparison.Ordinal);

            if (GpuGroupPolicy.SplitPerCard)
            {
                return translated ? StripGpuPrefix(baseLabel) : null;
            }

            string shortName = GpuRegistry.GetShortName(gpuIndex);
            return !string.IsNullOrEmpty(shortName)
                ? $"{shortName} {StripGpuPrefix(baseLabel)}".Trim()
                : null;
        }

        /// <summary>
        /// 统一解析监控项的简略标签 (Taskbar)
        /// 优先级：TaskbarLabel > InfoService(Runtime) > DynamicTaskbarLabel(Config)
        /// </summary>
        public static string ResolveShortLabel(MonitorItemConfig? config)
        {
            if (config == null) return "";

            // 1. 用户自定义
            if (!string.IsNullOrEmpty(config.TaskbarLabel)) 
                return config.TaskbarLabel;

            // GPU 短标签同时标出显卡简称与指标类型（负载、温度、显存、频率、功耗、风扇）。
            if (config.Key.StartsWith(GpuKey.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                var cache = GetCacheEntries();
                var cacheKey = (config.Key, GpuGroupPolicy.SplitPerCard, true);
                if (!cache.TryGetValue(cacheKey, out string? cachedShort))
                {
                    cachedShort = ComputeGpuShortLabel(config.Key);
                    cache[cacheKey] = cachedShort;
                }
                if (cachedShort != null) return cachedShort;
            }

            // 3. 运行时动态注入
            string dynKey = !string.IsNullOrEmpty(config.CachedPropShortLabelKey)
                ? config.CachedPropShortLabelKey
                : "PROP.ShortLabel." + config.Key;
            
            string dynVal = DefaultRuntimeLabelResolver?.Invoke(dynKey) ?? "";
            if (!string.IsNullOrEmpty(dynVal)) 
                return dynVal;

            // 4. 配置中的动态标签
            if (!string.IsNullOrEmpty(config.DynamicTaskbarLabel)) 
                return config.DynamicTaskbarLabel;

            return "";
        }

        private static string? ComputeGpuShortLabel(string key)
        {
            if (!GpuKey.TryParse(key, out int gpuIndex, out string metric)) return null;
            string shortName = GpuRegistry.GetShortName(gpuIndex);
            string baseKey = GpuKey.BaseKey(metric);
            string label = LanguageManager.T(UIUtils.Intern("Short." + baseKey));
            if (!string.IsNullOrWhiteSpace(label) && !string.Equals(label, baseKey, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(shortName)) return label;
                string metricLabel = label.EndsWith(" GPU", StringComparison.OrdinalIgnoreCase)
                    ? label[..^4].TrimEnd()
                    : StripGpuPrefix(label);
                return $"{shortName} {metricLabel}".Trim();
            }
            return !string.IsNullOrEmpty(shortName) ? shortName : null;
        }

        /// <summary>
        /// 生成「旧行为」下显卡项的自动标签: "&lt;显卡简称&gt; &lt;指标名&gt;", 如 "3080 Ti 温度"。
        ///
        /// 用途: 旧行为下设置页会把这个自动标签固化进 UserLabel (见 MonitorItemRow.SyncToConfig),
        /// 而 UserLabel 优先级最高 —— 按卡拆组后组标题已经承担了「这是哪张卡」的职责,
        /// 再留着这个前缀就会让面板重新出现重复的显卡型号。
        /// 所以用它来识别「被固化的旧式自动名」, 迁移时清掉。
        ///
        /// 返回空串 = 该项不是显卡项, 或者显卡简称还没就绪 (无法构造旧式自动名)。
        /// </summary>
        public static string BuildLegacyAutoLabel(MonitorItemConfig config)
        {
            if (config == null) return "";
            if (!GpuKey.TryParse(config.Key, out int gpuIndex, out string metric)) return "";

            string shortName = GpuRegistry.GetShortName(gpuIndex);
            if (string.IsNullOrEmpty(shortName)) return "";

            string baseLabel = LanguageManager.GetOriginal(UIUtils.Intern("Items." + GpuKey.BaseKey(metric)));
            if (string.IsNullOrEmpty(baseLabel)) return "";
            return $"{shortName} {StripGpuPrefix(baseLabel)}".Trim();
        }

        /// <summary>
        /// 去掉基础标签里的 "GPU" 前缀, 避免拼成 "3080 Ti GPU温度"。
        /// "GPU温度" -> "温度" ; "GPU Load" -> "Load" ; "显存占用" -> "显存占用"
        /// </summary>
        private static string StripGpuPrefix(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "";
            string t = label.Trim();
            if (t.StartsWith("GPU", StringComparison.OrdinalIgnoreCase))
            {
                t = t.Substring(3).Trim();
            }
            return t.Length > 0 ? t : label.Trim();
        }
    }
}