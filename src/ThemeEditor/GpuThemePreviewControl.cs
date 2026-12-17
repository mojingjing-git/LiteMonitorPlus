using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using LiteMonitor.Rendering.Capture;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Effects;
using LiteMonitor.Rendering.Gpu.Pipeline;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.Rendering.Presentation;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.src.Core;

namespace LiteMonitor.ThemeEditor;

/// <summary>预览形态。</summary>
public enum PreviewShape
{
    Vertical = 0,
    Horizontal = 1,
    Taskbar = 2
}

/// <summary>横向预览数据模拟工厂。</summary>
public static class HorizontalPreviewMock
{
    public static List<MetricItem> BuildMockMetrics() => ThemePreviewScene.CreateMetrics();

    public static List<Column> BuildColumns(
        IReadOnlyList<MetricItem>? metrics = null,
        bool singleLine = false,
        Theme? theme = null,
        int width = 320)
    {
        var cols = ThemePreviewScene.BuildColumns(metrics ?? BuildMockMetrics(), singleLine);
        if (theme != null)
        {
            var settings = new Settings { HorizontalSingleLine = singleLine };
            var layout = new HorizontalLayout(theme, Math.Max(1, width), LayoutMode.Horizontal, settings, null);
            layout.Build(cols);
        }
        return cols;
    }

    public static List<Column> BuildColumns(Theme theme, bool singleLine = false, int width = 320) =>
        BuildColumns(BuildMockMetrics(), singleLine, theme, width);
}

