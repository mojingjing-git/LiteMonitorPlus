#ifndef LITEMONITOR_COMMON_NOISE_HLSLI
#define LITEMONITOR_COMMON_NOISE_HLSLI

float Hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1.0, 0.0));
    float c = Hash21(i + float2(0.0, 1.0));
    float d = Hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float Fbm3(float2 p)
{
    float v = 0.0;
    float a = 0.52;
    float2x2 rot = float2x2(0.80, 0.60, -0.60, 0.80);
    [unroll]
    for (int i = 0; i < 3; i++)
    {
        v += a * ValueNoise(p);
        p = mul(rot, p) * 2.04 + float2(13.7, 9.2);
        a *= 0.48;
    }
    return v;
}

// Anisotropic brushed metal micro-grain (horizontal streak)
float BrushedMetalGrain(float2 posPx, float dpiScale)
{
    float2 p = posPx / max(dpiScale, 1.0);
    float fine = ValueNoise(float2(p.x * 0.045, p.y * 1.45));
    float micro = ValueNoise(float2(p.x * 0.18, p.y * 3.1));
    return (fine * 0.65 + micro * 0.35) - 0.5;
}

// High-craft procedural domain-warped fluid aurora backdrop (linear RGB)
float3 ProceduralAuroraBackdrop(float2 uv, float timeSec, float3 baseLin, float3 accentLin, float3 borderLin)
{
    float t = timeSec * 0.24;
    float2 p = (uv - 0.5) * float2(2.2, 2.8);
    float2 q = float2(
        Fbm3(p + float2(t * 0.45, -t * 0.28)),
        Fbm3(p + float2(-t * 0.32 + 4.1, t * 0.38 + 1.7)));
    float f = Fbm3(p + 1.75 * q + float2(t * 0.18, -t * 0.15));

    float3 deep = max(baseLin * 0.72, float3(0.008, 0.014, 0.032));
    float3 mid = lerp(deep, borderLin * 0.65 + float3(0.04, 0.08, 0.18), smoothstep(0.18, 0.76, f));
    float ribbon = pow(saturate(1.0 - abs(f - 0.54) * 3.2), 2.0);
    float3 glow = accentLin * (0.45 + 0.65 * q.x) + float3(0.18, 0.06, 0.26) * q.y;

    // Subtle secondary diagonal highlight flow
    float wave = 0.5 + 0.5 * sin(uv.x * 5.2 + uv.y * 3.4 - t * 1.6 + q.y * 3.0);
    float3 col = mid + glow * ribbon * 0.75 + accentLin * pow(wave, 5.0) * 0.14;
    return max(col, 0.0);
}

// Hexagonal anode wire mesh pattern for Nixie tubes (returns 0..1 wire opacity)
float HexCathodeMesh(float2 posPx, float dpiScale)
{
    float cell = max(5.5 * dpiScale, 4.0);
    float2 p = posPx / cell;
    float2 r = float2(1.0, 1.7320508);
    float2 h = r * 0.5;
    float2 a = fmod(abs(p), r) - h;
    float2 b = fmod(abs(p - h), r) - h;
    float2 gv = dot(a, a) < dot(b, b) ? a : b;
    float d = max(abs(gv.x), dot(abs(gv), normalize(r)));
    return smoothstep(0.42, 0.49, d);
}

#endif
