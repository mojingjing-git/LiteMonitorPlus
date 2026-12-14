#include "CommonMath.hlsli"
#include "CommonScene.hlsli"

Texture2D BackPrepTex : register(t0);
Texture2D BlurMidTex : register(t1);
Texture2D BlurFineTex : register(t2);
Texture2D BlurCoarseTex : register(t3);
StructuredBuffer<CardGpuData> Cards : register(t4);
SamplerState LinearClamp : register(s0);

// Ultra-low-overhead Swiss / Apple Minimalist shader:
// Zero desktop capture, optional single-lookup blur when blurRadius > 0.5,
// crisp 1px specular border, clean elevated cards, silky DirectComposition shadow.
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

    float cornerR = Geometry.x;
    float squircleExp = Geometry.z;
    float sdf = SdCornerSquircle(localP, panelHalf, cornerR, squircleExp);
    float bodyCov = CoverageFromSdf(sdf);

    float shadowRad = ShadowBloom.x;
    float shadowStr = Lighting.w;
    float dropAlpha = SoftDropShadowAlpha(
        SdCornerSquircle(localP - float2(0.0, shadowRad * 0.32), panelHalf, cornerR, squircleExp),
        shadowRad,
        shadowStr) * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        output.Color = float4(0.0, 0.0, 0.0, dropAlpha);
        return output;
    }

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb);
    bool isLight = Luminance(baseLin) > 0.42;

    float2 normUv = saturate((px - PanelRect.xy) / max(PanelRect.zw, float2(1.0, 1.0)));
    float3 col = baseLin * lerp(1.04, 0.96, normUv.y);

    // Optional ultra-light frosted backdrop blend only when backdropMode != None && blurRadius > 0.5
    if (PrepRect.w > 0.5 && OpticsB.x > 0.5)
    {
        float3 frosted = BlurFineTex.SampleLevel(LinearClamp, SurfacePxToPrepUv(px), 0).rgb;
        frosted = ApplyVibrancy(frosted, OpticsB.w);
        col = lerp(frosted, col, saturate(FamilyFxA.z));
    }

    // Elevated tonal metric cards with hairline stroke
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
        float cSdf = SdCornerSquircle(px - cCenter, cHalf, cRad, min(squircleExp, 4.2));

        if (cSdf < 4.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            // Subtle card elevation shadow on light minimal themes
            if (isLight && cSdf > 0.0)
            {
                float cardDrop = SoftDropShadowAlpha(cSdf, 3.0 * dpi, 0.08);
                col *= (1.0 - cardDrop);
            }

            col = lerp(col, panelLin, cov * (PrepRect.w > 0.5 ? 0.82 : 0.96));

            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float dDiv = abs((px.y - card.Rect.y) - card.Metrics.y);
                float divLine = saturate(1.0 - dDiv / max(0.85 * dpi, 0.65)) * cov;
                col = lerp(col, borderLin, divLine * (isLight ? 0.45 : 0.35));
            }

            float cardRim = StrokeFromSdf(cSdf + 0.5 * dpi, 0.9 * dpi);
            col = lerp(col, borderLin, cardRim * (isLight ? 0.55 : 0.45));
        }
    }

    // Crisp 1px outer hairline border + subtle top highlight
    float outlineW = max(Geometry.w, 1.0 * dpi);
    float outerStroke = StrokeFromSdf(sdf + outlineW * 0.5, outlineW);
    float topSheen = pow(saturate(1.0 - normUv.y), 2.5) * Lighting.x;
    float3 rimCol = lerp(borderLin, isLight ? float3(1.0, 1.0, 1.0) : borderLin * 1.45, topSheen * 0.55);
    col = lerp(col, rimCol, outerStroke * 0.85);

    // Subtle pointer specular highlight when hovered
    if (Pointer.z > 0.005 && Lighting.z > 0.005)
    {
        float dPtr = length(px - Pointer.xy);
        float ptrGlow = exp(-(dPtr * dPtr) / (2.0 * 75.0 * 75.0 * dpi * dpi)) * Pointer.z * Lighting.z * 0.06;
        col += (isLight ? float3(1.0, 1.0, 1.0) : borderLin) * ptrGlow;
    }

    float bodyAlpha = saturate(bodyCov * saturate(PrepRect.w > 0.5 ? 1.0 : FamilyFxA.z + outerStroke));
    float totalAlpha = saturate(bodyAlpha + dropAlpha);
    float3 finalRgb = col * (bodyAlpha / max(totalAlpha, 1e-4));

    output.Color = float4(finalRgb, totalAlpha);
    return output;
}
