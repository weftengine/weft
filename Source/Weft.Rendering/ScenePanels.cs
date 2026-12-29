using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Rendering.Graph;

namespace Weft.Rendering;

/// <summary>Which way a flat panel in the world is turned.</summary>
public enum ScenePanelFacing : byte
{
    /// <summary>As its entity is turned: the front is the entity's +Z.</summary>
    Fixed = 0,

    /// <summary>Parallel to the screen, whatever way the entity is turned.</summary>
    Camera = 1,

    /// <summary>Turned about the world's up axis toward the camera, standing upright.</summary>
    CameraUpright = 2,
}

/// <summary>
/// A flat picture to draw in the world: a rectangle of <paramref name="Size"/> metres around <paramref name="Position"/> showing <paramref name="Picture"/>, premultiplied sRGB colours with mip levels.
/// </summary>
/// <param name="Key">What tells the panel from the others from one frame to the next (the entity's id).</param>
/// <param name="Position">Its centre.</param>
/// <param name="Rotation">The way it is turned when <paramref name="Facing"/> is <see cref="ScenePanelFacing.Fixed"/>.</param>
/// <param name="Size">Width and height in metres.</param>
/// <param name="Picture">The picture, an image of the frame's graph.</param>
/// <param name="Luminance">
/// How bright white is, in cd/m2: the panel is then part of the scene, exposed, fogged and tone mapped. 0 draws the picture's own colours over the finished image.
/// </param>
/// <param name="Facing">Which way it is turned.</param>
/// <param name="OnTop">Drawn also where the scene is in front of it.</param>
/// <param name="TwoSided">Seen from behind too.</param>
public readonly record struct ScenePanel(
    ulong Key, Double3 Position, Quaternion Rotation, Vector2 Size, ImageHandle Picture, float Luminance, ScenePanelFacing Facing, bool OnTop, bool TwoSided);

/// <summary>
/// What has panels to draw in the world (<see cref="RenderWorld.Panels"/>). The game's interface is one: the renderer does not know what is on them.
/// </summary>
public interface IScenePanels
{
    /// <summary>
    /// Adds the passes that draw the pictures that changed to <paramref name="graph"/> and lists the panels of this frame in <paramref name="into"/>, seen by <paramref name="camera"/> in an image of
    /// <paramref name="width"/> x <paramref name="height"/> pixels.
    /// </summary>
    void Prepare(RenderGraph graph, Frame frame, Camera camera, uint width, uint height, List<ScenePanel> into);
}

/// <summary>The directions of a panel in the world: what draws it and what points at it agree on them.</summary>
public static class ScenePanelAxes
{
    /// <summary>
    /// The unit vectors along the picture's width (to the right as the front is seen) and height (up), and out of its front. <paramref name="toCamera"/> goes from the panel's centre to the camera,
    /// whose own directions are the other three.
    /// </summary>
    public static (Vector3 Right, Vector3 Up, Vector3 Normal) Of(ScenePanelFacing facing, Quaternion rotation, Vector3 toCamera, Vector3 cameraForward, Vector3 cameraRight)
    {
        if (facing == ScenePanelFacing.Camera)
        {
            return (cameraRight, Vector3.Cross(cameraRight, cameraForward), -cameraForward);
        }

        if (facing == ScenePanelFacing.CameraUpright)
        {
            var flat = new Vector3(toCamera.X, 0f, toCamera.Z);
            Vector3 normal = flat.LengthSquared() > 1e-8f ? Vector3.Normalize(flat) : Vector3.UnitZ; // straight above or below: any way will do
            return (Vector3.Cross(Vector3.UnitY, normal), Vector3.UnitY, normal);
        }

        return (Vector3.Transform(Vector3.UnitX, rotation), Vector3.Transform(Vector3.UnitY, rotation), Vector3.Transform(Vector3.UnitZ, rotation));
    }
}
