#ifndef LITEMONITOR_COMMON_SCENE_HLSLI
#define LITEMONITOR_COMMON_SCENE_HLSLI

struct CardGpuData
{
    float4 Rect;    // x, y, width, height in surface pixel coordinates
    float4 Metrics; // x = cardRadiusPx, y = headerHeightPx, z = primaryLoad (0..1), w = alertLevel (0=Normal,1=Warn,2=Danger)
};

cbuffer RenderGraphFrameConstants : register(b0)
{
    float4 SurfaceInfo;    // x=surfaceW, y=surfaceH, z=dpiScale, w=animTimeSeconds
    float4 PanelRect;      // x=panelX, y=panelY, z=panelW, w=panelH
    float4 PrepRect;       // x=prepW, y=prepH, z=overscanPx, w=hasBackdrop (0/1)
    float4 CaptureWindow;  // x=winScreenX, y=winScreenY, z=winScreenW, w=winScreenH
    float4 CaptureSource;  // x=srcScreenX, y=srcScreenY, z=srcW, w=srcH
    float4 CaptureState;   // x=bgMode(0=None,1=Proc,2=Wallpaper/Fixed,3=Live), y=cardCount, z=rotation, w=familyId
    float4 Pointer;        // x=pointerX, y=pointerY, z=pointerIntensity(0..1), w=windowOpacity(0..1)
    float4 Geometry;       // x=cornerRadiusPx, y=cardRadiusPx, z=squircleExp, w=outlineWidthPx
    float4 Chamfer;        // x=primaryCutPx, y=secondaryCutPx, z=glassStyle(0=Std,1=Toolbar), w=headerPlacement(0=Out,1=In)
    float4 OpticsA;        // x=thicknessPx, y=ior, z=refraction, w=dispersion
    float4 OpticsB;        // x=blurRadiusPx, y=fogStrength, z=clearCenterRatio, w=vibrancy
    float4 OpticsC;        // x=surfaceOpacity, y=tintStrength, z=adaptiveContrast, w=causticStrength
    float4 Lighting;       // x=highlight, y=counterHighlight, z=pointerLight, w=shadowStrength
    float4 ShadowBloom;    // x=shadowRadiusPx, y=bloomIntensity, z=bloomThreshold, w=bloomRadiusPx
    float4 FamilyFxA;      // x=glow, y=ambientRatio, z=panelOpacity, w=metalBrush
    float4 FamilyFxB;      // x=circuitIntensity, y=gridIntensity, z=gridSpeed, w=tubeSpecular
    float4 FamilyFxC;      // x=cathodeMesh, y=scanlineIntensity, z=phosphorMask, w=crtCurvature
    float4 FamilyFxD;      // x=vignetteStrength, y=flickerStrength, z=scannerPhase, w=motionEnabled
    float4 PaletteBase;    // sRGB rgba
    float4 PalettePanel;   // sRGB rgba
    float4 PaletteBorder;  // sRGB rgba
    float4 PaletteAccent;  // sRGB rgba
    float4 CanvasBackdrop; // rgb=studio canvas sRGB, w=compositeMode (0=DCompPremul, 1=OpaqueColor, 2=Checker, 3=OpaquePrepBg)
    float4 KawaseParams;   // x=texelX, y=texelY, z=offsetScale, w=threshold
    float4 HdrParams;      // x=isHdrLive(0/1), y=sdrWhiteScale(1.0=80nit, 2.5=200nit), z=0, w=0
    float4 GlassParams;    // x=glassLayout(0=Panel,1=Floating), y=textVibrancy(0..1), z=1+foregroundPrimaryLuminance (0=unknown), w=0
};

struct FullscreenVSOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

struct MaterialPSOut
{
    float4 Color : SV_Target0;    // Linear RGB + coverage alpha
    float4 Emissive : SV_Target1; // Linear HDR Emissive RGB + mask alpha
};

// Map a surface pixel coordinate into overscanned BackPrepTex UV space
float2 SurfacePxToPrepUv(float2 surfacePx)
{
    float2 prepPos = surfacePx + PrepRect.zz;
    return clamp(prepPos / max(PrepRect.xy, float2(1.0, 1.0)), float2(0.001, 0.001), float2(0.999, 0.999));
}

// Compute effective light direction blending top-left 135 deg with optional pointer light
float2 ResolveLightDir(float2 surfacePx, float2 panelCenter, float2 panelHalfSize)
{
    float2 baseDir = normalize(float2(-0.68, -0.73));
    float ptrAmt = saturate(Pointer.z * Lighting.z);
    if (ptrAmt <= 0.001)
        return baseDir;
    float2 delta = Pointer.xy - surfacePx;
    float normScale = max(min(panelHalfSize.x, panelHalfSize.y), 1.0);
    float2 ptrDir = normalize(delta / normScale + float2(1e-4, -1e-4));
    return normalize(lerp(baseDir, ptrDir, ptrAmt * 0.65));
}

// Clear Liquid Glass daylight switch shared by the material pass (daylight crystal lift)
// and the post pass (dark ink flip). Both passes must agree so glass and typography flip
// together; below the switch the material keeps a smoked scrim for light typography.
float GlassDaylightAmount(float backdropLuma, float adaptiveContrast)
{
    return smoothstep(0.50, 0.58, backdropLuma) * saturate(adaptiveContrast);
}

#endif
