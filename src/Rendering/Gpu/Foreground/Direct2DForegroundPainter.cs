using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct2D1.D2D1;
using static Vortice.DirectWrite.DWrite;

namespace LiteMonitor.Rendering.Gpu.Foreground;

/// <summary>
/// Direct2D 1.1 持久化前景绘制器：
/// - 单份 <see cref="ID2D1Factory7"/> + <see cref="IDWriteFactory"/> + <see cref="ID2D1Device"/> + <see cref="ID2D1DeviceContext"/>
///   在会话生命周期内跨 Resize / 换肤复用，消除重复建厂开销；
/// - 支持同一画刷池无缝切换绘制主前景 <see cref="ID2D1Bitmap1"/> 与可选自发光 <see cref="ID2D1Bitmap1"/>（驱动 HDR Bloom）；
/// - 内置平滑曲线 / 渐变面积 / 柱状 Sparkline 迷你趋势图绘制。
/// </summary>
public sealed class Direct2DForegroundPainter : IDisposable
{
    private readonly ID2D1Factory7 _factory;
    private readonly IDWriteFactory _writeFactory;
    private readonly ID2D1Device _d2dDevice;
    private readonly ID2D1DeviceContext _context;

    private ID2D1Bitmap1? _colorBitmap;
    private ID2D1Bitmap1? _emissiveBitmap;

    private IDWriteTextFormat _display = null!;
    private IDWriteTextFormat _title = null!;
    private IDWriteTextFormat _body = null!;
    private IDWriteTextFormat _caption = null!;
    private Dictionary<ForegroundTone, ID2D1SolidColorBrush> _brushes = null!;
    private ID2D1SolidColorBrush _shadow = null!;
    private ID2D1SolidColorBrush _track = null!;
    private ID2D1SolidColorBrush? _groupTitle;
    private Dictionary<ForegroundTone, ID2D1SolidColorBrush> _barBrushes = null!;
    private Dictionary<ForegroundTone, RgbaColor> _barColors = null!;
    private Dictionary<ForegroundTone, ID2D1SolidColorBrush> _barTextureBases = null!;
    private ID2D1SolidColorBrush _barTextureLine = null!;
    private ID2D1SolidColorBrush _barGlowBrush = null!;
    private Dictionary<ForegroundTone, ID2D1GradientStopCollection> _barGradientStops = null!;
    private Dictionary<ForegroundTone, ID2D1LinearGradientBrush> _barGradientBrushes = null!;
    private Dictionary<ForegroundTone, ID2D1GradientStopCollection> _sparkAreaStops = null!;
    private Dictionary<ForegroundTone, ID2D1LinearGradientBrush> _sparkAreaBrushes = null!;
    private ID2D1GradientStopCollection? _barHighlightStops;
    private ID2D1LinearGradientBrush? _barHighlightBrush;
    private BarPaintSettings _barPaint = BarPaintSettings.Default;
    private float _minimumFontScale;
    private bool _hasAppliedStyle;
    private float _appliedEffectiveFontScale;
    private ForegroundThemeStyle? _appliedStyle;
    private BarPaintSettings? _appliedBarPaint;
    private ID2D1Layer? _textureLayer;
    private ID2D1StrokeStyle? _roundStrokeStyle;
    private ForegroundCommand[]? _lastCommands;
    private float _lastDpiScale;
    private bool _lastHadEmissive;
    private bool _disposed;

    internal int StyleRebuildCountForTesting { get; private set; }

    private Direct2DForegroundPainter(
        ID2D1Factory7 factory,
        IDWriteFactory writeFactory,
        ID2D1Device d2dDevice,
        ID2D1DeviceContext context,
        ID3D11Texture2D colorTexture,
        ID3D11Texture2D? emissiveTexture,
        float dpiScale,
        ForegroundThemeStyle style,
        BarPaintSettings barPaint,
        float minimumFontScale)
    {
        _factory = factory;
        _writeFactory = writeFactory;
        _d2dDevice = d2dDevice;
        _context = context;
        _minimumFontScale = minimumFontScale;
        _context.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        _context.SetDpi(96f, 96f);

        AttachTargets(colorTexture, emissiveTexture);
        ApplyStyleResources(dpiScale, style, barPaint);
    }

