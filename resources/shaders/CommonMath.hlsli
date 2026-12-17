#ifndef LITEMONITOR_COMMON_MATH_HLSLI
#define LITEMONITOR_COMMON_MATH_HLSLI

static const float PI = 3.14159265359;

float Luminance(float3 linRgb)
{
    return dot(linRgb, float3(0.2126, 0.7152, 0.0722));
}

float3 SrgbToLinear(float3 c)
{
    float3 x = saturate(c);
    float3 low = x / 12.92;
    float3 high = pow((x + 0.055) / 1.055, 2.4);
    return lerp(high, low, step(x, 0.04045));
}

float3 LinearToSrgb(float3 c)
{
    float3 x = saturate(c);
    float3 low = x * 12.92;
    float3 high = 1.055 * pow(x, 1.0 / 2.4) - 0.055;
    return lerp(high, low, step(x, 0.0031308));
}

float3 ApplyVibrancy(float3 linRgb, float vibrancy)
{
    float luma = Luminance(linRgb);
    float3 boosted = lerp(float3(luma, luma, luma), linRgb, vibrancy);
    return max(boosted, 0.0);
}

float3 SoftTonemap(float3 hdr)
{
    // Filmic-soft knee keeping SDR colors accurate while gently compressing HDR bloom highlights.
    float3 x = max(hdr, 0.0);
    return x / (1.0 + max(x - 0.85, 0.0) * 0.45);
}

// ============================================================================
// Corner-Only Gradient-Normalized G2 Squircle SDF
// Straight edges stay 100% flat even on 600x44 ultra-wide toolbars, while corners
// have continuous superellipse curvature and uniform pixel-width bevels/rims.
// ============================================================================
float SdCornerSquircle(float2 p, float2 halfSize, float radius, float exponent)
{
    float r = clamp(radius, 0.0, min(halfSize.x, halfSize.y));
    float2 q = abs(p) - (halfSize - r);
    float d = max(q.x, q.y) - r;
    if (q.x > 0.0 && q.y > 0.0 && r > 0.5)
    {
        float n = clamp(exponent, 2.0, 6.0);
        float2 u = max(q / r, 1e-5);
        float xn = pow(u.x, n);
        float yn = pow(u.y, n);
        float sum = xn + yn;
        float s = pow(sum, 1.0 / n);
        float2 gradU = float2(pow(u.x, n - 1.0), pow(u.y, n - 1.0)) * pow(sum, (1.0 / n) - 1.0);
        float gradLen = max(length(gradU), 0.7071);
        d = (s - 1.0) * r / gradLen;
    }
    return d;
}

float2 GradCornerSquircle(float2 p, float2 halfSize, float radius, float exponent)
{
    const float eps = 0.75;
    float dx = SdCornerSquircle(p + float2(eps, 0.0), halfSize, radius, exponent)
             - SdCornerSquircle(p - float2(eps, 0.0), halfSize, radius, exponent);
    float dy = SdCornerSquircle(p + float2(0.0, eps), halfSize, radius, exponent)
             - SdCornerSquircle(p - float2(0.0, eps), halfSize, radius, exponent);
    float2 g = float2(dx, dy);
    float len = length(g);
    return len > 1e-5 ? g / len : float2(0.0, -1.0);
}

// Standard circular rounded box SDF (used for cards and CRT bezel)
float SdRoundedBox(float2 p, float2 halfSize, float radius)
{
    float r = clamp(radius, 0.0, min(halfSize.x, halfSize.y));
    float2 q = abs(p) - (halfSize - r);
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

// Optical height field for thick glass bevels.
// The silhouette SDF keeps a small corner radius, but its inset contours turn into sharp
// 45-degree creases once the bevel is wider than that radius, which shows up as
// "picture frame" miter seams in refraction and shading. The optical field widens the
// corner radius to at least the bevel width, so every contour inside the bevel band stays
// round and the gradient stays continuous.
float SdGlassOptical(float2 p, float2 halfSize, float cornerRadius, float bevelWidth)
{
    return SdRoundedBox(p, halfSize, max(cornerRadius, bevelWidth));
}

float2 GradGlassOptical(float2 p, float2 halfSize, float cornerRadius, float bevelWidth)
{
    float r = clamp(max(cornerRadius, bevelWidth), 0.0, min(halfSize.x, halfSize.y));
    float2 q = abs(p) - (halfSize - r);
    float2 g = (q.x > 0.0 && q.y > 0.0)
        ? normalize(q)
        : (q.x > q.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    return g * float2(p.x >= 0.0 ? 1.0 : -1.0, p.y >= 0.0 ? 1.0 : -1.0);
}

// Symmetric 45-degree chamfered octagon SDF (for Cyber HUD, VaporSynth, NixieBrass)
float SdChamferBox(float2 p, float2 halfSize, float cut)
{
    float c = clamp(cut, 0.0, min(halfSize.x, halfSize.y) * 0.6);
    float2 q = abs(p) - halfSize;
    float dBox = max(q.x, q.y);
    float dDiag = (q.x + q.y + c) * 0.70710678;
    return max(dBox, dDiag);
}

// Asymmetric cyber chamfer (top-left + bottom-right larger cuts, top-right + bottom-left smaller cuts)
float SdAsymmetricChamferBox(float2 p, float2 halfSize, float primaryCut, float secondaryCut)
{
    float c1 = clamp(primaryCut, 0.0, min(halfSize.x, halfSize.y) * 0.55);
    float c2 = clamp(secondaryCut, 0.0, min(halfSize.x, halfSize.y) * 0.45);
    float2 q = abs(p) - halfSize;
    float dBox = max(q.x, q.y);
    float cutHere = (p.x * p.y >= 0.0) ? c1 : c2;
    float dDiag = (q.x + q.y + cutHere) * 0.70710678;
    return max(dBox, dDiag);
}

// SDF values are already in exact physical pixel units (unit-gradient normalized),
// so constant 1.0px AA avoids fwidth() gradient instructions inside dynamic card loops.
float CoverageFromSdf(float sdf)
{
    return saturate(0.5 - sdf);
}

float StrokeFromSdf(float sdf, float widthPx)
{
    float halfW = max(widthPx, 0.5) * 0.5;
    return saturate(1.0 - (abs(sdf) - halfW));
}

float SoftDropShadowAlpha(float sdf, float shadowRadiusPx, float strength)
{
    if (shadowRadiusPx <= 0.25 || strength <= 0.001)
        return 0.0;
    float d = max(sdf, 0.0);
    float sigma = max(shadowRadiusPx * 0.45, 1.0);
    float g = exp(-(d * d) / (2.0 * sigma * sigma));
    return saturate(g * strength);
}

#endif
