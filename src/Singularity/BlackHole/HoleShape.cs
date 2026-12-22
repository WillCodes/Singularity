namespace Singularity.BlackHole;

/// <summary>Proportions of a hole's picture. HeightRatio is read by HoleList.Layout in Contracts.cs.</summary>
static class HoleShape
{
    /// <summary>Height of the whole image of a hole (bent disk included) divided by the width of its disk. Measured from the picture.</summary>
    public const float HeightRatio = 0.415f;
    /// <summary>Where the disk visibly ends in the picture, in Schwarzschild radii, so DiskRadius / OuterRadius is the length of one. Measured.</summary>
    public const float OuterRadius = 15.75f;
    /// <summary>The viewer's height above the plane of the disk.</summary>
    public const float Elevation = 7f * MathF.PI / 180;
    /// <summary>How far the picture of the disk reaches from the centre, faintest gas included: sideways, up and down, in Schwarzschild radii.</summary>
    public const float Side = 17.2f, Above = 8.5f, Below = 7f;
    /// <summary>Added on every side with two holes, because each also bends the image of the other's disk.</summary>
    public const float TwinMargin = 2;
}
