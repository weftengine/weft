using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>What a state of a state machine plays.</summary>
public enum StatePlays
{
    /// <summary>One clip.</summary>
    Clip,

    /// <summary>The graph inside the state.</summary>
    Graph,
}

// The graphs inside the nodes of an animation graph, and the states and transitions of a state machine.
public sealed partial class GraphEditorModel
{
    /// <summary>The ids of the nodes that were entered, from the file's own graph down; empty in that one.</summary>
    public IReadOnlyList<string> Level { get; private set; } = [];

    /// <summary>The node whose graph is edited, or null in the file's own.</summary>
    public GraphNode? Owner { get; private set; }

    /// <summary>Whether the graph that is edited is the inside of a state machine: states and transitions, no pins and links.</summary>
    public bool IsMachine => Owner?.Type == AnimationGraphRegistry.Machine;

    /// <summary>The id of the state that the state machine that is edited starts in, or null when it says none that is there.</summary>
    public string? StartState => IsMachine ? StartOf(Owner!, Document) : null;

    /// <summary>What a person reads for a node: the name of a state, and what kind of node another is.</summary>
    public static string NameOf(GraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Type == AnimationGraphRegistry.State && node.FindProperty("name") is { Value.Length: > 0 } name ? name.Value : AnimationGraphRegistry.Find(node.Type)?.DisplayName ?? node.Type;
    }

    /// <summary>The graphs that were entered, from the file's own down, with what a person reads for each node (nothing for the file).</summary>
    public IReadOnlyList<(IReadOnlyList<string> Level, string Name)> Levels()
    {
        var levels = new List<(IReadOnlyList<string>, string)> { ([], "") };
        GraphDocument at = Root;
        for (int i = 0; i < Level.Count; i++)
        {
            GraphNode node = at.FindNode(Level[i])!;
            levels.Add((Level.Take(i + 1).ToArray(), NameOf(node)));
            at = node.Inner!;
        }

        return levels;
    }

    /// <summary>Goes into the graph inside <paramref name="nodeId"/>. False when the node has none.</summary>
    public bool Enter(string nodeId) => Document.FindNode(nodeId) is { Inner: not null } && GoTo([.. Level, nodeId]);

    /// <summary>Goes to the graph inside the last of the nodes that <paramref name="level"/> names, from the file's own graph down. Where a node is not there, or has no graph, it goes as far as there is one and returns false.</summary>
    public bool GoTo(IReadOnlyList<string> level)
    {
        ArgumentNullException.ThrowIfNull(level);
        _gesture = null;
        Show(Root, level);
        return Level.Count == level.Count;
    }

    private void Show(GraphDocument root, IReadOnlyList<string> level)
    {
        Root = root;
        Document = root;
        Owner = null;
        int depth = 0;
        for (; depth < level.Count && Document.FindNode(level[depth]) is { Inner: { } inner } node; depth++)
        {
            Document = inner;
            Owner = node;
        }

        Level = depth == level.Count ? level : [.. level.Take(depth)];
    }

    // The file with the graph at a level replaced, and the node that holds it changed by owner.
    private static GraphDocument Replace(GraphDocument document, IReadOnlyList<string> level, int depth, GraphDocument next, Func<GraphNode, GraphNode>? owner = null)
    {
        if (depth == level.Count)
        {
            return next;
        }

        var nodes = new List<GraphNode>(document.Nodes);
        int index = nodes.FindIndex(n => n.Id == level[depth]);
        GraphNode node = nodes[index] with { Inner = Replace(nodes[index].Inner!, level, depth + 1, next, owner) };
        nodes[index] = depth == level.Count - 1 && owner is not null ? owner(node) : node;
        return document with { Nodes = nodes };
    }

    // ---- States -------------------------------------------------------------------------------------------------------------------------

    /// <summary>The id of the state that the state machine <paramref name="machine"/> starts in, or null when it says one that is not there.</summary>
    public static string? StartOf(GraphNode machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return machine.Inner is { } states ? StartOf(machine, states) : null;
    }

    // The first state, for a machine that does not say.
    private static string? StartOf(GraphNode machine, GraphDocument states) =>
        machine.FindProperty("default") is not { Value.Length: > 0 } start ? FirstOf(states) : states.FindNode(start.Value) is { Type: AnimationGraphRegistry.State } node ? node.Id : null;

    private static string? FirstOf(GraphDocument states) => states.Nodes.FirstOrDefault(static n => n.Type == AnimationGraphRegistry.State)?.Id;

