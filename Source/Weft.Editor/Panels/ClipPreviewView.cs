using System;
using System.Globalization;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Weft.Editor.Thumbnails;
using Weft.Host.Editing;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>Draws a <see cref="ClipPreview"/> in the inspector: the model that plays the clip, what holds it and moves it along, the model it is seen on, and the clips of the file, which are dragged from here to where one is wanted.</summary>
internal static unsafe class ClipPreviewView
{
    private const int MostRows = 8;

    public static void Draw(EditorContext ctx, ImGuiInspectorUi ui, ClipPreview preview, string path, float width)
    {
        preview.Show(path);
        DrawPicture(ctx, preview, MathF.Min(width, Gui.Scaled(ThumbnailGpuSource.PreviewSize)));
        DrawTransport(ctx, preview);
        if (preview.Way is { } way)
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
            ImGui.PushTextWrapPos(0f);
            Ui.Text(way.Text);
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor(1);
            Gui.Tooltip("What the clip moves of a character that has a RootMotion component. The import settings of the model say what stays in the pose.");
        }

        DrawBody(ctx, ui, preview);
        if (preview.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }

        Gui.SeparatorText(Plural.Of(preview.Clips.Count, "clip"));
        DrawClips(ctx, preview, path);
    }

    public static void DrawPicture(EditorContext ctx, ClipPreview preview, float side)
    {
        Vector2 at = Gui.CursorScreen;
        var size = new Vector2(side, side);
        _ = Gui.InvisibleButton("##clip_picture", size);
        if (ImGui.IsItemActive())
        {
            ImVec2 delta = ImGui.GetIONil()->MouseDelta;
            if (delta.X != 0f || delta.Y != 0f)
            {
                preview.Orbit(delta.X * -0.012f, delta.Y * 0.012f); // the model turns with the mouse
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), EditorTheme.PreviewWell, 4f, ImDrawFlags.None);
        if (preview.Picture != 0)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = preview.Picture }, Gui.V(at), Gui.V(at + size), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
            DrawWay(draw, preview, at, side);
        }
        else if (preview.Problem is null && (ctx.ThumbnailGpu?.GetPreview() is null ? "No preview: the renderer is not available." : "Reading the model...") is var note)
        {
            float text = IconUi.TextWidth(note);
            ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
            Vector2 below = Gui.CursorScreen;
            ImGui.SetCursorScreenPos(Gui.V(at + ((size - new Vector2(MathF.Min(text, side), ImGui.GetTextLineHeight())) * 0.5f)));
            Ui.Text(note);
            ImGui.SetCursorScreenPos(Gui.V(below));
            ImGui.Dummy(default);
            ImGui.PopStyleColor(1);
        }
    }

    // The way over the ground, with a point where the character is.
    private static void DrawWay(ImDrawList* draw, ClipPreview preview, Vector2 corner, float side)
    {
        if (preview.Way is not { IsStill: false } way || preview.AtRest)
        {
            return;
        }

        ImGui.ImDrawListPushClipRect(draw, Gui.V(corner), Gui.V(corner + new Vector2(side, side)), true);
        Vector2? before = null;
        foreach (Vector3 place in way.Places)
        {
            Vector2? point = preview.View.TryProject(place, out Vector2 at) ? corner + (at * side) : null;
            if (before is { } from && point is { } to)
            {
                ImGui.ImDrawListAddLine(draw, Gui.V(from), Gui.V(to), EditorTheme.AccentPacked, Gui.Scaled(2f), ImDrawFlags.None);
            }

            before = point;
        }

        if (preview.View.TryProject(way.At(preview.Time), out Vector2 here))
        {
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(corner + (here * side)), Gui.Scaled(4f), EditorTheme.AccentPacked, 12);
        }

        ImGui.ImDrawListPopClipRect(draw);
    }

    public static void DrawTransport(EditorContext ctx, ClipPreview preview)
    {
        if (IconUi.IconButton(ctx.Icons, preview.Playing ? IconId.Pause : IconId.Play, "clip_play", preview.Playing ? "Pause" : "Play"))
        {
            preview.TogglePlaying();
        }

        Gui.SameLine();
        ImGui.SetNextItemWidth(-1f);
        float time = preview.Time;
        if (Ui.SliderFloat("##clip_time", ref time, 0f, MathF.Max(preview.Duration, 0.001f), string.Create(CultureInfo.InvariantCulture, $"%.2f / {preview.Duration:0.00} s")))
        {
            preview.Playing = false; // held where it was put
            preview.Time = time;
        }

        bool loop = preview.Loop;
        if (Gui.FieldCheckbox("Loop", ref loop))
        {
            preview.Loop = loop;
        }

        float speed = preview.Speed;
        if (Ui.SliderFloat(Gui.Field("Speed"), ref speed, 0.1f, 2f, "%.2f x"))
        {
            preview.Speed = Math.Clamp(speed, 0.01f, 10f); // a number can be typed
        }
    }

    // The model the clips are seen on: found when the field is empty.
    public static void DrawBody(EditorContext ctx, ImGuiInspectorUi ui, ClipPreview preview, string label = "Seen on")
    {
        AssetCatalog catalog = ctx.Project.Catalog;
        string found = preview.Body is not { } body ? AssetFieldView.NoneText : body == preview.Path ? "The model in the file" : VfsPath.FileName(body);
        AssetFieldView view = preview.ChosenBody is { } chosen
            ? new AssetFieldView(VfsPath.FileName(chosen), chosen, false, false, true)
            : new AssetFieldView(AssetFieldView.NoneText, null, false, false, false, null, found);
        AssetFieldResult result = ui.AssetReference(label, in view, catalog.PickerFor("model"));
        switch (result.Action)
        {
            case AssetFieldAction.Clear:
                preview.ChosenBody = null;
                break;
            case AssetFieldAction.Show when preview.ChosenBody is { } shown:
                catalog.Reveal(shown);
                break;
            case AssetFieldAction.Pick or AssetFieldAction.Drop when AssetKinds.TypeOfPath(result.Path!) == "model":
                preview.ChosenBody = result.Path;
                break;
            default:
                break;
        }
    }

    private static void DrawClips(EditorContext ctx, ClipPreview preview, string path)
    {
        int rows = Math.Min(preview.Clips.Count, MostRows);
        float row = ImGui.GetTextLineHeightWithSpacing();
        if (rows == 0)
        {
            return;
        }

        if (Gui.BeginChild("##clips", new Vector2(0f, (rows * row) + ImGui.GetStyle()->ItemSpacing.Y)))
        {
            for (int i = 0; i < preview.Clips.Count; i++)
            {
                Gui.PushId(i);
                DrawClip(ctx, preview, path, i);
                Gui.PopId();
            }
        }

        Gui.EndChild();
    }

    private static void DrawClip(EditorContext ctx, ClipPreview preview, string path, int index)
    {
        AnimationClipData clip = preview.Clips[index];
        string reference = AssetPart.Join(path, clip.Name);
        Vector2 at = Gui.CursorScreen;
        float width = Gui.Available.X;
        if (Gui.Selectable("##clip", index == preview.Selected)) // the name is drawn over it: one with ## in it is no label
        {
            preview.Play(index);
        }

        if (Gui.BeginDragSource())
        {
            Gui.PayloadText(BrowserDrag.One, reference);
            Ui.Text(AssetCatalog.NameOf(reference));
            Gui.EndDragSource();
        }

        if (Gui.BeginContextMenu("clip_menu"))
        {
            if (Gui.MenuItem("Copy reference"))
            {
                ctx.Clipboard.SetText(reference);
            }

            Gui.EndPopup();
        }

        Gui.Tooltip(reference);
        string length = string.Create(CultureInfo.InvariantCulture, $"{clip.Duration:0.00} s");
        float right = IconUi.TextWidth(length) + Gui.Scaled(4f);
        ImGui.SetCursorScreenPos(Gui.V(at));
        IconUi.Inline(ctx.Icons, IconId.FileAnimationGraph);
        Vector2 name = Gui.CursorScreen;
        ImGui.PushClipRect(Gui.V(name), Gui.V(new Vector2(MathF.Max(name.X, at.X + width - right - Gui.ItemSpacing), name.Y + ImGui.GetTextLineHeightWithSpacing())), true);
        Ui.Text(clip.Name);
        ImGui.PopClipRect();
        ImGui.SetCursorScreenPos(Gui.V(new Vector2(at.X + width - right, at.Y)));
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text(length); // on the row's line, so that the next row begins under it
        ImGui.PopStyleColor(1);
    }
}
