using System;
using System.Linq;
using System.Numerics;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Assets;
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
        ui.Thumbnails = ctx.Thumbnails;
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
            ui.ErrorText($"{VfsPath.FileName(wearer)} has no mask or joint {string.Join(", ", masks.Select(static mask => $"'{mask}'"))}: what is for it does not show.");
        }

        if (trial.Playing is not null && preview.Body is not null)
        {
            DrawAction(ctx, ui, preview, trial);
        }

        if (trial.LastEvent is { } heard)
        {
            TransitionView.Dim($"Event {trial.Events}: {heard}");
        }

        ImGui.Spacing();
    }

    // An action to play over the graph, as a script would: a clip of the model, or one of another file, and the slot.
    private static void DrawAction(EditorContext ctx, ImGuiInspectorUi ui, ClipPreview preview, GraphTrial trial)
    {
        AssetCatalog catalog = ctx.Project.Catalog;
        AssetPicker picker = catalog.PickerFor(AssetCatalog.ClipType);
        float gap = ImGui.GetStyle()->ItemInnerSpacing.X;
        string field = Gui.Field("Action", 2f * (ImGui.GetFrameHeight() + 6f + gap));
        bool isOther = VfsPath.IsVirtual(trial.ActionClip);
        string[] clips = [.. preview.Clips.Select(static clip => clip.Name), .. isOther ? [AnimationNodeView.ClipText(trial.ActionClip)] : Array.Empty<string>()];
        int chosen = isOther ? clips.Length - 1 : Array.IndexOf(clips, trial.ActionClip);
        if (Ui.Combo(field, ref chosen, clips) && chosen >= 0 && chosen < preview.Clips.Count)
        {
            trial.ActionClip = preview.Clips[chosen].Name;
        }

        Gui.Tooltip("A clip that plays once over the graph, as animation:play_action does it. A clip of another file can be dropped here");
        string? picked = null;
        if (Gui.BeginDropTarget())
        {
            picked = Gui.AcceptText("ASSET") is { } dropped ? AnimationNodeView.ClipOf(catalog, dropped) : null;
            Gui.EndDropTarget();
        }

        Gui.PushId("action");
        ImGui.SameLine(0f, gap);
        if (IconUi.IconButton(ctx.Icons, IconId.Animation, "pick_asset", "Pick a clip of another file"))
        {
            picker.Open();
            Gui.OpenMenu("pick");
        }

        trial.ActionClip = AssetPictures.DrawPicker(picker, ctx.Icons, ctx.Thumbnails) ?? picked ?? trial.ActionClip;
        ImGui.SameLine(0f, gap);
        bool plays = trial.PlayingAction is not null;
        ImGui.BeginDisabled(!plays && trial.ActionClip.Length == 0);
        if (IconUi.IconButton(ctx.Icons, plays ? IconId.Stop : IconId.Play, "play_action", plays ? "Stop the action" : "Play it over the graph"))
        {
            if (plays)
            {
                trial.StopAction();
            }
            else
            {
                trial.PlayAction();
                preview.Playing = true;
            }
        }

        ImGui.EndDisabled();
        Gui.PopId();
        if (trial.Slots.Count > 0)
        {
            string[] slots = trial.Slots.Contains("") ? [.. trial.Slots] : [.. trial.Slots, ""];
            int at = Array.IndexOf(slots, trial.ActionSlot);
            if (Ui.Combo(Gui.Field("In the slot"), ref at, [.. slots.Select(name => name.Length > 0 ? name : trial.Slots.Contains("") ? "The one with no name" : "None: over the whole pose")]) && at >= 0)
            {
                trial.ActionSlot = slots[at];
            }
        }

        if (trial.ActionProblem is { } problem)
        {
            ui.ErrorText(problem);
        }
    }
}
