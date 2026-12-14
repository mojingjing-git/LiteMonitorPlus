#include "CommonScene.hlsli"

FullscreenVSOut VSMain(uint vertexId : SV_VertexID)
{
    FullscreenVSOut o;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    o.Uv = uv;
    o.Position = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}
