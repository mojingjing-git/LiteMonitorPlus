#include "CommonMath.hlsli"
#include "CommonNoise.hlsli"
#include "CommonScene.hlsli"

Texture2D BackPrepTex : register(t0);
Texture2D BlurMidTex : register(t1);
Texture2D BlurFineTex : register(t2);
Texture2D BlurCoarseTex : register(t3);
StructuredBuffer<CardGpuData> Cards : register(t4);
SamplerState LinearClamp : register(s0);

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

    float cut = Chamfer.x > 1.0 ? Chamfer.x : 0.0;
    float sdf = cut > 1.0
        ? SdChamferBox(localP, panelHalf, cut)
        : SdCornerSquircle(localP, panelHalf, Geometry.x, 3.6);
    float bodyCov = CoverageFromSdf(sdf);

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb); // Typically neon magenta / coral
    float3 accentLin = SrgbToLinear(PaletteAccent.rgb); // Typically electric cyan

    float shadowRad = ShadowBloom.x;
    float dropAlpha = SoftDropShadowAlpha(
        cut > 1.0
            ? SdChamferBox(localP - float2(0.0, shadowRad * 0.28), panelHalf, cut)
            : SdCornerSquircle(localP - float2(0.0, shadowRad * 0.28), panelHalf, Geometry.x, 3.6),
        shadowRad,
        Lighting.w) * (1.0 - bodyCov);

    float glowNorm = saturate(FamilyFxA.x / 50.0);
    float2 normUv = saturate((px - PanelRect.xy) / max(PanelRect.zw, float2(1.0, 1.0)));
    float3 dualRimTint = lerp(borderLin, accentLin, smoothstep(0.15, 0.85, normUv.y));
    float outerHalo = exp(-max(sdf, 0.0) / max(7.0 * dpi, 2.0)) * glowNorm * 0.42 * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        float outAlpha = saturate(dropAlpha + outerHalo);
        float3 outRgb = dualRimTint * (outerHalo / max(outAlpha, 1e-4));
        output.Color = float4(outRgb, outAlpha);
        output.Emissive = float4(dualRimTint * outerHalo * 1.25, outerHalo);
        return output;
    }

    // 1. 1980s Synthwave Twilight Sky + Horizon Glow + Perspective Laser Grid
    float horizonY = 0.62;
    float3 skyTop = baseLin * 0.65;
    float3 skyHorizon = lerp(baseLin, borderLin * 0.42 + float3(0.18, 0.03, 0.14), 0.55);
    float3 col = lerp(skyTop, skyHorizon, pow(saturate(normUv.y / horizonY), 1.4));

    // Stylized sliced sunset sun disk softly glowing behind upper-middle cards
    float2 sunPos = float2(0.5, horizonY - 0.18);
    float2 sunDelta = (normUv - sunPos) * float2(PanelRect.z / max(PanelRect.w, 1.0), 1.0);
    float sunDist = length(sunDelta);
    float sunDisc = smoothstep(0.24, 0.19, sunDist);
    float sunSlices = step(0.16, frac(normUv.y * 28.0)) + smoothstep(horizonY - 0.22, horizonY - 0.34, normUv.y);
    float3 sunColor = lerp(float3(1.0, 0.12, 0.42), float3(1.0, 0.62, 0.12), saturate((horizonY - normUv.y) * 3.4));
    col += sunColor * sunDisc * saturate(sunSlices) * 0.22;

    float3 emissive = float3(0.0, 0.0, 0.0);

    // Perspective receding neon synth grid below horizon
    float gridInt = FamilyFxB.y;
    if (normUv.y > horizonY && gridInt > 0.01)
    {
        float depth = max(normUv.y - horizonY, 0.006);
        float z = 0.28 / depth;
        float xProj = (normUv.x - 0.5) * z * 2.6;
        float zScroll = z + (FamilyFxD.w > 0.5 ? SurfaceInfo.w * FamilyFxB.z * 1.35 : 0.0);

        float2 gridCoord = float2(xProj, zScroll);
        float2 fw = max(fwidth(gridCoord), float2(0.015, 0.015));
        float2 cell = abs(frac(gridCoord - 0.5) - 0.5) / fw;
        float lineMask = 1.0 - saturate(min(cell.x, cell.y));
        float fade = smoothstep(0.0, 0.08, normUv.y - horizonY) * exp(-depth * 0.9);
        float3 gridCol = lerp(borderLin, accentLin, smoothstep(0.02, 0.36, depth));

        col += gridCol * lineMask * fade * gridInt * 0.65;
        emissive += gridCol * lineMask * fade * gridInt * 0.72;
    }

    // Horizon laser bar
    float horzLine = exp(-abs(normUv.y - horizonY) * 85.0);
    col += borderLin * horzLine * (0.28 + 0.35 * gridInt);
    emissive += borderLin * horzLine * 0.38 * gridInt;

    // 2. Dark Translucent Synth Cards with Dual-Tone Chrome Bevel
    int cardCount = (int)CaptureState.y;
    [loop]
    for (int i = 0; i < cardCount; i++)
    {
        CardGpuData card = Cards[i];
        if (card.Rect.z <= 2.0 || card.Rect.w <= 2.0)
            continue;

        float2 cCenter = card.Rect.xy + card.Rect.zw * 0.5;
        float2 cHalf = card.Rect.zw * 0.5;
        float cRad = card.Metrics.x > 0.5 ? card.Metrics.x : Geometry.y;
        float cSdf = SdRoundedBox(px - cCenter, cHalf, cRad);

        if (cSdf < 5.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            float cardT = saturate((px.y - card.Rect.y) / max(card.Rect.w, 1.0));
            float3 cardBg = lerp(panelLin * 1.12, panelLin * 0.78, cardT);
            col = lerp(col, cardBg, cov * 0.80);

            // Header divider when headerPlacement == inside
            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float dDiv = abs((px.y - card.Rect.y) - card.Metrics.y);
                float divLine = saturate(1.0 - dDiv / max(0.9 * dpi, 0.7)) * cov;
                col = lerp(col, accentLin, divLine * 0.45);
            }

            float rim = StrokeFromSdf(cSdf + 0.5 * dpi, max(Geometry.w * 0.85, 0.9 * dpi));
            float3 cardRimCol = lerp(accentLin, borderLin, cardT);
            col = lerp(col, cardRimCol * 1.15, rim * 0.65);
            emissive += cardRimCol * rim * 0.45 * (0.5 + 0.8 * glowNorm);
        }
    }

    // 3. Chrome Specular Dual-Tone Border + Vignette
    float vig = 1.0 - saturate(length((normUv - 0.5) * float2(1.15, 1.0)) * FamilyFxD.x * 0.85);
    col *= vig;

    float outlineW = max(Geometry.w, 1.25 * dpi);
    float outerStroke = StrokeFromSdf(sdf + outlineW * 0.5, outlineW);
    float chromeShine = pow(saturate(1.0 - abs(normUv.x * 0.65 + normUv.y * 0.35 - 0.32) * 3.0), 3.0) * Lighting.x;
    float3 borderFinal = dualRimTint * (1.1 + 0.55 * chromeShine) + float3(0.45, 0.45, 0.5) * chromeShine * 0.4;
    col = lerp(col, borderFinal, outerStroke);
    emissive += dualRimTint * outerStroke * (0.65 + 0.95 * glowNorm);

    float bodyAlpha = saturate(bodyCov * saturate(FamilyFxA.z + outerStroke));
    float totalAlpha = saturate(bodyAlpha + dropAlpha + outerHalo);
    float3 finalRgb = (col * bodyAlpha + dualRimTint * outerHalo) / max(totalAlpha, 1e-4);

    output.Color = float4(finalRgb, totalAlpha);
    output.Emissive = float4(emissive * bodyCov + dualRimTint * outerHalo, totalAlpha);
    return output;
}
