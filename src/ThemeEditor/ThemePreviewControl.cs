using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.src.Core;

namespace LiteMonitor.ThemeEditor
{
    /// <summary>
    /// 主题预览宿主控件（纯 GPU 路线 + 不可用中性占位）：
    /// - 负责自然尺寸与等比缩放外壳计算；
    /// - 托管 <see cref="GpuThemePreviewControl"/> 进行真实 D3D11/D2D 竖向与横向预览；
    /// - 本机无 GPU、处于安全模式或主题配置非法时绘制固定中性占位（不派生经典外观）；
    /// - 布局使用独立副本，字体只借用原主题（绝不释放原主题字体）。
    /// </summary>
    public class ThemePreviewControl : Panel
    {
        private readonly List<GroupLayoutInfo> _groups = new();
        private float _dpiScale = 1.0f;
        private Size _naturalContentSize;
        private float _naturalDpiScale;
        private int _naturalPanelWidth;
        private float _displayScale = 1f;
        private bool _isApplyingGeometry;
        private bool _geometryUpdatePending;
        private bool _resizeSuspended;
        private Control? _geometryParent;
        private long _previewUpdateVersion;
        private long _placeholderNotifyVersion = -1;
        private bool _disposed;

        private GpuThemePreviewControl? _gpuPreview;
        private PreviewShape _shape = PreviewShape.Vertical;
        private Theme? _rawTheme;
        private string? _gpuPlaceholderReason;

        internal Size NaturalContentSizeForTesting => _naturalContentSize;
        internal float DisplayScaleForTesting => _displayScale;
        internal Rectangle DisplayContentBoundsForTesting => PreviewContentBounds;

        private Rectangle PreviewContentBounds => new(
            Padding.Left, Padding.Top,
            Math.Max(1, ClientSize.Width - Padding.Horizontal),
            Math.Max(1, ClientSize.Height - Padding.Vertical));

        public ThemePreviewControl()
        {
            DoubleBuffered = true;
            BackColor = PlaceholderBackground;
            BorderStyle = BorderStyle.FixedSingle;

            _dpiScale = GetDpiScale();
            Padding = new Padding((int)(5 * _dpiScale));
        }

        public float DpiScale => GetDpiScale();
        public int DeviceCreationCount => _gpuPreview?.DeviceCreationCount ?? 0;
        public int SessionUpdateCount => _gpuPreview?.SessionUpdateCount ?? 0;
        public long CurrentGeneration => _gpuPreview?.CurrentGeneration ?? 0;
        public int PresentedFrameCount => _gpuPreview?.PresentedFrameCount ?? 0;
        public int TargetFramesPerSecond => _gpuPreview?.TargetFramesPerSecond ?? 0;

        internal static bool ForceGpuUnavailableForTesting { get; set; }
        internal Theme? CommittedGpuThemeForTesting => _gpuPreview?.CommittedThemeForTesting;
        internal bool TryCaptureOnceForTesting(string pngPath) => _gpuPreview?.TryCaptureOnce(pngPath) == true;

        internal string PreviewDiagnosticsForTesting =>
            $"shape={_shape} gpuReq={_rawTheme?.Rendering?.IsGpuRequested} " +
            $"safeMode={Program.SafeMode} handle={IsHandleCreated} size={Width}x{Height} " +
            $"gpuCreated={_gpuPreview != null} gpuVisible={_gpuPreview?.Visible} " +
            $"gpuActive={_gpuPreview?.IsActive} gpuErr={_gpuPreview?.Error ?? "<null>"} " +
            $"gpuDevCreations={DeviceCreationCount} sessionUpdates={SessionUpdateCount} " +
            $"gpuSurface={_gpuPreview?.RenderSurfaceSize?.ToString() ?? "<none>"} " +
            $"scene=[{_gpuPreview?.SceneDiagnosticsForTesting ?? "<none>"}]";

        public bool IsGpuPreviewActive => _gpuPreview?.IsActive == true && _gpuPreview.Visible;
        public string? GpuPreviewError => _gpuPreview?.Error;
        public string? GpuTelemetrySummary => _gpuPreview?.GpuTelemetrySummary;
        private string _studioBackdropPreset = "vibrant";

        public void SetStudioBackdropPreset(string preset)
        {
            _studioBackdropPreset = string.IsNullOrWhiteSpace(preset) ? "vibrant" : preset.Trim().ToLowerInvariant();
            _gpuPreview?.SetStudioBackdropPreset(_studioBackdropPreset);
        }

        public event EventHandler? GpuPreviewUnavailable;
        internal PreviewShape CurrentShape => _shape;
        internal string? GpuPlaceholderReason => _gpuPlaceholderReason;

