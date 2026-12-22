// The shape of a disk, shared by the bake and the frame shaders. Unit: rs, the Schwarzschild radius of the hole.
static const float Inner = 2.9, Outer = 16; // Fades out completely here; see HoleShape.OuterRadius.
static const float Range = 17.2;            // The largest coordinate that Position stores.

// The textures of a bake hold only the tiles of the picture that can show a disk, packed row by row. See Bake in HoleBake.cs.
static const int TileSize = 32, TilesPerRow = 64;
struct BakeTile
{
    int2 Corner; // Its first pixel in the picture.
    uint2 Near;  // The holes that matter there, nearest first, 4 bits each.
    int2 Unused;
};

// How opaque the gas is, with soft edges on both sides.
float Density(float r)
{
    float rise = smoothstep(Inner, Inner + 0.9, r), fall = saturate((Outer - r) / (Outer - 9));
    return rise * fall * fall * (3 - 2 * fall);
}
