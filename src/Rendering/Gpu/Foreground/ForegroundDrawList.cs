using System.Collections.Immutable;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Gpu.Foreground;

public enum ForegroundCommandKind
{
    Text,
    ProgressTrack,
    ProgressFill,
    StatusMark,
    Sparkline,
    RingTrack,
    RingFill,
    CardHoverOverlay,
    InlineTrendChart
}

public enum ForegroundTextRole
{
    Display,
    Title,
    Body,
    Caption
}

public enum ForegroundTone
{
    Primary,
    Muted,
    Success,
    Warning,
    Danger,
    Accent
}

public readonly record struct PixelRect(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;

    public float Bottom => Y + Height;
}

public sealed record ForegroundCommand(
    ForegroundCommandKind Kind,
    string StableId,
    PixelRect Bounds,
    string Text,
    ForegroundTextRole TextRole,
    ForegroundTone Tone,
    float StrokeWidth,
    float Progress)
{
    /// <summary>值文本右对齐到矩形右缘。</summary>
    public bool AlignRight { get; init; }

    /// <summary>文本在目标矩形内水平居中对齐（圆环中心百分比读数使用）。</summary>
    public bool AlignCenter { get; init; }

    /// <summary>文本在目标矩形内垂直居中对齐（横屏紧凑行、内置标题与空状态通知使用）。</summary>
    public bool VerticalCenter { get; init; }

    /// <summary>是否写入 Direct2D 自发光通道（供 HDR Bloom 金字塔消费）。</summary>
    public bool Emissive { get; init; }

    /// <summary>迷你趋势图归一化采样点（[0, 1]，仅 Kind == Sparkline 有效）。</summary>
    public ImmutableArray<float> SparklinePoints { get; init; } = ImmutableArray<float>.Empty;

    /// <summary>迷你趋势图样式。</summary>
    public SparklineStyle SparklineStyle { get; init; } = SparklineStyle.Area;
}

public sealed record ForegroundDrawList(
    int Dpi,
    float DpiScale,
    PixelRect ContentBounds,
    ImmutableArray<ForegroundCommand> Commands)
{
    public bool IsValid =>
        Dpi > 0 &&
        float.IsFinite(DpiScale) &&
        DpiScale > 0 &&
        ContentBounds.Width >= 0 &&
        ContentBounds.Height >= 0;
}

public readonly record struct ForegroundBuildOptions(
    float SurfaceOffsetX = 0,
    float SurfaceOffsetY = 0,
    GroupHeaderPlacement HeaderPlacement = GroupHeaderPlacement.Outside,
    bool SparklineEnabled = false,
    SparklineStyle SparklineStyle = SparklineStyle.Area,
    float SparklineHeightDip = 14f,
    bool EmissiveAccent = false,
    bool EmissiveText = false)
{
    public static ForegroundBuildOptions Default { get; } = new();
}

public static class ForegroundDrawListBuilder
{
    private const float GroupInset = 12;
    private const float GroupPadding = 8;
    private const float TitleHeight = 22;
    private const float InsideHeaderHeight = 22;
    private const float ProgressHeight = 4;

    public static ForegroundDrawList Build(
        SceneSnapshot scene,
        bool horizontalLayout = false) =>
        Build(scene, horizontalLayout, ForegroundBuildOptions.Default);

    public static ForegroundDrawList Build(
        SceneSnapshot scene,
        bool horizontalLayout,
        ForegroundBuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!scene.IsValid)
        {
            throw new ArgumentException("Scene snapshot does not satisfy the frozen contract.", nameof(scene));
        }

        float scale = scene.Dpi / 96.0f;
        float ox = options.SurfaceOffsetX;
        float oy = options.SurfaceOffsetY;
        ForegroundBuildOptions effectiveOptions = scene.HeaderPlacementOverride.HasValue
            ? options with { HeaderPlacement = scene.HeaderPlacementOverride.Value }
            : options;
        ImmutableArray<ForegroundCommand>.Builder commands =
            ImmutableArray.CreateBuilder<ForegroundCommand>();

        if (horizontalLayout)
        {
            foreach (SceneGroup group in scene.Groups.OrderBy(group => group.Order))
            {
                AppendHorizontalGroup(commands, group, scale, ox, oy, effectiveOptions);
            }
        }
        else
        {
            foreach (SceneGroup group in scene.Groups.OrderBy(group => group.Order))
            {
                AppendGroup(commands, scene, group, scale, ox, oy, effectiveOptions);
            }
        }

