namespace Weft.Rendering;

/// <summary>
/// The pipeline state a draw needs, as one number (<see cref="GpuInstance.Bucket"/>): its class (opaque, masked, blended) x whether it is drawn mirrored (its front faces are then clockwise) x
/// its cull mode (back faces culled, or double sided) x its custom material shader (none, or the n-th the frame uses). Draws of one bucket use the same pipeline and front face in every pass, so they can share a command
/// list. This is the one place that numbers them.
/// </summary>
internal static class DrawBuckets
{
    /// <summary>The buckets of one shader: 3 classes x mirrored or not x 2 cull modes.</summary>
    public const uint PerShader = 12;

    /// <summary>The bucket of a draw. <paramref name="customShader"/> is 0 for the engine's own shaders, else 1 plus the shader's number among the custom shaders of the frame.</summary>
    public static uint BucketOf(DrawClass drawClass, bool mirrored, bool doubleSided, uint customShader) =>
        (customShader * PerShader) + ((uint)drawClass * 4) + (mirrored ? 2u : 0u) + (doubleSided ? 1u : 0u);

    /// <summary>The class a bucket is for.</summary>
    public static DrawClass ClassOf(uint bucket) => (DrawClass)((bucket % PerShader) / 4);

    /// <summary>Whether a bucket is for double-sided draws.</summary>
    public static bool IsDoubleSided(uint bucket) => (bucket & 1) != 0;

    /// <summary>Whether a bucket is for draws that are mirrored: the front of their triangles is clockwise on the screen.</summary>
    public static bool IsMirrored(uint bucket) => (bucket & 2) != 0;

    /// <summary>The custom shader of a bucket (0 for none).</summary>
    public static uint CustomShaderOf(uint bucket) => bucket / PerShader;

    /// <summary>The <see cref="GpuInstance.Flags"/> of a draw.</summary>
    public static uint FlagsOf(DrawClass drawClass, bool doubleSided, bool skinned) =>
        (drawClass switch { DrawClass.Mask => GpuInstanceFlags.Mask, DrawClass.Blend => GpuInstanceFlags.Blend, _ => 0u })
        | (doubleSided ? GpuInstanceFlags.DoubleSided : 0u)
        | (skinned ? GpuInstanceFlags.Skinned : 0u);
}
