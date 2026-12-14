using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Alerts;
using LiteMonitor.Diagnostics;
using LiteMonitor.src.SystemServices.InfoService;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.Core.Trends;
using LiteMonitor.SystemServices; // B1：HardwareClientAdapter（目标命名空间方案）
using LiteMonitor.src.UI.Helpers;
using LiteMonitor.src.WebServer;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Presentation;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.Core;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace LiteMonitor
{
    public class UIController : IDisposable
    {
        private readonly Settings _cfg;
        private readonly Form _form;
        private readonly ApplicationHardwareRuntime _hardwareRuntime;
        private readonly HardwareMonitor? _mon;
        private readonly LiteMonitor.Contracts.IHardwareClient _hwClient;
        private readonly ShortTermTrendBuffer _trendBuffer = new();
        private readonly System.Windows.Forms.Timer _timer;
        private HardwareSnapshotValueIndex _snapshotIndex = new(new LiteMonitor.Contracts.HardwareSnapshot(
            BatchId: 0,
            CatalogVersion: 0,
            ConfigRevision: -1,
            Samples: Array.Empty<LiteMonitor.Contracts.MetricSample>(),
            SamplingDuration: TimeSpan.Zero,
            TimestampMonoMs: 0));
        private LiteMonitor.Contracts.HardwareState _snapshotHealth;
        private HardwareAlertPresentation? _publishedAlerts;
        private int _currentSessionEpoch;
        private bool _hasSnapshotSession;
        private long _lastGpuCatalogVersion = -1;
        private bool _gpuCatalogRefreshInFlight;

        /// <summary>诊断只读采集事实源；不触发采样。</summary>
        public LiteMonitor.Contracts.IHardwareClient HardwareClient => _hwClient;
        public HardwareSamplingStatistics? HardwareSamplingStatistics => _hardwareRuntime.SamplingStatistics;
        /// <summary>只读秒级趋势缓冲；UI Tick 消费已发布快照，不触发采样。</summary>
        public ShortTermTrendBuffer TrendBuffer => _trendBuffer;

        private UILayout _layout;
        private bool _layoutDirty = true;
        private bool _dragging = false;
        private string _lastLayoutSignature = "";

        private List<GroupLayoutInfo> _groups = new();
        private bool _gpuLegacyLabelMigrated = false;
        private bool _hardwareErrorNotified = false;
        private List<Column> _hxColsHorizontal = new();
        private List<Column> _hxColsTaskbar = new();
        private HorizontalLayout? _hxLayout;
        // ★【F12】横排布局的字体度量缓存：受控布局阶段的**唯一**测量入口。
        //   主题代次由 ApplyTheme 推进 ⇒ 换肤 / 重缩放后旧度量立即失效，
        //   绝不会拿"上一代主题"的行高去裁切新主题的文字。
        private readonly FontMetricsCache _fontMetrics = new FontMetricsCache();
        private readonly AlertRuntime _alertRuntime = new();

        // ===== GPU 材质路由 =====
        private GpuPresentationHostController? _gpuPresentation;
        private RenderingRouteDecision? _gpuRoute;
        private string? _gpuFallbackCode;

        /// <summary>上一次写入排障日志的状态快照（用于只在状态变化时落一行）。</summary>
        private string? _lastGpuDiagnosticSnapshot;

        /// <summary>
        /// 诊断写入的**廉价哨兵**：只含真正的状态字段（屏幕、路线、捕获、回退原因码、
        /// 窗口位置/尺寸/状态）。刻意**不含**呈现帧数——它每帧增长但不是状态变化，
        /// 若纳入哨兵会让 GPU 激活时每个 tick 都拼字符串并写盘。
        /// </summary>
        private int _gpuDisplayGeneration;
        private (string? Screen, string Route, bool Capture, string Fallback,
            Point Location, Size Size, FormWindowState State, int DisplayGeneration, bool HandleCreated) _lastGpuDiagnosticSentinel;

        /// <summary>上一次采样到的已呈现帧数（用于判定"呈现停滞"）。</summary>
        private int _lastPresentedFrameCount;

        /// <summary>上一次呈现有进展的时间点。</summary>
        private DateTimeOffset _lastPresentProgressUtc = DateTimeOffset.UtcNow;

        /// <summary>呈现停滞自愈预算（避免无限重建）。</summary>
        private int _presentStallRecoveryBudget = 3;

        /// <summary>两次停滞自愈之间的最小间隔。</summary>
        private DateTimeOffset _presentStallCooldownUntil = DateTimeOffset.MinValue;
        private bool _updatingGpuScene;

        // ===== GPU 启动的「延迟一次」重试 =====
        private System.Windows.Forms.Timer? _gpuStartRetryTimer;
        private int _gpuStartRetryBudget;

        private readonly RenderingTransitionCoordinator _transition;
        private readonly CapturePolicyCleanupLedger _captureCleanup;
        private bool _inGpuTransition;
        private readonly GpuFailureFallbackScheduler _gpuFailureFallback = new();
        private string? _gpuUnavailableReason;
        private volatile bool _gpuStartupRetrying;

        /// <summary>面板当前应显示不可用占位（含重试窗口）。</summary>
        private bool IsGpuPlaceholderActive =>
            IsGpuThemeUnavailable;

        /// <summary>占位画面显示的原因码。</summary>
        private string PlaceholderReasonCode =>
            _gpuUnavailableReason ?? (_gpuStartupRetrying ? "gpu_startup_retrying" : (_gpuFallbackCode ?? "gpu_unavailable"));

        /// <summary>外观上下文变化事件（换肤 / DPI 变化 / 布局重建后触发，通知窗口重算轮廓）。</summary>
        public event Action? AppearanceChanged;

        public MainForm MainForm => (MainForm)_form;
        
        // 辅助判断当前布局模式是否为横屏（供 AppActions 判断模式切换）
        public bool IsLayoutHorizontal => _hxLayout != null;

        public List<Column> GetTaskbarColumns() => _hxColsTaskbar;
        internal LiteMonitor.Core.ITrendSeriesReader HardwareTrendReader => _trendBuffer;
        public List<GroupLayoutInfo> GetMainGroups() => _groups;

        /// <summary>GPU 渲染在本机不可用（占位呈现态）。供渲染路线状态行取数。</summary>
        public bool IsGpuThemeUnavailable =>
            _gpuUnavailableReason is not null
            || _gpuStartupRetrying
            || _gpuRoute?.Route == RenderingRoute.GpuUnavailable;

        /// <summary>GPU 启动延迟重试窗口进行中。供渲染路线状态行取数。</summary>
        public bool IsGpuStartRetryPending => _gpuStartRetryTimer?.Enabled == true;

        public bool IsGpuPresentationActive =>
            _gpuPresentation?.IsActive == true;

        public string? GpuFallbackCode => _gpuFallbackCode;
        public bool IsGpuLiveBackgroundActive => _gpuPresentation?.IsLiveCaptureStarted == true;
        public bool IsGpuLiveBackgroundRequested => _gpuRoute?.CaptureRequested == true;
        public string? GpuRuntimeFailure => _gpuPresentation?.LastErrorCode ?? _gpuFallbackCode;

        /// <summary>
        /// 【诊断】GPU 呈现链的真实状态（设置页「渲染路线」页展示）：
        /// 渲染适配器、是否覆盖窗口所在显示器、呈现帧数、捕获状态与原因码。
        /// </summary>
        public string GpuPresentationDiagnosticText() =>
            _gpuPresentation?.PresentationDiagnosticText()
            ?? "GPU 宿主未创建（当前未走 GPU 路线）。";

        /// <summary>
        /// 【呈现停滞自愈】GPU 路由正确、宿主已激活，但**呈现帧数长时间不增长**
        /// （用户看不到玻璃画面）⇒ 重建宿主。
        /// <para>★ 触发条件（全部满足才动手，避免误伤正常场景）：
        /// 路由为 GPU 且宿主 IsActive；窗口可见且未最小化；宿主未挂起；
        /// 已呈现帧数连续 2.5 秒没有增长；预算未耗尽；不在冷却期内。</para>
        /// <para>★ 窗口不可见 / 最小化 / 宿主挂起时**不判定为停滞** ——
        /// 这些状态下呈现本就会停（省电模式、后台运行）。</para>
        /// </summary>
        private void RecoverStalledGpuPresentation()
        {
            try
            {
                if (_disposed || _form.IsDisposed) return;
                if (_gpuRoute?.GpuPresentationRequested != true || _gpuPresentation is null) return;

                // ★ 以下三种状态下呈现本来就不出帧（宿主未激活 / 挂起 / 窗口不可见或
                //   最小化），不能算作"停滞证据"：必须把基线推进到当前时刻再退出。
                //   否则退出期间的时长会全部累积，回到前台后的第一个 tick 必然命中
                //   「帧数没变 + 间隔超过 2.5 秒」而白拆一次宿主（长最小化还原必现，
                //   还会烧掉自愈预算）。
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (!_gpuPresentation.IsActive ||
                    _gpuPresentation.IsSuspended ||
                    _gpuPresentation.IsIdleSleeping ||
                    !_form.Visible ||
                    _form.WindowState == FormWindowState.Minimized)
                {
                    _lastPresentedFrameCount = _gpuPresentation.PresentedFrameCount;
                    _lastPresentProgressUtc = now;
                    return;
                }

                if (!_transition.CanStartGpuPresentation) return;

                int frames = _gpuPresentation.PresentedFrameCount;
                if (frames != _lastPresentedFrameCount)
                {
                    _lastPresentedFrameCount = frames;
                    _lastPresentProgressUtc = now;
                    return;
                }

                if (now - _lastPresentProgressUtc < TimeSpan.FromSeconds(2.5)) return;
                if (_presentStallRecoveryBudget <= 0) return;
                if (now < _presentStallCooldownUntil) return;

                _presentStallRecoveryBudget--;
                _presentStallCooldownUntil = now + TimeSpan.FromSeconds(3);
                _lastPresentProgressUtc = now;
                _lastPresentedFrameCount = 0;

                RebuildGpuPresentationHost();
            }
            catch (Exception)
            {
                // 自愈失败不应让主流程崩掉；真正的失败仍由宿主的失败上报走正常降级路径。
            }
        }

        /// <summary>
        /// 【排障日志】把 GPU 呈现链的关键状态追加到
        /// <c>%LOCALAPPDATA%\LiteMonitor++\gpu-diagnostics.log</c>。
        /// <para>
        /// 仅在状态**变化**时写一行：玻璃"切不出来、拖到另一块屏就好"这类问题
        /// 只在特定机器上复现（本地多屏 × 实时背景全组合均正常），
        /// 有这份日志就不必让用户手工抄界面读数——复现后把该文件发回即可定位。
        /// </para>
        /// </summary>
        private void RecordGpuDiagnosticsIfChanged()
        {
            try
            {
                bool handleCreated = _form.IsHandleCreated;
                string route = _gpuRoute?.Route.ToString() ?? "none";
                bool capture = _gpuRoute?.CaptureRequested == true;
                string fallback = _gpuFallbackCode ?? "none";
                Point location = _form.Location;
                Size size = _form.Size;
                FormWindowState state = _form.WindowState;
                int displayGen = _gpuDisplayGeneration;

                if (_lastGpuDiagnosticSentinel.Screen != null
                    && _lastGpuDiagnosticSentinel.HandleCreated == handleCreated
                    && _lastGpuDiagnosticSentinel.Location == location
                    && _lastGpuDiagnosticSentinel.Size == size
                    && _lastGpuDiagnosticSentinel.State == state
                    && _lastGpuDiagnosticSentinel.DisplayGeneration == displayGen
                    && _lastGpuDiagnosticSentinel.Route == route
                    && _lastGpuDiagnosticSentinel.Capture == capture
                    && _lastGpuDiagnosticSentinel.Fallback == fallback)
                {
                    return;
                }

                string screen = "unknown";
                try
                {
                    if (handleCreated)
                    {
                        screen = Screen.FromControl(_form).DeviceName;
                    }
                }
                catch (Exception)
                {
                    // 取不到屏幕信息不影响日志本身。
                }

                // ★ 先用廉价哨兵比较：拼接诊断文本要跑 GpuPresentationDiagnosticText()
                //   （内部含 Diagnostics() 的数组拷贝/排序），每 tick 无条件构建属于
                //   纯浪费——状态字段没变时结果必然不变。
                var sentinel = (
                    Screen: (string?)screen,
                    Route: route,
                    Capture: capture,
                    Fallback: fallback,
                    Location: location,
                    Size: size,
                    State: state,
                    DisplayGeneration: displayGen,
                    HandleCreated: handleCreated);
                if (sentinel.Equals(_lastGpuDiagnosticSentinel))
                {
                    return;
                }
                _lastGpuDiagnosticSentinel = sentinel;

                string snapshot = string.Join(
                    " | ",
                    "screen=" + screen,
                    "loc=" + _form.Location.X + "," + _form.Location.Y,
                    "size=" + _form.Width + "x" + _form.Height,
                    "state=" + _form.WindowState,
                    "route=" + (_gpuRoute?.Route.ToString() ?? "none"),
                    "capture=" + (_gpuRoute?.CaptureRequested == true ? "on" : "off"),
                    "fallback=" + (_gpuFallbackCode ?? "none"),
                    "diag=" + GpuPresentationDiagnosticText().Replace("\r", " ").Replace("\n", " ; "));
                if (string.Equals(snapshot, _lastGpuDiagnosticSnapshot, StringComparison.Ordinal))
                {
                    return;
                }
                _lastGpuDiagnosticSnapshot = snapshot;

                string directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LiteMonitor++");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "gpu-diagnostics.log");
                // 体积控制：超过 512 KB 就重开一份，避免长期运行无限增长。
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                {
                    File.WriteAllText(path, string.Empty);
                }
                File.AppendAllText(
                    path,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {snapshot}{Environment.NewLine}");
            }
            catch (Exception)
            {
                // 排障日志写失败绝不能影响主流程。
            }
        }

        public UIController(Settings cfg, Form form)
        {
            _cfg = cfg;
            _form = form;
            _hardwareRuntime = ApplicationHardwareRuntime.Create(
                cfg,
                LiteMonitor.SystemServices.Pipe.HardwareHostMode.IsRequested());
            _hwClient = _hardwareRuntime.Client;
            _mon = _hardwareRuntime.LocalMonitor;
            // 应用层网关注册（组合根唯一注册点；全部消费方经网关取用，Instance 已降 internal）。
            HardwareGateway.Register(_hwClient, _mon, _hardwareRuntime.HostRequested);

            // 组合根接线——插件色、动态标签与配置兜底的全局查询收口到应用层 lambda
            // （MetricItem / MetricLabelResolver 自身不再引用 InfoService/Settings；ThemeEditor 预览项自动继承同款行为）。
            MetricItem.DefaultPluginColorResolver ??= k => InfoService.Instance.GetValue(k);
            MetricItem.DefaultPluginVisualResolver ??= k => LiteMonitor.Plugins.PluginVisualStateStore.Instance.GetState(k);
            MetricItem.DefaultConfigLookup ??= k => Settings.Load().MonitorItems.FirstOrDefault(x => x.Key == k);
            MetricLabelResolver.DefaultRuntimeLabelResolver ??= k => InfoService.Instance.GetValue(k);

            _layout = new UILayout(ThemeManager.Current);

            _timer = new System.Windows.Forms.Timer { Interval = ComputeUiRefreshIntervalMs(_cfg.RefreshMs) };
            _timer.Tick += (_, __) => Tick();
            _timer.Start();

            _transition = new RenderingTransitionCoordinator(WindowHandleGeneration.Instance);

            _captureCleanup = new CapturePolicyCleanupLedger(
                () => WindowHandleGeneration.Instance.Current,
                MainFormWinHelper.IsWindowAlive,
                RestoreCapturePolicyCore);

            ApplyTheme(_cfg.Skin);
        }

        public float GetCurrentDpiScale()
        {
            using (Graphics g = _form.CreateGraphics())
            {
                return g.DpiX / 96f;
            }
        }

        public void ApplyTheme(string name, bool retainData = false)
        {
            if (!_applyingTransientScenario)
            {
                _fullscreenEco.CancelPendingRestoreOnUserEdit();
            }

            var oldTheme = ThemeManager.Current;

            UIUtils.ClearFontCache();

            ThemeManager.Load(name);
            var t = ThemeManager.Current;

            float dpiScale = GetCurrentDpiScale();
            float userScale = (float)_cfg.UIScale;
            float finalScale = dpiScale * userScale;

            t.Scale(dpiScale, userScale);

            if (!_cfg.HorizontalMode)
            {
                t.Layout.Width = (int)(_cfg.PanelWidth * finalScale);
            }

            WebThemeColorPublisher.PublishFromTheme(t);
            TaskbarRenderer.ReloadStyle(_cfg);

            _layout = new UILayout(t);
            _hxLayout = null;
            _fontMetrics.AdvanceThemeGeneration();

            if (!retainData)
            {
                BuildMetrics();
                BuildHorizontalColumns();
            }
            else
            {
                if (_groups.Count == 0) BuildMetrics();
                if (_hxColsHorizontal.Count == 0) BuildHorizontalColumns();
            }

            // 预计算目标模式尺寸与横屏布局对象：
            // 1. 保证 IsLayoutHorizontal 立即准确，供 AppActions 切换居中判断；
            // 2. 保证 GPU 交换链按目标尺寸创建，避免冷启动或横竖切换后二次 Resize；
            // 3. 保证进入 GpuUnavailable 占位态时窗体有合理宽高而不塌陷。
            EnsureTargetClientSize(t);
            _layoutDirty = true;

            if (oldTheme != null && oldTheme != t)
            {
                oldTheme.DisposeFonts();
            }

            _form.BackColor = IsGpuPlaceholderActive
                ? GpuUnavailablePlaceholderBackground
                : ThemeManager.ParseColor(ThemeManager.Current.Color.Background);

            _timer.Interval = ComputeUiRefreshIntervalMs(_cfg.RefreshMs);

            ApplyGpuRenderingRoute(t);
            AppearanceChanged?.Invoke();
            if (!IsGpuPresentationActive)
            {
                _form.Invalidate();
            }
        }

        private LiteMonitor.Rendering.Gpu.Geometry.PanelFrameMetrics ComputeFrameMetrics(Theme t, Size panelSize)
        {
            MaterialRuntimeSettings? runtime = _gpuPresentation?.RuntimeSettings
                ?? (t.Rendering is not null && t.Rendering.IsGpuRequested
                    ? MaterialRuntimeSettings.Create(
                        t.Rendering,
                        t.Rendering.EffectiveLegacyMaterial() == ThemeRenderingConfig.LiquidGlassMaterial
                            ? MaterialKind.LiquidGlass
                            : MaterialKind.CyberPunk,
                        t)
                    : null);
            int marginPx = LiteMonitor.Rendering.Gpu.Geometry.PanelFrameMetrics.ResolveMarginPx(
                runtime,
                _form.DeviceDpi,
                useDirectComposition: MainForm.HasNoRedirectionBitmapStyle && !IsGpuPlaceholderActive);
            return LiteMonitor.Rendering.Gpu.Geometry.PanelFrameMetrics.Create(panelSize, marginPx);
        }

        private int ResolveHorizontalMaxPanelWidth(Theme t)
        {
            try
            {
                if (!_form.IsHandleCreated) return 0;
                Rectangle work = Screen.FromControl(_form).WorkingArea;
                if (work.Width <= 320) return 0;
                int marginPx = ComputeFrameMetrics(t, new Size(320, 64)).MarginPx;
                return Math.Max(320, work.Width - marginPx * 2 - 16);
            }
            catch
            {
                return 0;
            }
        }

        private void EnsureTargetClientSize(Theme t)
        {
            Size panelSize;
            if (_cfg.HorizontalMode)
            {
                _hxLayout ??= CreateHorizontalLayout(t);
                int maxW = ResolveHorizontalMaxPanelWidth(t);
                int h = Math.Max(_hxLayout.Build(_hxColsHorizontal, taskbarHeight: 32, maxPanelWidth: maxW), _hxLayout.MinPanelHeight);
                panelSize = new Size(Math.Max(_hxLayout.PanelWidth, 180), h);
            }
            else
            {
                _hxLayout = null;
                int h = Math.Max(_layout.Build(_groups, CurrentLayoutOptions()), MinEmptyPanelHeight(t));
                int w = Math.Max(t.Layout.Width, 160);
                panelSize = new Size(w, h);
            }

            var metrics = ComputeFrameMetrics(t, panelSize);
            MainForm.UpdateFrameMetrics(metrics, preserveVisibleLocation: _form.IsHandleCreated);
        }

        public void RebuildLayout()
        {
            BuildMetrics();
            BuildHorizontalColumns();
            _layoutDirty = true;
            if (IsGpuPresentationActive)
            {
                UpdateGpuScene();
            }
            else
            {
                EnsureTargetClientSize(ThemeManager.Current);
                _form.Invalidate();
                _form.Update();
            }
        }

        public void SetDragging(bool dragging) => _dragging = dragging;

        /// <summary>
        /// 【GPU T03 / 合同 §8.2 / §4 步 5】窗口句柄创建事件。
        /// <para>★ 判别位（合同 §8.1）：<paramref name="controlled"/> 为 <c>true</c> ⇒ 本次
        /// <c>HandleCreated</c> 来自**受控重建**（可走 GPU 重建路径）；
        /// 为 <c>false</c> ⇒ 来自**构造期首次创建**或**非受控创建**
        /// ⇒ <b>禁止</b>拉起 GPU（计划 §4.2 :147，既有设计必须保持）。</para>
        /// <para>★ 过渡期 GPU 启动次数必须为零（计划 §4.3 :172）：协调器的阶段守卫
        /// （合同 §8.4）保证重建过程中不会自动拉起 GPU。</para>
        /// </summary>
        public void NotifyGpuHandleChanged(bool controlled, long handleGeneration)
        {
            // 步 5：原生生命周期 + 代次推进（状态侧）。
            if (_disposed || !_transition.OnHandleCreated(controlled, handleGeneration))
            {
                // 重复或过期通知不得在稳定阶段重新创建宿主；关闭优先由协调器统一把关。
                return;
            }

            if (!controlled)
            {
                // 构造期首次创建 / 非受控创建 ⇒ **禁止**拉起 GPU（计划 §4.2 :147）。
                return;
            }

            if (!_transition.CanStartGpuPresentation)
            {
                // 合同 §8.4：只有 Phase == Stable 且 ExpectedRoute 要求 GPU 呈现 才允许拉起 GPU。
                return;
            }

            if (_gpuRoute?.GpuPresentationRequested != true)
            {
                return;
            }

            StopGpuPresentation();
            if (_gpuPresentation is not null) return;
            if (_form.IsHandleCreated && _gpuRoute?.GpuPresentationRequested == true)
            {
                // ★ 宿主会话代次 +1（合同 §2 维度 5 的 HostGeneration）。
                _transition.NextHostGeneration();
                _gpuPresentation = CreateGpuPresentationHost(
                    _gpuRoute.EffectiveMaterial,
                    _gpuRoute.CaptureRequested,
                    ThemeManager.Current.Rendering,
                    ThemeManager.Current);
                StartGpuPresentation();
            }
        }

        /// <summary>
        /// 【GPU T03 / 合同 §8.1 消费者】尝试消费一次受控重建判别位。
        /// <para>由 <c>MainForm</c> 的 <c>HandleCreated</c> 处理器调用。</para>
        /// </summary>
        internal bool TryConsumeControlledRecreate(out long requestId) =>
            _transition.TryConsumeControlledRecreate(out requestId);

        /// <summary>
        /// 【GPU T03 / 合同 §8.1 置位者】请求一次受控 HWND 重建。
        /// <para>必须由 <c>MainForm</c> 的内部受控重建薄入口在调用 <c>RecreateHandle()</c>
        /// **之前**调用。</para>
        /// </summary>
        internal long RequestControlledRecreate(string reason) =>
            _transition.RequestControlledRecreate(reason);

        /// <summary>【GPU T03 / 合同 §8.1 规则 ②】取消一次受控重建请求并归零。</summary>
        internal bool CancelControlledRecreate(long requestId) =>
            _transition.CancelControlledRecreate(requestId);

        /// <summary>
        /// 【GPU T03 / 合同 §4 全局约束 / U10】窗体进入关闭过程 ⇒ 关闭拥有最高优先级。
        /// </summary>
        private readonly LiteMonitor.UI.Helpers.FullscreenEcoCoordinator _fullscreenEco = new();
        private bool _suspendedByFullscreenOcclusion;
        private bool _applyingTransientScenario;

        private static bool IsOnBatteryPower()
        {
            try { return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline; }
            catch { return false; }
        }

        internal void NotifyFormClosing()
        {
            _fullscreenEco.RestoreTransientScenario(_cfg);
            _transition.NotifyFormClosing();
        }

        /// <summary>
        /// 确保 GPU 宿主存在并已启动（窗口可见后补建）。
        /// <para>
        /// 窗口句柄可能在 <c>MainForm.BindEvents()</c> 注册 <c>HandleCreated</c>
        /// 处理器**之前**就已经创建：主题应用里的 <c>GetCurrentDpiScale()</c> 会用
        /// <c>Control.CreateGraphics()</c> 强制创建句柄，而这个过程发生在
        /// <c>MainForm</c> 构造体内。等到真正显示窗口时句柄早已存在，
        /// <c>HandleCreated</c> 不再触发，<see cref="NotifyGpuHandleChanged"/>
        /// 于是永远不会被调用，GPU 宿主也就永远不会启动。
        /// </para>
        /// <para>
        /// 这里只在宿主**缺席**时创建，不触碰已经存在的会话，
        /// 因此不会产生多余的设备 / 捕获拆除重建。
        /// </para>
        /// </summary>
        public void EnsureGpuPresentationStarted()
        {
            if (_gpuRoute?.GpuPresentationRequested != true) return;
            if (_gpuPresentation is not null) return;
            if (!_form.IsHandleCreated) return;
            // ★ 宿主会话代次 +1（合同 §2 维度 5 的 HostGeneration）。
            _transition.NextHostGeneration();
            _gpuPresentation = CreateGpuPresentationHost(
                _gpuRoute.EffectiveMaterial,
                _gpuRoute.CaptureRequested,
                ThemeManager.Current.Rendering,
                ThemeManager.Current);
            StartGpuPresentation();
        }

        public void NotifyGpuVisibility(bool visible)
        {
            if (_gpuPresentation is null)
            {
                return;
            }

            if (visible)
            {
                _gpuPresentation.Resume();
                _gpuPresentation.NotifySizeChanged();
                UpdateGpuScene();
            }
            else
            {
                _gpuPresentation.Suspend();
            }
        }

        public void NotifyGpuSizeChanged()
        {
            if (_updatingGpuScene)
            {
                return;
            }

            _gpuPresentation?.NotifySizeChanged();
            UpdateGpuScene();
        }

        public bool IsDirectCompositionActive => _gpuPresentation?.IsDirectComposition == true;

        public void SetGpuWindowOpacity(float opacity) => _gpuPresentation?.SetWindowOpacity(opacity);

        public void NotifyGpuPanelRectChanged(Rectangle panelRectInClient) => _gpuPresentation?.SetPanelRect(panelRectInClient);

        public void NotifyGpuWindowMoved() => _gpuPresentation?.NotifyWindowMoved();

        private string? _hoveredMetricKey;
        private string? _expandedMetricKey;
        private string? _previousExpandedBeforeClick;
        private long _lastClickToggleTickMs;

        private UILayoutOptions CurrentLayoutOptions() =>
            new(_cfg.PanelLayoutMode, _cfg.MetricCardStyle, _expandedMetricKey);

        private GroupHeaderPlacement? EffectiveHeaderPlacementOverride() =>
            !_cfg.HorizontalMode && string.Equals(_cfg.PanelLayoutMode, "BentoGrid", StringComparison.OrdinalIgnoreCase)
                ? GroupHeaderPlacement.Inside
                : null;

        private string? HitTestMetricKey(float clientX, float clientY, out bool hitExpandedChart)
        {
            hitExpandedChart = false;
            if (_cfg.HorizontalMode || _groups.Count == 0) return null;

            Point panelOrigin = MainForm.FrameMetrics.VisiblePanelInClient.Location;
            int px = (int)MathF.Round(clientX) - panelOrigin.X;
            int py = (int)MathF.Round(clientY) - panelOrigin.Y;
            var pt = new Point(px, py);

            foreach (GroupLayoutInfo group in _groups)
            {
                if (group.Items is null) continue;
                foreach (MetricItem item in group.Items)
                {
                    if (!item.ExpandedTrendRect.IsEmpty && item.ExpandedTrendRect.Contains(pt))
                    {
                        hitExpandedChart = true;
                        return item.Key;
                    }
                    if (!item.Bounds.IsEmpty && item.Bounds.Contains(pt))
                    {
                        return item.Key;
                    }
                }
            }

            return null;
        }

        public void NotifyGpuPointer(float xPx, float yPx, bool hovered)
        {
            _gpuPresentation?.UpdatePointer(xPx, yPx, hovered);

            string? nextHover = hovered && !_dragging && !_cfg.HorizontalMode
                ? HitTestMetricKey(xPx, yPx, out _)
                : null;
            if (!string.Equals(nextHover, _hoveredMetricKey, StringComparison.OrdinalIgnoreCase))
            {
                _hoveredMetricKey = nextHover;
                if (_gpuPresentation is { IsActive: true } && !_disposed)
                {
                    UpdateGpuScene();
                }
            }
        }

        public bool HandlePanelClick(int clientX, int clientY)
        {
            if (_cfg.HorizontalMode || _disposed) return false;
            string? hitKey = HitTestMetricKey(clientX, clientY, out bool hitExpandedChart);
            if (string.IsNullOrEmpty(hitKey)) return false;

            _previousExpandedBeforeClick = _expandedMetricKey;
            _lastClickToggleTickMs = Environment.TickCount64;
            if (hitExpandedChart || string.Equals(_expandedMetricKey, hitKey, StringComparison.OrdinalIgnoreCase))
            {
                _expandedMetricKey = null;
            }
            else
            {
                _expandedMetricKey = hitKey;
            }

            _layoutDirty = true;
            if (_gpuPresentation is { IsActive: true })
            {
                UpdateGpuScene();
            }
            return true;
        }

        public void CancelClickExpansionOnDoubleClick()
        {
            if (_lastClickToggleTickMs == 0) return;
            long elapsed = Environment.TickCount64 - _lastClickToggleTickMs;
            _lastClickToggleTickMs = 0;
            if (elapsed <= 600 && !string.Equals(_expandedMetricKey, _previousExpandedBeforeClick, StringComparison.OrdinalIgnoreCase))
            {
                _expandedMetricKey = _previousExpandedBeforeClick;
                _layoutDirty = true;
                if (_gpuPresentation is { IsActive: true } && !_disposed)
                {
                    UpdateGpuScene();
                }
            }
        }

        public void NotifyWallpaperChanged() => _gpuPresentation?.NotifyWallpaperChanged();

        public void NotifyHdrMetadataChanged() => _gpuPresentation?.NotifyHdrMetadataChanged();

        public void NotifyPowerStatusChanged()
        {
            if (_gpuPresentation is null) return;
            _gpuPresentation.UpdatePowerContext(
                _fullscreenEco.ResolveEffectivePowerMode(_cfg),
                IsOnBatteryPower());
        }

        public void NotifyUserEditedConfiguration()
        {
            if (!_applyingTransientScenario)
            {
                _fullscreenEco.CancelPendingRestoreOnUserEdit();
            }
            NotifyPowerStatusChanged();
        }

        public void NotifyGpuDisplayChanged()
        {
            _gpuDisplayGeneration++;
            _gpuPresentation?.NotifyWallpaperChanged();
            _gpuPresentation?.NotifyHdrMetadataChanged();
            _gpuPresentation?.NotifyOutputChanged(force: true);
            NotifyGpuSizeChanged();
        }

        /// <summary>
        /// 【GPU T03 / 合同 §6.2 / INV-1、INV-6】创建 GPU 呈现宿主并**立刻**接上清理责任移交出口。
        /// <para>★ 订阅必须**早于**任何 <c>Dispose()</c>（<see cref="StopGpuPresentation"/> 会 Dispose 宿主）：
        /// 宿主在停止时若 affinity 恢复失败，会把一条 <see cref="WindowCapturePolicyCleanup"/>
        /// **移交**给本控制器 ⇒ 由 ledger 独立持有（合同 §6.2 的所有权形状）。</para>
        /// <para>★ INV-6：新代次取得 WDA 所有权前，宿主会回调
        /// <see cref="CapturePolicyCleanupLedger.HasPendingForGeneration"/> 查询"同一代次是否仍有未完成清理"
        /// ⇒ 有 ⇒ 拒绝叠加新的 affinity 所有者。</para>
        /// <para>★ 三个创建点（<c>NotifyGpuHandleChanged</c> / <c>EnsureGpuPresentationStarted</c> /
        /// <c>ApplyGpuRenderingRoute</c>）统一走本工厂 ⇒ 订阅**不可能**被漏掉。</para>
        /// </summary>
        private GpuPresentationHostController CreateGpuPresentationHost(
            MaterialKind material,
            bool captureRequested,
            ThemeRenderingConfig? rendering,
            Theme theme)
        {
            LiteMonitor.Rendering.Gpu.Surface.SurfaceTargetKind targetKind =
                MainForm.HasNoRedirectionBitmapStyle
                    ? LiteMonitor.Rendering.Gpu.Surface.SurfaceTargetKind.DirectComposition
                    : LiteMonitor.Rendering.Gpu.Surface.SurfaceTargetKind.HwndSwapChain;

            GpuPresentationHostController host = new(
                _form,
                material,
                captureRequested,
                _cfg.HorizontalMode,
                rendering,
                (float)_cfg.UIScale,
                theme: theme,
                powerMode: _fullscreenEco.ResolveEffectivePowerMode(_cfg),
                onBattery: IsOnBatteryPower(),
                surfaceKind: targetKind);

            host.SetWindowOpacity((float)MainForm.WindowOpacity);
            host.SetPanelRect(MainForm.FrameMetrics.VisiblePanelInClient);

            // ★ 清理责任移交出口（合同 §6.2）—— 订阅早于任何 Dispose。
            host.CapturePolicyCleanupRequired += OnGpuCapturePolicyCleanupRequired;
            // ★★【R02】故障通知出口 —— 订阅早于任何 Dispose。
            //   ★ 回调**只允许**记录 / 入队：它可能在 GPU 帧绘制栈内触发。
            host.PresentationFailed += OnGpuPresentationFailed;
            // ★ INV-6 探针：同一代次仍有未完成清理 ⇒ 拒绝叠加新的 affinity 所有者。
            host.CapturePolicyCleanupPendingProbe = _captureCleanup.HasPendingForGeneration;
            // ★【LM-074】闸门**原因**探针：可区分"还在按合同 §6.4 重试"
            //   与"已经耗尽但**从未恢复**"（后者会让 HWND 残留 WDA 排除）。
            host.CapturePolicyCleanupBlockingProbe = _captureCleanup.GetBlockingReasonForGeneration;
            return host;
        }

        /// <summary>
        /// 【GPU T03 / 合同 §6.2】宿主的清理责任移交回调：把记录收进 **ledger**
        /// （未完成 affinity 清理责任的独立持有者）。
        /// <para>★ 清理责任**永不**通过宿主引用表达（合同 §6.2 INV-1）。</para>
        /// </summary>
        private void OnGpuCapturePolicyCleanupRequired(WindowCapturePolicyCleanup cleanup)
        {
            bool registered = _captureCleanup.Add(cleanup);
            _transition.RecordCleanupState(
                _captureCleanup.State,
                _captureCleanup.CleanupErrorCode);

            // ★【LM-074】移交被拒（INV-4：同代次已有非终态责任）⇒ **不得静默丢弃**。
            //   被拒的那条往往正是"误采残留 0x11 为原值"的记录 ⇒ 必须留下可观测诊断。
            if (!registered)
            {
                _transition.RecordCleanupWarning(_captureCleanup.RegistrationRejectedCode);
            }
        }

        // ================================================================
        // 【R02 / 合同 §4.4 / U11】GPU 故障 → legacy 转换的统一调度
        // ================================================================

        /// <summary>
        /// 【R02】宿主的故障通知回调。
        /// <para>★ <b>本方法不做任何窗口操作</b> —— 它可能在 <b>GPU 帧绘制栈内</b>被调用
        /// （计划 §4.3 :169 禁止在那里递归执行 legacy 转换）
        /// ⇒ 这里只把故障交给统一调度入口入队，真正的转换由 UI 安全点执行。</para>
        /// </summary>
        private void OnGpuPresentationFailed(GpuFailureReport report)
        {
            ScheduleGpuFailureFallback(report);
        }

        /// <summary>
        /// 【R02 / 合同 §4.4 / U11】GPU 故障 → legacy 转换的<b>统一调度入口</b>。
        /// <para>★ "启动失败""首帧失败""运行故障恢复耗尽"三条路径全部经由本方法入队，
        /// 再由 <see cref="PumpGpuFailureFallback"/>（UI 安全点）执行 ——
        /// 与"用户手动关闭 GPU"路径<b>共用</b>同一个 legacy 转换入口
        /// （<see cref="RunGpuToLegacyTransition"/>）。</para>
        /// <para>★ <b>保留失败原因</b>：呈现根因写入协调器的 <c>FailureCode</c>，
        /// 不得退化成"普通 fallback code"（合同 §5.3 规则 2 / U11）。</para>
        /// <para>★ <b>本方法不做任何窗口操作</b>（只记录 + 入队）。</para>
        /// </summary>
        internal void ScheduleGpuFailureFallback(GpuFailureReport report)
        {
            if (report is null) return;

            // 关闭拥有最高优先级（合同 §4 全局约束 / U10）：关闭过程中不得再启动一次切换。
            if (_disposed || _form.IsDisposed) return;
            if (_transition.IsClosing) return;

            // ★ 保留失败原因（先到先得 ⇒ 最早的根因不被后来的诊断顶替）。
            _transition.RecordPresentationRootCause(report.FailureCode);
            if (!string.IsNullOrEmpty(report.FailureCode))
            {
                _gpuFallbackCode = report.FailureCode;
            }

            // ★【合同 §4 步 4 / 计划 §4.1 :123-126】把**本代次**的 HWND 呈现历史写进协调器 ——
            //   "是否需要受控重建 HWND"的唯一依据（与手动关闭路径共用同一判据）。
            _transition.RecordBindingState(report.BindingState);

            // ★ 运行故障**不**立刻回退：宿主仍保留既有的一次自动恢复
            //   （计划 §4.4 :186 "最终失败才进入完整 legacy 切换"）。
            //   只有"恢复也失败"（恢复预算耗尽）才落到 legacy 转换。
            if (report.Stage == GpuFailureStage.Runtime) return;

            // ★★ 启动 / 首帧失败 ⇒ 先给一次**延迟**重试的机会 ★★
            //   切主题时旧 D3D 设备尚未释放干净 ⇒ 瞬态失败（DEVICE_REMOVED 等）；
            //   延迟几百毫秒再试一次通常就成功了，用户不必手动把窗口挪到另一块屏。
            //   预算用掉后仍失败 ⇒ 落到下面的正常降级路径（根因码保持不变）。
            if (report.Stage is GpuFailureStage.Startup or GpuFailureStage.FirstFrame
                    or GpuFailureStage.RecoveryExhausted &&
                TryScheduleGpuStartRetry())
            {
                return;
            }

            _gpuFailureFallback.Request(report);
        }

        /// <summary>
        /// 安排一次**延迟**的 GPU 启动重试。
        /// <para>★ 返回 <c>true</c> = 已安排（本次失败先不回退）；<c>false</c> = 预算用完 / 不可安排。</para>
        /// </summary>
        private bool TryScheduleGpuStartRetry()
        {
            if (_disposed || _form.IsDisposed) return false;
            if (_gpuStartRetryBudget <= 0) return false;
            if (_gpuStartRetryTimer is not null && _gpuStartRetryTimer.Enabled) return false;

            _gpuStartRetryBudget--;
            _gpuStartupRetrying = true;
            _gpuStartRetryTimer ??= new System.Windows.Forms.Timer { Interval = 400 };
            _gpuStartRetryTimer.Tick -= OnGpuStartRetryTick;
            _gpuStartRetryTimer.Tick += OnGpuStartRetryTick;
            _gpuStartRetryTimer.Start();
            return true;
        }

        /// <summary>
        /// 延迟重试到期：重建 GPU 宿主并再启动一次。
        /// <para>★ 失败时 <see cref="StartGpuPresentation"/> 会再次上报故障
        /// ⇒ 走正常降级路径（此时预算已用完 ⇒ 不会再排队重试）。</para>
        /// </summary>
        private void OnGpuStartRetryTick(object? sender, EventArgs e)
        {
            _gpuStartRetryTimer?.Stop();
            _gpuStartupRetrying = false;
            if (_disposed || _form.IsDisposed) return;
            if (_gpuRoute?.GpuPresentationRequested != true) return;

            // 旧宿主已不可用 ⇒ 重新走一遍"停止 → 建宿主 → 启动"。
            // 此时上一台设备的释放通常已经完成，不再撞瞬态错误。
            // ★ 这里刻意**内联**三步（不抽成共用方法）：
            //   护栏测试 GpuStartRetryGateTests.护栏_延迟重试到期必须重建宿主而不是复用失败的宿主
            //   会用 IL 校验本方法内直接出现 Stop/Create/Start 三个调用 ⇒ 抽走会被判失败。
            //   呈现停滞自愈走 RebuildGpuPresentationHost（同一语义，另一条触发路径）。
            StopGpuPresentation();
            _transition.NextHostGeneration();
            _gpuPresentation = CreateGpuPresentationHost(
                _gpuRoute.EffectiveMaterial,
                _gpuRoute.CaptureRequested,
                ThemeManager.Current.Rendering,
                ThemeManager.Current);
            if (StartGpuPresentation())
            {
                _transition.PublishStable(_gpuRoute.Route);
                UpdateGpuScene();
            }
        }

        /// <summary>
        /// 重建 GPU 宿主并重新启动（"停止 → 新代次 → 建宿主 → 启动"）。
        /// <para>★ 两处复用：启动失败的**延迟重试**（fix3）与
        /// **呈现停滞自愈**（本方法被 <see cref="RecoverStalledGpuPresentation"/> 调用）。</para>
        /// <returns><c>true</c> = 重建并启动成功。</returns>
        private bool RebuildGpuPresentationHost()
        {
            if (_disposed || _form.IsDisposed) return false;
            RenderingRouteDecision? route = _gpuRoute;
            if (route is null || !route.GpuPresentationRequested) return false;

            StopGpuPresentation();
            _transition.NextHostGeneration();
            _gpuPresentation = CreateGpuPresentationHost(
                route.EffectiveMaterial,
                route.CaptureRequested,
                ThemeManager.Current.Rendering,
                ThemeManager.Current);
            if (StartGpuPresentation())
            {
                _transition.PublishStable(route.Route);
                UpdateGpuScene();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 【R02 / 合同 §4 全局约束】UI 安全点：执行排队的 legacy 转换。
        /// <para>★ <b>只有 UI Tick 会调用本方法</b> ⇒ 转换一定发生在
        /// <c>OnPaint</c> / <c>WndProc</c> 销毁回调 / GPU 帧绘制栈<b>之外</b>
        /// （计划 §4.3 :169）。</para>
        /// <para>★ 返回 <c>true</c> = 本次执行了一次转换。</para>
        /// </summary>
        private bool PumpGpuFailureFallback()
        {
            if (!_gpuFailureFallback.HasPending) return false;

            // 关闭优先：关闭过程中不得重建 HWND、不得恢复 affinity（合同 §4 全局约束 / U10）。
            if (_disposed || _form.IsDisposed || _transition.IsClosing)
            {
                _gpuFailureFallback.Clear();
                return false;
            }

            // 已有一次转换在跑 ⇒ 留给下一次 Tick（重入保护）。
            if (_inGpuTransition) return false;

            // 禁止上下文（OnPaint / 销毁回调 / GPU 帧栈）与重入保护。
            if (!_gpuFailureFallback.IsExecutionAllowed) return false;

            if (!_gpuFailureFallback.TryDequeue(out GpuFailureReport report)) return false;

            _gpuFailureFallback.BeginExecution();
            try
            {
                RunGpuFailureFallbackTransition(report);
            }
            finally
            {
                _gpuFailureFallback.EndExecution();
            }

            return true;
        }

        /// <summary>
        /// 【R02】执行一次"GPU 故障 → legacy"转换。
        /// <para>★ 与"用户手动关闭 GPU"路径<b>共用</b> <see cref="RunGpuToLegacyTransition"/>
        /// （合同 §4 步 2–9：受控 HWND 重建 + 布局/DPI 恢复 + 窗口状态恢复 + 一次有效重绘 + 发布稳定）。</para>
        /// <para>★ 是否需要受控重建 HWND，由**本代次的呈现历史**决定
        /// （计划 §4.1 :123-126，见 <see cref="RequiresControlledRecreate"/>）。</para>
        /// </summary>
        private void RunGpuFailureFallbackTransition(GpuFailureReport report)
        {
            if (!_transition.TryBeginFailureFallback(
                    report.FailureCode,
                    RenderingTransitionTrigger.RuntimeFailure))
            {
                return;
            }

            RenderingRouteDecision decision = new(
                RenderingRoute.GpuUnavailable,
                RenderBackendKind.None,
                MaterialKind.None,
                CaptureRequested: false,
                FallbackCode: report.FailureCode,
                Errors: []);

            RunGpuToUnavailableTransition(decision, ThemeManager.Current);
        }

        /// <summary>
        /// 停止 GPU 呈现宿主。
        /// <para>★【合同 §6.2 / INV-1、INV-2】清理责任**不再**通过宿主引用表达 ——
        /// 停止之后 <c>_gpuPresentation</c> **无条件**是 <c>null</c>；未完成的 affinity 恢复责任
        /// 由 ledger 独立持有（合同 §6.2 的所有权形状）。</para>
        /// <para>★ 移交出口已接入：宿主释放会话时会把未完成的清理责任移交给 ledger
        /// （<c>CapturePolicyCleanupRequired</c> 事件 + <c>LastCapturePolicyCleanup</c> 兜底）。
        /// ★【LM-093】双路并存**安全**：两条路径登记的是<b>同一实例</b>
        /// ⇒ <see cref="CapturePolicyCleanupLedger.Add"/> 对<b>同一实例</b>幂等
        /// （返回"已在册"、不新增条目、<b>不</b>产生"登记被拒"诊断）；
        /// 只有<b>不同</b>条目撞同代次才被 INV-4 拒绝并留痕。</para>
        /// </summary>
        public void StopGpuPresentation()
        {
            GpuPresentationHostController? host = _gpuPresentation;
            if (host is null) return;

            try
            {
                host.Dispose();
            }
            finally
            {
                try
                {
                    // ★ 兜底：事件可能因订阅者异常而未送达 ⇒ 这里再取一次宿主记录的最后一次移交。
                    WindowCapturePolicyCleanup? handedOff = host.LastCapturePolicyCleanup;
                    if (handedOff is not null)
                    {
                        // ★【LM-074】移交被拒（INV-4）⇒ 留痕，不得静默丢弃。
                        bool registered = _captureCleanup.Add(handedOff);
                        if (!registered)
                        {
                            _transition.RecordCleanupWarning(
                                _captureCleanup.RegistrationRejectedCode);
                        }
                    }
                }
                finally
                {
                    // ★ 合同 §6.2 INV-2：无条件置 null —— 清理责任在 ledger，不在宿主引用上。
                    //   ★【LM-063 · 主审补修】放在**最内层 finally** ⇒ 即便上面的登记抛异常，
                    //   宿主引用也**一定**被释放（"释放引用"是 INV-2 的核心保证，不允许被旁路）。
                    _gpuPresentation = null;
                }
            }

            _transition.RecordCleanupState(
                _captureCleanup.State,
                _captureCleanup.CleanupErrorCode);
        }

        /// <summary>
        /// 【合同 §6.4 / §4.5 :198】把**原始** affinity 精确写回旧 HWND。
        /// <para>★ 恢复的是原始策略，**不能固定写成 <c>WDA_NONE</c></c>。</para>
        /// <para>★ 调用前提（合同 §7.4）：该 HWND 的代次必须**等于**当前代次 ——
        /// 由 ledger 在判定之后才调用本方法。</para>
        /// </summary>
        private CapturePolicyRestoreResult RestoreCapturePolicyCore(WindowCapturePolicyCleanup cleanup)
        {
            if (!cleanup.AffinityChangedBySession)
            {
                // 本程序没有改过 affinity ⇒ 无需恢复。
                return new CapturePolicyRestoreResult(true, null, null);
            }

            bool ok = MainFormWinHelper.RestoreDisplayAffinity(
                cleanup.WindowHandle,
                cleanup.OriginalAffinity);
            if (ok)
            {
                return new CapturePolicyRestoreResult(true, null, null);
            }

            return new CapturePolicyRestoreResult(
                false,
                CapturePolicyCleanupLedger.RestoreFailedErrorCode,
                "SetWindowDisplayAffinity failed for the superseded handle.");
        }

        /// <summary>
        /// Allows one new native GPU attempt only after the user explicitly
        /// applies settings. An unclean previous process otherwise remains in
        /// the conservative GDI+ route.
        /// </summary>
        public bool AllowGpuStartupRetryAfterExplicitSettingsApply()
        {
            // ★【合同 §6.4 / §8.4 条件 3 / U11】用户**显式**重试 ⇒ 清除"恢复预算已耗尽"标记，
            //   此后普通 Tick 才允许再次尝试启动 GPU。
            _transition.ClearGpuRecoveryExhausted();

            // 显式重试 ⇒ 清除能力负缓存：本轮重新探测（驱动恢复/换显示器后可能可用）。
            LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ClearCachedResult();

            return GpuStartupGuard.Shared.AllowExplicitManualRetry(
                out _,
                out _);
        }

        /// <summary>
        /// ★【F12】横排布局的**唯一**构造入口。
        /// <para>★ 过去有两处 <c>new HorizontalLayout(...)</c>（legacy 绘制路径与 GPU 场景路径），
        ///   参数不一致：legacy 侧不传 <c>Settings</c>（于是布局去读磁盘上的 settings.json）
        ///   也不传测量控件（于是按 96 DPI 基线算行高）；GPU 侧两者都传。
        ///   由于两处都用 <c>??=</c>，**谁先跑到谁说了算** ⇒ 同一套主题下
        ///   行高 / 列间距会随"GPU 路线还是 legacy 路线"而变，且 legacy 路线在
        ///   150%/200% DPI 下按 96 DPI 算行高 ⇒ 文字被裁切。</para>
        /// <para>★ 现在统一走这里：同一份 <c>_cfg</c>、同一个测量控件、同一份度量缓存
        ///   ⇒ 行高只取决于"有效字体 + 设备 DPI + 主题代次"，与代码路径无关。</para>
        /// </summary>
        private HorizontalLayout CreateHorizontalLayout(Theme theme)
        {
            int panelWidth = MainForm.FrameMetrics.PanelSize.Width > 0
                ? MainForm.FrameMetrics.PanelSize.Width
                : Math.Max(theme.Layout.Width, 160);
            return new HorizontalLayout(
                theme,
                panelWidth,
                LayoutMode.Horizontal,
                _cfg,
                _form,
                new ControlDisplayDpiSource(_form),
                _fontMetrics);
        }

        public void Render(Graphics g)
        {
            if (IsGpuPresentationActive)
            {
                return;
            }

            if (IsGpuPlaceholderActive)
            {
                DrawGpuUnavailablePlaceholder(g);
                return;
            }

            g.Clear(_form.BackColor);
        }

        private static Font? _placeholderTitleFont;
        private static Font? _placeholderTextFont;

        private static string PlaceholderText(string key, string fallback)
        {
            string text = LanguageManager.T(key);
            return string.IsNullOrEmpty(text) ? fallback : text;
        }

        /// <summary>
        /// GPU 渲染不可用时的固定中性占位面板：中性底色 + 居中标题 + 原因码 + 指引。
        /// 兼容低矮横屏窗口尺寸，自动收敛排版行距避免截断。
        /// </summary>
        private void DrawGpuUnavailablePlaceholder(Graphics g)
        {
            Rectangle bounds = _form.ClientRectangle;
            g.Clear(GpuUnavailablePlaceholderBackground);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;

            _placeholderTitleFont ??= new Font(SystemFonts.DialogFont, FontStyle.Bold);
            _placeholderTextFont ??= new Font(SystemFonts.DialogFont, FontStyle.Regular);

            using var titleBrush = new SolidBrush(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultAccent));
            using var textBrush = new SolidBrush(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultText));
            using var mutedBrush = new SolidBrush(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultMutedText));

            using var center = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter
            };

            string title = PlaceholderText("Menu.GpuThemePlaceholder.Title", "该主题需要 GPU 渲染");
            string reason = PlaceholderReasonCode;
            string reasonLine = PlaceholderText("Menu.GpuThemePlaceholder.Unavailable", "本机不可用") + $" [{reason}]";

            // 矮条横屏下紧凑单/双行展示，避免文字溢出负坐标或截断
            if (bounds.Height < 96)
            {
                if (bounds.Height < 48)
                {
                    var compactRect = new RectangleF(8, 2, bounds.Width - 16, Math.Max(16, bounds.Height - 4));
                    g.DrawString($"{title} · {reasonLine}", _placeholderTextFont, textBrush, compactRect, center);
                }
                else
                {
                    float half = bounds.Height / 2f;
                    g.DrawString(title, _placeholderTitleFont, titleBrush, new RectangleF(8, 2, bounds.Width - 16, half - 2), center);
                    g.DrawString(reasonLine, _placeholderTextFont, textBrush, new RectangleF(8, half, bounds.Width - 16, half - 2), center);
                }
                return;
            }

            float titleTop = Math.Max(8f, bounds.Height * 0.30f);
            var titleRect = new RectangleF(8, titleTop, bounds.Width - 16, 26);
            g.DrawString(title, _placeholderTitleFont, titleBrush, titleRect, center);

            var reasonRect = new RectangleF(8, titleRect.Bottom + 4, bounds.Width - 16, 18);
            g.DrawString(reasonLine, _placeholderTextFont, textBrush, reasonRect, center);

            string guidance = reason.StartsWith("safe_mode", StringComparison.Ordinal)
                ? PlaceholderText(
                    "Menu.GpuThemePlaceholder.Guidance",
                    "当前处于安全模式，已禁用 GPU 渲染；退出安全模式可恢复主面板，任务栏监控仍可正常使用")
                : PlaceholderText(
                    "Menu.GpuThemePlaceholder.GuidanceDevice",
                    "主面板需要支持 DirectX 11 的显卡，可在 设置 → 渲染路线 查看诊断或使用任务栏监控");

            var guideRect = new RectangleF(12, reasonRect.Bottom + 6, bounds.Width - 24, Math.Max(28f, bounds.Height - reasonRect.Bottom - 12));
            g.DrawString(guidance, _placeholderTextFont, mutedBrush, guideRect, center);
        }

        private static int MinEmptyPanelHeight(Theme t) =>
            Math.Max(t.Layout.RowHeight + t.Layout.Padding * 2, 48);

        private bool _busy = false;
        private bool _disposed = false;

        /// <summary>
        /// 界面刷新间隔（毫秒）。
        ///
        /// ★ 这个值只决定"界面刷新多快"，与"硬件采集多快"是两件事：
        ///   硬件采集由 <see cref="HardwareMonitor"/> 的采样协调器限频（最高 1 次/秒）。
        ///   界面的取值、平滑、绘制仍然按这个频率跑，不能被改成每秒一次。
        /// </summary>
        public static int ComputeUiRefreshIntervalMs(int refreshMs) => Math.Max(80, refreshMs);

        private async void Tick()
        {
            if (_dragging || _busy) return;
            _busy = true;

            try
            {
                // ★【GPU T03 / 合同 §6.4 / §8.1 规则 ④】判别位超时兜底：
                //   请求后 5 秒内未被消费 ⇒ 归零并记 gpu_presentation_handle_recreate_not_observed。
                _transition.EnforceControlledRecreateTimeout();

                // ★【GPU T03 / 合同 §6.4】ledger 的退避重试驱动源 = 既有 UI Tick，
                //   且**仅当** Now >= NextAttemptAt 才尝试 ⇒ 天然满足"禁止每帧重试"。
                _captureCleanup.Pump(DateTimeOffset.UtcNow);
                if (_captureCleanup.State != CapturePolicyCleanupState.None)
                {
                    _transition.RecordCleanupState(
                        _captureCleanup.State,
                        _captureCleanup.CleanupErrorCode);
                }

                // ★★【R02 / 合同 §4.4 / U11】UI 安全点：执行排队的"GPU 故障 → legacy"转换。
                //   ★ 必须排在下面的 GPU 重启兜底**之前** —— 否则一次启动失败刚被排进队列，
                //   同一个 Tick 里的重启兜底就会先把 GPU 再拉起来，回退永远轮不到。
                //   ★ 本处是 UI 消息循环（Timer 回调）⇒ 不在 OnPaint / WndProc 销毁回调 /
                //     GPU 帧绘制栈内（计划 §4.3 :169）。
                PumpGpuFailureFallback();

                // ★【排障】GPU 呈现链状态**一变**就追加一行本地诊断日志
                //   （%LOCALAPPDATA%\LiteMonitor++\gpu-diagnostics.log）。
                //   玻璃"切不出来"这类问题只在特定机器上复现（本地多屏+实时背景全组合
                //   均正常），有这份日志就不必让用户手工抄界面读数。
                RecordGpuDiagnosticsIfChanged();

                // ★【自愈】"GPU 路线已激活但一帧都没呈现出来"的停滞恢复：
                //   用户症状 = 切主题时玻璃出不来，把窗口拖到另一块屏就正常了。
                //   本地多屏 × 实时背景全组合均正常 ⇒ 依赖特定机器的 DWM/驱动合成时序。
                //   停滞超时后重建宿主（与"拖屏"等效：迫使 DWM 重新合成表面）。
                RecoverStalledGpuPresentation();

                // ★★【GPU T03 / 合同 §8.4 / §4.4 / U11】Tick 兜底的**启动守卫** ★★
                //   启动条件 = Phase == Stable 且 ExpectedRoute 要求 GPU 呈现（GpuUnavailable
                //   占位态不得自动拉起 GPU），
                //   且没有未终结的 gpu_presentation_recovery_exhausted 记录。
                //   ★ 这**不改变** src/UI/UIController.cs:951 的期望路由口径（合同 D8 / §13 自检），
                //   只收紧**启动**条件。
                if (_transition.CanStartGpuPresentation &&
                    _gpuPresentation?.NeedsRestart == true &&
                    _form.IsHandleCreated)
                {
                    StartGpuPresentation();
                }

                PumpFullscreenEcoAutomation();

                // ★ 只请求"到期才采"的一次硬件采集（B2 起统一走 C1 契约入口，委托同一协调器，语义不变）：
                //   未到期时这里立即返回，不会创建任何硬件任务，
                //   但下面的取值 / 平滑 / 绘制仍然按界面频率执行。
                await _hwClient.RequestSamplingAsync();

                // ★ 关闭竞态：异步回调回来时窗体/控制器可能已经释放，
                //   此时不能再触碰界面对象，也不能触发重建。
                if (_disposed || _form.IsDisposed) return;

                // 只消费已发布快照，不触发采样；本 Tick 的 UI、历史、告警和趋势共享同一批次。
                LiteMonitor.Contracts.HardwareSnapshot snapshot;
                bool snapshotReadSucceeded = false;
                try
                {
                    snapshot = _hwClient.GetLatestSnapshot();
                    // ★ 快照不可变：引用相同时索引内容必然相同，复用可省下整份
                    //   Dictionary/HashSet 重建；会话与趋势仍走原路径（epoch 变化
                    //   清理与批次去重是它们自己的职责）。
                    if (!ReferenceEquals(_snapshotIndex.Snapshot, snapshot))
                    {
                        _snapshotIndex = HardwareSnapshotValueIndex.ForSnapshot(snapshot);
                    }
                    ApplySnapshotSession(snapshot);
                    _trendBuffer.Ingest(snapshot, DateTimeOffset.UtcNow);
                    snapshotReadSucceeded = true;
                }
                catch
                {
                    // 快照读取/趋势是旁路，不能让采集或绘制停摆；本 Tick 保留上一份索引。
                    snapshot = _snapshotIndex.Snapshot;
                    _snapshotHealth = LiteMonitor.Contracts.HardwareState.Unresponsive;
                }

                // ★★★ [多显卡] 实际显卡数少于配置数时 (例如拔掉了第二张卡),
                // 夹紧配置并重建监控项, 否则会留下一组永远没有数据的空白指标。 ★★★
                int actualGpuCount = _snapshotIndex.GpuCount;
                if (actualGpuCount > 0 && _cfg.MonitoredGpuCount > actualGpuCount)
                {
                    GpuItemSync.Ensure(_cfg, availableGpuCount: actualGpuCount);
                    RebuildLayout();
                }
                if (snapshotReadSucceeded &&
                    _hardwareRuntime.HostRequested &&
                    snapshot.SessionEpoch == _currentSessionEpoch)
                    QueueGpuMetadataRefresh();

                // ★★★ [按卡拆组] 就地刷新分组标题 ★★★
                //   面板的分组标题在 BuildMetrics() 里算好并缓存进 GroupLayoutInfo.Label,
                //   而 BuildMetrics() 在 UIController 构造时就跑完了 —— 那时硬件还没初始化完,
                //   GpuRegistry 里拿不到显卡简称, 标题只能是 "GPU.0" / "GPU.1"。
                //   硬件是异步初始化的, 如果不在这里刷新, 冷启动就永远看不到 "3080 Ti" 这种标题。
                //   标题只参与绘制 (画在 gr.Bounds 之上), 不参与布局计算 -> 只改 Label 即可。
                RefreshPerCardGroupTitles();

                // ★★★ [按卡拆组] 一次性清掉显卡项上被固化的旧式自动名 ★★★
                //   旧行为下自动标签是 "3080 Ti 温度", 会被旧版设置页固化成 UserLabel,
                //   而 UserLabel 优先级最高 -> 会把组标题的显卡型号重新顶回行标签上。
                MigrateLegacyGpuItemLabels();

                // ★★★ [硬件自检] 硬件层失败时提示一次用户 ★★★
                //   之前 LHM 打不开硬件树会被 catch 静默吞掉，用户只看到「指标全是 0」，
                //   既没有提示也没有日志。现在由 HardwareMonitor 暴露 LastHardwareError，
                //   这里统一转成托盘气泡提示（详情已写进 LiteMonitor++_HardwareError.log）。
                NotifyHardwareErrorOnce();

                if (snapshotReadSucceeded)
                {
                    _snapshotHealth = snapshot.Samples.Count == 0
                        ? HardwareGateway.ReadHealthState(_hwClient)
                        : LiteMonitor.Contracts.HardwareState.Ready;
                    HardwareHistoryLogger.RecordSnapshot(_cfg, _snapshotIndex);
                    CheckRuleAlerts(snapshot, _snapshotIndex);
                }

                // ① 更新竖屏 items（横屏主面板且未开启"任务栏悬浮显示全部"时不显示竖屏分组，跳过无用平滑）
                if (!_cfg.HorizontalMode || (_cfg.ShowTaskbar && _cfg.TaskbarHoverShowAll))
                {
                    foreach (var g in _groups)
                        foreach (var it in g.Items)
                        {
                            // [新增] Dashboard 实时更新
                            if (it.Key.StartsWith("DASH."))
                            {
                                string dashKey = !string.IsNullOrEmpty(it.BoundConfig?.CachedDashSubKey)
                                    ? it.BoundConfig.CachedDashSubKey
                                    : it.Key.Substring(5);
                                string val = InfoService.Instance.GetValue(dashKey);
                                it.TextValue = val;
                            }
                            else
                            {
                                UpdateHardwareMetric(it, smooth: true);
                            }
                        }
                }

                // ② 更新横版 / 任务栏 (清理了冗余代码)
                void UpdateCol(Column col)
                {
                    // ★ 运行期事实：调用处传的是 Column.Top / Column.Bottom，两者都是 MetricItem?，
                    //   而函数体第一行就有既存的 null 守卫 ⇒ 形参如实声明为可空，
                    //   这个守卫从"多余检查"变成真正的契约，行为不变。
                    void UpdateItem(MetricItem? it) 
                    {
                        if (it == null) return;
                        
                        // [新增] Dashboard 实时更新 (横版/任务栏)
                        if (it.Key.StartsWith("DASH."))
                        {
                             string dashKey = !string.IsNullOrEmpty(it.BoundConfig?.CachedDashSubKey)
                                 ? it.BoundConfig.CachedDashSubKey
                                 : it.Key.Substring(5);
                             string val = InfoService.Instance.GetValue(dashKey);
                             it.TextValue = val;
                        }
                        else 
                        {
                            UpdateHardwareMetric(it, smooth: true);
                        }
                    }
                    UpdateItem(col.Top);
                    UpdateItem(col.Bottom);
                }
                
                foreach (var col in _hxColsHorizontal) UpdateCol(col);
                foreach (var col in _hxColsTaskbar) UpdateCol(col);

                // 驱动 DashboardService 更新
                InfoService.Instance.Update();

                // [优化] 在数据更新后检查布局签名 (每秒一次)
                // 只有当充电状态等导致样本变化时，才标记 Dirty
                if (_cfg.HorizontalMode && _hxLayout != null)
                {
                    string currentLayoutSig = _hxLayout.GetLayoutSignature(_hxColsHorizontal);
                    if (currentLayoutSig != _lastLayoutSignature)
                    {
                        _lastLayoutSignature = currentLayoutSig;
                        _layoutDirty = true;
                    }
                }

                UpdateGpuScene();
                if (!(_gpuPresentation is { IsActive: true } && _gpuRoute?.GpuPresentationRequested == true))
                {
                    _form.Invalidate();
                }
            }
            finally
            {
                _busy = false;
            }
        }

        private void BuildMetrics()
        {
            _groups = new List<GroupLayoutInfo>();
            RefreshSnapshotIndex();

            var activeItems = _cfg.MonitorItems
                .Where(x => x.VisibleInPanel)
                // ★★★ 终极排序逻辑 ★★★
                // 1. 先按 Group 分组，解决 "分裂问题" (物理聚类)
                .GroupBy(x => x.UIGroup)
                // 2. 组间排序：使用组内最小的 SortIndex 决定组的位置 (保留用户的整体排序意图)
                .OrderBy(g => g.Min(x => x.SortIndex))
                // 3. 组内排序并展平：组内按 SortIndex 排列
                .SelectMany(g => g.OrderBy(x => x.SortIndex))
                .ToList();

            if (activeItems.Count == 0) return;

            string currentGroupKey = "";
            List<MetricItem> currentGroupList = new List<MetricItem>();

            foreach (var cfgItem in activeItems)
            {
                string groupKey = cfgItem.UIGroup;

                if (groupKey != currentGroupKey && currentGroupList.Count > 0)
                {
                    var gr = new GroupLayoutInfo(currentGroupKey, currentGroupList);
                    string gName = GroupTitleResolver.Resolve(_cfg, currentGroupKey);
                    gr.Label = gName;
                    _groups.Add(gr);
                    currentGroupList = new List<MetricItem>();
                }

                currentGroupKey = groupKey;

                // ★★★ [多显卡] 带序号的 Key ("GPU.0.Load") 要回退到基础 Key ("GPU.Load") ★★★
                // 否则语言包查不到时 LanguageManager 会回退成字面量 "GPU.0.Load"。
                string label = LanguageManager.T(UIUtils.Intern("Items." + GpuKey.ToBaseKey(cfgItem.Key)));
                var item = new MetricItem 
                { 
                    Key = cfgItem.Key, 
                    BoundConfig = cfgItem 
                };
                
                // [修复] 初始化默认 Label (作为 Fallback)
                // 如果 BoundConfig.UserLabel 有值，Getter 会优先返回它
                item.Label = label;

                string defShort = LanguageManager.T(UIUtils.Intern("Short." + GpuKey.ToBaseKey(cfgItem.Key)));
                item.ShortLabel = defShort;

                
                // ★★★ [新增] Dashboard 数据源绑定 ★★★
                if (cfgItem.Key.StartsWith("DASH."))
                {
                     string dashKey = !string.IsNullOrEmpty(cfgItem.CachedDashSubKey)
                         ? cfgItem.CachedDashSubKey
                         : cfgItem.Key.Substring(5); // DASH.HOST -> HOST
                     
                     // 直接从服务获取值，不再依赖 WidgetItem 对象
                     string val = InfoService.Instance.GetValue(dashKey);
                     item.TextValue = val;
                     item.Value = null; // Dashboard 项没有数值，只有文本
                }
                else
                {
                    InitMetricValue(item);
                }

                currentGroupList.Add(item);
            }

            if (currentGroupList.Count > 0)
            {
                var gr = new GroupLayoutInfo(currentGroupKey, currentGroupList);
                string gName = GroupTitleResolver.Resolve(_cfg, currentGroupKey);
                gr.Label = gName;
                _groups.Add(gr);
            }
        }

        private void RefreshSnapshotIndex()
        {
            try
            {
                LiteMonitor.Contracts.HardwareSnapshot snapshot = _hwClient.GetLatestSnapshot();
                if (!ReferenceEquals(_snapshotIndex.Snapshot, snapshot))
                {
                    _snapshotIndex = HardwareSnapshotValueIndex.ForSnapshot(snapshot);
                }
                ApplySnapshotSession(snapshot);
                _snapshotHealth = snapshot.Samples.Count == 0
                    ? HardwareGateway.ReadHealthState(_hwClient)
                    : LiteMonitor.Contracts.HardwareState.Ready;
            }
            catch
            {
                _snapshotHealth = LiteMonitor.Contracts.HardwareState.Unresponsive;
            }
        }

        private void ApplySnapshotSession(LiteMonitor.Contracts.HardwareSnapshot snapshot)
        {
            if (_hasSnapshotSession && snapshot.SessionEpoch == _currentSessionEpoch) return;

            _hasSnapshotSession = true;
            _currentSessionEpoch = snapshot.SessionEpoch;
            _lastGpuCatalogVersion = -1;
            _gpuLegacyLabelMigrated = false;
            if (_hardwareRuntime.HostRequested)
                GpuRegistry.Clear();
            _alertRuntime.Reset();
        }

        private void QueueGpuMetadataRefresh()
        {
            if (_gpuCatalogRefreshInFlight || !_hasSnapshotSession) return;

            LiteMonitor.Contracts.HardwareSnapshot snapshot = _snapshotIndex.Snapshot;
            if (snapshot.CatalogVersion == _lastGpuCatalogVersion) return;

            _gpuCatalogRefreshInFlight = true;
            _ = RefreshGpuMetadataAsync(snapshot.SessionEpoch);
        }

        private async Task RefreshGpuMetadataAsync(int expectedSessionEpoch)
        {
            try
            {
                LiteMonitor.Contracts.HardwareCatalog catalog = await _hwClient.GetCatalogAsync();
                if (_disposed || !_hasSnapshotSession || _currentSessionEpoch != expectedSessionEpoch) return;
                if (catalog.Version < 0)
                {
                    _lastGpuCatalogVersion = catalog.Version;
                    return;
                }

                var gpuInfo = new GpuInfo[GpuKey.MaxGpuCount];
                int index = 0;
                foreach (LiteMonitor.Contracts.HardwareCatalogEntry entry in catalog.Entries)
                {
                    if (index >= gpuInfo.Length) break;
                    if (entry.SensorType is not null ||
                        !entry.DeviceType.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    gpuInfo[index++] = new GpuInfo
                    {
                        ShortName = HardwareRules.GetShortGpuName(entry.Name),
                        FullName = entry.Name
                    };
                }

                GpuRegistry.ReplaceAll(index > 0 ? gpuInfo : null);
                if (index > 0)
                {
                    RefreshPerCardGroupTitles();
                    MigrateLegacyGpuItemLabels();
                    if (_cfg.HorizontalMode)
                    {
                        _layoutDirty = true;
                        UpdateGpuScene();
                    }
                }
                _form.Invalidate();

                _lastGpuCatalogVersion = catalog.Version;
            }
            catch
            {
                // Keep fallback GPU.{index} labels and retry on a later tick.
            }
            finally
            {
                _gpuCatalogRefreshInFlight = false;
            }
        }

        /// <summary>
        /// 就地刷新「按卡分组」的标题。
        ///
        /// 背景: 面板的分组标题在 BuildMetrics() 里算好并缓存到 GroupLayoutInfo.Label,
        ///   而 BuildMetrics() 在 UIController 构造时就跑完了 —— 那时硬件还没初始化完,
        ///   GpuRegistry 里拿不到显卡简称, 标题只能是 "GPU.0" / "GPU.1"。
        ///   硬件是异步初始化的, 如果不刷新, 冷启动就永远看不到 "3080 Ti" 这种标题。
        ///
        /// 只处理按卡分组: 其余分组的标题是静态的 (语言包 / 用户别名), 不会随时间变化。
        /// </summary>
        private void RefreshPerCardGroupTitles()
        {
            bool changed = false;
            foreach (var gr in _groups)
            {
                if (!GpuGroupPolicy.TryGetCardIndex(gr.GroupName, out _)) continue;
                string title = GroupTitleResolver.Resolve(_cfg, gr.GroupName);
                if (!string.Equals(gr.Label, title, StringComparison.Ordinal))
                {
                    gr.Label = title;
                    changed = true;
                }
            }
            if (changed) _form.Invalidate();
        }

        /// <summary>
        /// 硬件层初始化/重载失败时，用托盘气泡提示用户一次。
        /// [Fix] 之前这类故障被 catch 吞掉，Release 构建下连日志都没有，
        /// 用户只能看到「所有硬件指标都是 0」而完全不知道原因。
        /// 失败详情已经写进运行目录下的 LiteMonitor++_HardwareError.log。
        /// </summary>
        private void NotifyHardwareErrorOnce()
        {
            LiteMonitor.Contracts.HardwareHealth health = _hwClient.GetHealth();
            string? err = health.DiagnosticReason;
            if (string.IsNullOrWhiteSpace(err) &&
                health.State is LiteMonitor.Contracts.HardwareState.Degraded
                    or LiteMonitor.Contracts.HardwareState.Unresponsive
                    or LiteMonitor.Contracts.HardwareState.Stopped)
            {
                err = health.State.ToString();
            }

            // 硬件层已恢复正常（HardwareMonitor 在重建映射表成功后会清空 LastHardwareError）
            // -> 复位通知标记, 以便之后再次失败时能重新提示一次
            if (string.IsNullOrEmpty(err))
            {
                _hardwareErrorNotified = false;
                return;
            }

            if (_hardwareErrorNotified) return;

            _hardwareErrorNotified = true;
            try
            {
                string firstLine = err.Split('\n')[0].Trim();
                MainForm.ShowNotification(
                    "LiteMonitor++ 硬件监控初始化失败",
                    "硬件数据当前不可用，相关传感器会显示为空而不是伪造为 0。\r\n\r\n原因: " + firstLine,
                    ToolTipIcon.Error);
            }
            catch { }
        }

        /// <summary>
        /// 一次性迁移: 清掉显卡项上「被固化的旧式自动名」。
        ///
        /// 背景: 旧行为下显卡项的自动标签是 "&lt;显卡简称&gt; &lt;指标名&gt;" (如 "3080 Ti 温度"),
        ///   而旧版设置页在保存时把这个自动标签固化进了 UserLabel。
        ///   UserLabel 的优先级高于一切, 所以按卡拆组之后, 组标题虽然已经是 "3080 Ti",
        ///   行标签却还是 "3080 Ti 温度" —— 正是本功能要消灭的重复。
        ///
        /// 只清掉**与旧式自动名完全一致**的 UserLabel, 用户自己起的名字一律保留。
        /// 需要等 GpuRegistry 就绪 (拿到显卡简称) 才能构造旧式自动名, 所以放在这里做。
        /// </summary>
        private void MigrateLegacyGpuItemLabels()
        {
            if (_gpuLegacyLabelMigrated) return;

            // 硬件还没初始化完 -> 拿不到显卡简称, 下个 Tick 再试
            bool anyShortName = false;
            for (int i = 0; i < GpuKey.MaxGpuCount; i++)
            {
                if (!string.IsNullOrEmpty(GpuRegistry.GetShortName(i))) { anyShortName = true; break; }
            }
            if (!anyShortName) return;

            _gpuLegacyLabelMigrated = true;

            bool changed = false;
            foreach (var item in _cfg.MonitorItems)
            {
                if (item == null) continue;
                if (string.IsNullOrEmpty(item.UserLabel)) continue;

                string legacyAuto = MetricLabelResolver.BuildLegacyAutoLabel(item);
                if (string.IsNullOrEmpty(legacyAuto)) continue;

                if (string.Equals(item.UserLabel, legacyAuto, StringComparison.Ordinal))
                {
                    item.UserLabel = "";
                    changed = true;
                }
            }

            if (changed)
            {
                // 落盘: 让迁移结果持久化, 下次启动不用再迁
                _cfg.Save();
            }
        }

        private void ApplyGpuRenderingRoute(Theme theme)
        {
            if (_inGpuTransition) return;

            if (!_transition.TryBeginTransition(
                    new(
                        theme.Rendering,
                        LiveBackgroundEnabled: _cfg.GpuLiveBackgroundEnabled,
                        WdaCapturePolicyAccepted: _cfg.GpuWdaCapturePolicyAccepted,
                        SafeMode: Program.SafeMode,
                        WindowIsLayered: MainForm.IsWindowLayered()),
                    RenderingTransitionTrigger.UserThemeChange,
                    out RenderingRouteDecision? decided) ||
                decided is null)
            {
                return;
            }

            RenderingRouteDecision decision = decided;
            _layoutDirty = true;

            if (!decision.GpuPresentationRequested)
            {
                bool wasGpuPresenting = _gpuRoute?.GpuPresentationRequested == true || _gpuPresentation is not null;
                if (wasGpuPresenting)
                {
                    RunGpuToUnavailableTransition(decision, theme);
                    return;
                }

                StopGpuPresentation();
                _gpuRoute = decision;
                _gpuFallbackCode = decision.FallbackCode;
                EnterGpuUnavailablePresentation(decision.FallbackCode);
                _transition.PublishUnavailableFallback();
                return;
            }

            // ★ 进入 GPU 呈现 ⇒ 清除"本机不可用"占位态：窗口底色回到主题自身配色，
            //   Web 端颜色快照同步重新发布（占位期发布的是中性配色，不能残留）。
            if (_gpuUnavailableReason is not null)
            {
                _gpuUnavailableReason = null;
                WebThemeColorPublisher.PublishFromTheme(theme);
            }

            // 回到 GPU 路线时恢复 WS_EX_NOREDIRECTIONBITMAP，确保 DirectComposition 透明合成可用。
            MainForm.WantsNoRedirectionBitmap = true;
            if (_form.IsHandleCreated && !MainForm.HasNoRedirectionBitmapStyle && !MainForm.IsClosing)
            {
                StopGpuPresentation();
                _gpuRoute = decision;
                _gpuFallbackCode = decision.FallbackCode;
                _transition.PublishStable(decision.Route);
                if (MainForm.TryRecreateHandleForTransition("unavailable_to_gpu"))
                {
                    return;
                }
            }

            _form.BackColor = ThemeManager.ParseColor(theme.Color.Background);

            // ★ 用户主动切到 GPU 主题 ⇒ 给一次延迟重试预算
            //   （切主题时旧设备未释放干净导致的瞬态启动失败，可延迟重试一次）。
            _gpuStartRetryBudget = 1;

            bool canReconfigure =
                _gpuPresentation is not null &&
                (_gpuPresentation.IsActive || _gpuPresentation.IsSuspended);
            bool reconfigured = false;
            string? reconfigureErrorCode = null;
            if (canReconfigure)
            {
                reconfigured = _gpuPresentation!.TryReconfigure(
                    decision.EffectiveMaterial,
                    decision.CaptureRequested,
                    _cfg.HorizontalMode,
                    theme.Rendering,
                    (float)_cfg.UIScale,
                    out reconfigureErrorCode,
                    out _, theme);
            }

            if (reconfigured)
            {
                // ★ 运行期事实：reconfigured 只可能在 canReconfigure 为真时被置真，而 canReconfigure
                //   要求 _gpuPresentation 非空；这中间也没有任何地方会把它置空
                //   （置空只发生在 StopGpuPresentation() / Dispose() 里）⇒ 这里它必定非空。
                //   取局部量使用：字段的 null 状态会在方法调用之后被重置（所以直接写
                //   _gpuPresentation.XXX 会被误报"可能为空"），局部量则不会。
                //   守卫在运行期不可达；保留它是为了将来判定逻辑变化时不要退化成 NRE。
                var gpu = _gpuPresentation;
                if (gpu is null) return;

                _gpuRoute = decision;
                _gpuFallbackCode =
                    decision.CaptureRequested &&
                    !gpu.IsLiveCaptureStarted
                        ? gpu.LastErrorCode
                        : decision.FallbackCode;
                gpu.ResetPerformanceWindows();
                UpdateGpuScene();
                // ★ GPU 路线就绪 ⇒ 发布稳定状态（否则协调器会一直停在 Stopping，
                //   §8.4 的启动守卫会永远为假 ⇒ Tick 兜底失效）。
                _transition.PublishStable(decision.Route);
                return;
            }

            // ★【LM-074】用户的 live / 主题切换被"**未解决**的清理责任"拒绝
            //   ⇒ 安排**一次**明确恢复（合同 §6.4 的"用户显式重试"）。
            //   ★ 主审裁决 ④的约束：只有**真正发起过 TryReconfigure**
            //     （canReconfigure == true）且拿到 gpu_capture_policy_cleanup_unresolved
            //     码时才安排恢复；canReconfigure == false 时 reconfigureErrorCode 恒为 null
            //     ⇒ 本调用**不触发**任何恢复（该场景由下面的 Start 失败分支负责）。
            //   ★★★ 顺序至关重要（必须排在 StopGpuPresentation() **之前**）：
            //     先安排明确恢复 ⇒ ledger 里先有一条携带**精确原值**的 Pending 责任；
            //     随后宿主停止时的移交若因 INV-4（同代次已有非终态责任）被拒，
            //     被拒的那条往往是"误采残留 0x11 为原值"的记录，
            //     而**先建**的重建责任携带的是精确原值 ⇒ 最终写回的是正确值。
            //     若顺序反过来（先停后恢复）⇒ 移交先占坑、恢复被拒 ⇒ 写回误采值
            //     ⇒ 报告 R10 的危害原样复活。
            ScheduleExplicitCapturePolicyRecovery(reconfigureErrorCode);

            // A suspended host can be reconfigured without replacing its device
            // or swap chain. Any other state, including a failed in-place
            // update, is rebuilt through the normal guarded startup path.
            StopGpuPresentation();
            if (_gpuPresentation is not null) return;
            _gpuRoute = decision;
            _gpuFallbackCode = decision.FallbackCode;
            // ★ 宿主会话代次 +1（合同 §2 维度 5 的 HostGeneration）。
            _transition.NextHostGeneration();
            _gpuPresentation = CreateGpuPresentationHost(
                decision.EffectiveMaterial,
                decision.CaptureRequested,
                theme.Rendering,
                ThemeManager.Current);
            if (_form.IsHandleCreated)
            {
                if (StartGpuPresentation())
                {
                    // ★ GPU 路线就绪 ⇒ 发布稳定状态（否则协调器停在 Stopping，
                    //   §8.4 的启动守卫恒为假 ⇒ Tick 兜底失效）。
                    _transition.PublishStable(decision.Route);
                }
                else
                {
                    // ★★★【LM-074】这里**必须**安排明确恢复（主审裁决 · 补漏）：
                    //   这是用户真正会撞上的那个点 ——
                    //   "GPU live 运行时恢复失败耗尽 ⇒ 用户切到 legacy 主题（宿主释放）
                    //     ⇒ 用户切回 GPU 主题 ⇒ canReconfigure == false（宿主是 null）
                    //     ⇒ 走不到 TryReconfigure ⇒ 第一个触发点不触发
                    //     ⇒ 新建宿主后 Start 被闸门拒绝（unresolved）"。
                    //   若这里不安排恢复，残留的 0x11 会一直留着
                    //   ⇒ "明确恢复"这条解除路径在**最常见的用户流程**里几乎不可达。
                    //
                    //   ★ 三条"不误触发"的保证（缺一不可）：
                    //   ① ScheduleExplicitCapturePolicyRecovery 内部**逐字比较**拒绝码，
                    //      只有 gpu_capture_policy_cleanup_unresolved 才动作；
                    //      gpu_capture_policy_cleanup_pending（还在正常重试）、
                    //      gpu_presentation_not_reconfigurable 及其它任何失败码**一律不触发**。
                    //   ② ledger 的重建入口幂等且拒绝叠加（同代次已有非终态责任 ⇒ 拒绝；
                    //      无可重建条目 ⇒ 拒绝）⇒ 反复触发不会堆积条目。
                    //   ③ 恢复本身只做**记账**（新建一条带精确原值的责任），**不触碰 HWND**；
                    //      真正的写回由 ledger 的退避重试完成（合同 §6.4）。
                    //
                    //   ★ 与前一个触发点的关系：上面的 TryReconfigure 分支里，
                    //   "安排恢复"必须排在 StopGpuPresentation() **之前**
                    //   （先建的那条责任携带**精确原值**）；
                    //   本触发点位于宿主停止**之后**，属另一条路径，两者不冲突 ——
                    //   但若两条路径都命中，ledger 的 INV-4 只会保留**先建**的那条
                    //   （即携带精确原值的那条）。
                    ScheduleExplicitCapturePolicyRecovery(_gpuFallbackCode);
                }
                // ★★【R02 / 合同 §4.4 / U11】启动失败 ⇒ **不再**在这里"只标记 Stable"：
                //   失败已经由统一调度入口排进队列，由 UI 安全点执行**完整**的 legacy 转换
                //   （合同 §4 步 2–9：受控 HWND 重建 + 布局/DPI 恢复 + 窗口状态恢复 + 一次有效重绘）。
                //   ★ 在那之前阶段停在 Stopping ⇒ §8.4 的启动守卫恒为假
                //   ⇒ 普通 Tick 不会把 GPU 再拉起来（合同 §4.4 :188）。
            }
            else
            {
                // 句柄未就绪 ⇒ GPU 尚未运行，等 OnShown / HandleCreated 再拉起；
                //   但期望路由已经是 GPU ⇒ 阶段必须回到 Stable，否则守卫恒为假。
                _transition.PublishStable(decision.Route);
            }
        }

        /// <summary>
        /// 【LM-074】WDA 取得被"**未解决**的清理责任"拒绝 ⇒ 安排**一次**明确恢复
        /// （合同 §6.4 的"用户显式重试"）。
        /// <para>★ 触发路径是**事件驱动**的 WDA 取得尝试（用户切换主题 / 开关 live /
        /// DPI 变化等 ⇒ <see cref="ApplyGpuRenderingRoute"/>）收到拒绝码
        /// <c>gpu_capture_policy_cleanup_unresolved</c>；
        /// <b>严禁</b>在 <c>Tick</c> / ledger 的 <c>Pump</c> 里自动触发
        /// （合同 §6.4"禁止每帧重试"）。</para>
        /// <para>★ 只有 <c>gpu_capture_policy_cleanup_unresolved</c> 会动作
        /// （判据在 <see cref="CapturePolicyCleanupLedger.TryScheduleExplicitRecoveryForRejectedCode"/>）：
        /// <c>gpu_capture_policy_cleanup_pending</c>（还在正常重试）、
        /// <c>gpu_presentation_not_reconfigurable</c> 及其它任何失败码**一律不触发**。</para>
        /// <para>★ 防重复触发：ledger 的重建入口对"同代次已有非终态责任"直接拒绝（INV-4）
        /// ⇒ 用户反复点击不会无限堆积条目。</para>
        /// <para>★ 恢复动作本身只做 ledger 记账（不触碰 HWND）⇒ 真正的写回由
        /// ledger 的退避重试（UI Tick 驱动）完成。</para>
        /// </summary>
        private void ScheduleExplicitCapturePolicyRecovery(string? errorCode)
        {
            _captureCleanup.TryScheduleExplicitRecoveryForRejectedCode(
                errorCode,
                WindowHandleGeneration.Instance.Current,
                DateTimeOffset.UtcNow,
                out _);
        }

        /// <summary>
        /// GPU 主题在本机不可用时的占位呈现状态与中性配色。
        /// </summary>
        private static readonly Color GpuUnavailablePlaceholderBackground =
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBackground);

        /// <summary>
        /// 进入（或维持）GPU 主题"本机不可用"的占位呈现：面板由
        /// <see cref="DrawGpuUnavailablePlaceholder"/> 绘制，不渲染指标、不派生经典外观。
        /// </summary>
        private void EnterGpuUnavailablePresentation(string? reasonCode)
        {
            _gpuUnavailableReason = reasonCode;
            _form.BackColor = GpuUnavailablePlaceholderBackground;
            // 网页端与面板必须同一套配色：占位期对外发布中性常量，而不是 GPU 主题 color.*。
            WebThemeColorPublisher.PublishPlaceholder();
        }

        // ================================================================
        // 【GPU T03 / 合同 §4】GPU → legacy 的固定顺序（步 2 – 9）
        // ================================================================

        /// <summary>
        /// GPU 呈现退出到不可用占位的受控过渡（停宿主 → 受控重建 HWND → 恢复几何/窗口状态 → 绘制占位 → 发布稳定）。
        /// </summary>
        private void RunGpuToUnavailableTransition(RenderingRouteDecision decision, Theme theme)
        {
            MainForm mainForm = MainForm;

            _inGpuTransition = true;
            try
            {
                RenderingWindowSnapshot? snapshot = CaptureWindowState(mainForm);
                if (!_transition.TryCaptureWindowState(snapshot))
                {
                    EnterGpuUnavailablePresentation(
                        _transition.State.FailureCode ?? decision.FallbackCode);
                    return;
                }

                if (snapshot is null) return;

                _gpuPresentation?.Suspend();

                StopGpuPresentation();
                _transition.RecordCleanupState(
                    _captureCleanup.State,
                    _captureCleanup.CleanupErrorCode);

                // 进入 GDI 占位态必须关闭 WS_EX_NOREDIRECTIONBITMAP，避免无重定向位图上 GDI 绘制不可见。
                mainForm.WantsNoRedirectionBitmap = false;
                if (!RequiresControlledRecreate() && !mainForm.HasNoRedirectionBitmapStyle)
                {
                    CompleteUnavailableTransition(decision, theme, mainForm, snapshot);
                    return;
                }

                _transition.EnterRecreatingHandle();
                if (!mainForm.TryRecreateHandleForTransition("gpu_to_unavailable"))
                {
                    _transition.FailHandleRecreate();
                    EnterGpuUnavailablePresentation(
                        RenderingTransitionCoordinator.HandleRecreateFailedCode);
                    return;
                }

                CompleteUnavailableTransition(decision, theme, mainForm, snapshot);
            }
            finally
            {
                _inGpuTransition = false;
            }
        }

        private void CompleteUnavailableTransition(
            RenderingRouteDecision decision,
            Theme theme,
            MainForm mainForm,
            RenderingWindowSnapshot snapshot)
        {
            bool layoutOk = RestoreGeometryAfterRecreate(mainForm, snapshot);
            if (layoutOk)
            {
                UIUtils.ClearFontCache();
                _layoutDirty = true;
                EnsureTargetClientSize(theme);
                EnterGpuUnavailablePresentation(decision.FallbackCode);
            }
            _transition.RecordLayoutRestore(layoutOk);
            if (!layoutOk)
            {
                EnterGpuUnavailablePresentation(
                    RenderingTransitionCoordinator.LayoutRestoreFailedCode);
                return;
            }

            mainForm.RefreshTopMost(forceReinsert: true);
            if (Math.Abs(mainForm.WindowOpacity - snapshot.Opacity) > 0.001 || !mainForm.HasNoRedirectionBitmapStyle)
            {
                mainForm.SetWindowOpacity(snapshot.Opacity);
            }
            mainForm.SetClickThrough(_cfg.ClickThrough);
            if (!snapshot.Visible && mainForm.Visible)
            {
                mainForm.Hide();
            }
            _transition.RecordWindowStateRestore(true);

            mainForm.ApplyWindowAppearance();
            mainForm.Invalidate();
            mainForm.Update();

            bool windowVisible =
                mainForm.Visible && mainForm.WindowState != FormWindowState.Minimized;
            _transition.RecordFirstFrame(windowVisible, windowVisible);

            _gpuRoute = decision;
            if (_gpuPresentation is null) _gpuFallbackCode = decision.FallbackCode;
            _transition.PublishStable(RenderingRoute.GpuUnavailable);
        }

        /// <summary>
        /// 【合同 §4 步 4 / 计划 §4.1 :123-126】受控 HWND 重建的触发依据。
        /// <para>★ **不得**用 <c>newHwnd != oldHwnd</c> 作为唯一重建断言（计划 §4.1 :129）——
        /// 这里依据的是**呈现历史**（单调推进的绑定状态）。</para>
        /// <para>★【R02】判据本身放在协调器里 ⇒ "用户手动关闭 GPU"与"GPU 故障回退"
        /// 两条路径<b>共用同一个</b>判据 ⇒ 两条路径的重建决策天然对称。</para>
        /// </summary>
        private bool RequiresControlledRecreate() =>
            _transition.RequiresControlledRecreate();

        /// <summary>【合同 §4 步 2】快照当前窗口状态。</summary>
        private RenderingWindowSnapshot? CaptureWindowState(MainForm form)
        {
            try
            {
                if (form.IsDisposed || !form.IsHandleCreated) return null;

                return new RenderingWindowSnapshot(
                    form.Bounds,
                    form.ClientSize,
                    form.DeviceDpi,
                    form.Visible,
                    form.WindowState,
                    form.TopMost,
                    _cfg.ClickThrough,
                    form.WindowOpacity);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 【合同 §4 步 6】按**当前**屏幕重新求几何并写回窗口位置/尺寸。
        /// <para>★ 禁止动作（计划 §4.3 :174）：不得把旧显示器的已缩放像素布局直接当新布局使用
        /// ⇒ 位置按当前 <see cref="Screen.WorkingArea"/> 重新夹紧。</para>
        /// </summary>
        private static bool RestoreGeometryAfterRecreate(MainForm form, RenderingWindowSnapshot snapshot)
        {
            try
            {
                Screen screen = Screen.FromRectangle(snapshot.Bounds);
                Rectangle work = screen.WorkingArea;

                // ★★ 尺寸**不再**还原成切换前的旧快照（合同 §4.3 :174 的真实意图）★★
                //   切缩放时内容已经按**新**缩放算过（窗口高度也随之变过）；
                //   若此刻把窗口尺寸还原成旧快照的高度，内容就会超出窗口底部
                //   ⇒ 用户看到"底部缺一栏 / 最后一栏只显示一半"。
                //   位置仍按快照夹紧（保持用户的摆放），尺寸保留**当前**值，
                //   随后由 legacy 渲染路径按当前主题 + 当前缩放重算高度（_layoutDirty）。
                int width = form.ClientSize.Width;
                int height = form.ClientSize.Height;
                if (width <= 0 || height <= 0)
                {
                    // 句柄重建后拿不到当前尺寸 ⇒ 退回快照尺寸（并记录为降级兜底）。
                    width = snapshot.Bounds.Width > 0 ? snapshot.Bounds.Width : snapshot.ClientSize.Width;
                    height = snapshot.Bounds.Height > 0 ? snapshot.Bounds.Height : snapshot.ClientSize.Height;
                }

                if (width <= 0 || height <= 0) return false;

                int x = Math.Clamp(
                    snapshot.Bounds.Left,
                    work.Left,
                    Math.Max(work.Left, work.Right - width));
                int y = Math.Clamp(
                    snapshot.Bounds.Top,
                    work.Top,
                    Math.Max(work.Top, work.Bottom - height));

                form.Bounds = new Rectangle(x, y, width, height);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 启动 GPU 呈现宿主。
        /// <para>★ 合同 §4.4 / §8.4 / U11：启动失败后**不得**让普通 Tick 无条件把 GPU 再拉起来 ——
        /// 恢复预算耗尽（<c>gpu_presentation_recovery_exhausted</c>）时记在案，
        /// 只有用户显式重试才清除。</para>
        /// </summary>
        /// <returns><c>true</c> = 宿主已成功启动。</returns>
        private bool StartGpuPresentation()
        {
            if (_gpuPresentation is null || _gpuRoute?.GpuPresentationRequested != true)
            {
                return false;
            }

            WindowCapturePolicy policy = _gpuRoute.CaptureRequested
                ? WindowCapturePolicy.WdaExcludeFromCapture
                : WindowCapturePolicy.None;
            if (_gpuPresentation.Start(
                    policy,
                    out string? errorCode,
                    out string? errorMessage))
            {
                // 宿主保留精确即时状态，协调器在同一 HWND 代次内单调累积呈现历史，
                //   据此决定是否必须受控重建 HWND（合同 §2 维度 6 / §4 步 4）。
                _transition.RecordBindingState(_gpuPresentation.BindingState);
                _gpuFallbackCode = _gpuPresentation.RequestsLiveBackground &&
                    !_gpuPresentation.IsLiveCaptureStarted
                    ? _gpuPresentation.LastErrorCode
                    : _gpuRoute.FallbackCode;
                UpdateGpuScene();
                if (!_form.Visible || _form.WindowState == FormWindowState.Minimized)
                    _gpuPresentation.Suspend();

                // 宿主启动成功 ⇒ 本机确实可用，清除预探测的负缓存结论。
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ClearCachedResult();
                return true;
            }

            // ══════════════【R02 / 合同 §4.4 / U11】启动失败 → 统一调度到 legacy 转换 ══════════════
            // ★ 旧实现在这里只做 `StopGpuPresentation(); _form.Invalidate();` ——
            //   那**不**走完整的 legacy 转换流程，也不按呈现历史决定是否受控重建 HWND
            //   ⇒ 与"用户手动关闭 GPU"路径不对称（GPU 已经呈现过 flip model 时画面会冻结）。
            // ★ 现在：记录失败原因 + 本代次呈现历史 → 交给统一调度入口入队，
            //   由 UI 安全点执行与手动关闭路径**同一个** legacy 转换入口。

            GpuPresentationHostController host = _gpuPresentation;
            string? failureReason = host.FailureReasonCode ?? errorCode;
            string? failureMessage = host.FailureReasonMessage ?? errorMessage;
            PresentationBindingState bindingState = host.BindingState;
            FirstFrameOutcome firstFrameOutcome = host.FirstFrameOutcome;

            // ★【合同 §4 步 4 / 计划 §4.1 :123-126】本代次的 HWND 呈现历史 ——
            //   "是否需要受控重建 HWND"的**唯一**依据。
            _transition.RecordBindingState(bindingState);

            bool recoveryExhausted = string.Equals(
                errorCode,
                RenderingTransitionCoordinator.RecoveryExhaustedCode,
                StringComparison.Ordinal);

            // ★ 阶段判定：宿主已经消耗过那一次自动恢复（<c>RecoveryAttempted</c>）
            //   ⇒ 这次启动失败就是"运行故障恢复耗尽"（计划 §4.4 :186）；
            //   否则是"启动失败"。两条都会走同一条 legacy 转换入口。
            GpuFailureStage stage =
                recoveryExhausted || host.RecoveryAttempted
                    ? GpuFailureStage.RecoveryExhausted
                    : GpuFailureStage.Startup;

            // ★ 统一调度入口（只记录 + 入队；真正的转换在 UI 安全点执行）。
            ScheduleGpuFailureFallback(new GpuFailureReport(
                stage,
                failureReason ?? errorCode ?? "gpu_presentation_start_failed",
                failureMessage,
                bindingState,
                firstFrameOutcome));

            // ★ 保留失败原因：不得退化成"普通 fallback code"（合同 §5.3 规则 2 / U11）。
            _gpuFallbackCode = failureReason ?? errorCode;

            // ★【合同 §4.4 / §8.4 条件 3 / U11】恢复预算耗尽 ⇒ 普通 Tick 不得再自动拉起 GPU。
            if (recoveryExhausted)
            {
                _transition.MarkGpuRecoveryExhausted();
            }

            StopGpuPresentation();
            return false;
        }

        private void UpdateGpuScene()
        {
            if (_gpuPresentation?.IsActive != true)
            {
                return;
            }

            _updatingGpuScene = true;
            try
            {
                var notices = new List<SceneNotice>(2);
                if (SettingsHelper.GlobalBlockSave)
                {
                    notices.Add(new SceneNotice(
                        "config-write-blocked",
                        LanguageManager.T("Menu.ConfigWriteBlockedShort"),
                        MetricStatus.Warning));
                }

                bool isEmpty = _cfg.HorizontalMode
                    ? _hxColsHorizontal.Count == 0
                    : _groups.Count == 0;
                if (isEmpty)
                {
                    notices.Add(new SceneNotice(
                        "empty-state",
                        LanguageManager.T("Menu.NoVisibleItems"),
                        MetricStatus.Missing));
                }

                SceneSnapshot scene;
                Theme currentTheme = ThemeManager.Current;
                if (_cfg.HorizontalMode)
                {
                    if (_layoutDirty || _hxLayout == null)
                    {
                        _hxLayout ??= CreateHorizontalLayout(currentTheme);
                        int maxW = ResolveHorizontalMaxPanelWidth(currentTheme);
                        int height = _hxLayout.Build(_hxColsHorizontal, taskbarHeight: 32, maxPanelWidth: maxW);
                        Size panelSize = new(
                            Math.Max(_hxLayout.PanelWidth, 180),
                            Math.Max(height, _hxLayout.MinPanelHeight));
                        MainForm.UpdateFrameMetrics(
                            ComputeFrameMetrics(currentTheme, panelSize),
                            preserveVisibleLocation: true);
                        _layoutDirty = false;
                    }

                    Size hxPanelSize = MainForm.FrameMetrics.PanelSize;
                    scene = UiSceneSnapshotAdapter.BuildHorizontal(
                        _hxColsHorizontal,
                        _gpuPresentation.Generations,
                        new Rectangle(0, 0, hxPanelSize.Width, hxPanelSize.Height),
                        _form.DeviceDpi,
                        notices);
                }
                else
                {
                    if (_layoutDirty)
                    {
                        int height = _layout.Build(_groups, CurrentLayoutOptions());
                        height = Math.Max(height, MinEmptyPanelHeight(currentTheme));
                        int panelW = Math.Max(currentTheme.Layout.Width, 160);
                        MainForm.UpdateFrameMetrics(
                            ComputeFrameMetrics(currentTheme, new Size(panelW, height)),
                            preserveVisibleLocation: true);
                        _layoutDirty = false;
                    }

                    Size vertPanelSize = MainForm.FrameMetrics.PanelSize;
                    bool wantTrendSeries = _gpuPresentation.RuntimeSettings.SparklineEnabled ||
                        string.Equals(_cfg.MetricCardStyle, "SparklineCard", StringComparison.OrdinalIgnoreCase);
                    scene = UiSceneSnapshotAdapter.Build(
                        _groups,
                        _gpuPresentation.Generations,
                        new Rectangle(0, 0, vertPanelSize.Width, vertPanelSize.Height),
                        _form.DeviceDpi,
                        isHorizontal: false,
                        notices,
                        groupTitleOffset: currentTheme.Layout?.GroupTitleOffset ?? 6,
                        trendBuffer: wantTrendSeries ? _trendBuffer : null,
                        secondaryTrendReader: LiteMonitor.Plugins.PluginVisualStateStore.Instance,
                        headerPlacementOverride: EffectiveHeaderPlacementOverride(),
                        metricCardStyle: _cfg.MetricCardStyle,
                        hoveredMetricId: _hoveredMetricKey,
                        expandedMetricId: _expandedMetricKey,
                        interactionTrendReader: _trendBuffer);
                }

                // ClientSize changes above synchronously raise Resize. Its
                // reentrant notification is suppressed, so synchronize the
                // final size here before publishing the scene generation.
                _gpuPresentation.NotifySizeChanged();
                if (!_gpuPresentation.IsActive) return;
                scene = scene with { Generations = _gpuPresentation.Generations };
                _gpuPresentation.UpdateScene(scene);
            }
            finally
            {
                _updatingGpuScene = false;
            }
        }

        private void BuildHorizontalColumns()
        {
            _hxColsHorizontal = BuildColumnsCore(forTaskbar: false);
            _hxColsTaskbar = BuildColumnsCore(forTaskbar: true);
        }

        private List<Column> BuildColumnsCore(bool forTaskbar)
        {
            var cols = new List<Column>();

            // 1. 筛选
            var query = _cfg.MonitorItems
                .Where(x => forTaskbar ? x.VisibleInTaskbar : x.VisibleInPanel);

            // 2. 排序 (优化：先按组聚类，防止新插件跑到末尾)
            bool useTaskbarSort = forTaskbar || _cfg.HorizontalFollowsTaskbar;
            List<MonitorItemConfig> items;

            if (useTaskbarSort)
            {
                // [Taskbar Mode] Allow cross-group sorting (Flat Sort)
                // 用户要求：任务栏排序不受分组约束，可以跨组混排
                items = query
                    .OrderBy(item => item.TaskbarSortIndex)
                    .ToList();
            }
            else
            {
                // [Panel Mode] Enforce grouping (Grouped Sort)
                // 面板模式默认保持分组聚合的视觉习惯
                items = query
                    .GroupBy(x => x.UIGroup)
                    .OrderBy(g => g.Min(item => item.SortIndex))
                    .SelectMany(g => g.OrderBy(item => item.SortIndex))
                    .ToList();
            }

            bool singleLine = (forTaskbar && _cfg.TaskbarSingleLine) || 
                              (!forTaskbar && _cfg.HorizontalMode && _cfg.HorizontalSingleLine);
            int step = singleLine ? 1 : 2;

            for (int i = 0; i < items.Count; i += step)
            {
                var col = new Column();
                col.Top = CreateMetric(items[i]);

                if (!singleLine && i + 1 < items.Count)
                {
                    col.Bottom = CreateMetric(items[i + 1]);
                }
                cols.Add(col);
            }

            return cols;
        }

        private MetricItem CreateMetric(MonitorItemConfig cfg)
        {
            var item = new MetricItem 
            { 
                Key = cfg.Key,
                BoundConfig = cfg // [核心修复] 绑定 Config
            };
            
            // Standard initialization
            // 优先使用用户自定义的 Label/ShortLabel
            // 如果用户未定义 (null/empty)，则使用语言包中的默认值
            // 如果用户定义了 " " (空格)，则保留空格 (意味着隐藏标签)
            
            string defLabel = LanguageManager.T(UIUtils.Intern("Items." + GpuKey.ToBaseKey(cfg.Key)));
            item.Label = defLabel; // 设为默认值，BoundConfig 会负责处理覆盖

            string defShort = LanguageManager.T(UIUtils.Intern("Short." + GpuKey.ToBaseKey(cfg.Key)));
            item.ShortLabel = defShort;


            // [新增] Dashboard 数据源绑定
            if (cfg.Key.StartsWith("DASH."))
            {
                 string dashKey = !string.IsNullOrEmpty(cfg.CachedDashSubKey)
                     ? cfg.CachedDashSubKey
                     : cfg.Key.Substring(5);
                 // 立即尝试获取一次，如果是 Loading 且 NetworkManager 有缓存，则直接更新
                 // 避免异步等待导致的 "?"
                 if (dashKey == "IP")
                 {
                      // ★ GetNetworkIP() 可能返回 null（拿不到 IP 时），
                      //   而下面本来就是用 IsNullOrEmpty 判空的 ⇒ 如实声明为可空，行为不变。
                      string? cachedIP = _hwClient.GetNetworkIP();
                      if (!string.IsNullOrEmpty(cachedIP) && cachedIP != "?")
                      {
                           InfoService.Instance.InjectIP(cachedIP);
                      }
                 }
                 
                 string val = InfoService.Instance.GetValue(dashKey);   
                 item.TextValue = val;
                 item.Value = null;
            }
            else
            {
                InitMetricValue(item);
            }
            
            return item;
        }

        private void InitMetricValue(MetricItem? item)
        {
            if (item == null) return;
            UpdateHardwareMetric(item, smooth: false);
        }

        private void UpdateHardwareMetric(MetricItem item, bool smooth)
        {
            _snapshotIndex.TryGetSample(item.Key, out LiteMonitor.Contracts.MetricSample? sample);
            bool hasAlert = ReferenceEquals(_publishedAlerts?.Snapshot, _snapshotIndex.Snapshot) &&
                _publishedAlerts!.HasAlert(sample);
            var presentation = HardwareMetricPresentation.From(sample, hasAlert, _snapshotHealth);
            item.HardwarePresentation = presentation;
            item.Value = presentation.HasValue ? sample?.Value : null;
            if (smooth)
                item.TickSmooth(_cfg.AnimationSpeed);
            else if (item.Value is float value)
                item.DisplayValue = value;
        }
        
        private void CheckRuleAlerts(
            LiteMonitor.Contracts.HardwareSnapshot snapshot,
            HardwareSnapshotValueIndex snapshotValues)
        {
            _publishedAlerts = LiteMonitor.UI.AlertNotificationCoordinator.EvaluateAndPublish(
                _alertRuntime,
                _cfg,
                _hwClient,
                _trendBuffer,
                _form,
                snapshot,
                snapshotValues);
        }
        private void PumpFullscreenEcoAutomation()
        {
            if (!_form.IsHandleCreated) return;
            if (!_fullscreenEco.Step(_form.Handle, _cfg.AutoEcoOnFullscreen, out var prevMode, out var nextMode))
            {
                return;
            }

            if (nextMode == LiteMonitor.UI.Helpers.FullscreenEcoMode.OccludedPaused)
            {
                if (_gpuPresentation is { IsActive: true, IsSuspended: false })
                {
                    _gpuPresentation.Suspend();
                    _suspendedByFullscreenOcclusion = true;
                }
            }
            else if (nextMode == LiteMonitor.UI.Helpers.FullscreenEcoMode.SecondaryMonitorEco)
            {
                if (_suspendedByFullscreenOcclusion && _gpuPresentation is { IsSuspended: true } && _form.Visible)
                {
                    _gpuPresentation.Resume();
                    _suspendedByFullscreenOcclusion = false;
                }

                _gpuPresentation?.UpdatePowerContext(LiteMonitor.Rendering.Power.PowerMode.Eco, IsOnBatteryPower());
                TryApplyTransientFullscreenScenario();
            }
            else if (nextMode == LiteMonitor.UI.Helpers.FullscreenEcoMode.Normal)
            {
                if (_suspendedByFullscreenOcclusion && _gpuPresentation is { IsSuspended: true } && _form.Visible)
                {
                    _gpuPresentation.Resume();
                    _suspendedByFullscreenOcclusion = false;
                }

                if (_fullscreenEco.RestoreTransientScenario(_cfg))
                {
                    ApplyTransientScenarioRuntime();
                }

                _gpuPresentation?.UpdatePowerContext(
                    _fullscreenEco.ResolveEffectivePowerMode(_cfg),
                    IsOnBatteryPower());
            }
        }

        private void TryApplyTransientFullscreenScenario()
        {
            string scenarioId = (_cfg.FullscreenAutoScenarioId ?? "").Trim();
            if (scenarioId.Length == 0) return;

            try
            {
                var profile = new LiteMonitor.src.Core.Scenarios.ScenarioProfileStore()
                    .LoadAll()
                    .FirstOrDefault(p => string.Equals(p.Id, scenarioId, StringComparison.OrdinalIgnoreCase));
                if (profile?.Settings is null) return;

                _fullscreenEco.BeginTransientScenario(_cfg, profile.Settings);
                ApplyTransientScenarioRuntime();
            }
            catch
            {
                // 自动情景切换异常不阻断主循环。
            }
        }

        private void ApplyTransientScenarioRuntime()
        {
            _applyingTransientScenario = true;
            try
            {
                ApplyTheme(_cfg.Skin, retainData: true);
                if (_form is MainForm mf)
                {
                    mf.ApplyWindowAppearance();
                }
            }
            finally
            {
                _applyingTransientScenario = false;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _fullscreenEco.RestoreTransientScenario(_cfg);
            _timer.Stop();
            _timer.Dispose();
            HardwareGateway.Unregister(_hwClient);
            _hardwareRuntime.Dispose();

            _gpuPresentation?.Dispose();
            _gpuPresentation = null;

            _gpuStartRetryTimer?.Stop();
            _gpuStartRetryTimer?.Dispose();
            _gpuStartRetryTimer = null;

            _gpuFailureFallback.Clear();
            _captureCleanup.FinalizeOnFormClosed(DateTimeOffset.UtcNow, allowFinalAttempt: false);
        }
    }
}
