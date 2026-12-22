// The shape of the disk, shared by the bake and the frame shaders. Unit: rs.
static const float Inner = 2.9, Outer = 16; // Fades out completely here; see HoleShape.OuterRadius.

// How opaque the gas is, with soft edges on both sides.
float Density(float r)
{
    float rise = smoothstep(Inner, Inner + 0.9, r), fall = saturate((Outer - r) / (Outer - 9));
    return rise * fall * fall * (3 - 2 * fall);
}

// Two disks lie in one plane and share it: the gas belongs to the nearer hole. 1 = first hole, 0 = second, blended in between.
float Share(float2 q, float2 holes)
{
    float gap = abs(holes.y - holes.x);
    if (gap == 0) return 1;
    return smoothstep(-1, 1, (length(q - float2(holes.y, 0)) - length(q - float2(holes.x, 0))) / clamp(gap * 0.6, 0.5, 7));
}