        if (scene.Notices.Length > 0)
        {
            float logicalHeight = (float)scene.LogicalHeight;
            float lineHeightLogical = horizontalLayout
                ? Math.Min(18f, Math.Max(12f, (logicalHeight - 4f) / Math.Max(1, scene.Notices.Length)))
                : 18f;
            float totalNoticeHeight = scene.Notices.Length * lineHeightLogical;
            float startLogicalY;
            if (horizontalLayout && scene.Groups.Length == 0)
            {
                startLogicalY = Math.Max(2f, (logicalHeight - totalNoticeHeight) * 0.5f);
            }
            else if (horizontalLayout || logicalHeight < 28f + totalNoticeHeight)
            {
                startLogicalY = Math.Max(2f, logicalHeight - totalNoticeHeight - 2f);
            }
            else
            {
                startLogicalY = logicalHeight - 28f - totalNoticeHeight;
            }

            float y = ToPixel(startLogicalY, 0, logicalHeight, scale) + oy;
            float lineHeightPx = lineHeightLogical * scale;
            foreach (SceneNotice notice in scene.Notices)
            {
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.Text,
                    $"notice:{notice.StableId}",
                    new PixelRect(12 * scale + ox, y, Math.Max(0, (float)scene.LogicalWidth * scale - 24 * scale), lineHeightPx),
                    notice.Text,
                    ForegroundTextRole.Caption,
                    ToneForStatus(notice.Severity),
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    VerticalCenter = horizontalLayout,
                    Emissive = options.EmissiveText
                });
                y += lineHeightPx;
            }
        }

        return new ForegroundDrawList(
            scene.Dpi,
            scale,
            new PixelRect(
                ox,
                oy,
                (float)scene.LogicalWidth * scale,
                (float)scene.LogicalHeight * scale),
            commands.ToImmutable());
    }

    /// <summary>返回单张卡片在内置标题模式下头部高度（物理像素），供 Shader 渲染同源分割线。</summary>
    public static float ResolveInsideHeaderHeightPx(SceneGroup group, float dpiScale, GroupHeaderPlacement placement)
    {
        if (placement != GroupHeaderPlacement.Inside || string.IsNullOrWhiteSpace(group.Title))
        {
            return 0f;
        }

        return InsideHeaderHeight * dpiScale;
    }

    private static void AppendGroup(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneSnapshot scene,
        SceneGroup group,
        float scale,
        float ox,
        float oy,
        ForegroundBuildOptions options)
    {
        float x = ToPixel(group.Bounds.X, 0, int.MaxValue, scale) + ox;
        float y = ToPixel(group.Bounds.Y, 0, int.MaxValue, scale) + oy;
        float width = Math.Max(0, ToPixel(group.Bounds.Width, 0, int.MaxValue, scale));
        float height = Math.Max(0, ToPixel(group.Bounds.Height, 0, int.MaxValue, scale));
        float contentLeft = x + GroupInset * scale;
        float contentWidth = Math.Max(0, width - GroupInset * 2 * scale);

        float insideHeaderPx = 0f;
        if (options.HeaderPlacement == GroupHeaderPlacement.Inside && !string.IsNullOrWhiteSpace(group.Title))
        {
            insideHeaderPx = InsideHeaderHeight * scale;
            float titleLeft = x + 10f * scale;
            float titleWidth = Math.Max(0, width - 20f * scale);
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{group.StableId}:title",
                new PixelRect(titleLeft, y + 1.5f * scale, titleWidth, insideHeaderPx - 3f * scale),
                group.Title,
                ForegroundTextRole.Title,
                ForegroundTone.Primary,
                StrokeWidth: 0,
                Progress: 0)
            {
                VerticalCenter = true,
                Emissive = options.EmissiveText
            });
        }
        else
        {
            // 外置标题：底边距卡顶 TitleOffset，保持既有布局契约兼容。
            float titleHeight = TitleHeight * scale;
            float titleBottom = y - (float)group.TitleOffset * scale;
            float titleTop = Math.Max(oy, titleBottom - titleHeight);
            float titleLeft = x + GroupPadding * scale;
            float titleWidth = Math.Max(0, width - GroupPadding * 2 * scale);
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{group.StableId}:title",
                new PixelRect(titleLeft, titleTop, titleWidth, Math.Max(1, titleBottom - titleTop)),
                group.Title,
                ForegroundTextRole.Title,
                ForegroundTone.Primary,
                StrokeWidth: 0,
                Progress: 0)
            {
                Emissive = options.EmissiveText
            });
        }

        if (group.Metrics.Length == 0)
        {
            return;
        }

        if (group.Metrics.All(metric => metric.Geometry?.IsUsable == true))
        {
            AppendGroupMetricsFromGeometry(commands, scene, group, scale, ox, oy, options);
            return;
        }

        float rowTop = y + (insideHeaderPx > 0 ? insideHeaderPx + 4f * scale : GroupPadding * scale);
        float remainingHeight = Math.Max(0, y + height - rowTop - 2 * scale);
        List<int[]> rows = BuildRows(group.Metrics);
        float rowHeight = remainingHeight / Math.Max(1, rows.Count);
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            int[] columns = rows[rowIndex];
            bool twoColumn = columns.All(index =>
                group.Metrics[index].PresentationStyle ==
                MetricRowPresentationStyle.TwoColumn);
            int columnCount = twoColumn ? 2 : 1;
            float columnWidth = contentWidth / columnCount;
            float metricY = rowTop + rowIndex * rowHeight;
            for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
            {
                SceneMetric metric = group.Metrics[columns[columnIndex]];
                AppendMetricColumn(
                    commands,
                    metric,
                    contentLeft + columnWidth * columnIndex,
                    metricY,
                    columnWidth,
                    rowHeight,
                    scale,
                    options);
            }
        }
    }

    private static void AppendGroupMetricsFromGeometry(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneSnapshot scene,
        SceneGroup group,
        float scale,
        float ox,
        float oy,
        ForegroundBuildOptions options)
    {
        float groupLeft = ToPixel(group.Bounds.X, 0, int.MaxValue, scale) + ox;
        float groupRight = groupLeft + Math.Max(0, ToPixel(group.Bounds.Width, 0, int.MaxValue, scale));
        // 统一卡片内边距：当采用内置标题或新布局时直接使用紧凑安全边，不硬截断用户卡片几何。
        float safeInset = options.HeaderPlacement == GroupHeaderPlacement.Inside ? 10f * scale : 11f * scale;
        float safeLeft = groupLeft + safeInset;
        float safeRight = Math.Max(safeLeft, groupRight - safeInset);

        bool globalRing = string.Equals(scene.MetricCardStyle, "RingGauge", StringComparison.OrdinalIgnoreCase);
        bool globalSparkCard = string.Equals(scene.MetricCardStyle, "SparklineCard", StringComparison.OrdinalIgnoreCase);

        foreach (SceneMetric metric in group.Metrics)
        {
            MetricRowGeometry geometry = metric.Geometry!;
            ForegroundTone tone = ToneForStatus(metric.Status);
            PixelRect row = Offset(
                ToPixelRect(geometry.RowX, geometry.RowY, geometry.RowWidth, geometry.RowHeight, scale),
                ox, oy);
            PixelRect label = Offset(
                ToPixelRect(geometry.LabelX, geometry.LabelY, geometry.LabelWidth, geometry.LabelHeight, scale),
                ox, oy);
            PixelRect value = Offset(
                ToPixelRect(geometry.ValueX, geometry.ValueY, geometry.ValueWidth, geometry.ValueHeight, scale),
                ox, oy);

            bool isHovered = !string.IsNullOrWhiteSpace(scene.HoveredMetricId) &&
                string.Equals(metric.StableId, scene.HoveredMetricId, StringComparison.OrdinalIgnoreCase);
            bool isExpanded = !string.IsNullOrWhiteSpace(scene.ExpandedMetricId) &&
                string.Equals(metric.StableId, scene.ExpandedMetricId, StringComparison.OrdinalIgnoreCase);

            if (isHovered && row.Width > 8f && row.Height > 8f)
            {
                PixelRect hoverRect = new(
                    Math.Max(row.X + 2f * scale, safeLeft - 4f * scale),
                    row.Y + 1f * scale,
                    Math.Max(4f, Math.Min(row.Right - 2f * scale, safeRight + 4f * scale) - Math.Max(row.X + 2f * scale, safeLeft - 4f * scale)),
                    Math.Max(4f, row.Height - 2f * scale));
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.CardHoverOverlay,
                    $"{metric.StableId}:hover",
                    hoverRect,
                    string.Empty,
                    ForegroundTextRole.Caption,
                    tone,
                    StrokeWidth: MathF.Max(1f, 1.0f * scale),
                    Progress: 0f));
            }

            bool twoColumn = metric.PresentationStyle == MetricRowPresentationStyle.TwoColumn;
            bool useRing = !twoColumn &&
                metric.PresentationStyle == MetricRowPresentationStyle.StandardBar &&
                (globalRing || metric.PreferredVisualStyle == LiteMonitor.Core.MetricVisualStyle.Ring) &&
                row.Height >= 38f * scale;

            string? hoverBadge = isHovered && !string.IsNullOrWhiteSpace(scene.HoveredSummaryText)
                ? scene.HoveredSummaryText
                : null;

            if (useRing)
            {
                AppendRingGaugeRow(commands, metric, row, safeLeft, safeRight, tone, scale, options, hoverBadge);
            }
            else
            {
                float markSize = Math.Min(4.5f * scale, Math.Max(1, row.Height) * 0.14f);
                float markX = Math.Max(label.X, safeLeft);
                float markY = label.Y + Math.Min(3.2f * scale, Math.Max(1, label.Height) * 0.22f);
                float textIndent = markSize + 4.5f * scale;
                float labelLeft = markX + textIndent;
                float labelRight = Math.Min(label.Right, safeRight);
                PixelRect adjustedLabel = new(
                    labelLeft,
                    label.Y,
                    Math.Max(0, labelRight - labelLeft),
                    label.Height);

                float valueLeft = twoColumn
                    ? labelLeft
                    : Math.Max(value.X, safeLeft);
                float valueRight = Math.Min(value.Right, safeRight);
                PixelRect adjustedValue = new(
                    valueLeft,
                    value.Y,
                    Math.Max(0, valueRight - valueLeft),
                    value.Height);

                bool isHighlightStatus = metric.Status is MetricStatus.Warning or MetricStatus.Danger;
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.StatusMark,
                    $"{metric.StableId}:status",
                    new PixelRect(markX, markY, markSize, markSize),
                    string.Empty,
                    ForegroundTextRole.Caption,
                    tone,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    Emissive = options.EmissiveAccent || isHighlightStatus
                });

                if (adjustedLabel.Width > 0 && adjustedLabel.Height > 0)
                {
                    commands.Add(new ForegroundCommand(
                        ForegroundCommandKind.Text,
                        $"{metric.StableId}:label",
                        adjustedLabel,
                        metric.Label,
                        ForegroundTextRole.Caption,
                        ForegroundTone.Muted,
                        StrokeWidth: 0,
                        Progress: 0)
                    {
                        Emissive = options.EmissiveText
                    });
                }

                if (adjustedValue.Width > 0 && adjustedValue.Height > 0)
                {
                    string valueText = FormatValueText(metric);
                    commands.Add(new ForegroundCommand(
                        ForegroundCommandKind.Text,
                        $"{metric.StableId}:value",
                        adjustedValue,
                        valueText,
                        ForegroundTextRole.Body,
                        tone,
                        StrokeWidth: 0,
                        Progress: 0)
                    {
                        AlignRight = !twoColumn,
                        Emissive = options.EmissiveText || (options.EmissiveAccent && isHighlightStatus)
                    });
                }

                bool globalBar = string.Equals(scene.MetricCardStyle, "Bar", StringComparison.OrdinalIgnoreCase);
                bool preferSparkCard = !twoColumn && !globalBar &&
                    (globalSparkCard || metric.PreferredVisualStyle == LiteMonitor.Core.MetricVisualStyle.Sparkline) &&
                    metric.Trend.Length >= 2;
                bool hasSparkline = !globalBar && (options.SparklineEnabled || preferSparkCard) && !twoColumn && metric.Trend.Length >= 2;
                if (metric.PresentationStyle == MetricRowPresentationStyle.StandardBar &&
                    geometry.BarWidth > 0 && geometry.BarHeight > 0)
                {
                    PixelRect bar = Offset(
                        ToPixelRect(geometry.BarX, geometry.BarY, geometry.BarWidth, geometry.BarHeight, scale),
                        ox, oy);
                    float barLeft = Math.Max(bar.X, safeLeft);
                    float barRight = Math.Min(bar.Right, safeRight);
                    float barWidth = Math.Max(0, barRight - barLeft);

                    if (!string.IsNullOrWhiteSpace(hoverBadge) && barWidth >= 60f * scale)
                    {
                        float badgeH = Math.Clamp(14f * scale, 11f * scale, Math.Max(11f * scale, row.Bottom - label.Bottom));
                        float badgeY = Math.Max(label.Bottom + 1f * scale, row.Bottom - badgeH - 1f * scale);
                        commands.Add(new ForegroundCommand(
                            ForegroundCommandKind.CardHoverOverlay,
                            $"{metric.StableId}:hover-badge",
                            new PixelRect(barLeft, badgeY, barWidth, badgeH),
                            hoverBadge,
                            ForegroundTextRole.Caption,
                            tone,
                            StrokeWidth: MathF.Max(0.8f, 0.8f * scale),
                            Progress: 1f));
                    }
                    else if (preferSparkCard && barWidth > 28f * scale)
                    {
                        float sparkH = Math.Min(Math.Max(options.SparklineHeightDip * scale, bar.Height + 6f * scale), row.Height * 0.42f);
                        PixelRect sparkRect = new(barLeft, bar.Bottom - sparkH, barWidth, sparkH);
                        AppendSparklineCommand(commands, metric, sparkRect, tone, scale, options);
                    }
                    else if (hasSparkline && barWidth > 54f * scale)
                    {
                        float sparkW = Math.Clamp(barWidth * 0.34f, 34f * scale, 74f * scale);
                        float gap = 6f * scale;
                        float splitBarW = Math.Max(16f * scale, barWidth - sparkW - gap);
                        PixelRect splitBar = new(barLeft, bar.Y, splitBarW, bar.Height);
                        AppendBarCommands(commands, metric, splitBar, tone, scale, options);

                        float sparkH = Math.Min(options.SparklineHeightDip * scale, Math.Max(bar.Height + 6f * scale, row.Height * 0.38f));
                        float sparkY = bar.Bottom - sparkH;
                        PixelRect sparkRect = new(barLeft + splitBarW + gap, sparkY, sparkW, sparkH);
                        AppendSparklineCommand(commands, metric, sparkRect, tone, scale, options);
                    }
                    else if (barWidth > 0)
                    {
                        PixelRect adjustedBar = new(barLeft, bar.Y, barWidth, bar.Height);
                        AppendBarCommands(commands, metric, adjustedBar, tone, scale, options);
                    }
                }
                else if (hasSparkline && row.Width > 70f * scale)
                {
                    float sparkW = Math.Clamp(row.Width * 0.32f, 36f * scale, 76f * scale);
                    float sparkH = Math.Min(options.SparklineHeightDip * scale, Math.Max(8f * scale, row.Height * 0.45f));
                    PixelRect sparkRect = new(
                        safeRight - sparkW,
                        row.Bottom - sparkH - 2f * scale,
                        sparkW,
                        sparkH);
                    AppendSparklineCommand(commands, metric, sparkRect, tone, scale, options);
                }
            }

            if (isExpanded && geometry.ExtraWidth > 16 && geometry.ExtraHeight > 24)
            {
                PixelRect extraRect = Offset(
                    ToPixelRect(geometry.ExtraX, geometry.ExtraY, geometry.ExtraWidth, geometry.ExtraHeight, scale),
                    ox, oy);
                float cLeft = Math.Max(extraRect.X, safeLeft);
                float cRight = Math.Min(extraRect.Right, safeRight);
                if (cRight > cLeft + 20f)
                {
                    ImmutableArray<float>.Builder pts = ImmutableArray.CreateBuilder<float>(scene.ExpandedTrendValues.Length);
                    foreach (double v in scene.ExpandedTrendValues)
                    {
                        pts.Add(double.IsFinite(v) ? (float)Math.Clamp(v, 0, 1) : 0f);
                    }

                    commands.Add(new ForegroundCommand(
                        ForegroundCommandKind.InlineTrendChart,
                        $"{metric.StableId}:inline-trend",
                        new PixelRect(cLeft, extraRect.Y, cRight - cLeft, extraRect.Height),
                        scene.ExpandedTrendSummaryText ?? "90s",
                        ForegroundTextRole.Caption,
                        tone,
                        StrokeWidth: MathF.Max(1.4f * scale, 1.2f),
                        Progress: 0)
                    {
                        SparklinePoints = pts.MoveToImmutable(),
                        Emissive = options.EmissiveAccent
                    });
                }
            }
        }
    }

    private static void AppendRingGaugeRow(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneMetric metric,
        PixelRect row,
        float safeLeft,
        float safeRight,
        ForegroundTone tone,
        float scale,
        ForegroundBuildOptions options,
        string? hoverBadge = null)
    {
        float ringDiameter = Math.Clamp(row.Height - 8f * scale, 30f * scale, 46f * scale);
        float ringX = safeLeft;
        float ringY = row.Y + (row.Height - ringDiameter) * 0.5f;
        PixelRect ringRect = new(ringX, ringY, ringDiameter, ringDiameter);
        float strokeW = MathF.Max(3.2f * scale, ringDiameter * 0.11f);
        float progress = metric.NormalizedValue.HasValue
            ? (float)Math.Clamp(metric.NormalizedValue.Value, 0, 1)
            : 0f;

        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.RingTrack,
            $"{metric.StableId}:ring-track",
            ringRect,
            string.Empty,
            ForegroundTextRole.Caption,
            ForegroundTone.Muted,
            StrokeWidth: strokeW,
            Progress: 1f));

        if (progress > 0.001f)
        {
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.RingFill,
                $"{metric.StableId}:ring-fill",
                ringRect,
                string.Empty,
                ForegroundTextRole.Caption,
                tone,
                StrokeWidth: strokeW,
                Progress: progress)
            {
                Emissive = options.EmissiveAccent || metric.Status is MetricStatus.Warning or MetricStatus.Danger
            });
        }

        string pctLabel = metric.NormalizedValue.HasValue
            ? $"{Math.Round(progress * 100f):F0}%"
            : "--";
        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.Text,
            $"{metric.StableId}:ring-pct",
            new PixelRect(ringRect.X + strokeW * 0.5f, ringRect.Y, Math.Max(4f, ringRect.Width - strokeW), ringRect.Height),
            pctLabel,
            ForegroundTextRole.Caption,
            tone,
            StrokeWidth: 0,
            Progress: 0)
        {
            VerticalCenter = true,
            AlignCenter = true,
            Emissive = options.EmissiveText
        });

        float textLeft = ringRect.Right + 10f * scale;
        float textW = Math.Max(0f, safeRight - textLeft);
        if (textW > 12f)
        {
            float halfH = row.Height * 0.5f;
            bool showHoverBadge = !string.IsNullOrWhiteSpace(hoverBadge) && textW >= 68f * scale;

            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{metric.StableId}:label",
                new PixelRect(textLeft, row.Y + 2f * scale, textW, Math.Max(10f, halfH - 2f * scale)),
                metric.Label,
                ForegroundTextRole.Caption,
                ForegroundTone.Muted,
                StrokeWidth: 0,
                Progress: 0)
            {
                VerticalCenter = true,
                Emissive = options.EmissiveText
            });

            if (showHoverBadge)
            {
                float badgeH = Math.Clamp(16f * scale, 13f * scale, Math.Max(13f * scale, halfH - 2f * scale));
                float badgeY = row.Y + halfH + Math.Max(0f, (halfH - badgeH) * 0.45f);
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.CardHoverOverlay,
                    $"{metric.StableId}:hover-badge",
                    new PixelRect(textLeft, badgeY, textW, badgeH),
                    hoverBadge!,
                    ForegroundTextRole.Caption,
                    tone,
                    StrokeWidth: MathF.Max(0.8f, 0.8f * scale),
                    Progress: 1f));
            }
            else
            {
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.Text,
                    $"{metric.StableId}:value",
                    new PixelRect(textLeft, row.Y + halfH, textW, Math.Max(10f, halfH - 2f * scale)),
                    FormatValueText(metric),
                    ForegroundTextRole.Body,
                    tone,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    VerticalCenter = true,
                    Emissive = options.EmissiveText || (options.EmissiveAccent && metric.Status is MetricStatus.Warning or MetricStatus.Danger)
                });

                if (options.SparklineEnabled && metric.Trend.Length >= 2 && textW > 95f * scale)
                {
                    float sparkW = Math.Clamp(textW * 0.36f, 34f * scale, 64f * scale);
                    float sparkH = Math.Min(16f * scale, halfH);
                    PixelRect sparkRect = new(safeRight - sparkW, row.Y + row.Height * 0.5f - sparkH * 0.5f, sparkW, sparkH);
                    AppendSparklineCommand(commands, metric, sparkRect, tone, scale, options);
                }
            }
        }
    }

    private static void AppendBarCommands(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneMetric metric,
        PixelRect barRect,
        ForegroundTone tone,
        float scale,
        ForegroundBuildOptions options)
    {
        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.ProgressTrack,
            $"{metric.StableId}:bar-track",
            barRect,
            string.Empty,
            ForegroundTextRole.Caption,
            ForegroundTone.Muted,
            StrokeWidth: 0,
            Progress: 0));

        float progress = metric.NormalizedValue.HasValue
            ? (float)Math.Clamp(metric.NormalizedValue.Value, 0, 1)
            : 0;
        if (progress > 0)
        {
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.ProgressFill,
                $"{metric.StableId}:bar-fill",
                barRect,
                string.Empty,
                ForegroundTextRole.Caption,
                tone,
                StrokeWidth: 0,
                Progress: progress)
            {
                Emissive = options.EmissiveAccent
            });
        }
    }

    private static void AppendSparklineCommand(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneMetric metric,
        PixelRect sparkRect,
        ForegroundTone tone,
        float scale,
        ForegroundBuildOptions options)
    {
        if (sparkRect.Width < 8f || sparkRect.Height < 4f || metric.Trend.Length < 2)
        {
            return;
        }

        ImmutableArray<float>.Builder pts = ImmutableArray.CreateBuilder<float>(metric.Trend.Length);
        foreach (double v in metric.Trend)
        {
            pts.Add(double.IsFinite(v) ? (float)Math.Clamp(v, 0, 1) : 0f);
        }

        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.Sparkline,
            $"{metric.StableId}:spark",
            sparkRect,
            string.Empty,
            ForegroundTextRole.Caption,
            tone,
            StrokeWidth: MathF.Max(1.25f * scale, 1.0f),
            Progress: 0)
        {
            SparklinePoints = pts.MoveToImmutable(),
            SparklineStyle = options.SparklineStyle,
            Emissive = options.EmissiveAccent
        });
    }

    private static void AppendMetricColumn(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneMetric metric,
        float x,
        float y,
        float width,
        float height,
        float scale,
        ForegroundBuildOptions options)
    {
        ForegroundTone tone = ToneForStatus(metric.Status);
        bool twoColumn = metric.PresentationStyle == MetricRowPresentationStyle.TwoColumn;
        float markSize = Math.Min(5 * scale, height * 0.22f);
        float textLeft = x + markSize + 5 * scale;
        float textWidth = Math.Max(0, width - (textLeft - x));
        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.StatusMark,
            $"{metric.StableId}:status",
            new PixelRect(x, y + 4 * scale, markSize, markSize),
            string.Empty,
            ForegroundTextRole.Caption,
            tone,
            StrokeWidth: 0,
            Progress: 0)
        {
            Emissive = options.EmissiveAccent
        });

        float labelHeight = Math.Max(12 * scale, height * 0.42f);
        if (twoColumn)
        {
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{metric.StableId}:label",
                new PixelRect(textLeft, y, textWidth, labelHeight),
                metric.Label,
                ForegroundTextRole.Caption,
                ForegroundTone.Muted,
                StrokeWidth: 0,
                Progress: 0)
            { Emissive = options.EmissiveText });

            string valueText = FormatValueText(metric);
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{metric.StableId}:value",
                new PixelRect(textLeft, y + labelHeight, textWidth, Math.Max(12 * scale, height - labelHeight)),
                valueText,
                ForegroundTextRole.Body,
                tone,
                StrokeWidth: 0,
                Progress: 0)
            { Emissive = options.EmissiveText });
            return;
        }

        float labelWidth = textWidth * 0.56f;
        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.Text,
            $"{metric.StableId}:label",
            new PixelRect(textLeft, y, labelWidth, labelHeight),
            metric.Label,
            ForegroundTextRole.Caption,
            ForegroundTone.Muted,
            StrokeWidth: 0,
            Progress: 0)
        { Emissive = options.EmissiveText });

        string formattedValue = FormatValueText(metric);
        commands.Add(new ForegroundCommand(
            ForegroundCommandKind.Text,
            $"{metric.StableId}:value",
            new PixelRect(textLeft + labelWidth, y, Math.Max(0, textWidth - labelWidth), labelHeight),
            formattedValue,
            ForegroundTextRole.Body,
            tone,
            StrokeWidth: 0,
            Progress: 0)
        {
            AlignRight = true,
            Emissive = options.EmissiveText
        });

        if (metric.PresentationStyle == MetricRowPresentationStyle.StandardBar)
        {
            float barHeight = ProgressHeight * scale;
            float barY = y + Math.Max(labelHeight + 2 * scale, height - barHeight - 4 * scale);
            PixelRect barRect = new(x, barY, Math.Max(0, width - 4 * scale), barHeight);
            AppendBarCommands(commands, metric, barRect, tone, scale, options);
        }
    }

    private static void AppendHorizontalGroup(
        ImmutableArray<ForegroundCommand>.Builder commands,
        SceneGroup group,
        float scale,
        float ox,
        float oy,
        ForegroundBuildOptions options)
    {
        float x = ToPixel(group.Bounds.X, 0, int.MaxValue, scale) + ox;
        float y = ToPixel(group.Bounds.Y, 0, int.MaxValue, scale) + oy;
        float width = Math.Max(0, ToPixel(group.Bounds.Width, 0, int.MaxValue, scale));
        float height = Math.Max(0, ToPixel(group.Bounds.Height, 0, int.MaxValue, scale));
        if (width <= 0 || height <= 0 || group.Metrics.Length == 0)
        {
            return;
        }

        if (group.Metrics.All(metric => metric.Geometry?.IsUsable == true))
        {
            foreach (SceneMetric metric in group.Metrics)
            {
                MetricRowGeometry g = metric.Geometry!;
                PixelRect row = Offset(
                    ToPixelRect(g.RowX, g.RowY, g.RowWidth, g.RowHeight, scale),
                    ox, oy);
                ForegroundTone tone = ToneForStatus(metric.Status);
                string valueText = FormatValueText(metric);
                float markSize = MathF.Min(4f * scale, MathF.Max(1f, row.Height * 0.25f));
                float markY = row.Y + MathF.Max(0f, (row.Height - markSize) * 0.5f);

                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.StatusMark,
                    $"{metric.StableId}:status",
                    new PixelRect(row.X, markY, markSize, markSize),
                    string.Empty,
                    ForegroundTextRole.Caption,
                    tone,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    Emissive = options.EmissiveAccent
                });

                float textLeft = row.X + markSize + 4f * scale;
                float textWidth = MathF.Max(0f, row.Right - textLeft);
                if (string.IsNullOrEmpty(metric.Label))
                {
                    commands.Add(new ForegroundCommand(
                        ForegroundCommandKind.Text,
                        $"{metric.StableId}:value",
                        new PixelRect(textLeft, row.Y, textWidth, row.Height),
                        valueText,
                        ForegroundTextRole.Body,
                        tone,
                        StrokeWidth: 0,
                        Progress: 0)
                    {
                        AlignRight = true,
                        VerticalCenter = true,
                        Emissive = options.EmissiveText
                    });
                    continue;
                }

                float labelW;
                float gapW;
                if (g.LabelWidth > 0 && g.ValueWidth > 0)
                {
                    float minGap = 4f * scale;
                    float measuredLabel = ToPixel(g.LabelWidth, 0, int.MaxValue, scale);
                    float measuredValue = ToPixel(g.ValueWidth, 0, int.MaxValue, scale);
                    if (measuredLabel + minGap + measuredValue <= textWidth)
                    {
                        labelW = measuredLabel;
                    }
                    else
                    {
                        float ratio = measuredLabel / MathF.Max(1f, measuredLabel + measuredValue);
                        labelW = MathF.Max(0f, (textWidth - minGap) * ratio);
                    }
                    gapW = minGap;
                }
                else
                {
                    labelW = MathF.Max(0f, row.Width * 0.43f - (markSize + 4f * scale));
                    if (labelW <= 1f) labelW = textWidth * 0.42f;
                    gapW = 2f * scale;
                }

                float valueX = textLeft + labelW + gapW;
                float valueW = MathF.Max(0f, row.Right - valueX);

                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.Text,
                    $"{metric.StableId}:label",
                    new PixelRect(textLeft, row.Y, labelW, row.Height),
                    metric.Label,
                    ForegroundTextRole.Caption,
                    ForegroundTone.Muted,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    VerticalCenter = true,
                    Emissive = options.EmissiveText
                });
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.Text,
                    $"{metric.StableId}:value",
                    new PixelRect(valueX, row.Y, valueW, row.Height),
                    valueText,
                    ForegroundTextRole.Body,
                    tone,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    AlignRight = true,
                    VerticalCenter = true,
                    Emissive = options.EmissiveText
                });
            }

            return;
        }

        // Fallback: un-laid-out horizontal scene uses evenly divided slots + compact progress bar.
        float slotHeight = height / group.Metrics.Length;
        for (int index = 0; index < group.Metrics.Length; index++)
        {
            SceneMetric metric = group.Metrics[index];
            float slotY = y + slotHeight * index;
            float contentHeight = MathF.Max(12f * scale, slotHeight - 4f * scale);
            string display = FormatValueText(metric);
            ForegroundTone tone = ToneForStatus(metric.Status);

            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.StatusMark,
                $"{metric.StableId}:status",
                new PixelRect(x, slotY + 5f * scale, 4f * scale, 4f * scale),
                string.Empty,
                ForegroundTextRole.Caption,
                tone,
                StrokeWidth: 0,
                Progress: 0)
            {
                Emissive = options.EmissiveAccent
            });

            if (!string.IsNullOrEmpty(metric.Label))
            {
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.Text,
                    $"{metric.StableId}:label",
                    new PixelRect(x + 8f * scale, slotY, width * 0.43f, contentHeight),
                    metric.Label,
                    ForegroundTextRole.Caption,
                    ForegroundTone.Muted,
                    StrokeWidth: 0,
                    Progress: 0)
                {
                    Emissive = options.EmissiveText
                });
            }

            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"{metric.StableId}:value",
                new PixelRect(x + width * 0.43f, slotY - 1f * scale, width * 0.57f, contentHeight),
                display,
                ForegroundTextRole.Body,
                tone,
                StrokeWidth: 0,
                Progress: 0)
            {
                AlignRight = true,
                Emissive = options.EmissiveText
            });

            if (slotHeight >= 26f * scale)
            {
                float normalized = (float)(metric.NormalizedValue ?? 0);
                PixelRect barRect = new(
                    x + 8f * scale,
                    slotY + slotHeight - 5f * scale,
                    MathF.Max(0f, width - 12f * scale),
                    2f * scale);
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.ProgressTrack,
                    $"{metric.StableId}:bar-track",
                    barRect,
                    string.Empty,
                    ForegroundTextRole.Caption,
                    ForegroundTone.Muted,
                    StrokeWidth: 0,
                    Progress: 0));
                commands.Add(new ForegroundCommand(
                    ForegroundCommandKind.ProgressFill,
                    $"{metric.StableId}:bar-fill",
                    barRect,
                    string.Empty,
                    ForegroundTextRole.Caption,
                    tone,
                    StrokeWidth: 0,
                    Progress: Math.Clamp(normalized, 0f, 1f))
                {
                    Emissive = options.EmissiveAccent
                });
            }
        }
    }

    private static List<int[]> BuildRows(ImmutableArray<SceneMetric> metrics)
    {
        List<int[]> rows = new(metrics.Length);
        int index = 0;
        while (index < metrics.Length)
        {
            if (metrics[index].PresentationStyle == MetricRowPresentationStyle.TwoColumn &&
                index + 1 < metrics.Length &&
                metrics[index + 1].PresentationStyle == MetricRowPresentationStyle.TwoColumn)
            {
                rows.Add([index, index + 1]);
                index += 2;
            }
            else
            {
                rows.Add([index]);
                index++;
            }
        }

        return rows;
    }

    private static string FormatValueText(SceneMetric metric) =>
        string.IsNullOrEmpty(metric.Unit)
            ? metric.DisplayValue
            : $"{metric.DisplayValue}{metric.Unit}";

    private static PixelRect ToPixelRect(double x, double y, double w, double h, float scale) =>
        new(
            ToPixel(x, 0, int.MaxValue, scale),
            ToPixel(y, 0, int.MaxValue, scale),
            Math.Max(0, ToPixel(w, 0, int.MaxValue, scale)),
            Math.Max(0, ToPixel(h, 0, int.MaxValue, scale)));

    private static PixelRect Offset(PixelRect rect, float ox, float oy) =>
        new(rect.X + ox, rect.Y + oy, rect.Width, rect.Height);

    private static float ToPixel(double logical, double min, double max, float scale) =>
        (float)Math.Clamp(logical, min, max) * scale;

    private static ForegroundTone ToneForStatus(MetricStatus status) =>
        status switch
        {
            MetricStatus.Warning => ForegroundTone.Warning,
            MetricStatus.Danger => ForegroundTone.Danger,
            MetricStatus.Missing => ForegroundTone.Muted,
            _ => ForegroundTone.Success
        };
}
