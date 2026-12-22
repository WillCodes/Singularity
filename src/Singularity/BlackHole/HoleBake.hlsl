// Traces the light paths of the picture once. World: x right, y up, z towards the viewer, unit = one Schwarzschild radius (rs)
// of a hole of full size. All rays start parallel to -z, so a hole looks the same wherever it stands on the screen.
//
// Every hole has a disk in a plane through its centre, and all these planes are parallel. A pixel can see several places of
// several disks; they are told apart by hole and pass (1st, 2nd, 3rd and later meeting of the ray with the plane of that hole).
// Packing, per pixel of the tiles around the disks and per slice. The last slice holds a 3rd or later pass, which is the photon
// ring; the others hold the rest from front to back:
//   Position  RG16 unorm  where the ray meets the plane, from the centre of the hole, in units of its size, +-Range
//   Data      RGBA8       sqrt(density), Doppler factor / 2, radial and orbital footprint as log2
// Per pixel:
//   Index     R32         Id of the hole, 4 bits per slice from the lowest; bits 24 to 31: fraction of rays that escape (0 = shadow)
// Passes are counted whether or not there is gas, so each one is smooth across the picture and can be averaged. Every edge comes
// from the density, which is zero where a pass appears or vanishes (the horizon, infinity).
//
// QUADS: how many vectors of four holes the shader takes, or 0 for a single hole.
#include "HoleGas.hlsl"
#ifndef QUADS
#define QUADS 0
#endif
#if QUADS
#define SLOTS 6 // How many different places a pixel can tell apart.
#else
#define SLOTS 3
#endif

cbuffer Bake : register(b0)
{
    int2 Size;      // Of the picture.
    float2 Origin;  // Pixel of the point that is 0 in the world.
    float4 Tilt;    // Cosine and sine of the roll, then of the viewer's height above the disks.
    float Scale;    // Pixels per rs.
    float Step;     // Length of a step relative to the distance from the nearest hole.
    int Samples;    // Rays per pixel.
    int Slices;
    float4 Holes[12]; // Centre x, y; size: 1, or less if it is being swallowed by another; Id. Unused places are far away and have size 0.
    uint Start;     // Which group of 8x8 pixels is the first of this dispatch, counted through all tiles.
    int FirstRay;   // One dispatch traces only some of the rays of each pixel, because a pixel with many long ones would hold up
    int LastRay;    // the desktop. The sums wait in Sums for the next dispatch; the last one, where LastRay is 0, writes the result.
};

// What the rays of a pixel found, one slot per hole and pass. One more slot swallows what does not fit: an index out of range,
// even one whose result is not used, can make the GPU hang.
struct Slot { uint Key; float Total, Weight, Doppler, Order; float2 First, Mean; float3 Spread; };
struct Sum { Slot Slots[7]; int Used, Escaped, Samples; bool Ring; };

StructuredBuffer<BakeTile> Tiles : register(t0);

RWTexture2DArray<unorm float2> Position : register(u0);
RWTexture2DArray<unorm float4> Data : register(u1);
RWTexture2D<uint> Index : register(u2);
RWStructuredBuffer<Sum> Sums : register(u3);

static const float Far = 60;

#if QUADS
// The holes that this shader looks at, four in a vector, because arrays with a changing index are slow.
static float4 X[QUADS], Y[QUADS], Sizes[QUADS];
#endif

float Hash(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return frac((p.x + p.y) * p.z);
}

// The exact shape of a light path around one hole: x'' = -3/2 rs h^2 x / r^5 with h = |x cross v|.
float3 Pull(float3 x, float3 v)
{
    float3 h = cross(x, v);
    float r2 = dot(x, x);
    return x * (-1.5 * dot(h, h) / (r2 * r2 * sqrt(r2)));
}

// With several holes each point belongs to the relatively nearest ones, in shares that add up to one. Plain sums would melt a
// group into one huge shadow.
float3 Pull(float3 x, float3 v, float4 share[3])
{
#if QUADS
    float3 sum = 0;
    float v2 = dot(v, v);
    [unroll] for (int i = 0; i < QUADS; i++)
    {
        [branch] if (i > 0 && !any(share[i])) continue;
        float4 dx = x.x - X[i], dy = x.y - Y[i], r2 = dx * dx + dy * dy + x.z * x.z, along = dx * v.x + dy * v.y + x.z * v.z;
        float4 pull = share[i] * (r2 * v2 - along * along) / (r2 * r2 * sqrt(r2));
        sum += float3(dot(pull, dx), dot(pull, dy), dot(pull, x.z));
    }
    return -1.5 * sum;
#else
    return Pull(x - float3(Holes[0].xy, 0), v);
#endif
}

