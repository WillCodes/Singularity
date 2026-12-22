// Traces the light paths of the picture once. World: x right, y up, z towards the viewer, unit = one Schwarzschild radius (rs).
// All rays start parallel to -z, so a hole looks the same wherever it stands on the screen.
//
// Packing, per pixel of the region around the disks and per slice (1st, 2nd, 3rd and later passes through the disk plane):
//   Position  RG16 unorm  where the ray meets the plane, along the axes U and V, from the point Origin, +-Range
//   Data      RGBA8       sqrt(density), Doppler factor / 2, radial and orbital footprint as log2
// The plane passes are counted whether or not there is gas, so each slice is smooth across the picture and can be averaged and
// filtered. Every edge comes from the density, which is zero where a pass appears or vanishes (the horizon, infinity).
// Per pixel of the whole picture:
//   Sky       RGBA8       sqrt(bent stars), fraction of rays that escape (0 = shadow)
#include "HoleGas.hlsl"

cbuffer Bake : register(b0)
{
    int4 Region;    // The part of the picture that has slices: x, y, width, height.
    int2 Tile;      // First pixel of this dispatch.
    int2 Size;      // Of the picture.
    float2 Origin;  // Pixel of the point halfway between the holes.
    float Scale;    // Pixels per rs.
    int Samples;    // Rays per pixel inside the region.
    float4 Tilt;    // Cosine and sine of the roll, then of the viewer's height above the disk.
    float2 Holes;   // Position of the holes along U; equal if there is one.
    float Range;
    float StarSize; // Pixels.
    float StarPower;
    float Step;     // Length of a step relative to the distance from the nearest hole.
};

RWTexture2DArray<unorm float2> Position : register(u0);
RWTexture2DArray<unorm float4> Data : register(u1);
RWTexture2D<unorm float4> Sky : register(u2);

static const float Far = 60;

float3 Hash(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return frac((p.xxy + p.yxx) * p.zyx);
}

// Stars sit in the cells of a grid on a cube around the viewer. `texel` is the angle of one pixel.
float3 Stars(float3 d, float texel)
{
    float3 a = abs(d);
    float face = a.z >= max(a.x, a.y) ? 0 : a.x >= a.y ? 1 : 2;
    float3 q = face == 0 ? d.xyz : face == 1 ? d.yzx : d.zxy;
    float2 uv = q.xy / abs(q.z);
    face = face * 2 + (q.z > 0);
    float3 sum = 0;
    for (int layer = 0; layer < 3; layer++)
    {
        float cells = layer == 0 ? 7 : layer == 1 ? 22 : 45;
        float2 g = uv * cells, cell = floor(g);
        float3 h = Hash(float3(cell + 100, face * 17 + layer * 5 + 3)), k = Hash(float3(cell + 300, face * 13 + layer * 7 + 1));
        if (k.z > 0.42) continue;
        float2 away = (g - cell - 0.15 - 0.7 * h.xy) / (cells * texel);
        float magnitude = h.z * h.z * h.z;
        float size = StarSize * (layer == 0 ? 1.1 + 0.5 * magnitude : 0.9);
        float power = layer == 0 ? 0.35 + 0.9 * magnitude : layer == 1 ? 0.08 + 0.35 * magnitude : 0.03 + 0.09 * magnitude;
        float3 tone = lerp(lerp(float3(1, 0.80, 0.62), 1, saturate(k.x * 2)), float3(0.68, 0.82, 1), saturate(k.x * 2 - 1));
        sum += tone * power * StarPower * exp(-dot(away, away) / (size * size));
    }
    return sum;
}

float3 HoleAt(float u) { return float3(u * Tilt.x, u * Tilt.y, 0); }

// The exact shape of a light path around one hole: x'' = -3/2 rs h^2 x / r^5 with h = |x cross v|. Two holes: the sum of both.
float3 Pull(float3 x, float3 v, float3 c)
{
    x -= c;
    float3 h = cross(x, v);
    float r2 = dot(x, x);
    return x * (-1.5 * dot(h, h) / (r2 * r2 * sqrt(r2)));
}
float3 Acceleration(float3 x, float3 v, float3 a, float3 b, bool two) { return Pull(x, v, a) + (two ? Pull(x, v, b) : 0); }

// Doppler factor of gas on a circular orbit: its speed against the angular momentum of the light, and the pull it climbs out of.
float Shift(float r, float momentum)
{
    r = max(r, 1.6);
    return clamp(sqrt(1 - 1.5 / r) / max(0.2, 1 + sqrt(0.5 / (r * r * r)) * momentum), 0, 2);
}

