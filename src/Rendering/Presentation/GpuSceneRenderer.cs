using System.Diagnostics;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Capture;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Gpu.Pipeline;
using LiteMonitor.Rendering.Gpu.Surface;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace LiteMonitor.Rendering.Presentation;

public enum GpuRendererInitializationStage
{
    AfterSwapChain,
    AfterShaderResources,
    BeforeSizeDependentResources
}

public sealed record SceneCaptureMetrics(
    int Width,
    int Height,
    double MeanLuminance,
    double CenterLuminance,
    double OpaquePixelRatio,
    string ActivePasses,
    double? GpuPassMilliseconds,
    long ResourceCount,
    long ResourceBytes);

public sealed record GpuSceneRendererDiagnostics(
    string AdapterName,
    string AdapterVendorDevice,
    long AdapterLuid,
    string PixelFormat,
    bool LiveCaptureRequested,
    CaptureLifecycleState CaptureState,
    double? LastPresentIntervalMilliseconds,
    int PresentSyncInterval,
    TimingPercentiles PresentIntervals,
    TimingPercentiles RenderDurations,
    bool GpuTimestampQueriesCreated,
    string GpuTimestampStatus,
    string? GpuTimestampUnavailableReason,
    double? LastGpuPassMilliseconds,
    TimingPercentiles GpuPassDurations,
    double? LastCompositorFrameAgeMilliseconds,
    TimingPercentiles CompositorFrameAges,
    uint LastPresentCount,
    uint LastSyncRefreshCount,
    bool CaptureSupportsTimestamp,
    long CaptureAdapterLuid,
    double? CaptureFrameAgeMilliseconds,
    TimingPercentiles CaptureFrameAges,
    int CaptureRecoveryAttempt,
    string? CaptureCode,
    string? CaptureMessage,
    long ResourceBytes,
    long ResourceCount)
{
    public string ActivePasses { get; init; } = "Mat+Post";
    public string SurfaceKind { get; init; } = nameof(SurfaceTargetKind.HwndSwapChain);
    public string ActiveFamily { get; init; } = "liquid_glass";
}

public readonly record struct GpuTelemetryBrief(
    string ActiveFamily,
    string ActivePasses,
    double? LastGpuPassMilliseconds);

/// <summary>
/// 新一代多 Pass D3D11 + Direct2D 1.1 场景渲染器。
/// 经 <see cref="IPresentationSurfaceTarget"/> 统一驱动顶层 DirectComposition 透明窗体、
/// 工作台子控件预览交换链与零 HWND 纯离屏渲染。
/// </summary>
public sealed class GpuSceneRenderer : IDisposable, IFixedBackgroundTarget
{
    private readonly IntPtr _windowHandle;
    private readonly GpuResourceLedger _ledger;
    private readonly D3D11DeviceService _deviceService;
    private readonly IPresentationSurfaceTarget _surfaceTarget;
    private readonly GpuRenderGraph _renderGraph;
    private readonly List<CardGpuData> _cardScratch = new(16);

    private GpuOwnedResource<ID3D11Texture2D>? _emptyTexture;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _emptyView;
    private GpuOwnedResource<ID3D11Texture2D>? _fixedTexture;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _fixedView;
    private FixedBackgroundInput? _fixedInput;
    private SceneBackgroundMode _backgroundMode;

    private GpuOwnedResource<ID3D11Texture2D>? _foregroundTexture;
    private ID3D11RenderTargetView? _foregroundRenderTargetView;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _foregroundView;

    private GpuOwnedResource<ID3D11Texture2D>? _foregroundEmissiveTexture;
    private ID3D11RenderTargetView? _foregroundEmissiveRtv;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _foregroundEmissiveView;

    private Direct2DForegroundPainter? _foregroundPainter;
    private DesktopDuplicationFrameSource? _captureSource;

    private bool _foregroundWasDisabled;
    private SceneSnapshot? _lastForegroundScene;
    private bool _lastForegroundHorizontal;
    private ForegroundBuildOptions _lastForegroundOptions;
    private int _presentAttempts;
    private int _presentedFrames;
    private int _lastPresentSyncInterval = 1;

    private MaterialKind _material;
    private MaterialRuntimeSettings _runtimeSettings;
    private int _dpi;
    private float _userScale;
    private readonly float _minimumFontScale;

    private Vector2 _pointerPx;
    private float _pointerIntensity;
    private float _windowOpacity = 1.0f;
    private StudioCanvasMode _studioCanvasMode;
    private RgbaColor _studioCanvasColor = new(0.08f, 0.09f, 0.11f, 1.0f);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly RollingTimingWindow _presentIntervals = new(2048);
    private readonly RollingTimingWindow _renderDurations = new(2048);
    private readonly RollingTimingWindow _gpuPassDurations = new(2048);
    private readonly RollingTimingWindow _compositorFrameAges = new(2048);
    private readonly RollingTimingWindow _captureFrameAges = new(2048);
    private readonly List<GpuTimestampQuerySet> _gpuTimestampQueries = [];
    private readonly List<GpuResourceLease> _gpuTimestampLeases = [];

    private IntPtr _liveCaptureFailedMonitor;
    private string? _liveCaptureFailureCode;
    private string? _liveCaptureFailureMessage;
    private IntPtr _captureMonitor;

    public bool IsCaptureOutputCurrent =>
        _windowHandle != IntPtr.Zero &&
        _captureMonitor != IntPtr.Zero &&
        _captureMonitor == MonitorFromWindow(_windowHandle, 2);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    private RenderGenerations _generations;
    private int _width;
    private int _height;
    private double? _lastPresentIntervalMilliseconds;
    private double? _lastGpuPassMilliseconds;
    private string _gpuTimestampStatus = "not_created";
    private string? _gpuTimestampUnavailableReason;
    private double? _lastCompositorFrameAgeMilliseconds;
    private long _lastPresentTimestamp;
    private uint _lastPresentCount;
    private uint _lastSyncRefreshCount;
    private CaptureDiagnostic? _lastCaptureDiagnostic;
    private int _captureSessionsCreated;
    private bool _disposed;