// Doppler factor of gas on a circular orbit: its speed against the angular momentum of the light, and the pull it climbs out of.
float Shift(float r, float momentum)
{
    r = max(r, 1.6);
    return clamp(sqrt(1 - 1.5 / r) / max(0.2, 1 + sqrt(0.5 / (r * r * r)) * momentum), 0, 2);
}

// Where disks meet, the gas belongs to the nearest hole, blended in between, and none is left close to another hole.
float Share(int hole, float r, float3 at)
{
    float sum = 1, open = 1;
#if QUADS
    [unroll] for (int i = 0; i < QUADS; i++)
    {
        float4 dx = at.x - X[i], dy = at.y - Y[i], other = sqrt(dx * dx + dy * dy + at.z * at.z) / Sizes[i];
        bool4 itself = i * 4 + int4(0, 1, 2, 3) == hole;
        float4 gap = itself ? 1 : smoothstep(1.5, 3.5, other);
        sum += dot(itself ? 0 : exp((r - other) / 2.3), 1);
        open *= gap.x * gap.y * gap.z * gap.w;
    }
#endif
    return open / sum;
}

[numthreads(8, 8, 1)]
void CSBake(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    static const uint PerRow = TileSize / 8;
    uint number = Start + group.x, tile = number / (PerRow * PerRow);
    int2 local = int2(number % PerRow, number / PerRow % PerRow) * 8 + int2(thread.xy);
    int2 pixel = Tiles[tile].Corner + local, place = int2(tile % TilesPerRow, tile / TilesPerRow) * TileSize + local;
    if (any(pixel >= Size)) return;
    float3 n = float3(-Tilt.y * Tilt.z, Tilt.x * Tilt.z, Tilt.w), U = float3(Tilt.x, Tilt.y, 0), V = cross(n, U); // V points away from the viewer.

    int i, j, k;
#if QUADS
    uint2 near = Tiles[tile].Near;
    for (i = 0; i < QUADS; i++)
    {
        uint four = near[i / 2] >> i % 2 * 16;
        float4 a = Holes[four & 15], b = Holes[four >> 4 & 15], c = Holes[four >> 8 & 15], d = Holes[four >> 12 & 15];
        X[i] = float4(a.x, b.x, c.x, d.x);
        Y[i] = float4(a.y, b.y, c.y, d.y);
        Sizes[i] = float4(a.z, b.z, c.z, d.z);
    }
#endif

    int used = 0, escaped = 0, samples = Samples;
    uint key[SLOTS + 1];
    float total[SLOTS + 1], weight[SLOTS + 1], doppler[SLOTS + 1], order[SLOTS + 1];
    float2 first[SLOTS + 1], mean[SLOTS + 1];
    float3 spread[SLOTS + 1];
    bool ring = false;
    uint sums = group.x * 64 + thread.y * 8 + thread.x;
    [unroll] for (i = 0; i <= SLOTS; i++) { key[i] = 0; total[i] = weight[i] = doppler[i] = order[i] = 0; first[i] = mean[i] = 0; spread[i] = 0; }
    [branch] if (FirstRay > 0)
    {
        used = Sums[sums].Used; escaped = Sums[sums].Escaped; samples = Sums[sums].Samples; ring = Sums[sums].Ring;
        [loop] for (i = 0; i <= SLOTS; i++)
        {
            Slot s = Sums[sums].Slots[i];
            key[i] = s.Key; total[i] = s.Total; weight[i] = s.Weight; doppler[i] = s.Doppler; order[i] = s.Order; first[i] = s.First; mean[i] = s.Mean; spread[i] = s.Spread;
        }
    }

    [loop] for (i = FirstRay; i < samples && (LastRay == 0 || i < LastRay); i++)
    {
        // Spread evenly, then bent into a tent two pixels wide: rings thinner than a pixel stay smooth lines instead of stairs.
        float2 t2 = 2 * frac(0.5 + i * float2(0.7548777, 0.5698403)) - 1, p = pixel + 0.5 + sign(t2) * (1 - sqrt(1 - abs(t2)));
        float3 x = float3((p.x - Origin.x) / Scale, (Origin.y - p.y) / Scale, Far), v = float3(0, 0, -1);
        float side = dot(x, n), travelled = 0;
        uint passes = 0; // 2 bits per hole.
        bool free = false;

        [loop] for (int steps = 0; steps < 400; steps++)
        {
            float4 share[3] = { (float4)0, (float4)0, (float4)0 };
            float distance;
#if !QUADS
            {
                float3 d = x - float3(Holes[0].xy, 0);
                distance = length(d);
                if (distance < 1) break;
                if (distance > Outer + 1 && dot(d, v) > 0) { free = true; break; } // Nothing but empty space ahead.
            }
#else
            {
                float4 r2 = 1e9, relative = 1e9, ahead = 0;
                [unroll] for (j = 0; j < QUADS; j++)
                {
                    float4 dx = x.x - X[j], dy = x.y - Y[j], d2 = dx * dx + dy * dy + x.z * x.z, inverse = Sizes[j] * Sizes[j] / d2;
                    r2 = min(r2, d2);
                    relative = min(relative, 1 / inverse);
                    ahead = max(ahead, Sizes[j] > 0 && (inverse * (Outer + 1) * (Outer + 1) >= 1 || dx * v.x + dy * v.y + x.z * v.z <= 0));
                    share[j] = inverse;
                }
                float nearest = min(min(relative.x, relative.y), min(relative.z, relative.w)), sum = 0;
                if (nearest < 1) break;
                if (!any(ahead) || x.z * v.z > 0 && abs(x.z) > Outer + 1) { free = true; break; }
                [unroll] for (j = 0; j < QUADS; j++) { float4 near = saturate(share[j] * nearest * 1.1 - 0.1); share[j] = near * near; sum += dot(near, near); }
                [unroll] for (j = 0; j < QUADS; j++) share[j] *= Sizes[j] / sum;
                distance = sqrt(min(min(r2.x, r2.y), min(r2.z, r2.w)));
            }
#endif

            float t = Step * distance / length(v); // Runge-Kutta, with steps in proportion to the distance.
            float3 a1 = Pull(x, v, share);
            float3 v2 = v + a1 * t / 2, a2 = Pull(x + v * t / 2, v2, share);
            float3 v3 = v + a2 * t / 2, a3 = Pull(x + v2 * t / 2, v3, share);
            float3 v4 = v + a3 * t, a4 = Pull(x + v3 * t, v4, share);
            float3 x1 = x + (v + 2 * v2 + 2 * v3 + v4) * t / 6, v1 = v + (a1 + 2 * a2 + 2 * a3 + a4) * t / 6;
            float side1 = dot(x1, n);

            bool circled = false;
            uint met = 0; // One bit per hole whose plane lies between the ends of the step.
#if !QUADS
            met = (side - dot(float3(Holes[0].xy, 0), n)) * (side1 - dot(float3(Holes[0].xy, 0), n)) <= 0 && side != side1;
#else
            [unroll] for (j = 0; j < QUADS; j++)
            {
                float4 plane = X[j] * n.x + Y[j] * n.y;
                met |= dot((side - plane) * (side1 - plane) <= 0 && side != side1 ? uint4(1, 2, 4, 8) : 0, 1) << 4 * j;
            }
#endif
            [loop] for (; met != 0; met &= met - 1)
            {
                j = firstbitlow(met);
#if QUADS
                uint hole = near[j / 8] >> j % 8 * 4 & 15;
#else
                uint hole = 0;
#endif
                float3 center = float3(Holes[hole].xy, 0), d = x - center;
                float size = Holes[hole].z, plane = dot(center, n), s0 = side - plane, s1 = side1 - plane;
                uint turn = passes >> 2 * j & 3;
                if (turn < 3) passes += 1u << 2 * j;
                // After the 3rd pass around the same hole everything is too fine to see, and endless circling makes a bake stutter.
                circled = circled || turn == 2 && length(d) < 5 * size;
                if (QUADS > 0 && length(d) > Outer * size + 1.5 * Step * distance) continue;
                // Where the step meets the plane: the root of the cubic through both ends.
                float m0 = dot(v, n) * t, m1 = dot(v1, n) * t, c2 = 3 * (s1 - s0) - 2 * m0 - m1, c3 = 2 * (s0 - s1) + m0 + m1;
                float s = s0 / (s0 - s1);
                [unroll] for (k = 0; k < 3; k++)
                {
                    float slope = m0 + s * (2 * c2 + 3 * c3 * s);
                    if (abs(slope) > 1e-6) s = saturate(s - (s0 + s * (m0 + s * (c2 + s * c3))) / slope);
                }
                float3 hit = x + s * (v * t + s * (3 * (x1 - x) - (2 * v + v1) * t + s * (2 * (x - x1) + (v + v1) * t)));
                float2 q = float2(dot(hit - center, U), dot(hit - center, V)) / size;
                float r = length(q), density = Density(r);
                if (density > 0) density *= Share(j, r, hit);
                if (density <= 0) continue;

                uint name = hole * 4 + min(turn, 2);
#if QUADS
                [loop] for (k = 0; k < used; k++) if (key[k] == name) break;
#else
                k = min(turn, 2);
#endif
                if (weight[k] == 0) { used = min(max(used, k + 1), SLOTS); key[k] = name; first[k] = q; }
                float2 away = q - first[k];
                total[k] += density;
                // The 4th and later passes lie on other sides of the hole. Averaging those places would give nonsense, so they
                // only decide where nothing else does.
                density *= turn > 2 ? 0.001 : 1;
                weight[k] += density;
                doppler[k] += density * Shift(r, dot(cross(d, v), n) / size);
                order[k] += density * (travelled + s * t);
                mean[k] += density * away;
                spread[k] += density * float3(away * away, away.x * away.y);
                ring = ring || turn > 1;
            }
#if QUADS
            if (circled) break;
#endif
            x = x1; v = v1; side = side1; travelled += t;
        }
        // The photon ring and the edge of the shadow are finer than 1/16 pixel: trace many more rays there.
        if (i == Samples - 1 && (ring || escaped > 0 && escaped < i)) samples = Samples * (QUADS > 1 ? 3 : 5);
        if (free) escaped++;
    }

    [branch] if (LastRay > 0)
    {
        [loop] for (i = 0; i <= SLOTS; i++)
        {
            Slot s = { key[i], total[i], weight[i], doppler[i], order[i], first[i], mean[i], spread[i] };
            Sums[sums].Slots[i] = s;
        }
        Sums[sums].Used = used; Sums[sums].Escaped = escaped; Sums[sums].Samples = samples; Sums[sums].Ring = ring;
        return;
    }

    // Too many for the slices: leave out the faintest.
    int plain = 0;
    [loop] for (k = 0; k < used; k++) plain += (key[k] & 3) < 2;
    [loop] for (i = plain - (Slices - 1); i > 0; i--)
    {
        int least = 0;
        float low = 1e9;
        [loop] for (k = 0; k < used; k++) if ((key[k] & 3) < 2 && total[k] > 0 && total[k] < low) { least = k; low = total[k]; }
        total[least] = 0;
    }
    float dither = Hash(float3(pixel, 7)) - 0.5; // 8 bits would show as steps in the faint outer disk.
    uint index = uint(round(255.0 * escaped / samples)) << 24;
    [loop] for (int slice = 0; slice < Slices; slice++)
    {
        int3 to = int3(place, slice);
        int next = 0;
        float best = 1e9;
        [loop] for (k = 0; k < used; k++)
        {
            if (total[k] == 0 || ((key[k] & 3) == 2) != (slice == Slices - 1)) continue;
            // Disks in the same plane are met at the same moment; the small addition keeps their order the same everywhere.
            float rank = slice == Slices - 1 ? -total[k] : order[k] / weight[k] + 0.02 * (key[k] >> 2);
            if (rank < best) { next = k; best = rank; }
        }
        if (best == 1e9) { Position[to] = 0.5; Data[to] = 0; continue; }
        float w = weight[next];
        float2 m = mean[next] / w, q = first[next] + m, o = normalize(q + 1e-5);
        float3 c = max(spread[next] / w - float3(m * m, m.x * m.y), float3(0, 0, -1e9));
        // Variance along the radius and along the orbit; the tent has sqrt(1/6) pixel of standard deviation.
        float2 width = sqrt(6 * max(0, float2(c.x * o.x * o.x + c.y * o.y * o.y + 2 * c.z * o.x * o.y, c.x * o.y * o.y + c.y * o.x * o.x - 2 * c.z * o.x * o.y)));
        float4 hole = Holes[key[next] >> 2];
        width = max(width, 1 / (Scale * hole.z));
        Position[to] = saturate(q / Range * 0.5 + 0.5);
        Data[to] = saturate(float4(sqrt(total[next] / samples) + dither / 255, doppler[next] / w / 2, (log2(width) + 8) / 12));
        index |= uint(hole.w) << 4 * slice;
        total[next] = 0;
    }
    Index[place] = index;
}
