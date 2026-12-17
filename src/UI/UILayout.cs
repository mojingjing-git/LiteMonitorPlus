using LiteMonitor.Core;
using LiteMonitor.src.Core;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace LiteMonitor
{
    /// <summary>
    /// 单个组的布局信息（名称 + 块区域 + 子项）
    /// 必须包含这个类定义，UIRenderer 才能引用它
    /// </summary>
    public class GroupLayoutInfo
    {
        public string GroupName { get; set; }
        // ★★★ 新增：缓存组标签 (防止渲染循环重复申请字符串) ★★★
        public string Label { get; set; } = "";
        public Rectangle Bounds { get; set; }
        public List<MetricItem> Items { get; set; }

        public GroupLayoutInfo(string name, List<MetricItem> items)
        {
            GroupName = name;
            Items = items;
            Bounds = Rectangle.Empty;
        }
    }

    public sealed record UILayoutOptions(
        string PanelLayoutMode = "SingleColumn",
        string MetricCardStyle = "Auto",
        string? ExpandedMetricKey = null);

    public class UILayout
    {
        public const int MinPanelWidthDip = 120;
        public const int NarrowPanelWidthDip = 165;
        public const int NarrowSingleColumnCardWidthDip = 144;
        public const int BentoMinPanelWidthDip = 340;
        public const int BentoRecommendedPanelWidthDip = 420;

        private readonly Theme _t;

        public UILayout(Theme t) { _t = t; }

        public int Build(List<GroupLayoutInfo> groups) => Build(groups, null);

        /// <summary>
        /// 计算所有布局：支持经典单列、Bento 自由双列网格（>= 340 DIP 自动启用）、圆环表盘行高与 90s 内联趋势展开。
        /// </summary>
        public int Build(List<GroupLayoutInfo> groups, UILayoutOptions? options)
        {
            float s = _t.Layout.LayoutScale;
            if (s <= 0) s = 1.0f;

            bool isNarrowPanel = _t.Layout.Width < (int)MathF.Round(NarrowPanelWidthDip * s, MidpointRounding.AwayFromZero);
            int innerPad = isNarrowPanel
                ? Math.Max(4, (int)MathF.Round(6f * s, MidpointRounding.AwayFromZero))
                : (int)(10 * s);
            int innerPadTotal = innerPad * 2;
            int barMinH = (int)(4 * s);
            int barBotGap = (int)(3 * s);

            string layoutMode = options?.PanelLayoutMode ?? "SingleColumn";
            string cardStyle = options?.MetricCardStyle ?? "Auto";
            string? expandedKey = string.IsNullOrWhiteSpace(options?.ExpandedMetricKey)
                ? null
                : options!.ExpandedMetricKey;

            bool isBento = string.Equals(layoutMode, "BentoGrid", StringComparison.OrdinalIgnoreCase);

            bool themeInsideHeader = _t.Rendering?.Parameters is { } p &&
                p.TryGetValue("headerPlacement", out System.Text.Json.JsonElement hp) &&
                hp.ValueKind == System.Text.Json.JsonValueKind.String &&
                string.Equals(hp.GetString()?.Trim(), "inside", StringComparison.OrdinalIgnoreCase);
            bool insideHeader = isBento || themeInsideHeader;
            int insideHeaderH = insideHeader ? (int)MathF.Round(22f * s, MidpointRounding.AwayFromZero) : 0;

            int x = _t.Layout.Padding;
            int y = _t.Layout.Padding;
            int w = _t.Layout.Width - _t.Layout.Padding * 2;
            int rowH = _t.Layout.RowHeight;

            // 主标题占位（仅外置标题模式下在顶部分组前留白；内置标题/Bento 模式从顶部整齐起排）
            string title = LanguageManager.T("Title");
            if (!insideHeader && !string.IsNullOrEmpty(title) && title != "Title")
                y += rowH + _t.Layout.Padding;

            bool twoColBento = isBento && _t.Layout.Width >= (int)MathF.Round(BentoMinPanelWidthDip * s, MidpointRounding.AwayFromZero);
            int bentoGapX = Math.Max(8, (int)MathF.Round(10f * s, MidpointRounding.AwayFromZero));
            int bentoHalfW = Math.Max(120, (w - bentoGapX) / 2);
            int groupStepGap = _t.Layout.GroupSpacing + _t.Layout.GroupBottom;

            int idx = 0;
            while (idx < groups.Count)
            {
                GroupLayoutInfo g = groups[idx];

                if (twoColBento && CanPairInBento(g, expandedKey) &&
                    idx + 1 < groups.Count && CanPairInBento(groups[idx + 1], expandedKey))
                {
                    GroupLayoutInfo leftGroup = g;
                    GroupLayoutInfo rightGroup = groups[idx + 1];

                    int leftH = LayoutSingleGroup(
                        leftGroup, x, y, bentoHalfW, rowH, s,
                        innerPad, innerPadTotal, barMinH, barBotGap,
                        insideHeader, insideHeaderH, cardStyle, expandedKey);
                    int rightH = LayoutSingleGroup(
                        rightGroup, x + bentoHalfW + bentoGapX, y, w - bentoHalfW - bentoGapX, rowH, s,
                        innerPad, innerPadTotal, barMinH, barBotGap,
                        insideHeader, insideHeaderH, cardStyle, expandedKey);

                    int rowGroupH = Math.Max(leftH, rightH);
                    leftGroup.Bounds = new Rectangle(leftGroup.Bounds.X, leftGroup.Bounds.Y, leftGroup.Bounds.Width, rowGroupH);
                    rightGroup.Bounds = new Rectangle(rightGroup.Bounds.X, rightGroup.Bounds.Y, rightGroup.Bounds.Width, rowGroupH);

                    idx += 2;
                    y += idx < groups.Count ? rowGroupH + groupStepGap : rowGroupH;
                    continue;
                }

                int groupHeight = LayoutSingleGroup(
                    g, x, y, w, rowH, s,
                    innerPad, innerPadTotal, barMinH, barBotGap,
                    insideHeader, insideHeaderH, cardStyle, expandedKey);

                idx++;
                y += idx < groups.Count ? groupHeight + groupStepGap : groupHeight;
            }

            return y + _t.Layout.Padding;
        }

        private static bool CanPairInBento(GroupLayoutInfo g, string? expandedKey)
        {
            if (g.GroupName.Equals("DASH", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(expandedKey))
            {
                foreach (var it in g.Items)
                {
                    if (string.Equals(it.Key, expandedKey, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
            return true;
        }

        private int LayoutSingleGroup(
            GroupLayoutInfo g,
            int x,
            int y,
            int w,
            int rowH,
            float s,
            int innerPad,
            int innerPadTotal,
            int barMinH,
            int barBotGap,
            bool insideHeader,
            int insideHeaderH,
            string cardStyle,
            string? expandedKey)
        {
            bool isDashboard = g.GroupName.Equals("DASH", StringComparison.OrdinalIgnoreCase);
            bool isTwoColumnGroup =
                g.GroupName.Equals("NET", StringComparison.OrdinalIgnoreCase) ||
                g.GroupName.Equals("DISK", StringComparison.OrdinalIgnoreCase) ||
                g.GroupName.Equals("DATA", StringComparison.OrdinalIgnoreCase);
            bool useSideBySideTwoColumn = isTwoColumnGroup &&
                w >= (int)MathF.Round(NarrowSingleColumnCardWidthDip * s, MidpointRounding.AwayFromZero);
            int usableInnerW = Math.Max(20, w - innerPadTotal);

            int groupPadding = _t.Layout.GroupPadding;
            if (isDashboard)
            {
                groupPadding = Math.Max(2, groupPadding / 2);
            }

            bool hasGroupTitle = !string.IsNullOrWhiteSpace(g.Label) || !string.IsNullOrWhiteSpace(g.GroupName);
            int cardHeaderReserved = insideHeader && hasGroupTitle ? insideHeaderH : 0;
            int itemY = y + cardHeaderReserved + groupPadding;

            if (isTwoColumnGroup)
            {
                itemY += _t.Layout.ItemGap / 2;
            }

            int startItemY = itemY;
            var buffer2Col = new List<MetricItem>();
            int listRowH = (int)(rowH * 0.8);
            int ringRowH = Math.Max(rowH, (int)MathF.Round(52f * s, MidpointRounding.AwayFromZero));
            int expandedChartH = (int)MathF.Round(108f * s, MidpointRounding.AwayFromZero);

            bool globalRing = string.Equals(cardStyle, "RingGauge", StringComparison.OrdinalIgnoreCase);

            void FlushBuffer()
            {
                if (buffer2Col.Count == 0) return;

                int twoLineH = rowH;
                int colWidth = w / 2;
                MetricItem? expandedInRow = null;

                for (int i = 0; i < buffer2Col.Count; i++)
                {
                    var it = buffer2Col[i];
                    it.Style = MetricRenderStyle.TwoColumn;
                    it.BarRect = Rectangle.Empty;
                    it.ExpandedTrendRect = Rectangle.Empty;

                    int itemX = (i == 0) ? x : x + colWidth;
                    it.Bounds = new Rectangle(itemX, itemY, colWidth, twoLineH);

                    int halfH = twoLineH / 2;
                    int colInnerW = Math.Max(16, colWidth - innerPadTotal);
                    it.LabelRect = new Rectangle(itemX + innerPad, itemY, colInnerW, halfH);
                    it.ValueRect = new Rectangle(itemX + innerPad, itemY + halfH, colInnerW, twoLineH - halfH);

                    if (expandedKey != null && string.Equals(it.Key, expandedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        expandedInRow = it;
                    }
                }

                itemY += twoLineH + _t.Layout.ItemGap;

                if (expandedInRow != null)
                {
                    expandedInRow.ExpandedTrendRect = new Rectangle(
                        x + innerPad,
                        itemY,
                        Math.Max(20, w - innerPadTotal),
                        expandedChartH - _t.Layout.ItemGap);
                    itemY += expandedChartH;
                }

                buffer2Col.Clear();
            }

            foreach (var it in g.Items)
            {
                it.ExpandedTrendRect = Rectangle.Empty;
                bool isExpanded = expandedKey != null && string.Equals(it.Key, expandedKey, StringComparison.OrdinalIgnoreCase);

                if (isDashboard)
                {
                    FlushBuffer();

                    var pluginVisual = it.ResolvePluginVisualState();
                    if (pluginVisual is { SupportsMeterLayout: true })
                    {
                        bool useRing = globalRing || pluginVisual.Value.Style == MetricVisualStyle.Ring;
                        int effectiveRowH = useRing ? ringRowH : rowH;
                        LayoutStandardMeterItem(it, x, itemY, w, effectiveRowH, innerPad, innerPadTotal, barMinH, barBotGap);
                        itemY += effectiveRowH + _t.Layout.ItemGap;
                    }
                    else
                    {
                        it.Style = MetricRenderStyle.TextOnly;
                        it.Bounds = new Rectangle(x, itemY, w, listRowH);
                        var inner = new Rectangle(x + innerPad, itemY, usableInnerW, listRowH);
                        it.LabelRect = inner;
                        it.ValueRect = inner;
                        it.BarRect = Rectangle.Empty;

                        itemY += listRowH;
                    }

                    if (isExpanded)
                    {
                        it.ExpandedTrendRect = new Rectangle(
                            x + innerPad,
                            itemY + 2,
                            usableInnerW,
                            expandedChartH - 6);
                        itemY += expandedChartH;
                    }
                }
                else if (useSideBySideTwoColumn)
                {
                    buffer2Col.Add(it);
                    if (buffer2Col.Count >= 2) FlushBuffer();
                }
                else if (isTwoColumnGroup)
                {
                    // 窄宽单列保护：卡片内容宽不足以并排显示双列时，退化为整宽上下两行（不绘制进度条）。
                    FlushBuffer();
                    it.Style = MetricRenderStyle.TextOnly;
                    it.Bounds = new Rectangle(x, itemY, w, rowH);
                    int halfH = rowH / 2;
                    it.LabelRect = new Rectangle(x + innerPad, itemY, usableInnerW, halfH);
                    it.ValueRect = new Rectangle(x + innerPad, itemY + halfH, usableInnerW, rowH - halfH);
                    it.BarRect = Rectangle.Empty;
                    itemY += rowH + _t.Layout.ItemGap;

                    if (isExpanded)
                    {
                        it.ExpandedTrendRect = new Rectangle(
                            x + innerPad,
                            itemY,
                            usableInnerW,
                            expandedChartH - _t.Layout.ItemGap);
                        itemY += expandedChartH;
                    }
                }
                else
                {
                    FlushBuffer();

                    bool useRing = globalRing || it.VisualStyle == MetricVisualStyle.Ring;
                    int effectiveRowH = useRing ? ringRowH : rowH;
                    LayoutStandardMeterItem(it, x, itemY, w, effectiveRowH, innerPad, innerPadTotal, barMinH, barBotGap);
                    itemY += effectiveRowH + _t.Layout.ItemGap;

                    if (isExpanded)
                    {
                        it.ExpandedTrendRect = new Rectangle(
                            x + innerPad,
                            itemY,
                            usableInnerW,
                            expandedChartH - _t.Layout.ItemGap);
                        itemY += expandedChartH;
                    }
                }
            }

            FlushBuffer();

            int contentHeight = itemY - startItemY;
            if (!isDashboard && !useSideBySideTwoColumn && contentHeight > 0)
            {
                contentHeight -= _t.Layout.ItemGap;
            }

            int groupHeight = cardHeaderReserved + groupPadding * 2 + contentHeight;
            g.Bounds = new Rectangle(x, y, w, groupHeight);
            return groupHeight;
        }

        private static void LayoutStandardMeterItem(
            MetricItem it,
            int x,
            int itemY,
            int w,
            int effectiveRowH,
            int innerPad,
            int innerPadTotal,
            int barMinH,
            int barBotGap)
        {
            it.Style = MetricRenderStyle.StandardBar;
            it.Bounds = new Rectangle(x, itemY, w, effectiveRowH);
            var inner = new Rectangle(x + innerPad, itemY, Math.Max(20, w - innerPadTotal), effectiveRowH);

            int topH = (int)(inner.Height * 0.60);
            var topRect = new Rectangle(inner.X, inner.Y, inner.Width, topH);
            it.LabelRect = topRect;
            it.ValueRect = topRect;

            int barH = Math.Max(barMinH, (int)(inner.Height * 0.23));
            int barY = inner.Bottom - barH - barBotGap;
            it.BarRect = new Rectangle(inner.X, barY, inner.Width, barH);
        }
    }
}
