using System.Collections.Immutable;
using System.Diagnostics;
using LiteMonitor.Rendering.Capture;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Geometry;
using LiteMonitor.Rendering.Gpu.Pipeline;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.src.Core;
using LiteMonitor.ThemeEditor;

namespace LiteMonitor.Rendering.Presentation;

public sealed record OffscreenThemeRenderRequest(
    Theme Theme,
    string OutputPath,
    bool Horizontal = false,
    int? WidthPx = null,
    int? HeightPx = null,
    int Dpi = 96,
    string Backdrop = "vibrant",
    double AnimationSeconds = 1.2,
    bool IncludeOuterMargin = true);

public sealed record OffscreenThemeRenderResult(
    bool Success,
    string? Error,
    string OutputPath,
    string Family,
    string BackdropMode,
    double ElapsedMilliseconds,
    SceneCaptureMetrics? Metrics);

/// <summary>
/// 零 HWND 纯离屏 GPU 主题渲染器：
/// 共用于主题导出（<see cref="ThemeExportService"/>）、设置页预览快照（<c>ThemePreviewService</c>）
/// 以及 AI CLI 工具 <c>ThemeRenderHost</c>，彻底移除隐藏 WinForms 窗体临时方案。
/// </summary>
public static class OffscreenThemeRenderer
{
    public static OffscreenThemeRenderResult RenderToPng(OffscreenThemeRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Stopwatch sw = Stopwatch.StartNew();

        Theme theme = request.Theme;
        if (theme.Rendering is null || !theme.Rendering.IsGpuRequested)
        {
            return Fail(request.OutputPath, "theme_rendering_not_gpu", "主题缺少有效的 GPU rendering 配置。", sw);
        }

        IReadOnlyList<string> validationErrors = theme.Rendering.Validate();
        if (validationErrors.Count > 0)
        {
            return Fail(request.OutputPath, "theme_rendering_invalid", string.Join("; ", validationErrors), sw);
        }

        ShaderFamily family = theme.Rendering.ResolveFamily();
        string familyId = ThemeSchemaRegistry.ToFamilyId(family);
        BackdropSourceMode backdropMode = theme.Rendering.ResolveBackdropMode();
        string backdropModeId = ThemeSchemaRegistry.ToBackdropModeId(backdropMode);
        MaterialKind materialKind = ThemeSchemaRegistry.ToLegacyMaterialId(family) == ThemeRenderingConfig.LiquidGlassMaterial
            ? MaterialKind.LiquidGlass
            : MaterialKind.CyberPunk;

        int dpi = Math.Clamp(request.Dpi, 96, 288);
        float dpiScale = dpi / 96f;

        Theme workingTheme = ThemePreviewControl.CreatePreviewTheme(theme, dpiScale);
        MaterialRuntimeSettings runtimeSettings = MaterialRuntimeSettings.Create(
            theme.Rendering,
            materialKind,
            theme);

        bool transparentOutput = string.Equals(request.Backdrop, "transparent", StringComparison.OrdinalIgnoreCase);
        int marginPx = request.IncludeOuterMargin
            ? PanelFrameMetrics.ResolveMarginPx(runtimeSettings, dpi, useDirectComposition: true)
            : 0;

        int panelW;
        int panelH;
        SceneSnapshot scene;
        RenderGenerations generations = new(1, 1, 1, 1, 1);

        if (request.Horizontal)
        {
            bool builtLocalFonts = workingTheme.FontItem is null || workingTheme.FontValue is null;
            if (builtLocalFonts)
            {
                workingTheme.BuildFonts();
            }

            try
            {
                int initialW = request.WidthPx ?? Math.Max(320, (int)MathF.Round(460 * dpiScale));
                List<MetricItem> mockMetrics = ThemePreviewScene.CreateMetrics();
                List<Column> cols = ThemePreviewScene.BuildColumns(mockMetrics, singleLine: false);
                var settings = new Settings { HorizontalSingleLine = false };
                var hxLayout = new HorizontalLayout(
                    workingTheme,
                    initialW,
                    LayoutMode.Horizontal,
                    settings,
                    measurementControl: null,
                    dpiSource: new OffscreenDpiSource(dpi),
                    metrics: null);
                int builtH = hxLayout.Build(cols);
                panelW = request.WidthPx ?? Math.Max(hxLayout.PanelWidth, (int)MathF.Round(240 * dpiScale));
                panelH = request.HeightPx ?? Math.Max(builtH, Math.Max(hxLayout.MinPanelHeight, (int)MathF.Round(44 * dpiScale)));
                scene = UiSceneSnapshotAdapter.BuildHorizontal(
                    cols,
                    generations,
                    new Rectangle(0, 0, panelW, panelH),
                    dpi);
            }
            finally
            {
                if (builtLocalFonts)
                {
                    workingTheme.DisposeFonts();
                }
            }
        }
        else
        {
            // workingTheme.Layout 已由 CreatePreviewTheme(theme, dpiScale) 完成一次物理像素缩放，禁止重复乘以 dpiScale
            int defaultPhysicalW = workingTheme.Layout?.Width is > 140
                ? workingTheme.Layout.Width
                : (int)MathF.Round(264 * dpiScale);
            panelW = request.WidthPx ?? Math.Max(UILayout.MinPanelWidthDip, defaultPhysicalW);
            if (workingTheme.Layout is not null)
            {
                workingTheme.Layout.Width = panelW;
            }

            List<GroupLayoutInfo> groups = ThemePreviewControl.CreateMockGroups();
            UILayout layout = new(workingTheme);
            int builtH = layout.Build(groups);
            panelH = request.HeightPx ?? Math.Max(builtH, (int)MathF.Round(340 * dpiScale));

            scene = UiSceneSnapshotAdapter.Build(
                groups,
                generations,
                new Rectangle(0, 0, panelW, panelH),
                dpi,
                isHorizontal: false,
                notices: null,
                groupTitleOffset: workingTheme.Layout?.GroupTitleOffset ?? 6);
            scene = InjectMockSparklines(scene);
        }

        int surfaceW = panelW + marginPx * 2;
        int surfaceH = panelH + marginPx * 2;
        Rectangle panelRectInSurface = new(marginPx, marginPx, panelW, panelH);

        GpuResourceLedger ledger = new(byteBudget: 512L * 1024 * 1024, resourceBudget: 128);
        if (!GpuSceneRenderer.TryCreateOffscreen(
                generations,
                surfaceW,
                surfaceH,
                materialKind,
                ledger,
                runtimeSettings,
                dpi,
                userScale: 1f,
                out GpuSceneRenderer? renderer,
                out string? createCode,
                out string? createMsg))
        {
            return Fail(request.OutputPath, createCode ?? "gpu_offscreen_create_failed", createMsg ?? "离屏 GPU 渲染器初始化失败。", sw);
        }

        try
        {
            using GpuSceneRenderer active = renderer!;
            ConfigureOffscreenBackdrop(active, runtimeSettings, request.Backdrop, surfaceW, surfaceH, transparentOutput);

            active.SetWindowOpacity(1.0f);
            active.Render(
                scene,
                generations,
                new Rectangle(0, 0, surfaceW, surfaceH),
                TimeSpan.FromSeconds(Math.Max(0, request.AnimationSeconds)),
                captureRequested: false,
                horizontalLayout: request.Horizontal,
                materialRoot: panelRectInSurface,
                drawForeground: true,
                syncInterval: 0);

            // Second frame lets GPU timestamp queries resolve cleanly if supported
            active.Render(
                scene,
                generations,
                new Rectangle(0, 0, surfaceW, surfaceH),
                TimeSpan.FromSeconds(Math.Max(0, request.AnimationSeconds) + 0.016),
                captureRequested: false,
                horizontalLayout: request.Horizontal,
                materialRoot: panelRectInSurface,
                drawForeground: true,
                syncInterval: 0);

            SceneCaptureMetrics metrics = active.CaptureScenePng(request.OutputPath);
            sw.Stop();
            return new OffscreenThemeRenderResult(
                Success: File.Exists(request.OutputPath),
                Error: null,
                OutputPath: Path.GetFullPath(request.OutputPath),
                Family: familyId,
                BackdropMode: backdropModeId,
                ElapsedMilliseconds: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Metrics: metrics);
        }
        catch (Exception ex)
        {
            return Fail(request.OutputPath, "gpu_offscreen_render_failed", ex.Message, sw);
        }
    }

