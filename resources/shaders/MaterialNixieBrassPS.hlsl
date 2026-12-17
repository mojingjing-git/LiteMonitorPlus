#include "CommonMath.hlsli"
#include "CommonNoise.hlsli"
#include "CommonScene.hlsli"

Texture2D BackPrepTex : register(t0);
Texture2D BlurMidTex : register(t1);
Texture2D BlurFineTex : register(t2);
Texture2D BlurCoarseTex : register(t3);
StructuredBuffer<CardGpuData> Cards : register(t4);
SamplerState LinearClamp : register(s0);

// Machined circular brass screw rivet at corner offset
float DrawRivet(float2 px, float2 center, float radius, inout float3 col, float3 brassLin)
{
    float d = length(px - center) - radius;
    float cov = CoverageFromSdf(d);
    if (cov <= 0.001)
        return 0.0;
    float2 rel = (px - center) / max(radius, 1.0);
    float dome = sqrt(max(1.0 - dot(rel, rel), 0.0));
    float shade = 0.55 + 0.65 * saturate(dot(normalize(float3(rel, dome)), normalize(float3(-0.55, -0.65, 0.85))));
    // Screw slot line
    float slot = smoothstep(0.24, 0.08, abs(rel.x * 0.707 + rel.y * 0.707)) * step(length(rel), 0.72);
    float3 rivetCol = brassLin * shade * (1.0 - slot * 0.72);
    col = lerp(col, rivetCol, cov);
    return cov;
}

