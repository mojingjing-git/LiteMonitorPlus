#include "CommonMath.hlsli"
#include "CommonNoise.hlsli"
#include "CommonScene.hlsli"

Texture2D SourceBackdrop : register(t0);
SamplerState LinearClamp : register(s0);

float2 RotateDesktopUv(float2 uv, float rotation)
{
    // DXGI_MODE_ROTATION: 0/1 = Identity, 2 = Rotate90, 3 = Rotate180, 4 = Rotate270
    if (rotation > 1.5 && rotation < 2.5)
        return float2(uv.y, 1.0 - uv.x);
    if (rotation > 2.5 && rotation < 3.5)
        return float2(1.0 - uv.x, 1.0 - uv.y);
    if (rotation > 3.5)
        return float2(1.0 - uv.y, uv.x);
    return uv;
}

float4 PSMain(FullscreenVSOut input) : SV_Target0
{
    float bgMode = CaptureState.x;
    float3 baseLin = SrgbToLinear(PaletteBase.rgb);
    float3 borderLin = SrgbToLinear(PaletteBorder.rgb);
    float3 accentLin = SrgbToLinear(PaletteAccent.rgb);

    // Mode 1: Procedural high-craft aurora/fluid backdrop
    if (bgMode < 1.5)
    {
        float3 proc = ProceduralAuroraBackdrop(input.Uv, SurfaceInfo.w, baseLin, accentLin, borderLin);
        return float4(proc, 1.0);
    }

    // Mode 2 (Wallpaper / Fixed) or Mode 3 (Live Capture):
    // Map this overscanned prep pixel into virtual screen space -> source texture UV
    float2 surfacePx = input.Uv * PrepRect.xy - PrepRect.zz;
    float2 screenPx = CaptureWindow.xy + surfacePx;
    float2 srcUv = (screenPx - CaptureSource.xy) / max(CaptureSource.zw, float2(1.0, 1.0));
    srcUv = RotateDesktopUv(saturate(srcUv), CaptureState.z);

    float3 raw = SourceBackdrop.SampleLevel(LinearClamp, srcUv, 0).rgb;
    float3 lin;
    if (HdrParams.x > 0.5)
    {
        // FP16 scRGB linear HDR -> guard NaN/Inf and negative wide-gamut values, normalize by SDR white level,
        // and cap extreme specular peaks so Dual Kawase blur & adaptive contrast remain well-behaved.
        float3 clean = (isfinite(raw.r) && isfinite(raw.g) && isfinite(raw.b)) ? raw : float3(0.0, 0.0, 0.0);
        lin = min(max(clean, 0.0) / max(HdrParams.y, 0.25), float3(4.0, 4.0, 4.0));
    }
    else
    {
        lin = SrgbToLinear(saturate(raw));
    }
    return float4(lin, 1.0);
}