    // A machine whose first state is gone starts in the first one that is left.
    private static GraphNode StartingInOneOf(GraphNode owner, GraphDocument states) =>
        owner.Type != AnimationGraphRegistry.Machine || StartOf(owner, states) is not null ? owner : With(owner, GraphProperty.Text("default", FirstOf(states) ?? ""));

    private static GraphNode With(GraphNode node, GraphProperty property)
    {
        var properties = new List<GraphProperty>(node.Properties);
        int index = properties.FindIndex(p => p.Name == property.Name);
        if (index < 0)
        {
            properties.Add(property);
        }
        else
        {
            properties[index] = property;
        }

        return node with { Properties = properties };
    }

    private GraphNode NewNode(string type, float x, float y) => NamedApart(_nodeFactory(NewNodeId(), type, x, y), []);

    // A new state has a name that no other has: scripts are told of a state by its name.
    private GraphNode NamedApart(GraphNode node, IReadOnlyList<GraphNode> others)
    {
        if (node.Type != AnimationGraphRegistry.State)
        {
            return node;
        }

        var taken = Document.Nodes.Concat(others).Where(static n => n.Type == AnimationGraphRegistry.State).Select(NameOf).ToHashSet(StringComparer.Ordinal);
        string name = NameOf(node);
        string stem = name.TrimEnd("0123456789".ToCharArray()).TrimEnd();
        for (int number = 2; taken.Contains(name); number++)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{(stem.Length > 0 ? stem : "State")} {number}");
        }

