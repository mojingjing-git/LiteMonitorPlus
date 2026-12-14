using System;
using System.Collections.Generic;
using LiteMonitor.Core;

namespace LiteMonitor.Plugins
{
    /// <summary>
    /// 插件可视化状态与有界趋势样本存储（每序列最多 96 点，最多 32 条序列）。
    /// 由插件执行器在 <c>PluginPublicationLease</c> 租约下原子写入，并在插件停用/卸载时按所有权键清理。
    /// </summary>
    public sealed class PluginVisualStateStore : ITrendSeriesReader
    {
        public const int DefaultMaxSeries = 32;
        public const int DefaultCapacityPerSeries = 96;

        public static PluginVisualStateStore Instance { get; } = new();

        private readonly object _gate = new();
        private readonly Dictionary<string, PluginVisualState> _states = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Queue<double>> _series = new(StringComparer.OrdinalIgnoreCase);
        private readonly int _maxSeries;
        private readonly int _capacityPerSeries;

        public PluginVisualStateStore(
            int capacityPerSeries = DefaultCapacityPerSeries,
            int maxSeries = DefaultMaxSeries)
        {
            if (capacityPerSeries <= 0) throw new ArgumentOutOfRangeException(nameof(capacityPerSeries));
            if (maxSeries <= 0) throw new ArgumentOutOfRangeException(nameof(maxSeries));
            _capacityPerSeries = capacityPerSeries;
            _maxSeries = maxSeries;
        }

        public void SetState(string key, PluginVisualState state)
        {
            string normalized = NormalizeKey(key);
            if (normalized.Length == 0) return;

            lock (_gate)
            {
                _states[normalized] = state;

                if (state.EnableSparkline || state.Style == MetricVisualStyle.Sparkline)
                {
                    double? sample = state.Value.HasValue && double.IsFinite(state.Value.Value)
                        ? state.Value.Value
                        : state.EffectiveRatio.HasValue
                            ? state.EffectiveRatio.Value * 100.0
                            : null;
                    if (sample.HasValue)
                    {
                        if (!_series.TryGetValue(normalized, out Queue<double>? queue))
                        {
                            if (_series.Count >= _maxSeries)
                            {
                                return;
                            }
                            queue = new Queue<double>(_capacityPerSeries);
                            _series[normalized] = queue;
                        }

                        if (queue.Count >= _capacityPerSeries)
                        {
                            queue.Dequeue();
                        }

                        queue.Enqueue(sample.Value);
                    }
                }
            }
        }

        public bool TryGetState(string key, out PluginVisualState state)
        {
            string normalized = NormalizeKey(key);
            if (normalized.Length == 0)
            {
                state = default;
                return false;
            }

            lock (_gate)
            {
                return _states.TryGetValue(normalized, out state);
            }
        }

        public PluginVisualState? GetState(string key) =>
            TryGetState(key, out PluginVisualState state) ? state : null;

        public int CopyRecentValues(string metricKey, string? stableDeviceId, Span<double> destination)
        {
            if (destination.Length == 0) return 0;
            string normalized = NormalizeKey(metricKey);
            if (normalized.Length == 0) return 0;

            lock (_gate)
            {
                if (!_series.TryGetValue(normalized, out Queue<double>? queue) || queue.Count == 0)
                {
                    return 0;
                }

                int skip = Math.Max(0, queue.Count - destination.Length);
                int index = 0;
                int written = 0;
                foreach (double value in queue)
                {
                    if (index++ < skip) continue;
                    if (!double.IsFinite(value)) continue;
                    destination[written++] = value;
                    if (written >= destination.Length) break;
                }

                return written;
            }
        }

        public void RemoveByKeys(IEnumerable<string>? keys)
        {
            if (keys is null) return;

            lock (_gate)
            {
                foreach (string key in keys)
                {
                    string normalized = NormalizeKey(key);
                    if (normalized.Length == 0) continue;
                    _states.Remove(normalized);
                    _series.Remove(normalized);
                }
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _states.Clear();
                _series.Clear();
            }
        }

        public int StateCount
        {
            get
            {
                lock (_gate) return _states.Count;
            }
        }

        public int SeriesCount
        {
            get
            {
                lock (_gate) return _series.Count;
            }
        }

        private static string NormalizeKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;
            string trimmed = key.Trim();
            if (trimmed.StartsWith("DASH.", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(5);
            }

            return trimmed;
        }
    }
}
