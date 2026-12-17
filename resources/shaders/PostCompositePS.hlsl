#include "CommonMath.hlsli"
#include "CommonNoise.hlsli"
#include "CommonScene.hlsli"

Texture2D MaterialColorTex : register(t0);
Texture2D ForegroundColorTex : register(t1);
Texture2D BloomTex : register(t2);
Texture2D BlurCoarseTex : register(t3);
StructuredBuffer<CardGpuData> Cards : register(t4);
Texture2D BackPrepTex : register(t5);
SamplerState LinearClamp : register(s0);

// Final full-frame composite & post-processing pass:
// 1. Composites Direct2D foreground over linear Material pass (with adaptive contrast protection on Liquid Glass).
// 2. Additively blends Linear HDR Dual Kawase Bloom (extends naturally into outer SurfaceMargin!).
// 3. Applies full-frame CRT scanlines / RGB aperture grille / glass reflection or Nixie hex cathode mesh OVER foreground text.
// 4. Converts Linear -> sRGB, applies global windowOpacity (replaces LWA_ALPHA in DirectComposition mode!),
//    and outputs premultiplied BGRA8 (or composites onto Studio preview canvas when CanvasBackdrop.w > 0.5).
float4 PSMain(FullscreenVSOut input) : SV_Target0
{
    float2 uv = input.Uv;
    float2 px = uv * SurfaceInfo.xy;
    float dpi = max(SurfaceInfo.z, 1.0);
    float familyId = CaptureState.w;

    float4 mat = MaterialColorTex.SampleLevel(LinearClamp, uv, 0);
    float3 linCol = mat.rgb; // Non-premultiplied linear color inside mat.a
    float outAlpha = mat.a;

    // Panel geometry mask for post effects (CRT screen interior / Nixie cards)
    float2 panelCenter = PanelRect.xy + PanelRect.zw * 0.5;
    float2 panelHalf = max(PanelRect.zw * 0.5, float2(1.0, 1.0));
    float2 localP = px - panelCenter;

    // 1. Sample Direct2D Foreground (Premultiplied sRGB -> Straight Linear)
    float2 fgUv = uv;
    float crtScreenMask = 0.0;
    float2 crtScreenUv = float2(0.5, 0.5);

    if (familyId > 3.5 && familyId < 4.5) // ShaderFamily.CrtTerminal == 4
    {
        float bezelThickness = clamp(6.0 * dpi, 3.0, 9.0 * dpi);
        float2 screenHalf = max(panelHalf - bezelThickness, float2(4.0, 4.0));
        float screenR = max(max(Geometry.x, 10.0 * dpi) - bezelThickness * 0.65, 4.0 * dpi);
        float screenSdf = SdCornerSquircle(localP, screenHalf, screenR, 3.4);
        crtScreenMask = CoverageFromSdf(screenSdf);
        crtScreenUv = saturate((localP + screenHalf) / max(screenHalf * 2.0, float2(1.0, 1.0)));

        // Subtle CRT barrel curvature applied smoothly to foreground UV inside screen cavity
        float curv = FamilyFxC.w;
        if (crtScreenMask > 0.01 && curv > 0.001)
        {
            float2 c = crtScreenUv * 2.0 - 1.0;
            float r2 = dot(c, c);
            float2 warped = c * (1.0 + curv * r2 * 0.35);
            float2 warpedPx = panelCenter + warped * screenHalf;
            fgUv = saturate(warpedPx / max(SurfaceInfo.xy, float2(1.0, 1.0)));
        }
    }

    float4 fgPremulSrgb = ForegroundColorTex.SampleLevel(LinearClamp, fgUv, 0);
    float fgA = saturate(fgPremulSrgb.a);
    float3 fgStraightSrgb = fgA > 1e-4 ? saturate(fgPremulSrgb.rgb / fgA) : float3(0.0, 0.0, 0.0);

    // Unified Apple Liquid Glass per-region adaptive ink & soft localized typography shadow
    float3 baseLinGlass = SrgbToLinear(PaletteBase.rgb);
    bool adaptiveClearGlass = (familyId < 0.5) && (OpticsC.z > 0.01) && (Luminance(baseLinGlass) <= 0.42);
    if (adaptiveClearGlass && outAlpha > 0.05)
    {
        float coarseLuma = PrepRect.w > 0.5
            ? Luminance(BlurCoarseTex.SampleLevel(LinearClamp, SurfacePxToPrepUv(px), 0).rgb)
            : Luminance(linCol);
        float lightInk = GlassDaylightAmount(coarseLuma, OpticsC.z);

        // Soft localized legibility halo on mid-tone backdrops: an 8-tap ring slightly below the
        // glyphs darkens the glass just around typography instead of a hard offset drop shadow.
        float2 texel = 1.0 / max(SurfaceInfo.xy, float2(1.0, 1.0));
        float2 shStep = float2(1.0, 1.0) * dpi * texel;
        float2 shWide = float2(1.8, 1.8) * dpi * texel;
        float2 shBias = float2(0.0, -0.75 * dpi) * texel;
        float shA = 0.0;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2(-shStep.x, -shStep.y), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2( shStep.x, -shStep.y), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2(-shStep.x,  shStep.y), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2( shStep.x,  shStep.y), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2(-shWide.x, 0.0), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2( shWide.x, 0.0), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2(0.0, -shWide.y), 0).a;
        shA += ForegroundColorTex.SampleLevel(LinearClamp, fgUv + shBias + float2(0.0,  shWide.y), 0).a;
        shA = saturate(shA * 0.125) * (1.0 - fgA * 0.90);
        float shadowOpacity = shA * lerp(0.22, 0.0, lightInk) * OpticsC.z;
        linCol *= (1.0 - shadowOpacity);

        // Per-region ink flip over bright/white windows (neutral -> Apple charcoal; semantic -> vibrant daylight jewel tones)
        if (lightInk > 0.001 && fgA > 0.001)
        {
            float maxC = max(fgStraightSrgb.r, max(fgStraightSrgb.g, fgStraightSrgb.b));
            float minC = min(fgStraightSrgb.r, min(fgStraightSrgb.g, fgStraightSrgb.b));
            float chroma = maxC - minC;
            float isNeutral = 1.0 - smoothstep(0.08, 0.22, chroma);

            // Suppress D2D's dark text drop-shadow pixels (low brightness, low chroma) on bright/white glass
            // so dark charcoal typography renders with crisp Apple anti-aliasing and zero halo.
            float isD2dShadow = isNeutral * (1.0 - smoothstep(0.18, 0.42, maxC));
            fgA *= lerp(1.0, 0.06, lightInk * isD2dShadow);

            float3 darkInkSrgb = lerp(float3(0.055, 0.085, 0.145), float3(0.24, 0.30, 0.38), saturate((1.0 - maxC) * 2.4));
            float fgAvg = dot(fgStraightSrgb, float3(0.299, 0.587, 0.114));
            float3 vivid = saturate(lerp(float3(fgAvg, fgAvg, fgAvg), fgStraightSrgb, 1.42));
            float3 deepColorSrgb = pow(max(vivid, 0.0001), 1.48) * float3(0.84, 0.68, 0.72);

            float3 daylightFgSrgb = lerp(deepColorSrgb, darkInkSrgb, isNeutral);
            fgStraightSrgb = lerp(fgStraightSrgb, daylightFgSrgb, lightInk);
        }

        // Text vibrancy: neutral typography and tracks blend with the glass beneath them
        // (plus-lighter), so labels pick up the backdrop hue the way Apple vibrant labels do.
        // Semantic colors and flipped dark ink stay untouched.
        float textVib = saturate(GlassParams.y);
        if (textVib > 0.001 && fgA > 0.001)
        {
            float vMax = max(fgStraightSrgb.r, max(fgStraightSrgb.g, fgStraightSrgb.b));
            float vMin = min(fgStraightSrgb.r, min(fgStraightSrgb.g, fgStraightSrgb.b));
            float vNeutral = 1.0 - smoothstep(0.10, 0.26, vMax - vMin);
            float vLight = smoothstep(0.35, 0.70, vMax);
            float3 fgLinV = SrgbToLinear(fgStraightSrgb);
            float3 plusLighter = saturate(fgLinV * 0.92 + linCol * 0.75);
            float vWeight = textVib * vNeutral * vLight * (1.0 - lightInk);
            fgStraightSrgb = LinearToSrgb(lerp(fgLinV, plusLighter, vWeight));
        }
    }

    float3 fgLin = SrgbToLinear(fgStraightSrgb);

    // Fallback readability micro-scrim for non-adaptive pre-baked light Liquid Glass themes
    if (!adaptiveClearGlass && familyId < 0.5 && OpticsC.z > 0.01 && fgA > 0.001 && outAlpha > 0.05)
    {
        float bgLuma = Luminance(linCol);
        float fgLuma = Luminance(fgLin);
        float contrastGap = abs(fgLuma - bgLuma);
        if (contrastGap < 0.32)
        {
            float need = saturate((0.32 - contrastGap) / 0.32) * OpticsC.z;
            float3 scrimTarget = fgLuma > 0.45 ? float3(0.01, 0.015, 0.025) : float3(0.95, 0.97, 0.99);
            linCol = lerp(linCol, scrimTarget, need * 0.48);
        }
    }

    // Standard linear Porter-Duff Over: Foreground over Material
    if (fgA > 0.0005)
    {
        float combinedA = fgA + outAlpha * (1.0 - fgA);
        linCol = (fgLin * fgA + linCol * outAlpha * (1.0 - fgA)) / max(combinedA, 1e-4);
        outAlpha = combinedA;
    }

    // 2. Additive Linear HDR Dual Kawase Bloom (can spill softly into outer SurfaceMargin!)
    float bloomInt = ShadowBloom.y;
    if (bloomInt > 0.01)
    {
        float3 bloom = BloomTex.SampleLevel(LinearClamp, uv, 0).rgb * bloomInt;
        float bloomLuma = max(max(bloom.r, bloom.g), bloom.b);
        if (bloomLuma > 0.0005)
        {
            // Premultiplied additive emission so outer bloom glows over transparent desktop cleanly
            float3 premulBase = linCol * outAlpha + bloom;
            float nextAlpha = saturate(max(outAlpha, saturate(bloomLuma * 0.85)));
            linCol = premulBase / max(nextAlpha, 1e-4);
            outAlpha = nextAlpha;
        }
    }

    // 3. Full-Frame Family Post-Processing (affects BOTH material and foreground text!)
    if (familyId > 3.5 && familyId < 4.5 && crtScreenMask > 0.01) // CRT Terminal
    {
        // Horizontal CRT scanlines (crisp 3px period scaled gently by DPI)
        float scanInt = FamilyFxC.y;
        float scanPeriod = max(3.0 * dpi, 3.0);
        float scanWave = 0.5 + 0.5 * cos(px.y * (2.0 * PI / scanPeriod));
        float scanFactor = 1.0 - scanInt * (0.48 * (1.0 - scanWave));

        // Micro RGB aperture grille phosphor mask
        float maskInt = FamilyFxC.z;
        float subIdx = fmod(floor(px.x), 3.0);
        float3 grille = subIdx < 0.5 ? float3(1.14, 0.90, 0.90)
                      : (subIdx < 1.5 ? float3(0.90, 1.14, 0.90)
                                      : float3(0.90, 0.90, 1.14));
        float3 maskMult = lerp(float3(1.0, 1.0, 1.0), grille, maskInt * 0.65);

        // Subtle curved CRT glass reflection streak + screen vignette
        float2 c = crtScreenUv * 2.0 - 1.0;
        float vig = 1.0 - saturate(dot(c, c) * FamilyFxD.x * 0.42);
        float glassRefl = pow(saturate(1.0 - length((crtScreenUv - float2(0.28, 0.16)) * float2(1.4, 2.4))), 3.5) * 0.09 * Lighting.x;

        // Subtle phosphor flicker (0 when static/motion off)
        float flicker = 1.0;
        if (FamilyFxD.w > 0.5 && FamilyFxD.y > 0.001)
        {
            flicker = 1.0 + sin(SurfaceInfo.w * 48.0) * FamilyFxD.y * 0.18;
        }

        float3 crtCol = linCol * scanFactor * maskMult * vig * flicker + float3(0.85, 0.95, 0.90) * glassRefl;
        linCol = lerp(linCol, crtCol, crtScreenMask);
    }
    else if (familyId > 2.5 && familyId < 3.5 && FamilyFxC.x > 0.01) // Nixie Brass hex cathode mesh
    {
        // Apply subtle hexagonal anode wire silhouette inside card tube openings
        int cardCount = (int)CaptureState.y;
        float inTube = 0.0;
        [loop]
        for (int i = 0; i < cardCount; i++)
        {
            CardGpuData card = Cards[i];
            if (px.x >= card.Rect.x && px.x <= card.Rect.x + card.Rect.z &&
                px.y >= card.Rect.y && px.y <= card.Rect.y + card.Rect.w)
            {
                inTube = 1.0;
                break;
            }
        }
        if (inTube > 0.5)
        {
            float hexWire = HexCathodeMesh(px, dpi) * FamilyFxC.x;
            linCol *= (1.0 - hexWire * 0.24);
        }
    }

    // 4. Tonemap + Linear -> sRGB + Global Window Opacity
    float3 finalSrgb = LinearToSrgb(SoftTonemap(linCol));
    float finalAlpha = saturate(outAlpha * saturate(Pointer.w));

    // 5. Target Composition Mode:
    // 0 = DirectComposition Premultiplied Alpha (or transparent PNG export)
    // 1 = Opaque Studio solid canvas color
    // 2 = Opaque Studio checkerboard canvas
    // 3 = Opaque Studio composite directly over BackPrepTex (e.g., vibrant test wallpaper in Studio/CLI!)
    float compMode = CanvasBackdrop.w;
    if (compMode < 0.5)
    {
        return float4(finalSrgb * finalAlpha, finalAlpha);
    }

    float3 canvasSrgb = CanvasBackdrop.rgb;
    if (compMode > 2.5)
    {
        float3 bgLin = BackPrepTex.SampleLevel(LinearClamp, SurfacePxToPrepUv(px), 0).rgb;
        canvasSrgb = LinearToSrgb(bgLin);
    }
    else if (compMode > 1.5)
    {
        float2 cell = floor(px / max(10.0 * dpi, 6.0));
        float checker = fmod(cell.x + cell.y, 2.0);
        canvasSrgb = lerp(CanvasBackdrop.rgb * 0.86, CanvasBackdrop.rgb * 1.12, checker);
    }

    float3 composited = lerp(canvasSrgb, finalSrgb, finalAlpha);
    return float4(composited, 1.0);
}
