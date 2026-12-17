using System.Text.Json;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.src.Core;

namespace LiteMonitor.Rendering.Configuration;

public enum GroupHeaderPlacement
{
    Outside = 0,
    Inside = 1
}

public enum SparklineStyle
{
    Area = 0,
    Line = 1,
    Bars = 2
}

/// <summary>液态玻璃布局：整块面板或逐卡片独立悬浮玻璃。</summary>
public enum GlassLayout
{
    Panel = 0,
    Floating = 1
}

/// <summary>
/// 经由 <see cref="ThemeSchemaRegistry"/> 解析后的不可变 GPU 渲染运行参数。
/// 所有 6 大着色器家族统一消费主题调色板与开放式光学/后处理/布局参数。
/// </summary>
public sealed record MaterialRuntimeSettings(
    MaterialKind Material,
    GpuVisualPreset VisualPreset,
    RgbaColor PaletteBase,
    RgbaColor PalettePanel,
    RgbaColor PaletteBorder,
    RgbaColor PaletteAccent,
    float CornerRadius,
    float Thickness,
    float Refraction,
    float BlurRadius,
    float ClearCenterRatio,
    float SurfaceOpacity,
    float Highlight,
    float CounterHighlight,
    float Shadow,
    float PrimaryCut,
    float SecondaryCut,
    float OutlineWidth,
    float Glow,
    float AmbientRatio,
    float PanelOpacity,
    bool MotionEnabled,
    int TargetFramesPerSecond,
    int StateTransitionMilliseconds,
    int ScannerPeriodMilliseconds,
    GlassSurfaceStyle GlassStyle,
    float FogStrength,
    float TintStrength,
    float ShadowRadius,
    ForegroundThemeStyle ForegroundTheme)
{
    public BarPaintSettings BarPaint { get; init; } = BarPaintSettings.Default;

    // === 新一代多 Pass 渲染家族与开放光学参数 ===
    public ShaderFamily Family { get; init; } = ShaderFamily.LiquidGlass;
    public BackdropSourceMode BackdropMode { get; init; } = BackdropSourceMode.Wallpaper;
    public GroupHeaderPlacement HeaderPlacement { get; init; } = GroupHeaderPlacement.Outside;
    public GlassLayout GlassLayout { get; init; } = GlassLayout.Panel;
    public float TextVibrancy { get; init; }
    public float SurfaceMarginDip { get; init; } = 14f;
    public float CardRadius { get; init; } = 14f;
    public float SquircleExponent { get; init; } = 4.6f;
    public float Ior { get; init; } = 1.48f;
    public float Dispersion { get; init; } = 0.55f;
    public float Vibrancy { get; init; } = 1.30f;
    public float AdaptiveContrast { get; init; } = 0.65f;
    public float CausticStrength { get; init; } = 0.42f;
    public float PointerLight { get; init; } = 0.45f;
    public float BloomIntensity { get; init; } = 0f;
    public float BloomThreshold { get; init; } = 0.45f;
    public float BloomRadius { get; init; } = 10f;
    public float MetalBrush { get; init; } = 0.42f;
    public float CircuitIntensity { get; init; } = 0.45f;
    public float GridIntensity { get; init; } = 0.55f;
    public float GridSpeed { get; init; } = 0.65f;
    public float TubeSpecular { get; init; } = 0.62f;
    public float CathodeMesh { get; init; } = 0.35f;
    public float ScanlineIntensity { get; init; } = 0.48f;
    public float PhosphorMask { get; init; } = 0.32f;
    public float CrtCurvature { get; init; } = 0.055f;
    public float VignetteStrength { get; init; } = 0.42f;
    public float FlickerStrength { get; init; } = 0.02f;
    public bool SparklineEnabled { get; init; }
    public SparklineStyle SparklineStyle { get; init; } = SparklineStyle.Area;
    public float SparklineHeightDip { get; init; } = 14f;
    public float SparklineGlow { get; init; } = 0.35f;

    /// <summary>是否需要执行 Dual Kawase 背景模糊金字塔。</summary>
    public bool UsesBlurPass =>
        BackdropMode != BackdropSourceMode.None &&
        BlurRadius > 0.5f &&
        Family is ShaderFamily.LiquidGlass or ShaderFamily.FrostedMinimal;

    /// <summary>是否需要分配与执行 HDR Emissive + Dual Kawase Bloom 通道。</summary>
    public bool UsesBloomPass => BloomIntensity > 0.01f;

    /// <summary>当前主题在无交互/无数据变更时是否存在持续帧动画。</summary>
    public bool HasContinuousAnimation =>
        MotionEnabled &&
        (BackdropMode == BackdropSourceMode.Procedural ||
         ScannerPeriodMilliseconds > 0 ||
         (Family == ShaderFamily.VaporSynth && GridSpeed > 0.01f) ||
         (Family is ShaderFamily.CrtTerminal or ShaderFamily.NixieBrass && FlickerStrength > 0.005f));

    public static MaterialRuntimeSettings Create(
        ThemeRenderingConfig? configuration,
        MaterialKind material,
        ForegroundThemeStyle? foregroundTheme = null)
    {
        Dictionary<string, JsonElement> parameters =
            configuration?.Parameters ?? new Dictionary<string, JsonElement>();
        Dictionary<string, JsonElement> motion =
            configuration?.Motion ?? new Dictionary<string, JsonElement>();

        ShaderFamily family = configuration is not null && ThemeSchemaRegistry.TryResolveFamily(configuration, out ShaderFamily resolved)
            ? resolved
            : material == MaterialKind.CyberPunk
                ? ShaderFamily.CyberHud
                : ShaderFamily.LiquidGlass;

        BackdropSourceMode backdropMode = configuration is not null
            ? ThemeSchemaRegistry.ResolveBackdropMode(configuration, family)
            : ThemeSchemaRegistry.GetFamilySpec(family).DefaultBackdropMode;

        GlassSurfaceStyle glassStyle = ReadGlassStyle(parameters, "glassStyle", GlassSurfaceStyle.Standard);
        bool toolbar = family == ShaderFamily.LiquidGlass && glassStyle == GlassSurfaceStyle.FloatingToolbar;
        GpuVisualPreset visualPreset = ReadVisualPreset(parameters);
        bool isLegacyDefault = material == MaterialKind.None && configuration is null;

        (RgbaColor palBase, RgbaColor palPanel, RgbaColor palBorder, RgbaColor palAccent) = DefaultPaletteFor(family, material);

        if (isLegacyDefault)
        {
            return new MaterialRuntimeSettings(
                MaterialKind.None,
                GpuVisualPreset.Default,
                new RgbaColor(0, 0, 0, 1),
                new RgbaColor(0, 0, 0, 1),
                new RgbaColor(0, 0, 0, 1),
                new RgbaColor(0, 0, 0, 1),
                0, 0, 0, 0, 0, 1, 1, 1, 0.34f,
                0, 0, 0, 0, 0, 1,
                MotionEnabled: false,
                TargetFramesPerSecond: 30,
                StateTransitionMilliseconds: 0,
                ScannerPeriodMilliseconds: 0,
                GlassStyle: GlassSurfaceStyle.Standard,
                FogStrength: 0,
                TintStrength: 0,
                ShadowRadius: 0,
                ForegroundTheme: foregroundTheme ?? ForegroundThemeStyle.Default(MaterialKind.None))
            {
                Family = ShaderFamily.FrostedMinimal,
                BackdropMode = BackdropSourceMode.None,
                SurfaceMarginDip = 0
            };
        }

        float cornerDefault = family switch
        {
            ShaderFamily.LiquidGlass => toolbar ? 30f : 26f,
            ShaderFamily.CyberHud => 0f,
            ShaderFamily.VaporSynth => 10f,
            ShaderFamily.NixieBrass => 6f,
            ShaderFamily.CrtTerminal => 14f,
            _ => 18f
        };
        float cardRadiusDefault = family switch
        {
            ShaderFamily.LiquidGlass => 16f,
            ShaderFamily.CyberHud => 6f,
            ShaderFamily.VaporSynth => 10f,
            ShaderFamily.NixieBrass => 8f,
            ShaderFamily.CrtTerminal => 6f,
            _ => 12f
        };
        float defaultThickness = family == ShaderFamily.LiquidGlass ? (toolbar ? 8f : 3.2f) : 0f;
        float defaultRefraction = family == ShaderFamily.LiquidGlass ? (toolbar ? 8f : 2.8f) : 0f;
        float defaultBlur = family == ShaderFamily.LiquidGlass ? (toolbar ? 8f : 12f) : 0f;
        float defaultFog = family == ShaderFamily.LiquidGlass ? (toolbar ? 0.16f : 0.38f) : 0f;
        float defaultSurfaceOpacity = family switch
        {
            ShaderFamily.LiquidGlass => toolbar ? 0.055f : 0.14f,
            ShaderFamily.FrostedMinimal => 0.90f,
            _ => 1.0f
        };
        float defaultShadow = family == ShaderFamily.LiquidGlass ? (toolbar ? 0.115f : 0.38f) : 0.36f;
        float defaultShadowRadius = family switch
        {
            ShaderFamily.LiquidGlass => toolbar ? 30f : 18f,
            ShaderFamily.FrostedMinimal => 14f,
            ShaderFamily.VaporSynth => 12f,
            ShaderFamily.CrtTerminal => 12f,
            _ => 10f
        };
        float defaultSurfaceMargin = family switch
        {
            ShaderFamily.LiquidGlass => toolbar ? 0f : 16f,
            ShaderFamily.FrostedMinimal => 14f,
            ShaderFamily.VaporSynth => 12f,
            ShaderFamily.CyberHud => 10f,
            ShaderFamily.CrtTerminal => 10f,
            _ => 8f
        };
        float defaultGlow = family switch
        {
            ShaderFamily.CyberHud => 24f,
            ShaderFamily.VaporSynth => 32f,
            ShaderFamily.NixieBrass => 28f,
            ShaderFamily.CrtTerminal => 26f,
            _ => 0f
        };
        float defaultBloom = family switch
        {
            ShaderFamily.CyberHud => 0.65f,
            ShaderFamily.VaporSynth => 0.85f,
            ShaderFamily.NixieBrass => 0.78f,
            ShaderFamily.CrtTerminal => 0.72f,
            _ => 0f
        };
        float defaultOutline = family switch
        {
            ShaderFamily.CrtTerminal => 2.0f,
            ShaderFamily.NixieBrass => 1.6f,
            ShaderFamily.CyberHud or ShaderFamily.VaporSynth => 1.4f,
            _ => 1.0f
        };
        float defaultPanelOpacity = family switch
        {
            ShaderFamily.LiquidGlass => 0.22f,
            ShaderFamily.FrostedMinimal => 0.92f,
            ShaderFamily.CrtTerminal => 0.98f,
            ShaderFamily.NixieBrass => 0.97f,
            _ => 0.95f
        };
        bool defaultMotionEnabled = ThemeSchemaRegistry.GetFamilySpec(family).DefaultHasContinuousMotion
            || (family == ShaderFamily.LiquidGlass && visualPreset == GpuVisualPreset.NebulaAurora);
        int defaultFps = family == ShaderFamily.LiquidGlass ? 60 : 30;
        int defaultScannerMs = family switch
        {
            ShaderFamily.CyberHud => 2800,
            ShaderFamily.VaporSynth => 3600,
            _ => 0
        };

        float parsedSurfaceOpacity = ReadSingle(parameters, "surfaceOpacity", defaultSurfaceOpacity, 0, 1);
        float parsedTintStrength = ReadSingle(
            parameters,
            "tintStrength",
            toolbar ? 0.038f : parsedSurfaceOpacity,
            0,
            1);

        MaterialKind effectiveMaterial = material != MaterialKind.None
            ? material
            : ThemeSchemaRegistry.ToLegacyMaterialId(family) == ThemeRenderingConfig.LiquidGlassMaterial
                ? MaterialKind.LiquidGlass
                : MaterialKind.CyberPunk;

        return new MaterialRuntimeSettings(
            effectiveMaterial,
            VisualPreset: visualPreset,
            PaletteBase: palBase,
            PalettePanel: palPanel,
            PaletteBorder: palBorder,
            PaletteAccent: palAccent,
            CornerRadius: ReadSingle(parameters, "cornerRadius", cornerDefault, 0, 64),
            Thickness: ReadSingle(parameters, "thickness", defaultThickness, 0, 16),
            Refraction: ReadSingle(parameters, "refraction", defaultRefraction, 0, 10),
            BlurRadius: ReadSingle(parameters, "blurRadius", defaultBlur, 0, 32),
            ClearCenterRatio: ReadSingle(parameters, "clearCenterRatio", family == ShaderFamily.LiquidGlass ? 0.22f : 0f, 0, 1),
            SurfaceOpacity: parsedSurfaceOpacity,
            Highlight: ReadSingle(parameters, "highlight", toolbar ? 0.72f : 0.85f, 0, 1),
            CounterHighlight: ReadSingle(parameters, "counterHighlight", 0.55f, 0, 1),
            Shadow: ReadSingle(parameters, "shadow", defaultShadow, 0, 1),
            PrimaryCut: ReadSingle(parameters, "primaryCut", family == ShaderFamily.CyberHud ? 14f : (family == ShaderFamily.VaporSynth ? 10f : (family == ShaderFamily.NixieBrass ? 8f : 0f)), 0, 64),
            SecondaryCut: ReadSingle(parameters, "secondaryCut", family == ShaderFamily.CyberHud ? 8f : (family is ShaderFamily.VaporSynth or ShaderFamily.NixieBrass ? 6f : 0f), 0, 32),
            OutlineWidth: ReadSingle(parameters, "outlineWidth", defaultOutline, 0, 8),
            Glow: ReadSingle(parameters, "glow", defaultGlow, 0, 100),
            AmbientRatio: ReadSingle(parameters, "ambientRatio", 0.14f, 0, 1),
            PanelOpacity: ReadSingle(parameters, "panelOpacity", defaultPanelOpacity, 0, 1),
            MotionEnabled: ReadBoolean(motion, "motionEnabled", defaultMotionEnabled),
            TargetFramesPerSecond: ReadInt32(motion, "targetFps", defaultFps, 1, 240),
            StateTransitionMilliseconds: ReadInt32(motion, "stateTransitionMs", 180, 0, 5000),
            ScannerPeriodMilliseconds: ReadInt32(motion, "scannerPeriodMs", defaultScannerMs, 0, 60000),
            GlassStyle: glassStyle,
            FogStrength: ReadSingle(parameters, "fogStrength", defaultFog, 0, 1),
            TintStrength: parsedTintStrength,
            ShadowRadius: ReadSingle(parameters, "shadowRadius", defaultShadowRadius, 0, 64),
            ForegroundTheme: foregroundTheme ?? ForegroundThemeStyle.Default(effectiveMaterial))
        {
            Family = family,
            BackdropMode = backdropMode,
            HeaderPlacement = family == ShaderFamily.LiquidGlass && !toolbar && ReadGlassLayout(parameters) == GlassLayout.Floating
                ? GroupHeaderPlacement.Inside
                : ReadHeaderPlacement(parameters),
            GlassLayout = family == ShaderFamily.LiquidGlass && !toolbar ? ReadGlassLayout(parameters) : GlassLayout.Panel,
            TextVibrancy = family == ShaderFamily.LiquidGlass ? ReadSingle(parameters, "textVibrancy", 0f, 0, 1) : 0f,
            SurfaceMarginDip = ReadSingle(parameters, "surfaceMargin", defaultSurfaceMargin, 0, 32),
            CardRadius = ReadSingle(parameters, "cardRadius", cardRadiusDefault, 0, 32),
            SquircleExponent = ReadSingle(parameters, "squircleExponent", 4.6f, 2f, 6f),
            Ior = ReadSingle(parameters, "ior", 1.48f, 1.0f, 2.2f),
            Dispersion = ReadSingle(parameters, "dispersion", family == ShaderFamily.LiquidGlass ? 0.55f : 0f, 0, 2.5f),
            Vibrancy = ReadSingle(parameters, "vibrancy", family == ShaderFamily.LiquidGlass ? 1.30f : 1.0f, 0.5f, 2.0f),
            AdaptiveContrast = ReadSingle(parameters, "adaptiveContrast", family == ShaderFamily.LiquidGlass ? 0.65f : 0f, 0, 1),
            CausticStrength = ReadSingle(parameters, "causticStrength", family == ShaderFamily.LiquidGlass ? 0.42f : 0f, 0, 1),
            PointerLight = ReadSingle(parameters, "pointerLight", family == ShaderFamily.LiquidGlass ? 0.55f : 0.25f, 0, 1),
            BloomIntensity = ReadSingle(parameters, "bloomIntensity", defaultBloom, 0, 2.0f),
            BloomThreshold = ReadSingle(parameters, "bloomThreshold", 0.45f, 0.1f, 1.5f),
            BloomRadius = ReadSingle(parameters, "bloomRadius", 10f, 0, 24f),
            MetalBrush = ReadSingle(parameters, "metalBrush", family == ShaderFamily.NixieBrass ? 0.65f : 0.38f, 0, 1),
            CircuitIntensity = ReadSingle(parameters, "circuitIntensity", 0.45f, 0, 1),
            GridIntensity = ReadSingle(parameters, "gridIntensity", 0.55f, 0, 1),
            GridSpeed = ReadSingle(parameters, "gridSpeed", 0.65f, 0, 3f),
            TubeSpecular = ReadSingle(parameters, "tubeSpecular", 0.62f, 0, 1),
            CathodeMesh = ReadSingle(parameters, "cathodeMesh", 0.35f, 0, 1),
            ScanlineIntensity = ReadSingle(parameters, "scanlineIntensity", 0.48f, 0, 1),
            PhosphorMask = ReadSingle(parameters, "phosphorMask", 0.32f, 0, 1),
            CrtCurvature = ReadSingle(parameters, "crtCurvature", 0.055f, 0, 0.25f),
            VignetteStrength = ReadSingle(parameters, "vignetteStrength", 0.42f, 0, 1),
            FlickerStrength = ReadSingle(parameters, "flickerStrength", family is ShaderFamily.CrtTerminal or ShaderFamily.NixieBrass ? 0.02f : 0f, 0, 0.3f),
            SparklineEnabled = ReadBoolean(parameters, "sparklineEnabled", false),
            SparklineStyle = ReadSparklineStyle(parameters),
            SparklineHeightDip = ReadSingle(parameters, "sparklineHeight", 14f, 8f, 28f),
            SparklineGlow = ReadSingle(parameters, "sparklineGlow", 0.35f, 0, 1)
        };
    }

    public static MaterialRuntimeSettings Create(
        ThemeRenderingConfig? configuration,
        MaterialKind material,
        Theme? theme)
    {
        var settings = Create(configuration, material);
        if (theme is null)
        {
            return settings;
        }

        // 所有 6 大着色器家族统一消费主题调色板、字体、卡片圆角与进度条样式。
        float layoutScale = theme.Layout is not null && theme.Layout.LayoutScale > 0.01f
            ? theme.Layout.LayoutScale
            : 1.0f;
        float resolvedCardRadius = configuration?.Parameters is { } p && p.ContainsKey("cardRadius")
            ? settings.CardRadius
            : (theme.Layout is not null && theme.Layout.GroupRadius > 0
                ? Math.Clamp(theme.Layout.GroupRadius / layoutScale, 0f, 32f)
                : settings.CardRadius);

        return settings with
        {
            BarPaint = ReadBarPaint(theme, configuration),
            CardRadius = resolvedCardRadius,
            ForegroundTheme = ThemeForegroundStyleFactory.Create(theme, settings.Material),
            PaletteBase = ParseColor(theme.Color?.Background, settings.PaletteBase),
            PalettePanel = ParseColor(theme.Color?.GroupBackground, settings.PalettePanel),
            PaletteBorder = ParseColor(theme.Color?.Border, settings.PaletteBorder),
            PaletteAccent = ParseColor(theme.Color?.BarLow, settings.PaletteAccent)
        };
    }

    private static (RgbaColor Base, RgbaColor Panel, RgbaColor Border, RgbaColor Accent) DefaultPaletteFor(
        ShaderFamily family,
        MaterialKind material) => family switch
        {
            ShaderFamily.LiquidGlass => (
                new RgbaColor(0.063f, 0.098f, 0.157f, 1),
                new RgbaColor(0.118f, 0.176f, 0.271f, 0.30f),
                new RgbaColor(0.847f, 0.949f, 1.0f, 1),
                new RgbaColor(0.306f, 0.894f, 0.769f, 1)),
            ShaderFamily.CyberHud => (
                new RgbaColor(0.039f, 0.067f, 0.086f, 1),
                new RgbaColor(0.067f, 0.110f, 0.141f, 1),
                new RgbaColor(0.176f, 0.416f, 0.494f, 1),
                new RgbaColor(0.235f, 0.902f, 0.961f, 1)),
            ShaderFamily.VaporSynth => (
                new RgbaColor(0.094f, 0.039f, 0.161f, 1),
                new RgbaColor(0.141f, 0.063f, 0.235f, 1),
                new RgbaColor(1.0f, 0.310f, 0.847f, 1),
                new RgbaColor(0.224f, 0.961f, 1.0f, 1)),
            ShaderFamily.NixieBrass => (
                new RgbaColor(0.090f, 0.067f, 0.043f, 1),
                new RgbaColor(0.133f, 0.094f, 0.059f, 1),
                new RgbaColor(0.651f, 0.486f, 0.275f, 1),
                new RgbaColor(1.0f, 0.604f, 0.235f, 1)),
            ShaderFamily.CrtTerminal => (
                new RgbaColor(0.024f, 0.051f, 0.031f, 1),
                new RgbaColor(0.039f, 0.090f, 0.055f, 1),
                new RgbaColor(0.122f, 0.369f, 0.204f, 1),
                new RgbaColor(0.259f, 1.0f, 0.478f, 1)),
            ShaderFamily.FrostedMinimal => (
                new RgbaColor(0.086f, 0.098f, 0.122f, 1),
                new RgbaColor(0.122f, 0.141f, 0.176f, 1),
                new RgbaColor(0.212f, 0.243f, 0.302f, 1),
                new RgbaColor(0.345f, 0.651f, 1.0f, 1)),
            _ => material == MaterialKind.CyberPunk
                ? (
                    new RgbaColor(0.042f, 0.074f, 0.086f, 1),
                    new RgbaColor(0.071f, 0.106f, 0.141f, 1),
                    new RgbaColor(0.204f, 0.314f, 0.392f, 1),
                    new RgbaColor(0.282f, 0.902f, 0.949f, 1))
                : (
                    new RgbaColor(0.027f, 0.039f, 0.071f, 1),
                    new RgbaColor(0.071f, 0.094f, 0.212f, 0.18f),
                    new RgbaColor(0.847f, 0.949f, 1.0f, 1),
                    new RgbaColor(0.345f, 0.898f, 0.761f, 1))
        };

    private static BarPaintSettings ReadBarPaint(
        Theme theme,
        ThemeRenderingConfig? configuration)
    {
        ForegroundBarStyle style = theme.Layout is null
            ? ForegroundBarStyle.Solid
            : NormalizeBarStyle(theme.Layout.BarStyle);
        IReadOnlyDictionary<string, JsonElement>? parameters =
            configuration?.Parameters;
        ForegroundBarShape shape = parameters is null
            ? ForegroundBarShape.Round
            : ReadBarShape(parameters);
        float highlight = parameters is null
            ? 0
            : ReadSingle(parameters, "barHighlight", 0, 0, 1);
        int segments = parameters is null
            ? 0
            : ReadInt32(parameters, "barSegments", 0, 0, 64);
        float segmentGap = parameters is null
            ? 0
            : ReadSingle(parameters, "barSegmentGap", 0, 0, 4);
        float glow = parameters is null
            ? 0
            : ReadSingle(parameters, "barGlow", 0, 0, 100);
        float heightScale = parameters is null
            ? 1
            : ReadSingle(parameters, "barHeightScale", 1, 0.75f, 1.35f);
        return BarPaintSettings.Default with
        {
            BarStyle = style,
            Shape = shape,
            Highlight = highlight,
            Segments = segments,
            SegmentGapDip = segmentGap,
            Glow = glow,
            HeightScale = heightScale
        };
    }

    private static ForegroundBarShape ReadBarShape(
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("barShape", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return ForegroundBarShape.Round;
        }

        return value.GetString()?.Trim().ToLowerInvariant() switch
        {
            "square" => ForegroundBarShape.Square,
            "chamfer" => ForegroundBarShape.Chamfer,
            _ => ForegroundBarShape.Round
        };
    }

    private static GlassLayout ReadGlassLayout(
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("glassLayout", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return GlassLayout.Panel;
        }

        return string.Equals(value.GetString()?.Trim(), "floating", StringComparison.OrdinalIgnoreCase)
            ? GlassLayout.Floating
            : GlassLayout.Panel;
    }

    private static GroupHeaderPlacement ReadHeaderPlacement(
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("headerPlacement", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return GroupHeaderPlacement.Outside;
        }

        return string.Equals(value.GetString()?.Trim(), "inside", StringComparison.OrdinalIgnoreCase)
            ? GroupHeaderPlacement.Inside
            : GroupHeaderPlacement.Outside;
    }

    private static SparklineStyle ReadSparklineStyle(
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("sparklineStyle", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return SparklineStyle.Area;
        }

        return value.GetString()?.Trim().ToLowerInvariant() switch
        {
            "line" => SparklineStyle.Line,
            "bars" => SparklineStyle.Bars,
            _ => SparklineStyle.Area
        };
    }

    private static ForegroundBarStyle NormalizeBarStyle(int style) => style switch
    {
        (int)ForegroundBarStyle.Gradient => ForegroundBarStyle.Gradient,
        (int)ForegroundBarStyle.Texture => ForegroundBarStyle.Texture,
        _ => ForegroundBarStyle.Solid
    };

    private static GpuVisualPreset ReadVisualPreset(
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("visualPreset", out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return GpuVisualPreset.Default;
        }

        return value.GetString()?.Trim().ToLowerInvariant() switch
        {
            "nebulaaurora" => GpuVisualPreset.NebulaAurora,
            "nixiebrass" => GpuVisualPreset.NixieBrass,
            "crtphosphor" => GpuVisualPreset.CrtPhosphor,
            _ => GpuVisualPreset.Default
        };
    }

    private static RgbaColor ParseColor(string? text, RgbaColor fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        ThemeColorParseResult result = ThemeColorParser.TryParse(text);
        if (!result.Success)
        {
            return fallback;
        }

        Color color = result.Color;
        return new RgbaColor(
            color.R / 255f,
            color.G / 255f,
            color.B / 255f,
            color.A / 255f);
    }

    private static float ReadSingle(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        float fallback,
        float minimum,
        float maximum)
    {
        if (!values.TryGetValue(key, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetSingle(out float number) ||
            !float.IsFinite(number))
        {
            return fallback;
        }

        return Math.Clamp(number, minimum, maximum);
    }

    private static int ReadInt32(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        int fallback,
        int minimum,
        int maximum)
    {
        if (!values.TryGetValue(key, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int number))
        {
            return fallback;
        }

        return Math.Clamp(number, minimum, maximum);
    }

    private static bool ReadBoolean(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        bool fallback)
    {
        if (!values.TryGetValue(key, out JsonElement value) ||
            value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            return fallback;
        }

        return value.GetBoolean();
    }

    private static GlassSurfaceStyle ReadGlassStyle(
        IReadOnlyDictionary<string, JsonElement> values,
        string key,
        GlassSurfaceStyle fallback)
    {
        if (!values.TryGetValue(key, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return fallback;
        }

        string normalized = value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized switch
        {
            ThemeRenderingConfig.FloatingToolbarGlassStyle =>
                GlassSurfaceStyle.FloatingToolbar,
            ThemeRenderingConfig.StandardGlassStyle =>
                GlassSurfaceStyle.Standard,
            _ => fallback
        };
    }
}