/// <summary>
/// Embedded fixed-input GPU preview. It uses the production material renderer
/// and scene adapter, and intentionally never constructs a capture source.
/// </summary>
public sealed class GpuThemePreviewControl : Control
{
    /// <summary>
    /// 预览专用的 GPU 启动保护（重做计划 §6.3 / TE00 第 5 节结论）：
    /// 使用独立状态目录，**不读写生产崩溃标记**、不消耗生产保守状态。
    /// 预览异常退出只会让预览自身进入保守模式，不会把主窗体下次启动打入 GDI。
    /// </summary>
    private static readonly Lazy<GpuStartupGuard> PreviewGuardFactory = new(() =>
        new GpuStartupGuard(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiteMonitor++",
                "gpu-startup-preview"),
            AppContext.BaseDirectory));

    public static GpuStartupGuard PreviewGuard => PreviewGuardFactory.Value;

    private readonly GpuStartupGuard _startupGuard;
    private Theme _theme;
    private List<GroupLayoutInfo> _groups;
    private IReadOnlyList<Column>? _horizontalCols;
    private MaterialRuntimeSettings _runtimeSettings;
    private readonly GpuResourceLedger _ledger = new(
        byteBudget: 512L * 1024 * 1024,
        resourceBudget: 128);
    private readonly FrameScheduler _scheduler;
    private readonly RenderDemandTracker _demand = new();
    private readonly System.Windows.Forms.Timer _timer;
    private GpuSceneRenderer? _renderer;
    private GpuStartupAttempt? _startupAttempt;
    private SceneSnapshot? _scene;
    private RenderGenerations _generations;
    private PreviewBackgroundKey? _uploadedBackgroundKey;
    private bool _deferResizePostWork;
    private bool _disposed;
    private bool _hasStartedOnce;
    internal bool PreserveGroupLayout { get; set; }
    private bool _wasRenderEligible;
    private string? _error;
    private string _studioBackdropPreset = "vibrant";

    private readonly record struct PreviewBackgroundKey(
        int Width,
        int Height,
        string Preset,
        GlassSurfaceStyle GlassStyle,
        BackdropSourceMode BackdropMode,
        ulong DeviceGeneration);

    internal int BackgroundUploadCountForTesting { get; private set; }
    internal int ForegroundStyleRebuildCountForTesting =>
        _renderer?.ForegroundStyleRebuildCountForTesting ?? 0;
    internal bool IsRenderTimerRunningForTesting => _timer.Enabled;
    internal bool IsIdleSleepingForTesting => _demand.IsIdleSleeping;

    public string StudioBackdropPreset => _studioBackdropPreset;

    public void SetStudioBackdropPreset(string preset)
    {
        string normalized = string.IsNullOrWhiteSpace(preset) ? "vibrant" : preset.Trim().ToLowerInvariant();
        if (string.Equals(_studioBackdropPreset, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _studioBackdropPreset = normalized;
        SetPreviewBackground();
        RequestRender(visual: true);
    }

    public string? GpuTelemetrySummary
    {
        get
        {
            if (_renderer is null) return null;
            GpuTelemetryBrief d = _renderer.ReadTelemetryBrief();
            string ms = d.LastGpuPassMilliseconds is double gpuMs
                ? $"{gpuMs:F2}ms"
                : "—";
            return $"{d.ActiveFamily} · {d.ActivePasses} · GPU {ms}";
        }
    }

    public int DeviceCreationCount { get; private set; } = 1;
    public int SessionUpdateCount { get; private set; } = 0;
    public long CurrentGeneration => (long)_generations.Theme;
    public PreviewShape CurrentShape { get; private set; } = PreviewShape.Vertical;

    public GpuThemePreviewControl(
        Theme theme,
        List<GroupLayoutInfo> groups,
        GpuStartupGuard? startupGuard = null,
        PreviewShape shape = PreviewShape.Vertical,
        IReadOnlyList<Column>? horizontalCols = null,
        bool preserveGroupLayout = false)
    {
        PreserveGroupLayout = preserveGroupLayout;
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _groups = groups ?? throw new ArgumentNullException(nameof(groups));
        _startupGuard = startupGuard ?? PreviewGuard;
        CurrentShape = shape;
        _horizontalCols = horizontalCols;

        MaterialKind material = ResolveMaterial(theme);
        _runtimeSettings = MaterialRuntimeSettings.Create(theme.Rendering, material, theme);
        _scheduler = new FrameScheduler(_runtimeSettings.TargetFramesPerSecond);
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.Opaque,
            true);
        _timer = new System.Windows.Forms.Timer { Interval = 8 };
        _timer.Tick += OnTick;
        Resize += (_, _) => ResizeRenderer();
    }

    public bool IsActive => _renderer is not null && _error is null;

    public string? Error => _error;

    public int CaptureSessionsCreated =>
        _renderer?.CaptureSessionsCreated ?? 0;

    /// <summary>
    /// 已呈现帧数（★ D-1 可观测量，计划 §5.4 D-1）。
    /// <para>
    /// 旧实现没有任何对外可读的"实际出帧"计数 —— 验收报告只能靠反射读
    /// <c>GpuSceneRenderer._presentedFrames</c> 私有字段才能证明"隐藏后仍在出帧"。
    /// 这里把生产渲染器已有的 <c>PresentedFrameCount</c> 透出，让隐藏停帧可被断言。
    /// </para>
    /// </summary>
    public int PresentedFrameCount => _renderer?.PresentedFrameCount ?? 0;

    /// <summary>
    /// 当前调度器目标帧率（★ D-2 可观测量，计划 §5.4 D-2）。
    /// <para>
    /// 与 <see cref="UpdateTheme"/> 传入的主题 <c>rendering.motion.targetFps</c> 同步；
    /// 旧实现只在构造函数里定死，主题改帧率后调度器仍是旧值（实测 requested=2 / actual=30）。
    /// </para>
    /// </summary>
    public int TargetFramesPerSecond => _scheduler.TargetFramesPerSecond;

    /// <summary>仅供测试区分 GPU renderer 最后成功保留的主题与父控件 GDI 回退主题。</summary>
    internal Theme CommittedThemeForTesting => _theme;

    /// <summary>当前 renderer 实际分配的场景表面尺寸；未激活时为 null。</summary>
    internal Size? RenderSurfaceSize =>
        _renderer is null ? null : new Size(_renderer.Width, _renderer.Height);

    /// <summary>场景内容概要（诊断：预览卡片缺失时核对场景侧是否真的有指标）。</summary>
    internal string SceneDiagnosticsForTesting
    {
        get
        {
            if (_scene is null)
            {
                return "<scene null>";
            }

            int metrics = 0;
            int withText = 0;
            foreach (SceneGroup group in _scene.Groups)
            {
                foreach (SceneMetric metric in group.Metrics)
                {
                    metrics++;
                    if (!string.IsNullOrWhiteSpace(metric.DisplayValue))
                    {
                        withText++;
                    }
                }
            }

            return $"groups={_scene.Groups.Length} metrics={metrics} withText={withText}";
        }
    }

    /// <summary>最近一次竖向场景构建的内容高（像素，含顶部保护）——外壳用它做面板高度适配。</summary>
    internal int LastBuiltContentHeight { get; private set; }

    internal void SetBoundsForThemeUpdate(Rectangle targetBounds)
    {
        if (Bounds == targetBounds) return;
        _deferResizePostWork = true;
        try
        {
            Bounds = targetBounds;
        }
        finally
        {
            _deferResizePostWork = false;
        }
    }

    private void RequestRender(bool scene = false, bool visual = false)
    {
        if (_disposed) return;
        if (scene) _demand.MarkSceneDirty();
        if (visual || !scene) _demand.MarkVisualDirty();
        if (_renderer is not null && !_timer.Enabled && IsEffectivelyVisible())
        {
            _timer.Start();
        }
    }

    public bool UpdateTheme(
        Theme theme,
        List<GroupLayoutInfo>? groups = null,
        PreviewShape shape = PreviewShape.Vertical,
        IReadOnlyList<Column>? horizontalCols = null,
        MaterialKind? preResolvedMaterial = null,
        bool skipValidation = false)
    {
        if (_disposed || !IsHandleCreated || Width <= 0 || Height <= 0)
        {
            // ★ R6 整改（计划 §5.1 A-3）：失败必须留下原因 ——
            //   旧代码直接 return false 且不写 _error，调用方拿到的只有「false」，
            //   既无法提示用户，也无法区分「控件没就绪」与「主题非法」。
            _error = "preview_not_ready";
            return false;
        }

        if (theme?.Rendering == null || !theme.Rendering.IsGpuRequested)
        {
            _error = "theme_rendering_not_gpu";
            return false;
        }

        MaterialKind newMaterial = preResolvedMaterial ?? ResolveMaterial(theme);
        if (!skipValidation)
        {
            IReadOnlyList<string> validationErrors = theme.Rendering.Validate();
            if (newMaterial == MaterialKind.None || validationErrors.Count > 0)
            {
                _error = validationErrors.Count > 0
                    ? "theme_rendering_invalid: " + string.Join("; ", validationErrors)
                    : "theme_material_unsupported";
                return false;
            }
        }
        else if (newMaterial == MaterialKind.None)
        {
            _error = "theme_material_unsupported";
            return false;
        }

        _theme = theme;
        if (groups != null)
        {
            _groups = groups;
        }
        CurrentShape = shape;
        if (horizontalCols != null)
        {
            _horizontalCols = horizontalCols;
        }

        _runtimeSettings = MaterialRuntimeSettings.Create(theme.Rendering, newMaterial, theme);

        // 目标帧率同步到调度器，与生产链（GpuPresentationHostController.UpdateConfiguration）保持一致。
        _scheduler.UpdateTargetFramesPerSecond(_runtimeSettings.TargetFramesPerSecond);

        if (_renderer is null)
        {
            if (_hasStartedOnce)
            {
                DeviceCreationCount++;
            }
            _hasStartedOnce = true;
            _startupAttempt?.Dispose();
            _startupAttempt = null;
            _error = null;
            StartRenderer();
            return _renderer != null && _error == null;
        }

        // 复用既有 D3D11 设备与 SwapChain（包含 LiquidGlass ↔ CyberPunk 材质就地切换）
        try
        {
            float dpiScale = Math.Max(1, DeviceDpi) / 96f;
            float layoutScale = Math.Max(PreviewGeometry.MinimumScale, _theme.Layout.LayoutScale);
            float userScale = layoutScale / dpiScale;

            RenderGenerations nextGenerations =
                _generations with { Theme = _generations.Theme + 1 };
            _renderer.UpdateConfiguration(
                newMaterial,
                _runtimeSettings,
                DeviceDpi,
                userScale,
                nextGenerations);
            _generations = nextGenerations;
            SetPreviewBackground();
            UpdateScene(shape, horizontalCols);
            SessionUpdateCount++;

            _error = null;
            RequestRender(scene: true, visual: true);
            return true;
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return false;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!_disposed && Width > 0 && Height > 0)
        {
            if (_hasStartedOnce)
            {
                DeviceCreationCount++;
            }
            _hasStartedOnce = true;
            StartRenderer();
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _timer.Stop();
        _uploadedBackgroundKey = null;
        _renderer?.Dispose();
        _renderer = null;
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (_disposed) return;
        if (IsEffectivelyVisible())
        {
            RequestRender(visual: true);
        }
        else
        {
            _wasRenderEligible = false;
            _timer.Stop();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_error is not null)
        {
            Visible = false;
            Parent?.Invalidate();
            e.Graphics.Clear(Color.FromArgb(16, 20, 24));
            using SolidBrush brush = new(Color.FromArgb(255, 122, 92));
            // 【S06】守卫类失败补充作用域说明：预览守卫独立于主面板守卫，
            // 重试主面板不能修复预览；预览自身的恢复路径是重启工作室进程。
            string note = _error.Contains("gpu_startup_guard", StringComparison.Ordinal)
                ? "\n（预览守卫独立于主面板；重启主题工作室可重置预览守卫。）"
                : string.Empty;
            e.Graphics.DrawString(
                "GPU preview unavailable: " + _error + note,
                Font,
                brush,
                new PointF(8, 8));
            return;
        }

        if (!_disposed && _renderer is not null &&
            (_renderer.PresentedFrameCount == 0 || !_wasRenderEligible))
        {
            RequestRender(visual: true);
        }
    }

    private void StartRenderer()
    {
        if (_disposed || _renderer is not null ||
            Width <= 0 || Height <= 0 || !IsHandleCreated)
        {
            return;
        }

        MaterialKind material = ResolveMaterial(_theme);
        if (!_theme.Rendering!.IsGpuRequested ||
            _theme.Rendering.Validate().Count > 0 ||
            material == MaterialKind.None)
        {
            _error = "theme_rendering_not_gpu";
            return;
        }

        if (_generations.Theme == 0)
        {
            _generations = new RenderGenerations(1, 1, 1, 1, 1);
        }
        else
        {
            _generations = _generations with { Device = _generations.Device + 1 };
        }

        if (!_startupGuard.TryBeginAttempt(
                out GpuStartupAttempt? startupAttempt,
                out string? guardCode,
                out string? guardMessage))
        {
            _error = $"{guardCode}: {guardMessage}";
            return;
        }

        _startupAttempt = startupAttempt;
        float dpiScale = Math.Max(1, DeviceDpi) / 96f;
        float layoutScale = Math.Max(PreviewGeometry.MinimumScale, _theme.Layout.LayoutScale);
        if (!GpuSceneRenderer.TryCreate(
                Handle,
                _generations,
                Width,
                Height,
                material,
                _ledger,
                _runtimeSettings,
                DeviceDpi,
                layoutScale / dpiScale,
                initializationHook: null,
                out GpuSceneRenderer? renderer,
                out string? errorCode,
                out string? errorMessage,
                minimumFontScale: PreserveGroupLayout ? PreviewGeometry.MinimumScale : 0.5f))
        {
            _startupAttempt?.Dispose();
            _startupAttempt = null;
            _error = $"{errorCode}: {errorMessage}";
            return;
        }

        _renderer = renderer;
        _uploadedBackgroundKey = null;
        _demand.Reset();
        _error = null;
        try
        {
            SetPreviewBackground();
            UpdateScene(CurrentShape, _horizontalCols);
            RequestRender(scene: true, visual: true);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    private void ResizeRenderer()
    {
        if (_renderer is null || Width <= 0 || Height <= 0)
        {
            return;
        }

        // R01：同尺寸布局事件（最小化恢复常见）不能让 Size 代次单边递增。
        // GpuSceneRenderer.Resize 对同尺寸直接 return，不同步代次；若这里先递增，
        // 下一次 Render 会因 CanAccept 不等而拒帧，表现为“恢复后黑屏”。
        if (_renderer.Width == Width && _renderer.Height == Height)
        {
            if (_scene is null)
            {
                SetPreviewBackground();
                UpdateScene(CurrentShape, _horizontalCols);
            }
            RequestRender(visual: true);
            return;
        }

        _generations = _generations with { Size = _generations.Size + 1 };
        try
        {
            _renderer.Resize(_generations, Width, Height);
            if (!_deferResizePostWork)
            {
                SetPreviewBackground();
                UpdateScene(CurrentShape, _horizontalCols);
                RequestRender(scene: true, visual: true);
            }
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
        }
    }

    private void UpdateScene(PreviewShape shape = PreviewShape.Vertical, IReadOnlyList<Column>? horizontalCols = null)
    {
        if (_renderer is null)
        {
            return;
        }

        CurrentShape = shape;
        if (horizontalCols != null)
        {
            _horizontalCols = horizontalCols;
        }

        if (shape == PreviewShape.Horizontal)
        {
            IReadOnlyList<Column> cols = _horizontalCols ?? horizontalCols ?? HorizontalPreviewMock.BuildColumns(
                metrics: HorizontalPreviewMock.BuildMockMetrics(),
                singleLine: false,
                theme: _theme,
                width: Width > 0 ? Width : 320);

            if (cols.Count > 0 && cols[0].Bounds.Width <= 0)
            {
                var settings = new Settings { HorizontalSingleLine = false };
                var layout = new HorizontalLayout(_theme, Math.Max(1, Width > 0 ? Width : 320), LayoutMode.Horizontal, settings, null);
                layout.Build(cols as List<Column> ?? cols.ToList());
            }

            _scene = UiSceneSnapshotAdapter.BuildHorizontal(
                cols,
                _generations,
                ClientRectangle,
                DeviceDpi,
                [new SceneNotice("gpu-preview", "GPU PREVIEW / HORIZONTAL", MetricStatus.Normal)]);
        }
        else if (PreserveGroupLayout)
        {
            LastBuiltContentHeight = _groups.Count == 0 ? 1 : _groups.Max(group => group.Bounds.Bottom);
            _scene = UiSceneSnapshotAdapter.Build(_groups, _generations, ClientRectangle, DeviceDpi,
                groupTitleOffset: _theme.Layout?.GroupTitleOffset ?? 6);
        }
        else
        {
            // 生产同源（UIController 布局前设置 Layout.Width = 面板实际宽度）：
            // 面板宽度跟随窗口变化。预览副本独立，这里把副本宽度设为画布客户区像素宽，
            // 否则卡片固定在主题布局宽度，画布更宽时右侧留白。
            if (_theme.Layout is not null)
            {
                _theme.Layout.Width = Math.Max(1, ClientRectangle.Width);
            }

            UILayout layout = new(_theme);
            int builtHeight = layout.Build(_groups);

            // 顶部保护：与 GDI 路径（ThemePreviewControl.OnPaint）一致——首组面板
            // 描边向上溢出的 1-2px 不被表面裁掉；两路共用同一份 groups，行为统一。
            int topPad = (int)Math.Ceiling(2 * Math.Max(1f, DeviceDpi / 96f));
            // 前景几何现在直接来自 item 矩形：必须与组框一起平移，否则导出/预览内容整体上移。
            PreviewGeometry.OffsetGroups(_groups, topPad);
            builtHeight += topPad;

            LastBuiltContentHeight = Math.Max(1, builtHeight);

            _scene = OffscreenThemeRenderer.InjectMockSparklines(
                UiSceneSnapshotAdapter.Build(
                    _groups,
                    _generations,
                    ClientRectangle,
                    DeviceDpi,
                    groupTitleOffset: _theme.Layout?.GroupTitleOffset ?? 6,
                    notices:
                    [
                        new SceneNotice(
                            "gpu-preview",
                            "GPU PREVIEW / FIXED INPUT / CAPTURE 0",
                            MetricStatus.Normal)
                    ]));
        }
    }

    private void SetPreviewBackground()
    {
        if (_renderer is null) return;

        PreviewBackgroundKey desiredKey = new(
            Width,
            Height,
            _studioBackdropPreset,
            _runtimeSettings.GlassStyle,
            _runtimeSettings.BackdropMode,
            _generations.Device);
        if (_uploadedBackgroundKey == desiredKey)
        {
            return;
        }

        if (_runtimeSettings.GlassStyle == GlassSurfaceStyle.FloatingToolbar)
        {
            if (!_renderer.TrySetFixedBackground(ToolbarPreviewSurface.CreateInput(Width, Height),
                    out string? code, out string? message))
            {
                _uploadedBackgroundKey = null;
                throw new InvalidOperationException(code + ": " + message);
            }
            _renderer.SetStudioCanvas(StudioCanvasMode.BackdropSurface);
            _uploadedBackgroundKey = desiredKey;
            BackgroundUploadCountForTesting++;
            return;
        }

        if (_studioBackdropPreset is "vibrant" or "light" or "dark")
        {
            if (_runtimeSettings.BackdropMode != BackdropSourceMode.Procedural)
            {
                int overscan = GpuRenderGraph.OverscanPx;
                FixedBackgroundInput synthetic = WallpaperBackdropService.CreateSyntheticStudioWallpaper(
                    Math.Max(64, Width) + overscan * 2,
                    Math.Max(64, Height) + overscan * 2,
                    _studioBackdropPreset);
                synthetic.AbsoluteScreenBounds = new Rectangle(-overscan, -overscan, synthetic.Width, synthetic.Height);
                if (_renderer.TrySetFixedBackground(synthetic, out _, out _))
                {
                    _renderer.SetStudioCanvas(StudioCanvasMode.BackdropSurface);
                    _uploadedBackgroundKey = desiredKey;
                    BackgroundUploadCountForTesting++;
                }
                else
                {
                    _uploadedBackgroundKey = null;
                }
            }
            else
            {
                _renderer.ClearFixedBackground();
                RgbaColor canvas = _studioBackdropPreset == "light"
                    ? new RgbaColor(0.92f, 0.94f, 0.97f, 1f)
                    : new RgbaColor(0.07f, 0.08f, 0.11f, 1f);
                _renderer.SetStudioCanvas(StudioCanvasMode.SolidCanvas, canvas);
                _uploadedBackgroundKey = desiredKey;
            }
            return;
        }

        _renderer.ClearFixedBackground();
        if (_studioBackdropPreset == "checker")
        {
            _renderer.SetStudioCanvas(StudioCanvasMode.Checkerboard, new RgbaColor(0.18f, 0.20f, 0.24f, 1f));
        }
        else
        {
            _renderer.SetStudioCanvas(StudioCanvasMode.SolidCanvas, new RgbaColor(0.10f, 0.11f, 0.14f, 1f));
        }
        _uploadedBackgroundKey = desiredKey;
    }

    private static MaterialKind ResolveMaterial(Theme? theme) =>
        RenderingRoutePolicy.Decide(new(theme?.Rendering,
            LiveBackgroundEnabled: false,
            WdaCapturePolicyAccepted: false, SafeMode: false)).EffectiveMaterial;

    private void OnTick(object? sender, EventArgs e)
    {
        // ★ D-1 整改（计划 §5.4 D-1）：隐藏时不再出帧，且停止空闲定时器。
        if (!IsEffectivelyVisible())
        {
            _wasRenderEligible = false;
            _timer.Stop();
            return;
        }

        if (_renderer is null || _scene is null)
        {
            _timer.Stop();
            return;
        }

        if (!_wasRenderEligible)
        {
            // 恢复时重新建立帧基准，避免把不可见期间的墙钟时间当成掉帧/追帧。
            _scheduler.Reset();
            _wasRenderEligible = true;
            _demand.MarkVisualDirty();
        }

        bool animated = _runtimeSettings.HasContinuousAnimation;
        RenderDemandDecision demand = _demand.Evaluate(
            hasContinuousAnimation: animated,
            isLiveCaptureActive: false,
            hasFirstFrame: _renderer.PresentedFrameCount > 0,
            pointerLightEnabled: false);
        if (!demand.ShouldRender)
        {
            _timer.Stop();
            return;
        }

        TimeSpan animTime = TimeSpan.Zero;
        if (animated)
        {
            if (!_scheduler.TryTakeFrame(out FrameTick tick))
            {
                return;
            }
            animTime = _runtimeSettings.MotionEnabled ? tick.AnimationTime : TimeSpan.Zero;
        }

        try
        {
            // 工作室采用局部控件坐标，与合成壁纸 (-32,-32,W+64,H+64) 同源对齐，避免移动窗口偏移 UV；
            // 使用 syncInterval: 0 避免与主窗体在同一 WinForms UI 线程争抢 VBlank 阻塞输入。
            _renderer.Render(
                _scene,
                _generations,
                ClientRectangle,
                animTime,
                captureRequested: false,
                horizontalLayout: CurrentShape == PreviewShape.Horizontal,
                syncInterval: 0);
            _demand.ConsumeRendered();
            _startupAttempt?.MarkFirstSuccessfulFrame();

            if (!animated)
            {
                _ = _demand.Evaluate(
                    hasContinuousAnimation: false,
                    isLiveCaptureActive: false,
                    hasFirstFrame: _renderer.PresentedFrameCount > 0,
                    pointerLightEnabled: false);
                if (_demand.IsIdleSleeping)
                {
                    _timer.Stop();
                }
            }
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
        }
    }

    /// <summary>控件自身与整条祖先链都可见才算可见（隐藏的预览不该继续烧 GPU）。</summary>
    private bool IsEffectivelyVisible()
    {
        if (TopLevelControl is Form form && form.WindowState == FormWindowState.Minimized)
        {
            return false;
        }

        for (Control? current = this; current is not null; current = current.Parent)
        {
            if (!current.Visible) return false;
        }

        return true;
    }

    /// <summary>
    /// 快照通道（主题市场卡片快照）：同步渲染一帧并从 GPU 帧缓冲回读 PNG。
    /// 与实时预览共用同一渲染器与固定输入（不构造抓屏源），运动时间取零生成静态帧。
    /// 失败返回 false（调用方显示占位且不写入缓存）。
    /// </summary>
    public bool TryCaptureOnce(string pngPath)
    {
        if (_disposed || _renderer is null || _error is not null || _scene is null)
        {
            return false;
        }

        if (!EnsureRendererSurfaceMatchesControl())
        {
            return false;
        }

        try
        {
            _renderer.Render(
                _scene,
                _generations,
                ClientRectangle,
                TimeSpan.Zero,
                captureRequested: false,
                horizontalLayout: CurrentShape == PreviewShape.Horizontal,
                syncInterval: 0);
            _demand.ConsumeRendered();
            _startupAttempt?.MarkFirstSuccessfulFrame();
            _renderer.CaptureScenePng(pngPath);
            return File.Exists(pngPath);
        }
        catch (Exception ex)
        {
            _error = "gpu_capture_failed: " + ex.Message;
            return false;
        }
    }

    private bool EnsureRendererSurfaceMatchesControl()
    {
        if (_renderer is null)
        {
            _error = "gpu_surface_unavailable";
            return false;
        }

        int expectedWidth = Math.Max(1, ClientSize.Width);
        int expectedHeight = Math.Max(1, ClientSize.Height);
        if (_renderer.Width != expectedWidth || _renderer.Height != expectedHeight)
        {
            ResizeRenderer();
        }

        if (_renderer is not null &&
            _renderer.Width == expectedWidth &&
            _renderer.Height == expectedHeight)
        {
            return true;
        }

        int actualWidth = _renderer?.Width ?? 0;
        int actualHeight = _renderer?.Height ?? 0;
        _error = $"gpu_surface_size_mismatch: expected {expectedWidth}x{expectedHeight}, " +
            $"actual {actualWidth}x{actualHeight}.";
        return false;
    }

    private void Fail(string message)
    {
        _error = message;
        _timer.Stop();
        _uploadedBackgroundKey = null;
        _renderer?.Dispose();
        _renderer = null;
        _startupAttempt?.Dispose();
        _startupAttempt = null;
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer.Dispose();
            _uploadedBackgroundKey = null;
            _renderer?.Dispose();
            _renderer = null;
            _startupAttempt?.Dispose();
            _startupAttempt = null;
        }

        base.Dispose(disposing);
    }
}