[numthreads(8, 8, 1)]
void CSBake(uint3 id : SV_DispatchThreadID)
{
    int2 pixel = Tile + int2(id.xy);
    if (any(pixel >= Size)) return;
    int2 local = pixel - Region.xy;
    bool inside = all(local >= 0) && all(local < Region.zw);
    bool close = min(distance(pixel, Origin + HoleAt(Holes.x).xy * float2(Scale, -Scale)), distance(pixel, Origin + HoleAt(Holes.y).xy * float2(Scale, -Scale))) < (Outer + 3) * Scale;
    int samples = inside && close ? Samples : max(2, Samples * 3 / 8); // Only stars out there.

    float3 n = float3(-Tilt.y * Tilt.z, Tilt.x * Tilt.z, Tilt.w), U = float3(Tilt.x, Tilt.y, 0), V = cross(n, U); // V points away from the viewer.
    float3 a = HoleAt(Holes.x), b = HoleAt(Holes.y);
    bool two = Holes.x != Holes.y;
    float texel = 0.9 / Size.y;

    float total[3] = { 0, 0, 0 }, weight[3] = { 0, 0, 0 }, doppler[3] = { 0, 0, 0 };
    float2 first[3] = { (float2)0, (float2)0, (float2)0 }, mean[3] = { (float2)0, (float2)0, (float2)0 };
    float3 spread[3] = { (float3)0, (float3)0, (float3)0 };
    float4 sky = 0;

    [loop] for (int i = 0; i < samples; i++)
    {
        // Spread evenly, then bent into a tent two pixels wide: rings thinner than a pixel stay smooth lines instead of stairs.
        float2 t2 = 2 * frac(0.5 + i * float2(0.7548777, 0.5698403)) - 1, p = pixel + 0.5 + sign(t2) * (1 - sqrt(1 - abs(t2)));
        float3 x = float3((p.x - Origin.x) / Scale, (Origin.y - p.y) / Scale, Far), v = float3(0, 0, -1);
        float side = dot(x, n);
        int passes = 0;
        bool escaped = false;

        [loop] for (int steps = 0; steps < 400; steps++)
        {
            float3 da = x - a, db = x - b;
            float r2 = min(dot(da, da), dot(db, db));
            if (r2 < 1) break;
            if (r2 > Far * Far && dot(dot(da, da) < dot(db, db) ? da : db, v) > 0) { escaped = true; break; }
            float t = Step * sqrt(r2 / dot(v, v)); // Runge-Kutta, with steps in proportion to the distance.
            float3 a1 = Acceleration(x, v, a, b, two);
            float3 v2 = v + a1 * t / 2, a2 = Acceleration(x + v * t / 2, v2, a, b, two);
            float3 v3 = v + a2 * t / 2, a3 = Acceleration(x + v2 * t / 2, v3, a, b, two);
            float3 v4 = v + a3 * t, a4 = Acceleration(x + v3 * t, v4, a, b, two);
            float3 x1 = x + (v + 2 * v2 + 2 * v3 + v4) * t / 6, v1 = v + (a1 + 2 * a2 + 2 * a3 + a4) * t / 6;
            float side1 = dot(x1, n);
            if (inside && side * side1 <= 0 && side != side1)
            {
                // Where the step meets the plane: the root of the cubic through both ends.
                float m0 = dot(v, n) * t, m1 = dot(v1, n) * t, c2 = 3 * (side1 - side) - 2 * m0 - m1, c3 = 2 * (side - side1) + m0 + m1;
                float s = side / (side - side1);
                for (int k = 0; k < 3; k++)
                {
                    float slope = m0 + s * (2 * c2 + 3 * c3 * s);
                    if (abs(slope) > 1e-6) s = saturate(s - (side + s * (m0 + s * (c2 + s * c3))) / slope);
                }
                float3 hit = x + s * (v * t + s * (3 * (x1 - x) - (2 * v + v1) * t + s * (2 * (x - x1) + (v + v1) * t)));
                float2 q = float2(dot(hit, U), dot(hit, V));
                float share = Share(q, Holes), ra = length(q - float2(Holes.x, 0)), rb = length(q - float2(Holes.y, 0));
                float density = lerp(Density(rb), Density(ra), share);
                if (density > 0)
                {
                    float g = lerp(Shift(rb, dot(cross(db, v), n)), Shift(ra, dot(cross(da, v), n)), share);
                    int slot = min(passes, 2);
                    if (weight[slot] == 0) first[slot] = q;
                    float2 d = q - first[slot];
                    total[slot] += density;
                    // The 4th and later passes lie on other sides of the hole. Averaging those places would give nonsense, so they
                    // only decide where nothing else does.
                    density *= passes > 2 ? 0.001 : 1;
                    weight[slot] += density;
                    doppler[slot] += density * g;
                    mean[slot] += density * d;
                    spread[slot] += density * float3(d * d, d.x * d.y);
                }
                passes++;
            }
            x = x1; v = v1; side = side1;
        }
        // The photon ring and the edge of the shadow are finer than 1/16 pixel: trace many more rays there.
        if (i == Samples - 1 && inside && close && (weight[2] > 0 || sky.a > 0 && sky.a < i)) samples = Samples * 5;
        if (escaped) sky += float4(Stars(normalize(normalize(v) + float3(p.x - Size.x * 0.5, Size.y * 0.5 - p.y, 0) * texel), texel), 1);
    }

    sky /= samples;
    Sky[pixel] = float4(sqrt(saturate(sky.rgb / 2)), sky.a);
    if (!inside) return;
    float dither = Hash(float3(pixel, 7)).x - 0.5; // 8 bits would show as steps in the faint outer disk.
    for (int slot = 0; slot < 3; slot++)
    {
        float w = weight[slot];
        if (w == 0) { Position[int3(local, slot)] = 0.5; Data[int3(local, slot)] = 0; continue; }
        float2 m = mean[slot] / w, q = first[slot] + m;
        float2 o = normalize(q - float2(Share(q, Holes) > 0.5 ? Holes.x : Holes.y, 0) + 1e-5);
        float3 c = max(spread[slot] / w - float3(m * m, m.x * m.y), float3(0, 0, -1e9));
        // Variance along the radius and along the orbit; the tent has sqrt(1/6) pixel of standard deviation.
        float2 width = sqrt(6 * max(0, float2(c.x * o.x * o.x + c.y * o.y * o.y + 2 * c.z * o.x * o.y, c.x * o.y * o.y + c.y * o.x * o.x - 2 * c.z * o.x * o.y)));
        width = max(width, 1 / Scale);
        Position[int3(local, slot)] = saturate(q / Range * 0.5 + 0.5);
        Data[int3(local, slot)] = saturate(float4(sqrt(total[slot] / samples) + dither / 255, doppler[slot] / w / 2, (log2(width) + 8) / 12));
    }
}
