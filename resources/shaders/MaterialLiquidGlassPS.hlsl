#include "CommonMath.hlsli"
#include "CommonNoise.hlsli"
#include "CommonScene.hlsli"

Texture2D BackPrepTex : register(t0);
Texture2D BlurMidTex : register(t1);
Texture2D BlurFineTex : register(t2);
Texture2D BlurCoarseTex : register(t3);
StructuredBuffer<CardGpuData> Cards : register(t4);
SamplerState LinearClamp : register(s0);

// Continuously blend across the 4 Dual Kawase pyramid levels so slider adjustments never pop.
float3 SampleBlurredBackdrop(float2 prepUv, float blurLevel)
{
    float level = clamp(blurLevel, 0.0, 3.0);
    float3 result;
    if (level < 0.001)
    {
        result = BackPrepTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
    }
    else if (level < 1.0)
    {
        float3 c0 = BackPrepTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        float3 c1 = BlurMidTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        result = lerp(c0, c1, level);
    }
    else if (level < 2.0)
    {
        float3 c1 = BlurMidTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        float3 c2 = BlurFineTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        result = lerp(c1, c2, level - 1.0);
    }
    else
    {
        float3 c2 = BlurFineTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        float3 c3 = BlurCoarseTex.SampleLevel(LinearClamp, prepUv, 0).rgb;
        result = lerp(c2, c3, level - 2.0);
    }
    return result;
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

    float cornerR = Geometry.x;
    float squircleExp = Geometry.z;
    float sdf = SdCornerSquircle(localP, panelHalf, cornerR, squircleExp);
    float bodyCov = CoverageFromSdf(sdf);

    // Soft two-tier DirectComposition drop shadow outside the Squircle
    float shadowRad = ShadowBloom.x;
    float shadowStr = Lighting.w;
    float2 shadowP = localP - float2(0.0, shadowRad * 0.34);
    float shadowSdf = SdCornerSquircle(shadowP, panelHalf, cornerR, squircleExp);
    float contactSdf = SdCornerSquircle(localP - float2(0.0, 2.0 * dpi), panelHalf, cornerR, squircleExp);
    float ambientShadow = SoftDropShadowAlpha(shadowSdf, shadowRad, shadowStr);
    float contactShadow = SoftDropShadowAlpha(contactSdf, max(shadowRad * 0.35, 3.0 * dpi), shadowStr * 0.45);
    float outerShadowAlpha = saturate(max(ambientShadow, contactShadow)) * (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        // Pure shadow region (black shadow, linear RGB = 0, alpha = outerShadowAlpha)
        output.Color = float4(0.0, 0.0, 0.0, outerShadowAlpha);
        return output;
    }

    // 1. 3D Convex Liquid Meniscus Height Field & Exact Unit Gradient
    float2 grad = GradCornerSquircle(localP, panelHalf, cornerR, squircleExp);
    float inDist = max(-sdf, 0.0);
    float minHalf = min(panelHalf.x, panelHalf.y);
    float bevelW = clamp(max(OpticsA.x, 1.0 * dpi) * 5.2, 6.0 * dpi, minHalf * 0.44);
    float tBevel = saturate(inDist / max(bevelW, 1.0));

    // Elliptical convex glass meniscus slope (highest curvature at rim, smooth blend into center)
    float h = sqrt(max(1.0 - (1.0 - tBevel) * (1.0 - tBevel), 0.004));
    float rimSlope = (1.0 - tBevel) / max(h, 0.22);
    float edgeFactor = pow(1.0 - tBevel, 1.45);

    // Subtle whole-surface optical dome controlled by (1 - clearCenterRatio)
    float2 normPos = localP / max(panelHalf, float2(1.0, 1.0));
    float domeWeight = (1.0 - saturate(OpticsB.z)) * 0.22;
    float2 domeSlope = normPos * domeWeight;

    float refractStrength = OpticsA.z;
    float2 normalXY = grad * (rimSlope * refractStrength * 0.165) + domeSlope * (refractStrength * 0.08);
    float3 N = normalize(float3(normalXY, 1.0));
    float3 V = float3(0.0, 0.0, -1.0);

    // 2. Physical Snell's Law Refraction + Edge-Concentrated R/G/B Chromatic Dispersion
    float ior = clamp(OpticsA.y, 1.02, 2.2);
    float dispAmt = OpticsA.w * 0.125 * edgeFactor;
    float etaR = 1.0 / max(1.01, ior - dispAmt);
    float etaG = 1.0 / ior;
    float etaB = 1.0 / (ior + dispAmt);

    float3 refrR = refract(V, N, etaR);
    float3 refrG = refract(V, N, etaG);
    float3 refrB = refract(V, N, etaB);

    float lensDepthPx = (16.0 + OpticsA.x * 4.4) * dpi * (0.48 + 0.52 * saturate(refractStrength / 3.0));
    float2 offR = (refrR.xy / max(-refrR.z, 0.25)) * lensDepthPx;
    float2 offG = (refrG.xy / max(-refrG.z, 0.25)) * lensDepthPx;
    float2 offB = (refrB.xy / max(-refrB.z, 0.25)) * lensDepthPx;

    // 3. Nested Card Optical Relief (recessed/elevated capsules with micro-bevel refraction)
    int cardCount = (int)CaptureState.y;
    float cardInteriorMask = 0.0;
    float cardRimHighlight = 0.0;
    float cardHeaderLine = 0.0;
    float cardAlertBoost = 0.0;
    float2 cardRefractKick = float2(0.0, 0.0);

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
        float cSdf = SdCornerSquircle(cp, cHalf, cRad, min(squircleExp, 4.4));
        if (cSdf < 6.0 * dpi)
        {
            float cov = CoverageFromSdf(cSdf);
            cardInteriorMask = max(cardInteriorMask, cov);

            // Micro-refraction rim along card border
            float rimDist = max(-cSdf, 0.0);
            float microBevel = saturate(1.0 - rimDist / max(4.5 * dpi, 2.0)) * cov;
            if (microBevel > 0.001)
            {
                float2 cg = GradCornerSquircle(cp, cHalf, cRad, min(squircleExp, 4.4));
                cardRefractKick += cg * microBevel * 2.2 * dpi;
                float2 lightDirC = ResolveLightDir(px, panelCenter, panelHalf);
                float rimSpec = saturate(dot(-cg, lightDirC)) * 0.8 + 0.2;
                cardRimHighlight = max(cardRimHighlight, StrokeFromSdf(cSdf + 0.6 * dpi, 1.0 * dpi) * rimSpec);
            }

            // Clean hairline divider inside card when headerPlacement == inside
            if (Chamfer.w > 0.5 && card.Metrics.y > 4.0)
            {
                float divY = card.Rect.y + card.Metrics.y;
                float insetX = 10.0 * dpi;
                if (px.x > card.Rect.x + insetX && px.x < card.Rect.x + card.Rect.z - insetX)
                {
                    float lineDist = abs(px.y - divY);
                    cardHeaderLine = max(cardHeaderLine, saturate(1.0 - lineDist / max(0.85 * dpi, 0.65)) * cov);
                }
            }

            if (card.Metrics.w >= 1.5)
            {
                cardAlertBoost = max(cardAlertBoost, cov * 0.28);
            }
        }
    }

    // 4. Sample Continuous Dual Kawase Pyramid + Sharp Refracted Rim
    float2 uvR = SurfacePxToPrepUv(px + offR + cardRefractKick);
    float2 uvG = SurfacePxToPrepUv(px + offG + cardRefractKick);
    float2 uvB = SurfacePxToPrepUv(px + offB + cardRefractKick);

    float blurNorm = saturate(OpticsB.x / (24.0 * dpi)) * 3.0;
    float fog = saturate(OpticsB.y);
    float clearCenter = saturate(OpticsB.z);
    // Apple Liquid Glass signature: curved outer rim stays glossier/sharper while interior diffuses softly
    float effectiveBlur = blurNorm * lerp(0.28, 1.0, smoothstep(0.0, 0.72, tBevel)) * lerp(1.0, 0.35, clearCenter * tBevel);

    float3 refrSample;
    if (PrepRect.w > 0.5)
    {
        if (dispAmt > 0.002)
        {
            refrSample.r = SampleBlurredBackdrop(uvR, effectiveBlur).r;
            refrSample.g = SampleBlurredBackdrop(uvG, effectiveBlur).g;
            refrSample.b = SampleBlurredBackdrop(uvB, effectiveBlur).b;
        }
        else
        {
            refrSample = SampleBlurredBackdrop(uvG, effectiveBlur);
        }

        // Extra creamy frosted diffusion blend when fogStrength is high
        float3 deepFrost = SampleBlurredBackdrop(uvG, min(blurNorm + 0.65, 3.0));
        refrSample = lerp(refrSample, deepFrost, fog * (0.45 + 0.35 * tBevel));
    }
    else
    {
        float3 baseLinFallback = SrgbToLinear(PaletteBase.rgb);
        float3 accentLinFallback = SrgbToLinear(PaletteAccent.rgb);
        float3 borderLinFallback = SrgbToLinear(PaletteBorder.rgb);
        refrSample = ProceduralAuroraBackdrop(input.Uv, SurfaceInfo.w, baseLinFallback, accentLinFallback, borderLinFallback);
    }

    // 5. Optical Vibrancy + Adaptive Background Luminance Scrim (WCAG contrast protection!)
    float3 glassCol = ApplyVibrancy(refrSample, OpticsB.w);

    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 panelLin = SrgbToLinear(PalettePanel.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb);
    float3 accentLin = SrgbToLinear(PaletteAccent.rgb);

    float localLuma = PrepRect.w > 0.5
        ? Luminance(BlurCoarseTex.SampleLevel(LinearClamp, SurfacePxToPrepUv(px), 0).rgb)
        : Luminance(glassCol);

    bool isLightGlass = Luminance(baseLin) > 0.42;
    float tintAmt = saturate(OpticsC.y);
    float surfOp = saturate(OpticsC.x);
    float adaptStr = saturate(OpticsC.z);
    float lightEnv = (!isLightGlass && PrepRect.w > 0.5)
        ? smoothstep(0.44, 0.72, localLuma) * adaptStr
        : 0.0;

    if (isLightGlass)
    {
        // Porcelain / Daylight Glass: milky bright frost, subtly lifted over dark wallpapers
        float darkAdapt = smoothstep(0.38, 0.05, localLuma) * adaptStr * 0.42;
        glassCol = lerp(glassCol, baseLin, saturate(surfOp + tintAmt * 0.45 + darkAdapt));
        glassCol = lerp(glassCol, panelLin, cardInteriorMask * saturate(PalettePanel.a * 0.52 + 0.14));
    }
    else
    {
        // Unified Adaptive Apple Liquid Glass:
        // - Over dark/colorful backdrops (lightEnv ≈ 0): crystal-clear refractive glass with subtle depth tint
        // - Over bright/white windows (lightEnv → 1): smoothly shifts into Daylight Crystal Glass
        //   (luminous crystal mist + elevated pearl capsules) instead of turning into a muddy gray box
        float darkBaseWeight = saturate(surfOp * 0.65 + tintAmt * 0.34) * (1.0 - lightEnv * 0.85);
        glassCol = lerp(glassCol, baseLin, darkBaseWeight);

        float3 daylightTint = float3(0.94, 0.96, 0.99);
        glassCol = lerp(glassCol, daylightTint, lightEnv * 0.24);

        float darkCardFill = saturate(PalettePanel.a * 0.42 + 0.10) * (1.0 - lightEnv);
        glassCol = lerp(glassCol, panelLin, cardInteriorMask * darkCardFill);

        float3 daylightCard = float3(0.985, 0.992, 1.0);
        glassCol = lerp(glassCol, daylightCard, cardInteriorMask * lightEnv * 0.34);
    }

    // Gentle vertical ambient gradient across glass face (studio overhead light falloff)
    float dayBlend = isLightGlass ? 1.0 : lightEnv;
    float vGrad = saturate(1.0 - (px.y - PanelRect.y) / max(PanelRect.w, 1.0));
    glassCol += lerp(borderLin * 0.045, float3(0.05, 0.055, 0.06), dayBlend) * pow(vGrad, 1.8);

    // 6. Schlick Fresnel + Crisp Apple Dual-Lobe Specular Rim + Inner Caustics + Cursor Light
    float2 lightDir = ResolveLightDir(px, panelCenter, panelHalf);
    float ndotL = dot(grad, lightDir);
    float primaryLobe = pow(saturate(-ndotL * 0.86 + 0.14), 2.1);
    float counterLobe = pow(saturate(ndotL * 0.90 + 0.10), 2.6);

    float fresnel = 0.03 + 0.97 * pow(1.0 - saturate(N.z), 4.0);
    float rimWidth = clamp(Geometry.w, 0.75 * dpi, 1.8 * dpi);
    float outerRimStroke = StrokeFromSdf(sdf + 0.65 * dpi, rimWidth);
    float innerRimBand = exp(-inDist / max(2.2 * dpi, 1.2)) * bodyCov;
    float causticBand = exp(-pow((inDist - bevelW * 0.38) / max(bevelW * 0.24, 1.8), 2.0)) * bodyCov;

    float3 specColor = lerp(float3(1.0, 1.0, 1.0), borderLin, 0.28);
    float hi = Lighting.x;
    float chi = Lighting.y;
    float caust = OpticsC.w;

    float3 rimLight = specColor * outerRimStroke * (0.14 + 0.92 * primaryLobe * hi + 0.44 * counterLobe * chi);
    float3 fresnelGlow = specColor * fresnel * innerRimBand * (0.12 + 0.46 * primaryLobe * hi + 0.20 * counterLobe * chi);
    float3 causticGlow = lerp(specColor, accentLin, 0.26) * causticBand * caust * (0.16 + 0.52 * counterLobe);

    // Subtle pointer radial highlight on hover
    float ptrGlow = 0.0;
    if (Pointer.z > 0.005 && Lighting.z > 0.005)
    {
        float distPtr = length(px - Pointer.xy);
        float ptrRad = max(min(PanelRect.z, PanelRect.w) * 0.55, 48.0 * dpi);
        ptrGlow = exp(-(distPtr * distPtr) / (2.0 * ptrRad * ptrRad * 0.32)) * Pointer.z * Lighting.z * 0.14;
    }

    glassCol += rimLight + fresnelGlow + causticGlow + specColor * ptrGlow;

    // Nested card hairline rim & header separator
    float3 cardEdgeCol = lerp(borderLin, float3(1.0, 1.0, 1.0), dayBlend);
    glassCol += cardEdgeCol * cardRimHighlight * lerp(0.28, 0.46, dayBlend) * hi;
    float3 dividerCol = lerp(borderLin * 0.78, float3(0.12, 0.16, 0.24), dayBlend);
    glassCol = lerp(glassCol, dividerCol, cardHeaderLine * lerp(0.20, 0.14, dayBlend));
    if (cardAlertBoost > 0.001)
    {
        glassCol += float3(0.95, 0.18, 0.20) * cardAlertBoost * 0.18;
    }

    // Subtle dark hairline outer contrast stroke for bright windows so glass edge never vanishes
    float outerContrastRim = StrokeFromSdf(sdf - 0.45 * dpi, 0.85 * dpi) * lerp(0.14, 0.22, dayBlend);
    glassCol *= (1.0 - outerContrastRim);

    // Output Linear color + full glass body coverage, seamlessly blended with outer shadow
    float finalAlpha = saturate(bodyCov + outerShadowAlpha);
    float3 finalLin = glassCol * (bodyCov / max(finalAlpha, 1e-4));

    output.Color = float4(finalLin, finalAlpha);

    // Optional subtle bloom emissive only when user explicitly enables bloomIntensity on glass
    if (ShadowBloom.y > 0.01)
    {
        output.Emissive = float4((rimLight + causticGlow * 0.6) * bodyCov, bodyCov);
    }

    return output;
}
