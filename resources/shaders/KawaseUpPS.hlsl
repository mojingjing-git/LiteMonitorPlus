#include "CommonScene.hlsli"

Texture2D SourceTex : register(t0);
SamplerState LinearClamp : register(s0);

// Dual Kawase 8-tap diamond Upsample (zero ghosting, creamy Gaussian-equivalent blur in Linear space)
float4 PSMain(FullscreenVSOut input) : SV_Target0
{
    float2 uv = input.Uv;
    float2 hp = KawaseParams.xy * max(KawaseParams.z, 0.5);

    float4 sum = 0.0;
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(-hp.x * 2.0, 0.0), 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(-hp.x, hp.y), 0) * 2.0;
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(0.0, hp.y * 2.0), 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(hp.x, hp.y), 0) * 2.0;
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(hp.x * 2.0, 0.0), 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(hp.x, -hp.y), 0) * 2.0;
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(0.0, -hp.y * 2.0), 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(-hp.x, -hp.y), 0) * 2.0;

    return sum * (1.0 / 12.0);
}
