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

    float c1 = Chamfer.x;
    float c2 = Chamfer.y > 0.5 ? Chamfer.y : c1 * 0.55;
    float sdf = SdAsymmetricChamferBox(localP, panelHalf, c1, c2);
    float bodyCov = CoverageFromSdf(sdf);

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb);
    float3 accentLin = SrgbToLinear(PaletteAccent.rgb);

    // Outer dark drop shadow + outer neon edge halo in DirectComposition margin
    float shadowRad = ShadowBloom.x;
    float shadowStr = Lighting.w;
    float dropAlpha = SoftDropShadowAlpha(
        SdAsymmetricChamferBox(localP - float2(0.0, shadowRad * 0.25), panelHalf, c1, c2),
        shadowRad,
        shadowStr) * (1.0 - bodyCov);

    float glowNorm = saturate(FamilyFxA.x / 50.0);
    float outerNeonHalo = exp(-max(sdf, 0.0) / max(5.5 * dpi, 2.0)) * glowNorm * 0.34 * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        float outAlpha = saturate(dropAlpha + outerNeonHalo);
        float3 outRgb = accentLin * (outerNeonHalo / max(outAlpha, 1e-4));
        output.Color = float4(outRgb, outAlpha);
        output.Emissive = float4(accentLin * outerNeonHalo * 1.15, outerNeonHalo);
        return output;
    }

    // 1. Anisotropic Brushed Gunmetal Armor Chassis
    float grain = BrushedMetalGrain(px, dpi) * FamilyFxA.w;
    float2 normUv = saturate((px - PanelRect.xy) / max(PanelRect.zw, float2(1.0, 1.0)));
    float vLight = lerp(1.12, 0.88, normUv.y);
    float3 col = baseLin * (vLight + grain * 0.22);

    // Subtle hexagonal/diagonal micro-tech circuit traces along outer chassis margin
    float circuitStr = FamilyFxB.x;
    if (circuitStr > 0.01)
    {
        float2 gp = (px - PanelRect.xy) / max(18.0 * dpi, 8.0);
        float lineX = smoothstep(0.955, 0.995, abs(frac(gp.x) * 2.0 - 1.0));
        float lineY = smoothstep(0.955, 0.995, abs(frac(gp.y) * 2.0 - 1.0));
        float grid = max(lineX, lineY) * 0.16;
        // Animated vertical scanner energy sweep
        float scanPhase = FamilyFxD.z;
        float scanDist = abs(normUv.y - scanPhase);
        float scanBand = FamilyFxD.w > 0.5 ? exp(-scanDist * scanDist * 75.0) : 0.0;
        col += borderLin * grid * circuitStr * (0.45 + 1.45 * scanBand);
        col += accentLin * scanBand * circuitStr * 0.08;
    }

    // 2. Machined Chamfered Metric Cards + Load/Alert Reactive Energy Rim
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
        float cCut = max(Chamfer.y * 0.72, 4.0 * dpi);
        float2 cp = px - cCenter;
        float cSdf = SdAsymmetricChamferBox(cp, cHalf, cCut, cCut * 0.5);

        if (cSdf < 5.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            float cardGrain = BrushedMetalGrain(px + float2(17.0 * i, 9.0 * i), dpi) * FamilyFxA.w * 0.14;
            float innerDepth = saturate(-cSdf / max(14.0 * dpi, 4.0));
            float3 cardCol = panelLin * (0.94 + 0.12 * innerDepth + cardGrain);

            // Header bar accent strip when headerPlacement == inside
            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float headerRel = px.y - card.Rect.y;
                if (headerRel >= 0.0 && headerRel <= card.Metrics.y)
                {
                    cardCol = lerp(cardCol, borderLin * 0.35 + baseLin * 0.65, 0.45);
                }
                float divDist = abs(headerRel - card.Metrics.y);
                float divLine = saturate(1.0 - divDist / max(0.9 * dpi, 0.7)) * cov;
                cardCol = lerp(cardCol, borderLin * 0.9, divLine * 0.55);
            }

            col = lerp(col, cardCol, cov * saturate(FamilyFxA.z));

            // Card border + left tactical energy bar
            float cardRim = StrokeFromSdf(cSdf + 0.5 * dpi, max(Geometry.w * 0.8, 0.9 * dpi));
            float3 rimTint = card.Metrics.w >= 1.5
                ? float3(1.0, 0.16, 0.22)
                : (card.Metrics.w >= 0.5 ? float3(1.0, 0.58, 0.10) : borderLin);
            col = lerp(col, rimTint * 1.15, cardRim * 0.72);

            // Glowing left vertical status indicator notch
            float leftEdge = abs(px.x - (card.Rect.x + 1.5 * dpi));
            float vertSpan = step(card.Rect.y + 6.0 * dpi, px.y) * step(px.y, card.Rect.y + card.Rect.w - 6.0 * dpi);
            float statusStrip = saturate(1.0 - leftEdge / max(1.3 * dpi, 1.0)) * vertSpan * cov;
            float3 stripCol = card.Metrics.w >= 1.5
                ? float3(1.15, 0.15, 0.22)
                : (card.Metrics.w >= 0.5 ? float3(1.1, 0.62, 0.12) : accentLin);
            float stripPower = 0.45 + 0.55 * saturate(card.Metrics.z);
            col += stripCol * statusStrip * stripPower * 0.95;
            emissive += stripCol * statusStrip * stripPower * (0.75 + 0.65 * glowNorm);
        }
    }

    // 3. Outer Armor Frame Outline + Corner Tactical Brackets + Emissive Neon Rim
    float outlineW = max(Geometry.w, 1.1 * dpi);
    float outerStroke = StrokeFromSdf(sdf + outlineW * 0.5, outlineW);
    float innerGroove = StrokeFromSdf(sdf + outlineW * 2.4, 0.85 * dpi);

    // Tactical corner emphasis near the 4 chamfered corners
    float2 cornerDist = abs(localP) - (panelHalf - float2(22.0, 22.0) * dpi);
    float nearCorner = smoothstep(0.0, 12.0 * dpi, max(cornerDist.x, cornerDist.y));
    float3 frameCol = lerp(borderLin, accentLin, nearCorner * 0.78);

    // Pointer specular sweep on frame
    float ptrRim = 0.0;
    if (Pointer.z > 0.005 && Lighting.z > 0.005)
    {
        float dPtr = length(px - Pointer.xy);
        ptrRim = exp(-(dPtr * dPtr) / (2.0 * 64.0 * 64.0 * dpi * dpi)) * Pointer.z * Lighting.z;
    }

    col = lerp(col, frameCol * (1.05 + 0.35 * Lighting.x + 0.45 * ptrRim), outerStroke);
    col += borderLin * innerGroove * 0.25;

    // Inner ambient neon bleed near panel rim
    float rimAmbient = exp(-max(-sdf, 0.0) / max(14.0 * dpi, 4.0)) * FamilyFxA.y;
    col += accentLin * rimAmbient * 0.32;

    // Emit bright armor edges & tactical corner brackets into HDR Bloom buffer
    float emitEdge = outerStroke * (0.45 + 0.95 * nearCorner + 0.45 * ptrRim) * (0.55 + 0.9 * glowNorm);
    emissive += frameCol * emitEdge;

    // Subtle pointer hover sheen across armor face
    col += accentLin * ptrRim * 0.05;

    float bodyAlpha = saturate(bodyCov * saturate(FamilyFxA.z + outerStroke));
    float totalAlpha = saturate(bodyAlpha + dropAlpha + outerNeonHalo);
    float3 finalRgb = (col * bodyAlpha + accentLin * outerNeonHalo) / max(totalAlpha, 1e-4);

    output.Color = float4(finalRgb, totalAlpha);
    output.Emissive = float4(emissive * bodyCov + accentLin * outerNeonHalo, totalAlpha);
    return output;
}
