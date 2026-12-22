// Strands of gas that tear off the disks and fly into space: ribbons that follow a path in three dimensions, bent by the hole like
// all other light. They are not traced but use the formula for weak bending, which is close enough this far out.
#include "HoleFrame.hlsl"

static const float StrandPeriod = 4096, Tau = 6.2831853;
static const int Joints = 28; // Pieces of a ribbon.

float4 Random(uint a, uint b, uint c)
{
    uint h = a * 73856093u ^ b * 19349663u ^ c * 83492791u;
    uint4 v = uint4(h, h + 0x9e3779b9u, h + 0x3c6ef372u, h + 0xdaa66d2bu);
    v = (v ^ v >> 16) * 0x45d9f3bu; v = (v ^ v >> 16) * 0x45d9f3bu; v ^= v >> 16;
    return v / 4294967296.0;
}

// A place in the plane of a disk, or above it, as it is seen: in picture heights from the centre of its hole.
// gas.z becomes negative where it is so close behind the hole that a ribbon would be torn to pieces around it.
float2 Seen(float2 q, float lift, float size, inout float3 gas)
{
    float3 n = float3(-Tilt.y * Tilt.z, Tilt.x * Tilt.z, Tilt.w), U = float3(Tilt.x, Tilt.y, 0), V = cross(n, U);
    float3 at = U * q.x + V * q.y + n * lift;
    float b0 = length(at.xy), depth = max(0, -at.z);
    float bend = (b0 + sqrt(b0 * b0 + 8 * depth)) / (2 * max(b0, 1e-3));
    if (bend > 2.2) gas.z = -gas.z;
    at.xy *= bend;
    return at.xy * float2(1, -1) * size * Unit;
}

// Where a strand is s seconds after it left, in picture heights from the centre of its hole. gas: place in the plane of the disk.
float2 Path(float s, float4 b, float4 c, float size, out float3 gas)
{
    float r0 = lerp(5, 14, sqrt(b.y)), r = r0 + 0.2 * s + 0.5 * lerp(0.08, 0.62, b.w) * (0.45 + Wild) * s * s;
    // It keeps the direction of its orbit at first and turns ever more slowly the further out it is.
    float turn = Tau * b.z + 1.25 * pow(3 / r0, 1.5) * s / (1 + 0.13 * s) + 0.02 * s * sin(0.9 * s + Tau * c.y);
    float lift = (c.x * 2 - 1) * lerp(0.05, 0.3, c.z) * (0.35 + Wild) * s * s + 0.07 * s * sin(1.1 * s + Tau * c.w);
    float2 q = r * float2(cos(turn), sin(turn));
    gas = float3(q, r);
    return Seen(q, lift, size, gas);
}

void VSStrand(uint id : SV_VertexID, uint number : SV_InstanceID, out float4 position : SV_Position, out float4 along : TEXCOORD0, out nointerpolation float2 seed : SEED)
{
    uint strand = number / HoleCount;
    float4 hole = Holes[number % HoleCount], a = Random(strand, uint(hole.w), 0);
    // Each one lives for a whole fraction of StrandPeriod, 5 to 11 seconds, and then starts again somewhere else.
    float lives = floor(lerp(370, 800, a.x)), life = StrandTime * lives + a.y, age = frac(life);
    uint turn = uint(fmod(floor(life), lives));
    float4 b = Random(strand, uint(hole.w), 2 * turn + 1), c = Random(strand, uint(hole.w), 2 * turn + 2);

    float u = float(id / 2) / Joints, side = id % 2 ? 1 : -1, now = age * StrandPeriod / lives, span = lerp(1.6, 5, b.x);
    float s = max(0, now - (1 - u) * span);
    float3 gas, unused;
    float2 at = Path(s, b, c, hole.z, gas), ahead = Path(s + 0.03, b, c, hole.z, unused) - at;
    float2 across = normalize(float2(-ahead.y, ahead.x) + 1e-7);
    // Never wide for its length, or one that has just left, or flies towards the viewer, would be a blob.
    float reach = distance(Path(now, b, c, hole.z, unused), Path(max(0, now - span), b, c, hole.z, unused));
    float width = min(lerp(0.05, 0.42, a.z * a.z * a.z) * (1 + 0.12 * s) * hole.z * Unit, 0.07 * reach) * (0.35 + 0.65 * sin(3.1416 * saturate(0.1 + 0.8 * u)));
    width = max(width, 0.0011);
    float2 p = hole.xy + at + across * side * width;
    position = float4(p.x / Aspect * 2 - 1, 1 - p.y * 2, 0, 1);

    // The end that is still in the disk melts into it.
    float fade = smoothstep(0, 1.6, s) * smoothstep(0.02, 0.3, age) * pow(1 - age, 1.3) * hole.z * saturate(240 * Wild - strand); // 240: Strands in HoleLayer.cs.
    along = float4(u, side, fade * lerp(0.5, 1.9, c.w * c.w) * (gas.z > 0) * pow(7 / abs(gas.z), 0.6) * (1 - 0.4 * gas.x / gas.z), span * (0.5 + a.z));
    seed = b.xz;
}

