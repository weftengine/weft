using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// Debug drawing for Luau scripts, as the global table <c>debug_draw</c>: lines and shapes that last one frame, drawn over the world. Call them every frame (from a system, or from the
/// <c>devtools.on_gui</c> function) for as long as they should show. Colors are vectors of red, green and blue from 0 to 1; without one a line is white. Positions are the world's.
/// With nowhere to draw (no renderer) the calls do nothing. The library also chooses what the picture shows, for a key of a debug build for example: <c>debug_draw.set_view("wireframe")</c>, until it is set again.
/// </summary>
[ScriptLibrary("debug_draw")]
public static partial class DebugDrawLibrary
{
    /// <summary>What the calls draw into. The host sets it, draws it each frame with the world and clears it after.</summary>
    public static DebugDraw? Target { get; set; }

    /// <summary>What <see cref="SetView"/> and the switches next to it change. The host sets it.</summary>
    public static DebugViewOptions? ViewTarget { get; set; }

    private static uint ColorOf(Value color) => color.Kind == ValueKind.Vector3
        ? DebugColor.FromVector(new Vector4(color.ToVector3(), 1f))
        : DebugColor.White;

    /// <summary>A line from one point to another.</summary>
    [Method]
    public static void Line(Vector3 from, Vector3 to, Value color = default) => Target?.Line(from, to, ColorOf(color));

    /// <summary>The edges of the box that has <c>center</c> and reaches <c>half_extents</c> from it along the axes.</summary>
    [Method]
    public static void Box(Vector3 center, Vector3 halfExtents, Value color = default) => Target?.Box(center, halfExtents, Quaternion.Identity, ColorOf(color));

    /// <summary>A sphere as three circles.</summary>
    [Method]
    public static void Sphere(Vector3 center, float radius, Value color = default) => Target?.Sphere(center, radius, ColorOf(color));

    /// <summary>A line with an arrow head at <c>to</c>.</summary>
    [Method]
    public static void Arrow(Vector3 from, Vector3 to, Value color = default) => Target?.Arrow(from, to, ColorOf(color));

    /// <summary>The three axes at a point, each <c>length</c> long: X red, Y green, Z blue.</summary>
    [Method]
    public static void Axes(Vector3 origin, float length = 1f) => Target?.Axes(origin, Quaternion.Identity, length);

    /// <summary>
    /// Chooses what the picture shows: <c>"final"</c> is the scene as the game shows it; the others show one part of how it is made, such as <c>"unlit"</c>, <c>"wireframe"</c>, <c>"lighting"</c>, <c>"normals"</c> or
    /// <c>"overdraw"</c>. <c>views</c> lists them all.
    /// </summary>
    [Method]
    public static void SetView(string name)
    {
        DebugViewInfo view = DebugViews.Find(name) ?? throw new ValueException($"there is no view named \"{name}\"; the views are {string.Join(", ", DebugViews.All.Select(info => info.Id))}");
        ViewTarget?.View = view.View;
    }

    /// <summary>The name of what the picture shows: what <c>set_view</c> was given, or what was chosen in the dev overlay or in the editor.</summary>
    [Method]
    public static string GetView() => DebugViews.Of(ViewTarget?.View ?? DebugView.None).Id;

    /// <summary>The names <c>set_view</c> takes, in the order of the editor's menu.</summary>
    [Method]
    public static string[] Views() => [.. DebugViews.All.Select(info => info.Id)];

    /// <summary>Draws a box around every mesh (what the culling tests), or stops.</summary>
    [Method]
    public static void ShowBounds(bool shown) => ViewTarget?.ShowBounds = shown;

    /// <summary>
    /// Keeps the culling and the levels of detail as they are for where the camera is now, while the camera moves on, or lets them follow the camera again. Fly away to see what was left out; the view volume of the place is
    /// drawn.
    /// </summary>
    [Method]
    public static void FreezeCulling(bool frozen) => ViewTarget?.FreezeCulling = frozen;
}
