using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>A view along one axis of the world, named after the side of a model (whose front faces +Z) the camera sees.</summary>
public enum AxisView
{
    /// <summary>From +Z, looking along -Z.</summary>
    Front,

    /// <summary>From -Z, looking along +Z.</summary>
    Back,

    /// <summary>From +X, looking along -X.</summary>
    Right,

    /// <summary>From -X, looking along +X.</summary>
    Left,

    /// <summary>From above, looking down, with -Z up on the screen.</summary>
    Top,

    /// <summary>From below, looking up, with +Z up on the screen.</summary>
    Bottom,
}

/// <summary>Where an <see cref="EditorCamera"/> is and what it looks at, to come back to.</summary>
public readonly record struct CameraView(Double3 Target, float Distance, float Yaw, float Pitch, bool Orthographic);

/// <summary>
/// The camera the editor looks through, which is not an entity of the scene. It orbits a target point (right mouse drag), pans (middle drag), zooms toward the target (the wheel) and flies (the right
/// button with WASD): all of these move the same three things, the target, the distance to it and the two angles, so switching between them is seamless.
/// <para>
/// <b>Orthographic views.</b> The renderer draws perspective only, so <see cref="Orthographic"/> is drawn with a very narrow lens from far away (<see cref="LensDistance"/>): what is <see cref="ViewHeight"/> metres tall at
/// the target fills the view, as in the perspective view before the switch, and things nearer or further differ in size by under one part in five hundred for each view height of depth. Everything that asks "what is
/// under this pixel" uses the renderer's camera that drew it (<see cref="ApplyTo"/>), so picking and the picture agree exactly.
/// </para>
/// </summary>
public sealed class EditorCamera
{
    /// <summary>The furthest the camera tilts when it is turned by hand: short of straight up or down, where the sideways direction is lost.</summary>
    public const float MaxOrbitPitch = 1.55f;

    /// <summary>The pitch of the views from straight above and below: the last number short of a right angle, so that the camera's right still points to +X.</summary>
    public static readonly float StraightPitch = MathF.BitDecrement(MathF.PI / 2f);

    private const float LensRatio = 500f;            // how many view heights away an orthographic view is drawn from
    private const float MinLensDistance = 1000f;     // and never nearer than this, so a close-up does not turn back into perspective
    private static readonly float AxisSnapCosine = MathF.Cos(0.25f * MathF.PI / 180f);

    /// <summary>The point the camera looks at and turns around.</summary>
    public Double3 Target { get; set; } = new(0, 1, 0);

    /// <summary>How far the camera is from the target, in meters. In an orthographic view it says how much is seen (<see cref="ViewHeight"/>).</summary>
    public float Distance { get; set; } = 8f;

    /// <summary>The same convention as <see cref="Camera"/>: yaw turns left about +Y, pitch looks up when positive.</summary>
    public float Yaw { get; set; } = 0.6f;

    public float Pitch { get; set; } = -0.4f;

    public float FovDegrees { get; set; } = 60f;

    public float Near { get; set; } = 0.05f;

    public float ClusterFar { get; set; } = 1000f;

    /// <summary>Parallel projection: sizes do not shrink with distance.</summary>
    public bool Orthographic { get; set; }

    /// <summary>The place and the direction of the camera, to keep and to come back to.</summary>
    public CameraView View
    {
        get => new(Target, Distance, Yaw, Pitch, Orthographic);
        set => (Target, Distance, Yaw, Pitch, Orthographic) = value;
    }