        return With(node, GraphProperty.Text("name", name));
    }

    /// <summary>Has the state machine that is edited start in the state <paramref name="nodeId"/> (one undo step).</summary>
    public bool SetStartState(string nodeId)
    {
        if (ReadOnly || !IsMachine || StartState == nodeId || Document.FindNode(nodeId) is not { Type: AnimationGraphRegistry.State })
        {
            return false;
        }

        PushRoot(Replace(Root, Level, 0, Document, owner => With(owner, GraphProperty.Text("default", nodeId))));
        return true;
    }

    /// <summary>What the state <paramref name="node"/> plays.</summary>
    public static StatePlays PlaysOf(GraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Inner is null ? StatePlays.Clip : StatePlays.Graph;
    }

    /// <summary>
    /// Has the state <paramref name="nodeId"/> play one clip, or a graph of its own (one undo step): a new graph plays the clip the state had, and a state that gets a clip again gets the first one its graph played. What the graph held
    /// besides is gone, until it is undone.
    /// </summary>
    public bool SetPlays(string nodeId, StatePlays plays)
    {
        if (ReadOnly || Document.FindNode(nodeId) is not { Type: AnimationGraphRegistry.State } state || PlaysOf(state) == plays)
        {
            return false;
        }

        GraphNode next;
        if (plays == StatePlays.Graph)
        {
            GraphNode clip = AnimationGraphRegistry.CreateNode("n1", AnimationGraphRegistry.Clip, 80f, 80f);
            foreach (GraphProperty property in state.Properties.Where(p => clip.FindProperty(p.Name) is not null && p.Name != "speed"))
            {
                clip = With(clip, property);
            }

            var inner = new GraphDocument
            {
                Format = AssetFormats.AnimationGraph,
                Nodes = [clip with { Events = [.. state.Events.Where(static e => e.Moment == GraphEventMoment.Time)] }, AnimationGraphRegistry.CreateNode("n2", AnimationGraphRegistry.Output, 380f, 80f)],
                Links = [new GraphLink("n1", "out", "n2", "in")],
            };
            next = With(state, GraphProperty.Text("clip", "")) with { Inner = inner, Events = [.. state.Events.Where(static e => e.Moment != GraphEventMoment.Time)] };
        }
        else
        {
            next = state with { Inner = null };
            if (state.Inner!.Nodes.FirstOrDefault(static n => n.Type == AnimationGraphRegistry.Clip) is { } clip)
            {
                next = clip.Properties.Where(p => state.FindProperty(p.Name) is not null && p.Name != "speed").Aggregate(next, With) with { Events = [.. state.Events, .. clip.Events] };
            }
        }

        PushMutation(Document with { Nodes = [.. Document.Nodes.Select(n => n.Id == nodeId ? next : n)] });
        return true;
    }

    /// <summary>Replaces the events of <paramref name="nodeId"/>. With <paramref name="merge"/> it is one undo step with the others of the same gesture, as <see cref="SetProperty"/>.</summary>
    public bool SetEvents(string nodeId, IReadOnlyList<GraphEvent> events, bool merge = false)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (ReadOnly || events.Count > GraphDocument.MaxEventsPerNode || Document.FindNode(nodeId) is not { } node || node.Events.SequenceEqual(events))
        {
            return false;
        }

        PushMutation(Document with { Nodes = [.. Document.Nodes.Select(n => n.Id == nodeId ? node with { Events = events } : n)] }, merge ? $"events:{nodeId}" : null);
        return true;
    }

    // ---- Transitions --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds a transition from the state <paramref name="from"/> (or the node for any state) to the state <paramref name="to"/>, as one undo step. It has no condition yet, which the graph does not compile with: what it waits for is for the
    /// author to say.
    /// </summary>
    /// <returns>Its place in <see cref="GraphDocument.Transitions"/>, or -1 when it cannot be.</returns>
    public int AddTransition(string from, string to)
    {
        if (ReadOnly || !IsMachine || Document.Transitions.Count >= GraphDocument.MaxTransitions || Document.FindNode(from) is null || Document.FindNode(to) is not { Type: AnimationGraphRegistry.State })
        {
            return -1;
        }

        PushMutation(Document with { Transitions = [.. Document.Transitions, new GraphTransition(from, to)] });
        return Document.Transitions.Count - 1;
    }

    /// <summary>Adds a state at (<paramref name="x"/>, <paramref name="y"/>) with a transition to it from <paramref name="from"/>, as one undo step: what a transition let go of on the empty canvas makes.</summary>
    /// <returns>The place of the transition, or -1 when it cannot be.</returns>
    public int AddStateAfter(string from, float x, float y)
    {
        if (ReadOnly || !IsMachine || Document.Transitions.Count >= GraphDocument.MaxTransitions || Document.FindNode(from) is null)
        {
            return -1;
        }

        GraphNode state = NewNode(AnimationGraphRegistry.State, x, y);
        PushMutation(Document with { Nodes = [.. Document.Nodes, state], Transitions = [.. Document.Transitions, new GraphTransition(from, state.Id)] });
        return Document.Transitions.Count - 1;
    }

    /// <summary>Replaces the transition at <paramref name="index"/>. With <paramref name="merge"/> it is one undo step with the others of the same gesture, as <see cref="SetProperty"/>.</summary>
    public bool SetTransition(int index, GraphTransition transition, bool merge = false)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (ReadOnly || (uint)index >= (uint)Document.Transitions.Count || transition.Conditions.Count > GraphDocument.MaxConditions)
        {
            return false;
        }

        GraphTransition old = Document.Transitions[index];
        if (old with { Conditions = transition.Conditions } == transition && old.Conditions.SequenceEqual(transition.Conditions))
        {
            return false;
        }

        PushMutation(Document with { Transitions = [.. Document.Transitions.Select((t, i) => i == index ? transition : t)] }, merge ? $"transition:{index}" : null);
        return true;
    }

    /// <summary>Removes the transition at <paramref name="index"/> (one undo step).</summary>
    public bool RemoveTransition(int index)
    {
        if (ReadOnly || (uint)index >= (uint)Document.Transitions.Count)
        {
            return false;
        }

        PushMutation(Document with { Transitions = [.. Document.Transitions.Where((_, i) => i != index)] });
        return true;
    }

    /// <summary>
    /// The places of the transitions that leave <paramref name="nodeId"/>, in the order they are tried in: when several could begin, the first does.
    /// </summary>
    public IReadOnlyList<int> TransitionsFrom(string nodeId) => [.. Enumerable.Range(0, Document.Transitions.Count).Where(i => Document.Transitions[i].From == nodeId)];

    /// <summary>Has the transition at <paramref name="index"/> tried <paramref name="places"/> places later (earlier, when below 0) among those that leave the same state (one undo step).</summary>
    /// <returns>Where the transition is now, or -1 when nothing changed.</returns>
    public int MoveTransition(int index, int places)
    {
        if (ReadOnly || (uint)index >= (uint)Document.Transitions.Count)
        {
            return -1;
        }

        IReadOnlyList<int> own = TransitionsFrom(Document.Transitions[index].From);
        int at = own.TakeWhile(i => i != index).Count();
        int to = Math.Clamp(at + places, 0, own.Count - 1);
        if (to == at)
        {
            return -1;
        }

        // Those of the state change places among themselves: the others stay where they are.
        var order = own.Select(i => Document.Transitions[i]).ToList();
        GraphTransition moved = order[at];
        order.RemoveAt(at);
        order.Insert(to, moved);
        var transitions = new List<GraphTransition>(Document.Transitions);
        for (int i = 0; i < own.Count; i++)
        {
            transitions[own[i]] = order[i];
        }

        PushMutation(Document with { Transitions = transitions });
        return own[to];
    }
}