        internal int BackgroundUploadCountForTesting => _gpuPreview?.BackgroundUploadCountForTesting ?? 0;
        internal int ForegroundStyleRebuildCountForTesting => _gpuPreview?.ForegroundStyleRebuildCountForTesting ?? 0;
        internal bool IsGpuRenderTimerRunningForTesting => _gpuPreview?.IsRenderTimerRunningForTesting ?? false;
        internal bool IsGpuIdleSleepingForTesting => _gpuPreview?.IsIdleSleepingForTesting ?? false;

        public void SetTheme(
            Theme theme,
            PreviewShape shape = PreviewShape.Vertical) =>
            SetTheme(theme, shape, ThemePropertyInvalidation.Layout);

        public void SetTheme(
            Theme theme,
            PreviewShape shape,
            ThemePropertyInvalidation invalidation)
        {
            if (theme == null) throw new ArgumentNullException(nameof(theme));

            bool shapeChanged = _shape != shape;
            bool themeInstanceChanged = !ReferenceEquals(_rawTheme, theme);
            _rawTheme = theme;
            _shape = shape;
            _dpiScale = GetDpiScale();

            _previewUpdateVersion++;
            _placeholderNotifyVersion = -1;
            bool requiresLayoutRebuild = invalidation is ThemePropertyInvalidation.Layout or ThemePropertyInvalidation.Font
                || shapeChanged
                || themeInstanceChanged
                || _naturalContentSize.IsEmpty;
            if (requiresLayoutRebuild)
            {
                _naturalContentSize = Size.Empty;
            }
            ApplyPreviewGeometry(updateGpu: false);
            UpdateGpuPreview();

            if (!IsGpuDocument(theme))
            {
                EnterGpuPlaceholder(ThemeManager.GpuThemeRequiredError);
                Invalidate();
                return;
            }

            if (IsGpuPreviewActive)
            {
                return;
            }

            if (_gpuPreview?.Error is not null)
            {
                EnterGpuPlaceholder("gpu_preview_runtime_failed: " + _gpuPreview.Error);
            }
            else if (_gpuPlaceholderReason is null)
            {
                EnterGpuPlaceholder(ResolveGpuUnavailableReason());
            }

            Invalidate();
        }

        public void SetTheme(Theme theme, ThemeEditTarget _, PreviewShape shape = PreviewShape.Vertical) =>
            SetTheme(theme, shape);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyPreviewGeometry(updateGpu: false);
            UpdateGpuPreview();
        }

        private static bool IsGpuDocument(Theme theme) =>
            ThemeKindClassifier.FromTheme(theme) == ThemeKind.Gpu;

        private string ResolveGpuUnavailableReason() =>
            ResolveGpuRoute().FallbackCode
            ?? GpuCapabilityProbe.Probe().ReasonCode
            ?? "gpu_unavailable";

        private bool IsGpuRouteUsable(RenderingRouteDecision route)
        {
            if (ForceGpuUnavailableForTesting)
            {
                return false;
            }

            var probe = GpuCapabilityProbe.Probe();
            if (probe.Availability == GpuAvailability.Unavailable)
            {
                return false;
            }

            return route.GpuPresentationRequested;
        }

        private RenderingRouteDecision ResolveGpuRoute() =>
            RenderingRoutePolicy.Decide(new(
                _rawTheme?.Rendering,
                LiveBackgroundEnabled: false,
                WdaCapturePolicyAccepted: false,
                SafeMode: Program.SafeMode));

        private void EnterGpuPlaceholder(string reason)
        {
            _gpuPlaceholderReason = reason;
            if (_gpuPreview is not null) _gpuPreview.Visible = false;

            if (_placeholderNotifyVersion == _previewUpdateVersion)
            {
                return;
            }

            _placeholderNotifyVersion = _previewUpdateVersion;
            NotifyGpuUnavailable();
        }

        private Theme CreateGpuPreviewTheme()
        {
            Theme preview = CreatePreviewTheme(_rawTheme!, GetDpiScale());
            if (_shape == PreviewShape.Vertical)
            {
                preview.Layout.Width = _naturalContentSize.Width;
                preview.Layout.Scale(_displayScale);
                preview.Layout.LayoutScale *= _displayScale;
            }
            return preview;
        }

        private List<GroupLayoutInfo> CreateGpuGroups()
        {
            if (_shape != PreviewShape.Vertical) return _groups;
            return PreviewGeometry.ScaleGroups(_groups, _displayScale);
        }

