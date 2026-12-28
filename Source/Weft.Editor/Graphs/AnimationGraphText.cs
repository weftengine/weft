using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>What a person reads for the transitions of an animation graph.</summary>
public static class AnimationGraphText
{
    /// <summary>The ways a condition compares, in the order they are offered in.</summary>
    public static IReadOnlyList<(TransitionCompare Compare, string Text)> Comparisons { get; } =
    [
        (TransitionCompare.Greater, ">"),
        (TransitionCompare.GreaterOrEqual, ">="),
        (TransitionCompare.Less, "<"),
        (TransitionCompare.LessOrEqual, "<="),
        (TransitionCompare.Equal, "="),
        (TransitionCompare.NotEqual, "!="),
    ];

    /// <summary>A number as the graph holds it: with a dot, whatever the language of the computer.</summary>
    public static string Number(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>A condition in words: <c>speed &gt; 0.1</c>, <c>grounded</c>, <c>not grounded</c>, <c>jump</c>.</summary>
    public static string Of(GraphCondition condition, GraphParameterType? type)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (type is GraphParameterType.Boolean or GraphParameterType.Trigger)
        {
            return IsYes(condition) ? condition.Parameter : $"not {condition.Parameter}";
        }

        return $"{condition.Parameter} {Comparisons.First(c => c.Compare == condition.Compare).Text} {condition.Value}";
    }

    /// <summary>Whether a condition on a parameter that is yes or no asks for yes.</summary>
    public static bool IsYes(GraphCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return (AnimationGraphCompiler.TryValue(condition.Value, out float value) && value != 0f) == (condition.Compare != TransitionCompare.NotEqual);
    }

    /// <summary>What a new condition on <paramref name="parameter"/> asks for: more than 0 of a number, yes of the others.</summary>
    public static GraphCondition NewCondition(GraphParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        return parameter.Type is GraphParameterType.Boolean or GraphParameterType.Trigger ? new GraphCondition(parameter.Name) : new GraphCondition(parameter.Name, TransitionCompare.Greater, "0");
    }

    /// <summary>When a transition begins, in words: <c>grounded and speed &gt; 0.1, after 1 play</c>. Empty for one that says nothing.</summary>
    public static string When(GraphTransition transition, GraphDocument root)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(root);
        string conditions = string.Join(" and ", transition.Conditions.Select(c => Of(c, root.FindParameter(c.Parameter)?.Type)));
        string exit = transition.Exit is { } plays ? string.Create(CultureInfo.InvariantCulture, $"after {plays:0.##} {(plays == 1f ? "play" : "plays")}") : "";
        return conditions.Length > 0 && exit.Length > 0 ? $"{conditions}, {exit}" : conditions + exit;
    }
}
