using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The parameters of an animation graph in its side panel, whatever is selected and whatever level is open: a row for each with its name, what it holds and what it starts as.</summary>
internal sealed unsafe class AnimationParametersView
{
    private static readonly (GraphParameterType Type, string Text, string Says)[] s_types =
    [
        (GraphParameterType.Number, "Number", "A number: how fast, how much"),
        (GraphParameterType.Integer, "Whole", "A whole number: which weapon, how many"),
        (GraphParameterType.Boolean, "Yes/no", "Yes or no until a script says otherwise: on the ground, hurt"),
        (GraphParameterType.Trigger, "Trigger", "Set by a script and taken back by the transition that uses it: a jump, a hit"),
    ];

    // The name that is being typed: the graph gets it when it is finished, as a name on the way may be another parameter's.
    private (int Index, string Text)? _typed;
    private string? _problem;

    /// <summary>Forgets what was typed: another graph is opened.</summary>
    public void Clear()
    {
        _typed = null;
        _problem = null;
    }

    /// <summary>Draws the header and, when it is open, the rows.</summary>
    public void Draw(EditorContext ctx, GraphEditorModel model)
    {
        if (!Ui.CollapsingHeader($"Parameters ({model.Root.Parameters.Count})###parameters"))
        {
            return;
        }

        Gui.PushId("parameters");
        ImGui.BeginDisabled(model.ReadOnly);
        if (model.Root.Parameters.Count == 0)
        {
            TransitionView.Dim("What scripts tell the graph: how fast the character goes, whether it jumps.");
        }

        float gap = ImGui.GetStyle()->ItemInnerSpacing.X;
        float side = ImGui.GetFrameHeight();
        float room = Gui.Available.X - side - (3f * gap);
        for (int i = 0; i < model.Root.Parameters.Count; i++)
        {
            Gui.PushId(i);
            bool changed = DrawRow(ctx, model, i, room, gap);
            Gui.PopId();
            if (changed)
            {
                break; // the list is another one now
            }
        }

        if (_problem is not null)
        {
            ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.Bad);
            ImGui.PushTextWrapPos(0f);
            Ui.Text(_problem);
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor(1);
        }

        if (IconUi.Button(ctx.Icons, IconId.New, "Add a parameter"))
        {
            Gui.OpenPopup("add_parameter");
        }

        if (Gui.BeginPopup("add_parameter"))
        {
            foreach ((GraphParameterType type, string text, string says) in s_types)
            {
                if (Gui.MenuItem(text) && model.AddParameter(type) is >= 0 and var added)
                {
                    _typed = null;
                    _problem = null;
                    _focus = added;
                }

                Gui.Tooltip(says);
            }

            Gui.EndPopup();
        }

        ImGui.EndDisabled();
        Gui.PopId();
        ImGui.Spacing();
    }

    private int _focus = -1; // the new one, whose name is typed next

    // The name, what it holds, what it starts as, and a menu. True when parameters were added, removed or moved.
    private bool DrawRow(EditorContext ctx, GraphEditorModel model, int index, float room, float gap)
    {
        GraphParameter parameter = model.Root.Parameters[index];
        string name = _typed is { } typed && typed.Index == index ? typed.Text : parameter.Name;
        ImGui.SetNextItemWidth(room * 0.42f);
        if (_focus == index)
        {
            _focus = -1;
            ImGui.SetKeyboardFocusHere(0);
        }

        if (Gui.InputText("##name", ref name, ImGuiInputTextFlags.AutoSelectAll))
        {
            _typed = (index, name);
        }

        if (ImGui.IsItemDeactivated())
        {
            _problem = null;
            if (_typed is { } done && done.Index == index && !model.RenameParameter(index, done.Text, out string? error))
            {
                _problem = error;
            }

            _typed = null;
        }

        Gui.Tooltip($"The name scripts use. {UsesText(model, parameter.Name)}");
        Gui.SameLine(gap);
        int type = Array.FindIndex(s_types, t => t.Type == parameter.Type);
        ImGui.SetNextItemWidth(room * 0.31f);
        if (Ui.Combo("##type", ref type, [.. s_types.Select(static t => t.Text)]))
        {
            _ = model.SetParameterType(index, s_types[type].Type);
        }

        Gui.Tooltip(s_types[type].Says);
        Gui.SameLine(gap);
        DrawValue(model, index, model.Root.Parameters[index], room * 0.27f);
        ImGui.SameLine(Gui.Available.X + ImGui.GetCursorPosX() - ImGui.GetFrameHeight() - 6f, 0f);
        if (IconUi.IconButton(ctx.Icons, IconId.Settings, "menu", "Move or delete"))
        {
            Gui.OpenPopup("parameter_menu");
        }

        bool changed = false;
        if (Gui.BeginPopup("parameter_menu"))
        {
            if (IconUi.MenuItem(ctx.Icons, IconId.Up, "Move up", enabled: index > 0))
            {
                changed = model.MoveParameter(index, -1);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Expand, "Move down", enabled: index < model.Root.Parameters.Count - 1))
            {
                changed = model.MoveParameter(index, 1);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete"))
            {
                changed = model.RemoveParameter(index);
            }

            Gui.Tooltip(UsesText(model, parameter.Name));
            Gui.EndPopup();
        }

        return changed;
    }

    private static string UsesText(GraphEditorModel model, string name) =>
        model.UsesOf(name) is > 0 and var uses ? $"The graph uses it in {Plural.Of(uses, "place")}." : "The graph does not use it yet.";

    private static void DrawValue(GraphEditorModel model, int index, GraphParameter parameter, float width)
    {
        _ = AnimationGraphCompiler.TryValue(parameter.Value, out float value);
        switch (parameter.Type)
        {
            case GraphParameterType.Trigger:
                break;

            case GraphParameterType.Boolean:
                bool yes = value != 0f;
                if (Gui.Checkbox("##value", ref yes))
                {
                    _ = model.SetParameterValue(index, yes ? 1f : 0f);
                }

                Gui.Tooltip("What it is until a script sets it");
                break;

            default:
                bool isWhole = parameter.Type == GraphParameterType.Integer;
                ImGui.SetNextItemWidth(width);
                if (Gui.DragFloat("##value", ref value, isWhole ? 0.1f : 0.01f, -1e6f, 1e6f, isWhole ? "%.0f" : "%.3g"))
                {
                    _ = model.SetParameterValue(index, value, merge: true);
                }

                Gui.Tooltip("What it is until a script sets it");
                break;
        }
    }
}