MaterialPSOut PSMain(FullscreenVSOut input)
{
    MaterialPSOut output;
    output.Color = float4(0.0, 0.0, 0.0, 0.0);
    output.Emissive = float4(0.0, 0.0, 0.0, 0.0);

    float2 px = input.Uv * SurfaceInfo.xy;
    float dpi = max(SurfaceInfo.z, 1.0);
    float2 panelCenter = PanelRect.xy + PanelRect.zw * 0.5;
    float2 panelHalf = max(PanelRect.zw * 0.5, float2(1.0, 1.0));
    float2 localP = px - panelCenter;

    float cut = clamp(Chamfer.x, 4.0 * dpi, min(panelHalf.x, panelHalf.y) * 0.35);
    float sdf = SdChamferBox(localP, panelHalf, cut);
    float bodyCov = CoverageFromSdf(sdf);

    float shadowRad = ShadowBloom.x;
    float dropAlpha = SoftDropShadowAlpha(
        SdChamferBox(localP - float2(0.0, shadowRad * 0.32), panelHalf, cut),
        shadowRad,
        Lighting.w) * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        output.Color = float4(0.0, 0.0, 0.0, dropAlpha);
        return output;
    }

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 brassLin = SrgbToLinear(PaletteBorder.rgb);
    float3 filamentLin = SrgbToLinear(PaletteAccent.rgb);

    // Subtle analog filament micro-flicker (0 when flickerStrength == 0 or motion disabled)
    float flicker = 1.0;
    if (FamilyFxD.w > 0.5 && FamilyFxD.y > 0.001)
    {
        float fNoise = sin(SurfaceInfo.w * 23.0) * 0.5 + sin(SurfaceInfo.w * 57.3) * 0.5;
        flicker = 1.0 + fNoise * FamilyFxD.y * 0.35;
    }

    // 1. Brushed Dark-Bronze / Brass Chassis with Machined Bevel
    float2 normUv = saturate((px - PanelRect.xy) / max(PanelRect.zw, float2(1.0, 1.0)));
    float grain = BrushedMetalGrain(px, dpi) * FamilyFxA.w;
    float metallicSheen = 0.86 + 0.24 * sin(normUv.x * 2.4 + normUv.y * 1.1);
    float3 col = baseLin * (metallicSheen + grain * 0.28);

    // Outer recessed brass bezel frame
    float bezelW = clamp(6.0 * dpi, 3.0, 10.0 * dpi);
    float outerBevel = saturate(1.0 - max(-sdf, 0.0) / bezelW);
    float3 brassTrim = brassLin * (0.72 + 0.42 * saturate(1.0 - normUv.y) + grain * 0.32);
    col = lerp(col, brassTrim, smoothstep(0.45, 0.92, outerBevel) * 0.65);

    // Corner machined brass rivets (if panel large enough)
    if (PanelRect.z > 120.0 * dpi && PanelRect.w > 90.0 * dpi)
    {
        float inset = max(cut * 0.85, 9.5 * dpi);
        float rRad = 2.6 * dpi;
        DrawRivet(px, PanelRect.xy + float2(inset, inset), rRad, col, brassLin * 1.15);
        DrawRivet(px, PanelRect.xy + float2(PanelRect.z - inset, inset), rRad, col, brassLin * 1.15);
        DrawRivet(px, PanelRect.xy + float2(inset, PanelRect.w - inset), rRad, col, brassLin * 1.15);
        DrawRivet(px, PanelRect.xy + float2(PanelRect.z - inset, PanelRect.w - inset), rRad, col, brassLin * 1.15);
    }

    // 2. Recessed Glass Vacuum Tube Housings per Card
    int cardCount = (int)CaptureState.y;
    float3 emissive = float3(0.0, 0.0, 0.0);
    float glowNorm = saturate(FamilyFxA.x / 50.0);
    float tubeSpec = FamilyFxB.w;

    [loop]
    for (int i = 0; i < cardCount; i++)
    {
        CardGpuData card = Cards[i];
        if (card.Rect.z <= 2.0 || card.Rect.w <= 2.0)
            continue;

        float2 cCenter = card.Rect.xy + card.Rect.zw * 0.5;
        float2 cHalf = card.Rect.zw * 0.5;
        float cRad = card.Metrics.x > 0.5 ? card.Metrics.x : Geometry.y;
        float2 cp = px - cCenter;
        float cSdf = SdRoundedBox(cp, cHalf, cRad);

        if (cSdf < 5.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            float2 cUv = saturate((px - card.Rect.xy) / max(card.Rect.zw, float2(1.0, 1.0)));

            // Deep dark glass tube interior cavity
            float cavityEdge = exp(-max(-cSdf, 0.0) / max(7.0 * dpi, 2.0));
            float3 tubeBg = panelLin * (0.72 - 0.25 * cavityEdge);

            // Warm incandescent orange/amber plasma glow centered inside tube
            float2 glowDelta = (cUv - float2(0.56, 0.58)) * float2(1.1, 1.5);
            float filamentCloud = exp(-dot(glowDelta, glowDelta) * 2.8) * (0.28 + 0.45 * saturate(card.Metrics.z + 0.35));
            float3 warmHalo = filamentLin * filamentCloud * (0.42 + 0.55 * glowNorm) * flicker;
            tubeBg += warmHalo;

            // Cylindrical glass tube reflection: a crisp thin specular streak hugging the top of
            // the tube plus a faint bottom return, sized in pixels so tall tubes never get a
            // broad hazy band across their header text.
            float dyTop = px.y - card.Rect.y;
            float dyBottom = card.Rect.y + card.Rect.w - px.y;
            float streakFade = smoothstep(0.03, 0.12, cUv.x) * smoothstep(0.97, 0.88, cUv.x);
            float cylBand = exp(-pow((dyTop - 4.5 * dpi) / max(2.0 * dpi, 1.0), 2.0)) * streakFade;
            float cylBottom = exp(-pow((dyBottom - 3.5 * dpi) / max(1.8 * dpi, 1.0), 2.0)) * streakFade * 0.35;
            float3 glassSheen = float3(1.0, 0.94, 0.86) * (cylBand * 0.30 + cylBottom * 0.10) * tubeSpec;
            tubeBg += glassSheen;

            // Header divider inside tube card if headerPlacement == inside
            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float dDiv = abs((px.y - card.Rect.y) - card.Metrics.y);
                float divLine = saturate(1.0 - dDiv / max(0.85 * dpi, 0.65)) * cov;
                tubeBg = lerp(tubeBg, brassLin * 0.72, divLine * 0.55);
            }

            col = lerp(col, tubeBg, cov);

            // Machined brass bezel collar around each tube card
            float collar = StrokeFromSdf(cSdf + 0.6 * dpi, max(Geometry.w * 0.95, 1.1 * dpi));
            col = lerp(col, brassLin * (0.95 + 0.35 * (1.0 - cUv.y)), collar * 0.85);

            // Emit warm filament glow into HDR Bloom
            emissive += warmHalo * cov * 0.85;
        }
    }

    // Vignette + crisp outer machined brass rim
    float vig = 1.0 - saturate(length((normUv - 0.5) * 1.1) * FamilyFxD.x * 0.65);
    col *= vig;

    float outlineW = max(Geometry.w, 1.35 * dpi);
    float outerRim = StrokeFromSdf(sdf + outlineW * 0.5, outlineW);
    col = lerp(col, brassLin * (1.15 + 0.35 * Lighting.x), outerRim);

    float bodyAlpha = saturate(bodyCov * saturate(FamilyFxA.z + outerRim));
    float totalAlpha = saturate(bodyAlpha + dropAlpha);
    float3 finalRgb = col * (bodyAlpha / max(totalAlpha, 1e-4));

    output.Color = float4(finalRgb, totalAlpha);
    output.Emissive = float4(emissive * bodyCov, bodyCov);
    return output;
}
