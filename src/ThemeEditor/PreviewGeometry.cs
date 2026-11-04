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
