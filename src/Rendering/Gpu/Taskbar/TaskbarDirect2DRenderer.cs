using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LiteMonitor.Core;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Surface;
using LiteMonitor.src.Core;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct2D1.D2D1;
using static Vortice.DirectWrite.DWrite;

namespace LiteMonitor.Rendering.Gpu.Taskbar;

public enum TaskbarVisualStyleMode
{
    Clean = 0,
    GlassPill = 1,
    MiniSparkline = 2
}

/// <summary>
/// Windows 11+ 任务栏 DirectComposition + Direct2D 1.1 原生透明合成渲染器。
/// 持有独立轻量 D3D11 设备、离屏 BGRA8 纹理与持久化 Direct2D/DirectWrite 上下文，
/// 通过 <see cref="CompositionSwapChainTarget"/> 配合 <c>syncInterval: 0</c> 非阻塞提交，
/// 彻底消除 GDI 色键透明锯齿并支持 Clean / GlassPill / MiniSparkline 三种原生视觉风格。
/// </summary>
public sealed class TaskbarDirect2DRenderer : IDisposable
{
    private readonly GpuResourceLedger _ledger;
    private readonly D3D11DeviceService _deviceService;
    private readonly CompositionSwapChainTarget? _swapChainTarget;
    private readonly ID2D1Factory7 _d2dFactory;
    private readonly IDWriteFactory _writeFactory;
    private readonly ID2D1Device _d2dDevice;
    private readonly ID2D1DeviceContext _context;

    private GpuOwnedResource<ID3D11Texture2D>? _offscreenTexture;
    private ID2D1Bitmap1? _targetBitmap;
    private IDWriteTextFormat? _textFormat;
    private string _cachedFontKey = string.Empty;

    private ID2D1SolidColorBrush _brushPrimary;
    private ID2D1SolidColorBrush _brushShadow;
    private ID2D1SolidColorBrush _brushPillFill;
    private ID2D1SolidColorBrush _brushPillStroke;
    private ID2D1SolidColorBrush _brushDivider;
    private ID2D1SolidColorBrush _brushSparkStroke;
    private ID2D1SolidColorBrush _brushSparkFill;

    private int _width;
    private int _height;
    private string _lastFrameSignature = string.Empty;
    private bool _disposed;

