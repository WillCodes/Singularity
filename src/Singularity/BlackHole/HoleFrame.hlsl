// What runs every frame: VSTile and PSDisk colour the baked disks, PSDown and PSUp spread their glow, PSComposite finishes the
// picture. PSWake keeps the mouse wake. The entry points ending in Wake are used only while there is one.
#include "HoleGas.hlsl"

cbuffer Frame : register(b0)
{
    float4 Region;       // Of the disk picture inside the whole one, in uv: x, y, width, height.
    float4 Phase[2];     // Per copy of the gas pattern: seconds it has been sheared, weight, offset in the texture.
    float4 Torn[2];      // The same for the turbulent gas.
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
    float Chaos;         // 0 = smooth bands, 1 = torn gas.
    float Wild;          // 0 to 1: how much of it leaves the shape of the disk.
    float StrandTime;    // 0 to 1 over StrandPeriod seconds of the gas, then again from 0 without a jump.
    int HoleCount;
    float2 Drift;        // Of the noise that frays the picture.
    int ShockCount;
    float Unit;          // rs in picture heights, like all lengths below.
    float4 Tilt;         // As in HoleBake.hlsl.
    float4 Holes[12];    // Centre x, y; size (1, or less if it is being swallowed by another); Id.
    float4 Front[10];    // Shock waves: centre x, y; radius; width.
    float4 Impact[10];   // Their light; the flash of the impact; radius of the shadow; a random number.
    float4 Burst[10];    // Seconds since the impact, negative while the gas is drawn in; number; strength; how far it throws the gas.
    int BurstCount;      // At least ShockCount: strands outlive their wave.
    int AnyLoose;        // Whether Loose holds anything.
};

Texture2DArray<float2> Position : register(t0);
Texture2DArray<float4> Data : register(t1);
Texture2D<float2> Gas : register(t2);
Texture2D<float4> Source : register(t3);
Texture2D<uint> Index : register(t4);
Texture2D<float3> Glow : register(t5);
Texture2D<float4> Wake : register(t6);   // Displacement of the picture in heights, glow.
StructuredBuffer<BakeTile> Tiles : register(t7);
Texture2D<float2> Smoke : register(t8);  // See PSTorn.
Texture2D<float3> Loose : register(t9);  // Strands that have left the disk; unbound, and so 0, if there are none.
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

