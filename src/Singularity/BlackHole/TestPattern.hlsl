// Phase 0 test pattern, to be replaced by 1A.
cbuffer Constants : register(b0)
{
    float4 Hole[2];
    float4 Light;
    float4 Cursor;
};

float4 PSMain(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 p = position.xy;
    float3 color = 0.004 + 0.03 * step(0.5, frac((p.x + p.y) / 64 - Light.w * 0.5)); // Moving diagonal stripes.
    for (int i = 0; i < 2; i++)
    {
        float2 d = p - Hole[i].xy;
        float r = length(d) / max(Hole[i].z, 1);
        if (Hole[i].w == 0 || r > 1) continue;
        float spin = 0.5 + 0.5 * sin(atan2(d.y, d.x) * 3 + r * 14 - Light.w * 3);
        color = r < 0.25 ? 0 : Light.rgb * (0.15 + spin) * (1 - smoothstep(0.85, 1, r));
    }
    float glow = Cursor.w * (0.1 + saturate(Cursor.z / 1500)) * exp(-dot(p - Cursor.xy, p - Cursor.xy) / 6000);
    color += glow * Light.rgb;
    return float4(pow(saturate(color), 1 / 2.2), 1);
}
