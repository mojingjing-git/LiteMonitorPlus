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

    float cornerR = max(Geometry.x, 10.0 * dpi);
    float sdf = SdCornerSquircle(localP, panelHalf, cornerR, 3.8);
    float bodyCov = CoverageFromSdf(sdf);

    float shadowRad = ShadowBloom.x;
    float dropAlpha = SoftDropShadowAlpha(
        SdCornerSquircle(localP - float2(0.0, shadowRad * 0.30), panelHalf, cornerR, 3.8),
        shadowRad,
        Lighting.w) * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        output.Color = float4(0.0, 0.0, 0.0, dropAlpha);
        return output;
    }

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb);
    float3 phosphorLin = SrgbToLinear(PaletteAccent.rgb);

    // 1. Curved Matte-Plastic CRT Housing Bezel + Recessed Glass Tube Cavity
    float bezelThickness = clamp(6.0 * dpi, 3.0, 9.0 * dpi);
    float2 screenHalf = max(panelHalf - bezelThickness, float2(4.0, 4.0));
    float screenR = max(cornerR - bezelThickness * 0.65, 4.0 * dpi);
    float screenSdf = SdCornerSquircle(localP, screenHalf, screenR, 3.4);
    float screenCov = CoverageFromSdf(screenSdf);

    float2 normUv = saturate((px - PanelRect.xy) / max(PanelRect.zw, float2(1.0, 1.0)));

    // Outer dark retro monitor housing with subtle plastic texture & bevel
    float housingGrain = (Hash21(floor(px)) - 0.5) * 0.02;
    float3 bezelCol = lerp(baseLin * 0.65 + float3(0.025, 0.028, 0.026), baseLin * 0.35 + float3(0.012, 0.014, 0.013), normUv.y) + housingGrain;
    float innerBevelSlope = saturate(1.0 - max(screenSdf, 0.0) / max(bezelThickness, 1.0));
    bezelCol += float3(0.04, 0.045, 0.042) * pow(innerBevelSlope, 2.0) * (normUv.y > 0.5 ? 1.0 : 0.35);

    // Inner recessed phosphor CRT glass screen
    float2 screenUv = saturate((localP + screenHalf) / max(screenHalf * 2.0, float2(1.0, 1.0)));
    float2 centered = (screenUv - 0.5) * 2.0;
    float radial = dot(centered, centered);
    float glowNorm = saturate(FamilyFxA.x / 50.0);

    // Subtle phosphor ambient screen bounce (stronger near center like a lit CRT tube)
    float tubeLit = exp(-radial * 0.68);
    float3 screenCol = baseLin * (0.55 + 0.55 * tubeLit) + phosphorLin * (0.045 + 0.065 * glowNorm) * tubeLit;

    // 2. Subtle Phosphor-Framed Terminal Cards
    int cardCount = (int)CaptureState.y;
    float3 emissive = float3(0.0, 0.0, 0.0);

    [loop]
    for (int i = 0; i < cardCount; i++)
    {
        CardGpuData card = Cards[i];
        if (card.Rect.z <= 2.0 || card.Rect.w <= 2.0)
            continue;

        float2 cCenter = card.Rect.xy + card.Rect.zw * 0.5;
        float2 cHalf = card.Rect.zw * 0.5;
        float cRad = card.Metrics.x > 0.5 ? card.Metrics.x : 4.0 * dpi;
        float cSdf = SdRoundedBox(px - cCenter, cHalf, cRad);

        if (cSdf < 4.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            screenCol = lerp(screenCol, panelLin * 0.92 + phosphorLin * 0.025, cov * 0.72);

            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float dDiv = abs((px.y - card.Rect.y) - card.Metrics.y);
                float divLine = saturate(1.0 - dDiv / max(0.85 * dpi, 0.65)) * cov;
                screenCol = lerp(screenCol, borderLin * 0.85, divLine * 0.65);
            }

            float rim = StrokeFromSdf(cSdf + 0.5 * dpi, max(Geometry.w * 0.65, 0.85 * dpi));
            screenCol = lerp(screenCol, borderLin * 1.1, rim * 0.62);
            emissive += phosphorLin * rim * 0.35 * (0.4 + 0.8 * glowNorm);
        }
    }

    // Inner recessed tube shadow lip around glass cavity
    float tubeShadow = exp(-max(-screenSdf, 0.0) / max(8.0 * dpi, 2.0));
    screenCol *= (1.0 - tubeShadow * 0.42);

    float3 col = lerp(bezelCol, screenCol, screenCov);

    // Outer casing rim highlight
    float outerRim = StrokeFromSdf(sdf + 0.85 * dpi, max(Geometry.w * 0.75, 1.0 * dpi));
    col += (borderLin * 0.35 + float3(0.08, 0.09, 0.085)) * outerRim * Lighting.x;

    // Subtle phosphor edge emission along recessed screen rim
    float screenLip = StrokeFromSdf(screenSdf + 0.5 * dpi, 1.0 * dpi);
    emissive += phosphorLin * screenLip * 0.25 * glowNorm;

    float bodyAlpha = saturate(bodyCov * saturate(FamilyFxA.z + outerRim));
    float totalAlpha = saturate(bodyAlpha + dropAlpha);
    float3 finalRgb = col * (bodyAlpha / max(totalAlpha, 1e-4));

    output.Color = float4(finalRgb, totalAlpha);
    output.Emissive = float4(emissive * screenCov, screenCov);
    return output;
}
