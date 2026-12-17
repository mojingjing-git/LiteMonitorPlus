using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.Contracts;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Effects;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Gpu.Geometry;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Trends;
using LiteMonitor.src.UI.Helpers;
using LiteMonitor.UI.Helpers;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class GpuThemePlatformV2Tests
{
    [Fact]
    public void ThemeSchemaRegistry_CoversAllSixFamiliesAndScaffoldsValidThemes()
    {
        JsonObject schema = ThemeSchemaRegistry.BuildSchemaDocument();
        JsonArray families = schema["families"]!.AsArray();
        JsonArray parameters = schema["parameters"]!.AsArray();

        Assert.Equal(6, families.Count);
        Assert.True(parameters.Count >= 40, $"Expected rich open parameter catalog, got {parameters.Count}.");

        foreach (ShaderFamily family in Enum.GetValues<ShaderFamily>())
        {
            JsonObject scaffold = ThemeSchemaRegistry.BuildScaffoldTheme(family, $"Test_{family}");
            string json = scaffold.ToJsonString();
            Theme? theme = JsonSerializer.Deserialize<Theme>(json, ThemeManager.CreateSerializerOptions());

            Assert.NotNull(theme);
            Assert.NotNull(theme!.Rendering);
            Assert.Equal(family, theme.Rendering!.ResolveFamily());
            Assert.Empty(theme.Rendering.Validate());
            Assert.Null(theme.Backdrop);
            Assert.Equal(0, theme.Layout.FrameStyle);
            Assert.Equal(0, theme.Layout.Scanline);
            Assert.Equal(0, theme.Layout.Glow);
            Assert.Equal(0, theme.Layout.Grid);
        }
    }

    [Fact]
    public void RenderingRoutePolicy_WallpaperModeSkipsDesktopCaptureAndLiveFallsBackCleanly()
    {
        ThemeRenderingConfig wallpaperGlass = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "liquid_glass",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("wallpaper")
            }
        };

        RenderingRouteDecision wallpaperDecision = RenderingRoutePolicy.Decide(new(
            wallpaperGlass,
            LiveBackgroundEnabled: false,
            WdaCapturePolicyAccepted: false,
            SafeMode: false));

        Assert.Equal(RenderingRoute.GpuFixedInput, wallpaperDecision.Route);
        Assert.False(wallpaperDecision.CaptureRequested);
        Assert.Null(wallpaperDecision.FallbackCode);

        ThemeRenderingConfig liveGlass = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "liquid_glass",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("live")
            }
        };

        RenderingRouteDecision deniedLive = RenderingRoutePolicy.Decide(new(
            liveGlass,
            LiveBackgroundEnabled: false,
            WdaCapturePolicyAccepted: false,
            SafeMode: false));

        Assert.Equal(RenderingRoute.GpuFixedInput, deniedLive.Route);
        Assert.Equal(BackdropSourceMode.Wallpaper, deniedLive.EffectiveBackdropMode);
        Assert.False(deniedLive.CaptureRequested);
        Assert.Equal("wda_capture_policy_not_accepted", deniedLive.FallbackCode);

        // 显式 backdropMode="live" 的主题（如 LiquidGlass_Live）只要 WDA 隐私确认通过，
        // 即使全局 GpuLiveBackgroundEnabled 为 false，也直接启用实时桌面与底层窗口捕获。
        RenderingRouteDecision acceptedExplicitLive = RenderingRoutePolicy.Decide(new(
            liveGlass,
            LiveBackgroundEnabled: false,
            WdaCapturePolicyAccepted: true,
            SafeMode: false));

        Assert.Equal(RenderingRoute.GpuLiveBackground, acceptedExplicitLive.Route);
        Assert.Equal(BackdropSourceMode.Live, acceptedExplicitLive.EffectiveBackdropMode);
        Assert.True(acceptedExplicitLive.CaptureRequested);
        Assert.Null(acceptedExplicitLive.FallbackCode);

        // wallpaper 主题在用户显式开启全局实时背景开关时同步升级为实时穿透捕获。
        RenderingRouteDecision upgradedWallpaper = RenderingRoutePolicy.Decide(new(
            wallpaperGlass,
            LiveBackgroundEnabled: true,
            WdaCapturePolicyAccepted: true,
            SafeMode: false));

        Assert.Equal(RenderingRoute.GpuLiveBackground, upgradedWallpaper.Route);
        Assert.Equal(BackdropSourceMode.Live, upgradedWallpaper.EffectiveBackdropMode);
        Assert.True(upgradedWallpaper.CaptureRequested);
        Assert.Null(upgradedWallpaper.FallbackCode);

        Assert.True(ThemeLiveCaptureConsentHelper.ThemeExplicitlyRequestsLiveBackdrop("LiquidGlass_GPU"));
        Assert.False(ThemeLiveCaptureConsentHelper.ThemeExplicitlyRequestsLiveBackdrop("FrostedMinimal_Dark"));

        // Workstream B: FullscreenEcoCoordinator 迟滞状态机 + 防落盘过滤器验证
        var fakeTime = new FakeClock(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        var fakeDetector = new FakeFullscreenDetector();
        var eco = new FullscreenEcoCoordinator(
            fakeDetector,
            fakeTime,
            enterDelay: TimeSpan.FromSeconds(2),
            exitDelay: TimeSpan.FromSeconds(2.5));

        fakeDetector.State = new FullscreenActivityState(IsAnyMonitorFullscreen: true, CoversWindowMonitor: false);
        Assert.False(eco.Step(new IntPtr(1), autoEcoEnabled: true, out _, out _)); // 0s: 仅进入 pending
        fakeTime.Advance(TimeSpan.FromSeconds(1.5));
        Assert.False(eco.Step(new IntPtr(1), autoEcoEnabled: true, out _, out _)); // < 2s: 未触发
        fakeTime.Advance(TimeSpan.FromSeconds(0.6));
        Assert.True(eco.Step(new IntPtr(1), autoEcoEnabled: true, out _, out var enteredMode));
        Assert.Equal(FullscreenEcoMode.SecondaryMonitorEco, enteredMode);

        // 临时情景期间后台 SettingsHelper.TransientSaveSanitizer 必须还原基线皮肤，绝不把临时情景写盘
        var liveCfg = new Settings { Skin = "LiquidGlass_GPU", HorizontalMode = false };
        var gameProjection = LiteMonitor.src.Core.Scenarios.ScenarioProjection.Capture(new Settings { Skin = "FrostedMinimal_Dark", HorizontalMode = true });
        eco.BeginTransientScenario(liveCfg, gameProjection);
        Assert.Equal("FrostedMinimal_Dark", liveCfg.Skin);
        Assert.True(liveCfg.HorizontalMode);
        Assert.NotNull(SettingsHelper.TransientSaveSanitizer);
        Settings sanitizedForDisk = SettingsHelper.TransientSaveSanitizer!(liveCfg);
        Assert.Equal("LiquidGlass_GPU", sanitizedForDisk.Skin);
        Assert.False(sanitizedForDisk.HorizontalMode);

        // 退出全屏并还原基线
        Assert.True(eco.RestoreTransientScenario(liveCfg));
        Assert.Equal("LiquidGlass_GPU", liveCfg.Skin);
        Assert.False(liveCfg.HorizontalMode);
        Assert.Null(SettingsHelper.TransientSaveSanitizer);

        // Workstream D1：插件可视化状态存储、有界趋势、格式化进度覆盖、布局与 Web 快照输出
        var store = new LiteMonitor.Plugins.PluginVisualStateStore(capacityPerSeries: 4, maxSeries: 2);
        var vState = new LiteMonitor.Core.PluginVisualState(
            LiteMonitor.Core.MetricVisualStyle.Ring,
            Value: 72.5,
            Ratio: null,
            Min: 0,
            Max: 100,
            EnableSparkline: true,
            ColorStateOverride: 1);
        for (int i = 0; i < 6; i++)
        {
            store.SetState("demo.quota", vState with { Value = 50 + i * 5 });
        }
        Span<double> recent = stackalloc double[8];
        int nRecent = store.CopyRecentValues("DASH.demo.quota", null, recent);
        Assert.Equal(4, nRecent); // 有界环形缓冲上限生效
        Assert.Equal(75.0, recent[3]);

        var pluginItem = new MetricItem
        {
            Key = "DASH.demo.quota",
            TextValue = "75%",
            PluginVisualResolver = k => store.GetState(k),
            PluginColorResolver = _ => null
        };
        _ = pluginItem.GetFormattedText(isHorizontal: false);
        Assert.Equal(0.75, pluginItem.CachedPercent, 3);
        Assert.Equal(1, pluginItem.CachedColorState);
        Assert.Equal(LiteMonitor.Core.MetricVisualStyle.Ring, pluginItem.VisualStyle);

        var dashGroup = new GroupLayoutInfo("DASH", new List<MetricItem> { pluginItem });
        var layoutTheme = new Theme();
        _ = new UILayout(layoutTheme).Build(new List<GroupLayoutInfo> { dashGroup });
        Assert.Equal(MetricRenderStyle.StandardBar, pluginItem.Style);
        Assert.True(pluginItem.BarRect.Width > 0);

        using var ms = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(ms))
        {
            LiteMonitor.src.WebServer.LiteWebServer.WriteSnapshotItemJson(
                writer,
                new MonitorItemConfig { Key = "DASH.demo.quota" },
                "Quota",
                "DASH",
                "DASH",
                0,
                fpsDemand: false,
                hasFpsData: false,
                _ => null,
                k => k == "demo.quota" ? "75" : "",
                present: null,
                readPluginVisual: k => store.GetState(k));
        }
        string webRowJson = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("\"pct\":75", webRowJson);
        Assert.Contains("\"viz\":\"ring\"", webRowJson);
        Assert.Contains("\"sts\":1", webRowJson);

        store.RemoveByKeys(new[] { "demo.quota" });
        Assert.Null(store.GetState("DASH.demo.quota"));
        Assert.Equal(0, store.CopyRecentValues("DASH.demo.quota", null, recent));

        // Workstream D2：Bento 网格断点 (>=340 DIP 双列 / <340 DIP 单列)、圆环表盘、悬停统计与 90s 内联趋势展开
        var cpuItem = new MetricItem { Key = "CPU.Load", Label = "CPU", Value = 64f, DisplayValue = 64f };
        var gpuItem = new MetricItem { Key = "GPU.Load", Label = "GPU", Value = 42f, DisplayValue = 42f };
        var memItem = new MetricItem { Key = "MEM.Load", Label = "MEM", Value = 58f, DisplayValue = 58f };
        var gCpu = new GroupLayoutInfo("CPU", new List<MetricItem> { cpuItem }) { Label = "CPU" };
        var gGpu = new GroupLayoutInfo("GPU", new List<MetricItem> { gpuItem }) { Label = "GPU" };
        var gMem = new GroupLayoutInfo("MEM", new List<MetricItem> { memItem }) { Label = "MEM" };
        var bentoTheme = new Theme();
        bentoTheme.Layout.Width = 420;
        bentoTheme.Layout.LayoutScale = 1.0f;
        var bentoLayout = new UILayout(bentoTheme);
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu, gMem },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "RingGauge", ExpandedMetricKey: "MEM.Load"));

        // CPU 与 GPU 并排同 Y，MEM 含展开项独占全宽且分配 ExpandedTrendRect
        Assert.Equal(gCpu.Bounds.Y, gGpu.Bounds.Y);
        Assert.True(gGpu.Bounds.X > gCpu.Bounds.X);
        Assert.Equal(gCpu.Bounds.Height, gGpu.Bounds.Height);
        Assert.True(gMem.Bounds.Width > gCpu.Bounds.Width * 1.5);
        Assert.True(memItem.ExpandedTrendRect.Height >= 80);

        // 窄宽 (<340 DIP) 自动退回单列；恰好 340 DIP 含主题 Padding 也启用双列
        bentoTheme.Layout.Padding = 14;
        bentoTheme.Layout.Width = 240;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "RingGauge"));
        Assert.Equal(gCpu.Bounds.X, gGpu.Bounds.X);
        Assert.True(gGpu.Bounds.Y > gCpu.Bounds.Y);

        bentoTheme.Layout.Width = UILayout.BentoMinPanelWidthDip;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "Auto"));
        Assert.Equal(gCpu.Bounds.Y, gGpu.Bounds.Y);
        Assert.True(gGpu.Bounds.X > gCpu.Bounds.X);

        // 超窄宽（120 px）单列保护：NET/DISK/DATA 组内双列自动退化为单列整宽上下行，恢复正常宽度时还原双列
        var netUp = new MetricItem { Key = "NET.Up", Label = "上传", Value = 128f, DisplayValue = 128f };
        var netDown = new MetricItem { Key = "NET.Down", Label = "下载", Value = 512f, DisplayValue = 512f };
        var gNet = new GroupLayoutInfo("NET", new List<MetricItem> { netUp, netDown }) { Label = "NET" };
        bentoTheme.Layout.Padding = 12;
        bentoTheme.Layout.Width = UILayout.MinPanelWidthDip;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gNet },
            new UILayoutOptions(PanelLayoutMode: "SingleColumn", MetricCardStyle: "Auto"));
        Assert.Equal(MetricRenderStyle.TextOnly, netUp.Style);
        Assert.Equal(MetricRenderStyle.TextOnly, netDown.Style);
        Assert.Equal(netUp.Bounds.X, netDown.Bounds.X);
        Assert.True(netDown.Bounds.Y > netUp.Bounds.Y);
        Assert.Equal(gNet.Bounds.Width, netUp.Bounds.Width);
        Assert.True(netUp.LabelRect.Width > 0 && netUp.ValueRect.Width > 0);
        Assert.Equal(Rectangle.Empty, netUp.BarRect);

        bentoTheme.Layout.Width = 240;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gNet },
            new UILayoutOptions(PanelLayoutMode: "SingleColumn", MetricCardStyle: "Auto"));
        Assert.Equal(MetricRenderStyle.TwoColumn, netUp.Style);
        Assert.Equal(MetricRenderStyle.TwoColumn, netDown.Style);
        Assert.Equal(netUp.Bounds.Y, netDown.Bounds.Y);
        Assert.True(netDown.Bounds.X > netUp.Bounds.X);

        // 5+ 监控项的 CPU 与 GPU 卡片在 Bento 下仍可正常并排双列，DASH 维持通栏
        var richDash = new GroupLayoutInfo("DASH", new List<MetricItem>
        {
            new MetricItem { Key = "DASH.Uptime", Label = "Uptime", TextValue = "1d" }
        }) { Label = "DASH" };
        var richCpu = new GroupLayoutInfo("CPU", Enumerable.Range(0, 5)
            .Select(i => new MetricItem { Key = $"CPU.M{i}", Label = $"C{i}", Value = 50f, DisplayValue = 50f }).ToList()) { Label = "CPU" };
        var richGpu = new GroupLayoutInfo("GPU.0", Enumerable.Range(0, 6)
            .Select(i => new MetricItem { Key = $"GPU.0.M{i}", Label = $"G{i}", Value = 40f, DisplayValue = 40f }).ToList()) { Label = "GPU" };
        bentoTheme.Layout.Width = UILayout.BentoRecommendedPanelWidthDip;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { richDash, richCpu, richGpu },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "Auto"));
        Assert.True(richDash.Bounds.Width > richCpu.Bounds.Width * 1.5);
        Assert.Equal(richCpu.Bounds.Y, richGpu.Bounds.Y);
        Assert.True(richGpu.Bounds.X > richCpu.Bounds.X);
        Assert.Equal(richCpu.Bounds.Height, richGpu.Bounds.Height);

        // Settings diff 识别 PanelLayoutMode 与 MetricCardStyle 变更触发 UiGroup 应用
        var beforeLayout = new Settings { PanelLayoutMode = "SingleColumn", MetricCardStyle = "Auto", PanelWidth = 240 };
        var afterLayout = beforeLayout.CloneForDiff();
        afterLayout.PanelLayoutMode = "BentoGrid";
        afterLayout.MetricCardStyle = "SparklineCard";
        var (layoutPlan, layoutDiffs) = LiteMonitor.src.Core.Actions.AppActions.ResolveSaveApplyPlan(beforeLayout, afterLayout);
        Assert.True(layoutPlan.UiGroup);
        Assert.Contains(layoutDiffs, d => d.Field == "PanelLayoutMode");
        Assert.Contains(layoutDiffs, d => d.Field == "MetricCardStyle");

        // 前景绘制命令包含 RingTrack / RingFill / CardHoverOverlay / InlineTrendChart，以及 Bar / SparklineCard 全局覆写
        bentoTheme.Layout.Width = 420;
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu, gMem },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "RingGauge", ExpandedMetricKey: "MEM.Load"));
        var d2Trend = new LiteMonitor.Plugins.PluginVisualStateStore();
        for (int i = 0; i < 12; i++)
        {
            d2Trend.SetState("MEM.Load", new LiteMonitor.Core.PluginVisualState(
                LiteMonitor.Core.MetricVisualStyle.Sparkline, 40 + i * 2, null, 0, 100, true, null));
            d2Trend.SetState("CPU.Load", new LiteMonitor.Core.PluginVisualState(
                LiteMonitor.Core.MetricVisualStyle.Sparkline, 30 + i * 3, null, 0, 100, true, null));
        }
        var d2Scene = LiteMonitor.Rendering.Scene.UiSceneSnapshotAdapter.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu, gMem },
            new LiteMonitor.Rendering.Contracts.RenderGenerations(1, 1, 1, 1, 1),
            new System.Drawing.Rectangle(0, 0, 420, 400),
            dpi: 96,
            isHorizontal: false,
            headerPlacementOverride: LiteMonitor.Rendering.Configuration.GroupHeaderPlacement.Inside,
            metricCardStyle: "RingGauge",
            hoveredMetricId: "CPU.Load",
            expandedMetricId: "MEM.Load",
            interactionTrendReader: d2Trend);
        var d2List = LiteMonitor.Rendering.Gpu.Foreground.ForegroundDrawListBuilder.Build(d2Scene);
        Assert.Contains(d2List.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.RingTrack);
        Assert.Contains(d2List.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.RingFill);
        Assert.Contains(d2List.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.CardHoverOverlay);
        Assert.Contains(d2List.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.InlineTrendChart && c.SparklinePoints.Length >= 10);

        // MetricCardStyle=Bar 强制线性条（即使主题 SparklineEnabled=true）；SparklineCard 强制趋势曲线（即使主题 SparklineEnabled=false）
        _ = bentoLayout.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu },
            new UILayoutOptions(PanelLayoutMode: "BentoGrid", MetricCardStyle: "Auto"));
        var sparkScene = LiteMonitor.Rendering.Scene.UiSceneSnapshotAdapter.Build(
            new List<GroupLayoutInfo> { gCpu, gGpu },
            new LiteMonitor.Rendering.Contracts.RenderGenerations(1, 1, 1, 1, 1),
            new System.Drawing.Rectangle(0, 0, 420, 300),
            dpi: 96,
            isHorizontal: false,
            secondaryTrendReader: d2Trend,
            headerPlacementOverride: LiteMonitor.Rendering.Configuration.GroupHeaderPlacement.Inside,
            metricCardStyle: "SparklineCard");
        var sparkList = LiteMonitor.Rendering.Gpu.Foreground.ForegroundDrawListBuilder.Build(
            sparkScene,
            horizontalLayout: false,
            new ForegroundBuildOptions(SparklineEnabled: false));
        Assert.Contains(sparkList.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.Sparkline);

        var barScene = sparkScene with { MetricCardStyle = "Bar" };
        var barList = LiteMonitor.Rendering.Gpu.Foreground.ForegroundDrawListBuilder.Build(
            barScene,
            horizontalLayout: false,
            new ForegroundBuildOptions(SparklineEnabled: true));
        Assert.DoesNotContain(barList.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.Sparkline);
        Assert.Contains(barList.Commands, c => c.Kind == LiteMonitor.Rendering.Gpu.Foreground.ForegroundCommandKind.ProgressFill);
    }

    private sealed class FakeFullscreenDetector : IFullscreenActivityDetector
    {
        public FullscreenActivityState State { get; set; }
        public FullscreenActivityState Detect(IntPtr windowHandle) => State;
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeClock(DateTimeOffset start) => _now = start;
        public void Advance(TimeSpan delta) => _now += delta;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    [Fact]
    public void RenderDemandTracker_EntersIdleSleepAndWakesOnDragOrPointerHover()
    {
        long fakeNow = Stopwatch.Frequency * 10;
        var tracker = new RenderDemandTracker(
            timestampProvider: () => fakeNow,
            dragBoostMilliseconds: 180,
            pointerFadeInMilliseconds: 100,
            pointerFadeOutMilliseconds: 200);

        // First frame must render
        RenderDemandDecision first = tracker.Evaluate(
            hasContinuousAnimation: false,
            isLiveCaptureActive: false,
            hasFirstFrame: false,
            pointerLightEnabled: true);
        Assert.True(first.ShouldRender);
        Assert.False(first.IsIdleSleeping);
        tracker.ConsumeRendered();

        // After first frame with no animation/capture/dirty state -> enters zero-GPU idle sleep
        RenderDemandDecision idle = tracker.Evaluate(
            hasContinuousAnimation: false,
            isLiveCaptureActive: false,
            hasFirstFrame: true,
            pointerLightEnabled: true);
        Assert.False(idle.ShouldRender);
        Assert.True(idle.IsIdleSleeping);
        Assert.True(tracker.IsIdleSleeping);

        // Moving window wakes tracker and activates drag boost window
        tracker.MarkWindowMoved();
        RenderDemandDecision dragging = tracker.Evaluate(
            hasContinuousAnimation: false,
            isLiveCaptureActive: false,
            hasFirstFrame: true,
            pointerLightEnabled: true);
        Assert.True(dragging.ShouldRender);
        Assert.True(dragging.InDragBoost);
        tracker.ConsumeRendered();

        // Advance past drag boost window (250ms) -> returns to idle sleep
        fakeNow += Stopwatch.Frequency / 4;
        RenderDemandDecision postDrag = tracker.Evaluate(
            hasContinuousAnimation: false,
            isLiveCaptureActive: false,
            hasFirstFrame: true,
            pointerLightEnabled: true);
        Assert.False(postDrag.ShouldRender);
        Assert.True(postDrag.IsIdleSleeping);

        // Pointer hover ramps specular light smoothly and eventually settles
        tracker.UpdatePointer(120f, 80f, hovered: true);
        fakeNow += Stopwatch.Frequency / 20; // +50ms (50% ramp)
        RenderDemandDecision hovering = tracker.Evaluate(
            hasContinuousAnimation: false,
            isLiveCaptureActive: false,
            hasFirstFrame: true,
            pointerLightEnabled: true);
        Assert.True(hovering.ShouldRender);
        Assert.True(hovering.PointerIntensity > 0.1f && hovering.PointerIntensity < 1.0f);
    }

    [Fact]
    public void PanelFrameMetrics_AndAutoHideLogic_KeepVisibleBoundsSymmetricWithOuterShadowMargin()
    {
        PanelFrameMetrics metrics = PanelFrameMetrics.Create(new Size(268, 520), marginPx: 18);
        Assert.Equal(new Size(304, 556), metrics.SurfaceSize);
        Assert.Equal(new Rectangle(18, 18, 268, 520), metrics.VisiblePanelInClient);

        Point visibleTopLeft = new(100, 50);
        Point formLoc = metrics.FormLocationFromVisibleTopLeft(visibleTopLeft);
        Assert.Equal(new Point(82, 32), formLoc);
        Assert.Equal(visibleTopLeft, metrics.VisibleTopLeftFromFormLocation(formLoc));

        Rectangle workArea = new(0, 0, 1920, 1040);
        // Clamp must keep visible panel inside screen, allowing shadow margin to overhang gracefully
        Point clamped = AutoHideLogic.ClampToArea(
            new Point(-100, -100),
            metrics.SurfaceSize,
            workArea,
            insetPx: metrics.MarginPx);
        Assert.Equal(new Point(-18, -18), clamped);
        Assert.Equal(new Point(0, 0), metrics.VisibleTopLeftFromFormLocation(clamped));
    }

    [Fact]
    public void WindowAppearanceController_DirectCompositionStrategyDisablesSystemRounding()
    {
        WindowOutlineSpec spec = WindowOutlineSpec.DirectComposition(new Rectangle(0, 0, 444, 960));

        Assert.Equal(WindowShapeStrategy.DirectComposition, spec.Strategy);
        Assert.True(spec.DisableSystemRounding);
        Assert.Equal(0, spec.RadiusPx);
        Assert.Equal(0, spec.CornerLengthPx);
    }

    [Fact]
    public void ShortTermTrendBuffer_CopyRecentValues_ZeroCopyAndMetricKeyFallback()
    {
        var buffer = new ShortTermTrendBuffer(capacityPerSeries: 16, maxSeries: 8);
        DateTimeOffset t0 = DateTimeOffset.UtcNow;

        for (int i = 0; i < 6; i++)
        {
            var snap = new HardwareSnapshot(
                BatchId: i + 1,
                CatalogVersion: 1,
                ConfigRevision: 1,
                Samples:
                [
                    new MetricSample("CPU.Load", "cpu-0", 20f + i * 10f, "%", SampleQuality.Good, null, 0)
                ],
                SamplingDuration: TimeSpan.FromMilliseconds(5),
                TimestampMonoMs: i * 1000.0,
                SessionEpoch: 1);
            buffer.Ingest(snap, t0.AddSeconds(i));
        }

        Span<double> dest = stackalloc double[10];
        int exactCount = buffer.CopyRecentValues("CPU.Load", "cpu-0", dest);
        Assert.Equal(6, exactCount);
        Assert.Equal(20d, dest[0]);
        Assert.Equal(70d, dest[5]);

        // Fallback when stableDeviceId is null matches by MetricKey cleanly
        Span<double> fallbackDest = stackalloc double[4];
        int fallbackCount = buffer.CopyRecentValues("CPU.Load", stableDeviceId: null, fallbackDest);
        Assert.Equal(4, fallbackCount);
        Assert.Equal(40d, fallbackDest[0]);
        Assert.Equal(70d, fallbackDest[3]);
    }

    [Fact]
    public void ForegroundDrawList_InsideHeaderAndSparklinesAvoidOverlapAndEmitCurves()
    {
        var theme = new Theme
        {
            Layout = new LayoutConfig { Width = 268, RowHeight = 38, Padding = 12, GroupPadding = 8, ItemGap = 6 },
            Rendering = new ThemeRenderingConfig
            {
                Backend = ThemeRenderingConfig.GpuBackend,
                Family = "liquid_glass",
                Material = ThemeRenderingConfig.LiquidGlassMaterial,
                Parameters = new Dictionary<string, JsonElement>
                {
                    ["headerPlacement"] = JsonSerializer.SerializeToElement("inside"),
                    ["sparklineEnabled"] = JsonSerializer.SerializeToElement(true),
                    ["sparklineStyle"] = JsonSerializer.SerializeToElement("area")
                }
            }
        };

        var groups = new List<GroupLayoutInfo>
        {
            new("CPU",
            [
                new MetricItem { Key = "CPU.Load", Label = "CPU 使用率", Value = 42, DisplayValue = 42 }
            ])
        };

        int height = new UILayout(theme).Build(groups);
        Assert.True(groups[0].Items[0].Bounds.Y >= groups[0].Bounds.Y + 22 + 8,
            $"Inside header must reserve height even when Group.Label is empty (card top={groups[0].Bounds.Y}, item top={groups[0].Items[0].Bounds.Y}).");

        SceneSnapshot snapshot = UiSceneSnapshotAdapter.Build(
            groups,
            new RenderGenerations(1, 1, 1, 1, 1),
            new Rectangle(0, 0, theme.Layout.Width, height),
            dpi: 96);

        // Inject synthetic trend series onto metric
        SceneGroup g0 = snapshot.Groups[0];
        SceneSnapshot withTrend = snapshot with
        {
            Groups =
            [
                g0 with
                {
                    Metrics = [g0.Metrics[0] with { Trend = ImmutableArray.Create(0.2, 0.35, 0.5, 0.42, 0.65) }]
                }
            ]
        };

        ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(
            withTrend,
            horizontalLayout: false,
            new ForegroundBuildOptions(
                SurfaceOffsetX: 16f,
                SurfaceOffsetY: 16f,
                HeaderPlacement: GroupHeaderPlacement.Inside,
                SparklineEnabled: true,
                SparklineStyle: SparklineStyle.Area,
                SparklineHeightDip: 14f));

        ForegroundCommand title = drawList.Commands.Single(c => c.StableId == "CPU:title");
        ForegroundCommand label = drawList.Commands.Single(c => c.StableId == "CPU.Load:label");
        ForegroundCommand spark = drawList.Commands.Single(c => c.StableId == "CPU.Load:spark");
        ForegroundCommand track = drawList.Commands.Single(c => c.StableId == "CPU.Load:bar-track");

        Assert.True(title.Bounds.Bottom < label.Bounds.Y,
            $"Inside title bottom ({title.Bounds.Bottom}) must stay strictly above first metric label ({label.Bounds.Y}).");
        Assert.Equal(ForegroundCommandKind.Sparkline, spark.Kind);
        Assert.Equal(5, spark.SparklinePoints.Length);
        Assert.True(track.Bounds.Right < spark.Bounds.X,
            "Progress bar and sparkline must share the row cleanly without overlap.");
    }

    [Fact]
    public void MaterialRuntimeSettings_LazyPassFlagsMatchPerformanceProfiles()
    {
        ThemeRenderingConfig minimal = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "frosted_minimal",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("none"),
                ["blurRadius"] = JsonSerializer.SerializeToElement(0),
                ["bloomIntensity"] = JsonSerializer.SerializeToElement(0)
            },
            Motion = new Dictionary<string, JsonElement>
            {
                ["motionEnabled"] = JsonSerializer.SerializeToElement(false)
            }
        };

        MaterialRuntimeSettings minSettings = MaterialRuntimeSettings.Create(minimal, MaterialKind.LiquidGlass);
        Assert.False(minSettings.UsesBlurPass);
        Assert.False(minSettings.UsesBloomPass);
        Assert.False(minSettings.HasContinuousAnimation);

        ThemeRenderingConfig crt = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "crt_terminal",
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("none"),
                ["bloomIntensity"] = JsonSerializer.SerializeToElement(0.65)
            }
        };

        MaterialRuntimeSettings crtSettings = MaterialRuntimeSettings.Create(crt, MaterialKind.CyberPunk);
        Assert.False(crtSettings.UsesBlurPass);
        Assert.True(crtSettings.UsesBloomPass);

        ThemeRenderingConfig glass = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "liquid_glass",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("wallpaper"),
                ["blurRadius"] = JsonSerializer.SerializeToElement(11),
                ["bloomIntensity"] = JsonSerializer.SerializeToElement(0)
            }
        };

        MaterialRuntimeSettings glassSettings = MaterialRuntimeSettings.Create(glass, MaterialKind.LiquidGlass);
        Assert.True(glassSettings.UsesBlurPass);
        Assert.False(glassSettings.UsesBloomPass);
    }
}
