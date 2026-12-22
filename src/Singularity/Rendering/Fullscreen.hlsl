// One triangle that covers the target; used by Gpu.DrawFullscreen.
void VSMain(uint id : SV_VertexID, out float4 position : SV_Position, out float2 uv : TEXCOORD0)
{
    uv = float2((id << 1) & 2, id & 2);
    position = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

// Enlarges the finished picture of the hole layer when it was rendered below full resolution.
Texture2D Source : register(t0);
SamplerState Linear : register(s0);

float4 PSUpsample(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    return float4(Source.Sample(Linear, uv).rgb, 1);
}