    private TaskbarDirect2DRenderer(
        GpuResourceLedger ledger,
        D3D11DeviceService deviceService,
        CompositionSwapChainTarget? swapChainTarget,
        ID2D1Factory7 d2dFactory,
        IDWriteFactory writeFactory,
        ID2D1Device d2dDevice,
        ID2D1DeviceContext context,
        int width,
        int height)
    {
        _ledger = ledger;
        _deviceService = deviceService;
        _swapChainTarget = swapChainTarget;
        _d2dFactory = d2dFactory;
        _writeFactory = writeFactory;
        _d2dDevice = d2dDevice;
        _context = context;
        _context.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        _context.AntialiasMode = AntialiasMode.PerPrimitive;
        _context.SetDpi(96f, 96f);

        _brushPrimary = _context.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
        _brushShadow = _context.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.32f));
        _brushPillFill = _context.CreateSolidColorBrush(new Color4(0.08f, 0.10f, 0.14f, 0.56f));
        _brushPillStroke = _context.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.16f));
        _brushDivider = _context.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.12f));
        _brushSparkStroke = _context.CreateSolidColorBrush(new Color4(0.4f, 1f, 0.6f, 0.72f));
        _brushSparkFill = _context.CreateSolidColorBrush(new Color4(0.4f, 1f, 0.6f, 0.18f));

        RecreateOffscreenTarget(width, height);
    }

    public bool IsOffscreen => _swapChainTarget is null;
    public int Width => _width;
    public int Height => _height;
    public long PresentedFrames { get; private set; }

    public static TaskbarVisualStyleMode ParseStyle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return TaskbarVisualStyleMode.Clean;
        return raw.Trim().ToLowerInvariant() switch
        {
            "glasspill" or "pill" or "glass" => TaskbarVisualStyleMode.GlassPill,
            "minisparkline" or "sparkline" => TaskbarVisualStyleMode.MiniSparkline,
            _ => TaskbarVisualStyleMode.Clean
        };
    }

    public static bool IsHardwareSupported()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return false;
        }

        try
        {
            GpuCapabilityProbeResult result = GpuCapabilityProbe.Probe();
            return result.Availability == GpuAvailability.Available;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryCreate(
        IntPtr windowHandle,
        int width,
        int height,
        out TaskbarDirect2DRenderer? renderer,
        out string? errorMessage)
    {
        renderer = null;
        errorMessage = null;
        if (windowHandle == IntPtr.Zero)
        {
            errorMessage = "Invalid taskbar window handle.";
            return false;
        }

        return TryCreateCore(windowHandle, width, height, out renderer, out errorMessage);
    }

    public static bool TryCreateOffscreen(
        int width,
        int height,
        out TaskbarDirect2DRenderer? renderer,
        out string? errorMessage)
    {
        return TryCreateCore(IntPtr.Zero, width, height, out renderer, out errorMessage);
    }

    private static bool TryCreateCore(
        IntPtr windowHandle,
        int width,
        int height,
        out TaskbarDirect2DRenderer? renderer,
        out string? errorMessage)
    {
        renderer = null;
        errorMessage = null;

        int safeW = Math.Clamp(width, 1, 4096);
        int safeH = Math.Clamp(height, 1, 512);
        var generations = new RenderGenerations(1, 1, 1, 1, 1);
        var ledger = new GpuResourceLedger(byteBudget: 64L * 1024 * 1024, resourceBudget: 32);

        D3D11DeviceService? deviceService = null;
        CompositionSwapChainTarget? swapChain = null;
        ID2D1Factory7? d2dFactory = null;
        IDWriteFactory? writeFactory = null;
        ID2D1Device? d2dDevice = null;
        ID2D1DeviceContext? d2dContext = null;

        try
        {
            if (!D3D11DeviceService.TryCreate(ledger, generations, out deviceService, out _, out errorMessage) ||
                deviceService is null)
            {
                return false;
            }

            if (windowHandle != IntPtr.Zero)
            {
                swapChain = new CompositionSwapChainTarget(
                    deviceService,
                    ledger,
                    windowHandle,
                    safeW,
                    safeH,
                    generations);
            }

            d2dFactory = D2D1CreateFactory<ID2D1Factory7>(
                Vortice.Direct2D1.FactoryType.SingleThreaded,
                DebugLevel.None);
            writeFactory = DWriteCreateFactory<IDWriteFactory>();

            using IDXGIDevice dxgiDevice = deviceService.Device.QueryInterface<IDXGIDevice>();
            d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
            d2dContext = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);

            renderer = new TaskbarDirect2DRenderer(
                ledger,
                deviceService,
                swapChain,
                d2dFactory,
                writeFactory,
                d2dDevice,
                d2dContext,
                safeW,
                safeH);
            deviceService = null;
            swapChain = null;
            d2dFactory = null;
            writeFactory = null;
            d2dDevice = null;
            d2dContext = null;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            d2dContext?.Dispose();
            d2dDevice?.Dispose();
            writeFactory?.Dispose();
            d2dFactory?.Dispose();
            swapChain?.Dispose();
            deviceService?.Dispose();
            return false;
        }
    }

    public bool TryRenderAndPresent(
        IReadOnlyList<Column> cols,
        Settings cfg,
        bool isLightTheme,
        int width,
        int height,
        float dpiScale,
        ITrendSeriesReader? primaryTrends,
        ITrendSeriesReader? secondaryTrends,
        bool force = false)
    {
        if (_disposed) return false;
        int safeW = Math.Clamp(width, 1, 4096);
        int safeH = Math.Clamp(height, 1, 512);
        float safeDpi = float.IsFinite(dpiScale) && dpiScale > 0.25f ? Math.Clamp(dpiScale, 0.5f, 4f) : 1f;
        TaskbarVisualStyleMode styleMode = ParseStyle(cfg.TaskbarVisualStyle);

        try
        {
            bool resized = safeW != _width || safeH != _height;
            if (resized)
            {
                ResizeInternal(safeW, safeH);
                force = true;
            }

            string signature = BuildFrameSignature(
                cols,
                cfg,
                isLightTheme,
                styleMode,
                safeW,
                safeH,
                safeDpi,
                primaryTrends,
                secondaryTrends);
            if (!force && string.Equals(signature, _lastFrameSignature, StringComparison.Ordinal))
            {
                return true;
            }

            EnsureFontFormat(cfg, safeDpi);
            DrawFrame(cols, cfg, isLightTheme, styleMode, safeW, safeH, safeDpi, primaryTrends, secondaryTrends);

            if (_swapChainTarget is not null && _offscreenTexture is not null)
            {
                // syncInterval = 0：绝不在共享 WinForms UI 线程阻塞等待 VSync。
                _swapChainTarget.PresentFrom(_deviceService.Context, _offscreenTexture.Value, syncInterval: 0);
            }

            _lastFrameSignature = signature;
            PresentedFrames++;
            return true;
        }
        catch (Exception ex) when (ex is SharpGenException or COMException or InvalidOperationException)
        {
            return false;
        }
    }

    public byte[] ReadbackBgraPixels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_offscreenTexture is null)
        {
            return Array.Empty<byte>();
        }

        Texture2DDescription desc = new()
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        };

        using ID3D11Texture2D staging = _deviceService.Device.CreateTexture2D(desc);
        _deviceService.Context.CopyResource(staging, _offscreenTexture.Value);
        MappedSubresource mapped = _deviceService.Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowBytes = _width * 4;
            byte[] pixels = new byte[rowBytes * _height];
            for (int y = 0; y < _height; y++)
            {
                Marshal.Copy(IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch), pixels, y * rowBytes, rowBytes);
            }
            return pixels;
        }
        finally
        {
            _deviceService.Context.Unmap(staging, 0);
        }
    }

    private void ResizeInternal(int width, int height)
    {
        _context.Target = null;
        _targetBitmap?.Dispose();
        _targetBitmap = null;
        _offscreenTexture?.Dispose();
        _offscreenTexture = null;

        _swapChainTarget?.Resize(width, height);
        RecreateOffscreenTarget(width, height);
        _lastFrameSignature = string.Empty;
    }

    private void RecreateOffscreenTarget(int width, int height)
    {
        _width = width;
        _height = height;
        _offscreenTexture = _deviceService.CreateTexture(
            "taskbar-d2d-offscreen",
            (uint)width,
            (uint)height,
            Format.B8G8R8A8_UNorm,
            BindFlags.RenderTarget | BindFlags.ShaderResource,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            new RenderGenerations(1, 1, 1, 1, 1));

        using IDXGISurface surface = _offscreenTexture.Value.QueryInterface<IDXGISurface>();
        var props = new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _targetBitmap = _context.CreateBitmapFromDxgiSurface(surface, props);
    }

    private void EnsureFontFormat(Settings cfg, float dpiScale)
    {
        var style = cfg.GetStyle();
        float fontSizePx = Math.Clamp(style.Size * (96f / 72f) * dpiScale, 9f, 44f);
        string key = $"{style.Font}|{fontSizePx:F2}|{style.Bold}";
        if (_textFormat is not null && string.Equals(key, _cachedFontKey, StringComparison.Ordinal))
        {
            return;
        }

        _textFormat?.Dispose();
        _textFormat = null;

        FontWeight weight = style.Bold ? FontWeight.SemiBold : FontWeight.Normal;
        string family = string.IsNullOrWhiteSpace(style.Font) ? "Segoe UI Variable" : style.Font;
        try
        {
            _textFormat = _writeFactory.CreateTextFormat(
                family,
                weight,
                Vortice.DirectWrite.FontStyle.Normal,
                FontStretch.Normal,
                fontSizePx);
        }
        catch
        {
            _textFormat = _writeFactory.CreateTextFormat(
                "Segoe UI",
                weight,
                Vortice.DirectWrite.FontStyle.Normal,
                FontStretch.Normal,
                fontSizePx);
        }

        _textFormat.WordWrapping = WordWrapping.NoWrap;
        _textFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _cachedFontKey = key;
    }

    private void DrawFrame(
        IReadOnlyList<Column> cols,
        Settings cfg,
        bool isLightTheme,
        TaskbarVisualStyleMode styleMode,
        int width,
        int height,
        float dpiScale,
        ITrendSeriesReader? primaryTrends,
        ITrendSeriesReader? secondaryTrends)
    {
        if (_targetBitmap is null || _textFormat is null) return;

        _context.Target = _targetBitmap;
        _context.BeginDraw();
        try
        {
            _context.Clear(new Color4(0f, 0f, 0f, 0f));

            bool drawPill = styleMode is TaskbarVisualStyleMode.GlassPill or TaskbarVisualStyleMode.MiniSparkline;
            if (drawPill && cols.Count > 0)
            {
                DrawGlassPillBackdrop(cols, isLightTheme, width, height, dpiScale);
            }

            bool drawSparkline = styleMode == TaskbarVisualStyleMode.MiniSparkline;
            bool useCustom = cfg.TaskbarCustomStyle;
            Color4 customLabel = default, customSafe = default, customWarn = default, customCrit = default;
            if (useCustom)
            {
                useCustom = TryParseHtmlColor(cfg.TaskbarColorLabel, out customLabel)
                    && TryParseHtmlColor(cfg.TaskbarColorSafe, out customSafe)
                    && TryParseHtmlColor(cfg.TaskbarColorWarn, out customWarn)
                    && TryParseHtmlColor(cfg.TaskbarColorCrit, out customCrit);
            }

            foreach (Column col in cols)
            {
                if (col.Top is not null && col.Bottom is null && !col.Bounds.IsEmpty)
                {
                    if (drawSparkline)
                    {
                        DrawMiniSparkline(col.Top, col.Bounds, isLightTheme, useCustom, customSafe, customWarn, customCrit, dpiScale, primaryTrends, secondaryTrends);
                    }
                    DrawItem(col.Top, col.Bounds, isLightTheme, useCustom, customLabel, customSafe, customWarn, customCrit, dpiScale);
                    continue;
                }

                if (col.Top is not null && !col.BoundsTop.IsEmpty)
                {
                    if (drawSparkline)
                    {
                        DrawMiniSparkline(col.Top, col.BoundsTop, isLightTheme, useCustom, customSafe, customWarn, customCrit, dpiScale, primaryTrends, secondaryTrends);
                    }
                    DrawItem(col.Top, col.BoundsTop, isLightTheme, useCustom, customLabel, customSafe, customWarn, customCrit, dpiScale);
                }

                if (col.Bottom is not null && !col.BoundsBottom.IsEmpty)
                {
                    if (drawSparkline)
                    {
                        DrawMiniSparkline(col.Bottom, col.BoundsBottom, isLightTheme, useCustom, customSafe, customWarn, customCrit, dpiScale, primaryTrends, secondaryTrends);
                    }
                    DrawItem(col.Bottom, col.BoundsBottom, isLightTheme, useCustom, customLabel, customSafe, customWarn, customCrit, dpiScale);
                }
            }
        }
        finally
        {
            _context.EndDraw().CheckError();
            _context.Target = null;
        }
    }

    private void DrawGlassPillBackdrop(
        IReadOnlyList<Column> cols,
        bool isLightTheme,
        int width,
        int height,
        float dpiScale)
    {
        float marginX = MathF.Max(1f, 2f * dpiScale);
        float marginY = MathF.Max(2f, 3f * dpiScale);
        float pillW = MathF.Max(4f, width - marginX * 2f);
        float pillH = MathF.Max(4f, height - marginY * 2f);
        float radius = MathF.Min(pillH * 0.30f, 8f * dpiScale);

        var pillRect = new RoundedRectangle
        {
            Rect = new Rect(marginX, marginY, pillW, pillH),
            RadiusX = radius,
            RadiusY = radius
        };

        _brushPillFill.Color = isLightTheme
            ? new Color4(0.97f, 0.98f, 0.99f, 0.72f)
            : new Color4(0.08f, 0.10f, 0.14f, 0.56f);
        _brushPillStroke.Color = isLightTheme
            ? new Color4(0.06f, 0.09f, 0.16f, 0.14f)
            : new Color4(1f, 1f, 1f, 0.16f);
        _brushDivider.Color = isLightTheme
            ? new Color4(0.06f, 0.09f, 0.16f, 0.10f)
            : new Color4(1f, 1f, 1f, 0.10f);

        _context.FillRoundedRectangle(pillRect, _brushPillFill);
        _context.DrawRoundedRectangle(pillRect, _brushPillStroke, MathF.Max(1f, dpiScale));

        // 顶部细微高光折射边（贴近 Windows 11 原生控件质感）
        float insetX = marginX + radius * 0.75f;
        float rightX = marginX + pillW - radius * 0.75f;
        if (rightX > insetX + 4f)
        {
            _brushPillStroke.Color = isLightTheme
                ? new Color4(1f, 1f, 1f, 0.55f)
                : new Color4(1f, 1f, 1f, 0.24f);
            _context.DrawLine(
                new Vector2(insetX, marginY + 0.75f),
                new Vector2(rightX, marginY + 0.75f),
                _brushPillStroke,
                MathF.Max(0.75f, 0.8f * dpiScale));
        }

        // 列间极细分隔线
        for (int i = 1; i < cols.Count; i++)
        {
            Rectangle prev = cols[i - 1].Bounds;
            Rectangle curr = cols[i].Bounds;
            if (prev.IsEmpty || curr.IsEmpty) continue;
            float divX = (prev.Right + curr.Left) * 0.5f;
            if (divX > marginX + 4f && divX < width - marginX - 4f)
            {
                float padY = marginY + MathF.Max(4f, pillH * 0.20f);
                _context.DrawLine(
                    new Vector2(divX, padY),
                    new Vector2(divX, height - padY),
                    _brushDivider,
                    MathF.Max(0.75f, 0.75f * dpiScale));
            }
        }
    }

    private void DrawMiniSparkline(
        MetricItem item,
        Rectangle rc,
        bool isLightTheme,
        bool useCustom,
        Color4 customSafe,
        Color4 customWarn,
        Color4 customCrit,
        float dpiScale,
        ITrendSeriesReader? primaryTrends,
        ITrendSeriesReader? secondaryTrends)
    {
        if (rc.Width < 20 || rc.Height < 10) return;
        Span<double> samples = stackalloc double[18];
        int count = primaryTrends?.CopyRecentValues(item.Key, null, samples) ?? 0;
        if (count < 2 && secondaryTrends is not null)
        {
            count = secondaryTrends.CopyRecentValues(item.Key, null, samples);
        }
        if (count < 2) return;

        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            if (samples[i] < min) min = samples[i];
            if (samples[i] > max) max = samples[i];
        }

        string upper = item.Key.ToUpperInvariant();
        bool pctOrTemp = upper.Contains("LOAD") || upper.Contains("TEMP") || upper.Contains("PERCENT");
        double lo = pctOrTemp ? 0.0 : min;
        double hi = pctOrTemp ? Math.Max(100.0, max) : Math.Max(min + 1e-3, max);
        double span = Math.Max(1e-3, hi - lo);

        float padX = MathF.Max(2f, 2f * dpiScale);
        float left = rc.Left + padX;
        float right = rc.Right - padX;
        float top = rc.Top + rc.Height * 0.36f;
        float bottom = rc.Bottom - MathF.Max(1.5f, 1.5f * dpiScale);
        if (right <= left + 4f || bottom <= top + 2f) return;

        Color4 accent = ResolveValueColor(item.CachedColorState, isLightTheme, useCustom, customSafe, customWarn, customCrit);
        _brushSparkStroke.Color = new Color4(accent.R, accent.G, accent.B, isLightTheme ? 0.42f : 0.48f);
        _brushSparkFill.Color = new Color4(accent.R, accent.G, accent.B, isLightTheme ? 0.12f : 0.15f);

        using ID2D1PathGeometry strokePath = _d2dFactory.CreatePathGeometry();
        using ID2D1PathGeometry fillPath = _d2dFactory.CreatePathGeometry();
        using (ID2D1GeometrySink strokeSink = strokePath.Open())
        using (ID2D1GeometrySink fillSink = fillPath.Open())
        {
            float stepX = (right - left) / (count - 1);
            for (int i = 0; i < count; i++)
            {
                float norm = (float)Math.Clamp((samples[i] - lo) / span, 0.0, 1.0);
                float px = left + i * stepX;
                float py = bottom - norm * (bottom - top);
                var pt = new Vector2(px, py);
                if (i == 0)
                {
                    strokeSink.BeginFigure(pt, FigureBegin.Hollow);
                    fillSink.BeginFigure(new Vector2(px, bottom), FigureBegin.Filled);
                    fillSink.AddLine(pt);
                }
                else
                {
                    strokeSink.AddLine(pt);
                    fillSink.AddLine(pt);
                }
            }

            strokeSink.EndFigure(FigureEnd.Open);
            strokeSink.Close();

            fillSink.AddLine(new Vector2(right, bottom));
            fillSink.EndFigure(FigureEnd.Closed);
            fillSink.Close();
        }

        _context.FillGeometry(fillPath, _brushSparkFill, null);
        _context.DrawGeometry(strokePath, _brushSparkStroke, MathF.Max(1f, 1.1f * dpiScale));
    }

    private void DrawItem(
        MetricItem item,
        Rectangle rc,
        bool isLightTheme,
        bool useCustom,
        Color4 customLabel,
        Color4 customSafe,
        Color4 customWarn,
        Color4 customCrit,
        float dpiScale)
    {
        if (_textFormat is null || rc.Width <= 0 || rc.Height <= 0) return;

        string label = item.ShortLabel;
        bool hideLabel = string.IsNullOrEmpty(label) || label == " ";
        if (!hideLabel)
        {
            if (string.IsNullOrEmpty(label)) label = item.Label;
            if (string.IsNullOrEmpty(label)) label = item.Key;
        }

        string value = item.GetFormattedText(true);
        Color4 labelColor = useCustom
            ? customLabel
            : isLightTheme
                ? new Color4(0.08f, 0.08f, 0.09f, 1f)
                : new Color4(0.97f, 0.98f, 1.0f, 1f);
        Color4 valueColor = ResolveValueColor(item.CachedColorState, isLightTheme, useCustom, customSafe, customWarn, customCrit);
        Color4 haloColor = isLightTheme
            ? new Color4(1f, 1f, 1f, 0.22f)
            : new Color4(0f, 0f, 0f, 0.34f);

        float pad = MathF.Max(2f, 2f * dpiScale);
        var layoutRect = new Rect(rc.Left + pad, rc.Top, MathF.Max(1f, rc.Width - pad * 2f), rc.Height);
        float shadowOffset = MathF.Max(0.75f, 0.8f * dpiScale);

        if (hideLabel)
        {
            DrawCrispText(value, layoutRect, TextAlignment.Leading, valueColor, haloColor, shadowOffset);
            return;
        }

        DrawCrispText(label, layoutRect, TextAlignment.Leading, labelColor, haloColor, shadowOffset);
        DrawCrispText(value, layoutRect, TextAlignment.Trailing, valueColor, haloColor, shadowOffset);
    }

    private void DrawCrispText(
        string text,
        Rect rect,
        TextAlignment align,
        Color4 color,
        Color4 shadowColor,
        float shadowOffset)
    {
        if (_textFormat is null || string.IsNullOrEmpty(text)) return;

        _textFormat.TextAlignment = align;
        _brushShadow.Color = shadowColor;
        var shadowRect = new Rect(rect.X, rect.Y + shadowOffset, rect.Width, rect.Height);
        _context.DrawText(text, _textFormat, shadowRect, _brushShadow, DrawTextOptions.Clip);

        _brushPrimary.Color = color;
        _context.DrawText(text, _textFormat, rect, _brushPrimary, DrawTextOptions.Clip);
    }

    private static Color4 ResolveValueColor(
        int state,
        bool isLightTheme,
        bool useCustom,
        Color4 customSafe,
        Color4 customWarn,
        Color4 customCrit)
    {
        if (useCustom)
        {
            return state switch
            {
                >= 2 => customCrit,
                1 => customWarn,
                _ => customSafe
            };
        }

        if (isLightTheme)
        {
            return state switch
            {
                >= 2 => new Color4(0.78f, 0.16f, 0.18f, 1f),
                1 => new Color4(0.71f, 0.45f, 0.00f, 1f),
                _ => new Color4(0.00f, 0.52f, 0.27f, 1f)
            };
        }

        return state switch
        {
            >= 2 => new Color4(1.00f, 0.42f, 0.44f, 1f),
            1 => new Color4(1.00f, 0.84f, 0.38f, 1f),
            _ => new Color4(0.40f, 1.00f, 0.64f, 1f)
        };
    }

    private static bool TryParseHtmlColor(string? html, out Color4 color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(html)) return false;
        try
        {
            System.Drawing.Color c = ColorTranslator.FromHtml(html);
            color = new Color4(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildFrameSignature(
        IReadOnlyList<Column> cols,
        Settings cfg,
        bool isLightTheme,
        TaskbarVisualStyleMode styleMode,
        int width,
        int height,
        float dpiScale,
        ITrendSeriesReader? primaryTrends,
        ITrendSeriesReader? secondaryTrends)
    {
        var style = cfg.GetStyle();
        var sb = new StringBuilder(256);
        sb.Append(width).Append('x').Append(height)
            .Append('|').Append(dpiScale.ToString("F2", CultureInfo.InvariantCulture))
            .Append('|').Append(isLightTheme ? 'L' : 'D')
            .Append('|').Append((int)styleMode)
            .Append('|').Append(style.Font).Append(':').Append(style.Size.ToString("F1", CultureInfo.InvariantCulture)).Append(':').Append(style.Bold ? 'B' : 'R')
            .Append('|').Append(cfg.TaskbarCustomStyle ? $"{cfg.TaskbarColorLabel},{cfg.TaskbarColorSafe},{cfg.TaskbarColorWarn},{cfg.TaskbarColorCrit}" : "auto");

        Span<double> tail = stackalloc double[4];
        foreach (Column col in cols)
        {
            sb.Append('|').Append(col.Bounds.X).Append(',').Append(col.Bounds.Width);
            AppendItemSignature(sb, col.Top, styleMode == TaskbarVisualStyleMode.MiniSparkline, primaryTrends, secondaryTrends, tail);
            AppendItemSignature(sb, col.Bottom, styleMode == TaskbarVisualStyleMode.MiniSparkline, primaryTrends, secondaryTrends, tail);
        }

        return sb.ToString();
    }

    private static void AppendItemSignature(
        StringBuilder sb,
        MetricItem? item,
        bool includeTrend,
        ITrendSeriesReader? primaryTrends,
        ITrendSeriesReader? secondaryTrends,
        Span<double> tail)
    {
        if (item is null)
        {
            sb.Append(';');
            return;
        }

        string formatted = item.GetFormattedText(true);
        sb.Append(';').Append(item.ShortLabel).Append('=').Append(formatted).Append('#').Append(item.CachedColorState);
        if (includeTrend)
        {
            int n = primaryTrends?.CopyRecentValues(item.Key, null, tail) ?? 0;
            if (n < 2 && secondaryTrends is not null)
            {
                n = secondaryTrends.CopyRecentValues(item.Key, null, tail);
            }
            sb.Append('[').Append(n);
            if (n > 0)
            {
                sb.Append(':').Append(tail[n - 1].ToString("F1", CultureInfo.InvariantCulture));
            }
            sb.Append(']');
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _context.Target = null;
        _targetBitmap?.Dispose();
        _targetBitmap = null;
        _offscreenTexture?.Dispose();
        _offscreenTexture = null;
        _textFormat?.Dispose();
        _textFormat = null;

        _brushPrimary.Dispose();
        _brushShadow.Dispose();
        _brushPillFill.Dispose();
        _brushPillStroke.Dispose();
        _brushDivider.Dispose();
        _brushSparkStroke.Dispose();
        _brushSparkFill.Dispose();

        _context.Dispose();
        _d2dDevice.Dispose();
        _writeFactory.Dispose();
        _d2dFactory.Dispose();
        _swapChainTarget?.Dispose();
        _deviceService.Dispose();
    }
}
