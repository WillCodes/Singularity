// What runs every frame: VSTile and PSDisk colour the baked disks, PSDown and PSUp spread their glow, PSComposite finishes the
// picture. PSWake keeps the mouse wake. The entry points ending in Wake are used only while there is one.
#include "HoleGas.hlsl"

cbuffer Frame : register(b0)
{
    float4 Region;       // Of the disk picture inside the whole one, in uv: x, y, width, height.
    float4 Phase[2];     // Per copy of the gas pattern: seconds it has been sheared, weight, offset in the texture.
    float3 Light;        // Linear colour, its strongest channel 1.
    float Power;         // How bright that colour is.
    int4 Pixels;         // Region in pixels of the bake.
    float4 Stroke;       // Mouse path of this frame, from and to, in picture heights.
    float2 Stir;         // Displacement at the path (picture heights), glow.
    float Decay, Blend;  // Of the wake in this frame.
    float WakeSize;      // Its radius, in picture heights.
    float Aspect;        // Width / height of the picture.
    float Haze;
    float GlowPower;     // Of the finest level of the glow; the others are weighted while they are added up.
    float Strands;       // How far the gas is gathered into separate lines.
    float StrandTime;    // 0 to 1 over StrandPeriod seconds of the gas, then again from 0 without a jump.
    float2 Unused;
};

Texture2DArray<float2> Position : register(t0);
Texture2DArray<float4> Data : register(t1);
Texture2D<float2> Gas : register(t2);
Texture2D<float4> Source : register(t3);
Texture2D<uint> Index : register(t4);
Texture2D<float3> Glow : register(t5);
Texture2D<float4> Wake : register(t6);   // Displacement of the picture in heights, glow.
StructuredBuffer<BakeTile> Tiles : register(t7);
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

static const float StrandPeriod = 4096, StrandsPerUnit = 2.3;

// How much light the strands leave at a point: near 0 in the gaps, around 1 on a line. Every strand is a narrow ring that turns
// as a whole, so it never winds up. A few waves along it, each growing and shrinking at its own pace, light some stretches and
// leave others dark. All rates are whole numbers per StrandPeriod.
float Strand(float2 q, float r, float width, float seed, float2 stir)
{
    const float Tau = 6.2831853;
    float turn = atan2(q.y, q.x) / Tau + stir.x, a = turn * Tau, t = StrandTime * Tau;
    // The lines wander in and out and bunch up, instead of being perfect circles at even distances.
    float x = r + stir.y;
    x += 0.34 * sin(2 * a - 61 * t + 0.6 * x + seed) + 0.17 * sin(3 * a + 47 * t - 1.1 * x + 2 * seed) + 0.22 * sin(1.7 * x + seed);
    x *= StrandsPerUnit;
    float blur = width * StrandsPerUnit, sum = 0;
    for (int i = -1; i <= 1; i++)
    {
        float k = floor(x) + i;
        uint h = (uint(k + 64) * 73856093u) ^ (uint(seed * 64) * 19349663u);
        h = (h ^ h >> 16) * 0x45d9f3bu; h = (h ^ h >> 16) * 0x45d9f3bu; h ^= h >> 16;
        float4 random = float4(h & 255, h >> 8 & 255, h >> 16 & 255, h >> 24) / 255;
        float speed = 0.0625 * pow(3 / max(3, (k + 0.5) / StrandsPerUnit), 1.5); // As in Pattern.
        float along = turn - frac(round(speed * StrandPeriod) * StrandTime);
        float3 waves = cos(Tau * (float3(1, 3, 5) * along + random.xyz)) * cos(Tau * (floor(float3(110, 150, 210) + 90 * random.yzx) * StrandTime + random.zwy));
        float lit = smoothstep(-0.25, 0.75, dot(waves, float3(0.6, 0.75, 0.6)));
        // A line gets thinner towards its ends.
        float size = lerp(0.13, 0.36, random.w) * lerp(0.45, 1, lit), soft = sqrt(size * size + blur * blur);
        float d = (x - k - 0.5 - 0.55 * (random.x - 0.5)) / soft;
        sum += lit * lerp(0.7, 1.5, random.y) * exp(-d * d) * size / soft;
    }
    return sum;
}