    public Vector3 Forward => new(-MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), -MathF.Cos(Yaw) * MathF.Cos(Pitch));

    public Vector3 Right => Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));

    public Vector3 Up => Vector3.Cross(Right, Forward);

    /// <summary>How many metres the view shows from top to bottom at the distance of the target.</summary>
    public float ViewHeight => 2f * Distance * MathF.Tan(FovDegrees * MathF.PI / 360f);

    /// <summary>How far from the target an orthographic view is drawn from (see the class remarks).</summary>
    public float LensDistance => MathF.Max(ViewHeight * LensRatio, MinLensDistance);

    /// <summary>Where the picture is taken from.</summary>
    public Double3 Position => Target - (Double3)(Forward * (Orthographic ? LensDistance : Distance));

    /// <summary>The axis the camera looks along, or null for a view that is turned.</summary>
    public AxisView? Axis
    {
        get
        {
            Vector3 forward = Forward;
            foreach (AxisView view in Enum.GetValues<AxisView>())
            {
                if (Vector3.Dot(forward, DirectionOf(view)) > AxisSnapCosine)
                {
                    return view;
                }
            }

            return null;
        }
    }

    /// <summary>Puts the camera back where a new editor starts (another project was opened).</summary>
    public void Reset()
    {
        Target = new Double3(0, 1, 0);
        Distance = 8f;
        Yaw = 0.6f;
        Pitch = -0.4f;
        Orthographic = false;
    }

    /// <summary>The direction the camera looks in for an axis view.</summary>
    public static Vector3 DirectionOf(AxisView view) => view switch
    {
        AxisView.Front => -Vector3.UnitZ,
        AxisView.Back => Vector3.UnitZ,
        AxisView.Right => -Vector3.UnitX,
        AxisView.Left => Vector3.UnitX,
        AxisView.Top => -Vector3.UnitY,
        _ => Vector3.UnitY,
    };

    /// <summary>Looks along an axis, at the same target from the same distance.</summary>
    public void Look(AxisView view)
    {
        (Yaw, Pitch) = view switch
        {
            AxisView.Front => (0f, 0f),
            AxisView.Back => (MathF.PI, 0f),
            AxisView.Right => (MathF.PI / 2f, 0f),
            AxisView.Left => (-MathF.PI / 2f, 0f),
            AxisView.Top => (0f, -StraightPitch),
            _ => (0f, StraightPitch),
        };
    }

    /// <summary>
    /// Looks in a direction (what the view cube asks for): a direction within a quarter of a degree of an axis is that axis view, exactly; otherwise the tilt stays within <see cref="MaxOrbitPitch"/>, because
    /// nearer to straight up or down the renderer's camera no longer follows the yaw.
    /// </summary>
    public void LookAlong(Vector3 forward)
    {
        forward = Vector3.Normalize(forward);
        foreach (AxisView view in Enum.GetValues<AxisView>())
        {
            if (Vector3.Dot(forward, DirectionOf(view)) > AxisSnapCosine)
            {
                Look(view);
                return;
            }
        }

        Yaw = MathF.Atan2(-forward.X, -forward.Z);
        Pitch = Math.Clamp(MathF.Asin(Math.Clamp(forward.Y, -1f, 1f)), -MaxOrbitPitch, MaxOrbitPitch);
    }

    /// <summary>Turns around the target: radians of yaw and pitch, from a mouse drag. No movement changes nothing (a view from straight above stays one).</summary>
    public void Orbit(float deltaYaw, float deltaPitch)
    {
        if (deltaYaw == 0f && deltaPitch == 0f)
        {
            return;
        }

        Yaw += deltaYaw;
        Pitch = Math.Clamp(Pitch + deltaPitch, -MaxOrbitPitch, MaxOrbitPitch);
    }

    /// <summary>Slides the camera and its target along the view plane: <paramref name="right"/> and <paramref name="up"/> are in screens' worth of the distance (a drag of a fraction of the panel).</summary>
    public void Pan(float right, float up)
    {
        Vector3 move = (Right * -right + Up * up) * Distance;
        Target += (Double3)move;
    }

    /// <summary>Moves toward (positive) or away from the target by a fraction of the distance, never closer than a centimeter.</summary>
    public void Zoom(float amount) => Distance = MathF.Max(Distance * MathF.Pow(0.85f, amount), 0.01f);

    /// <summary>
    /// Flies: <paramref name="move"/> is x right, y up, z forward, in meters per second; the camera moves and the target goes with it. In an orthographic view forward and back zoom instead: going along the
    /// line of sight would not change the picture.
    /// </summary>
    public void Fly(Vector3 move, float seconds)
    {
        if (Orthographic)
        {
            Distance = MathF.Max(Distance - (move.Z * seconds), 0.01f);
            move.Z = 0f;
        }

        Vector3 world = Right * move.X + Vector3.UnitY * move.Y + Forward * move.Z;
        Target += (Double3)(world * seconds);
    }

    /// <summary>Looks at a sphere from where it fits in the view. <paramref name="aspect"/> is the view's width over its height: a narrow view stands further back.</summary>
    public void Frame(Double3 center, float radius, float aspect = 1f)
    {
        Target = center;
        float half = FovDegrees * MathF.PI / 360f;
        float narrow = MathF.Min(MathF.Max(aspect, 0.05f), 1f);
        float fit = Orthographic
            ? radius / (MathF.Tan(half) * narrow)                                  // half the view height times the narrow side covers the radius
            : radius / MathF.Sin(MathF.Max(MathF.Atan(MathF.Tan(half) * narrow), 0.1f));
        Distance = Math.Clamp(fit * 1.1f, 0.5f, 100000f);
    }

    /// <summary>Fills a renderer camera from this one.</summary>
    public void ApplyTo(Camera camera)
    {
        camera.Position = Position;
        camera.Yaw = Yaw;
        camera.Pitch = Pitch;
        if (Orthographic)
        {
            // The narrow lens: nothing is drawn in the first half of the way to the target, which keeps the depth buffer's precision where the scene is, and the light clusters reach past it.
            float lens = LensDistance;
            camera.VerticalFov = 2f * MathF.Atan(ViewHeight * 0.5f / lens);
            camera.Near = lens * 0.5f;
            camera.ClusterFar = (lens * 2f) + ClusterFar;
        }
        else
        {
            camera.VerticalFov = FovDegrees * MathF.PI / 180f;
            camera.Near = Near;
            camera.ClusterFar = ClusterFar;
        }
    }
}