    private static void ConfigureOffscreenBackdrop(
        GpuSceneRenderer renderer,
        MaterialRuntimeSettings settings,
        string backdrop,
        int surfaceW,
        int surfaceH,
        bool transparentOutput)
    {
        string mode = (backdrop ?? "vibrant").Trim().ToLowerInvariant();

        if (settings.GlassStyle == GlassSurfaceStyle.FloatingToolbar)
        {
            renderer.TrySetFixedBackground(ToolbarPreviewSurface.CreateInput(surfaceW, surfaceH), out _, out _);
            renderer.SetStudioCanvas(
                transparentOutput ? StudioCanvasMode.TransparentPremultiplied : StudioCanvasMode.BackdropSurface);
            return;
        }

        if (mode == "wallpaper")
        {
            FixedBackgroundInput? realWp = WallpaperBackdropService.LoadSynchronouslyForMonitor(IntPtr.Zero, out _);
            if (realWp is not null)
            {
                renderer.TrySetFixedBackground(realWp, out _, out _);
                renderer.SetStudioCanvas(
                    transparentOutput ? StudioCanvasMode.TransparentPremultiplied : StudioCanvasMode.BackdropSurface);
                return;
            }
            mode = "vibrant";
        }

        if (mode == "procedural")
        {
            renderer.ClearFixedBackground();
            renderer.SetStudioCanvas(
                transparentOutput ? StudioCanvasMode.TransparentPremultiplied : StudioCanvasMode.SolidCanvas,
                new RgbaColor(0.06f, 0.08f, 0.12f, 1.0f));
            return;
        }

        if (mode is "vibrant" or "light" or "dark")
        {
            bool wantsSyntheticWallpaper =
                settings.BackdropMode is BackdropSourceMode.Wallpaper or BackdropSourceMode.Live ||
                settings.Family == ShaderFamily.LiquidGlass;

            if (wantsSyntheticWallpaper && settings.BackdropMode != BackdropSourceMode.Procedural)
            {
                int overscan = GpuRenderGraph.OverscanPx;
                FixedBackgroundInput synthetic = WallpaperBackdropService.CreateSyntheticStudioWallpaper(
                    surfaceW + overscan * 2,
                    surfaceH + overscan * 2,
                    mode);
                synthetic.AbsoluteScreenBounds = new Rectangle(-overscan, -overscan, synthetic.Width, synthetic.Height);
                renderer.TrySetFixedBackground(synthetic, out _, out _);
            }

            if (transparentOutput)
            {
                renderer.SetStudioCanvas(StudioCanvasMode.TransparentPremultiplied);
            }
            else if (settings.BackdropMode is BackdropSourceMode.None or BackdropSourceMode.Procedural)
            {
                RgbaColor canvas = mode == "light"
                    ? new RgbaColor(0.92f, 0.94f, 0.97f, 1f)
                    : new RgbaColor(0.06f, 0.075f, 0.11f, 1f);
                renderer.SetStudioCanvas(StudioCanvasMode.SolidCanvas, canvas);
            }
            else
            {
                renderer.SetStudioCanvas(StudioCanvasMode.BackdropSurface);
            }
            return;
        }

        // transparent fallback
        if (settings.Family == ShaderFamily.LiquidGlass && settings.BackdropMode != BackdropSourceMode.Procedural)
        {
            int overscan = GpuRenderGraph.OverscanPx;
            FixedBackgroundInput synthetic = WallpaperBackdropService.CreateSyntheticStudioWallpaper(
                surfaceW + overscan * 2,
                surfaceH + overscan * 2,
                "vibrant");
            synthetic.AbsoluteScreenBounds = new Rectangle(-overscan, -overscan, synthetic.Width, synthetic.Height);
            renderer.TrySetFixedBackground(synthetic, out _, out _);
        }
        renderer.SetStudioCanvas(StudioCanvasMode.TransparentPremultiplied);
    }