float4 Slice(bool ring, uint hole, float2 q, float4 data, float3 wake)
{
    float2 width = exp2(data.zw * 12 - 8);
    float r = max(length(q), Inner);
    float2 gas = Pattern(q, r, width, hole * 0.37, wake.xy * float2(1.2, 14));
    float density = data.x * data.x, g = data.y * 2;
    // Clumps are denser and hotter; exp keeps gaps dark without ever reaching zero.
    float clump = exp(4.6 * (gas.x + gas.y * 0.6) - 0.6);
    float heat = 1.5 * pow(3.4 / r, 1.5) * g * g * g * clump * (1 + 1.5 * wake.z);
    [branch] if (Strands > 0 && !ring)
    {
        float strand = Strand(q, r, width.x, hole * 1.7, wake.xy * float2(1.2, 14));
        density *= lerp(1, saturate(0.03 + 1.2 * strand), Strands);
        heat *= lerp(1, 0.3 + 1.5 * strand, Strands);
    }
    heat = 3.4 * (1 - exp(-heat / 3.4)); // Keeps detail in the hottest gas.
    if (ring) heat = max(heat, 0.6) * 1.5; // The photon ring is thinner than a pixel, so let it stand out.
    // For those lines density means how much of the pixel they cover, and only a linear weight keeps them even.
    float alpha = ring ? density : 1 - exp(-density * 2.6 * (0.45 + 0.55 * clump));
    return float4(Ramp(heat) * alpha, alpha);
}

// One square per tile of the bake. `shift` leads from a pixel of the disk picture to its place in the baked textures.
void VSTile(uint id : SV_VertexID, uint tile : SV_InstanceID, out float4 position : SV_Position, out nointerpolation int2 shift : SHIFT)
{
    int2 corner = Tiles[tile].Corner - Pixels.xy;
    shift = int2(tile % TilesPerRow, tile / TilesPerRow) * TileSize - corner;
    float2 p = (corner + TileSize * float2(id == 1 || id == 2 || id == 4, id == 2 || id == 4 || id == 5)) / Pixels.zw;
    position = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
}

// Alpha is how dark the shadow is here: nothing behind and no gas in front.
float4 Disk(int2 pixel, int2 shift, bool stirred)
{
    uint index = Index.Load(int3(pixel + shift, 0)), slices, w, h;
    Data.GetDimensions(w, h, slices);
    float3 wake = stirred ? Wake.SampleLevel(Linear, Region.xy + (pixel + 0.5) / Pixels.zw * Region.zw, 0).xyz : 0;
    float4 sum = 0;
    [loop] for (uint i = 0; i < slices; i++) // Front to back.
    {
        int4 from = int4(pixel + shift, i, 0);
        float4 data = Data.Load(from);
        [branch] if (data.x > 0) sum += (1 - sum.a) * Slice(i == slices - 1, index >> 4 * i & 15, (Position.Load(from) * 2 - 1) * Range, data, wake);
    }
    return float4(sum.rgb * Power, 1 - saturate((index >> 24) / 255.0 + sum.a));
}

float4 PSDisk(float4 position : SV_Position, nointerpolation int2 shift : SHIFT) : SV_Target { return Disk(int2(position.xy), shift, false); }
float4 PSDiskWake(float4 position : SV_Position, nointerpolation int2 shift : SHIFT) : SV_Target { return Disk(int2(position.xy), shift, true); }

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
    // The haze reaches far into empty space, where moving the mouse should change nothing.
    if (stirred) wake *= lerp(1, smoothstep(0.03, 0.25, dot(Glow.SampleLevel(Linear, uv, 0), float3(0.2126, 0.7152, 0.0722)) * GlowPower), Haze);
    uv += wake.xy * float2(1 / Aspect, 1);
    float4 disk = Source.SampleLevel(Bordered, (uv - Region.xy) / Region.zw, 0);
    float3 glow = Glow.SampleLevel(Linear, uv, 0) * GlowPower * lerp(Light, 1, 0.4);
    // Haze is light scattered many times: it loses the deep shades of the gas, and is white where it is strongest.
    float strength = dot(glow, float3(0.2126, 0.7152, 0.0722));
    float3 tone = lerp(Light, 1, 0.06 + 0.84 * strength / (strength + 0.45));
    glow = lerp(glow, tone * strength / dot(tone, float3(0.2126, 0.7152, 0.0722)) / (1 + 0.25 * strength), Haze * 0.9);
    float3 color = disk.rgb * (1 + 0.5 * wake.z);
    color += glow * lerp(1, lerp(0.3, 0.12, Haze), disk.a) * (1 + wake.z); // Little of the glow lies in front of the shadow.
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
