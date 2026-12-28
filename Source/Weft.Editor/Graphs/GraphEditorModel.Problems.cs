using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>Something that is wrong with a graph, as its editor shows it.</summary>
/// <param name="Text">What is wrong and where, in the names a person gave.</param>
/// <param name="Level">The graph it is in (<see cref="GraphEditorModel.GoTo"/>).</param>
/// <param name="Node">The node it is in, or null when it is in none.</param>
/// <param name="Transition">The place of the transition it is in, or -1.</param>
public sealed record GraphProblem(string Text, IReadOnlyList<string> Level, string? Node, int Transition = -1)
{
    /// <summary>Whether there is something to show for it.</summary>
    public bool HasPlace => Node is not null || Transition >= 0;
}

// What is wrong with the graph, and where.
public sealed partial class GraphEditorModel
{
    /// <summary>What keeps the graph from compiling; empty when it does.</summary>
    public IReadOnlyList<GraphProblem> Problems { get; private set; } = [];

    /// <summary>Goes to the graph that <paramref name="problem"/> is in. False when it is no longer there.</summary>
    public bool GoTo(GraphProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return (problem.Level.SequenceEqual(Level) || GoTo(problem.Level)) && (problem.Node is null || Document.FindNode(problem.Node) is not null) && problem.Transition < Document.Transitions.Count;
    }

    private GraphProblem ProblemOf(AnimationGraphProblem problem)
    {
        string[] path = problem.Node.Length == 0 ? [] : problem.Node.Split('/');
        var names = new List<string>();
        GraphDocument? at = Root;
        foreach (string id in path)
        {
            GraphNode? node = at?.FindNode(id);
            names.Add(node is null ? id : NameOf(node));
            at = node?.Inner;
        }

        string text = names.Count == 0 ? problem.Message : $"{string.Join(" > ", names)}: {problem.Message}";
        return problem.Transition >= 0 ? new GraphProblem(text, path, null, problem.Transition) : new GraphProblem(text, [.. path.SkipLast(1)], path.LastOrDefault());
    }

    // A visual shader has one level, and its messages name the node.
    private GraphProblem ProblemOf(string message) => new(message, [], GraphLinking.NodeNamedIn(Root, message));
}
