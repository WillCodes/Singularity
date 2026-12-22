// The gas pattern, drawn once into a texture that repeats in both directions: u = one orbit, v = radius.
// R = streaks, G = broad clouds; both have a mean near 0.5.
float2 Gradient(int2 p, int2 period, uint seed)
{
    p = (p % period + period) % period;
    uint h = uint(p.x) * 73856093u ^ uint(p.y) * 19349663u ^ seed * 83492791u;
    h = (h ^ h >> 16) * 0x45d9f3bu; h = (h ^ h >> 16) * 0x45d9f3bu; h ^= h >> 16;
    float a = h * (6.2831853 / 4294967296.0);
    return float2(cos(a), sin(a));
}

// Gradient noise, about -0.7 to 0.7.
float Noise(float2 uv, int2 period, uint seed)
{
    float2 p = uv * period, f = frac(p), s = f * f * f * (f * (f * 6 - 15) + 10);
    int2 i = int2(floor(p));
    float a = dot(Gradient(i, period, seed), f), b = dot(Gradient(i + int2(1, 0), period, seed), f - float2(1, 0));
    float c = dot(Gradient(i + int2(0, 1), period, seed), f - float2(0, 1)), d = dot(Gradient(i + 1, period, seed), f - 1);
    return lerp(lerp(a, b, s.x), lerp(c, d, s.x), s.y);
}

float2 PSNoise(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    // Bending the coordinates first gives wisps instead of straight bars.
    float2 p = uv + float2(Noise(uv, int2(5, 6), 1), 0.22 * Noise(uv, int2(6, 5), 2)) * 0.12 + float2(0, 0.012) * Noise(uv, int2(24, 16), 3);
    float streaks = 0, amplitude = 1;
    int2 period = int2(5, 14);
    for (uint i = 0; i < 6; i++)
    {
        streaks += amplitude * Noise(p, period, 10 + i);
        period *= 2;
        amplitude *= 0.68;
    }
    float clouds = Noise(p, int2(4, 3), 30) + 0.5 * Noise(p, int2(9, 7), 31) + 0.25 * Noise(p, int2(19, 15), 32);
    return saturate(0.5 + float2(0.48 * streaks, 0.75 * clouds));
}
