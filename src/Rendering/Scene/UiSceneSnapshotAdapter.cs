using System.Collections.Immutable;
using System.Globalization;
using LiteMonitor.Core;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Trends;

namespace LiteMonitor.Rendering.Scene;

public static class UiSceneSnapshotAdapter
{
    public static SceneSnapshot Build(
        IReadOnlyList<GroupLayoutInfo> groups,
        RenderGenerations generations,
        Rectangle clientBounds,
        int dpi,
        bool isHorizontal = false,
        IReadOnlyList<SceneNotice>? notices = null,
        double groupTitleOffset = 6,
        ShortTermTrendBuffer? trendBuffer = null,
        ITrendSeriesReader? secondaryTrendReader = null,
        GroupHeaderPlacement? headerPlacementOverride = null,
        string? metricCardStyle = null,
        string? hoveredMetricId = null,
        string? expandedMetricId = null,
        ITrendSeriesReader? interactionTrendReader = null)
    {
        ArgumentNullException.ThrowIfNull(groups);

        List<SceneSourceGroup> sourceGroups = new(groups.Count);
        foreach (GroupLayoutInfo group in groups)
        {
            List<SceneSourceMetric> metrics = new(group.Items?.Count ?? 0);
            if (group.Items is not null)
            {
                foreach (MetricItem item in group.Items)
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Key))
                    {
                        continue;
                    }

                    metrics.Add(ToSourceMetric(item, isHorizontal, trendBuffer: trendBuffer, secondaryTrendReader: secondaryTrendReader));
                }
            }

            Rectangle bounds = group.Bounds;
            sourceGroups.Add(new SceneSourceGroup(
                group.GroupName,
                string.IsNullOrWhiteSpace(group.Label) ? group.GroupName : group.Label,
                new LogicalRect(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                metrics)
            {
                TitleOffset = groupTitleOffset
            });
        }

        SceneSnapshot snapshot = SceneSnapshotBuilder.Build(
            generations,
            clientBounds.Width,
            clientBounds.Height,
            dpi,
            sourceGroups,
            notices);

        ITrendSeriesReader? statsSource = interactionTrendReader ?? trendBuffer;
        string? hoveredSummary = null;
        if (!string.IsNullOrWhiteSpace(hoveredMetricId))
        {
            hoveredSummary = BuildTrendSummaryText(hoveredMetricId, statsSource, secondaryTrendReader, maxSamples: 60, compact: true);
        }

        ImmutableArray<double> expandedValues = ImmutableArray<double>.Empty;
        string? expandedSummary = null;
        if (!string.IsNullOrWhiteSpace(expandedMetricId))
        {
            expandedValues = ExtractNormalizedSeries(expandedMetricId, statsSource, secondaryTrendReader, maxSamples: 90, out expandedSummary);
        }

        return snapshot with
        {
            HeaderPlacementOverride = headerPlacementOverride,
            MetricCardStyle = string.IsNullOrWhiteSpace(metricCardStyle) ? "Auto" : metricCardStyle,
            HoveredMetricId = hoveredMetricId,
            HoveredSummaryText = hoveredSummary,
            ExpandedMetricId = expandedMetricId,
            ExpandedTrendValues = expandedValues,
            ExpandedTrendSummaryText = expandedSummary
        };
    }

    public static SceneSnapshot BuildHorizontal(
        IReadOnlyList<Column> columns,
        RenderGenerations generations,
        Rectangle clientBounds,
        int dpi,
        IReadOnlyList<SceneNotice>? notices = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        List<SceneSourceGroup> groups = new(columns.Count);
        for (int index = 0; index < columns.Count; index++)
        {
            Column column = columns[index];
            List<SceneSourceMetric> metrics = new(2);
            if (column.Top is not null &&
                !string.IsNullOrWhiteSpace(column.Top.Key))
            {
                metrics.Add(ToSourceMetric(
                    column.Top,
                    isHorizontal: true,
                    column.BoundsTop,
                    horizontalLabelWidth: column.TopLabelWidth,
                    horizontalValueWidth: column.TopValueWidth));
            }

            if (column.Bottom is not null &&
                !string.IsNullOrWhiteSpace(column.Bottom.Key))
            {
                metrics.Add(ToSourceMetric(
                    column.Bottom,
                    isHorizontal: true,
                    column.BoundsBottom.IsEmpty ? column.BoundsTop : column.BoundsBottom,
                    horizontalLabelWidth: column.BottomLabelWidth,
                    horizontalValueWidth: column.BottomValueWidth));
            }

            Rectangle bounds = column.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0 || metrics.Count == 0)
            {
                continue;
            }

            string stableId =
                $"hx:{index}:{column.Top?.Key ?? column.Bottom?.Key ?? "empty"}";
            string title = ResolveHorizontalLabel(column.Top) ?? ResolveHorizontalLabel(column.Bottom) ?? string.Empty;
            groups.Add(new SceneSourceGroup(
                stableId,
                title,
                new LogicalRect(
                    bounds.X,
                    bounds.Y,
                    bounds.Width,
                    bounds.Height),
                metrics));
        }

        return SceneSnapshotBuilder.Build(
            generations,
            clientBounds.Width,
            clientBounds.Height,
            dpi,
            groups,
            notices);
    }

    private static SceneSourceMetric ToSourceMetric(
        MetricItem item,
        bool isHorizontal,
        Rectangle horizontalRow = default,
        ShortTermTrendBuffer? trendBuffer = null,
        ITrendSeriesReader? secondaryTrendReader = null,
        int horizontalLabelWidth = 0,
        int horizontalValueWidth = 0)
    {
        MetricRowGeometry? geometry = isHorizontal
            ? (horizontalRow.Width > 0 && horizontalRow.Height > 0
                ? HorizontalGeometry(horizontalRow, horizontalLabelWidth, horizontalValueWidth)
                : null)
            : VerticalGeometry(item);
        string formatted = item.GetFormattedText(isHorizontal) ?? string.Empty;
        string value = item.CachedValueText ?? string.Empty;
        string unit = item.CachedUnitText ?? string.Empty;
        if (string.IsNullOrEmpty(value))
        {
            value = formatted;
        }

        bool missing = !item.Value.HasValue && string.IsNullOrEmpty(item.TextValue);
        string label = isHorizontal
            ? (ResolveHorizontalLabel(item) ?? string.Empty)
            : item.Label;
        ImmutableArray<double> trend = ExtractNormalizedTrend(item, trendBuffer, secondaryTrendReader);
        return new SceneSourceMetric(
            item.Key,
            label,
            missing ? item.HardwarePresentation?.StatusText ?? "--" : value,
            missing ? string.Empty : unit,
            missing ? null : item.CachedPercent,
            MapStatus(item.CachedColorState, missing),
            missing,
            trend)
        {
            PresentationStyle = item.Style switch
            {
                MetricRenderStyle.TwoColumn => MetricRowPresentationStyle.TwoColumn,
                MetricRenderStyle.TextOnly => MetricRowPresentationStyle.TextOnly,
                _ => MetricRowPresentationStyle.StandardBar
            },
            PreferredVisualStyle = item.VisualStyle,
            Geometry = geometry
        };
    }

    private static ImmutableArray<double> ExtractNormalizedTrend(
        MetricItem item,
        ShortTermTrendBuffer? trendBuffer,
        ITrendSeriesReader? secondaryTrendReader)
    {
        if (string.IsNullOrWhiteSpace(item.Key))
        {
            return ImmutableArray<double>.Empty;
        }

        Span<double> raw = stackalloc double[24];
        int count = trendBuffer?.CopyRecentValues(item.Key, stableDeviceId: null, raw) ?? 0;
        if (count < 2 && secondaryTrendReader is not null)
        {
            count = secondaryTrendReader.CopyRecentValues(item.Key, stableDeviceId: null, raw);
        }
        if (count < 2)
        {
            return ImmutableArray<double>.Empty;
        }

        // 百分比类与温度类指标优先按稳定语义刻度归一化，其余指标按窗口动态范围归一化
        string upperKey = item.Key.ToUpperInvariant();
        bool isPercentOrTemp = upperKey.Contains("LOAD") || upperKey.Contains("TEMP") || upperKey.Contains("PERCENT");
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            if (raw[i] < min) min = raw[i];
            if (raw[i] > max) max = raw[i];
        }

        double lo = isPercentOrTemp ? 0.0 : min;
        double hi = isPercentOrTemp ? Math.Max(100.0, max) : Math.Max(min + 1e-3, max);
        double span = Math.Max(1e-3, hi - lo);

        ImmutableArray<double>.Builder builder = ImmutableArray.CreateBuilder<double>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(Math.Clamp((raw[i] - lo) / span, 0.0, 1.0));
        }

        return builder.MoveToImmutable();
    }

    private static MetricRowGeometry? VerticalGeometry(MetricItem item)
    {
        if (item.Bounds.Width <= 0 || item.Bounds.Height <= 0)
        {
            return null;
        }

        return new MetricRowGeometry(
            item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height,
            item.LabelRect.X, item.LabelRect.Y, item.LabelRect.Width, item.LabelRect.Height,
            item.ValueRect.X, item.ValueRect.Y, item.ValueRect.Width, item.ValueRect.Height,
            item.BarRect.X, item.BarRect.Y, item.BarRect.Width, item.BarRect.Height)
        {
            ExtraX = item.ExpandedTrendRect.X,
            ExtraY = item.ExpandedTrendRect.Y,
            ExtraWidth = item.ExpandedTrendRect.Width,
            ExtraHeight = item.ExpandedTrendRect.Height
        };
    }

    private static string? BuildTrendSummaryText(
        string metricKey,
        ITrendSeriesReader? primary,
        ITrendSeriesReader? secondary,
        int maxSamples,
        bool compact)
    {
        Span<double> raw = stackalloc double[maxSamples];
        int count = primary?.CopyRecentValues(metricKey, null, raw) ?? 0;
        if (count < 2 && secondary is not null)
        {
            count = secondary.CopyRecentValues(metricKey, null, raw);
        }
        if (count < 2)
        {
            return null;
        }

        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            double v = raw[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }

        double avg = sum / count;
        string fmt = compact ? "F0" : (max >= 100 ? "F0" : "F1");
        string minS = min.ToString(fmt, CultureInfo.InvariantCulture);
        string avgS = avg.ToString(fmt, CultureInfo.InvariantCulture);
        string maxS = max.ToString(fmt, CultureInfo.InvariantCulture);
        return compact
            ? $"↓{minS} · ~{avgS} · ↑{maxS}"
            : $"90s  MIN {minS} · AVG {avgS} · PEAK {maxS}";
    }

    private static ImmutableArray<double> ExtractNormalizedSeries(
        string metricKey,
        ITrendSeriesReader? primary,
        ITrendSeriesReader? secondary,
        int maxSamples,
        out string? summaryText)
    {
        Span<double> raw = stackalloc double[maxSamples];
        int count = primary?.CopyRecentValues(metricKey, null, raw) ?? 0;
        if (count < 2 && secondary is not null)
        {
            count = secondary.CopyRecentValues(metricKey, null, raw);
        }

        if (count < 2)
        {
            summaryText = "90s  COLLECTING...";
            return ImmutableArray<double>.Empty;
        }

        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            double v = raw[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }

        double avg = sum / count;
        string fmt = max >= 100 ? "F0" : "F1";
        summaryText = $"90s  MIN {min.ToString(fmt, CultureInfo.InvariantCulture)} · AVG {avg.ToString(fmt, CultureInfo.InvariantCulture)} · PEAK {max.ToString(fmt, CultureInfo.InvariantCulture)}";

        string upperKey = metricKey.ToUpperInvariant();
        bool isPercentOrTemp = upperKey.Contains("LOAD") || upperKey.Contains("TEMP") || upperKey.Contains("PERCENT");
        double lo = isPercentOrTemp ? 0.0 : min;
        double hi = isPercentOrTemp ? Math.Max(100.0, max) : Math.Max(min + 1e-3, max);
        double span = Math.Max(1e-3, hi - lo);

        ImmutableArray<double>.Builder builder = ImmutableArray.CreateBuilder<double>(count);
        for (int i = 0; i < count; i++)
        {
            builder.Add(Math.Clamp((raw[i] - lo) / span, 0.0, 1.0));
        }

        return builder.MoveToImmutable();
    }

    private static string? ResolveHorizontalLabel(MetricItem? item)
    {
        if (item is null)
        {
            return null;
        }

        // 横屏沿用与 HorizontalLayout.MeasureMetricItem 相同的短标签与隐藏规则：
        // ShortLabel 为空或单个空格表示隐藏标签（如纯文本 IP / Dashboard 项）。
        if (string.IsNullOrEmpty(item.ShortLabel) || item.ShortLabel == " ")
        {
            return string.Empty;
        }

        return item.ShortLabel;
    }

    private static MetricRowGeometry HorizontalGeometry(Rectangle row, int labelWidth, int valueWidth)
    {
        if (labelWidth > 0 && valueWidth > 0)
        {
            return new MetricRowGeometry(
                row.X, row.Y, row.Width, row.Height,
                row.X, row.Y, labelWidth, row.Height,
                Math.Max(row.X, row.Right - valueWidth), row.Y, valueWidth, row.Height,
                0, 0, 0, 0);
        }

        return new MetricRowGeometry(
            row.X, row.Y, row.Width, row.Height,
            0, 0, 0, 0,
            0, 0, 0, 0,
            0, 0, 0, 0);
    }

    private static MetricStatus MapStatus(int cachedState, bool missing)
    {
        if (missing)
        {
            return MetricStatus.Missing;
        }

        return cachedState switch
        {
            >= MetricUtils.STATE_CRIT => MetricStatus.Danger,
            MetricUtils.STATE_WARN => MetricStatus.Warning,
            _ => MetricStatus.Normal
        };
    }
}
