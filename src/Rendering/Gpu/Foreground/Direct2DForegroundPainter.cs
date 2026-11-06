using System.Globalization;
using System.Numerics;
using System.Text;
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
/// Paints the immutable foreground command list into the transparent foreground
/// texture consumed by the material pass. Text never enters refraction or blur.
/// </summary>
public sealed class Direct2DForegroundPainter : IDisposable
{
    private readonly ID2D1Factory7 _factory;
    private readonly IDWriteFactory _writeFactory;
    private readonly ID2D1RenderTarget _target;
    private readonly IDWriteTextFormat _display;
    private readonly IDWriteTextFormat _title;
    private readonly IDWriteTextFormat _body;
    private readonly IDWriteTextFormat _caption;
    private readonly Dictionary<ForegroundTone, ID2D1SolidColorBrush> _brushes;
    private readonly ID2D1SolidColorBrush _shadow;
    private readonly ID2D1SolidColorBrush _track;
    private readonly ID2D1SolidColorBrush? _groupTitle;
    private readonly Dictionary<ForegroundTone, ID2D1SolidColorBrush> _barBrushes;
    private readonly Dictionary<ForegroundTone, RgbaColor> _barColors;
    private readonly Dictionary<ForegroundTone, ID2D1SolidColorBrush> _barTextureBases;
    private readonly ID2D1SolidColorBrush _barTextureLine;
    private readonly ID2D1SolidColorBrush _barGlowBrush;
    private readonly Dictionary<ForegroundTone, ID2D1GradientStopCollection> _barGradientStops;
    private readonly ID2D1GradientStopCollection? _barHighlightStops;
    private readonly BarPaintSettings _barPaint;
    private ID2D1Layer? _textureLayer;
    private string _lastSignature = string.Empty;
    private bool _disposed;