// Turbulent gas around one hole: x = threads, y = clouds, both 0 to 1. Like Pattern, but it also churns while it orbits.
float2 Turbulent(float2 d, float r, float2 width, float seed, float2 stir)
{
    float turn = atan2(d.y, d.x) / 6.2831853 + stir.x;
    float speed = 0.0625 * pow(3 / r, 1.5);
    const float2 mean = float2(0.33, 0.5);
    float2 sum = mean;
    for (int i = 0; i < 2; i++)
    {
        float2 uv = float2(turn - speed * Torn[i].x, (r + stir.y) / 11) + Torn[i].zw + seed;
        float2 radial = width.x * float2(1.5 * speed / r * Torn[i].x, 1.0 / 11), orbital = float2(width.y / (6.2831853 * r), 0);
        // Clouds that drift across bend the threads a little differently at every moment.
        float2 drift = float2(Smoke.SampleGrad(Tiled, uv + float2(0.004, 0.017) * Torn[i].x, orbital, radial).y,
                              Smoke.SampleGrad(Tiled, uv + float2(0.37, 0.61 - 0.021 * Torn[i].x), orbital, radial).y) - 0.5;
        uv += drift * float2(0.02, 0.09) * (1 + 1.4 * Wild);
        float2 coarse = Smoke.SampleGrad(Tiled, uv, orbital, radial), fine = Smoke.SampleGrad(Tiled, uv * float2(3, 2.6) + 0.29, orbital * 3, radial * float2(3, 2.6));
        sum += Torn[i].y * (lerp(coarse, fine, float2(0.38, 0.25)) - mean);
    }
    return saturate(sum);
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
    [branch] if (Chaos > 0 && !ring)
    {
        float2 torn = Turbulent(q, r, width, hole * 0.37, wake.xy * float2(1.2, 14));
        // Close to the hole the gas is hot and dense, further out ever larger holes are torn into it, until only shreds are left.
        float far = smoothstep(3.5, 13, r);
        float body = smoothstep(lerp(0.22, 0.5, far), lerp(0.8, 0.95, far), torn.y * 0.75 + torn.x * 0.6);
        float thread = torn.x * torn.x * (0.3 + 1.4 * torn.y * torn.y);
        density *= lerp(1, saturate(0.02 + 1.2 * body), Chaos);
        float glow = 0.03 + 0.3 * body * torn.y + 5.5 * thread * thread * lerp(1, 2.2, far) + 1.2 * thread * body;
        heat = lerp(heat, 1.5 * pow(3.4 / r, 1.2) * g * g * g * glow * (1 + 1.5 * wake.z), Chaos);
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
    float3 sum = (Source.Sample(Bordered, q + d) + Source.Sample(Bordered, q - d) + Source.Sample(Bordered, q + d * float2(1, -1)) + Source.Sample(Bordered, q - d * float2(1, -1))).rgb / 4;
    [branch] if (AnyLoose) sum += Loose.SampleLevel(Bordered, uv, 0);
    return min(20, sum);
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

// Pushes the outer gas about, the more the further out it is, so that it leaves the clean outline of the disk. Shadow and photon
// ring stay as they are.
float2 Fray(float2 p)
{
    float near = 1e9, size = 1;
    for (int i = 0; i < HoleCount; i++)
    {
        float d = distance(p, Holes[i].xy) / (Unit * Holes[i].z);
        if (d < near) { near = d; size = Holes[i].z; }
    }
    float2 q = p / Unit / float2(44, 12); // The noise is made for a disk: a turn is about 4 times as long as the radius is wide.
    float2 broad = float2(Smoke.SampleLevel(Tiled, q * 0.5 + Drift, 5).y, Smoke.SampleLevel(Tiled, q * 0.5 + float2(0.43, 0.71) - Drift.yx, 5).y) - 0.5;
    float2 fine = float2(Smoke.SampleLevel(Tiled, q * 1.5 - Drift, 5).y, Smoke.SampleLevel(Tiled, q * 1.5 + float2(0.17, 0.37) + Drift.yx, 5).y) - 0.5;
    return (broad * float2(3.4, 4.6) + fine * float2(1.2, 1.3)) * smoothstep(3.4, 11, near) * size * Unit * Wild;
}

// Seconds after the impact at which a front reaches a distance, in radii of the shadow. The inverse of the radius in HoleLayer.cs.
float Arrival(float far) { return max(0, far - 0.95) / (3 + far / 1.9) / 1.45; }

// Shock waves at a point: moves it, and returns the light of the front and of the impact, and how much the gas is dimmed.
// still: the same point without the blow, which loose strands do not feel.
float3 Shocks(float2 p, inout float2 uv, inout float2 still)
{
    float3 light = 0;
    float rest = 1; // The youngest comes first. Behind its front the older ones have no say any more; added up, they would shred the picture.
    for (int i = 0; i < ShockCount; i++)
    {
        float2 d = p - Front[i].xy;
        float r = length(d), x = (r - Front[i].z) / Front[i].w;
        float rim = exp(-x * x * (x > 0 ? 90 : 30)), behind = x < 0 ? exp(1.6 * x) : rim; // Sharp outside, a long glow inside.
        // Uneven around the circle, or it would look like a drawn one.
        float angle = atan2(d.y, d.x) / 6.2831853 + Impact[i].w;
        float broad = Smoke.SampleLevel(Tiled, float2(angle, Impact[i].w), 6).y, fine = Smoke.SampleLevel(Tiled, float2(angle * 3, 0.10 * r / Impact[i].z), 2).x;
        light.x += Impact[i].x * (1.5 * rim + 0.42 * behind * (0.4 + 1.8 * fine)) * lerp(0.25, 1.75, smoothstep(0.32, 0.68, broad));
        float edge = (r - Impact[i].z) / (0.55 * Impact[i].z);
        light.y += Impact[i].y * exp(-edge * edge);
        // The blow: what the front reaches is thrown outwards, by a different amount in every direction, so that smooth strands
        // buckle; then it swings back and settles. The shadow and its ring do not move.
        float size = Impact[i].z, far = r / size, age = Burst[i].x, y = 2.7 * (age - Arrival(far));
        float around = 6.2831853 * angle; // Whole numbers of waves around the circle, twisted, so that no two strands bend alike.
        float kink = 0.5 * sin(3 * around + 1.9 * far) + 0.34 * sin(7 * around - 3.1 * far + 1) + 0.2 * sin(13 * around + 5.3 * far + 2);
        float push = y > 0 ? sin(2.1 * y) * exp(-0.75 * y) : 0;
        push *= 2.2 * size * Burst[i].w * (1 + 0.85 * kink);
        // Never past the shadow, and nowhere so steep that the picture would fold over itself.
        float room = max(0, r - 1.02 * size);
        push = push > 0 ? push * room / (push + room + 1e-5) : 0.6 * push * smoothstep(1.02, 2, far);
        // Sideways as well, which is what bends the strands that already point away from the hole.
        float side = 0.6 * sin(5 * around - 2.7 * far + 4) + 0.4 * sin(11 * around + 4.1 * far);
        float2 away = d / max(r, 1e-5);
        uv -= (away + 0.48 * side * float2(-away.y, away.x)) * push * rest * float2(1 / Aspect, 1);
        rest *= 1 - smoothstep(0, 0.5, y) * saturate(3 * Burst[i].w);
        // Before the blow the hole takes a breath: everything is drawn towards it and darkens, until the front throws it back.
        float breath = (age < 0 ? smoothstep(-0.5, 0, age) : exp(-age / 0.35)) * (1 - smoothstep(0, 0.3, y)) * smoothstep(1, 1.7, far) * exp(-max(0, far - 1.7) / 3.5);
        float2 inwards = away * breath * 0.42 * size * (1 + 0.3 * kink) * float2(1 / Aspect, 1);
        uv += inwards;
        still += inwards;
        light.z = max(light.z, 0.4 * breath);
    }
    return light;
}

float3 Composite(float2 pixel, float2 uv, bool stirred)
{
    float3 wake = stirred ? Wake.SampleLevel(Linear, uv, 0).xyz : 0;
    // The haze reaches far into empty space, where moving the mouse should change nothing.
    if (stirred) wake *= lerp(1, smoothstep(0.03, 0.25, dot(Glow.SampleLevel(Linear, uv, 0), float3(0.2126, 0.7152, 0.0722)) * GlowPower), Haze);
    uv += wake.xy * float2(1 / Aspect, 1);
    float3 shock = 0;
    float2 still = uv; // Loose strands fly with the wave and are not bent by it, nor is the glow, most of which is theirs then.
    [branch] if (ShockCount > 0)
    {
        shock = Shocks(uv * float2(Aspect, 1), uv, still);
        uv = clamp(uv, 0.001, 0.999); // There is no picture beyond the display to draw in, so its edge is stretched.
        still = clamp(still, 0.001, 0.999);
    }
    float2 frayed = uv;
    [branch] if (Wild > 0) frayed += Fray(uv * float2(Aspect, 1)) * float2(1 / Aspect, 1);
    float4 disk = Source.SampleLevel(Bordered, (frayed - Region.xy) / Region.zw, 0);
    [branch] if (AnyLoose) disk.rgb += Loose.SampleLevel(Bordered, still, 0);
    float3 glow = Glow.SampleLevel(Linear, still, 0) * GlowPower * lerp(Light, 1, 0.4);
    // Haze is light scattered many times: it loses the deep shades of the gas, and is white where it is strongest.
    float strength = dot(glow, float3(0.2126, 0.7152, 0.0722));
    float3 tone = lerp(Light, 1, 0.06 + 0.84 * strength / (strength + 0.45));
    glow = lerp(glow, tone * strength / dot(tone, float3(0.2126, 0.7152, 0.0722)) / (1 + 0.25 * strength), Haze * 0.9);
    float3 color = disk.rgb * (1 + 0.5 * wake.z);
    color += glow * lerp(1, lerp(0.3, 0.12, Haze), disk.a) * (1 + wake.z); // Little of the glow lies in front of the shadow.
    [branch] if (ShockCount > 0)
    {
        // The gas flares up where the wave passes; in empty space only the wave itself glows.
        color *= (1 - shock.z) * (1 + 3.2 * shock.x + 2.6 * shock.y);
        color += lerp(Light, 1, 0.12 + 0.3 * saturate(shock.x - 0.5)) * Power * (0.24 * shock.x + 0.35 * shock.y) * (1 - 0.9 * disk.a);
    }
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
