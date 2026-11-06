using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Capture;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Materials;
using SharpGen.Runtime;
using Vortice.Direct3D;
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
    long ResourceCount);

/// <summary>
/// Production D3D11 scene renderer for a selected top-level HWND. It owns one
/// device/context, one swap chain, one foreground painter and at most one
/// Desktop Duplication capture source.
/// </summary>
public sealed class GpuSceneRenderer : IDisposable, IFixedBackgroundTarget
{
    private readonly IntPtr _windowHandle;
    private readonly GpuResourceLedger _ledger;
    private readonly D3D11DeviceService _deviceService;
    private IDXGIFactory2? _factory;
    private IDXGISwapChain1? _swapChain;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _constants;
    private ID3D11SamplerState? _sampler;
    private ID3D11RasterizerState? _rasterizer;
    private GpuOwnedResource<ID3D11Texture2D>? _emptyTexture;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _emptyView;
    private GpuOwnedResource<ID3D11Texture2D>? _fixedTexture;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _fixedView;
    private FixedBackgroundInput? _fixedInput;
    private SceneBackgroundMode _backgroundMode;
    private bool _foregroundWasDisabled;
    private int _presentAttempts;
    private int _presentedFrames;
    private GpuResourceLease? _swapChainLease;
    private GpuResourceLease? _shaderLease;
    private MaterialKind _material;
    private MaterialRuntimeSettings _runtimeSettings;
    private int _dpi;
    private float _userScale;
    private readonly float _minimumFontScale;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly RollingTimingWindow _presentIntervals = new(2048);
    private readonly RollingTimingWindow _renderDurations = new(2048);
    private readonly RollingTimingWindow _gpuPassDurations = new(2048);
    private readonly RollingTimingWindow _compositorFrameAges = new(2048);
    private readonly RollingTimingWindow _captureFrameAges = new(2048);
    private readonly List<GpuTimestampQuerySet> _gpuTimestampQueries = [];
    private readonly List<GpuResourceLease> _gpuTimestampLeases = [];
    private GpuOwnedResource<ID3D11Texture2D>? _sceneTexture;
    private ID3D11RenderTargetView? _sceneRenderTargetView;
    private GpuOwnedResource<ID3D11Texture2D>? _foregroundTexture;
    private ID3D11RenderTargetView? _foregroundRenderTargetView;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _foregroundView;
    private Direct2DForegroundPainter? _foregroundPainter;
    private DesktopDuplicationFrameSource? _captureSource;

    /// <summary>
    /// 上一次实时捕获失败的**显示器句柄**。
    /// <para>★ 为什么记它：实时捕获要按「窗口当前所在显示器」选 DXGI 输出。
    /// 双屏分属不同 GPU 时，窗口所在显示器可能根本不在渲染适配器的输出列表里
    /// ⇒ 捕获必然失败（<c>capture_output_not_on_render_adapter</c>）。
    /// 旧实现里渲染循环每帧都会重试一次（<c>_captureSource == null</c> ⇒ 重试），
    /// 每 8ms 重建一次捕获对象：CPU 被拖垮，反复的设备查询/创建还可能把 GPU
    /// 拖进 DEVICE_REMOVED ⇒ **整场降级到 legacy**（用户看到"切液态玻璃就回退"）。
    /// 记住失败显示器后，同一屏不再重复尝试；换屏时句柄变化 ⇒ 自动允许再试一次。</para>
    /// </summary>
    private IntPtr _liveCaptureFailedMonitor;

    /// <summary>上一次实时捕获失败的原因码（抑制同屏重试时原样回传）。</summary>
    private string? _liveCaptureFailureCode;

    /// <summary>上一次实时捕获失败的原因描述。</summary>
    private string? _liveCaptureFailureMessage;
    private IntPtr _captureMonitor;

