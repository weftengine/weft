using System;
using System.Linq;
using System.Numerics;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The top of the side panel while an animation graph is tried: the model that plays it, what holds it, how fast it goes, and what it does.</summary>
internal static unsafe class GraphTrialView
{
    private const float Tallest = 300f;

    public static void Draw(EditorContext ctx, ImGuiInspectorUi ui, ClipPreview preview, GraphTrial trial)
    {
        ui.Icons = ctx.Icons;
        float side = MathF.Min(Gui.Available.X, Gui.Scaled(Tallest));
        float left = (Gui.Available.X - side) * 0.5f;
        if (left > 0f)
        {
            Vector2 at = Gui.CursorScreen;
            ImGui.SetCursorScreenPos(Gui.V(at + new Vector2(left, 0f)));
        }

        ClipPreviewView.DrawPicture(ctx, preview, side);
        if (IconUi.IconButton(ctx.Icons, preview.Playing ? IconId.Pause : IconId.Play, "graph_play", preview.Playing ? "Pause" : "Play"))
        {
            preview.TogglePlaying();
        }

        Gui.SameLine();
        if (IconUi.IconButton(ctx.Icons, IconId.Refresh, "graph_restart", "Begin again, with the parameters as they start"))
        {
            trial.Restart();
            preview.Playing = true;
        }

        Gui.SameLine();
        ImGui.SetNextItemWidth(-1f);
        float speed = preview.Speed;
        if (Ui.SliderFloat("##graph_speed", ref speed, 0.1f, 2f, "%.2f x"))
        {
            preview.Speed = Math.Clamp(speed, 0.01f, 10f); // a number can be typed
        }

        Gui.Tooltip("How fast the preview goes");
        ClipPreviewView.DrawBody(ctx, ui, preview);
        if ((trial.Problem ?? preview.Problem) is { } problem)
        {
            ui.ErrorText(problem);
        }
        else if (preview.Body is { } body && trial.MissingFrom(preview.Clips).ToArray() is { Length: > 0 } missing)
        {
            ui.ErrorText($"{VfsPath.FileName(body)} has no clip {string.Join(", ", missing.Take(3).Select(static clip => $"'{clip}'"))}{(missing.Length > 3 ? $" and {missing.Length - 3} more" : "")}.");
        }

        if (trial.Playing is { UnknownMasks: { Count: > 0 } masks } && preview.Body is { } wearer && preview.Problem is null)
        {
            ui.ErrorText($"{VfsPath.FileName(wearer)} has no mask or joint {string.Join(", ", masks.Select(static mask => $"'{mask}'"))}: the layer does not show.");
        }

        if (trial.LastEvent is { } heard)
        {
            TransitionView.Dim($"Event {trial.Events}: {heard}");
        }

        ImGui.Spacing();
    }
}
