using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// The matrices the transform gizmo is drawn with: it works in single precision relative to <see cref="Origin"/>, so the group's pivot is placed relative to that and only differences come back
/// (<see cref="GroupTransform.PivotAfter"/>).
/// </summary>
/// <param name="Origin">The point of the world the matrices are relative to. It must stay the same for the whole of a drag.</param>
/// <param name="View">The view matrix (a rotation: the eye is at <paramref name="Origin"/>).</param>
/// <param name="Projection">The projection.</param>
/// <param name="Orthographic">Whether the projection is parallel (ImGuizmo is told).</param>
public readonly record struct GizmoView(Double3 Origin, Matrix4x4 View, Matrix4x4 Projection, bool Orthographic)
{
    /// <summary>
    /// The matrices for a gizmo at <paramref name="pivot"/> over the picture that <paramref name="camera"/> drew in a view of <paramref name="aspect"/> (width over height). For an orthographic view of the editor
    /// (a narrow lens, see <see cref="EditorCamera"/>) the gizmo gets a true parallel projection as tall as the lens sees at the pivot's depth, so it sits exactly on the pivot as drawn. Null when the pivot is
    /// not in front of an orthographic view, and there is then no gizmo to draw.
    /// </summary>
    public static GizmoView? For(Camera camera, bool orthographic, Double3 pivot, float aspect)
    {
        Matrix4x4 view = camera.View;
        if (!orthographic)
        {
            float near = MathF.Max(camera.Near, 0.01f);
            return new GizmoView(camera.Position, view, Matrix4x4.CreatePerspectiveFieldOfView(camera.VerticalFov, aspect, near, MathF.Max(2000f, near * 2f)), false);
        }

        Vector3 forward = camera.Forward;
        double depth = Double3.Dot(pivot - camera.Position, forward);
        float height = (float)(2.0 * depth * Math.Tan(camera.VerticalFov * 0.5));
        if (!(height > 0f))
        {
            return null;
        }

        // The eye stands ten view heights before the pivot: along the line of sight, where it does not change the picture, and near enough that single precision is fine.
        float reach = MathF.Max(height * 10f, 10f);
        Double3 origin = camera.Position + ((Double3)forward * (depth - reach));
        return new GizmoView(origin, view, Matrix4x4.CreateOrthographic(height * aspect, height, 0f, reach * 2f), true);
    }
}
