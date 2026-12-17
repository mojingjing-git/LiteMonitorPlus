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
    float squircleExp = Geometry.z;
    int cardCount = (int)CaptureState.y;

    float shadowRad = ShadowBloom.x;
    float shadowStr = Lighting.w;

    // 0. Glass body selection.
    // Panel layout: one glass slab spans the panel and hosts nested capsules.
    // Floating layout: the panel itself is invisible; every group card is an independent
    // floating glass lens and the gaps between cards show the untouched backdrop.
    bool floatingLayout = GlassParams.x > 0.5 && cardCount > 0;
    float2 bodyCenter = panelCenter;
    float2 bodyHalf = panelHalf;
    float bodyR = Geometry.x;
    float bodyHeaderH = 0.0;
    float bodyAlert = 0.0;
    float outerShadowAlpha = 0.0;

    float sdf = 1e9;
    if (floatingLayout)
    {
        float bestSdf = 1e9;
        float unionShadow = 0.0;
        bool hasShadow = shadowRad > 0.25 && shadowStr > 0.001;
        float shadowCull = max(shadowRad * 2.2, 6.0 * dpi) + abs(shadowRad * 0.34) + 2.0 * dpi;
        [loop]
        for (int fi = 0; fi < cardCount; fi++)
        {
            CardGpuData fc = Cards[fi];
            if (fc.Rect.z <= 2.0 || fc.Rect.w <= 2.0)
                continue;

            float2 fCenter = fc.Rect.xy + fc.Rect.zw * 0.5;
            float2 fHalf = fc.Rect.zw * 0.5;
            float fRad = fc.Metrics.x > 0.5 ? fc.Metrics.x : Geometry.y;
            float2 fp = px - fCenter;
            float2 boxD = abs(fp) - fHalf;
            float boxOuter = max(boxD.x, boxD.y);

            bool mayBeClosest = boxOuter < bestSdf + 1.0;
            bool mayCastShadow = hasShadow && boxOuter < shadowCull;
            if (!mayBeClosest && !mayCastShadow)
                continue;

            if (mayBeClosest)
            {
                float fSdf = SdCornerSquircle(fp, fHalf, fRad, squircleExp);
                if (fSdf < bestSdf)
                {
                    bestSdf = fSdf;
                    bodyCenter = fCenter;
                    bodyHalf = max(fHalf, float2(1.0, 1.0));
                    bodyR = fRad;
                    bodyHeaderH = fc.Metrics.y;
                    bodyAlert = fc.Metrics.w;
                }
            }

            if (mayCastShadow)
            {
                // Every capsule casts its own soft ambient + contact shadow onto the backdrop.
                float fAmbient = SoftDropShadowAlpha(SdCornerSquircle(fp - float2(0.0, shadowRad * 0.34), fHalf, fRad, squircleExp), shadowRad, shadowStr);
                float fContact = SoftDropShadowAlpha(SdCornerSquircle(fp - float2(0.0, 1.5 * dpi), fHalf, fRad, squircleExp), max(shadowRad * 0.30, 2.5 * dpi), shadowStr * 0.40);
                unionShadow = max(unionShadow, max(fAmbient, fContact));
            }
        }
        sdf = bestSdf;
        outerShadowAlpha = saturate(unionShadow);
    }

    float2 localP = px - bodyCenter;
    float cornerR = bodyR;
    if (!floatingLayout)
    {
        sdf = SdCornerSquircle(localP, bodyHalf, cornerR, squircleExp);
    }
    float bodyCov = CoverageFromSdf(sdf);

    if (!floatingLayout)
    {
        // Soft two-tier DirectComposition drop shadow outside the panel Squircle
        float2 shadowP = localP - float2(0.0, shadowRad * 0.34);
        float shadowSdf = SdCornerSquircle(shadowP, bodyHalf, cornerR, squircleExp);
        float contactSdf = SdCornerSquircle(localP - float2(0.0, 2.0 * dpi), bodyHalf, cornerR, squircleExp);
        float ambientShadow = SoftDropShadowAlpha(shadowSdf, shadowRad, shadowStr);
        float contactShadow = SoftDropShadowAlpha(contactSdf, max(shadowRad * 0.35, 3.0 * dpi), shadowStr * 0.45);
        outerShadowAlpha = saturate(max(ambientShadow, contactShadow));
    }
    outerShadowAlpha *= (1.0 - bodyCov);

    if (bodyCov <= 0.0005)
    {
        // Pure shadow region (black shadow, linear RGB = 0, alpha = outerShadowAlpha)
        output.Color = float4(0.0, 0.0, 0.0, outerShadowAlpha);
        return output;
    }

    float4 bodyRect = float4(bodyCenter - bodyHalf, bodyHalf * 2.0);

    // 1. 3D Convex Liquid Meniscus Height Field & Exact Unit Gradient
    // The optical field widens the corner radius to the bevel width, so wide bevels never
    // show 45-degree miter seams at the corners while the silhouette keeps its own radius.
    float minHalf = min(bodyHalf.x, bodyHalf.y);
    float bevelW = clamp(max(OpticsA.x, 1.0 * dpi) * 5.2, 6.0 * dpi, minHalf * 0.44);
    float sdfOptical = SdGlassOptical(localP, bodyHalf, cornerR, bevelW);
    float2 grad = GradGlassOptical(localP, bodyHalf, cornerR, bevelW);
    float inDist = max(-sdfOptical, 0.0);
    float tBevel = saturate(inDist / max(bevelW, 1.0));

    // Elliptical convex glass meniscus slope (highest curvature at rim, smooth blend into center)
    float h = sqrt(max(1.0 - (1.0 - tBevel) * (1.0 - tBevel), 0.004));
    float rimSlope = (1.0 - tBevel) / max(h, 0.22);
    float edgeFactor = pow(1.0 - tBevel, 1.45);

    // Whole-surface optical dome controlled by (1 - clearCenterRatio): a gentle magnifier
    float2 normPos = localP / max(bodyHalf, float2(1.0, 1.0));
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
    // Keep the displaced lookup inside the overscanned backdrop so strong lenses never smear clamped edges.
    float maxShift = max(PrepRect.z, 8.0 * dpi) * 0.92 + minHalf * 0.35;
    float2 offR = clamp((refrR.xy / max(-refrR.z, 0.25)) * lensDepthPx, -maxShift, maxShift);
    float2 offG = clamp((refrG.xy / max(-refrG.z, 0.25)) * lensDepthPx, -maxShift, maxShift);
    float2 offB = clamp((refrB.xy / max(-refrB.z, 0.25)) * lensDepthPx, -maxShift, maxShift);

    // 3. Card relief.
    // Panel layout: nested capsules get micro-bevel refraction, inner depth and contact shadow.
    // Floating layout: the active card is the glass body itself; only its header hairline applies.
    float cardInteriorMask = 0.0;
    float cardRimHighlight = 0.0;
    float cardHeaderLine = 0.0;
    float cardAlertBoost = 0.0;
    float cardInnerGlow = 0.0;
    float cardInnerShade = 0.0;
    float cardDropShadow = 0.0;
    float2 cardRefractKick = float2(0.0, 0.0);
    float2 cardLightDir = ResolveLightDir(px, panelCenter, panelHalf);

    if (floatingLayout)
    {
        if (Chamfer.w > 0.5 && bodyHeaderH > 4.0)
        {
            float divY = bodyRect.y + bodyHeaderH;
            float insetX = max(10.0 * dpi, cornerR * 0.55);
            if (px.x > bodyRect.x + insetX && px.x < bodyRect.x + bodyRect.z - insetX)
            {
                cardHeaderLine = saturate(1.0 - abs(px.y - divY) / max(0.85 * dpi, 0.65)) * bodyCov;
            }
        }
        if (bodyAlert >= 1.5)
        {
            cardAlertBoost = bodyCov * 0.28;
        }
    }
    else
    {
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
                float2 cg = GradCornerSquircle(cp, cHalf, cRad, min(squircleExp, 4.4));
                float cardFacing = dot(-cg, cardLightDir);
                float microBevel = saturate(1.0 - rimDist / max(4.5 * dpi, 2.0)) * cov;
                if (microBevel > 0.001)
                {
                    cardRefractKick += cg * microBevel * 2.2 * dpi;
                    float rimSpec = saturate(cardFacing) * 0.8 + 0.2;
                    cardRimHighlight = max(cardRimHighlight, StrokeFromSdf(cSdf + 0.6 * dpi, 1.0 * dpi) * rimSpec);
                }

                // Nested glass capsule depth: light-facing inner edge glows, far inner edge sinks,
                // and a soft contact shadow settles just below the capsule.
                cardInnerGlow = max(cardInnerGlow, exp(-rimDist / max(3.0 * dpi, 1.0)) * cov * saturate(cardFacing));
                cardInnerShade = max(cardInnerShade, exp(-rimDist / max(4.5 * dpi, 1.0)) * cov * saturate(-cardFacing));
                float shadowSdfCard = SdCornerSquircle(cp - float2(0.0, 1.6 * dpi), cHalf, cRad, min(squircleExp, 4.4));
                float contact = exp(-max(shadowSdfCard, 0.0) / max(2.6 * dpi, 1.0)) * saturate(1.0 - shadowSdfCard / max(6.0 * dpi, 1.0));
                cardDropShadow = max(cardDropShadow, contact * (1.0 - cov));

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
    }

    // 4. Sample Continuous Dual Kawase Pyramid + Sharp Refracted Rim
    float2 uvR = SurfacePxToPrepUv(px + offR + cardRefractKick);
    float2 uvG = SurfacePxToPrepUv(px + offG + cardRefractKick);
    float2 uvB = SurfacePxToPrepUv(px + offB + cardRefractKick);

    float blurNorm = saturate(OpticsB.x / (24.0 * dpi)) * 3.0;
    float fog = saturate(OpticsB.y);
    float clearCenter = saturate(OpticsB.z);
    // Apple Liquid Glass signature: the curved rim stays nearly sharp so the lensed backdrop
    // reads clearly, while the interior diffuses softly.
    float effectiveBlur = blurNorm * lerp(0.10, 1.0, smoothstep(0.0, 0.80, tBevel)) * lerp(1.0, 0.35, clearCenter * tBevel);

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

        // Extra creamy frosted diffusion blend when fogStrength is high (kept off the lensed rim)
        float3 deepFrost = SampleBlurredBackdrop(uvG, min(blurNorm + 0.65, 3.0));
        refrSample = lerp(refrSample, deepFrost, fog * (0.25 + 0.55 * tBevel));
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
    bool adaptiveBackdrop = !isLightGlass && PrepRect.w > 0.5;
    float daylight = adaptiveBackdrop ? GlassDaylightAmount(localLuma, adaptStr) : 0.0;
    float daylightSwitch = adaptiveBackdrop ? GlassDaylightAmount(localLuma, 1.0) : 0.0;

    // GlassParams.z carries (1 + foreground primary luminance); 0 means unknown foreground.
    float lightText = GlassParams.z > 0.5 ? smoothstep(0.30, 0.60, saturate(GlassParams.z - 1.0)) : 0.0;
    // Floating capsules are themselves the content surface, so the content-capsule weighting
    // applies to the whole body.
    float contentMask = floatingLayout ? 1.0 : cardInteriorMask;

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
        // - Over dark/colorful backdrops (daylight ≈ 0): crystal-clear refractive glass with subtle depth tint
        // - Over bright/white windows (past the shared daylight switch): shifts into Daylight Crystal
        //   Glass while the post pass flips typography to dark ink
        // - Over mid-bright regions below the switch: light typography keeps a smoked legibility scrim
        // Stained-glass tint: a hue filter derived from the base color shifts transmitted light
        // without flattening it, so tinted glass keeps the backdrop's luminance structure.
        float baseMax = max(max(baseLin.r, baseLin.g), max(baseLin.b, 1e-4));
        float3 tintFilter = lerp(float3(1.0, 1.0, 1.0), baseLin / baseMax, 0.85);
        glassCol = lerp(glassCol, glassCol * tintFilter, tintAmt * 0.70);

        float darkBaseWeight = saturate(surfOp * 0.65 + tintAmt * 0.20) * (1.0 - daylight * 0.85);
        glassCol = lerp(glassCol, baseLin, darkBaseWeight);

        float3 daylightTint = float3(0.94, 0.96, 0.99);
        glassCol = lerp(glassCol, daylightTint, daylight * 0.24);

        // Panel layout fills nested capsules; floating capsules apply groupBackground as body tint.
        float cardFillMask = floatingLayout ? bodyCov : cardInteriorMask;
        float darkCardFill = saturate(PalettePanel.a * 0.42 + 0.10) * (1.0 - daylight);
        glassCol = lerp(glassCol, panelLin, cardFillMask * darkCardFill);

        float3 daylightCard = float3(0.985, 0.992, 1.0);
        glassCol = lerp(glassCol, daylightCard, cardFillMask * daylight * 0.34);

        // Adaptive legibility scrim: light typography that has not flipped to dark ink gets a
        // soft-knee luminance ceiling, strongest inside content capsules.
        if (lightText > 0.001 && adaptStr > 0.001)
        {
            float lum = Luminance(glassCol);
            float cap = lerp(0.30, 0.15, adaptStr);
            if (lum > cap)
            {
                float target = cap + (lum - cap) * 0.30;
                // The lensed rim keeps more of its brightness so refraction stays readable.
                float rimRelief = floatingLayout ? lerp(0.80, 1.0, tBevel) : 1.0;
                float scrimWeight = lightText * adaptStr * (1.0 - daylightSwitch) * lerp(0.60, 1.0, contentMask) * rimRelief;
                glassCol *= lerp(1.0, target / max(lum, 1e-4), scrimWeight);
            }
        }
    }

    // Gentle vertical ambient gradient across glass face (studio overhead light falloff)
    float dayBlend = isLightGlass ? 1.0 : daylight;
    float vGrad = saturate(1.0 - (px.y - bodyRect.y) / max(bodyRect.w, 1.0));
    // Short floating capsules would compress the overhead falloff into a milky top band.
    float ambientGradGain = floatingLayout ? 0.4 : 1.0;
    glassCol += lerp(borderLin * 0.045, float3(0.05, 0.055, 0.06), dayBlend) * pow(vGrad, 1.8) * ambientGradGain;

    // 6. Schlick Fresnel + Crisp Apple Dual-Lobe Specular Rim + Inner Caustics + Cursor Light
    float2 lightDir = ResolveLightDir(px, panelCenter, panelHalf);
    float ndotL = dot(grad, lightDir);
    float primaryLobe = pow(saturate(-ndotL * 0.86 + 0.14), 2.1);
    float counterLobe = pow(saturate(ndotL * 0.90 + 0.10), 2.6);
    float3 specColor = lerp(float3(1.0, 1.0, 1.0), borderLin, 0.28);
    float hi = Lighting.x;
    float chi = Lighting.y;

    // Convex slab shading: the light-facing bevel brightens and the far bevel settles,
    // giving the glass a tangible thickness that scales with the thickness parameter.
    float thickN = saturate(OpticsA.x / max(10.0 * dpi, 1.0));
    float bevelFacing = dot(-grad, lightDir);
    float bevelMask = edgeFactor * bodyCov;
    glassCol *= 1.0 + bevelFacing * bevelMask * thickN * (0.05 + 0.09 * hi);
    glassCol += specColor * pow(saturate(bevelFacing), 1.5) * bevelMask * bevelMask * thickN * 0.06 * hi;

    // Broad soft studio reflection drifting in from the top-left of the face
    float2 faceUv = (px - bodyRect.xy) / max(bodyRect.zw, float2(1.0, 1.0));
    // Keep the reflection footprint round in pixels for both tall panels and wide floating capsules.
    float sheenYScale = clamp(bodyRect.w / max(bodyRect.z, 1.0), 0.25, 4.0);
    float sheenD = length((faceUv - float2(0.08, -0.02)) * float2(1.0, sheenYScale));
    float sheen = pow(saturate(1.0 - sheenD), 2.2);
    glassCol += specColor * sheen * (floatingLayout ? 0.028 : 0.045) * hi * (1.0 - cardInteriorMask * 0.5);

    float fresnel = 0.03 + 0.97 * pow(1.0 - saturate(N.z), 4.0);
    float rimWidth = clamp(Geometry.w, 0.75 * dpi, 1.8 * dpi);
    float outerRimStroke = StrokeFromSdf(sdf + 0.65 * dpi, rimWidth);
    float innerRimBand = exp(-inDist / max(2.2 * dpi, 1.2)) * bodyCov;
    float causticBand = exp(-pow((inDist - bevelW * 0.38) / max(bevelW * 0.24, 1.8), 2.0)) * bodyCov;

    float caust = OpticsC.w;

    // Secondary refracted glint line just inside the rim (the double-edge signature of thick glass)
    float innerGlint = StrokeFromSdf(sdf + rimWidth * 2.4, rimWidth * 0.75) * bodyCov;
    float3 glintLight = specColor * innerGlint * (0.30 * primaryLobe * hi + 0.18 * counterLobe * chi) * (0.5 + 0.5 * thickN);

    float3 rimLight = specColor * outerRimStroke * (0.14 + 0.92 * primaryLobe * hi + 0.44 * counterLobe * chi) + glintLight;
    float3 fresnelGlow = specColor * fresnel * innerRimBand * (0.12 + 0.46 * primaryLobe * hi + 0.20 * counterLobe * chi);
    float3 causticGlow = lerp(specColor, accentLin, 0.26) * causticBand * caust * (0.16 + 0.52 * counterLobe) * (0.4 + 0.6 * thickN);

    // Subtle pointer radial highlight on hover
    float ptrGlow = 0.0;
    if (Pointer.z > 0.005 && Lighting.z > 0.005)
    {
        float distPtr = length(px - Pointer.xy);
        float ptrRad = max(min(bodyRect.z, bodyRect.w) * 0.55, 48.0 * dpi);
        ptrGlow = exp(-(distPtr * distPtr) / (2.0 * ptrRad * ptrRad * 0.32)) * Pointer.z * Lighting.z * 0.14;
    }

    glassCol += rimLight + fresnelGlow + causticGlow + specColor * ptrGlow;

    // Nested card depth, hairline rim & header separator
    glassCol *= 1.0 - cardDropShadow * 0.22 * saturate(Lighting.w + 0.3);
    glassCol *= 1.0 - cardInnerShade * 0.10;
    float3 cardEdgeCol = lerp(borderLin, float3(1.0, 1.0, 1.0), dayBlend);
    glassCol += specColor * cardInnerGlow * 0.07 * hi;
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
