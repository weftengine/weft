using System.Numerics;
using Weft.Reflection;

namespace Weft.UI;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>Which way a <see cref="UiPanel"/> is turned.</summary>
public enum UiPanelFacing : byte
{
    /// <summary>As the entity is turned: the front is its +Z.</summary>
    Fixed = 0,

    /// <summary>Parallel to the screen, for a name or a health bar that is read from anywhere.</summary>
    Camera = 1,

    /// <summary>Turned about the vertical toward the camera, standing upright.</summary>
    CameraUpright = 2,
}

/// <summary>
/// A document of the interface placed in the world at the entity's <see cref="Ecs.WorldTransform"/>: a screen on a wall, a sign, a health bar over a head. Its size in the world is
/// <see cref="Width"/> x <see cref="Height"/> pixels at <see cref="PixelsPerMeter"/>, times the entity's scale. Every field is made so that 0 is the usual value. See <c>Docs/manual/ui/in-the-world.md</c>.
/// </summary>
[Component]
public struct UiPanel
{
    internal const int DefaultWidth = 512;
    internal const int DefaultHeight = 256;
    internal const float DefaultPixelsPerMeter = 256f;
    private const int MostPixels = 4096;

    /// <summary>The size of the document in pixels, with the usual values where the fields say 0.</summary>
    public readonly (int Width, int Height) Pixels =>
        (Width > 0 ? System.Math.Min(Width, MostPixels) : DefaultWidth, Height > 0 ? System.Math.Min(Height, MostPixels) : DefaultHeight);

    /// <summary>The size of the panel in the world before the entity's scale, in metres.</summary>
    public readonly Vector2 SizeInMeters => new Vector2(Pixels.Width, Pixels.Height) / (PixelsPerMeter > 0f ? PixelsPerMeter : DefaultPixelsPerMeter);

    /// <summary>The document, an id from <c>ui:load_panel</c>; an inspector shows its path.</summary>
    [Property(Category = "Panel", Asset = "uidocument")]
    public uint Document;

    /// <summary>The width of the document in pixels: what its <c>body</c> is laid out in. 0 is 512.</summary>
    [Property(Category = "Panel", Min = 0, Max = 4096)]
    public int Width;

    /// <summary>The height of the document in pixels. 0 is 256.</summary>
    [Property(Category = "Panel", Min = 0, Max = 4096)]
    public int Height;

    /// <summary>How many pixels of the document make a metre. 0 is 256.</summary>
    [Property(Category = "Panel", Min = 0, Step = 1)]
    public float PixelsPerMeter;

    /// <summary>A <see cref="UiPanelFacing"/>.</summary>
    [Property(Category = "Panel", Min = 0, Max = 2, Enum = typeof(UiPanelFacing))]
    public byte Facing;

    /// <summary>
    /// How bright the panel's white is, in cd/m2 (a computer screen is about 200, a lit sign more). The panel is then part of the scene: it dims and brightens with the camera's exposure, the fog is over it and
    /// bright parts bloom. 0 is for what belongs to the interface: its colours are drawn exactly as written, over the finished picture.
    /// </summary>
    [Property(Category = "Look", Min = 0, Step = 10)]
    public float Luminance;

    /// <summary>Drawn also where walls and other things are in front of it.</summary>
    [Property(Category = "Look")]
    public bool OnTop;

    /// <summary>Seen from behind too (mirrored back, so text still reads).</summary>
    [Property(Category = "Look")]
    public bool TwoSided;

    /// <summary>How far from the camera the panel is drawn, in metres. 0 is no limit.</summary>
    [Property(Category = "Look", Min = 0, Step = 1)]
    public float MaxDistance;

    /// <summary>The player can point at it and click: the mouse, or the middle of the screen (<c>ui.aim_from_center</c>).</summary>
    [Property(Category = "Pointer")]
    public bool Interactive;

    /// <summary>How far away it can be clicked, in metres. 0 is 3.</summary>
    [Property(Category = "Pointer", Min = 0, Step = 0.1)]
    public float Reach;
}
