// What runs every frame: PSDisk colours the baked disk, PSDown and PSUp spread its glow, PSComposite adds the sky and
// finishes the picture. PSWake keeps the mouse wake. The entry points ending in Wake are used only while there is one.
#include "HoleGas.hlsl"

cbuffer Frame : register(b0)
{
    float4 Region;       // Of the disk picture inside the whole one, in uv: x, y, width, height.
    float4 Phase[2];     // Per copy of the gas pattern: seconds it has been sheared, weight, offset in the texture.
    float3 Light;        // Linear colour, its strongest channel 1.
    float Power;         // How bright that colour is.
    float2 Holes;        // Along the U axis, as in the bake.
    float Range;
    float Aspect;        // Width / height of the picture.
    float4 Stroke;       // Mouse path of this frame, from and to, in picture heights.
    float2 Stir;         // Displacement at the path (picture heights), glow.
    float Decay, Blend;  // Of the wake in this frame.
    float WakeSize;      // Its radius, in picture heights.
};

Texture2DArray<float2> Position : register(t0);
Texture2DArray<float4> Data : register(t1);
Texture2D<float2> Gas : register(t2);
Texture2D<float4> Source : register(t3);
Texture2D<float4> Sky : register(t4);
Texture2D<float3> Glow : register(t5);
Texture2D<float4> Wake : register(t6);   // Displacement of the picture in heights, glow.
SamplerState Linear : register(s0);      // Clamps.
SamplerState Tiled : register(s1);       // Anisotropic, repeats.
SamplerState Bordered : register(s2);    // Black outside.

// ----- Disk

// Dark and saturated when cool, the chosen colour when warm, near-white at the hottest.
float3 Ramp(float heat)
{
    float3 c = max(Light, 1e-4);
    float bright = dot(c, float3(0.2126, 0.7152, 0.0722));
    float3 deep = pow(c, 1.45), hot = lerp(c, 1, 0.82);
    float3 tone = lerp(deep, c, smoothstep(0.05, 0.75, heat));
    // A pure red or blue can only get lighter by turning white, so it starts earlier; white itself needs restraint to keep its depth.
    float pale = saturate(bright * 2.2);
    return lerp(tone, hot, smoothstep(lerp(0.3, 0.8, pale), lerp(2.7, 3.2, pale), heat)) * heat * lerp(1, 0.62, saturate(bright * 2 - 1));
}

// The gas pattern around one hole. Each copy turns with the orbital speed, r^-1.5, and so is sheared more and more; it is
// replaced while its weight is zero. The squares of the weights add up to 1, which keeps the contrast steady.
float2 Pattern(float2 d, float r, float2 width, float seed, float2 stir)
{
    float turn = atan2(d.y, d.x) / 6.2831853 + stir.x;
    float speed = 0.0625 * pow(3 / r, 1.5);  // Turns per second: 16 s at the inner edge.
    float2 sum = 0;
    for (int i = 0; i < 2; i++)
    {
        float2 uv = float2(turn - speed * Phase[i].x, (r + stir.y) / 11) + Phase[i].zw + seed;
        float2 radial = width.x * float2(1.5 * speed / r * Phase[i].x, 1.0 / 11), orbital = float2(width.y / (6.2831853 * r), 0);
        sum += Phase[i].y * (Gas.SampleGrad(Tiled, uv, orbital, radial) - 0.5);
    }
    return sum;
}

float4 Slice(int slot, float2 q, float4 data, float3 wake)
{
    float2 width = exp2(data.zw * 12 - 8);
    float share = Share(q, Holes), heat = 0, n = 0;
    for (int i = 0; i < 2; i++)
    {
        float part = i == 0 ? share : 1 - share;
        if (part <= 0) continue;
        float2 d = q - float2(i == 0 ? Holes.x : Holes.y, 0);
        float r = max(length(d), Inner);
        float2 gas = Pattern(d, r, width, i * 0.37, wake.xy * float2(1.2, 14));
        n += part * (gas.x * 1.0 + gas.y * 0.6);
        heat += part * 1.5 * pow(3.4 / r, 1.5);
    }
    float density = data.x * data.x, g = data.y * 2;
    // Clumps are denser and hotter; exp keeps gaps dark without ever reaching zero.
    float clump = exp(4.6 * n - 0.6);
    heat *= g * g * g * clump * (1 + 1.5 * wake.z);
    heat = 3.4 * (1 - exp(-heat / 3.4)); // Keeps detail in the hottest gas.
    if (slot == 2) heat = max(heat, 0.6) * 1.5; // The photon ring is thinner than a pixel, so let it stand out.
    // For those lines density means how much of the pixel they cover, and only a linear weight keeps them even.
    float alpha = slot == 2 ? density : 1 - exp(-density * 2.6 * (0.45 + 0.55 * clump));
    return float4(Ramp(heat) * alpha, alpha);
}

