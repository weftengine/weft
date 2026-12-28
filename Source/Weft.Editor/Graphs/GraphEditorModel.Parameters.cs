using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

// The parameters of an animation graph: they are the file's, whatever level is edited, and conditions and blends at every level name them.
public sealed partial class GraphEditorModel
{
    private const string ParameterProperty = "param";

    private void PushParameters(GraphDocument root, string? gesture = null) => PushRoot(root, gesture, isOfLevel: false);

    /// <summary>Adds a parameter of <paramref name="type"/> with a name that no other has (one undo step).</summary>
    /// <returns>Its place in <see cref="GraphDocument.Parameters"/> of <see cref="Root"/>, or -1 when it cannot be.</returns>
    public int AddParameter(GraphParameterType type)
    {
        if (ReadOnly || Root.Format != AssetFormats.AnimationGraph || Root.Parameters.Count >= GraphDocument.MaxParameters)
        {
            return -1;
        }

        string stem = type switch { GraphParameterType.Boolean => "flag", GraphParameterType.Trigger => "trigger", _ => "value" };
        string name = stem;
        for (int number = 2; Root.FindParameter(name) is not null; number++)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{stem}{number}");
        }

        PushParameters(Root with { Parameters = [.. Root.Parameters, new GraphParameter(name, type)] });
        return Root.Parameters.Count - 1;
    }

    /// <summary>Gives the parameter at <paramref name="index"/> another name, in every condition and blend that names it too, at every level of the file (one undo step).</summary>
    public bool RenameParameter(int index, string name, out string? error)
    {
        ArgumentNullException.ThrowIfNull(name);
        error = null;
        name = name.Trim();
        if (ReadOnly || (uint)index >= (uint)Root.Parameters.Count || Root.Parameters[index].Name == name)
        {
            return false;
        }

        if (name.Length is 0 or > GraphDocument.MaxNameLength || name.Any(char.IsControl))
        {
            error = $"A name has 1 to {GraphDocument.MaxNameLength} characters.";
            return false;
        }

        if (Root.FindParameter(name) is not null)
        {
            error = $"There is a parameter '{name}' already.";
            return false;
        }

        string old = Root.Parameters[index].Name;
        GraphDocument next = Rewrite(
            Root,
            property => property.Name == ParameterProperty && property.Value == old ? GraphProperty.Text(ParameterProperty, name) : property,
            condition => condition.Parameter == old ? condition with { Parameter = name } : condition);
        PushParameters(next with { Parameters = [.. Root.Parameters.Select((p, i) => i == index ? p with { Name = name } : p)] });
        return true;
    }

    /// <summary>
    /// Has the parameter at <paramref name="index"/> hold a <paramref name="type"/> (one undo step). What it starts as is kept where it can be, and conditions that ask something the new type cannot answer (more than 0.5 of a yes or no) ask what
    /// a new condition would.
    /// </summary>
    public bool SetParameterType(int index, GraphParameterType type)
    {
        if (ReadOnly || (uint)index >= (uint)Root.Parameters.Count || Root.Parameters[index].Type == type)
        {
            return false;
        }

        GraphParameter old = Root.Parameters[index];
        GraphParameter parameter = old with { Type = type, Value = StartAs(type, old.Value) };
        bool keeps = IsNumber(old.Type) && IsNumber(type);
        GraphDocument next = keeps ? Root : Rewrite(
            Root,
            static property => property,
            condition => condition.Parameter != old.Name || (type == GraphParameterType.Boolean && old.Type == GraphParameterType.Trigger) ? condition : AnimationGraphText.NewCondition(parameter));
        PushParameters(next with { Parameters = [.. Root.Parameters.Select((p, i) => i == index ? parameter : p)] });
        return true;
    }

    /// <summary>Sets what the parameter at <paramref name="index"/> is until a script sets it. With <paramref name="merge"/> it is one undo step with the others of the same gesture, as <see cref="SetProperty"/>.</summary>
    public bool SetParameterValue(int index, float value, bool merge = false)
    {
        if (ReadOnly || (uint)index >= (uint)Root.Parameters.Count || !float.IsFinite(value))
        {
            return false;
        }

        GraphParameter old = Root.Parameters[index];
        string text = StartAs(old.Type, AnimationGraphText.Number(value));
        if (text == old.Value)
        {
            return false;
        }

        PushParameters(Root with { Parameters = [.. Root.Parameters.Select((p, i) => i == index ? old with { Value = text } : p)] }, merge ? $"parameter:{index}" : null);
        return true;
    }

    /// <summary>Removes the parameter at <paramref name="index"/> (one undo step). What names it stays as it is, and the graph does not compile until that asks for another one: see <see cref="UsesOf"/>.</summary>
    public bool RemoveParameter(int index)
    {
        if (ReadOnly || (uint)index >= (uint)Root.Parameters.Count)
        {
            return false;
        }

        PushParameters(Root with { Parameters = [.. Root.Parameters.Where((_, i) => i != index)] });
        return true;
    }

    /// <summary>Moves the parameter at <paramref name="index"/> by <paramref name="places"/> in the list (one undo step).</summary>
    public bool MoveParameter(int index, int places)
    {
        int to = index + places;
        if (ReadOnly || places == 0 || (uint)index >= (uint)Root.Parameters.Count || (uint)to >= (uint)Root.Parameters.Count)
        {
            return false;
        }

        var parameters = Root.Parameters.ToList();
        GraphParameter moved = parameters[index];
        parameters.RemoveAt(index);
        parameters.Insert(to, moved);
        PushParameters(Root with { Parameters = parameters });
        return true;
    }

    /// <summary>How many conditions and blends of the file name the parameter <paramref name="name"/>.</summary>
    public int UsesOf(string name)
    {
        return In(Root);

        int In(GraphDocument document) =>
            document.Transitions.Sum(t => t.Conditions.Count(c => c.Parameter == name))
            + document.Nodes.Sum(n => (n.FindProperty(ParameterProperty)?.Value == name ? 1 : 0) + (n.Inner is { } inner ? In(inner) : 0));
    }

    private static bool IsNumber(GraphParameterType type) => type is GraphParameterType.Number or GraphParameterType.Integer;

    // What a parameter starts as, as the file writes it: nothing for 0 and no.
    private static string StartAs(GraphParameterType type, string text)
    {
        _ = AnimationGraphCompiler.TryValue(text, out float value);
        return type switch
        {
            GraphParameterType.Trigger => "",
            GraphParameterType.Boolean => value != 0f ? "true" : "",
            GraphParameterType.Integer => MathF.Round(value) is not 0f and var whole ? AnimationGraphText.Number(whole) : "",
            _ => value != 0f ? AnimationGraphText.Number(value) : "",
        };
    }

    // The graph and those inside its nodes, with each property and condition replaced. What nothing changes in stays the same object.
    private static GraphDocument Rewrite(GraphDocument document, Func<GraphProperty, GraphProperty> property, Func<GraphCondition, GraphCondition> condition)
    {
        IReadOnlyList<GraphNode> nodes = Each(document.Nodes, node =>
        {
            IReadOnlyList<GraphProperty> properties = Each(node.Properties, property);
            GraphDocument? inner = node.Inner is null ? null : Rewrite(node.Inner, property, condition);
            return ReferenceEquals(properties, node.Properties) && ReferenceEquals(inner, node.Inner) ? node : node with { Properties = properties, Inner = inner };
        });
        IReadOnlyList<GraphTransition> transitions = Each(document.Transitions, transition =>
        {
            IReadOnlyList<GraphCondition> conditions = Each(transition.Conditions, condition);
            return ReferenceEquals(conditions, transition.Conditions) ? transition : transition with { Conditions = conditions };
        });
        return ReferenceEquals(nodes, document.Nodes) && ReferenceEquals(transitions, document.Transitions) ? document : document with { Nodes = nodes, Transitions = transitions };
    }

    private static IReadOnlyList<T> Each<T>(IReadOnlyList<T> items, Func<T, T> change)
        where T : class
    {
        T[]? changed = null;
        for (int i = 0; i < items.Count; i++)
        {
            T item = change(items[i]);
            if (!ReferenceEquals(item, items[i]))
            {
                changed ??= [.. items];
                changed[i] = item;
            }
        }

        return changed ?? items;
    }
}