        private void NotifyGpuUnavailable()
        {
            if (!IsHandleCreated || _disposed)
            {
                return;
            }

            try
            {
                long version = _previewUpdateVersion;
                BeginInvoke(new Action(() =>
                {
                    if (!_disposed && version == _previewUpdateVersion)
                        GpuPreviewUnavailable?.Invoke(this, EventArgs.Empty);
                }));
            }
            catch
            {
            }
        }

        private void UpdateGpuPreview()
        {
            if (_disposed || _rawTheme == null)
            {
                if (_gpuPreview != null) _gpuPreview.Visible = false;
                return;
            }

            if (_rawTheme.Rendering?.IsGpuRequested == true)
            {
                var route = ResolveGpuRoute();
                if (!IsGpuRouteUsable(route) && route.FallbackCode != "rendering_configuration_invalid")
                {
                    EnterGpuPlaceholder(route.FallbackCode
                        ?? GpuCapabilityProbe.Probe().ReasonCode
                        ?? "gpu_unavailable");
                    return;
                }

                if (!IsHandleCreated)
                {
                    return;
                }

                Rectangle targetBounds = PreviewContentBounds;
                List<GroupLayoutInfo> gpuGroups = CreateGpuGroups();
                bool routeAlreadyValid = route.GpuPresentationRequested && route.Errors.Count == 0;

                if (_gpuPreview == null)
                {
                    _gpuPreview = new GpuThemePreviewControl(
                        CreateGpuPreviewTheme(),
                        gpuGroups,
                        shape: _shape,
                        preserveGroupLayout: _shape == PreviewShape.Vertical)
                    {
                        Bounds = targetBounds
                    };
                    Controls.Add(_gpuPreview);
                    _gpuPreview.SetStudioBackdropPreset(_studioBackdropPreset);
                }
                else
                {
                    _gpuPreview.PreserveGroupLayout = _shape == PreviewShape.Vertical;
                    _gpuPreview.SetBoundsForThemeUpdate(targetBounds);

                    if (!_gpuPreview.UpdateTheme(
                            CreateGpuPreviewTheme(),
                            gpuGroups,
                            _shape,
                            preResolvedMaterial: route.EffectiveMaterial,
                            skipValidation: routeAlreadyValid))
                    {
                        EnterGpuPlaceholder("gpu_preview_update_failed");
                        return;
                    }
                }

                if (!_gpuPreview.Visible)
                {
                    _gpuPreview.Visible = true;
                    _gpuPreview.BringToFront();
                }
                _gpuPlaceholderReason = null;
            }
            else
            {
                EnterGpuPlaceholder(ThemeManager.GpuThemeRequiredError);
            }
        }

