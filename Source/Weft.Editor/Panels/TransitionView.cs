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

/// <summary>What the side panel of the animation graph shows of a transition: when it begins, and how it goes from one pose to the other. It also lists those of a state.</summary>
internal static unsafe class TransitionView
{
    private static readonly (TransitionCurve Curve, string Text)[] s_curves = [(TransitionCurve.Linear, "Linear"), (TransitionCurve.Smooth, "Smooth"), (TransitionCurve.EaseIn, "Slow at first"), (TransitionCurve.EaseOut, "Slow at the end")];

    private static readonly (TransitionInterrupt Interrupt, string Text)[] s_interrupts =
    [
        (TransitionInterrupt.Target, "By the next state's"),
        (TransitionInterrupt.Source, "By the last state's"),
        (TransitionInterrupt.Both, "By both states'"),
        (TransitionInterrupt.None, "By none"),
    ];

    /// <summary>The transition at <paramref name="index"/>.</summary>
    public static void Draw(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas, int index)
    {
        GraphTransition transition = model.Document.Transitions[index];
        IconUi.Inline(ctx.Icons, IconId.Next);
        Ui.Text($"{NameOf(model, transition.From)} to {NameOf(model, transition.To)}");
        Dim(OrderText(model, transition, index));
        ImGui.BeginDisabled(model.ReadOnly);

        Gui.SeparatorText("When");
        if (transition.Conditions.Count == 0 && transition.Exit is null)
        {
            Wrapped("Say when it begins: add a condition, or have it wait until the state has played.", GraphStyle.Bad);
        }

        for (int i = 0; i < transition.Conditions.Count; i++)
        {
            Gui.PushId(i);
            DrawCondition(ctx, model, index, transition, i);
            Gui.PopId();
        }

        DrawAdd(ctx, model, index, transition);
        bool waits = transition.Exit is not null;
        if (Gui.FieldCheckbox("Wait for the state", ref waits))
        {
            _ = model.SetTransition(index, transition with { Exit = waits ? 1f : null });
        }

        Gui.Tooltip("Only begins once the state has played for a while, whatever the conditions say before");
        if (transition.Exit is { } exit && Gui.DragFloat(Gui.Field("Plays"), ref exit, 0.01f, 0f, GraphDocument.MaxSeconds, "%.2f"))
        {
            _ = model.SetTransition(index, transition with { Exit = exit }, merge: true);
        }

        Gui.Tooltip("1 is the whole clip, 0.5 half of it, 2 two loops");

        Gui.SeparatorText("How");
        float duration = transition.Duration;
        if (Gui.DragFloat(Gui.Field("Duration (s)"), ref duration, 0.005f, 0f, GraphDocument.MaxSeconds, "%.2f"))
        {
            _ = model.SetTransition(index, transition with { Duration = duration }, merge: true);
        }

        int curve = Array.FindIndex(s_curves, c => c.Curve == transition.Curve);
        if (Ui.Combo(Gui.Field("Curve"), ref curve, [.. s_curves.Select(static c => c.Text)]))
        {
            _ = model.SetTransition(index, transition with { Curve = s_curves[curve].Curve });
        }

        int interrupt = Array.FindIndex(s_interrupts, c => c.Interrupt == transition.Interrupt);
        if (Ui.Combo(Gui.Field("Interrupted"), ref interrupt, [.. s_interrupts.Select(static c => c.Text)]))
        {
            _ = model.SetTransition(index, transition with { Interrupt = s_interrupts[interrupt].Interrupt });
        }

        Gui.Tooltip("Which transitions may begin before this one has ended: it then goes on from the pose of that moment");
        bool sync = transition.Sync;
        if (Gui.FieldCheckbox("In step", ref sync))
        {
            _ = model.SetTransition(index, transition with { Sync = sync });
        }

        Gui.Tooltip("The next state begins where this one is in its clip: a walk that becomes a run goes on with the same foot");
        ImGui.Spacing();
        if (IconUi.Button(ctx.Icons, IconId.Delete, "Delete the transition"))
        {
            canvas.DeleteSelection(model);
        }

        ImGui.EndDisabled();
    }