float4 Disk(int2 pixel, float2 uv, bool stirred)
{
    float4 data[3];
    float any = 0;
    int i;
    [unroll] for (i = 0; i < 3; i++) { data[i] = Data.Load(int4(pixel, i, 0)); any += data[i].x; }
    if (any == 0) return 0;
    float3 wake = stirred ? Wake.SampleLevel(Linear, Region.xy + uv * Region.zw, 0).xyz : 0;
    float4 sum = 0;
    [unroll] for (i = 0; i < 3; i++) // Front to back.
    {
        [branch] if (data[i].x > 0) sum += (1 - sum.a) * Slice(i, (Position.Load(int4(pixel, i, 0)) * 2 - 1) * Range, data[i], wake);
    }
    return float4(sum.rgb * Power, sum.a);
}

float4 PSDisk(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return Disk(int2(position.xy), uv, false); }
float4 PSDiskWake(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return Disk(int2(position.xy), uv, true); }

// ----- Glow

// The disk picture at a quarter of the size: four bilinear taps average 4x4 pixels.
float3 PSFirst(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 q = (uv - Region.xy) / Region.zw, d = abs(float2(ddx(q.x), ddy(q.y))) / 4;
    return min(20, (Source.Sample(Bordered, q + d) + Source.Sample(Bordered, q - d) + Source.Sample(Bordered, q + d * float2(1, -1)) + Source.Sample(Bordered, q - d * float2(1, -1))).rgb / 4);
}

float3 PSDown(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 d = float2(ddx(uv.x), ddy(uv.y)) / 2;
    return (Glow.Sample(Linear, uv) * 4 + Glow.Sample(Linear, uv + d) + Glow.Sample(Linear, uv - d) + Glow.Sample(Linear, uv + d * float2(1, -1)) + Glow.Sample(Linear, uv - d * float2(1, -1))) / 8;
}

// Added to the next larger level by blending.
float3 PSUp(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 d = float2(ddx(uv.x), ddy(uv.y)) * 2;
    float3 sum = 4 * Glow.Sample(Linear, uv);
    sum += 2 * (Glow.Sample(Linear, uv + float2(d.x, 0)) + Glow.Sample(Linear, uv - float2(d.x, 0)) + Glow.Sample(Linear, uv + float2(0, d.y)) + Glow.Sample(Linear, uv - float2(0, d.y)));
    sum += Glow.Sample(Linear, uv + d) + Glow.Sample(Linear, uv - d) + Glow.Sample(Linear, uv + d * float2(1, -1)) + Glow.Sample(Linear, uv - d * float2(1, -1));
    return sum / 16;
}

// ----- Final picture

float3 Composite(float2 pixel, float2 uv, bool stirred)
{
    float3 wake = stirred ? Wake.SampleLevel(Linear, uv, 0).xyz : 0;
    uv += wake.xy * float2(1 / Aspect, 1);
    float4 sky = Sky.SampleLevel(Linear, uv, 0), disk = Source.SampleLevel(Bordered, (uv - Region.xy) / Region.zw, 0);
    float3 glow = Glow.SampleLevel(Linear, uv, 0) * 0.13 * lerp(Light, 1, 0.4);
    float3 color = disk.rgb * (1 + 0.5 * wake.z) + sky.rgb * sky.rgb * 2 * (1 - disk.a);
    color += glow * lerp(0.3, 1, saturate(sky.a + disk.a)) * (1 + wake.z); // Little of the glow lies in front of the shadow.
    color += Light * Power * wake.z * 0.012;
    // Filmic curve, then sRGB, then noise of one 8-bit step against banding.
    color = saturate(color * (2.51 * color + 0.03) / (color * (2.43 * color + 0.59) + 0.14));
    color = color <= 0.0031308 ? color * 12.92 : 1.055 * pow(color, 1 / 2.4) - 0.055;
    float2 h = frac(52.9829189 * frac(float2(dot(pixel, float2(0.06711056, 0.00583715)), dot(pixel + 47, float2(0.00583715, 0.06711056)))));
    return color + (h.x + h.y - 1) / 255;
}

float4 PSComposite(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(Composite(position.xy, uv, false), 1); }
float4 PSCompositeWake(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target { return float4(Composite(position.xy, uv, true), 1); }

// ----- Mouse wake

float4 PSWake(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 old = Source.SampleLevel(Linear, uv, 0) * Decay;
    float2 path = Stroke.zw - Stroke.xy, p = uv * float2(Aspect, 1);
    float2 d = (p - Stroke.xy - path * saturate(dot(p - Stroke.xy, path) / max(dot(path, path), 1e-9))) / WakeSize;
    float near = exp(-dot(d, d));
    // Like a small lens, the picture is pushed outwards from the path, and it is dragged along a little.
    float2 shift = -(d * 1.6 + 0.5 * path / max(length(path), 1e-6)) * near * Stir.x;
    return lerp(old, float4(shift, Stir.y * near, 0), Blend * saturate(near * 2));
}