    internal static SceneSnapshot InjectMockSparklines(SceneSnapshot scene)
    {
        ImmutableArray<SceneGroup>.Builder groups = ImmutableArray.CreateBuilder<SceneGroup>(scene.Groups.Length);
        int seriesSeed = 0;
        foreach (SceneGroup group in scene.Groups)
        {
            ImmutableArray<SceneMetric>.Builder metrics = ImmutableArray.CreateBuilder<SceneMetric>(group.Metrics.Length);
            foreach (SceneMetric metric in group.Metrics)
            {
                seriesSeed++;
                if (metric.Trend.Length >= 2)
                {
                    metrics.Add(metric);
                    continue;
                }

                double baseVal = metric.NormalizedValue ?? 0.42;
                ImmutableArray<double>.Builder pts = ImmutableArray.CreateBuilder<double>(20);
                for (int i = 0; i < 20; i++)
                {
                    double wave = 0.16 * Math.Sin(i * 0.48 + seriesSeed * 1.3)
                                + 0.08 * Math.Cos(i * 0.95 - seriesSeed * 0.7);
                    double ramp = (i / 19.0 - 0.5) * 0.12;
                    pts.Add(Math.Clamp(baseVal + wave + ramp, 0.06, 0.96));
                }

                metrics.Add(metric with { Trend = pts.MoveToImmutable() });
            }

            groups.Add(group with { Metrics = metrics.MoveToImmutable() });
        }

        return scene with { Groups = groups.MoveToImmutable() };
    }

    private sealed class OffscreenDpiSource(int dpi) : IDisplayDpiSource
    {
        public bool TryGetDpi(out int value)
        {
            value = dpi;
            return dpi > 0;
        }
    }

    private static OffscreenThemeRenderResult Fail(string path, string code, string message, Stopwatch sw)
    {
        sw.Stop();
        return new OffscreenThemeRenderResult(
            Success: false,
            Error: $"{code}: {message}",
            OutputPath: path,
            Family: string.Empty,
            BackdropMode: string.Empty,
            ElapsedMilliseconds: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            Metrics: null);
    }
}
