using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.UI.Helpers
{
    /// <summary>
    /// 窗口轮廓策略：把 GPU 材质轮廓或占位态翻译成窗口级形状（DWM 角偏好 + Region）。
    /// </summary>
    public enum WindowShapeStrategy
    {
        /// <summary>系统圆角（用于 GPU 不可用占位态）：Region 交回系统，DWM 角偏好 = ROUND(2)。</summary>
        SystemRounded = 0,

        /// <summary>切角（用于 CyberPunk / NixieBrass 等切角着色器）：Region = 8 顶点切角路径，DWM = DONOTROUND(1)。</summary>
        Chamfered = 1,

        /// <summary>圆角（用于 LiquidGlass / Nebula / CRT 等圆角着色器）：Region = 圆角路径，GPU 模式下 DWM = DONOTROUND(1)。</summary>
        Rounded = 2,

        /// <summary>DirectComposition 逐像素透明合成：不设 1-bit Region，关闭系统圆角，由着色器输出真 8-bit 亚像素边缘与外阴影。</summary>
        DirectComposition = 3
    }

    /// <summary>一次窗口轮廓应用的结果。</summary>
    public readonly struct WindowShapeResult
    {
        public WindowShapeResult(
            bool applied,
            bool skipped,
            WindowShapeStrategy strategy,
            int cornerPreference,
            bool regionApplied,
            Rectangle clientBounds,
            int cornerLengthPx,
            int radiusPx,
            string note)
        {
            Applied = applied;
            Skipped = skipped;
            Strategy = strategy;
            CornerPreference = cornerPreference;
            RegionApplied = regionApplied;
            ClientBounds = clientBounds;
            CornerLengthPx = cornerLengthPx;
            RadiusPx = radiusPx;
            Note = note ?? string.Empty;
        }

        public bool Applied { get; }
        public bool Skipped { get; }
        public WindowShapeStrategy Strategy { get; }
        public int CornerPreference { get; }
        public bool RegionApplied { get; }
        public Rectangle ClientBounds { get; }
        public int CornerLengthPx { get; }
        public int RadiusPx { get; }
        public string Note { get; }
    }

    /// <summary>窗口轮廓规格（物理像素）。</summary>
    public readonly struct WindowOutlineSpec
    {
        public WindowOutlineSpec(
            WindowShapeStrategy strategy,
            Rectangle clientBounds,
            int radiusPx = 0,
            int cornerLengthPx = 0,
            bool disableSystemRounding = false)
        {
            Strategy = strategy;
            ClientBounds = clientBounds;
            RadiusPx = Math.Max(0, radiusPx);
            CornerLengthPx = Math.Max(0, cornerLengthPx);
            DisableSystemRounding = disableSystemRounding;
        }

        public WindowShapeStrategy Strategy { get; }
        public Rectangle ClientBounds { get; }
        public int RadiusPx { get; }
        public int CornerLengthPx { get; }
        public bool DisableSystemRounding { get; }

        public static WindowOutlineSpec SystemRounded(Rectangle clientBounds, int fallbackRadiusPx = 0) =>
            new(WindowShapeStrategy.SystemRounded, clientBounds, radiusPx: fallbackRadiusPx, cornerLengthPx: 0, disableSystemRounding: false);

        public static WindowOutlineSpec GpuRounded(Rectangle clientBounds, int radiusPx) =>
            new(WindowShapeStrategy.Rounded, clientBounds, radiusPx: radiusPx, cornerLengthPx: 0, disableSystemRounding: true);

        public static WindowOutlineSpec GpuChamfered(Rectangle clientBounds, int cornerLengthPx) =>
            new(WindowShapeStrategy.Chamfered, clientBounds, radiusPx: 0, cornerLengthPx: cornerLengthPx, disableSystemRounding: true);

        public static WindowOutlineSpec DirectComposition(Rectangle clientBounds) =>
            new(WindowShapeStrategy.DirectComposition, clientBounds, radiusPx: 0, cornerLengthPx: 0, disableSystemRounding: true);
    }

    /// <summary>窗口轮廓控制器运行时计数（只读）。</summary>
    public sealed class WindowAppearanceDiagnostics
    {
        public int ApplyCount { get; internal set; }
        public int DwmCornerCalls { get; internal set; }
        public int DwmCornerFailures { get; internal set; }
        public int LastDwmHr { get; internal set; }
        public int DwmBorderCalls { get; internal set; }
        public int PathsCreated { get; internal set; }
        public int PathsDisposed { get; internal set; }
        public int RegionsCreated { get; internal set; }
        public int RegionsDisposedByController { get; internal set; }
        public int SkippedNoHandle { get; internal set; }
        public int OffThreadRejections { get; internal set; }
        public int LastWindowDeviceDpi { get; internal set; }
    }

    /// <summary>
    /// 窗口外观控制器：只管理 DWM 角偏好与 <see cref="Control.Region"/>，使窗口裁剪几何与 GPU 着色器轮廓严格一致。
    /// <para>Region 赋给 <see cref="Control.Region"/> 后由 WinForms 持有并释放，本类只负责及时释放临时 <see cref="GraphicsPath"/>。</para>
    /// </summary>
    public sealed class WindowAppearanceController : IDisposable
    {
        public const int DwmwaWindowCornerPreference = 33;
        public const int DwmwaBorderColor = 34;
        public const int DwmcpDefault = 0;
        public const int DwmcpDoNotRound = 1;
        public const int DwmcpRound = 2;
        public const int DwmcpRoundSmall = 3;

        private const int DwmwaColorNone = unchecked((int)0xFFFFFFFE);

        private readonly Form _form;
        private readonly int _uiThreadId;
        private bool _disposed;
        private WindowOutlineSpec? _lastSpec;
        private bool _regionAssigned;

        public WindowAppearanceDiagnostics Diagnostics { get; } = new WindowAppearanceDiagnostics();
        public Form Form => _form;
        public int UiThreadId => _uiThreadId;
        public WindowShapeStrategy LastStrategy { get; private set; } = WindowShapeStrategy.SystemRounded;
        public int LastCornerPreference { get; private set; } = -1;
        public Rectangle LastClientBounds { get; private set; } = Rectangle.Empty;
        public int LastCornerLengthPx { get; private set; }
        public int LastRadiusPx { get; private set; }
        public bool HasAppliedRegion => _regionAssigned;

        /// <summary>返回当前窗口轮廓规格的回调，在 Resize / HandleCreated 时重新取同源几何。</summary>
        public Func<WindowOutlineSpec?>? SnapshotProvider { get; set; }

        public bool? DwmCornerSupportOverride { get; internal set; }

        public delegate int DwmSetWindowAttributeHook(IntPtr hwnd, int attribute, ref int value, int size);
        internal DwmSetWindowAttributeHook? DwmSetWindowAttributeInterceptor { get; set; }

        public WindowAppearanceController(Form form)
        {
            _form = form ?? throw new ArgumentNullException(nameof(form));
            _uiThreadId = Environment.CurrentManagedThreadId;
        }

        /// <summary>
        /// 按多家族着色器几何参数计算 GPU 主面板窗口轮廓（与 Material*.hlsl 的面板外框几何对齐）：
        /// 1. LiquidGlass + FloatingToolbar → 圆角 round(cornerRadius * dpiScale * userScale)
        /// 2. LiquidGlass + NebulaAurora → 圆角 round(cornerRadius)（不截断 14、不乘 dpiScale）
        /// 3. LiquidGlass（标准）→ 圆角 round(min(cornerRadius, 14) * dpiScale)
        /// 4. CyberPunk + CrtPhosphor → 圆角 round(10 * dpiScale)
        /// 5. CyberPunk（标准 / NixieBrass）→ 8 顶点切角 primaryCut（不乘 dpiScale，NixieBrass 夹紧 [4, minHalf * 0.45]）
        /// </summary>
        public static WindowOutlineSpec ResolveGpuOutline(
            ThemeRenderingConfig? rendering,
            int deviceDpi,
            float userScale,
            Size clientSize)
        {
            Rectangle bounds = new(0, 0, Math.Max(0, clientSize.Width), Math.Max(0, clientSize.Height));
            if (rendering == null || !rendering.IsGpuRequested || bounds.Width <= 0 || bounds.Height <= 0)
            {
                return WindowOutlineSpec.SystemRounded(bounds);
            }

            string material = rendering.Material?.Trim().ToLowerInvariant() ?? string.Empty;
            MaterialKind materialKind = material switch
            {
                ThemeRenderingConfig.LiquidGlassMaterial => MaterialKind.LiquidGlass,
                ThemeRenderingConfig.CyberPunkMaterial => MaterialKind.CyberPunk,
                _ => MaterialKind.None
            };
            if (materialKind == MaterialKind.None)
            {
                return WindowOutlineSpec.SystemRounded(bounds);
            }

            MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(rendering, materialKind);
            float dpiScale = Math.Max(1f, deviceDpi / 96f);
            float minHalf = Math.Min(bounds.Width, bounds.Height) / 2f;

            if (materialKind == MaterialKind.LiquidGlass)
            {
                if (settings.GlassStyle == GlassSurfaceStyle.FloatingToolbar)
                {
                    int toolbarRadius = SceneMaterialLayoutBuilder.ToolbarCornerRadius(
                        settings.CornerRadius, deviceDpi, userScale, bounds.Width, bounds.Height);
                    return WindowOutlineSpec.GpuRounded(bounds, toolbarRadius);
                }

                if (settings.VisualPreset == GpuVisualPreset.NebulaAurora)
                {
                    int nebulaRadius = (int)Math.Min(
                        MathF.Round(settings.CornerRadius, MidpointRounding.AwayFromZero),
                        minHalf);
                    return WindowOutlineSpec.GpuRounded(bounds, nebulaRadius);
                }

                int standardRadius = (int)Math.Min(
                    MathF.Round(Math.Min(settings.CornerRadius, 14f) * dpiScale, MidpointRounding.AwayFromZero),
                    minHalf);
                return WindowOutlineSpec.GpuRounded(bounds, standardRadius);
            }

            // CyberPunk 系列
            if (settings.VisualPreset == GpuVisualPreset.CrtPhosphor)
            {
                int crtRadius = (int)Math.Min(
                    MathF.Round(10f * dpiScale, MidpointRounding.AwayFromZero),
                    minHalf);
                return WindowOutlineSpec.GpuRounded(bounds, crtRadius);
            }

            float rawCut = settings.VisualPreset == GpuVisualPreset.NixieBrass
                ? Math.Clamp(settings.PrimaryCut, 4f, Math.Max(4f, minHalf * 0.45f))
                : settings.PrimaryCut;
            int cutPx = (int)MathF.Round(rawCut, MidpointRounding.AwayFromZero);
            return WindowOutlineSpec.GpuChamfered(bounds, cutPx);
        }

        public WindowShapeResult Apply(WindowOutlineSpec spec)
        {
            EnsureUiThread(nameof(Apply));
            ThrowIfDisposed();

            _lastSpec = spec;
            return ApplyShape(spec);
        }

        public WindowShapeResult Reapply()
        {
            EnsureUiThread(nameof(Reapply));
            ThrowIfDisposed();

            WindowOutlineSpec? current = ResolveCurrentSnapshot();
            if (current.HasValue)
            {
                return Apply(current.Value);
            }

            if (!_lastSpec.HasValue)
            {
                return new WindowShapeResult(false, true, WindowShapeStrategy.SystemRounded, -1, false,
                    Rectangle.Empty, 0, 0, "尚未应用过窗口轮廓，无需重算");
            }

            WindowOutlineSpec prev = _lastSpec.Value;
            Rectangle bounds = NormalizeToClientOrigin(_form.ClientRectangle);
            return ApplyShape(new WindowOutlineSpec(
                prev.Strategy,
                bounds,
                prev.RadiusPx,
                prev.CornerLengthPx,
                prev.DisableSystemRounding));
        }

        private WindowOutlineSpec? ResolveCurrentSnapshot()
        {
            Func<WindowOutlineSpec?>? provider = SnapshotProvider;
            if (provider == null) return null;

            try
            {
                return provider();
            }
            catch
            {
                return null;
            }
        }

        public void OnHandleCreated()
        {
            EnsureUiThread(nameof(OnHandleCreated));
            if (_disposed) return;
            Reapply();
        }

        public void OnHandleDestroyed()
        {
            EnsureUiThread(nameof(OnHandleDestroyed));
            if (_disposed) return;

            _regionAssigned = false;
            try
            {
                if (!_form.IsDisposed) _form.Region = null;
            }
            catch
            {
            }
        }

        public WindowShapeResult Reset()
        {
            EnsureUiThread(nameof(Reset));
            ThrowIfDisposed();

            _lastSpec = null;
            return ApplyShape(WindowOutlineSpec.SystemRounded(NormalizeToClientOrigin(_form.ClientRectangle)));
        }

        public bool TryGetCurrentCornerPreference(out int value)
        {
            value = -1;
            try
            {
                if (_form.IsDisposed || !_form.IsHandleCreated) return false;
                int raw = 0;
                int hr = DwmGetWindowAttribute(_form.Handle, DwmwaWindowCornerPreference, out raw, sizeof(int));
                if (hr != 0) return false;
                value = raw;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (!_form.IsDisposed) _form.Region = null;
            }
            catch
            {
            }

            _regionAssigned = false;
            _lastSpec = null;
        }

        private WindowShapeResult ApplyShape(WindowOutlineSpec spec)
        {
            Diagnostics.ApplyCount++;

            Rectangle bounds = NormalizeToClientOrigin(spec.ClientBounds);
            bool dwmSupported = DwmCornerSupport;
            WindowShapeStrategy effectiveStrategy = spec.Strategy;
            if (effectiveStrategy == WindowShapeStrategy.SystemRounded && !dwmSupported && spec.RadiusPx > 0)
            {
                effectiveStrategy = WindowShapeStrategy.Rounded;
            }

            int preference = (spec.DisableSystemRounding || effectiveStrategy == WindowShapeStrategy.Chamfered)
                ? DwmcpDoNotRound
                : DwmcpRound;

            LastStrategy = effectiveStrategy;
            LastCornerPreference = -1;
            LastClientBounds = bounds;
            LastCornerLengthPx = spec.CornerLengthPx;
            LastRadiusPx = spec.RadiusPx;
            if (_form.IsHandleCreated) Diagnostics.LastWindowDeviceDpi = _form.DeviceDpi;

            if (_form.IsDisposed || !_form.IsHandleCreated)
            {
                Diagnostics.SkippedNoHandle++;
                ReleaseRegion();
                return new WindowShapeResult(false, true, effectiveStrategy, -1, false, bounds,
                    spec.CornerLengthPx, spec.RadiusPx, "窗口句柄不可用，已跳过全部 Win32 调用");
            }

            int hr = SetCornerPreference(preference);
            LastCornerPreference = preference;

            bool regionApplied = false;
            string note;
            switch (effectiveStrategy)
            {
                case WindowShapeStrategy.Chamfered:
                    regionApplied = ApplyChamferRegion(bounds, spec.CornerLengthPx);
                    note = "GPU 切角轮廓：Region=切角路径，DWM=DONOTROUND(1)";
                    break;

                case WindowShapeStrategy.Rounded:
                    regionApplied = ApplyRoundedRegion(bounds, spec.RadiusPx);
                    note = spec.DisableSystemRounding
                        ? "GPU 圆角轮廓：Region=匹配圆角路径，DWM=DONOTROUND(1)"
                        : "圆角轮廓：Region=圆角路径，DWM=ROUND(2)";
                    break;

                case WindowShapeStrategy.DirectComposition:
                    ReleaseRegion();
                    note = "DirectComposition 逐像素透明轮廓：Region=null，DWM=DONOTROUND(1)";
                    break;

                default:
                    ReleaseRegion();
                    note = "占位态系统圆角：Region 交回系统，DWM=ROUND(2)";
                    break;
            }

            if (hr != 0) note += $"（DWM 角偏好写入失败 HRESULT=0x{hr:X8}）";

            return new WindowShapeResult(true, false, effectiveStrategy, preference, regionApplied, bounds,
                spec.CornerLengthPx, spec.RadiusPx, note);
        }

        private bool ApplyChamferRegion(Rectangle bounds, int cornerLengthPx)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) { ReleaseRegion(); return false; }

            using GraphicsPath path = BuildChamferPath(bounds, cornerLengthPx);
            Diagnostics.PathsCreated++;
            try
            {
                return AssignPathRegion(path);
            }
            finally
            {
                Diagnostics.PathsDisposed++;
            }
        }

        private bool ApplyRoundedRegion(Rectangle bounds, int radiusPx)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || radiusPx <= 0) { ReleaseRegion(); return false; }

            using GraphicsPath path = BuildRoundedPath(bounds, radiusPx);
            Diagnostics.PathsCreated++;
            try
            {
                return AssignPathRegion(path);
            }
            finally
            {
                Diagnostics.PathsDisposed++;
            }
        }

        private bool AssignPathRegion(GraphicsPath path)
        {
            if (path.PointCount == 0)
            {
                ReleaseRegion();
                return false;
            }

            Region region = new Region(path);
            Diagnostics.RegionsCreated++;
            _form.Region = region;
            _regionAssigned = true;
            return true;
        }

        private void ReleaseRegion()
        {
            if (!_regionAssigned) return;
            _regionAssigned = false;
            if (_form.IsDisposed) return;
            _form.Region = null;
        }

        private static GraphicsPath BuildChamferPath(Rectangle rect, int cornerPx)
        {
            GraphicsPath path = new GraphicsPath();
            int c = ClampCornerLengthPx(cornerPx, rect);
            if (c <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }

            float x = rect.X;
            float y = rect.Y;
            float w = rect.Width;
            float h = rect.Height;
            float f = c;
            path.AddPolygon(new[]
            {
                new PointF(x + f,     y),
                new PointF(x + w - f, y),
                new PointF(x + w,     y + f),
                new PointF(x + w,     y + h - f),
                new PointF(x + w - f, y + h),
                new PointF(x + f,     y + h),
                new PointF(x,         y + h - f),
                new PointF(x,         y + f)
            });
            path.CloseFigure();
            return path;
        }

        private static GraphicsPath BuildRoundedPath(Rectangle rect, int radiusPx)
        {
            GraphicsPath path = new GraphicsPath();
            int r = ClampRadiusPx(radiusPx, rect);
            if (r <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }

            float x = rect.X;
            float y = rect.Y;
            float w = rect.Width;
            float h = rect.Height;
            float d = r * 2f;

            path.AddArc(x,         y,         d, d, 180f, 90f);
            path.AddLine(x + r,    y,         x + w - r, y);
            path.AddArc(x + w - d, y,         d, d, 270f, 90f);
            path.AddLine(x + w,    y + r,     x + w, y + h - r);
            path.AddArc(x + w - d, y + h - d, d, d,   0f, 90f);
            path.AddLine(x + w - r, y + h,    x + r, y + h);
            path.AddArc(x,         y + h - d, d, d,  90f, 90f);
            path.AddLine(x,        y + h - r, x, y + r);
            path.CloseFigure();
            return path;
        }

        private static int ClampCornerLengthPx(int lengthPx, Rectangle bounds)
        {
            if (lengthPx <= 0) return 0;
            int limit = Math.Min(bounds.Width, bounds.Height);
            if (limit <= 0) return 0;
            int c = Math.Min(lengthPx, limit / 2);
            if (2 * c >= limit) c = Math.Max(0, (limit - 1) / 2);
            return c;
        }

        private static int ClampRadiusPx(int radiusPx, Rectangle bounds)
        {
            if (radiusPx <= 0) return 0;
            int max = Math.Min(bounds.Width, bounds.Height) / 2;
            return max <= 0 ? 0 : Math.Min(radiusPx, max);
        }

        private int SetCornerPreference(int preference)
        {
            if (!DwmCornerSupport) return 0;

            int value = preference;
            int hr = DwmSetWindowAttributeInterceptor != null
                ? DwmSetWindowAttributeInterceptor(_form.Handle, DwmwaWindowCornerPreference, ref value, sizeof(int))
                : DwmSetWindowAttribute(_form.Handle, DwmwaWindowCornerPreference, ref value, sizeof(int));

            Diagnostics.DwmCornerCalls++;
            Diagnostics.LastDwmHr = hr;
            if (hr != 0) Diagnostics.DwmCornerFailures++;

            int borderColor = DwmwaColorNone;
            if (DwmSetWindowAttributeInterceptor != null)
            {
                DwmSetWindowAttributeInterceptor(_form.Handle, DwmwaBorderColor, ref borderColor, sizeof(int));
            }
            else
            {
                DwmSetWindowAttribute(_form.Handle, DwmwaBorderColor, ref borderColor, sizeof(int));
            }
            Diagnostics.DwmBorderCalls++;

            return hr;
        }

        public bool DwmCornerSupport => DwmCornerSupportOverride ?? DetectDwmCornerSupport();

        private static bool DetectDwmCornerSupport()
        {
            Version v = Environment.OSVersion.Version;
            return v.Major > 10 || (v.Major == 10 && v.Build >= 22000);
        }

        private static Rectangle NormalizeToClientOrigin(Rectangle bounds) =>
            new(0, 0, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height));

        private void EnsureUiThread(string operation)
        {
            int current = Environment.CurrentManagedThreadId;
            if (current != _uiThreadId)
            {
                Diagnostics.OffThreadRejections++;
                throw new InvalidOperationException(
                    $"WindowAppearanceController.{operation} 必须在 UI 线程（{_uiThreadId}）调用，当前线程为 {current}。");
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WindowAppearanceController));
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    }
}
