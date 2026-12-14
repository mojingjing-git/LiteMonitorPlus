using System;

namespace LiteMonitor.Core
{
    /// <summary>
    /// 监控项与插件项的声明式可视化样式。
    /// </summary>
    public enum MetricVisualStyle
    {
        Auto = 0,
        Text = 1,
        Bar = 2,
        Ring = 3,
        Sparkline = 4,
        StatusBadge = 5
    }

    /// <summary>
    /// 插件输出的强类型可视化投影（由插件执行器在发布租约内原子写入，供面板、任务栏与 Web 消费）。
    /// </summary>
    public readonly record struct PluginVisualState(
        MetricVisualStyle Style,
        double? Value,
        double? Ratio,
        double? Min,
        double? Max,
        bool EnableSparkline,
        int? ColorStateOverride)
    {
        public double? EffectiveRatio
        {
            get
            {
                if (Ratio.HasValue && double.IsFinite(Ratio.Value))
                {
                    return Math.Clamp(Ratio.Value, 0.0, 1.0);
                }

                if (Value.HasValue && double.IsFinite(Value.Value) &&
                    Min.HasValue && Max.HasValue &&
                    double.IsFinite(Min.Value) && double.IsFinite(Max.Value) &&
                    Max.Value > Min.Value)
                {
                    return Math.Clamp((Value.Value - Min.Value) / (Max.Value - Min.Value), 0.0, 1.0);
                }

                return null;
            }
        }

        public bool SupportsMeterLayout =>
            Style is MetricVisualStyle.Bar or MetricVisualStyle.Ring
            || (Style == MetricVisualStyle.Auto && EffectiveRatio.HasValue);

        public static MetricVisualStyle ParseStyle(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return MetricVisualStyle.Auto;

            return raw.Trim().ToLowerInvariant() switch
            {
                "text" or "label" => MetricVisualStyle.Text,
                "bar" or "progress" => MetricVisualStyle.Bar,
                "ring" or "gauge" or "arc" => MetricVisualStyle.Ring,
                "sparkline" or "chart" or "line" => MetricVisualStyle.Sparkline,
                "badge" or "status" or "status_badge" => MetricVisualStyle.StatusBadge,
                _ => MetricVisualStyle.Auto
            };
        }

        public static string FormatStyleToken(MetricVisualStyle style) =>
            style switch
            {
                MetricVisualStyle.Text => "text",
                MetricVisualStyle.Bar => "bar",
                MetricVisualStyle.Ring => "ring",
                MetricVisualStyle.Sparkline => "sparkline",
                MetricVisualStyle.StatusBadge => "badge",
                _ => "auto"
            };
    }

    /// <summary>
    /// 统一短时趋势读取契约，供主面板 GPU Sparkline、内联趋势图与任务栏 D2D 迷你曲线共享消费。
    /// 硬件趋势缓冲与插件趋势存储均实现本接口。
    /// </summary>
    public interface ITrendSeriesReader
    {
        int CopyRecentValues(string metricKey, string? stableDeviceId, Span<double> destination);
    }
}
