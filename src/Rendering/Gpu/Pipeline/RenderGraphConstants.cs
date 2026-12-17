using System.Numerics;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Materials;

namespace LiteMonitor.Rendering.Gpu.Pipeline;

public enum StudioCanvasMode
{
    /// <summary>0 = DirectComposition 预乘透明输出（或透明 PNG）。</summary>
    TransparentPremultiplied = 0,

    /// <summary>1 = 合成到纯色工作台画布。</summary>
    SolidCanvas = 1,

    /// <summary>2 = 合成到工作台透明格纹底图。</summary>
    Checkerboard = 2,

    /// <summary>3 = 合成到当前 BackPrepTex（如工作台/CLI 展示高彩测试壁纸与玻璃悬浮阴影）。</summary>
    BackdropSurface = 3
}

/// <summary>每张分组卡片传入 HLSL StructuredBuffer 的 32 字节精确几何与状态载荷（解除 12 卡片上限）。</summary>
[StructLayout(LayoutKind.Sequential)]
public struct CardGpuData
{
    public Vector4 Rect;    // x, y, width, height (物理像素，已加 SurfaceMargin 偏移)
    public Vector4 Metrics; // x=cardRadiusPx, y=headerHeightPx, z=primaryLoad(0..1), w=alertLevel(0/1/2)
}

/// <summary>与 resources/shaders/CommonScene.hlsli 逐字段精确对齐的常量缓冲。</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RenderGraphFrameConstants
{
    public Vector4 SurfaceInfo;    // surfaceW, surfaceH, dpiScale, animTimeSeconds
    public Vector4 PanelRect;      // panelX, panelY, panelW, panelH
    public Vector4 PrepRect;       // prepW, prepH, overscanPx, hasBackdrop
    public Vector4 CaptureWindow;  // winScreenX, winScreenY, winScreenW, winScreenH
    public Vector4 CaptureSource;  // srcScreenX, srcScreenY, srcW, srcH
    public Vector4 CaptureState;   // bgMode(0=None,1=Proc,2=Wallpaper/Fixed,3=Live), cardCount, rotation, familyId
    public Vector4 Pointer;        // pointerX, pointerY, pointerIntensity(0..1), windowOpacity(0..1)
    public Vector4 Geometry;       // cornerRadiusPx, cardRadiusPx, squircleExp, outlineWidthPx
    public Vector4 Chamfer;        // primaryCutPx, secondaryCutPx, glassStyle, headerPlacement
    public Vector4 OpticsA;        // thicknessPx, ior, refraction, dispersion
    public Vector4 OpticsB;        // blurRadiusPx, fogStrength, clearCenterRatio, vibrancy
    public Vector4 OpticsC;        // surfaceOpacity, tintStrength, adaptiveContrast, causticStrength
    public Vector4 Lighting;       // highlight, counterHighlight, pointerLight, shadowStrength
    public Vector4 ShadowBloom;    // shadowRadiusPx, bloomIntensity, bloomThreshold, bloomRadiusPx
    public Vector4 FamilyFxA;      // glow, ambientRatio, panelOpacity, metalBrush
    public Vector4 FamilyFxB;      // circuitIntensity, gridIntensity, gridSpeed, tubeSpecular
    public Vector4 FamilyFxC;      // cathodeMesh, scanlineIntensity, phosphorMask, crtCurvature
    public Vector4 FamilyFxD;      // vignetteStrength, flickerStrength, scannerPhase, motionEnabled
    public Vector4 PaletteBase;
    public Vector4 PalettePanel;
    public Vector4 PaletteBorder;
    public Vector4 PaletteAccent;
    public Vector4 CanvasBackdrop; // rgb=canvas sRGB, w=StudioCanvasMode
    public Vector4 KawaseParams;   // texelX, texelY, offsetScale, threshold
    public Vector4 HdrParams;      // x=isHdrLive(0/1), y=sdrWhiteScale, z=0, w=0
    public Vector4 GlassParams;    // x=glassLayout(0=Panel,1=Floating), y=textVibrancy, z=1+foregroundPrimaryLuminance (0=unknown), w=0
}