    public static Direct2DForegroundPainter Create(
        ID3D11Texture2D texture,
        MaterialKind material,
        float dpiScale,
        ForegroundThemeStyle? foregroundTheme = null,
        float minimumFontScale = 0.5f,
        BarPaintSettings? barPaint = null,
        ID3D11Texture2D? emissiveTexture = null)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!float.IsFinite(minimumFontScale) || minimumFontScale <= 0 || minimumFontScale > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumFontScale));
        }

        ForegroundThemeStyle resolvedStyle = foregroundTheme ?? ForegroundThemeStyle.Default(material);
        BarPaintSettings resolvedBarPaint = barPaint ?? BarPaintSettings.Default;
        ValidateStyleInputs(resolvedStyle, resolvedBarPaint);

        ID2D1Factory7? factory = null;
        IDWriteFactory? writeFactory = null;
        ID2D1Device? d2dDevice = null;
        ID2D1DeviceContext? context = null;
        try
        {
            factory = D2D1CreateFactory<ID2D1Factory7>(
                Vortice.Direct2D1.FactoryType.SingleThreaded,
                DebugLevel.None);
            writeFactory = DWriteCreateFactory<IDWriteFactory>();

            using ID3D11Device d3dDevice = texture.Device;
            using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
            d2dDevice = factory.CreateDevice(dxgiDevice);
            context = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);

            Direct2DForegroundPainter painter = new(
                factory,
                writeFactory,
                d2dDevice,
                context,
                texture,
                emissiveTexture,
                dpiScale,
                resolvedStyle,
                resolvedBarPaint,
                minimumFontScale);
            factory = null;
            writeFactory = null;
            d2dDevice = null;
            context = null;
            return painter;
        }
        catch
        {
            context?.Dispose();
            d2dDevice?.Dispose();
            factory?.Dispose();
            writeFactory?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 替换尺寸相关目标纹理（Resize / 开启或关闭 Bloom 通道），不重建 D2D 工厂或画刷池。
    /// </summary>
    public void AttachTargets(ID3D11Texture2D colorTexture, ID3D11Texture2D? emissiveTexture = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(colorTexture);

        ID2D1Bitmap1 newColor = CreateTargetBitmap(colorTexture);
        ID2D1Bitmap1? newEmissive = null;
        try
        {
            if (emissiveTexture is not null)
            {
                newEmissive = CreateTargetBitmap(emissiveTexture);
            }
        }
        catch
        {
            newColor.Dispose();
            throw;
        }

        _context.Target = null;
        _colorBitmap?.Dispose();
        _emissiveBitmap?.Dispose();
        _colorBitmap = newColor;
        _emissiveBitmap = newEmissive;
        _lastCommands = null;
    }

    /// <summary>
    /// 释放当前绑定的目标位图（在 Resize 销毁旧 D3D 纹理前调用，确保 DXGI 表面引用计数归零）。
    /// </summary>
    public void DetachTargets()
    {
        if (_disposed)
        {
            return;
        }

        DetachTargetsCore();
    }

    private void DetachTargetsCore()
    {
        _context.Target = null;
        _colorBitmap?.Dispose();
        _colorBitmap = null;
        _emissiveBitmap?.Dispose();
        _emissiveBitmap = null;
        _lastCommands = null;
    }

    /// <summary>
    /// 原地更新主题配色、字型与进度条样式，不重建底层 Direct2D 工厂与设备上下文。
    /// 样式与缩放未变化时直接复用已有画刷与文字格式，避免纯着色器参数编辑销毁重建 COM 对象。
    /// </summary>
    public void UpdateStyle(
        float dpiScale,
        ForegroundThemeStyle style,
        BarPaintSettings barPaint,
        float? minimumFontScale = null)
    {
        _ = UpdateStyleCore(dpiScale, style, barPaint, minimumFontScale);
    }

    internal bool UpdateStyleCore(
        float dpiScale,
        ForegroundThemeStyle style,
        BarPaintSettings barPaint,
        float? minimumFontScale = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateStyleInputs(style, barPaint);
        float effectiveMin = _minimumFontScale;
        if (minimumFontScale.HasValue)
        {
            if (!float.IsFinite(minimumFontScale.Value) || minimumFontScale.Value <= 0 || minimumFontScale.Value > 4)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumFontScale));
            }
            effectiveMin = minimumFontScale.Value;
        }

        float effectiveScale = Math.Clamp(dpiScale, effectiveMin, 4.0f);
        if (_hasAppliedStyle &&
            MathF.Abs(_appliedEffectiveFontScale - effectiveScale) < 0.0001f &&
            Equals(_appliedStyle, style) &&
            Equals(_appliedBarPaint, barPaint))
        {
            _minimumFontScale = effectiveMin;
            return false;
        }

        _minimumFontScale = effectiveMin;
        ReleaseStyleResources();
        ApplyStyleResources(dpiScale, style, barPaint);
        _lastCommands = null;
        return true;
    }

    public static float ResolveFontScale(int dpi, float userScale, float minimumFontScale = 0.5f)
    {
        if (dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi));
        }

        float normalizedUserScale =
            float.IsFinite(userScale) && userScale > 0 ? userScale : 1f;
        return Math.Clamp((dpi / 96f) * normalizedUserScale, minimumFontScale, 4f);
    }

    public void Paint(ForegroundDrawList drawList, bool force = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(drawList);
        if (!drawList.IsValid)
        {
            throw new ArgumentException("Foreground draw list is invalid.", nameof(drawList));
        }

        if (_colorBitmap is null)
        {
            throw new InvalidOperationException("Direct2D color target is not attached.");
        }

        bool hasEmissive = _emissiveBitmap is not null;
        if (!force &&
            _lastHadEmissive == hasEmissive &&
            CommandsEquivalent(_lastCommands, _lastDpiScale, drawList))
        {
            return;
        }

        _lastDpiScale = drawList.DpiScale;
        _lastHadEmissive = hasEmissive;
        ImmutableArray<ForegroundCommand> commands = drawList.Commands;
        if (_lastCommands is null || _lastCommands.Length != commands.Length)
        {
            _lastCommands = new ForegroundCommand[commands.Length];
        }
        commands.CopyTo(_lastCommands);

        // Pass 1: 主前景彩色纹理
        _context.Target = _colorBitmap;
        _context.BeginDraw();
        _context.Clear(new Color4(0, 0, 0, 0));
        foreach (ForegroundCommand command in commands)
        {
            PaintCommand(command, drawList.DpiScale, emissivePass: false);
        }
        _context.EndDraw().CheckError();

        // Pass 2: 可选自发光纹理（仅 Bloom 启用时分配，同画刷零开销切换）
        if (_emissiveBitmap is not null)
        {
            _context.Target = _emissiveBitmap;
            _context.BeginDraw();
            _context.Clear(new Color4(0, 0, 0, 0));
            foreach (ForegroundCommand command in commands)
            {
                if (command.Emissive)
                {
                    PaintCommand(command, drawList.DpiScale, emissivePass: true);
                }
            }
            _context.EndDraw().CheckError();
        }
    }

    private ID2D1Bitmap1 CreateTargetBitmap(ID3D11Texture2D texture)
    {
        using IDXGISurface surface = texture.QueryInterface<IDXGISurface>();
        Format format = texture.Description.Format;
        BitmapProperties1 props = new(
            new PixelFormat(format, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        return _context.CreateBitmapFromDxgiSurface(surface, props);
    }

    private static void ValidateStyleInputs(ForegroundThemeStyle style, BarPaintSettings barPaint)
    {
        if (!style.IsValid)
        {
            throw new ArgumentException("The foreground theme style is invalid.", nameof(style));
        }
        if (!barPaint.IsValid)
        {
            throw new ArgumentException("The foreground bar paint settings are invalid.", nameof(barPaint));
        }
    }

    private void ApplyStyleResources(float dpiScale, ForegroundThemeStyle style, BarPaintSettings barPaint)
    {
        _barPaint = barPaint;
        float scale = Math.Clamp(dpiScale, _minimumFontScale, 4.0f);
        _hasAppliedStyle = true;
        _appliedEffectiveFontScale = scale;
        _appliedStyle = style;
        _appliedBarPaint = barPaint;
        StyleRebuildCountForTesting++;
        FontWeight emphasis = style.BoldText ? FontWeight.SemiBold : FontWeight.Normal;

        _display = CreateTextFormat(style.DisplayFontFamily ?? style.ValueFontFamily, style.DisplaySizeDip * scale, emphasis);
        _title = CreateTextFormat(style.UiFontFamily, style.TitleSizeDip * scale, emphasis);
        _title.ParagraphAlignment = ParagraphAlignment.Far;
        _body = CreateTextFormat(style.ValueFontFamily, style.BodySizeDip * scale, style.UsesThemeTypography ? emphasis : FontWeight.Normal);
        _caption = CreateTextFormat(style.CaptionFontFamily ?? style.UiFontFamily, style.CaptionSizeDip * scale, style.UsesThemeTypography ? emphasis : FontWeight.Normal);

        _brushes = new Dictionary<ForegroundTone, ID2D1SolidColorBrush>
        {
            [ForegroundTone.Primary] = Brush(style.Primary),
            [ForegroundTone.Muted] = Brush(style.Muted),
            [ForegroundTone.Success] = Brush(style.Success),
            [ForegroundTone.Warning] = Brush(style.Warning),
            [ForegroundTone.Danger] = Brush(style.Danger),
            [ForegroundTone.Accent] = Brush(style.Accent)
        };
        _shadow = Brush(style.Shadow);
        _track = Brush(style.TrackColor ?? style.Rule);
        _groupTitle = style.GroupTitleColor is RgbaColor groupTitle ? Brush(groupTitle) : null;

        _barColors = new()
        {
            [ForegroundTone.Success] = style.BarSafe ?? style.Success,
            [ForegroundTone.Warning] = style.BarWarn ?? style.Warning,
            [ForegroundTone.Danger] = style.BarCrit ?? style.Danger,
            [ForegroundTone.Accent] = style.Accent,
            [ForegroundTone.Primary] = style.Primary,
            [ForegroundTone.Muted] = style.Muted
        };
        _barBrushes = new()
        {
            [ForegroundTone.Success] = Brush(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = Brush(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = Brush(_barColors[ForegroundTone.Danger])
        };
        _barTextureBases = new()
        {
            [ForegroundTone.Success] = Brush(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = Brush(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = Brush(_barColors[ForegroundTone.Danger])
        };
        _barGradientStops = new()
        {
            [ForegroundTone.Success] = GradientStops(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = GradientStops(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = GradientStops(_barColors[ForegroundTone.Danger])
        };
        _barGradientBrushes = new()
        {
            [ForegroundTone.Success] = CreateUnitGradientBrush(_barGradientStops[ForegroundTone.Success]),
            [ForegroundTone.Warning] = CreateUnitGradientBrush(_barGradientStops[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = CreateUnitGradientBrush(_barGradientStops[ForegroundTone.Danger])
        };
        _sparkAreaStops = new()
        {
            [ForegroundTone.Success] = SparkAreaStops(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = SparkAreaStops(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = SparkAreaStops(_barColors[ForegroundTone.Danger]),
            [ForegroundTone.Accent] = SparkAreaStops(style.Accent),
            [ForegroundTone.Primary] = SparkAreaStops(style.Primary),
            [ForegroundTone.Muted] = SparkAreaStops(style.Muted)
        };
        _sparkAreaBrushes = new()
        {
            [ForegroundTone.Success] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Success]),
            [ForegroundTone.Warning] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Danger]),
            [ForegroundTone.Accent] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Accent]),
            [ForegroundTone.Primary] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Primary]),
            [ForegroundTone.Muted] = CreateUnitVerticalGradientBrush(_sparkAreaStops[ForegroundTone.Muted])
        };
        _barHighlightStops = barPaint.Highlight > 0 ? HighlightStops(barPaint.Highlight) : null;
        _barHighlightBrush = _barHighlightStops is not null ? CreateUnitVerticalGradientBrush(_barHighlightStops) : null;
        _barTextureLine = _context.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.30f));
        _barGlowBrush = _context.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0f));

        ID2D1LinearGradientBrush CreateUnitGradientBrush(ID2D1GradientStopCollection stops) =>
            _context.CreateLinearGradientBrush(
                new LinearGradientBrushProperties { StartPoint = Vector2.Zero, EndPoint = new Vector2(1f, 0f) },
                new BrushProperties { Opacity = 1f, Transform = Matrix3x2.Identity },
                stops);

        ID2D1LinearGradientBrush CreateUnitVerticalGradientBrush(ID2D1GradientStopCollection stops) =>
            _context.CreateLinearGradientBrush(
                new LinearGradientBrushProperties { StartPoint = Vector2.Zero, EndPoint = new Vector2(0f, 1f) },
                new BrushProperties { Opacity = 1f, Transform = Matrix3x2.Identity },
                stops);

        ID2D1SolidColorBrush Brush(RgbaColor color) =>
            _context.CreateSolidColorBrush(new Color4(color.R, color.G, color.B, color.A));

        ID2D1GradientStopCollection GradientStops(RgbaColor color)
        {
            RgbaColor light = BarPaintMath.Lighten(color, BarPaintMath.GradientLightenRatio);
            GradientStop[] stops =
            [
                new GradientStop(0f, new Color4(color.R, color.G, color.B, color.A)),
                new GradientStop(1f, new Color4(light.R, light.G, light.B, light.A))
            ];
            return _context.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        }

        ID2D1GradientStopCollection SparkAreaStops(RgbaColor color)
        {
            GradientStop[] stops =
            [
                new GradientStop(0f, new Color4(color.R, color.G, color.B, 0.34f)),
                new GradientStop(1f, new Color4(color.R, color.G, color.B, 0.02f))
            ];
            return _context.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        }

        ID2D1GradientStopCollection HighlightStops(float strength)
        {
            GradientStop[] stops =
            [
                new GradientStop(0f, new Color4(1f, 1f, 1f, 0.28f * strength)),
                new GradientStop(1f, new Color4(1f, 1f, 1f, 0f))
            ];
            return _context.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        }
    }

    private void ReleaseStyleResources()
    {
        if (_brushes is not null)
        {
            foreach (var brush in _brushes.Values) brush.Dispose();
        }
        _track?.Dispose();
        _groupTitle?.Dispose();
        if (_barBrushes is not null)
        {
            foreach (var brush in _barBrushes.Values) brush.Dispose();
        }
        if (_barTextureBases is not null)
        {
            foreach (var brush in _barTextureBases.Values) brush.Dispose();
        }
        _barTextureLine?.Dispose();
        _barGlowBrush?.Dispose();
        _barHighlightBrush?.Dispose();
        if (_barGradientBrushes is not null)
        {
            foreach (var brush in _barGradientBrushes.Values) brush.Dispose();
        }
        if (_barGradientStops is not null)
        {
            foreach (var stops in _barGradientStops.Values) stops.Dispose();
        }
        if (_sparkAreaBrushes is not null)
        {
            foreach (var brush in _sparkAreaBrushes.Values) brush.Dispose();
        }
        if (_sparkAreaStops is not null)
        {
            foreach (var stops in _sparkAreaStops.Values) stops.Dispose();
        }
        _barHighlightStops?.Dispose();
        _shadow?.Dispose();
        _caption?.Dispose();
        _body?.Dispose();
        _title?.Dispose();
        _display?.Dispose();
    }

    private void PaintCommand(ForegroundCommand command, float dpiScale, bool emissivePass)
    {
        ID2D1SolidColorBrush tone = BrushFor(command.Tone);
        Rect bounds = new(
            command.Bounds.X,
            command.Bounds.Y,
            command.Bounds.Width,
            command.Bounds.Height);

        switch (command.Kind)
        {
            case ForegroundCommandKind.Text:
                if (command.TextRole == ForegroundTextRole.Title && _groupTitle is not null) tone = _groupTitle;
                IDWriteTextFormat format = FormatFor(command.TextRole);
                TextAlignment previousAlignment = format.TextAlignment;
                ParagraphAlignment previousParagraph = format.ParagraphAlignment;
                if (command.AlignRight) format.TextAlignment = TextAlignment.Trailing;
                else if (command.AlignCenter) format.TextAlignment = TextAlignment.Center;
                if (command.VerticalCenter) format.ParagraphAlignment = ParagraphAlignment.Center;
                try
                {
                    if (!emissivePass)
                    {
                        float sx = MathF.Max(0.45f, 0.55f * dpiScale);
                        float sy = MathF.Max(0.65f, 0.85f * dpiScale);
                        Rect shadowBounds = new(
                            command.Bounds.X + sx,
                            command.Bounds.Y + sy,
                            command.Bounds.Width,
                            command.Bounds.Height);
                        _context.DrawText(command.Text, format, shadowBounds, _shadow);
                    }
                    _context.DrawText(command.Text, format, bounds, tone);
                }
                finally
                {
                    format.TextAlignment = previousAlignment;
                    format.ParagraphAlignment = previousParagraph;
                }
                break;

            case ForegroundCommandKind.ProgressTrack:
                if (emissivePass) break;
                {
                    BarGeometryResult geometry = BarGeometry.Resolve(command.Bounds, 0, _barPaint, dpiScale);
                    if (geometry.Segments.Length > 0)
                    {
                        foreach (PixelRect segment in geometry.Segments)
                        {
                            FillBar(segment, segment.Height * 0.5f, _barPaint.Shape, _track);
                        }
                    }
                    else
                    {
                        FillBar(geometry.Track, geometry.Radius, _barPaint.Shape, _track);
                    }
                }
                break;

            case ForegroundCommandKind.ProgressFill:
                if (command.Progress > 0)
                {
                    BarGeometryResult geometry = BarGeometry.Resolve(command.Bounds, command.Progress, _barPaint, dpiScale);
                    if (geometry.HasFill)
                    {
                        if (emissivePass)
                        {
                            ID2D1Brush emissiveBrush = _barBrushes.TryGetValue(command.Tone, out var solid) ? solid : tone;
                            FillBarShape(geometry, emissiveBrush);
                        }
                        else
                        {
                            PaintBarFill(command, geometry, tone, dpiScale);
                        }
                    }
                }
                break;

            case ForegroundCommandKind.StatusMark:
                {
                    float markRadius = Math.Min(bounds.Height * 0.28f, bounds.Width * 0.28f);
                    _context.FillRoundedRectangle(new RoundedRectangle { Rect = bounds, RadiusX = markRadius, RadiusY = markRadius }, tone);
                }
                break;

            case ForegroundCommandKind.Sparkline:
                PaintSparkline(command, tone, emissivePass);
                break;

            case ForegroundCommandKind.RingTrack:
                PaintRingArc(command, _track, progress: 1f, emissivePass: false);
                break;

            case ForegroundCommandKind.RingFill:
                PaintRingArc(
                    command,
                    _barBrushes.TryGetValue(command.Tone, out var ringSolid) ? ringSolid : tone,
                    command.Progress,
                    emissivePass);
                break;

            case ForegroundCommandKind.CardHoverOverlay:
                if (!emissivePass)
                {
                    PaintCardHoverOverlay(command, tone, dpiScale);
                }
                break;

            case ForegroundCommandKind.InlineTrendChart:
                PaintInlineTrendChart(command, tone, dpiScale, emissivePass);
                break;
        }
    }

    private ID2D1StrokeStyle RoundStrokeStyle => _roundStrokeStyle ??= _factory.CreateStrokeStyle(
        new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            LineJoin = LineJoin.Round
        });

    private void PaintRingArc(ForegroundCommand command, ID2D1SolidColorBrush brush, float progress, bool emissivePass)
    {
        float clamped = Math.Clamp(progress, 0f, 1f);
        if (clamped <= 0.001f) return;

        PixelRect rect = command.Bounds;
        float strokeW = MathF.Max(2f, command.StrokeWidth);
        float radius = MathF.Min(rect.Width, rect.Height) * 0.5f - strokeW * 0.5f;
        if (radius <= 2f) return;

        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;

        // 300° 精密仪表盘弧（起于左下 120°，顺时针扫过 300° 至右下 420°）
        const float startDeg = 120f;
        float sweepDeg = MathF.Min(299.5f, 300f * clamped);
        float startRad = startDeg * (MathF.PI / 180f);
        float endRad = (startDeg + sweepDeg) * (MathF.PI / 180f);

        Vector2 startPt = new(cx + radius * MathF.Cos(startRad), cy + radius * MathF.Sin(startRad));
        Vector2 endPt = new(cx + radius * MathF.Cos(endRad), cy + radius * MathF.Sin(endRad));

        using ID2D1PathGeometry path = _factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = path.Open())
        {
            sink.BeginFigure(startPt, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment(
                endPt,
                new Vortice.Mathematics.Size(radius, radius),
                0f,
                SweepDirection.Clockwise,
                sweepDeg > 180f ? ArcSize.Large : ArcSize.Small));
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        if (!emissivePass && _barPaint.Glow > 0 && command.Kind == ForegroundCommandKind.RingFill &&
            _barColors.TryGetValue(command.Tone, out RgbaColor glowCol))
        {
            float intensity = Math.Clamp(_barPaint.Glow / 100f, 0f, 1f);
            _barGlowBrush.Color = new Color4(glowCol.R, glowCol.G, glowCol.B, intensity * 0.24f);
            _context.DrawGeometry(path, _barGlowBrush, strokeW * 2.0f, RoundStrokeStyle);
        }

        _context.DrawGeometry(path, brush, strokeW, RoundStrokeStyle);
    }

    private void PaintCardHoverOverlay(ForegroundCommand command, ID2D1SolidColorBrush accentBrush, float dpiScale)
    {
        PixelRect rect = command.Bounds;
        if (rect.Width <= 2f || rect.Height <= 2f) return;

        Color4 accent = accentBrush.Color;

        // Progress > 0.5 语义：独立非重叠悬停胶囊徽章（位置由 ForegroundDrawListBuilder 独占分配）
        if (command.Progress > 0.5f)
        {
            float badgeR = MathF.Min(rect.Height * 0.42f, 8f * dpiScale);
            var badgeRect = new RoundedRectangle
            {
                Rect = new Rect(rect.X, rect.Y, rect.Width, rect.Height),
                RadiusX = badgeR,
                RadiusY = badgeR
            };
            _barGlowBrush.Color = new Color4(0.05f, 0.08f, 0.13f, 0.84f);
            _context.FillRoundedRectangle(badgeRect, _barGlowBrush);

            _barGlowBrush.Color = new Color4(accent.R, accent.G, accent.B, 0.36f);
            _context.DrawRoundedRectangle(badgeRect, _barGlowBrush, MathF.Max(0.8f, command.StrokeWidth));

            if (!string.IsNullOrWhiteSpace(command.Text))
            {
                float padX = 5f * dpiScale;
                var textBox = new Rect(rect.X + padX, rect.Y, MathF.Max(2f, rect.Width - padX * 2f), rect.Height);
                _caption.TextAlignment = TextAlignment.Center;
                _caption.ParagraphAlignment = ParagraphAlignment.Center;
                _context.DrawText(command.Text, _caption, textBox, accentBrush, DrawTextOptions.Clip);
                _caption.TextAlignment = TextAlignment.Leading;
                _caption.ParagraphAlignment = ParagraphAlignment.Near;
            }
            return;
        }

        // Progress <= 0.5 语义：悬停行高亮光晕与 1px 发光边框
        float radius = MathF.Min(6f * dpiScale, MathF.Min(rect.Width, rect.Height) * 0.25f);
        var rounded = new RoundedRectangle
        {
            Rect = new Rect(rect.X, rect.Y, rect.Width, rect.Height),
            RadiusX = radius,
            RadiusY = radius
        };

        _barGlowBrush.Color = new Color4(accent.R, accent.G, accent.B, 0.08f);
        _context.FillRoundedRectangle(rounded, _barGlowBrush);

        _barGlowBrush.Color = new Color4(accent.R, accent.G, accent.B, 0.28f);
        _context.DrawRoundedRectangle(rounded, _barGlowBrush, MathF.Max(1f, command.StrokeWidth));
    }

    private void PaintInlineTrendChart(
        ForegroundCommand command,
        ID2D1SolidColorBrush strokeBrush,
        float dpiScale,
        bool emissivePass)
    {
        PixelRect rect = command.Bounds;
        if (rect.Width < 24f || rect.Height < 28f) return;

        float radius = MathF.Min(8f * dpiScale, 12f);
        float headerH = MathF.Min(18f * dpiScale, rect.Height * 0.25f);
        float padX = 6f * dpiScale;
        float padBottom = 5f * dpiScale;
        float chartX = rect.X + padX;
        float chartY = rect.Y + headerH + 2f * dpiScale;
        float chartW = MathF.Max(8f, rect.Width - padX * 2f);
        float chartH = MathF.Max(8f, rect.Height - headerH - padBottom - 4f * dpiScale);
        float chartBottom = chartY + chartH;

        if (!emissivePass)
        {
            var well = new RoundedRectangle
            {
                Rect = new Rect(rect.X, rect.Y, rect.Width, rect.Height),
                RadiusX = radius,
                RadiusY = radius
            };
            _barGlowBrush.Color = new Color4(0.04f, 0.06f, 0.10f, 0.34f);
            _context.FillRoundedRectangle(well, _barGlowBrush);

            Color4 c = strokeBrush.Color;
            _barGlowBrush.Color = new Color4(c.R, c.G, c.B, 0.22f);
            _context.DrawRoundedRectangle(well, _barGlowBrush, MathF.Max(0.9f, 0.9f * dpiScale));

            // 3 条细腻水平基准网格线
            _barGlowBrush.Color = new Color4(1f, 1f, 1f, 0.08f);
            for (int g = 0; g < 3; g++)
            {
                float gy = chartY + chartH * (g / 2f);
                _context.DrawLine(new Vector2(chartX, gy), new Vector2(chartX + chartW, gy), _barGlowBrush, MathF.Max(0.6f, 0.7f * dpiScale));
            }

            if (!string.IsNullOrWhiteSpace(command.Text))
            {
                _caption.TextAlignment = TextAlignment.Leading;
                _caption.ParagraphAlignment = ParagraphAlignment.Center;
                _context.DrawText(
                    command.Text,
                    _caption,
                    new Rect(chartX, rect.Y + 1f * dpiScale, chartW, headerH),
                    _brushes[ForegroundTone.Muted],
                    DrawTextOptions.Clip);
                _caption.ParagraphAlignment = ParagraphAlignment.Near;
            }
        }

        ImmutableArray<float> pts = command.SparklinePoints;
        if (pts.Length < 2) return;

        using ID2D1PathGeometry linePath = _factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = linePath.Open())
        {
            for (int i = 0; i < pts.Length; i++)
            {
                float t = i / (float)(pts.Length - 1);
                float px = chartX + t * chartW;
                float py = chartBottom - Math.Clamp(pts[i], 0f, 1f) * chartH;
                if (i == 0) sink.BeginFigure(new Vector2(px, py), FigureBegin.Hollow);
                else sink.AddLine(new Vector2(px, py));
            }
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        if (!emissivePass && _sparkAreaBrushes.TryGetValue(command.Tone, out ID2D1LinearGradientBrush? areaBrush))
        {
            using ID2D1PathGeometry areaPath = _factory.CreatePathGeometry();
            using (ID2D1GeometrySink sink = areaPath.Open())
            {
                sink.BeginFigure(new Vector2(chartX, chartBottom), FigureBegin.Filled);
                for (int i = 0; i < pts.Length; i++)
                {
                    float t = i / (float)(pts.Length - 1);
                    float px = chartX + t * chartW;
                    float py = chartBottom - Math.Clamp(pts[i], 0f, 1f) * chartH;
                    sink.AddLine(new Vector2(px, py));
                }
                sink.AddLine(new Vector2(chartX + chartW, chartBottom));
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }

            areaBrush.StartPoint = new Vector2(chartX, chartY);
            areaBrush.EndPoint = new Vector2(chartX, chartBottom);
            _context.FillGeometry(areaPath, areaBrush, null);
        }

        float sw = MathF.Max(1.4f, command.StrokeWidth);
        _context.DrawGeometry(linePath, strokeBrush, sw, RoundStrokeStyle);

        float lastVal = Math.Clamp(pts[^1], 0f, 1f);
        float dotR = MathF.Max(2.2f, sw * 1.4f);
        _context.FillEllipse(new Ellipse(new Vector2(chartX + chartW, chartBottom - lastVal * chartH), dotR, dotR), strokeBrush);
    }

    private void PaintSparkline(ForegroundCommand command, ID2D1SolidColorBrush strokeBrush, bool emissivePass)
    {
        ImmutableArray<float> pts = command.SparklinePoints;
        if (pts.Length < 2 || command.Bounds.Width <= 4f || command.Bounds.Height <= 2f)
        {
            return;
        }

        PixelRect rect = command.Bounds;
        float strokeW = MathF.Max(1.0f, command.StrokeWidth);
        float pad = strokeW * 0.6f;
        float x0 = rect.X + pad;
        float w = MathF.Max(1f, rect.Width - pad * 2f);
        float yTop = rect.Y + pad;
        float h = MathF.Max(1f, rect.Height - pad * 2f);
        float yBottom = yTop + h;

        if (command.SparklineStyle == SparklineStyle.Bars)
        {
            float barSlot = w / pts.Length;
            float barW = MathF.Max(1f, barSlot * 0.68f);
            for (int i = 0; i < pts.Length; i++)
            {
                float v = Math.Clamp(pts[i], 0f, 1f);
                float bh = MathF.Max(1.5f, v * h);
                Rect b = new(x0 + i * barSlot, yBottom - bh, barW, bh);
                _context.FillRectangle(b, strokeBrush);
            }
            return;
        }

        // Build smooth line geometry (and optional filled area geometry under curve)
        using ID2D1PathGeometry linePath = _factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = linePath.Open())
        {
            for (int i = 0; i < pts.Length; i++)
            {
                float t = i / (float)(pts.Length - 1);
                float px = x0 + t * w;
                float py = yBottom - Math.Clamp(pts[i], 0f, 1f) * h;
                if (i == 0)
                {
                    sink.BeginFigure(new Vector2(px, py), FigureBegin.Hollow);
                }
                else
                {
                    sink.AddLine(new Vector2(px, py));
                }
            }
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        if (!emissivePass &&
            command.SparklineStyle == SparklineStyle.Area &&
            _sparkAreaBrushes.TryGetValue(command.Tone, out ID2D1LinearGradientBrush? areaBrush))
        {
            using ID2D1PathGeometry areaPath = _factory.CreatePathGeometry();
            using (ID2D1GeometrySink sink = areaPath.Open())
            {
                sink.BeginFigure(new Vector2(x0, yBottom), FigureBegin.Filled);
                for (int i = 0; i < pts.Length; i++)
                {
                    float t = i / (float)(pts.Length - 1);
                    float px = x0 + t * w;
                    float py = yBottom - Math.Clamp(pts[i], 0f, 1f) * h;
                    sink.AddLine(new Vector2(px, py));
                }
                sink.AddLine(new Vector2(x0 + w, yBottom));
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }

            areaBrush.StartPoint = new Vector2(x0, yTop);
            areaBrush.EndPoint = new Vector2(x0, yBottom);
            _context.FillGeometry(areaPath, areaBrush, null);
        }

        _context.DrawGeometry(linePath, strokeBrush, strokeW);

        // Crisp live endpoint dot
        float lastVal = Math.Clamp(pts[^1], 0f, 1f);
        float dotR = MathF.Max(1.6f, strokeW * 1.1f);
        _context.FillEllipse(new Ellipse(new Vector2(x0 + w, yBottom - lastVal * h), dotR, dotR), strokeBrush);
    }

    private void FillBar(
        PixelRect rect,
        float radius,
        ForegroundBarShape shape,
        ID2D1Brush brush)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        Rect bounds = new(rect.X, rect.Y, rect.Width, rect.Height);
        if (shape == ForegroundBarShape.Square)
        {
            _context.FillRectangle(bounds, brush);
            return;
        }

        if (shape == ForegroundBarShape.Chamfer)
        {
            FillChamfer(bounds, brush);
            return;
        }

        float effectiveRadius = MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
        _context.FillRoundedRectangle(
            new RoundedRectangle { Rect = bounds, RadiusX = effectiveRadius, RadiusY = effectiveRadius },
            brush);
    }

    private void PaintGlow(ForegroundCommand command, BarGeometryResult geometry, float dpiScale)
    {
        if (!geometry.HasFill ||
            _barPaint.Glow <= 0 ||
            !_barColors.TryGetValue(command.Tone, out RgbaColor color))
        {
            return;
        }

        float intensity = Math.Clamp(_barPaint.Glow / 100f, 0, 1);
        if (intensity <= 0)
        {
            return;
        }

        PixelRect track = geometry.Track;
        float unit = MathF.Max(0.5f, dpiScale);
        float margin = 2f * unit;
        _context.PushAxisAlignedClip(
            new Rect(track.X - margin, track.Y - margin, track.Width + margin * 2, track.Height + margin * 2),
            AntialiasMode.PerPrimitive);
        try
        {
            for (int layer = 3; layer >= 1; layer--)
            {
                float expand = layer * 2f * unit;
                float alpha = intensity * (0.18f / layer);
                _barGlowBrush.Color = new Color4(color.R, color.G, color.B, alpha);
                if (geometry.FillSegments.Length > 0)
                {
                    foreach (PixelRect segment in geometry.FillSegments)
                    {
                        FillBar(Expand(segment, expand), segment.Height * 0.5f + expand, _barPaint.Shape, _barGlowBrush);
                    }
                }
                else
                {
                    FillBar(Expand(geometry.Fill, expand), geometry.FillRadius + expand, _barPaint.Shape, _barGlowBrush);
                }
            }
        }
        finally
        {
            _context.PopAxisAlignedClip();
        }
    }

    private static PixelRect Expand(PixelRect rect, float amount) =>
        new(rect.X - amount, rect.Y - amount, rect.Width + amount * 2, rect.Height + amount * 2);

    private void PaintBarFill(
        ForegroundCommand command,
        BarGeometryResult geometry,
        ID2D1SolidColorBrush tone,
        float dpiScale)
    {
        PaintGlow(command, geometry, dpiScale);

        switch (_barPaint.BarStyle)
        {
            case ForegroundBarStyle.Gradient
                when _barGradientBrushes.TryGetValue(command.Tone, out var gradient):
                gradient.StartPoint = new Vector2(geometry.Track.X, geometry.Track.Y + geometry.Track.Height * 0.5f);
                gradient.EndPoint = new Vector2(geometry.Track.X + geometry.Track.Width, geometry.Track.Y + geometry.Track.Height * 0.5f);
                FillBarShape(geometry, gradient);
                break;
            case ForegroundBarStyle.Texture
                when _barTextureBases.TryGetValue(command.Tone, out var baseBrush):
                PaintTextureBar(geometry, baseBrush);
                break;
            default:
                FillBarShape(geometry, _barBrushes.TryGetValue(command.Tone, out var solid) ? solid : tone);
                break;
        }

        PaintHighlight(geometry);
    }

    private void FillBarShape(BarGeometryResult geometry, ID2D1Brush brush)
    {
        if (geometry.FillSegments.Length > 0)
        {
            foreach (PixelRect segment in geometry.FillSegments)
            {
                FillBar(segment, segment.Height * 0.5f, _barPaint.Shape, brush);
            }
            return;
        }

        if (geometry.HasFill)
        {
            FillBar(geometry.Fill, geometry.FillRadius, _barPaint.Shape, brush);
        }
    }

    private void PaintHighlight(BarGeometryResult geometry)
    {
        if (_barHighlightBrush is null)
        {
            return;
        }

        if (geometry.FillSegments.Length > 0)
        {
            foreach (PixelRect segment in geometry.FillSegments)
            {
                _barHighlightBrush.StartPoint = new Vector2(segment.X, segment.Y);
                _barHighlightBrush.EndPoint = new Vector2(segment.X, segment.Y + segment.Height);
                FillBar(segment, segment.Height * 0.5f, _barPaint.Shape, _barHighlightBrush);
            }
            return;
        }

        _barHighlightBrush.StartPoint = new Vector2(geometry.Fill.X, geometry.Fill.Y);
        _barHighlightBrush.EndPoint = new Vector2(geometry.Fill.X, geometry.Fill.Y + geometry.Fill.Height);
        FillBar(geometry.Fill, geometry.FillRadius, _barPaint.Shape, _barHighlightBrush);
    }

    private void PaintTextureBar(BarGeometryResult geometry, ID2D1SolidColorBrush baseBrush)
    {
        FillBarShape(geometry, baseBrush);

        int tile = Math.Max(
            BarPaintMath.TextureTileMin,
            (int)MathF.Round(geometry.Track.Height) * BarPaintMath.TextureTileHeightFactor);
        int thickness = BarPaintMath.GetTextureThickness(tile, tile);
        int period = BarPaintMath.GetTexturePeriod(tile, tile);
        if (thickness <= 0 || period <= 0)
        {
            return;
        }

        ID2D1Brush lineBrush = _barTextureLine;
        if (geometry.FillSegments.Length > 0)
        {
            foreach (PixelRect segment in geometry.FillSegments)
            {
                using ID2D1Geometry mask = CreateBarGeometry(segment, segment.Height * 0.5f, _barPaint.Shape);
                DrawTextureLines(geometry.Track, mask, lineBrush, thickness, period);
            }
            return;
        }

        using ID2D1Geometry continuousMask = CreateBarGeometry(geometry.Fill, geometry.FillRadius, _barPaint.Shape);
        DrawTextureLines(geometry.Track, continuousMask, lineBrush, thickness, period);
    }

    private void DrawTextureLines(PixelRect track, ID2D1Geometry mask, ID2D1Brush lineBrush, int thickness, int period)
    {
        LayerParameters parameters = new()
        {
            ContentBounds = new Rect(track.X, track.Y, track.Width, track.Height),
            GeometricMask = mask,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f
        };

        _context.PushLayer(parameters, TextureLayer);
        try
        {
            float width = track.Width;
            float height = track.Height;
            float phase = period / 2f;
            for (float offset = phase; offset <= width + height + period; offset += period)
            {
                _context.DrawLine(
                    new Vector2(track.X + offset, track.Y),
                    new Vector2(track.X + offset - height, track.Y + height),
                    lineBrush,
                    thickness);
            }
        }
        finally
        {
            _context.PopLayer();
        }
    }

    private void FillChamfer(Rect bounds, ID2D1Brush brush)
    {
        using ID2D1PathGeometry path = CreateChamferGeometry(bounds);
        _context.FillGeometry(path, brush, null);
    }

    private ID2D1PathGeometry CreateChamferGeometry(Rect bounds)
    {
        float left = bounds.X;
        float top = bounds.Y;
        float right = bounds.X + bounds.Width;
        float bottom = bounds.Y + bounds.Height;
        float middle = top + bounds.Height * 0.5f;
        float cut = MathF.Min(bounds.Height * 0.5f, bounds.Width * 0.5f);

        ID2D1PathGeometry path = _factory.CreatePathGeometry();
        try
        {
            using ID2D1GeometrySink sink = path.Open();
            sink.BeginFigure(new Vector2(left + cut, top), FigureBegin.Filled);
            sink.AddLine(new Vector2(right - cut, top));
            sink.AddLine(new Vector2(right, middle));
            sink.AddLine(new Vector2(right - cut, bottom));
            sink.AddLine(new Vector2(left + cut, bottom));
            sink.AddLine(new Vector2(left, middle));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
            return path;
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private ID2D1Geometry CreateBarGeometry(PixelRect rect, float radius, ForegroundBarShape shape)
    {
        Rect bounds = new(rect.X, rect.Y, rect.Width, rect.Height);
        if (shape == ForegroundBarShape.Chamfer)
        {
            return CreateChamferGeometry(bounds);
        }

        float effectiveRadius = shape == ForegroundBarShape.Round
            ? MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f)
            : 0;
        return _factory.CreateRoundedRectangleGeometry(
            new RoundedRectangle { Rect = bounds, RadiusX = effectiveRadius, RadiusY = effectiveRadius });
    }

    private ID2D1Layer TextureLayer => _textureLayer ??= _context.CreateLayer();

    private IDWriteTextFormat FormatFor(ForegroundTextRole role) => role switch
    {
        ForegroundTextRole.Display => _display,
        ForegroundTextRole.Title => _title,
        ForegroundTextRole.Body => _body,
        _ => _caption
    };

    private ID2D1SolidColorBrush BrushFor(ForegroundTone tone) =>
        _brushes.TryGetValue(tone, out ID2D1SolidColorBrush? brush)
            ? brush
            : _brushes[ForegroundTone.Primary];

    private IDWriteTextFormat CreateTextFormat(string family, float size, FontWeight weight)
    {
        IDWriteTextFormat format = _writeFactory.CreateTextFormat(
            family,
            weight,
            Vortice.DirectWrite.FontStyle.Normal,
            FontStretch.Normal,
            size);
        format.WordWrapping = WordWrapping.NoWrap;
        format.TextAlignment = TextAlignment.Leading;
        format.ParagraphAlignment = ParagraphAlignment.Near;
        return format;
    }

    internal static bool CommandsEquivalent(
        ForegroundCommand[]? previous,
        float previousDpiScale,
        ForegroundDrawList current)
    {
        if (previous is null ||
            previous.Length != current.Commands.Length ||
            MathF.Abs(previousDpiScale - current.DpiScale) >= 1e-6f)
        {
            return false;
        }

        ImmutableArray<ForegroundCommand> commands = current.Commands;
        for (int i = 0; i < commands.Length; i++)
        {
            ForegroundCommand a = previous[i];
            ForegroundCommand b = commands[i];
            if (a.Kind != b.Kind ||
                a.TextRole != b.TextRole ||
                a.Tone != b.Tone ||
                a.AlignRight != b.AlignRight ||
                a.AlignCenter != b.AlignCenter ||
                a.VerticalCenter != b.VerticalCenter ||
                a.Emissive != b.Emissive ||
                a.SparklineStyle != b.SparklineStyle ||
                !string.Equals(a.StableId, b.StableId, StringComparison.Ordinal) ||
                !string.Equals(a.Text, b.Text, StringComparison.Ordinal) ||
                MathF.Abs(a.Bounds.X - b.Bounds.X) >= 0.005f ||
                MathF.Abs(a.Bounds.Y - b.Bounds.Y) >= 0.005f ||
                MathF.Abs(a.Bounds.Width - b.Bounds.Width) >= 0.005f ||
                MathF.Abs(a.Bounds.Height - b.Bounds.Height) >= 0.005f ||
                MathF.Abs(a.Progress - b.Progress) >= 0.00005f ||
                MathF.Abs(a.StrokeWidth - b.StrokeWidth) >= 0.005f ||
                !SparklineEqual(a.SparklinePoints, b.SparklinePoints))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SparklineEqual(ImmutableArray<float> a, ImmutableArray<float> b)
    {
        int lenA = a.IsDefault ? 0 : a.Length;
        int lenB = b.IsDefault ? 0 : b.Length;
        if (lenA != lenB)
        {
            return false;
        }

        for (int i = 0; i < lenA; i++)
        {
            if (MathF.Abs(a[i] - b[i]) >= 0.001f)
            {
                return false;
            }
        }

        return true;
    }

    internal static string BuildSignature(ForegroundDrawList drawList)
    {
        var builder = new StringBuilder(drawList.Commands.Length * 80);
        foreach (ForegroundCommand command in drawList.Commands)
        {
            builder.Append(command.Kind).Append('|')
                .Append(command.StableId).Append('|')
                .Append(command.Text).Append('|')
                .Append(command.Tone).Append('|')
                .Append(command.Bounds.X.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
                .Append(command.Bounds.Y.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
                .Append(command.Bounds.Width.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
                .Append(command.Bounds.Height.ToString("F2", CultureInfo.InvariantCulture)).Append('|')
                .Append(command.Progress.ToString("F4", CultureInfo.InvariantCulture)).Append(';');
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        DetachTargetsCore();
        _disposed = true;
        ReleaseStyleResources();
        _textureLayer?.Dispose();
        _textureLayer = null;
        _roundStrokeStyle?.Dispose();
        _roundStrokeStyle = null;
        try { _context.Flush(out _, out _); } catch { }
        _context.Dispose();
        _d2dDevice.Dispose();
        _factory.Dispose();
        _writeFactory.Dispose();
    }
}
