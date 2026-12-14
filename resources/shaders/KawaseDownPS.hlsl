#include "CommonMath.hlsli"
#include "CommonScene.hlsli"

Texture2D SourceTex : register(t0);
SamplerState LinearClamp : register(s0);

// Dual Kawase 5-tap Downsample (operates in Linear RGB space)
// When KawaseParams.w > 0, applies soft-knee bright-pass threshold for HDR Bloom pyramid.
float4 PSMain(FullscreenVSOut input) : SV_Target0
{
    float2 uv = input.Uv;
    float2 halfPixel = KawaseParams.xy * max(KawaseParams.z, 0.5);

    float4 sum = SourceTex.SampleLevel(LinearClamp, uv, 0) * 4.0;
    sum += SourceTex.SampleLevel(LinearClamp, uv - halfPixel, 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + halfPixel, 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv + float2(halfPixel.x, -halfPixel.y), 0);
    sum += SourceTex.SampleLevel(LinearClamp, uv - float2(halfPixel.x, -halfPixel.y), 0);
    float4 col = sum * 0.125;

    float threshold = KawaseParams.w;
    if (threshold > 0.001)
    {
        float luma = max(max(col.r, col.g), col.b);
        float knee = threshold * 0.5;
        float soft = clamp(luma - threshold + knee, 0.0, 2.0 * knee);
        soft = (soft * soft) / max(4.0 * knee, 1e-4);
        float contrib = max(soft, luma - threshold) / max(luma, 1e-4);
        col.rgb *= saturate(contrib);
    }

    return col;
}
