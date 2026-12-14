using System.Collections.Immutable;
using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Scene;

public sealed record SceneSourceMetric(
    string StableId,
    string Label,
    string DisplayValue,
    string Unit,
    double? NormalizedValue,
    MetricStatus Status,
    bool IsMissing,
    ImmutableArray<double> Trend)
{
    public MetricRowPresentationStyle PresentationStyle { get; init; } =
        MetricRowPresentationStyle.StandardBar;

    public LiteMonitor.Core.MetricVisualStyle PreferredVisualStyle { get; init; } =
        LiteMonitor.Core.MetricVisualStyle.Auto;

    /// <summary>布局引擎矩形（源像素）；构建器按 DPI 换算成逻辑像素。</summary>
    public MetricRowGeometry? Geometry { get; init; }
}

public sealed record SceneSourceGroup(
    string StableId,
    string Title,
    LogicalRect Bounds,
    IReadOnlyList<SceneSourceMetric> Metrics)
{
    /// <summary>组标题底边距卡片顶边的距离（源像素）；构建器按 DPI 换算成逻辑像素。</summary>
    public double TitleOffset { get; init; } = double.NaN;
}

public static class SceneSnapshotBuilder
{
    public static SceneSnapshot Build(
        RenderGenerations generations,
        double physicalWidth,
        double physicalHeight,
        int dpi,
        IEnumerable<SceneSourceGroup> sourceGroups,
        IEnumerable<SceneNotice>? notices = null,
        double groupTitleOffset = 6)
    {
        ArgumentNullException.ThrowIfNull(sourceGroups);
        if (dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi));
        }

        if (!double.IsFinite(physicalWidth) || physicalWidth < 0 ||
            !double.IsFinite(physicalHeight) || physicalHeight < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(physicalWidth), "Physical dimensions must be finite and non-negative.");
        }

        double dpiScale = dpi / 96.0;
        SceneSourceGroup[] ordered = sourceGroups
            .Where(group => group is not null)
            .OrderBy(group => group.Bounds.Y)
            .ThenBy(group => group.Bounds.X)
            .ThenBy(group => group.StableId, StringComparer.Ordinal)
            .ToArray();
        HashSet<string> groupIds = new(StringComparer.Ordinal);

        ImmutableArray<SceneGroup>.Builder groups = ImmutableArray.CreateBuilder<SceneGroup>(ordered.Length);
        for (int groupIndex = 0; groupIndex < ordered.Length; groupIndex++)
        {
            SceneSourceGroup source = ordered[groupIndex];
            if (string.IsNullOrWhiteSpace(source.StableId))
            {
                throw new ArgumentException("Every scene group requires a stable ID.", nameof(sourceGroups));
            }

            if (!groupIds.Add(source.StableId))
            {
                throw new ArgumentException($"Duplicate scene group ID '{source.StableId}'.", nameof(sourceGroups));
            }

            if (!source.Bounds.IsValid || source.Bounds.Width <= 0 || source.Bounds.Height <= 0)
            {
                throw new ArgumentException(
                    $"Scene group '{source.StableId}' has invalid bounds.",
                    nameof(sourceGroups));
            }

            HashSet<string> metricIds = new(StringComparer.Ordinal);
            ImmutableArray<SceneMetric> metrics = source.Metrics
                .Where(metric => metric is not null && !string.IsNullOrWhiteSpace(metric.StableId))
                .Select(metric =>
                {
                    if (!metricIds.Add(metric.StableId))
                    {
                        throw new ArgumentException(
                            $"Duplicate metric ID '{metric.StableId}' in group '{source.StableId}'.",
                            nameof(sourceGroups));
                    }

                    return new SceneMetric(
                        metric.StableId,
                        metric.Label ?? string.Empty,
                        metric.DisplayValue ?? string.Empty,
                        metric.Unit ?? string.Empty,
                        NormalizeValue(metric.NormalizedValue),
                        metric.Status,
                        metric.IsMissing,
                        metric.Trend.IsDefault ? ImmutableArray<double>.Empty : metric.Trend)
                    {
                        PresentationStyle = metric.PresentationStyle,
                        PreferredVisualStyle = metric.PreferredVisualStyle,
                        Geometry = ToLogicalGeometry(metric.Geometry, dpiScale)
                    };
                })
                .ToImmutableArray();

            LogicalRect bounds = source.Bounds;
            LogicalRect logicalBounds = new(
                bounds.X / dpiScale,
                bounds.Y / dpiScale,
                bounds.Width / dpiScale,
                bounds.Height / dpiScale);
            double rawTitleOffset = double.IsFinite(source.TitleOffset) && source.TitleOffset >= 0 ? source.TitleOffset : groupTitleOffset;
            double titleOffset = double.IsFinite(rawTitleOffset) && rawTitleOffset >= 0
                ? rawTitleOffset / dpiScale
                : 6;
            groups.Add(new SceneGroup(
                source.StableId,
                source.Title ?? string.Empty,
                metrics,
                logicalBounds,
                groupIndex)
            {
                TitleOffset = titleOffset
            });
        }

        SceneSnapshot snapshot = new(
            RenderingContractVersion.Core,
            generations,
            physicalWidth / dpiScale,
            physicalHeight / dpiScale,
            dpi,
            groups.MoveToImmutable(),
            notices?.ToImmutableArray() ?? ImmutableArray<SceneNotice>.Empty);

        if (!snapshot.IsValid)
        {
            throw new ArgumentException("The constructed scene snapshot does not satisfy the frozen contract.", nameof(sourceGroups));
        }

        return snapshot;
    }

    private static MetricRowGeometry? ToLogicalGeometry(MetricRowGeometry? geometry, double dpiScale)
    {
        if (geometry is null || !geometry.IsUsable)
        {
            return null;
        }

        return new MetricRowGeometry(
            geometry.RowX / dpiScale, geometry.RowY / dpiScale,
            geometry.RowWidth / dpiScale, geometry.RowHeight / dpiScale,
            geometry.LabelX / dpiScale, geometry.LabelY / dpiScale,
            geometry.LabelWidth / dpiScale, geometry.LabelHeight / dpiScale,
            geometry.ValueX / dpiScale, geometry.ValueY / dpiScale,
            geometry.ValueWidth / dpiScale, geometry.ValueHeight / dpiScale,
            geometry.BarX / dpiScale, geometry.BarY / dpiScale,
            geometry.BarWidth / dpiScale, geometry.BarHeight / dpiScale)
        {
            ExtraX = geometry.ExtraX / dpiScale,
            ExtraY = geometry.ExtraY / dpiScale,
            ExtraWidth = geometry.ExtraWidth / dpiScale,
            ExtraHeight = geometry.ExtraHeight / dpiScale
        };
    }

    private static double? NormalizeValue(double? value)
    {
        if (!value.HasValue || !double.IsFinite(value.Value))
        {
            return null;
        }

        return Math.Clamp(value.Value, 0.0, 1.0);
    }
}