    // This also remembers a failed output selection: retry on the next
    // monitor change or explicit settings/display change, not every frame.
    public bool IsCaptureOutputCurrent =>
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
        RenderGenerations generations,
        MaterialKind material,
        MaterialRuntimeSettings runtimeSettings,
        int dpi,
        float userScale,
        Action<GpuRendererInitializationStage>? initializationHook,
        int width,
        int height,
        float minimumFontScale)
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
            using IDXGIDevice dxgiDevice = deviceService.Device.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            _factory = adapter.GetParent<IDXGIFactory2>();
            SwapChainDescription1 swapChainDescription = new()
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None
            };
            _swapChainLease = ledger.Reserve(
                GpuResourceKind.SwapChain,
                bytes: (long)width * height * 4 * 2,
                "production-scene-swap-chain",
                generations);
            _shaderLease = ledger.Reserve(
                GpuResourceKind.Shader,
                bytes: 0,
                "production-scene-material-shaders",
                generations);
            _swapChain = _factory.CreateSwapChainForHwnd(
                deviceService.Device,
                windowHandle,
                swapChainDescription,
                null,
                null);
            _factory.MakeWindowAssociation(windowHandle, WindowAssociationFlags.IgnoreAltEnter);
            initializationHook?.Invoke(
                GpuRendererInitializationStage.AfterSwapChain);

            string shaderRoot = Path.Combine(AppContext.BaseDirectory, "resources", "shaders");
            byte[] vertexBytecode = File.ReadAllBytes(
                Path.Combine(shaderRoot, "SceneMaterialVS.cso"));
            byte[] pixelBytecode = File.ReadAllBytes(
                Path.Combine(shaderRoot, "SceneMaterialPS.cso"));
            _vertexShader = deviceService.Device.CreateVertexShader(vertexBytecode);
            _pixelShader = deviceService.Device.CreatePixelShader(pixelBytecode);
            _constants = deviceService.Device.CreateBuffer(
                (uint)Marshal.SizeOf<MaterialFrameConstants>(),
                BindFlags.ConstantBuffer);
            _sampler = deviceService.Device.CreateSamplerState(
                SamplerDescription.LinearClamp);
            _rasterizer = deviceService.Device.CreateRasterizerState(
                RasterizerDescription.CullNone);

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
            initializationHook?.Invoke(
                GpuRendererInitializationStage.AfterShaderResources);

            initializationHook?.Invoke(
                GpuRendererInitializationStage.BeforeSizeDependentResources);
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

        if (_foregroundTexture is null)
        {
            throw new InvalidOperationException(
                "The foreground target is unavailable for a configuration update.");
        }

        Direct2DForegroundPainter replacement =
            Direct2DForegroundPainter.Create(
                _foregroundTexture.Value,
                material,
                Direct2DForegroundPainter.ResolveFontScale(dpi, userScale, _minimumFontScale),
                runtimeSettings.ForegroundTheme,
                _minimumFontScale,
                runtimeSettings.BarPaint);
        Direct2DForegroundPainter? previous = _foregroundPainter;
        _foregroundPainter = replacement;
        _material = material;
        _runtimeSettings = runtimeSettings;
        _dpi = dpi;
        _userScale = userScale;
        _generations = generations;
        previous?.Dispose();
    }

    public int Width => _width;

    public int Height => _height;

    public bool IsLiveCaptureActive =>
        _captureSource is not null &&
        _captureSource.State is CaptureLifecycleState.Running or
            CaptureLifecycleState.Initializing or
            CaptureLifecycleState.AccessLost;

    /// <summary>
    /// 【诊断 / 合同 §2 维度 6】已提交给合成器的呈现次数。
    /// <para>用于区分"从未尝试呈现"与"尝试过但结果不明"（U03 / 计划 §4.1 :124）。</para>
    /// </summary>
    public int PresentAttemptCount => _presentAttempts;

    /// <summary>
    /// 【诊断】当前渲染适配器是否驱动着窗口所在的显示器。
    /// <para>★ 关键判据：混合显卡机器上，窗口所在屏可能只接在核显上，
    /// 而渲染适配器（默认多为独显）不覆盖该屏 ⇒ 交换链无法呈现、实时捕获也拿不到画面。
    /// 这条判定把"画面出不来"的原因从模糊的"启动失败"变成可核对的事实。</para>
    /// </summary>
    public bool AdapterCoversWindowMonitor()
    {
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
    /// <summary>
    /// 【诊断 / 合同 §2 维度 6】合成器已接受的呈现帧数（&gt; 0 ⇒ 已成功呈现）。
    /// </summary>
    public int PresentedFrameCount => _presentedFrames;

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
            _deviceService.Context.UpdateSubresource(input.Bgra8Pixels.ToArray(), texture.Value,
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
            _backgroundMode = SceneBackgroundMode.Procedural;
    }

    public int CaptureSessionsCreated => _captureSessionsCreated;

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
        float minimumFontScale = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        renderer = null;
        if (windowHandle == IntPtr.Zero ||
            physicalWidth <= 0 ||
            physicalHeight <= 0 ||
            dpi <= 0 ||
            material is not MaterialKind.LiquidGlass and not MaterialKind.CyberPunk)
        {
            errorCode = "gpu_scene_renderer_invalid_request";
            errorMessage = "A valid HWND, positive physical size and GPU material are required.";
            return false;
        }

        // ★ 按窗口所在显示器选择渲染适配器（混合显卡机器的关键）：
        //   默认适配器（通常独显）可能并不驱动窗口所在屏 ⇒ 交换链呈现不出来、
        //   Desktop Duplication 也抓不到该屏（capture_output_not_on_render_adapter）。
        //   现象就是"切液态玻璃没反应，拖到另一块屏才正常"。
        //   选不到覆盖该屏的适配器时回退默认适配器（保持既有行为，由后续错误码暴露）。
        IntPtr windowMonitor = MonitorFromWindow(windowHandle, 2);
        IDXGIAdapter? renderAdapter = null;
        try
        {
            renderAdapter = GpuAdapterSelector.SelectAdapterForMonitor(windowMonitor);
        }
        catch (Exception exception) when (exception is SharpGenException or COMException)
        {
            renderAdapter = null;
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
                generations,
                material,
                runtimeSettings ?? MaterialRuntimeSettings.Create(null, material),
                dpi,
                userScale,
                initializationHook,
                physicalWidth,
                physicalHeight,
                minimumFontScale);
            deviceService = null;
            errorCode = null;
            errorMessage = null;
            return true;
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

    public bool TryStartLiveCapture(
        RenderGenerations generations,
        out string? errorCode,
        out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_material != MaterialKind.LiquidGlass)
        {
            errorCode = "capture_material_forbidden";
            errorMessage = "The cyberpunk material must not create a desktop capture source.";
            return false;
        }

        IntPtr monitor = MonitorFromWindow(_windowHandle, 2);
        if (_captureSource is not null && monitor == _captureMonitor)
        {
            errorCode = null;
            errorMessage = null;
            return true;
        }

        // ★ 同一显示器上已经失败过 ⇒ 不再重复尝试（详见 _liveCaptureFailedMonitor 注释）。
        //   换屏时 monitor 变化 ⇒ 自动放行再试一次。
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
            // Select by the HWND's current monitor, independently of the last
            // output presented by the swap chain. Never reuse a primary-screen
            // frame after crossing into a negative desktop coordinate.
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

    /// <summary>
    /// 记住本次实时捕获失败（同一显示器不再重复尝试）。
    /// <para>★ 抑制的是「重复重建捕获对象」，不是「放弃液态玻璃」：
    /// 捕获失败后仍走 **GPU 路线 + 程序化固定材质**，不会降级到 legacy。</para>
    /// </summary>
    private void RecordLiveCaptureFailure(IntPtr monitor, string? errorCode, string? errorMessage)
    {
        _liveCaptureFailedMonitor = monitor;
        _liveCaptureFailureCode = errorCode ?? "gpu_capture_start_failed";
        _liveCaptureFailureMessage = errorMessage;
    }

    /// <summary>
    /// 允许在**同一显示器**上重新尝试实时捕获。
    /// <para>供宿主在「用户主动操作」（切主题 / 重新配置 / 显式重试）后调用，
    /// 以便环境变化后（例如换了输出接线、驱动重装）能重新捕获。</para>
    /// </summary>
    public void ResetLiveCaptureFailure()
    {
        _liveCaptureFailedMonitor = IntPtr.Zero;
        _liveCaptureFailureCode = null;
        _liveCaptureFailureMessage = null;
    }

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
        bool drawForeground = true)
    {
        long renderStartedTimestamp = Stopwatch.GetTimestamp();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(scene);

        // ★ 局部变量承接 + 守卫（计划 §5.3 变体 B）。
        //   局部变量**不会**收窄字段的 null-state，所以「守卫」与「后续一律改用局部变量」
        //   必须成对实施，只做前者等于没做（§4.3 铁律六）。
        //   _swapChain / _emptyView 仅在构造函数里赋值一次、此后无置 null 路径
        //   （Dispose 只释放不置空），运行时必非空 —— 这里把该不变量显式化，
        //   而不是用 `?.` 静默降级（会把"设备已丢失"伪装成"这一帧没画出来"，违反铁律五）。
        var swapChain = _swapChain;
        var emptyView = _emptyView;
        if (!scene.IsValid ||
            _sceneRenderTargetView is null || _foregroundPainter is null ||
            _foregroundView is null || _constants is null ||
            swapChain is null || emptyView is null)
        {
            throw new InvalidOperationException("The GPU scene renderer is not ready to draw.");
        }

        if (!_generations.CanAccept(generations))
        {
            throw new InvalidOperationException("The scene generation does not match the renderer session.");
        }

        ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(
            scene,
            horizontalLayout);
        PollGpuTimestampQueries();
        GpuTimestampQuerySet? timestampQueries = TakeAvailableTimestampQueries();
        if (timestampQueries is not null)
        {
            _deviceService.Context.Begin(timestampQueries.Disjoint);
            _deviceService.Context.End(timestampQueries.Start);
        }

        _foregroundPainter.Paint(drawList, force: _foregroundWasDisabled);
        _foregroundWasDisabled = !drawForeground;
        if (!drawForeground)
            _deviceService.Context.ClearRenderTargetView(_foregroundRenderTargetView!, new Color4(0, 0, 0, 0));

        GpuDesktopFrameLease? liveLease = null;
        ID3D11ShaderResourceView backgroundView = emptyView.Value;
        Rectangle captureRectangle = new(0, 0, _width, _height);
        bool hasLiveBackground = false;
        if (_fixedInput is not null && _fixedView is not null)
        {
            backgroundView = _fixedView.Value;
            captureRectangle = new Rectangle(contentRectangle.X + _fixedInput.Origin.X,
                contentRectangle.Y + _fixedInput.Origin.Y, _fixedInput.Width, _fixedInput.Height);
        }
        if (captureRequested && _material == MaterialKind.LiquidGlass)
        {
            if (_captureSource is null &&
                !TryStartLiveCapture(generations, out _, out _))
            {
                captureRequested = false;
            }

            if (_captureSource is not null)
            {
                DesktopCaptureRequestResult result = _captureSource.Acquire(generations, 0);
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
            SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
                scene,
                _material,
                _width,
                _height,
                contentRectangle,
                captureRectangle,
                hasLiveBackground
                    ? SceneBackgroundMode.LiveCapture
                    : _fixedInput is not null ? SceneBackgroundMode.FixedTexture : SceneBackgroundMode.Procedural,
                _runtimeSettings.MotionEnabled
                    ? (float)animationTime.TotalSeconds
                    : 0,
                _runtimeSettings,
                _userScale);
            MaterialFrameConstants constants = layout.Constants;
            // The texture is in DXGI's unrotated orientation; desktop/window
            // bounds remain signed physical coordinates in display space.
            constants.State.W = hasLiveBackground ? (float)_captureSource!.Rotation : 0;
            if (materialRoot is Rectangle root)
                constants.RootRect = new System.Numerics.Vector4(root.X, root.Y, root.Width, root.Height);
            _backgroundMode = layout.BackgroundMode;
            _deviceService.Context.UpdateSubresource(
                in constants,
                _constants);

            _deviceService.Context.OMSetRenderTargets(_sceneRenderTargetView);
            _deviceService.Context.RSSetViewport(0, 0, _width, _height);
            _deviceService.Context.IASetPrimitiveTopology(
                PrimitiveTopology.TriangleList);
            _deviceService.Context.RSSetState(_rasterizer);
            _deviceService.Context.VSSetShader(_vertexShader);
            _deviceService.Context.PSSetShader(_pixelShader);
            _deviceService.Context.VSSetConstantBuffer(0, _constants);
            _deviceService.Context.PSSetConstantBuffer(0, _constants);
            _deviceService.Context.PSSetShaderResource(0, backgroundView);
            _deviceService.Context.PSSetShaderResource(1, _foregroundView.Value);
            _deviceService.Context.PSSetSampler(0, _sampler);
            _deviceService.Context.Draw(3, 0);
            if (timestampQueries is not null)
            {
                _deviceService.Context.End(timestampQueries.End);
                _deviceService.Context.End(timestampQueries.Disjoint);
            }

            using ID3D11Texture2D backBuffer =
                swapChain.GetBuffer<ID3D11Texture2D>(0);
            _deviceService.Context.CopyResource(backBuffer, _sceneTexture!.Value);
            // Present(0) only records submission cadence. Synchronize the
            // production frame to the compositor so present timing, frame
            // age and the 30 FPS budget describe an actually displayed frame.
            //
            // 【诊断】呈现历史计数：尝试数在提交前自增，成功数在合成器接受后自增。
            // 宿主据此上报合同 §2 维度 6 的呈现历史与 §2 维度 8 的首帧结果。
            _presentAttempts++;
            swapChain.Present(1, PresentFlags.None).CheckError();
            _presentedFrames++;
            RecordPresentTiming(renderStartedTimestamp);
        }
        finally
        {
            liveLease?.Dispose();
            _deviceService.Context.PSSetShaderResource(0, null!);
            _deviceService.Context.PSSetShaderResource(1, null!);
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

        // ★ 局部变量承接 + 守卫（计划 §5.3 变体 B）：守卫与「后续改用局部变量」必须成对实施。
        //   放在尺寸未变化的提前返回**之后**，以免把"无事可做"变成异常。
        var swapChain = _swapChain;
        if (swapChain is null)
        {
            throw new InvalidOperationException("The GPU scene renderer is not ready to resize.");
        }

        _deviceService.Context.ClearState();
        _deviceService.Context.Flush();

        // ★★ 两段式改尺寸（复审 B2 方案 A）★★
        //   旧顺序：先释放全部尺寸相关资源 → 再 ResizeBuffers。
        //   一旦 ResizeBuffers 抛异常（DXGI_ERROR_INVALID_CALL / DEVICE_REMOVED 等），
        //   渲染器就停在「半残」状态：_sceneTexture / _foregroundTexture / RTV / 画笔全为 null，
        //   下一帧 Render 必抛 "not ready to draw"（:554-560）⇒
        //   一次本可恢复的尺寸抖动会被渲染路径升级成**整场降级**，
        //   用户看到的就是「液态玻璃突然消失、过一阵才恢复」。
        //   新顺序：**先让交换链改尺寸，成功后才销毁/重建尺寸相关资源**。
        //   这些资源不是后备缓冲（后缓冲只在 Render 里 using GetBuffer 现取现放），
        //   因此释放顺序不影响 ResizeBuffers 的合法性。
        //   ⇒ ResizeBuffers 失败时旧资源仍在，渲染器仍可按旧尺寸继续画，
        //     且 _width/_height/_generations 都没动 ⇒ 宿主与渲染器代次不会永久错位。
        swapChain.ResizeBuffers(
            2,
            (uint)physicalWidth,
            (uint)physicalHeight,
            Format.B8G8R8A8_UNorm,
            SwapChainFlags.None).CheckError();

        _width = physicalWidth;
        _height = physicalHeight;
        _generations = generations;
        ReleaseSizeDependentResources();
        _captureSource?.UpdateGenerations(generations);
        CreateSizeDependentResources();
    }

    /// <summary>
    /// 释放与尺寸相关的 GPU 资源（不含交换链本身）。
    /// <para>★ 与 <see cref="Resize"/> 的两段式顺序配套：只有在交换链改尺寸**成功之后**才调用，
    /// 失败路径必须让旧资源保持有效。</para>
    /// </summary>
    private void ReleaseSizeDependentResources()
    {
        _foregroundPainter?.Dispose();
        _foregroundPainter = null;
        _foregroundView?.Dispose();
        _foregroundView = null;
        _foregroundRenderTargetView?.Dispose();
        _foregroundRenderTargetView = null;
        _foregroundTexture?.Dispose();
        _foregroundTexture = null;
        _sceneRenderTargetView?.Dispose();
        _sceneRenderTargetView = null;
        _sceneTexture?.Dispose();
        _sceneTexture = null;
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
            1,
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
            resources.ActiveResourceCount);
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

    public Rectangle CaptureBounds =>
        _captureSource?.Bounds ?? new Rectangle(0, 0, _width, _height);

    /// <summary>
    /// Explicit cold-path evidence capture. Never called from the render loop.
    /// </summary>
    public void CaptureScenePng(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sceneTexture is null)
        {
            throw new InvalidOperationException("The scene render target is unavailable.");
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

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
        _deviceService.Context.CopyResource(staging, _sceneTexture.Value);
        MappedSubresource mapped = _deviceService.Context.Map(
            staging,
            0,
            MapMode.Read,
            Vortice.Direct3D11.MapFlags.None);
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
    }

    private void CreateSizeDependentResources()
    {
        _sceneTexture = _deviceService.CreateTexture(
            "production-scene-target",
            (uint)_width,
            (uint)_height,
            Format.B8G8R8A8_UNorm,
            BindFlags.RenderTarget | BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            _generations);
        _sceneRenderTargetView = _deviceService.Device.CreateRenderTargetView(
            _sceneTexture.Value);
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
        _foregroundPainter = Direct2DForegroundPainter.Create(
            _foregroundTexture.Value,
            _material,
            Direct2DForegroundPainter.ResolveFontScale(_dpi, _userScale, _minimumFontScale),
            _runtimeSettings.ForegroundTheme,
            _minimumFontScale,
            _runtimeSettings.BarPaint);
    }

    private void RecordPresentTiming(long renderStartedTimestamp)
    {
        // ★ 局部变量承接 + 守卫（计划 §5.3 变体 B）。
        //   ⚠️ 本方法与 Render / Resize 是**并列**的方法体，字段状态不跨方法传递，
        //     前两处入口的守卫覆盖不到这里，必须单独同样处理。
        var swapChain = _swapChain;
        if (swapChain is null)
        {
            throw new InvalidOperationException("The GPU scene renderer is not ready to record present timing.");
        }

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

        Result statisticsResult = swapChain.GetFrameStatistics(
            out FrameStatistics statistics);
        if (statisticsResult.Failure)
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
            foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
            {
                querySet.Dispose();
            }

            _gpuTimestampQueries.Clear();
            foreach (GpuResourceLease lease in _gpuTimestampLeases)
            {
                lease.Dispose();
            }

            _gpuTimestampLeases.Clear();
            _lastGpuPassMilliseconds = null;
            _gpuTimestampStatus = "unavailable";
            _gpuTimestampUnavailableReason =
                $"{exception.GetType().Name}: {exception.Message}";
            return;
        }

        _gpuTimestampStatus = "created_no_completed_samples";
    }

    private GpuTimestampQuerySet? TakeAvailableTimestampQueries()
    {
        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
        {
            if (querySet.InFlight)
            {
                continue;
            }

            querySet.InFlight = true;
            return querySet;
        }

        return null;
    }

    private void PollGpuTimestampQueries()
    {
        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
        {
            if (!querySet.InFlight)
            {
                continue;
            }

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
            if (disjoint.Disjoint ||
                disjoint.Frequency == 0 ||
                end < start)
            {
                continue;
            }

            double milliseconds =
                (end - start) * 1000.0 / disjoint.Frequency;
            if (!double.IsFinite(milliseconds) ||
                milliseconds is < 0 or > 5000)
            {
                continue;
            }

            _lastGpuPassMilliseconds = milliseconds;
            _gpuPassDurations.Add(milliseconds);
            _gpuTimestampStatus = "samples_available";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopLiveCapture();
        ClearFixedBackground();
        _foregroundPainter?.Dispose();
        _foregroundPainter = null;
        _foregroundView?.Dispose();
        _foregroundView = null;
        _foregroundRenderTargetView?.Dispose();
        _foregroundRenderTargetView = null;
        _foregroundTexture?.Dispose();
        _foregroundTexture = null;
        _sceneRenderTargetView?.Dispose();
        _sceneRenderTargetView = null;
        _sceneTexture?.Dispose();
        _sceneTexture = null;
        foreach (GpuTimestampQuerySet querySet in _gpuTimestampQueries)
        {
            querySet.Dispose();
        }

        _gpuTimestampQueries.Clear();
        foreach (GpuResourceLease lease in _gpuTimestampLeases)
        {
            lease.Dispose();
        }

        _gpuTimestampLeases.Clear();
        _rasterizer?.Dispose();
        _sampler?.Dispose();
        _constants?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        _emptyView?.Dispose();
        _emptyTexture?.Dispose();
        _swapChain?.Dispose();
        _factory?.Dispose();
        _swapChainLease?.Dispose();
        _shaderLease?.Dispose();
        _deviceService.Dispose();
    }

    private sealed class GpuTimestampQuerySet : IDisposable
    {
        public GpuTimestampQuerySet(
            ID3D11Query disjoint,
            ID3D11Query start,
            ID3D11Query end)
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