    private Direct2DForegroundPainter(
        ID2D1Factory7 factory,
        IDWriteFactory writeFactory,
        ID2D1RenderTarget target,
        MaterialKind material,
        float dpiScale,
        ForegroundThemeStyle style,
        BarPaintSettings barPaint,
        float minimumFontScale)
    {
        if (!style.IsValid)
        {
            throw new ArgumentException(
                "The foreground theme style is invalid.",
                nameof(style));
        }

        if (!barPaint.IsValid)
        {
            throw new ArgumentException(
                "The foreground bar paint settings are invalid.",
                nameof(barPaint));
        }

        _factory = factory;
        _writeFactory = writeFactory;
        _target = target;
        _barPaint = barPaint;
        _target.TextAntialiasMode =
            Vortice.Direct2D1.TextAntialiasMode.Grayscale;

        float scale = Math.Clamp(dpiScale, minimumFontScale, 4.0f);
        FontWeight emphasis =
            style.BoldText ? FontWeight.SemiBold : FontWeight.Normal;
        _display = CreateTextFormat(
            style.DisplayFontFamily ?? style.ValueFontFamily,
            style.DisplaySizeDip * scale,
            emphasis);
        _title = CreateTextFormat(
            style.UiFontFamily,
            style.TitleSizeDip * scale,
            emphasis);
        _title.ParagraphAlignment = ParagraphAlignment.Far;
        _body = CreateTextFormat(
            style.ValueFontFamily,
            style.BodySizeDip * scale,
            style.UsesThemeTypography ? emphasis : FontWeight.Normal);
        _caption = CreateTextFormat(
            style.CaptionFontFamily ?? style.UiFontFamily,
            style.CaptionSizeDip * scale,
            style.UsesThemeTypography ? emphasis : FontWeight.Normal);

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
            [ForegroundTone.Danger] = style.BarCrit ?? style.Danger
        };
        _barBrushes = new()
        {
            [ForegroundTone.Success] = Brush(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = Brush(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = Brush(_barColors[ForegroundTone.Danger])
        };
        _barTextureBases = new()
        {
            [ForegroundTone.Success] = TextureBase(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = TextureBase(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = TextureBase(_barColors[ForegroundTone.Danger])
        };
        _barGradientStops = new()
        {
            [ForegroundTone.Success] = GradientStops(_barColors[ForegroundTone.Success]),
            [ForegroundTone.Warning] = GradientStops(_barColors[ForegroundTone.Warning]),
            [ForegroundTone.Danger] = GradientStops(_barColors[ForegroundTone.Danger])
        };
        _barHighlightStops = barPaint.Highlight > 0
            ? HighlightStops(barPaint.Highlight)
            : null;

        ID2D1SolidColorBrush Brush(RgbaColor color) =>
            _target.CreateSolidColorBrush(
                new Color4(color.R, color.G, color.B, color.A));

        ID2D1SolidColorBrush TextureBase(RgbaColor color) =>
            _target.CreateSolidColorBrush(
                new Color4(color.R, color.G, color.B, color.A));

        _barTextureLine = _target.CreateSolidColorBrush(
            new Color4(0f, 0f, 0f, 0.30f));
        _barGlowBrush = _target.CreateSolidColorBrush(
            new Color4(0f, 0f, 0f, 0f));

        ID2D1GradientStopCollection GradientStops(RgbaColor color)
        {
            RgbaColor light =
                BarPaintMath.Lighten(color, BarPaintMath.GradientLightenRatio);
            GradientStop[] stops =
            [
                new GradientStop(
                    0f,
                    new Color4(color.R, color.G, color.B, color.A)),
                new GradientStop(
                    1f,
                    new Color4(light.R, light.G, light.B, light.A))
            ];
            return _target.CreateGradientStopCollection(
                stops,
                Gamma.StandardRgb,
                ExtendMode.Clamp);
        }

        ID2D1GradientStopCollection HighlightStops(float strength)
        {
            GradientStop[] stops =
            [
                new GradientStop(
                    0f,
                    new Color4(1f, 1f, 1f, 0.28f * strength)),
                new GradientStop(
                    1f,
                    new Color4(1f, 1f, 1f, 0f))
            ];
            return _target.CreateGradientStopCollection(
                stops,
                Gamma.StandardRgb,
                ExtendMode.Clamp);
        }
    }

    public static Direct2DForegroundPainter Create(
        ID3D11Texture2D texture,
        MaterialKind material,
        float dpiScale,
        ForegroundThemeStyle? foregroundTheme = null,
        float minimumFontScale = 0.5f,
        BarPaintSettings? barPaint = null)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!float.IsFinite(minimumFontScale) || minimumFontScale <= 0 || minimumFontScale > 4)
            throw new ArgumentOutOfRangeException(nameof(minimumFontScale));
        using IDXGISurface surface = texture.QueryInterface<IDXGISurface>();
        ID2D1Factory7? factory = null;
        IDWriteFactory? writeFactory = null;
        ID2D1RenderTarget? target = null;
        try
        {
            factory = D2D1CreateFactory<ID2D1Factory7>(
                Vortice.Direct2D1.FactoryType.SingleThreaded,
                DebugLevel.None);
            writeFactory = DWriteCreateFactory<IDWriteFactory>();

            RenderTargetProperties properties = new()
            {
                DpiX = 96,
                DpiY = 96,
                MinLevel = Vortice.Direct2D1.FeatureLevel.Default,
                PixelFormat = PixelFormat.Premultiplied,
                Type = RenderTargetType.Hardware,
                Usage = RenderTargetUsage.None
            };

            target = factory.CreateDxgiSurfaceRenderTarget(surface, properties);
            Direct2DForegroundPainter painter = new(
                factory,
                writeFactory,
                target,
                material,
                dpiScale,
                foregroundTheme ??
                    ForegroundThemeStyle.Default(material),
                barPaint ?? BarPaintSettings.Default,
                minimumFontScale);
            factory = null;
            writeFactory = null;
            target = null;
            return painter;
        }
        catch
        {
            target?.Dispose();
            factory?.Dispose();
            writeFactory?.Dispose();
            throw;
        }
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

        string signature = BuildSignature(drawList);
        if (!force && string.Equals(signature, _lastSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastSignature = signature;
        _target.BeginDraw();
        _target.Clear(new Color4(0, 0, 0, 0));
        foreach (ForegroundCommand command in drawList.Commands)
        {
            PaintCommand(command, drawList.DpiScale);
        }

        _target.EndDraw().CheckError();
    }

    private void PaintCommand(ForegroundCommand command, float dpiScale)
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
                if (command.AlignRight) format.TextAlignment = TextAlignment.Trailing;
                try
                {
                    Rect shadowBounds = new(
                        command.Bounds.X + 0.8f,
                        command.Bounds.Y + 1.1f,
                        command.Bounds.Width,
                        command.Bounds.Height);
                    _target.DrawText(command.Text, format, shadowBounds, _shadow);
                    _target.DrawText(command.Text, format, bounds, tone);
                }
                finally
                {
                    format.TextAlignment = previousAlignment;
                }
                break;
            case ForegroundCommandKind.ProgressTrack:
                {
                    PixelRect bar = new(
                        command.Bounds.X,
                        command.Bounds.Y,
                        command.Bounds.Width,
                        command.Bounds.Height);
                    BarGeometryResult geometry =
                        BarGeometry.Resolve(bar, 0, _barPaint, dpiScale);
                    if (geometry.Segments.Length > 0)
                    {
                        foreach (PixelRect segment in geometry.Segments)
                        {
                            FillBar(
                                segment,
                                segment.Height * 0.5f,
                                _barPaint.Shape,
                                _track);
                        }
                    }
                    else
                    {
                        FillBar(
                            geometry.Track,
                            geometry.Radius,
                            _barPaint.Shape,
                            _track);
                    }
                }
                break;
            case ForegroundCommandKind.ProgressFill:
                if (command.Progress > 0)
                {
                    PixelRect bar = new(
                        command.Bounds.X,
                        command.Bounds.Y,
                        command.Bounds.Width,
                        command.Bounds.Height);
                    BarGeometryResult geometry =
                        BarGeometry.Resolve(bar, command.Progress, _barPaint, dpiScale);
                    if (geometry.HasFill)
                    {
                        PaintBarFill(command, geometry, tone, dpiScale);
                    }
                }
                break;
            case ForegroundCommandKind.StatusMark:
                {
                    float markRadius = Math.Min(bounds.Height * 0.28f, bounds.Width * 0.28f);
                    _target.FillRoundedRectangle(new RoundedRectangle { Rect = bounds, RadiusX = markRadius, RadiusY = markRadius }, tone);
                }
                break;
        }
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
            _target.FillRectangle(bounds, brush);
            return;
        }

        if (shape == ForegroundBarShape.Chamfer)
        {
            FillChamfer(bounds, brush);
            return;
        }

        float effectiveRadius =
            MathF.Min(radius, MathF.Min(rect.Width, rect.Height) * 0.5f);
        _target.FillRoundedRectangle(
            new RoundedRectangle
            {
                Rect = bounds,
                RadiusX = effectiveRadius,
                RadiusY = effectiveRadius
            },
            brush);
    }

