using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The navigation bar shown at the top of the Hierarchy and Viewport panels while editing a prefab in isolation: lets the user jump back to the scene or an outer nested prefab, shows dirty state, and
/// provides a Save button for the active prefab stage.
/// </summary>
internal static unsafe class PrefabBreadcrumb
{
    internal static ImVec4 PrefabColor => EditorTheme.PrefabText.ToImVec4();
    internal static ImVec4 MemberColor => EditorTheme.PrefabMember.ToImVec4();

    public static void Draw(EditorContext ctx, string id)
    {
        EditorProject project = ctx.Project;
        if (!project.InPrefabMode)
        {
            return;
        }

        Gui.PushId(id);
        ImGui.PushStyleColorVec4(ImGuiCol.ChildBg, EditorTheme.PrefabBar.ToImVec4());
        float height = ImGui.GetFrameHeight() + (ImGui.GetStyle()->WindowPadding.Y * 0.5f);
        bool open;
        fixed (byte* childId = Utf8.ToZeroTerminated("##crumb"))
        {
            open = ImGui.BeginChildStr(childId, new ImVec2 { X = 0f, Y = height }, ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        }

        if (open)
        {
            if (IconUi.SmallButton(ctx.Icons, IconId.Up, "Scene"))
            {
                ExitTo(ctx, 0);
            }

            Gui.Tooltip("Exit prefab mode and return to the scene");
            var stages = project.PrefabStages;
            for (int i = 0; i < stages.Count; i++)
            {
                PrefabStageEntry stage = stages[i];
                Gui.SameLine(4f);
                Ui.Text(">");
                Gui.SameLine(4f);
                string label = stage.Dirty ? stage.DisplayName + " *" : stage.DisplayName;
                if (i < stages.Count - 1)
                {
                    if (Gui.SmallButton($"{label}##stage{i}"))
                    {
                        ExitTo(ctx, i + 1);
                    }

                    Gui.Tooltip(stage.Path);
                }
                else
                {
                    ImGui.PushStyleColorVec4(ImGuiCol.Text, PrefabColor);
                    IconUi.Inline(ctx.Icons, IconId.Prefab);
                    Ui.Text(label);
                    ImGui.PopStyleColor(1);
                    Gui.Tooltip(stage.Path);
                }
            }

            if (project.ActiveStage is { } active)
            {
                Gui.SameLine(10f);
                if (!active.CanSave)
                {
                    Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), "(read-only)");
                }
                else
                {
                    ImGui.BeginDisabled(!active.Dirty);
                    if (IconUi.SmallButton(ctx.Icons, IconId.Save, "Save"))
                    {
                        if (ctx.RequestSaveActiveStage is { } save)
                        {
                            save();
                        }
                        else if (!project.TrySaveActiveStage(out string? error))
                        {
                            ctx.Message = error;
                        }
                    }

                    ImGui.EndDisabled();
                }
            }
        }

        ImGui.EndChild();
        ImGui.PopStyleColor(1);
        Gui.PopId();
    }

    private static void ExitTo(EditorContext ctx, int targetCount)
    {
        if (ctx.RequestExitPrefabStages is { } request)
        {
            request(targetCount);
        }
        else
        {
            ctx.Project.ClosePrefabStagesTo(targetCount);
        }
    }
}
