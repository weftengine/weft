using System;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Thumbnails;
using Weft.Native.CImGui;

namespace Weft.Editor.Preview;

/// <summary>Draws a <see cref="ShapePreview"/>: the picture, which a drag turns, with the list of shapes in its corner.</summary>
internal static unsafe class ShapePreviewView
{
    private static readonly string[] s_shapes = ["Sphere", "Cube", "Plane"];

    /// <summary>Draws the picture in the middle of <paramref name="size"/>, and under it what there is to say when it is not there.</summary>
    public static void Draw(EditorContext ctx, ShapePreview preview, Vector2 size)
    {
        float side = MathF.Min(MathF.Min(size.X, size.Y), ThumbnailGpuSource.PreviewSize);
        Vector2 at = Gui.CursorScreen;
        ImGui.SetNextItemAllowOverlap();
        _ = Gui.InvisibleButton("##preview_image", size);
        if (ImGui.IsItemActive())
        {
            ImVec2 delta = ImGui.GetIONil()->MouseDelta;
            if (delta.X != 0f || delta.Y != 0f)
            {
                preview.Yaw += delta.X * 0.012f;
                preview.Pitch = Math.Clamp(preview.Pitch + (delta.Y * 0.012f), -1.4f, 1.4f);
                preview.Invalidate();
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }

        Gui.Tooltip("Drag to turn it.");
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), ThumbnailGpu.Background, ImGui.GetStyle()->FrameRounding, ImDrawFlags.None);
        if (preview.Texture is { } texture)
        {
            var corner = new Vector2(at.X + MathF.Round((size.X - side) * 0.5f), at.Y + MathF.Round((size.Y - side) * 0.5f));
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = texture.Index }, Gui.V(corner), Gui.V(corner + new Vector2(side, side)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        // The list lies over the picture, and the next thing under it.
        Vector2 after = Gui.CursorScreen;
        float width = Gui.Scaled(84f);
        ImGui.SetCursorScreenPos(Gui.V(at + new Vector2(size.X - width - Gui.Scaled(6f), Gui.Scaled(6f))));
        ImGui.SetNextItemWidth(width);
        int shape = (int)preview.Shape;
        if (Ui.Combo("##preview_shape", ref shape, s_shapes) && shape != (int)preview.Shape)
        {
            preview.Shape = (PreviewShape)shape;
            preview.Invalidate();
        }

        ImGui.SetCursorScreenPos(Gui.V(after));
        string? note = preview.Problem is { } problem ? problem
            : preview.Texture is not null ? null
            : ctx.ThumbnailGpu?.GetPreview() is null ? "No preview: the renderer is not available."
            : "Drawing the material...";
        if (note is not null)
        {
            ImGui.PushTextWrapPos(0f);
            EditorUi.Muted(note);
            ImGui.PopTextWrapPos();
        }
    }
}