    private void PaintGlow(
        ForegroundCommand command,
        BarGeometryResult geometry,
        float dpiScale)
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
        _target.PushAxisAlignedClip(
            new Rect(
                track.X - margin,
                track.Y - margin,
                track.Width + margin * 2,
                track.Height + margin * 2),
            AntialiasMode.PerPrimitive);
        try
        {
            for (int layer = 3; layer >= 1; layer--)
            {
                float expand = layer * 2f * unit;
                float alpha = intensity * (0.18f / layer);
                _barGlowBrush.Color =
                    new Color4(color.R, color.G, color.B, alpha);
                if (geometry.FillSegments.Length > 0)
                {
                    foreach (PixelRect segment in geometry.FillSegments)
                    {
                        FillBar(
                            Expand(segment, expand),
                            segment.Height * 0.5f + expand,
                            _barPaint.Shape,
                            _barGlowBrush);
                    }
                }
                else
                {
                    FillBar(
                        Expand(geometry.Fill, expand),
                        geometry.FillRadius + expand,
                        _barPaint.Shape,
                        _barGlowBrush);
                }
            }
        }
        finally
        {
            _target.PopAxisAlignedClip();
        }
    }

    private static PixelRect Expand(PixelRect rect, float amount) =>
        new(
            rect.X - amount,
            rect.Y - amount,
            rect.Width + amount * 2,
            rect.Height + amount * 2);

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
                when _barGradientStops.TryGetValue(command.Tone, out var stops):
                using (ID2D1LinearGradientBrush gradient =
                    CreateGradientBrush(geometry.Track, stops))
                {
                    FillBarShape(geometry, gradient);
                }
                break;
            case ForegroundBarStyle.Texture
                when _barTextureBases.TryGetValue(command.Tone, out var baseBrush):
                PaintTextureBar(geometry, baseBrush);
                break;
            default:
                FillBarShape(
                    geometry,
                    _barBrushes.TryGetValue(command.Tone, out var solid)
                        ? solid
                        : tone);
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
            FillBar(
                geometry.Fill,
                geometry.FillRadius,
                _barPaint.Shape,
                brush);
        }
    }

    private void PaintHighlight(BarGeometryResult geometry)
    {
        if (_barHighlightStops is null)
        {
            return;
        }

        if (geometry.FillSegments.Length > 0)
        {
            foreach (PixelRect segment in geometry.FillSegments)
            {
                using ID2D1LinearGradientBrush segmentHighlight =
                    CreateVerticalGradientBrush(segment, _barHighlightStops);
                FillBar(
                    segment,
                    segment.Height * 0.5f,
                    _barPaint.Shape,
                    segmentHighlight);
            }
            return;
        }

        using ID2D1LinearGradientBrush highlight =
            CreateVerticalGradientBrush(geometry.Fill, _barHighlightStops);
        FillBar(geometry.Fill, geometry.FillRadius, _barPaint.Shape, highlight);
    }

    private ID2D1LinearGradientBrush CreateVerticalGradientBrush(
        PixelRect rect,
        ID2D1GradientStopCollection stops)
    {
        LinearGradientBrushProperties properties = new()
        {
            StartPoint = new Vector2(rect.X, rect.Y),
            EndPoint = new Vector2(rect.X, rect.Y + rect.Height)
        };
        return _target.CreateLinearGradientBrush(
            properties,
            new BrushProperties
            {
                Opacity = 1f,
                Transform = Matrix3x2.Identity
            },
            stops);
    }

    private void PaintTextureBar(
        BarGeometryResult geometry,
        ID2D1SolidColorBrush baseBrush)
    {
        FillBarShape(geometry, baseBrush);

        int tile = Math.Max(
            BarPaintMath.TextureTileMin,
            (int)MathF.Round(geometry.Track.Height) *
                BarPaintMath.TextureTileHeightFactor);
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
                using ID2D1Geometry mask = CreateBarGeometry(
                    segment,
                    segment.Height * 0.5f,
                    _barPaint.Shape);
                DrawTextureLines(
                    geometry.Track,
                    mask,
                    lineBrush,
                    thickness,
                    period);
            }
            return;
        }

        using ID2D1Geometry continuousMask = CreateBarGeometry(
            geometry.Fill,
            geometry.FillRadius,
            _barPaint.Shape);
        DrawTextureLines(
            geometry.Track,
            continuousMask,
            lineBrush,
            thickness,
            period);
    }

    private void DrawTextureLines(
        PixelRect track,
        ID2D1Geometry mask,
        ID2D1Brush lineBrush,
        int thickness,
        int period)
    {
        LayerParameters parameters = new()
        {
            ContentBounds = new Rect(
                track.X,
                track.Y,
                track.Width,
                track.Height),
            GeometricMask = mask,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f
        };

        _target.PushLayer(parameters, TextureLayer);
        try
        {
            float width = track.Width;
            float height = track.Height;
            float phase = period / 2f;
            for (float offset = phase;
                 offset <= width + height + period;
                 offset += period)
            {
                _target.DrawLine(
                    new Vector2(track.X + offset, track.Y),
                    new Vector2(
                        track.X + offset - height,
                        track.Y + height),
                    lineBrush,
                    thickness);
            }
        }
        finally
        {
            _target.PopLayer();
        }
    }

    private ID2D1LinearGradientBrush CreateGradientBrush(
        PixelRect track,
        ID2D1GradientStopCollection stops)
    {
        LinearGradientBrushProperties properties = new()
        {
            StartPoint = new Vector2(
                track.X,
                track.Y + track.Height * 0.5f),
            EndPoint = new Vector2(
                track.X + track.Width,
                track.Y + track.Height * 0.5f)
        };
        return _target.CreateLinearGradientBrush(
            properties,
            new BrushProperties
            {
                Opacity = 1f,
                Transform = Matrix3x2.Identity
            },
            stops);
    }

    private void FillChamfer(Rect bounds, ID2D1Brush brush)
    {
        using ID2D1PathGeometry path = CreateChamferGeometry(bounds);
        _target.FillGeometry(path, brush, null);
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

    private ID2D1Geometry CreateBarGeometry(
        PixelRect rect,
        float radius,
        ForegroundBarShape shape)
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
            new RoundedRectangle
            {
                Rect = bounds,
                RadiusX = effectiveRadius,
                RadiusY = effectiveRadius
            });
    }

    private ID2D1Layer TextureLayer =>
        _textureLayer ??= _target.CreateLayer();

    private IDWriteTextFormat FormatFor(ForegroundTextRole role) =>
        role switch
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

    private IDWriteTextFormat CreateTextFormat(
        string family,
        float size,
        FontWeight weight)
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

        _disposed = true;
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _track.Dispose();
        _groupTitle?.Dispose();
        foreach (var brush in _barBrushes.Values) brush.Dispose();
        foreach (var brush in _barTextureBases.Values) brush.Dispose();
        _barTextureLine.Dispose();
        _barGlowBrush.Dispose();
        foreach (var stops in _barGradientStops.Values) stops.Dispose();
        _barHighlightStops?.Dispose();
        _textureLayer?.Dispose();
        _shadow.Dispose();
        _caption.Dispose();
        _body.Dispose();
        _title.Dispose();
        _display.Dispose();
        _target.Dispose();
        _factory.Dispose();
        _writeFactory.Dispose();
    }
}