public static class RenderGraphConstantsBuilder
{
    public static void Build(
        SceneSnapshot scene,
        MaterialRuntimeSettings settings,
        int surfaceWidth,
        int surfaceHeight,
        Rectangle panelRectPx,
        int prepWidth,
        int prepHeight,
        int overscanPx,
        bool hasBackdrop,
        int effectiveBgMode,
        Rectangle windowScreenRect,
        Rectangle sourceScreenRect,
        int captureRotation,
        float animTimeSeconds,
        float userScale,
        Vector2 pointerPx,
        float pointerIntensity,
        float windowOpacity,
        StudioCanvasMode canvasMode,
        RgbaColor canvasColor,
        List<CardGpuData> cardsOut,
        out RenderGraphFrameConstants constants,
        bool isHdrBackdrop = false,
        float hdrSdrWhiteScale = 1.0f)
    {
        float dpiScale = MathF.Max(1f, scene.Dpi / 96f);
        float normalizedUserScale = float.IsFinite(userScale) && userScale > 0 ? userScale : 1f;
        float styleScale = dpiScale * normalizedUserScale;
        bool toolbar = settings.Family == ShaderFamily.LiquidGlass &&
                       settings.GlassStyle == GlassSurfaceStyle.FloatingToolbar;

        cardsOut.Clear();
        float cardRadiusPx = MathF.Max(0f, settings.CardRadius * dpiScale);
        foreach (SceneGroup group in scene.Groups.OrderBy(g => g.Order))
        {
            if (group.Bounds.Width <= 0 || group.Bounds.Height <= 0)
            {
                continue;
            }

            float maxLoad = 0f;
            float maxAlert = 0f;
            foreach (SceneMetric metric in group.Metrics)
            {
                if (metric.NormalizedValue is double norm && double.IsFinite(norm))
                {
                    maxLoad = MathF.Max(maxLoad, (float)Math.Clamp(norm, 0, 1));
                }

                float alert = metric.Status switch
                {
                    MetricStatus.Danger => 2f,
                    MetricStatus.Warning => 1f,
                    _ => 0f
                };
                maxAlert = MathF.Max(maxAlert, alert);
            }

            bool isHorizontalCol = group.StableId.StartsWith("hx:", StringComparison.Ordinal);
            GroupHeaderPlacement effectiveHeaderPlacement = scene.HeaderPlacementOverride ?? settings.HeaderPlacement;
            float headerH = isHorizontalCol
                ? 0f
                : ForegroundDrawListBuilder.ResolveInsideHeaderHeightPx(
                    group,
                    dpiScale,
                    effectiveHeaderPlacement);

            float cardW = MathF.Max(0f, (float)group.Bounds.Width * dpiScale);
            float cardH = MathF.Max(0f, (float)group.Bounds.Height * dpiScale);
            float effectiveCardRadius = isHorizontalCol
                ? MathF.Min(cardRadiusPx, MathF.Min(cardW, cardH) * 0.24f)
                : cardRadiusPx;

            cardsOut.Add(new CardGpuData
            {
                Rect = new Vector4(
                    (float)group.Bounds.X * dpiScale + panelRectPx.X,
                    (float)group.Bounds.Y * dpiScale + panelRectPx.Y,
                    cardW,
                    cardH),
                Metrics = new Vector4(effectiveCardRadius, headerH, maxLoad, maxAlert)
            });
        }

        float cornerRadiusPx = toolbar
            ? SceneMaterialLayoutBuilder.ToolbarCornerRadius(
                settings.CornerRadius,
                scene.Dpi,
                normalizedUserScale,
                panelRectPx.Width,
                panelRectPx.Height)
            : MathF.Min(settings.CornerRadius * dpiScale, MathF.Min(panelRectPx.Width, panelRectPx.Height) * 0.5f);

        float scannerPhase = settings.MotionEnabled && settings.ScannerPeriodMilliseconds > 0
            ? (animTimeSeconds % (settings.ScannerPeriodMilliseconds / 1000f)) / (settings.ScannerPeriodMilliseconds / 1000f)
            : 0f;

        float maxPrimaryCut = MathF.Min(panelRectPx.Width, panelRectPx.Height) * 0.22f;
        float maxSecondaryCut = MathF.Min(panelRectPx.Width, panelRectPx.Height) * 0.14f;
        float effectivePrimaryCut = MathF.Min(settings.PrimaryCut * dpiScale, maxPrimaryCut);
        float effectiveSecondaryCut = MathF.Min(settings.SecondaryCut * dpiScale, maxSecondaryCut);

        constants = new RenderGraphFrameConstants
        {
            SurfaceInfo = new Vector4(surfaceWidth, surfaceHeight, dpiScale, MathF.Max(0f, animTimeSeconds)),
            PanelRect = new Vector4(panelRectPx.X, panelRectPx.Y, panelRectPx.Width, panelRectPx.Height),
            PrepRect = new Vector4(prepWidth, prepHeight, overscanPx, hasBackdrop ? 1f : 0f),
            CaptureWindow = new Vector4(windowScreenRect.X, windowScreenRect.Y, Math.Max(1, windowScreenRect.Width), Math.Max(1, windowScreenRect.Height)),
            CaptureSource = new Vector4(sourceScreenRect.X, sourceScreenRect.Y, Math.Max(1, sourceScreenRect.Width), Math.Max(1, sourceScreenRect.Height)),
            CaptureState = new Vector4(effectiveBgMode, cardsOut.Count, captureRotation, (float)settings.Family),
            Pointer = new Vector4(pointerPx.X, pointerPx.Y, Math.Clamp(pointerIntensity, 0f, 1f), Math.Clamp(windowOpacity, 0f, 1f)),
            Geometry = new Vector4(cornerRadiusPx, cardRadiusPx, settings.SquircleExponent, settings.OutlineWidth * dpiScale),
            Chamfer = new Vector4(
                effectivePrimaryCut,
                effectiveSecondaryCut,
                (float)settings.GlassStyle,
                (scene.HeaderPlacementOverride ?? settings.HeaderPlacement) == GroupHeaderPlacement.Inside ? 1f : 0f),
            OpticsA = new Vector4(
                settings.Thickness * (toolbar ? styleScale : dpiScale),
                settings.Ior,
                settings.Refraction * (toolbar ? styleScale * 0.5f : 1f),
                settings.Dispersion),
            OpticsB = new Vector4(
                settings.BlurRadius * dpiScale,
                settings.FogStrength,
                settings.ClearCenterRatio,
                settings.Vibrancy),
            OpticsC = new Vector4(
                settings.SurfaceOpacity,
                settings.TintStrength,
                settings.AdaptiveContrast,
                settings.CausticStrength),
            Lighting = new Vector4(
                settings.Highlight,
                settings.CounterHighlight,
                settings.PointerLight,
                settings.Shadow),
            ShadowBloom = new Vector4(
                settings.ShadowRadius * dpiScale,
                settings.BloomIntensity,
                settings.BloomThreshold,
                settings.BloomRadius * dpiScale),
            FamilyFxA = new Vector4(settings.Glow, settings.AmbientRatio, settings.PanelOpacity, settings.MetalBrush),
            FamilyFxB = new Vector4(settings.CircuitIntensity, settings.GridIntensity, settings.GridSpeed, settings.TubeSpecular),
            FamilyFxC = new Vector4(settings.CathodeMesh, settings.ScanlineIntensity, settings.PhosphorMask, settings.CrtCurvature),
            FamilyFxD = new Vector4(settings.VignetteStrength, settings.FlickerStrength, scannerPhase, settings.MotionEnabled ? 1f : 0f),
            PaletteBase = ToVector4(settings.PaletteBase),
            PalettePanel = ToVector4(settings.PalettePanel),
            PaletteBorder = ToVector4(settings.PaletteBorder),
            PaletteAccent = ToVector4(settings.PaletteAccent),
            CanvasBackdrop = new Vector4(canvasColor.R, canvasColor.G, canvasColor.B, (float)canvasMode),
            KawaseParams = Vector4.Zero,
            HdrParams = new Vector4(
                isHdrBackdrop ? 1f : 0f,
                Math.Clamp(hdrSdrWhiteScale, 0.25f, 12.5f),
                0f,
                0f),
            GlassParams = new Vector4(
                settings.GlassLayout == GlassLayout.Floating ? 1f : 0f,
                Math.Clamp(settings.TextVibrancy, 0f, 1f),
                1f + ForegroundLuminance(settings.ForegroundTheme.Primary),
                0f)
        };
    }

    /// <summary>主前景文字的线性相对亮度（0..1），供玻璃材质判断自适应护底方向。</summary>
    private static float ForegroundLuminance(RgbaColor c)
    {
        static float ToLinear(float v)
        {
            float x = Math.Clamp(v, 0f, 1f);
            return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
        }

        return Math.Clamp(
            0.2126f * ToLinear(c.R) + 0.7152f * ToLinear(c.G) + 0.0722f * ToLinear(c.B),
            0f,
            1f);
    }

    private static Vector4 ToVector4(RgbaColor c) => new(c.R, c.G, c.B, c.A);
}
