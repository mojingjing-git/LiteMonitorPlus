using System;
using System.Collections.Generic;
using System.Drawing;

namespace LiteMonitor.ThemeEditor;

/// <summary>One rounding/scale policy for the GDI image and GPU scene viewport.</summary>
internal static class PreviewGeometry
{
    internal const float MinimumScale = 0.001f;

    internal static int Round(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);

    internal static Rectangle Scale(Rectangle bounds, float scale)
    {
        int left = Round(bounds.Left * scale);
        int top = Round(bounds.Top * scale);
        return Rectangle.FromLTRB(left, top,
            Math.Max(left + 1, Round(bounds.Right * scale)),
            Math.Max(top + 1, Round(bounds.Bottom * scale)));
    }

    internal static Rectangle ScaleOrEmpty(Rectangle bounds, float scale) =>
        bounds.IsEmpty ? bounds : Scale(bounds, scale);

    /// <summary>
    /// 等比缩放分组与组内全部监控项几何矩形（不修改源集合，供缩放预览同步渲染分组与子项）。
    /// </summary>
    internal static List<GroupLayoutInfo> ScaleGroups(IReadOnlyList<GroupLayoutInfo> source, float scale)
    {
        var result = new List<GroupLayoutInfo>(source.Count);
        foreach (GroupLayoutInfo group in source)
        {
            var scaledItems = new List<MetricItem>(group.Items.Count);
            foreach (MetricItem item in group.Items)
            {
                scaledItems.Add(new MetricItem
                {
                    Key = item.Key,
                    Label = item.Label,
                    ShortLabel = item.ShortLabel,
                    Value = item.Value,
                    DisplayValue = item.DisplayValue,
                    TextValue = item.TextValue,
                    Style = item.Style,
                    BoundConfig = item.BoundConfig,
                    Bounds = ScaleOrEmpty(item.Bounds, scale),
                    LabelRect = ScaleOrEmpty(item.LabelRect, scale),
                    ValueRect = ScaleOrEmpty(item.ValueRect, scale),
                    BarRect = ScaleOrEmpty(item.BarRect, scale)
                });
            }

            result.Add(new GroupLayoutInfo(group.GroupName, scaledItems)
            {
                Label = group.Label,
                Bounds = ScaleOrEmpty(group.Bounds, scale)
            });
        }

        return result;
    }

    internal static void OffsetGroups(List<GroupLayoutInfo> groups, int top)
    {
        foreach (GroupLayoutInfo group in groups)
        {
            group.Bounds = Offset(group.Bounds);
            foreach (MetricItem item in group.Items)
            {
                item.Bounds = Offset(item.Bounds);
                item.LabelRect = Offset(item.LabelRect);
                item.ValueRect = Offset(item.ValueRect);
                item.BarRect = Offset(item.BarRect);
            }
        }

        Rectangle Offset(Rectangle value) => value.IsEmpty
            ? value : new Rectangle(value.X, value.Y + top, value.Width, value.Height);
    }
}