        /// <summary>
        /// 创建预览主题副本：布局独立拷贝且只缩放一次，颜色/阈值/字体只读借用。
        /// </summary>
        public static Theme CreatePreviewTheme(Theme original, float dpiScale)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));

            float scale = dpiScale <= 0f ? 1.0f : dpiScale;

            var preview = new Theme
            {
                Name = original.Name,
                Version = original.Version,
                Layout = original.Layout != null
                    ? original.Layout.CreatePreviewCopy(scale)
                    : new LayoutConfig(),
                Font = original.Font,
                Thresholds = original.Thresholds,
                Color = original.Color,
                Backdrop = original.Backdrop,
                Rendering = original.Rendering != null
                    ? AppearanceThemeConfig.CloneRendering(original.Rendering)
                    : null,
                FontTitle = original.FontTitle,
                FontGroup = original.FontGroup,
                FontItem = original.FontItem,
                FontValue = original.FontValue,
                FontTaskbar = original.FontTaskbar
            };

            if (original.ExtensionData != null && original.ExtensionData.Count > 0)
            {
                foreach (KeyValuePair<string, System.Text.Json.JsonElement> kv in original.ExtensionData)
                    preview.ExtensionData[kv.Key] = kv.Value;
            }

            return preview;
        }

        /// <summary>构造固定 Mock 分组数据供竖向预览与导出使用。</summary>
        public static List<GroupLayoutInfo> CreateMockGroups()
        {
            var groups = new List<GroupLayoutInfo>();

            groups.Add(new GroupLayoutInfo("CPU", new()
            {
                new MetricItem { Key = "CPU.Load", Value = 23, DisplayValue = 23, Label = "CPU 使用率" },
                new MetricItem { Key = "CPU.Temp", Value = 65, DisplayValue = 65, Label = "CPU 温度" }
            }));

            groups.Add(new GroupLayoutInfo("GPU", new()
            {
                new MetricItem { Key = "GPU.Load", Value = 90, DisplayValue = 90, Label = "GPU 使用率" },
                new MetricItem { Key = "GPU.Temp", Value = 65, DisplayValue = 65, Label = "GPU 温度" },
                new MetricItem { Key = "GPU.VRAM", Value = 41, DisplayValue = 41, Label = "VRAM 占用" }
            }));

            groups.Add(new GroupLayoutInfo("MEM", new()
            {
                new MetricItem { Key = "MEM.Load", Value = 68, DisplayValue = 68, Label = "内存占用" }
            }));

            groups.Add(new GroupLayoutInfo("DISK", new()
            {
                new MetricItem { Key = "DISK.Read", Value = 1024 * 500, DisplayValue = 1024 * 500, Label = "磁盘读取" },
                new MetricItem { Key = "DISK.Write", Value = 1024 * 3320, DisplayValue = 1024 * 3320, Label = "磁盘写入" }
            }));

            groups.Add(new GroupLayoutInfo("NET", new()
            {
                new MetricItem { Key = "NET.Up", Value = 1024 * 80, DisplayValue = 1024 * 80, Label = "上传速度" },
                new MetricItem { Key = "NET.Down", Value = 1024 * 38000, DisplayValue = 1024 * 38000, Label = "下载速度" }
            }));

            return groups;
        }

        private static readonly Color PlaceholderBackground =
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBackground);
        private static readonly Color PlaceholderText =
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultText);
        private static readonly Color PlaceholderMuted =
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultMutedText);
        private static readonly Color PlaceholderAccent =
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultAccent);

        private void DrawGpuUnavailablePlaceholder(Graphics g)
        {
            Rectangle bounds = ClientRectangle;
            g.Clear(PlaceholderBackground);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;

            using var titleBrush = new SolidBrush(PlaceholderAccent);
            using var textBrush = new SolidBrush(PlaceholderText);
            using var mutedBrush = new SolidBrush(PlaceholderMuted);
            using var center = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter
            };
            using var titleFont = new Font(SystemFonts.DialogFont, FontStyle.Bold);
            using var textFont = new Font(SystemFonts.DialogFont, FontStyle.Regular);

            string reason = _gpuPlaceholderReason ?? "gpu_unavailable";
            if (bounds.Height < 96)
            {
                var compactRect = new RectangleF(8, 4, bounds.Width - 16, Math.Max(16, bounds.Height - 8));
                g.DrawString($"该主题需要 GPU 渲染 · 本机不可用 [{reason}]", textFont, textBrush, compactRect, center);
                return;
            }

            var titleRect = new RectangleF(8, bounds.Height * 0.36f, bounds.Width - 16, 26);
            g.DrawString("该主题需要 GPU 渲染", titleFont, titleBrush, titleRect, center);

            var reasonRect = new RectangleF(8, titleRect.Bottom + 2, bounds.Width - 16, 16);
            g.DrawString($"本机不可用 [{reason}]", textFont, textBrush, reasonRect, center);

            var guideRect = new RectangleF(10, reasonRect.Bottom + 4, bounds.Width - 20, 30);
            g.DrawString(
                "预览区不可用；编辑与 JSON 导出仍可继续",
                textFont, mutedBrush, guideRect, center);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_disposed) return;

            if (_gpuPreview?.IsActive == true && _gpuPreview.Visible)
            {
                return;
            }

            if (_gpuPreview?.Error is not null && _gpuPlaceholderReason is null)
            {
                EnterGpuPlaceholder("gpu_preview_runtime_failed: " + _gpuPreview.Error);
            }

            DrawGpuUnavailablePlaceholder(e.Graphics);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _geometryUpdatePending = false;
                if (_geometryParent is not null)
                    _geometryParent.SizeChanged -= OnGeometryParentSizeChanged;
                _geometryParent = null;

                _gpuPreview?.Dispose();
                _gpuPreview = null;
            }
            base.Dispose(disposing);
        }

        internal void SetResizeSuspended(bool suspended)
        {
            if (_resizeSuspended == suspended) return;
            _resizeSuspended = suspended;
            if (!suspended && !_disposed && IsHandleCreated)
            {
                ApplyPreviewGeometry(updateGpu: true);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!_isApplyingGeometry && !_resizeSuspended) ApplyPreviewGeometry();
        }

        protected override void OnParentChanged(EventArgs e)
        {
            if (_geometryParent is not null)
                _geometryParent.SizeChanged -= OnGeometryParentSizeChanged;
            base.OnParentChanged(e);
            _geometryUpdatePending = false;
            _geometryParent = Parent;
            if (_geometryParent is not null)
                _geometryParent.SizeChanged += OnGeometryParentSizeChanged;
            QueueGeometryUpdate();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            _naturalContentSize = Size.Empty;
            QueueGeometryUpdate();
        }

        private void OnGeometryParentSizeChanged(object? sender, EventArgs e) => QueueGeometryUpdate();

        private void QueueGeometryUpdate()
        {
            if (_disposed || !IsHandleCreated || _geometryUpdatePending || _resizeSuspended) return;
            _geometryUpdatePending = true;
            Control? expectedParent = Parent;
            BeginInvoke(new Action(() =>
            {
                _geometryUpdatePending = false;
                if (!_disposed && !_resizeSuspended && IsHandleCreated && ReferenceEquals(Parent, expectedParent))
                    ApplyPreviewGeometry();
            }));
        }

        private void ApplyPreviewGeometry(bool updateGpu = true)
        {
            if (_disposed || _rawTheme is null || _isApplyingGeometry) return;
            _isApplyingGeometry = true;
            try
            {
                float dpi = GetDpiScale();
                int panelWidth = Math.Max(1, PreviewGeometry.Round(Settings.Load().PanelWidth * dpi));
                float previousScale = _displayScale;
                bool naturalChanged = _naturalContentSize.IsEmpty || _naturalDpiScale != dpi ||
                    _naturalPanelWidth != panelWidth;
                if (naturalChanged)
                {
                    _dpiScale = dpi;
                    _naturalDpiScale = dpi;
                    _naturalPanelWidth = panelWidth;
                    Padding = new Padding(PreviewGeometry.Round(5 * dpi));
                    Theme naturalTheme = CreatePreviewTheme(_rawTheme, dpi);
                    naturalTheme.Layout.Width = panelWidth;
                    _groups.Clear();
                    _groups.AddRange(CreateMockGroups());
                    int height = new UILayout(naturalTheme).Build(_groups);
                    int topPad = PreviewGeometry.Round(2 * dpi);
                    PreviewGeometry.OffsetGroups(_groups, topPad);
                    _naturalContentSize = new Size(panelWidth, Math.Max(1, height + topPad));
                }

                if (Parent is not null && IsHandleCreated)
                {
                    Rectangle avail = Parent.ClientRectangle;
                    avail = Rectangle.FromLTRB(avail.Left + Parent.Padding.Left,
                        avail.Top + Parent.Padding.Top, avail.Right - Parent.Padding.Right,
                        avail.Bottom - Parent.Padding.Bottom);
                    if (avail.Width > 0 && avail.Height > 0)
                    {
                        Rectangle desired;
                        if (_shape != PreviewShape.Vertical)
                        {
                            _displayScale = 1f;
                            desired = avail;
                        }
                        else
                        {
                            int chromeW = Width - ClientSize.Width + Padding.Horizontal;
                            int chromeH = Height - ClientSize.Height + Padding.Vertical;
                            _displayScale = Math.Max(PreviewGeometry.MinimumScale, (float)Math.Min(1d,
                                Math.Min(Math.Max(1, avail.Width - chromeW) / (double)_naturalContentSize.Width,
                                    Math.Max(1, avail.Height - chromeH) / (double)_naturalContentSize.Height)));
                            int width = Math.Max(1, PreviewGeometry.Round(_naturalContentSize.Width * _displayScale)) + chromeW;
                            int height = Math.Max(1, PreviewGeometry.Round(_naturalContentSize.Height * _displayScale)) + chromeH;
                            desired = new Rectangle(avail.Left + (avail.Width - width) / 2,
                                avail.Top + (avail.Height - height) / 2, width, height);
                        }
                        if (Bounds != desired) Bounds = desired;
                    }
                }

                Rectangle contentBounds = PreviewContentBounds;
                bool childChanged = _gpuPreview is not null && _gpuPreview.Bounds != contentBounds;
                bool needsFullGpuUpdate = updateGpu && _gpuPreview is { IsActive: true, Error: null } &&
                    (naturalChanged || previousScale != _displayScale);
                if (needsFullGpuUpdate)
                {
                    UpdateGpuPreview();
                }
                else if (updateGpu && childChanged && _gpuPreview is not null)
                {
                    _gpuPreview.Bounds = contentBounds;
                }
                if (!IsGpuPreviewActive)
                {
                    Invalidate();
                }
            }
            finally { _isApplyingGeometry = false; }
        }

        private float GetDpiScale()
        {
            try
            {
                int dpi = DeviceDpi;
                if (dpi > 0) return dpi / 96f;
            }
            catch
            {
            }

            using (Graphics g = CreateGraphics())
            {
                if (g != null) return g.DpiX / 96f;
            }

            return 1.0f;
        }
    }
}