// Torn off by a shock wave: they leave the disk as the front reaches them, shoot out in all directions and slow down.
float2 Thrown(float s, float4 b, float4 c, float strength, out float3 gas)
{
    float r0 = lerp(3.4, 11, b.x), flown = lerp(5, 30, c.y * c.y) * strength * (1 - exp(-1.7 * s)) + 1.5 * s, r = r0 + flown;
    float turn = Tau * b.y + lerp(0.15, 1, c.z) * (1 - exp(-1.3 * s)), slope = b.z * 2 - 1;
    float2 q = r * float2(cos(turn), sin(turn));
    gas = float3(q, r);
    return Seen(q, 1.3 * slope * flown + 0.25 * s * sin(5 * s + Tau * c.w), 1, gas);
}

void VSBurst(uint id : SV_VertexID, uint number : SV_InstanceID, out float4 position : SV_Position, out float4 along : TEXCOORD0, out nointerpolation float2 seed : SEED)
{
    uint shock = number / 110, strand = number % 110; // 110: BurstStrands in HoleLayer.cs.
    float4 burst = Burst[shock], a = Random(strand, uint(burst.y), 7), b = Random(strand, uint(burst.y), 8), c = Random(strand, uint(burst.y), 9);
    float3 gas, unused;
    float now = burst.x - Arrival(length(Thrown(0, b, c, burst.z, unused)) / Impact[shock].z); // Since the front was where it starts.
    float life = lerp(0.9, 2.4, c.x), age = saturate(now / life), span = lerp(0.12, 0.5, a.x) * (1 + 0.6 * now);
    now = max(0, now);

    float u = float(id / 2) / Joints, side = id % 2 ? 1 : -1, s = max(0, now - (1 - u) * span);
    float2 at = Thrown(s, b, c, burst.z, gas), ahead = Thrown(s + 0.01, b, c, burst.z, unused) - at;
    float2 across = normalize(float2(-ahead.y, ahead.x) + 1e-7);
    float reach = distance(Thrown(now, b, c, burst.z, unused), Thrown(max(0, now - span), b, c, burst.z, unused));
    float width = min(lerp(0.05, 0.5, a.z * a.z * a.z) * Unit, 0.06 * reach) * (0.35 + 0.65 * sin(3.1416 * saturate(0.1 + 0.8 * u)));
    float2 p = Front[shock].xy + at + across * side * max(width, 0.0011);
    position = float4(p.x / Aspect * 2 - 1, 1 - p.y * 2, 0, 1);
    float fade = smoothstep(0, 0.1, now) * pow(1 - age, 1.5) * smoothstep(0, 0.08, s + 0.02) * burst.z;
    along = float4(u, side, fade * lerp(0.9, 3.2, c.w * c.w) * (gas.z > 0) * pow(7 / abs(gas.z), 0.35), 4 * span + 1 + a.z);
    seed = b.zw;
}

float4 PSStrand(float4 position : SV_Position, float4 along : TEXCOORD0, nointerpolation float2 seed : SEED) : SV_Target
{
    // The same threads as in the disk, so a strand is a frayed bundle and not a line.
    float2 gas = Smoke.Sample(Tiled, float2(along.x * along.w * 0.035, along.y * 0.03) + seed);
    float v = along.y * 1.25 + (gas.y - 0.5) * 1.5;
    float body = exp(-3.2 * v * v) * smoothstep(1, 0.7, abs(along.y)) * smoothstep(0, 0.6, along.x) * smoothstep(1, 0.6, along.x);
    float heat = along.z * (0.25 + 2.4 * gas.x * gas.x);
    return float4(Ramp(heat) * body * (0.2 + 1.3 * gas.x) * Power, 0);
}
