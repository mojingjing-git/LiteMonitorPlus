using LiteMonitor.Rendering.Configuration;

namespace LiteMonitor.Rendering.Gpu.Geometry;

/// <summary>
/// 窗体表面与可见主面板几何的单一真源：
/// DirectComposition 启用外部柔阴影/霓虹辉光留白（<see cref="MarginPx"/>）时，
/// <see cref="SurfaceSize"/> = <see cref="PanelSize"/> + 2 * <see cref="MarginPx"/>；
/// 所有布局、场景快照、停靠、贴边钳制与位置持久化一律基于可见面板区域，绝不互相放大。
/// </summary>
public readonly record struct PanelFrameMetrics(
    int MarginPx,
    Size PanelSize,
    Size SurfaceSize)
{
    public Rectangle VisiblePanelInClient =>
        new(MarginPx, MarginPx, PanelSize.Width, PanelSize.Height);

    public Rectangle VisibleBoundsInScreen(Point formLocation) =>
        new(formLocation.X + MarginPx, formLocation.Y + MarginPx, PanelSize.Width, PanelSize.Height);

    public Point FormLocationFromVisibleTopLeft(Point visibleTopLeft) =>
        new(visibleTopLeft.X - MarginPx, visibleTopLeft.Y - MarginPx);

    public Point VisibleTopLeftFromFormLocation(Point formLocation) =>
        new(formLocation.X + MarginPx, formLocation.Y + MarginPx);

    public static PanelFrameMetrics Identity(Size panelSize)
    {
        Size safe = new(Math.Max(1, panelSize.Width), Math.Max(1, panelSize.Height));
        return new PanelFrameMetrics(0, safe, safe);
    }

    public static PanelFrameMetrics Create(Size panelSize, int marginPx)
    {
        int safeMargin = Math.Clamp(marginPx, 0, 64);
        Size safePanel = new(Math.Max(1, panelSize.Width), Math.Max(1, panelSize.Height));
        Size surface = new(safePanel.Width + safeMargin * 2, safePanel.Height + safeMargin * 2);
        return new PanelFrameMetrics(safeMargin, safePanel, surface);
    }

    public static int ResolveMarginPx(
        MaterialRuntimeSettings? settings,
        int deviceDpi,
        bool useDirectComposition)
    {
        if (!useDirectComposition || settings is null)
        {
            return 0;
        }

        if (settings.SurfaceMarginDip <= 0.5f)
        {
            return 0;
        }

        float dpiScale = MathF.Max(1f, deviceDpi / 96f);
        return Math.Clamp((int)MathF.Round(settings.SurfaceMarginDip * dpiScale, MidpointRounding.AwayFromZero), 0, 48);
    }
}