    private GpuSceneRenderer(
        IntPtr windowHandle,
        GpuResourceLedger ledger,
        D3D11DeviceService deviceService,
        SurfaceTargetKind surfaceKind,
        RenderGenerations generations,
        MaterialKind material,
        MaterialRuntimeSettings runtimeSettings,
        int dpi,
        float userScale,
        Action<GpuRendererInitializationStage>? initializationHook,
        int width,
        int height,
        float minimumFontScale,
        bool offscreenTransparent)
    {
        _windowHandle = windowHandle;
        _ledger = ledger;
        _deviceService = deviceService;
        _generations = generations;
        _material = material;
        _runtimeSettings = runtimeSettings;
        _dpi = dpi;
        _userScale = userScale;
        _minimumFontScale = minimumFontScale;
        _width = width;
        _height = height;

        try
        {
            _surfaceTarget = surfaceKind switch
            {
                SurfaceTargetKind.DirectComposition => new CompositionSwapChainTarget(
                    deviceService, ledger, windowHandle, width, height, generations),
                SurfaceTargetKind.Offscreen => new OffscreenSurfaceTarget(width, height, offscreenTransparent),
                _ => new HwndSwapChainTarget(
                    deviceService, ledger, windowHandle, width, height, generations)
            };

            _studioCanvasMode = _surfaceTarget.SupportsPremultipliedAlpha
                ? StudioCanvasMode.TransparentPremultiplied
                : StudioCanvasMode.SolidCanvas;

            initializationHook?.Invoke(GpuRendererInitializationStage.AfterSwapChain);

            _renderGraph = new GpuRenderGraph(deviceService, ledger, width, height, generations);

            _emptyTexture = deviceService.CreateTexture(
                "production-empty-background",
                1,
                1,
                Format.B8G8R8A8_UNorm,
                BindFlags.ShaderResource,
                ResourceUsage.Default,
                CpuAccessFlags.None,
                generations);
            _deviceService.Context.UpdateSubresource(
                new byte[] { 0, 0, 0, 255 },
                _emptyTexture.Value,
                rowPitch: 4,
                depthPitch: 4);
            _emptyView = deviceService.CreateShaderResourceView(
                "production-empty-background-view",
                _emptyTexture.Value,
                generations);

            initializationHook?.Invoke(GpuRendererInitializationStage.AfterShaderResources);
            initializationHook?.Invoke(GpuRendererInitializationStage.BeforeSizeDependentResources);

            TryCreateGpuTimestampQueries();
            CreateSizeDependentResources();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public MaterialKind Material => _material;

    public ShaderFamily ActiveFamily => _runtimeSettings.Family;

    public SurfaceTargetKind SurfaceKind => _surfaceTarget.Kind;

    public string LastActivePasses => _renderGraph.LastActivePasses;

    public int Width => _width;

    public int Height => _height;

    public bool IsLiveCaptureActive =>
        _captureSource is not null &&
        _captureSource.State is CaptureLifecycleState.Running or
            CaptureLifecycleState.Initializing or
            CaptureLifecycleState.AccessLost;

    public int PresentAttemptCount => _presentAttempts;

    public int PresentedFrameCount => _presentedFrames;

    public int CaptureSessionsCreated => _captureSessionsCreated;

    public Rectangle CaptureBounds =>
        _captureSource?.Bounds ?? new Rectangle(0, 0, _width, _height);

    /// <summary>设置鼠标指针位置（表面物理像素）与平滑悬停权重（0..1）。</summary>
    public void SetPointerState(float xPx, float yPx, float intensity)
    {
        _pointerPx = new Vector2(xPx, yPx);
        _pointerIntensity = Math.Clamp(intensity, 0f, 1f);
    }

    /// <summary>设置全局窗体不透明度（DirectComposition 模式下直接作用于 PostCompositePS，不触发 LWA_ALPHA）。</summary>
    public void SetWindowOpacity(float opacity)
    {
        _windowOpacity = Math.Clamp(opacity, 0f, 1f);
    }

    /// <summary>设置工作台预览或离屏导出的合成底图模式。</summary>
    public void SetStudioCanvas(StudioCanvasMode mode, RgbaColor? canvasColor = null)
    {
        _studioCanvasMode = mode;
        if (canvasColor.HasValue)
        {
            _studioCanvasColor = canvasColor.Value;
        }
    }

    public void UpdateConfiguration(
        MaterialKind material,
        MaterialRuntimeSettings runtimeSettings,
        int dpi,
        float userScale,
        RenderGenerations generations)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _deviceService.ProbeOwnershipFromCurrentThread();
        if (!_generations.HasSameSessionIdentity(generations))
        {
            throw new InvalidOperationException(
                "The renderer session identity does not match the update request.");
        }
        if (material is not MaterialKind.LiquidGlass and not MaterialKind.CyberPunk)
        {
            throw new ArgumentOutOfRangeException(nameof(material));
        }
        if (dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi));
        }
        if (!float.IsFinite(userScale) || userScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userScale));
        }
        if (_foregroundTexture is null || _foregroundPainter is null)
        {
            throw new InvalidOperationException(
                "The foreground target is unavailable for a configuration update.");
        }

        bool bloomChanged = _runtimeSettings.UsesBloomPass != runtimeSettings.UsesBloomPass;
        _material = material;
        _runtimeSettings = runtimeSettings;
        _dpi = dpi;
        _userScale = userScale;
        _generations = generations;

        SyncForegroundEmissiveTarget(runtimeSettings.UsesBloomPass);

        // 复用持久化 Direct2D 1.1 设备上下文：仅在文字/配色/进度条样式实际变化时重建画刷与文字格式。
        bool styleChanged = _foregroundPainter.UpdateStyleCore(
            Direct2DForegroundPainter.ResolveFontScale(dpi, userScale, _minimumFontScale),
            runtimeSettings.ForegroundTheme,
            runtimeSettings.BarPaint,
            _minimumFontScale);
        if (styleChanged || bloomChanged)
        {
            _lastForegroundScene = null;
        }
    }

    internal int ForegroundStyleRebuildCountForTesting =>
        _foregroundPainter?.StyleRebuildCountForTesting ?? 0;

    public GpuTelemetryBrief ReadTelemetryBrief() => new(
        ThemeSchemaRegistry.ToFamilyId(_runtimeSettings.Family),
        _renderGraph.LastActivePasses,
        _lastGpuPassMilliseconds);

    public bool AdapterCoversWindowMonitor()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return true;
        }

        try
        {
            using IDXGIDevice dxgiDevice = _deviceService.Device.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            return GpuAdapterSelector.AdapterCoversMonitor(
                adapter,
                MonitorFromWindow(_windowHandle, 2));
        }
        catch (Exception exception) when (exception is SharpGenException or COMException or InvalidOperationException)
        {
            return false;
        }
    }

    public BackgroundInputDiagnostics CurrentBackgroundInput => _backgroundMode == SceneBackgroundMode.LiveCapture
        ? new(_backgroundMode, "desktop-duplication", _captureSource?.Bounds.Width ?? 0,
            _captureSource?.Bounds.Height ?? 0, null, null, null)
            { PhysicalOrigin = _captureSource?.Bounds.Location ?? Point.Empty }
        : new(_backgroundMode, _fixedInput is not null ? "fixed-texture" : "procedural",
            _fixedInput?.Width ?? _width, _fixedInput?.Height ?? _height,
            _fixedInput?.ContentVersion, _fixedInput?.PixelSha256, _fixedInput?.OpaquePixelBounds)
            { PhysicalOrigin = _fixedInput?.Origin ?? Point.Empty };

    public bool TrySetFixedBackground(FixedBackgroundInput input,
        out string? errorCode, out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);
        _deviceService.ProbeOwnershipFromCurrentThread();
        GpuOwnedResource<ID3D11Texture2D>? texture = null;
        GpuOwnedResource<ID3D11ShaderResourceView>? view = null;
        try
        {
            texture = _deviceService.CreateTexture("fixed-background", (uint)input.Width,
                (uint)input.Height, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource,
                ResourceUsage.Default, CpuAccessFlags.None, _generations);
            _deviceService.Context.UpdateSubresource(input.RawPixels, texture.Value,
                rowPitch: (uint)input.RowPitch, depthPitch: (uint)input.Bgra8Pixels.Length);
            view = _deviceService.CreateShaderResourceView("fixed-background-view", texture.Value, _generations);
            ClearFixedBackground();
            _fixedTexture = texture;
            _fixedView = view;
            _fixedInput = input;
            _backgroundMode = SceneBackgroundMode.FixedTexture;
            texture = null;
            view = null;
            errorCode = errorMessage = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SharpGenException or COMException)
        {
            errorCode = "fixed_background_upload_failed";
            errorMessage = ex.Message;
            return false;
        }
        finally { view?.Dispose(); texture?.Dispose(); }
    }

    public void ClearFixedBackground()
    {
        _deviceService.Context.PSSetShaderResource(0, null!);
        _fixedView?.Dispose(); _fixedView = null;
        _fixedTexture?.Dispose(); _fixedTexture = null;
        _fixedInput = null;
        if (_backgroundMode == SceneBackgroundMode.FixedTexture)
        {
            _backgroundMode = SceneBackgroundMode.Procedural;
        }
    }

    public static bool TryCreate(
        IntPtr windowHandle,
        RenderGenerations generations,
        int physicalWidth,
        int physicalHeight,
        MaterialKind material,
        GpuResourceLedger ledger,
        MaterialRuntimeSettings? runtimeSettings,
        int dpi,
        float userScale,
        Action<GpuRendererInitializationStage>? initializationHook,
        out GpuSceneRenderer? renderer,
        out string? errorCode,
        out string? errorMessage,
        float minimumFontScale = 0.5f,
        SurfaceTargetKind surfaceKind = SurfaceTargetKind.HwndSwapChain)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        renderer = null;

        bool requiresHwnd = surfaceKind != SurfaceTargetKind.Offscreen;
        if ((requiresHwnd && windowHandle == IntPtr.Zero) ||
            physicalWidth <= 0 ||
            physicalHeight <= 0 ||
            dpi <= 0 ||
            material is not MaterialKind.LiquidGlass and not MaterialKind.CyberPunk)
        {
            errorCode = "gpu_scene_renderer_invalid_request";
            errorMessage = "A valid HWND (or Offscreen target), positive physical size and GPU material are required.";
            return false;
        }

        IDXGIAdapter? renderAdapter = null;
        if (windowHandle != IntPtr.Zero)
        {
            IntPtr windowMonitor = MonitorFromWindow(windowHandle, 2);
            try
            {
                renderAdapter = GpuAdapterSelector.SelectAdapterForMonitor(windowMonitor);
            }
            catch (Exception exception) when (exception is SharpGenException or COMException)
            {
                renderAdapter = null;
            }
        }

        if (!D3D11DeviceService.TryCreate(
                ledger,
                generations,
                out D3D11DeviceService? deviceService,
                out errorCode,
                out errorMessage,
                renderAdapter))
        {
            renderAdapter?.Dispose();
            return false;
        }

        renderAdapter?.Dispose();

        try
        {
            renderer = new GpuSceneRenderer(
                windowHandle,
                ledger,
                deviceService!,
                surfaceKind,
                generations,
                material,
                runtimeSettings ?? MaterialRuntimeSettings.Create(null, material),
                dpi,
                userScale,
                initializationHook,
                physicalWidth,
                physicalHeight,
                minimumFontScale,
                offscreenTransparent: surfaceKind == SurfaceTargetKind.Offscreen);
            deviceService = null;
            errorCode = null;
            errorMessage = null;
            return true;
        }
        catch (GpuResourceBudgetExceededException exception)
        {
            errorCode = exception.RejectionCode;
            errorMessage = exception.Message;
            return false;
        }
        catch (Exception exception) when (
            exception is IOException or
            InvalidOperationException or
            SharpGenException or
            COMException)
        {
            errorCode = "gpu_scene_renderer_initialization_failed";
            errorMessage = exception.Message;
            return false;
        }
        finally
        {
            deviceService?.Dispose();
        }
    }

    /// <summary>创建零 HWND 纯离屏 GPU 渲染器（用于主题导出、预览缓存与 CLI theme-render）。</summary>
    public static bool TryCreateOffscreen(
        RenderGenerations generations,
        int physicalWidth,
        int physicalHeight,
        MaterialKind material,
        GpuResourceLedger ledger,
        MaterialRuntimeSettings? runtimeSettings,
        int dpi,
        float userScale,
        out GpuSceneRenderer? renderer,
        out string? errorCode,
        out string? errorMessage,
        float minimumFontScale = 0.5f) =>
        TryCreate(
            IntPtr.Zero,
            generations,
            physicalWidth,
            physicalHeight,
            material,
            ledger,
            runtimeSettings,
            dpi,
            userScale,
            initializationHook: null,
            out renderer,
            out errorCode,
            out errorMessage,
            minimumFontScale,
            SurfaceTargetKind.Offscreen);

    public bool TryStartLiveCapture(
        RenderGenerations generations,
        out string? errorCode,
        out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_windowHandle == IntPtr.Zero)
        {
            errorCode = "capture_offscreen_unsupported";
            errorMessage = "Offscreen renderer cannot attach desktop capture.";
            return false;
        }
        if (_material != MaterialKind.LiquidGlass && _runtimeSettings.Family != ShaderFamily.FrostedMinimal)
        {
            errorCode = "capture_material_forbidden";
            errorMessage = "Non-glass material must not create a desktop capture source.";
            return false;
        }

        IntPtr monitor = MonitorFromWindow(_windowHandle, 2);
        if (_captureSource is not null && monitor == _captureMonitor)
        {
            errorCode = null;
            errorMessage = null;
            return true;
        }

        if (_liveCaptureFailureCode is not null && monitor == _liveCaptureFailedMonitor)
        {
            errorCode = _liveCaptureFailureCode;
            errorMessage = _liveCaptureFailureMessage;
            return false;
        }

        StopLiveCapture();
        _captureMonitor = monitor;
        try
        {
            using IDXGIDevice dxgiDevice = _deviceService.Device.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            IDXGIOutput? selected = null;
            for (uint index = 0; adapter.EnumOutputs(index, out IDXGIOutput candidate).Success; index++)
            {
                using (candidate)
                {
                    if (candidate.Description.Monitor != monitor) continue;
                    selected = candidate.QueryInterface<IDXGIOutput>();
                    break;
                }
            }
            using IDXGIOutput? output = selected;
            if (output is null)
            {
                errorCode = "capture_output_not_on_render_adapter";
                errorMessage = "The current monitor is unavailable on the rendering adapter; fixed material is retained.";
                RecordLiveCaptureFailure(monitor, errorCode, errorMessage);
                return false;
            }
            if (!DesktopDuplicationFrameSource.TryCreate(
                    _deviceService,
                    output,
                    generations,
                    out DesktopDuplicationFrameSource? source,
                    out errorCode,
                    out errorMessage))
            {
                RecordLiveCaptureFailure(monitor, errorCode, errorMessage);
                return false;
            }

            _generations = generations;
            _captureSource = source;
            _captureSessionsCreated++;
            _liveCaptureFailedMonitor = IntPtr.Zero;
            _liveCaptureFailureCode = null;
            _liveCaptureFailureMessage = null;
            _lastCaptureDiagnostic = new CaptureDiagnostic(
                source!.State,
                "capture_started",
                "Desktop Duplication started for the selected output.",
                null,
                0);
            return true;
        }
        catch (Exception exception) when (exception is SharpGenException or COMException or InvalidOperationException)
        {
            errorCode = "capture_output_selection_failed";
            errorMessage = exception.Message;
            RecordLiveCaptureFailure(monitor, errorCode, errorMessage);
            return false;
        }
    }

    private void RecordLiveCaptureFailure(IntPtr monitor, string? errorCode, string? errorMessage)
    {
        _liveCaptureFailedMonitor = monitor;
        _liveCaptureFailureCode = errorCode ?? "gpu_capture_start_failed";
        _liveCaptureFailureMessage = errorMessage;
    }

    public void ResetLiveCaptureFailure()
    {
        _liveCaptureFailedMonitor = IntPtr.Zero;
        _liveCaptureFailureCode = null;
        _liveCaptureFailureMessage = null;
    }

    public void RefreshHdrMetadata() => _captureSource?.RefreshHdrMetadata();

    public void StopLiveCapture()
    {
        DesktopDuplicationFrameSource? source = _captureSource;
        _captureSource = null;
        source?.Dispose();
        _lastCaptureDiagnostic = new CaptureDiagnostic(
            CaptureLifecycleState.Disabled,
            "capture_stopped",
            "Desktop Duplication is stopped.",
            null,
            0);
    }

    public void Render(
        SceneSnapshot scene,
        RenderGenerations generations,
        Rectangle contentRectangle,
        TimeSpan animationTime,
        bool captureRequested,
        bool horizontalLayout = false,
        Rectangle? materialRoot = null,
        bool drawForeground = true,
        uint syncInterval = 1)
    {
        long renderStartedTimestamp = Stopwatch.GetTimestamp();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(scene);

        var emptyView = _emptyView;
        if (!scene.IsValid ||
            _foregroundPainter is null ||
            _foregroundView is null ||
            emptyView is null)
        {
            throw new InvalidOperationException("The GPU scene renderer is not ready to draw.");
        }

        if (!_generations.CanAccept(generations))
        {
            throw new InvalidOperationException("The scene generation does not match the renderer session.");
        }

        PollGpuTimestampQueries();
        GpuTimestampQuerySet? timestampQueries = TakeAvailableTimestampQueries();
        if (timestampQueries is not null)
        {
            _deviceService.Context.Begin(timestampQueries.Disjoint);
            _deviceService.Context.End(timestampQueries.Start);
        }

        Rectangle panelRectPx = materialRoot ?? new Rectangle(0, 0, _width, _height);
        bool runBloom = _runtimeSettings.UsesBloomPass;
        SyncForegroundEmissiveTarget(runBloom);

        if (!drawForeground)
        {
            _deviceService.Context.ClearRenderTargetView(_foregroundRenderTargetView!, new Color4(0, 0, 0, 0));
            if (_foregroundEmissiveRtv is not null)
            {
                _deviceService.Context.ClearRenderTargetView(_foregroundEmissiveRtv, new Color4(0, 0, 0, 0));
            }
            _foregroundWasDisabled = true;
            _lastForegroundScene = null;
        }
        else
        {
            bool emissiveAccent = runBloom && (_runtimeSettings.BarPaint.Glow > 0 || _runtimeSettings.Glow > 0);
            bool emissiveText = runBloom && _runtimeSettings.Family is ShaderFamily.CrtTerminal or ShaderFamily.NixieBrass;
            ForegroundBuildOptions fgOptions = new(
                SurfaceOffsetX: panelRectPx.X,
                SurfaceOffsetY: panelRectPx.Y,
                HeaderPlacement: scene.HeaderPlacementOverride ?? _runtimeSettings.HeaderPlacement,
                SparklineEnabled: _runtimeSettings.SparklineEnabled,
                SparklineStyle: _runtimeSettings.SparklineStyle,
                SparklineHeightDip: _runtimeSettings.SparklineHeightDip,
                EmissiveAccent: emissiveAccent,
                EmissiveText: emissiveText);

            bool foregroundChanged = _foregroundWasDisabled
                || !ReferenceEquals(_lastForegroundScene, scene)
                || _lastForegroundHorizontal != horizontalLayout
                || _lastForegroundOptions != fgOptions;
            if (foregroundChanged)
            {
                ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(
                    scene,
                    horizontalLayout,
                    fgOptions);
                _foregroundPainter.Paint(drawList, force: _foregroundWasDisabled);
                _lastForegroundScene = scene;
                _lastForegroundHorizontal = horizontalLayout;
                _lastForegroundOptions = fgOptions;
            }
            _foregroundWasDisabled = false;
        }

        GpuDesktopFrameLease? liveLease = null;
        ID3D11ShaderResourceView backgroundView = emptyView.Value;
        Rectangle captureRectangle = new(0, 0, _width, _height);
        bool hasLiveBackground = false;
        if (_fixedInput is not null && _fixedView is not null)
        {
            backgroundView = _fixedView.Value;
            captureRectangle = _fixedInput.AbsoluteScreenBounds is Rectangle absBounds
                ? absBounds
                : new Rectangle(
                    contentRectangle.X + _fixedInput.Origin.X,
                    contentRectangle.Y + _fixedInput.Origin.Y,
                    _fixedInput.Width,
                    _fixedInput.Height);
        }

        if (captureRequested &&
            _windowHandle != IntPtr.Zero &&
            (_material == MaterialKind.LiquidGlass || _runtimeSettings.Family == ShaderFamily.FrostedMinimal))
        {
            if (_captureSource is null &&
                !TryStartLiveCapture(generations, out _, out _))
            {
                captureRequested = false;
            }

            if (_captureSource is not null)
            {
                // 首帧尚未拿到桌面画面时允许短暂等待 16ms 以避免静止桌面误退回壁纸/程序化背景；
                // 拿到首帧后稳态全程保持 0ms 非阻塞拉取。
                int acquireTimeoutMs = _captureSource.HasFrame ? 0 : 16;
                DesktopCaptureRequestResult result = _captureSource.Acquire(generations, acquireTimeoutMs);
                _lastCaptureDiagnostic = result.Diagnostic;
                liveLease = result.Lease as GpuDesktopFrameLease;
                if (result.Result == DesktopCaptureResult.FrameAvailable &&
                    result.Diagnostic.LastFrameAgeMilliseconds is double frameAge)
                {
                    _captureFrameAges.Add(frameAge);
                }

                if (liveLease is not null && _captureSource.CurrentShaderResourceView is ID3D11ShaderResourceView view)
                {
                    backgroundView = view;
                    captureRectangle = _captureSource.Bounds;
                    hasLiveBackground = true;
                }
            }
        }

        try
        {
            bool hasExternalBackdrop = hasLiveBackground || _fixedInput is not null;
            bool wantsProceduralBackdrop =
                _runtimeSettings.BackdropMode == BackdropSourceMode.Procedural ||
                (_runtimeSettings.Family == ShaderFamily.LiquidGlass && !hasExternalBackdrop);
            bool needsBackdropPrep =
                hasExternalBackdrop ||
                wantsProceduralBackdrop ||
                _studioCanvasMode == StudioCanvasMode.BackdropSurface;

            bool runBlur = needsBackdropPrep && _runtimeSettings.UsesBlurPass;
            bool needsOverscan =
                runBlur ||
                (_runtimeSettings.Family == ShaderFamily.LiquidGlass && _runtimeSettings.Refraction > 0.25f);

            _renderGraph.EnsurePassTargets(needsBackdropPrep, runBlur, runBloom, needsOverscan);

            // effectiveBgMode: 0=None, 1=Procedural, 2=Wallpaper/Fixed, 3=Live
            int effectiveBgMode = hasLiveBackground
                ? 3
                : (_fixedInput is not null ? 2 : (needsBackdropPrep ? 1 : 0));

            _backgroundMode = hasLiveBackground
                ? SceneBackgroundMode.LiveCapture
                : (_fixedInput is not null ? SceneBackgroundMode.FixedTexture : SceneBackgroundMode.Procedural);

            float animSeconds = _runtimeSettings.MotionEnabled ? (float)animationTime.TotalSeconds : 0f;
            int captureRotation = hasLiveBackground ? (int)_captureSource!.Rotation : 0;

            bool isHdrLive = hasLiveBackground && _captureSource!.IsHdrFrame;
            float hdrSdrWhiteScale = isHdrLive ? _captureSource!.SdrWhiteScale : 1.0f;

            RenderGraphConstantsBuilder.Build(
                scene,
                _runtimeSettings,
                _width,
                _height,
                panelRectPx,
                _renderGraph.CurrentPrepWidth,
                _renderGraph.CurrentPrepHeight,
                _renderGraph.CurrentPrepOverscan,
                hasBackdrop: needsBackdropPrep,
                effectiveBgMode,
                contentRectangle,
                captureRectangle,
                captureRotation,
                animSeconds,
                _userScale,
                _pointerPx,
                _pointerIntensity,
                _windowOpacity,
                _studioCanvasMode,
                _studioCanvasColor,
                _cardScratch,
                out RenderGraphFrameConstants constants,
                isHdrBackdrop: isHdrLive,
                hdrSdrWhiteScale: hdrSdrWhiteScale);

            _renderGraph.Execute(
                ref constants,
                _cardScratch,
                _runtimeSettings.Family,
                backgroundView,
                _foregroundView.Value,
                runBloom ? _foregroundEmissiveView?.Value : null,
                emptyView.Value,
                runBackdropPrep: needsBackdropPrep,
                runBlur,
                runBloom);

            if (timestampQueries is not null)
            {
                _deviceService.Context.End(timestampQueries.End);
                _deviceService.Context.End(timestampQueries.Disjoint);
            }

            _presentAttempts++;
            _lastPresentSyncInterval = (int)syncInterval;
            _surfaceTarget.PresentFrom(_deviceService.Context, _renderGraph.OutputTexture, syncInterval);
            _presentedFrames++;
            RecordPresentTiming(renderStartedTimestamp);
        }
        finally
        {
            liveLease?.Dispose();
        }
    }

    public void Resize(
        RenderGenerations generations,
        int physicalWidth,
        int physicalHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (physicalWidth <= 0 || physicalHeight <= 0 ||
            (physicalWidth == _width && physicalHeight == _height))
        {
            return;
        }

        _deviceService.Context.ClearState();
        _deviceService.Context.Flush();

        // 两段式 Resize：先调整表面，成功后再释放旧尺寸资源并重建，确保失败时旧表面保持完好。
        _surfaceTarget.Resize(physicalWidth, physicalHeight);

        _width = physicalWidth;
        _height = physicalHeight;
        _generations = generations;

        ReleaseSizeDependentResources();
        _renderGraph.Resize(physicalWidth, physicalHeight, generations);
        _captureSource?.UpdateGenerations(generations);
        CreateSizeDependentResources();
    }

    private void ReleaseSizeDependentResources()
    {
        _lastForegroundScene = null;
        _foregroundPainter?.DetachTargets();

        ReleaseForegroundEmissiveTarget();

        _foregroundView?.Dispose();
        _foregroundView = null;
        _foregroundRenderTargetView?.Dispose();
        _foregroundRenderTargetView = null;
        _foregroundTexture?.Dispose();
        _foregroundTexture = null;
    }

    private void SyncForegroundEmissiveTarget(bool needed)
    {
        if (needed)
        {
            if (_foregroundEmissiveTexture is null)
            {
                _foregroundEmissiveTexture = _deviceService.CreateTexture(
                    "production-fg-emissive",
                    (uint)_width,
                    (uint)_height,
                    Format.B8G8R8A8_UNorm,
                    BindFlags.RenderTarget | BindFlags.ShaderResource,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    _generations);
                _foregroundEmissiveRtv = _deviceService.Device.CreateRenderTargetView(_foregroundEmissiveTexture.Value);
                _foregroundEmissiveView = _deviceService.CreateShaderResourceView(
                    "production-fg-emissive-view",
                    _foregroundEmissiveTexture.Value,
                    _generations);
                _foregroundPainter?.AttachTargets(_foregroundTexture!.Value, _foregroundEmissiveTexture.Value);
            }
        }
        else if (_foregroundEmissiveTexture is not null)
        {
            _foregroundPainter?.AttachTargets(_foregroundTexture!.Value, null);
            ReleaseForegroundEmissiveTarget();
        }
    }

    private void ReleaseForegroundEmissiveTarget()
    {
        _foregroundEmissiveView?.Dispose();
        _foregroundEmissiveView = null;
        _foregroundEmissiveRtv?.Dispose();
        _foregroundEmissiveRtv = null;
        _foregroundEmissiveTexture?.Dispose();
        _foregroundEmissiveTexture = null;
    }

    public GpuSceneRendererDiagnostics Diagnostics()
    {
        GpuResourceSnapshot resources = _ledger.Snapshot();
        return new GpuSceneRendererDiagnostics(
            _deviceService.Info.AdapterName,
            _deviceService.Info.VendorDevice,
            _deviceService.Info.AdapterLuid,
            "B8G8R8A8_UNorm",
            _captureSource is not null,
            _captureSource?.State ?? CaptureLifecycleState.Disabled,
            _lastPresentIntervalMilliseconds,
            _lastPresentSyncInterval,
            _presentIntervals.Snapshot(),
            _renderDurations.Snapshot(),
            _gpuTimestampQueries.Count > 0,
            _gpuTimestampStatus,
            _gpuTimestampUnavailableReason,
            _lastGpuPassMilliseconds,
            _gpuPassDurations.Snapshot(),
            _lastCompositorFrameAgeMilliseconds,
            _compositorFrameAges.Snapshot(),
            _lastPresentCount,
            _lastSyncRefreshCount,
            _captureSource?.Capabilities.SupportsTimestamp ?? false,
            _captureSource?.DescriptorAdapterLuid ?? 0,
            _captureSource?.LastFrameAgeMilliseconds,
            _captureFrameAges.Snapshot(),
            _lastCaptureDiagnostic?.RecoveryAttempt ?? 0,
            _lastCaptureDiagnostic?.Code,
            _lastCaptureDiagnostic?.Message,
            resources.ActiveBytes,
            resources.ActiveResourceCount)
        {
            ActivePasses = _renderGraph.LastActivePasses,
            SurfaceKind = _surfaceTarget.Kind.ToString(),
            ActiveFamily = ThemeSchemaRegistry.ToFamilyId(_runtimeSettings.Family)
        };
    }

    public void ResetPerformanceWindows()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _presentIntervals.Reset();
        _renderDurations.Reset();
        _gpuPassDurations.Reset();
        _compositorFrameAges.Reset();
        _captureFrameAges.Reset();
        _lastPresentIntervalMilliseconds = null;
        _lastGpuPassMilliseconds = null;
        _lastCompositorFrameAgeMilliseconds = null;
        _lastPresentTimestamp = 0;
    }

    /// <summary>
    /// 显式冷路径证据抓图。若当前输出为预乘透明 Alpha，自动执行反预乘写入直通 PNG（杜绝半透明阴影黑边）。
    /// </summary>
    public SceneCaptureMetrics CaptureScenePng(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        bool unpremultiply = _studioCanvasMode == StudioCanvasMode.TransparentPremultiplied;
        using ID3D11Texture2D staging = _deviceService.Device.CreateTexture2D(
            new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
        _deviceService.Context.CopyResource(staging, _renderGraph.OutputTexture);
        MappedSubresource mapped = _deviceService.Context.Map(
            staging,
            0,
            MapMode.Read,
            Vortice.Direct3D11.MapFlags.None);

        double lumaSum = 0;
        double centerLumaSum = 0;
        long centerCount = 0;
        long opaqueCount = 0;
        long totalPixels = (long)_width * _height;
        int cx0 = _width / 4;
        int cx1 = (_width * 3) / 4;
        int cy0 = _height / 4;
        int cy1 = (_height * 3) / 4;

        try
        {
            using Bitmap bitmap = new(_width, _height, PixelFormat.Format32bppArgb);
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, _width, _height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[_width * 4];
                for (int y = 0; y < _height; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(mapped.DataPointer, checked(y * (int)mapped.RowPitch)),
                        row,
                        0,
                        row.Length);

                    bool inCenterY = y >= cy0 && y < cy1;
                    for (int x = 0; x < _width; x++)
                    {
                        int off = x * 4;
                        byte b = row[off];
                        byte g = row[off + 1];
                        byte r = row[off + 2];
                        byte a = row[off + 3];

                        if (unpremultiply && a > 0 && a < 255)
                        {
                            r = (byte)Math.Min(255, (r * 255 + (a >> 1)) / a);
                            g = (byte)Math.Min(255, (g * 255 + (a >> 1)) / a);
                            b = (byte)Math.Min(255, (b * 255 + (a >> 1)) / a);
                            row[off] = b;
                            row[off + 1] = g;
                            row[off + 2] = r;
                        }

                        if (a >= 16) opaqueCount++;
                        double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                        lumaSum += lum;
                        if (inCenterY && x >= cx0 && x < cx1)
                        {
                            centerLumaSum += lum;
                            centerCount++;
                        }
                    }

                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            bitmap.Save(path, ImageFormat.Png);
        }
        finally
        {
            _deviceService.Context.Unmap(staging, 0);
        }

        // Map/Unmap 已隐式同步 GPU 队列，立即回收已完成的时间戳查询以确保离屏基准拿到确定性耗时
        PollGpuTimestampQueries();

        GpuResourceSnapshot res = _ledger.Snapshot();
        return new SceneCaptureMetrics(
            _width,
            _height,
            MeanLuminance: totalPixels > 0 ? lumaSum / totalPixels : 0,
            CenterLuminance: centerCount > 0 ? centerLumaSum / centerCount : 0,
            OpaquePixelRatio: totalPixels > 0 ? (double)opaqueCount / totalPixels : 0,
            ActivePasses: _renderGraph.LastActivePasses,
            GpuPassMilliseconds: _lastGpuPassMilliseconds,
            ResourceCount: res.ActiveResourceCount,
            ResourceBytes: res.ActiveBytes);
    }

    private void CreateSizeDependentResources()
    {
        _foregroundTexture = _deviceService.CreateTexture(
            "production-foreground-target",
            (uint)_width,
            (uint)_height,
            Format.B8G8R8A8_UNorm,
            BindFlags.RenderTarget | BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            _generations);
        _foregroundRenderTargetView =
            _deviceService.Device.CreateRenderTargetView(_foregroundTexture.Value);
        _foregroundView = _deviceService.CreateShaderResourceView(
            "production-foreground-view",
            _foregroundTexture.Value,
            _generations);

        ID3D11Texture2D? emissiveTex = null;
        if (_runtimeSettings.UsesBloomPass)
        {
            _foregroundEmissiveTexture = _deviceService.CreateTexture(
                "production-fg-emissive",
                (uint)_width,
                (uint)_height,
                Format.B8G8R8A8_UNorm,
                BindFlags.RenderTarget | BindFlags.ShaderResource,
                ResourceUsage.Default,
                CpuAccessFlags.None,
                _generations);
            _foregroundEmissiveRtv =
                _deviceService.Device.CreateRenderTargetView(_foregroundEmissiveTexture.Value);
            _foregroundEmissiveView = _deviceService.CreateShaderResourceView(
                "production-fg-emissive-view",
                _foregroundEmissiveTexture.Value,
                _generations);
            emissiveTex = _foregroundEmissiveTexture.Value;
        }

        if (_foregroundPainter is null)
        {
            _foregroundPainter = Direct2DForegroundPainter.Create(
                _foregroundTexture.Value,
                _material,
                Direct2DForegroundPainter.ResolveFontScale(_dpi, _userScale, _minimumFontScale),
                _runtimeSettings.ForegroundTheme,
                _minimumFontScale,
                _runtimeSettings.BarPaint,
                emissiveTex);
        }
        else
        {
            _foregroundPainter.AttachTargets(_foregroundTexture.Value, emissiveTex);
        }
    }

    private void RecordPresentTiming(long renderStartedTimestamp)
    {
        long presentedTimestamp = Stopwatch.GetTimestamp();
        if (_lastPresentTimestamp != 0)
        {
            _lastPresentIntervalMilliseconds =
                (presentedTimestamp - _lastPresentTimestamp) * 1000.0 /
                Stopwatch.Frequency;
            _presentIntervals.Add(_lastPresentIntervalMilliseconds.Value);
        }

        _renderDurations.Add(
            (presentedTimestamp - renderStartedTimestamp) * 1000.0 /
            Stopwatch.Frequency);
        _lastPresentTimestamp = presentedTimestamp;

        if (!_surfaceTarget.TryGetFrameStatistics(out FrameStatistics statistics))
        {
            return;
        }

        _lastPresentCount = statistics.PresentCount;
        _lastSyncRefreshCount = statistics.SyncRefreshCount;
        if (statistics.SyncQPCTime <= 0 ||
            statistics.SyncQPCTime > presentedTimestamp)
        {
            return;
        }

        double frameAgeMilliseconds =
            (presentedTimestamp - statistics.SyncQPCTime) * 1000.0 /
            Stopwatch.Frequency;
        if (!double.IsFinite(frameAgeMilliseconds) ||
            frameAgeMilliseconds is < 0 or > 5000)
        {
            return;
        }

        _lastCompositorFrameAgeMilliseconds = frameAgeMilliseconds;
        _compositorFrameAges.Add(frameAgeMilliseconds);
    }

    private void TryCreateGpuTimestampQueries()
    {
        const int querySetCount = 3;
        try
        {
            for (int index = 0; index < querySetCount; index++)
            {
                GpuResourceLease? lease = null;
                ID3D11Query? disjoint = null;
                ID3D11Query? start = null;
                ID3D11Query? end = null;
                try
                {
                    lease = _ledger.Reserve(
                        GpuResourceKind.Query,
                        bytes: 0,
                        $"production-gpu-timestamp-{index}",
                        _generations);
                    disjoint = _deviceService.Device.CreateQuery(
                        QueryType.TimestampDisjoint,
                        QueryFlags.None);
                    start = _deviceService.Device.CreateQuery(
                        QueryType.Timestamp,
                        QueryFlags.None);
                    end = _deviceService.Device.CreateQuery(
                        QueryType.Timestamp,
                        QueryFlags.None);
                    _gpuTimestampLeases.Add(lease);
                    _gpuTimestampQueries.Add(
                        new GpuTimestampQuerySet(disjoint, start, end));
                }
                catch
                {
                    end?.Dispose();
                    start?.Dispose();
                    disjoint?.Dispose();
                    lease?.Dispose();
                    throw;
                }
            }
        }
        catch (Exception exception) when (
            exception is SharpGenException or
            InvalidOperationException or
            COMException)
        {
            foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries) querySet.Dispose();
            _gpuTimestampQueries.Clear();
            foreach (GpuResourceLease lease in _gpuTimestampLeases) lease.Dispose();
            _gpuTimestampLeases.Clear();
            _lastGpuPassMilliseconds = null;
            _gpuTimestampStatus = "unavailable";
            _gpuTimestampUnavailableReason = $"{exception.GetType().Name}: {exception.Message}";
            return;
        }

        _gpuTimestampStatus = "created_no_completed_samples";
    }

    private GpuTimestampQuerySet? TakeAvailableTimestampQueries()
    {
        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
        {
            if (querySet.InFlight) continue;
            querySet.InFlight = true;
            return querySet;
        }
        return null;
    }

    private void PollGpuTimestampQueries()
    {
        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
        {
            if (!querySet.InFlight) continue;

            if (!_deviceService.Context.GetData(
                    querySet.Disjoint,
                    AsyncGetDataFlags.DoNotFlush,
                    out QueryDataTimestampDisjoint disjoint) ||
                !_deviceService.Context.GetData(
                    querySet.Start,
                    AsyncGetDataFlags.DoNotFlush,
                    out ulong start) ||
                !_deviceService.Context.GetData(
                    querySet.End,
                    AsyncGetDataFlags.DoNotFlush,
                    out ulong end))
            {
                continue;
            }

            querySet.InFlight = false;
            if (disjoint.Disjoint || disjoint.Frequency == 0 || end < start) continue;

            double milliseconds = (end - start) * 1000.0 / disjoint.Frequency;
            if (!double.IsFinite(milliseconds) || milliseconds is < 0 or > 5000) continue;

            _lastGpuPassMilliseconds = milliseconds;
            _gpuPassDurations.Add(milliseconds);
            _gpuTimestampStatus = "samples_available";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopLiveCapture();
        ClearFixedBackground();
        _deviceService.Context.ClearState();
        _deviceService.Context.Flush();
        _foregroundPainter?.Dispose();
        _foregroundPainter = null;
        ReleaseForegroundEmissiveTarget();
        _foregroundView?.Dispose();
        _foregroundView = null;
        _foregroundRenderTargetView?.Dispose();
        _foregroundRenderTargetView = null;
        _foregroundTexture?.Dispose();
        _foregroundTexture = null;

        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries) querySet.Dispose();
        _gpuTimestampQueries.Clear();
        foreach (GpuResourceLease lease in _gpuTimestampLeases) lease.Dispose();
        _gpuTimestampLeases.Clear();

        _renderGraph?.Dispose();
        _emptyView?.Dispose();
        _emptyTexture?.Dispose();
        _surfaceTarget?.Dispose();
        _deviceService.Dispose();
    }

    private sealed class GpuTimestampQuerySet : IDisposable
    {
        public GpuTimestampQuerySet(ID3D11Query disjoint, ID3D11Query start, ID3D11Query end)
        {
            Disjoint = disjoint;
            Start = start;
            End = end;
        }

        public ID3D11Query Disjoint { get; }
        public ID3D11Query Start { get; }
        public ID3D11Query End { get; }
        public bool InFlight { get; set; }

        public void Dispose()
        {
            End.Dispose();
            Start.Dispose();
            Disjoint.Dispose();
        }
    }
}