    /// <summary>The transitions that leave <paramref name="node"/>, in the order they are tried in: a click selects one, and arrows change the order.</summary>
    public static void DrawList(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas, string node)
    {
        Gui.SeparatorText("Transitions");
        IReadOnlyList<int> own = model.TransitionsFrom(node);
        if (own.Count == 0)
        {
            Wrapped("None. Pull the dot on its right side to another state.", null);
            return;
        }

        if (own.Count > 1)
        {
            Wrapped("The first whose conditions hold begins.", null);
        }

        float buttons = own.Count > 1 && !model.ReadOnly ? 2f * (ImGui.GetTextLineHeight() + (ImGui.GetStyle()->FramePadding.X * 2f) + ImGui.GetStyle()->ItemSpacing.X) : 0f;
        for (int i = 0; i < own.Count; i++)
        {
            GraphTransition transition = model.Document.Transitions[own[i]];
            Gui.PushId(i);
            string when = AnimationGraphText.When(transition, model.Root);
            fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated($"to {NameOf(model, transition.To)}: {(when.Length > 0 ? when : "no condition yet")}"))
            {
                if (ImGui.SelectableBool(label, canvas.SelectedTransition == own[i], ImGuiSelectableFlags.None, Gui.V(new System.Numerics.Vector2(Math.Max(1f, Gui.Available.X - buttons), 0f))))
                {
                    canvas.SelectTransition(own[i]);
                }
            }

            if (buttons > 0f)
            {
                Gui.SameLine();
                ImGui.BeginDisabled(i == 0);
                bool up = IconUi.IconButton(ctx.Icons, IconId.Up, "up", "Try it earlier", small: true);
                ImGui.EndDisabled();
                Gui.SameLine();
                ImGui.BeginDisabled(i == own.Count - 1);
                bool down = IconUi.IconButton(ctx.Icons, IconId.Expand, "down", "Try it later", small: true);
                ImGui.EndDisabled();
                if (up || down)
                {
                    _ = model.MoveTransition(own[i], up ? -1 : 1);
                    Gui.PopId();
                    return; // the list is another one now
                }
            }

            Gui.PopId();
        }
    }

    private static string OrderText(GraphEditorModel model, GraphTransition transition, int index)
    {
        IReadOnlyList<int> own = model.TransitionsFrom(transition.From);
        return own.Count == 1 ? "The only one from this state" : $"Number {own.TakeWhile(i => i != index).Count() + 1} of the {own.Count} from this state: the first whose conditions hold begins";
    }

    private static string NameOf(GraphEditorModel model, string id) => model.Document.FindNode(id) is { } node ? GraphEditorModel.NameOf(node) : id;

    private static void Change(GraphEditorModel model, int index, GraphTransition transition, int at, GraphCondition? condition, bool merge = false)
    {
        var conditions = transition.Conditions.ToList();
        if (condition is null)
        {
            conditions.RemoveAt(at);
        }
        else
        {
            conditions[at] = condition;
        }

        _ = model.SetTransition(index, transition with { Conditions = conditions }, merge);
    }

    // One line: the parameter, how it compares, the value, and a button that takes the condition away.
    private static void DrawCondition(EditorContext ctx, GraphEditorModel model, int index, GraphTransition transition, int at)
    {
        GraphCondition condition = transition.Conditions[at];
        IReadOnlyList<GraphParameter> parameters = model.Root.Parameters;
        int parameter = parameters.ToList().FindIndex(p => p.Name == condition.Parameter);
        float gap = ImGui.GetStyle()->ItemInnerSpacing.X;
        float room = Gui.Available.X - ImGui.GetFrameHeight() - 6f - (3f * gap);
        string[] names = [.. parameters.Select(static p => p.Name)];
        if (parameter < 0)
        {
            names = [.. names, $"{condition.Parameter} (not there)"];
            parameter = names.Length - 1;
        }

        ImGui.SetNextItemWidth(room * 0.5f);
        if (Ui.Combo("##parameter", ref parameter, names) && parameter < parameters.Count)
        {
            // Another type asks for something else.
            GraphParameterType? before = model.Root.FindParameter(condition.Parameter)?.Type;
            Change(model, index, transition, at, before == parameters[parameter].Type ? condition with { Parameter = parameters[parameter].Name } : AnimationGraphText.NewCondition(parameters[parameter]));
        }

        Gui.SameLine(gap);
        switch (model.Root.FindParameter(condition.Parameter)?.Type)
        {
            case GraphParameterType.Trigger:
                ImGui.AlignTextToFramePadding();
                Ui.Text("is set");
                break;

            case GraphParameterType.Boolean:
                int yes = AnimationGraphText.IsYes(condition) ? 0 : 1;
                ImGui.SetNextItemWidth(room * 0.5f);
                if (Ui.Combo("##value", ref yes, "is yes", "is no"))
                {
                    Change(model, index, transition, at, new GraphCondition(condition.Parameter, TransitionCompare.Equal, yes == 0 ? GraphCondition.True : "false"));
                }

                break;

            case { } type:
                int compare = AnimationGraphText.Comparisons.ToList().FindIndex(c => c.Compare == condition.Compare);
                ImGui.SetNextItemWidth(room * 0.2f);
                if (Ui.Combo("##compare", ref compare, [.. AnimationGraphText.Comparisons.Select(static c => c.Text)]))
                {
                    Change(model, index, transition, at, condition with { Compare = AnimationGraphText.Comparisons[compare].Compare });
                }

                Gui.SameLine(gap);
                bool isWhole = type == GraphParameterType.Integer;
                _ = AnimationGraphCompiler.TryValue(condition.Value, out float value);
                ImGui.SetNextItemWidth(room * 0.3f);
                if (Gui.DragFloat("##value", ref value, isWhole ? 0.1f : 0.01f, -1e6f, 1e6f, isWhole ? "%.0f" : "%.3g"))
                {
                    Change(model, index, transition, at, condition with { Value = AnimationGraphText.Number(isWhole ? MathF.Round(value) : value) }, merge: true);
                }

                break;
        }

        ImGui.SameLine(Gui.Available.X + ImGui.GetCursorPosX() - ImGui.GetFrameHeight() - 6f, 0f);
        if (IconUi.IconButton(ctx.Icons, IconId.Close, "remove", "Take the condition away"))
        {
            Change(model, index, transition, at, null);
        }
    }

    private static void DrawAdd(EditorContext ctx, GraphEditorModel model, int index, GraphTransition transition)
    {
        ImGui.BeginDisabled(transition.Conditions.Count >= GraphDocument.MaxConditions);
        if (IconUi.Button(ctx.Icons, IconId.New, "Add a condition"))
        {
            Gui.OpenPopup("add_condition");
        }

        ImGui.EndDisabled();
        if (!Gui.BeginPopup("add_condition"))
        {
            return;
        }

        if (model.Root.Parameters.Count == 0)
        {
            Ui.Text("The graph has no parameters yet.");
        }

        foreach (GraphParameter parameter in model.Root.Parameters)
        {
            if (Gui.MenuItem(parameter.Name))
            {
                _ = model.SetTransition(index, transition with { Conditions = [.. transition.Conditions, AnimationGraphText.NewCondition(parameter)] });
            }
        }

        ImGui.EndPopup();
    }

    /// <summary>A line in the colour of what is less important.</summary>
    public static void Dim(string text) => Wrapped(text, null);

    private static void Wrapped(string text, uint? color)
    {
        ImGui.PushStyleColorU32(ImGuiCol.Text, color ?? ImGui.GetColorU32Col(ImGuiCol.TextDisabled, 1f));
        ImGui.PushTextWrapPos(0f);
        Ui.Text(text);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor(1);
    }
}
