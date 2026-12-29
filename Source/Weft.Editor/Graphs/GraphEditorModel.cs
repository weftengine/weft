using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Editing;

namespace Weft.Editor.Graphs;

/// <summary>
/// Reusable, undoable editing model for any <see cref="GraphDocument"/> asset (a <c>.vshd</c> visual shader or a <c>.wagh</c> animation graph).
/// A node of an animation graph may hold a graph of its own: the edits are made in the one that is entered (<see cref="Document"/>, <see cref="Enter"/>), and the file, the undo history and the compiler have the whole (<see cref="Root"/>).
/// No ImGui dependency; drives <see cref="MaterialGraphCompiler"/> automatically for visual shaders and <see cref="AnimationGraphCompiler"/> for animation graphs.
/// </summary>
public sealed partial class GraphEditorModel
{
    private readonly VirtualFileSystem _files;
    private readonly OpenAnimationGraph _open;
    private readonly DiskCopy _disk = new();
    private readonly Func<string, string, float, float, GraphNode> _nodeFactory;
    private readonly Stack<Step> _undo = new();
    private readonly Stack<Step> _redo = new();
    private int _nextId = 1;
    private string? _gesture;

    /// <summary>The file as it was before an edit, and the level the edit was made in; null for one that is seen at every level (the parameters).</summary>
    private readonly record struct Step(GraphDocument Root, IReadOnlyList<string>? Level);

    /// <summary>Creates an editing model for the graph file at <paramref name="path"/>: its extension says which format it is.</summary>
    public GraphEditorModel(
        VirtualFileSystem files,
        string path,
        Func<string, string, float, float, GraphNode>? nodeFactory = null,
        bool disallowCycles = true,
        AssetDatabase? assets = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        _files = files;
        _open = AnimationGraphCompiler.From(files, assets);
        Path = VfsPath.Normalize(path);
        _nodeFactory = nodeFactory ?? MaterialGraphRegistry.CreateNode;
        DisallowCycles = disallowCycles;
        ReadOnly = !Path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
        Root = Document = Empty(Path);
        Reload();
    }

    /// <summary>Normalized virtual path of the graph document; a move of the file changes it (<see cref="FollowMove"/>).</summary>
    public string Path { get; private set; }

    /// <summary>Whether links that introduce a cycle are rejected.</summary>
    public bool DisallowCycles { get; }

    /// <summary>True when the file is in a read-only source.</summary>
    public bool ReadOnly { get; }

    /// <summary>True when there are unsaved changes.</summary>
    public bool Dirty { get; private set; }

    /// <summary>True when an undo step is available.</summary>
    public bool CanUndo => _undo.Count > 0;

    /// <summary>True when a redo step is available.</summary>
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Error message if loading failed; null when valid.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Error message if saving failed; null when clean.</summary>
    public string? SaveProblem { get; private set; }

    /// <summary>
    /// True when the file was changed or deleted by something else while the graph has unsaved changes: <see cref="Save"/> refuses until one of the two is chosen, the file (<see cref="Reload"/>) or the graph that is open
    /// (<see cref="Save"/> with <c>overwrite</c>).
    /// </summary>
    public bool ChangedOnDisk { get; private set; }

    /// <summary>The whole file.</summary>
    public GraphDocument Root { get; private set; }

    /// <summary>The graph that is edited: the file's own, or the one inside the node that was entered (<see cref="Level"/>).</summary>
    public GraphDocument Document { get; private set; }

    /// <summary>The most recent compile result for a visual shader (null for another format).</summary>
    public MaterialGraphCompileResult? LastCompile { get; private set; }

    /// <summary>The most recent compile result for an animation graph (null for another format).</summary>
    public AnimationGraphCompileResult? LastAnimationCompile { get; private set; }

    /// <summary>Reloads the graph from disk and clears undo/redo history.</summary>
    public void Reload()
    {
        LoadProblem = null;
        SaveProblem = null;
        ChangedOnDisk = false;
        _disk.Read(_files, Path);
        _undo.Clear();
        _redo.Clear();
        _gesture = null;
        Dirty = false;
        try
        {
            Show(BlendInputs.Open(GraphDocument.Load(_files, Path)), Level);
            _nextId = Document.Nodes.Count + 1;
            Compile();
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            Show(Empty(Path), []);
            LoadProblem = e.Message;
            LastCompile = null;
            LastAnimationCompile = null;
            Problems = [];
        }
    }

    /// <summary>
    /// Takes the graph <paramref name="text"/> says, a copy of unsaved work, as the graph that is open: not saved, and the file left as it is. Undo goes back to what the file held. A file that is gone or does not
    /// load is no obstacle.
    /// </summary>
    /// <returns>False when the graph is read-only or the text is not a graph (<paramref name="problem"/> says why); nothing changed then.</returns>
    public bool Restore(string text, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (ReadOnly)
        {
            problem = "This graph is read-only.";
            return false;
        }

        GraphDocument copy;
        try
        {
            copy = BlendInputs.Open(GraphDocument.Parse(text, Path, GraphDocument.FormatOf(Path)));
        }
        catch (ContentException e)
        {
            problem = e.Message;
            return false;
        }

        _gesture = null;
        if (LoadProblem is null)
        {
            _undo.Push(new Step(Root, null));
        }

        _redo.Clear();
        LoadProblem = null;
        Show(copy, []);
        _nextId = Document.Nodes.Count + 1;
        Dirty = true;
        Compile();
        problem = null;
        return true;
    }

    /// <summary>The file was moved to <paramref name="path"/>: the graph is saved there from now on.</summary>
    public void FollowMove(string path) => Path = VfsPath.Normalize(path);

    /// <summary>
    /// Looks whether something else changed the file. A graph without unsaved changes is read again; one that has some keeps them and says so (<see cref="ChangedOnDisk"/>). Call it when files of the project have changed.
    /// </summary>
    /// <returns>True when the graph was read again.</returns>
    public bool FollowDisk()
    {
        bool stale = _disk.IsStale(_files, Path);
        if (stale && !Dirty)
        {
            Reload();
            return true;
        }

        ChangedOnDisk = stale;
        if (LastAnimationCompile is { Uses.Count: > 0 })
        {
            Compile(); // one of the graphs that this one uses may be the file that changed
        }

        return false;
    }

    /// <summary>Adds a new node of <paramref name="type"/> at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public GraphNode AddNode(string type, float x, float y)
    {
        GraphNode node = NewNode(type, x, y);
        PushMutation(Document with { Nodes = [.. Document.Nodes, node] });
        return node;
    }

    /// <summary>
    /// Adds a copy of each node of <paramref name="nodeIds"/> (its type, pins, properties and events and the graph inside it, not its links and transitions), moved by (<paramref name="offsetX"/>, <paramref name="offsetY"/>), as one undo step.
    /// Ids that name no node are skipped; with none left (or when the graph is read-only) nothing is changed.
    /// </summary>
    /// <returns>The new nodes, in the order of <paramref name="nodeIds"/>.</returns>
    public IReadOnlyList<GraphNode> DuplicateNodes(IEnumerable<string> nodeIds, float offsetX, float offsetY)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        var copies = new List<GraphNode>();
        foreach (string id in ReadOnly ? [] : nodeIds)
        {
            if (Document.FindNode(id) is { } source)
            {
                GraphNode copy = _nodeFactory(NewNodeId(), source.Type, source.X + offsetX, source.Y + offsetY);
                copies.Add(NamedApart(copy with { Pins = source.Pins, Properties = source.Properties, Events = source.Events, Inner = source.Inner }, copies));
            }
        }

        if (copies.Count > 0)
        {
            PushMutation(Document with { Nodes = [.. Document.Nodes, .. copies] });
        }

        return copies;
    }

    /// <summary>Adds a copy of <paramref name="nodeId"/> with its properties (one undo step), or returns null when there is no such node.</summary>
    public GraphNode? DuplicateNode(string nodeId, float offsetX, float offsetY) =>
        DuplicateNodes([nodeId], offsetX, offsetY) is [{ } copy] ? copy : null;

    /// <summary>Removes <paramref name="nodeId"/> and the links and transitions connected to it.</summary>
    public bool RemoveNode(string nodeId) => Remove([nodeId], []);

    /// <summary>
    /// Removes <paramref name="nodeIds"/> with the links and transitions connected to them and <paramref name="links"/>, as one undo step. Ids and links that are not in the graph are skipped.
    /// </summary>
    /// <returns>True when something was removed.</returns>
    public bool Remove(IReadOnlyCollection<string> nodeIds, IReadOnlyCollection<GraphLink> links)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        ArgumentNullException.ThrowIfNull(links);
        var doomed = new HashSet<string>(nodeIds, StringComparer.Ordinal);
        var doomedLinks = new HashSet<GraphLink>(links);
        var nodes = new List<GraphNode>(Document.Nodes.Count);
        foreach (GraphNode n in Document.Nodes)
        {
            if (!doomed.Contains(n.Id))
            {
                nodes.Add(n);
            }
        }

        var kept = new List<GraphLink>(Document.Links.Count);
        foreach (GraphLink l in Document.Links)
        {
            if (!doomed.Contains(l.FromNode) && !doomed.Contains(l.ToNode) && !doomedLinks.Contains(l))
            {
                kept.Add(l);
            }
        }

        if (nodes.Count == Document.Nodes.Count && kept.Count == Document.Links.Count)
        {
            return false;
        }

        var transitions = new List<GraphTransition>(Document.Transitions);
        transitions.RemoveAll(t => doomed.Contains(t.From) || doomed.Contains(t.To));
        GraphDocument next = BlendInputs.Fit(Document, Document with { Nodes = nodes, Links = kept, Transitions = transitions });
        PushRoot(Replace(Root, Level, 0, next, owner => StartingInOneOf(owner, next)));
        return true;
    }

    /// <summary>Updates the editor position of <paramref name="nodeId"/> (one undo step).</summary>
    public void MoveNode(string nodeId, float x, float y) => MoveNodes([(nodeId, x, y)]);

    /// <summary>
    /// Updates the editor position of each of <paramref name="moves"/> as one undo step. Ids that name no node, and nodes that are already there, are skipped.
    /// </summary>
    /// <returns>True when a node was moved.</returns>
    public bool MoveNodes(IEnumerable<(string NodeId, float X, float Y)> moves)
    {
        ArgumentNullException.ThrowIfNull(moves);
        var nodes = new List<GraphNode>(Document.Nodes);
        bool moved = false;
        foreach ((string nodeId, float x, float y) in moves)
        {
            int idx = nodes.FindIndex(n => n.Id == nodeId);
            if (idx < 0 || (MathF.Abs(nodes[idx].X - x) < 0.01f && MathF.Abs(nodes[idx].Y - y) < 0.01f))
            {
                continue;
            }

            nodes[idx] = nodes[idx] with { X = x, Y = y };
            moved = true;
        }

        if (!moved || ReadOnly)
        {
            return false;
        }

        PushMutation(Document with { Nodes = nodes });
        return true;
    }

    /// <summary>Validates and adds a link from an output pin to an input pin, replacing any existing link on a single-link input.</summary>
    public bool TryAddLink(string fromNode, string fromPin, string toNode, string toPin, out string? error)
    {
        GraphDocument? candidate = WithLink(Document, fromNode, fromPin, toNode, toPin, out error);
        if (candidate is null)
        {
            return false;
        }

        if (!ReferenceEquals(candidate, Document))
        {
            PushMutation(candidate);
        }

        return true;
    }

    /// <summary>
    /// Adds a node of <paramref name="type"/> at (<paramref name="x"/>, <paramref name="y"/>) and links its first compatible pin (see <see cref="GraphLinking"/>) to the pin <paramref name="anchorPin"/> of
    /// <paramref name="anchorNode"/>, as one undo step: what dropping a link on an empty part of the canvas does. When <paramref name="anchorDirection"/> is <see cref="GraphPinDirection.Out"/> the anchor feeds the new
    /// node's input; when it is <see cref="GraphPinDirection.In"/> the new node's output feeds the anchor. A node with no compatible pin is added without a link; a link that would make a cycle is left out.
    /// </summary>
    /// <returns>The new node, or null when the graph is read-only.</returns>
    public GraphNode? AddNodeLinked(string type, float x, float y, string anchorNode, string anchorPin, GraphPinDirection anchorDirection)
    {
        if (ReadOnly || Document.FindNode(anchorNode)?.FindPin(anchorPin, anchorDirection) is not { } anchor)
        {
            return ReadOnly ? null : AddNode(type, x, y);
        }

        GraphNode node = NewNode(type, x, y);
        GraphDocument withNode = Document with { Nodes = [.. Document.Nodes, node] };
        GraphDocument next = withNode;
        if (GraphLinking.FirstCompatiblePin(withNode, node, anchor) is { } pin)
        {
            GraphDocument? linked = anchorDirection == GraphPinDirection.Out
                ? WithLink(withNode, anchorNode, anchorPin, node.Id, pin.Name, out _)
                : WithLink(withNode, node.Id, pin.Name, anchorNode, anchorPin, out _);
            next = linked ?? withNode;
        }

        PushMutation(next);
        return node;
    }

    /// <summary>
    /// Links the pin <paramref name="anchorPin"/> of <paramref name="anchorNode"/> to the first compatible pin of <paramref name="targetNode"/> (see <see cref="GraphLinking"/>): what dropping a link on a node, not
    /// exactly on one of its pins, does. One undo step.
    /// </summary>
    /// <returns>True when a link was made (or was there already).</returns>
    public bool LinkToNode(string anchorNode, string anchorPin, GraphPinDirection anchorDirection, string targetNode)
    {
        if (Document.FindNode(anchorNode)?.FindPin(anchorPin, anchorDirection) is not { } anchor || Document.FindNode(targetNode) is not { } target
            || GraphLinking.FirstCompatiblePin(Document, target, anchor) is not { } pin)
        {
            return false;
        }

        return anchorDirection == GraphPinDirection.Out
            ? TryAddLink(anchorNode, anchorPin, targetNode, pin.Name, out _)
            : TryAddLink(targetNode, pin.Name, anchorNode, anchorPin, out _);
    }

    // The document with the link added (the same document when it is there already), or null with the reason.
    private GraphDocument? WithLink(GraphDocument document, string fromNode, string fromPin, string toNode, string toPin, out string? error)
    {
        error = null;
        if (fromNode == toNode)
        {
            error = "Cannot link a node to itself.";
            return null;
        }

        GraphNode? src = document.FindNode(fromNode);
        GraphNode? dst = document.FindNode(toNode);
        if (src is null || dst is null)
        {
            error = "Source or target node does not exist.";
            return null;
        }

        GraphPin? outPin = src.FindPin(fromPin, GraphPinDirection.Out);
        GraphPin? inPin = dst.FindPin(toPin, GraphPinDirection.In);
        if (outPin is null || inPin is null)
        {
            error = "Invalid pin direction or name.";
            return null;
        }

        int maxLinks = inPin.MaxLinks ?? document.InputLinks;
        var links = new List<GraphLink>(document.Links.Count + 1);
        foreach (GraphLink existing in document.Links)
        {
            if (existing.FromNode == fromNode && existing.FromPin == fromPin && existing.ToNode == toNode && existing.ToPin == toPin)
            {
                return document; // already linked
            }

            if (maxLinks == 1 && existing.ToNode == toNode && existing.ToPin == toPin)
            {
                continue; // replace existing single-input link
            }

            links.Add(existing);
        }

        links.Add(new GraphLink(fromNode, fromPin, toNode, toPin));
        GraphDocument candidate = document with { Links = links };
        if (DisallowCycles && candidate.HasCycle())
        {
            error = "Link would create a cycle.";
            return null;
        }

        return candidate;
    }

    /// <summary>Removes <paramref name="link"/> from the graph.</summary>
    public bool RemoveLink(GraphLink link)
    {
        var links = new List<GraphLink>(Document.Links);
        if (!links.Remove(link))
        {
            return false;
        }

        PushMutation(Document with { Links = links });
        return true;
    }

    /// <summary>
    /// Sets or replaces <paramref name="property"/> on <paramref name="nodeId"/>. With <paramref name="merge"/> the edit joins the gesture that is going on (a drag over a number, the typing in a text field: each
    /// frame sets the property again) and is one undo step with the others of the same property until <see cref="EndGesture"/>; without it, every call is a step of its own.
    /// </summary>
    public void SetProperty(string nodeId, GraphProperty property, bool merge = false)
    {
        var nodes = new List<GraphNode>(Document.Nodes);
        int idx = nodes.FindIndex(n => n.Id == nodeId);
        if (idx < 0)
        {
            return;
        }

        var props = new List<GraphProperty>(nodes[idx].Properties);
        int pIdx = props.FindIndex(p => p.Name == property.Name);
        if (pIdx >= 0)
        {
            props[pIdx] = property;
        }
        else
        {
            props.Add(property);
        }

        nodes[idx] = nodes[idx] with { Properties = props };
        PushMutation(Document with { Nodes = nodes }, merge ? $"property:{nodeId}:{property.Name}" : null);
    }

    /// <summary>Ends the gesture that <see cref="SetProperty"/> merged edits into: the next edit is a new undo step. The editor calls it once no widget is being dragged or typed into.</summary>
    public void EndGesture() => _gesture = null;

    /// <summary>Removes a property from <paramref name="nodeId"/> if present.</summary>
    public void RemoveProperty(string nodeId, string propertyName)
    {
        if (ReadOnly || LoadProblem is not null)
        {
            return;
        }

        var nodes = new List<GraphNode>(Document.Nodes);
        int idx = nodes.FindIndex(n => n.Id == nodeId);
        if (idx < 0)
        {
            return;
        }

        var props = new List<GraphProperty>(nodes[idx].Properties);
        if (props.RemoveAll(p => p.Name == propertyName) == 0)
        {
            return;
        }

        nodes[idx] = nodes[idx] with { Properties = props };
        PushMutation(Document with { Nodes = nodes });
    }

    /// <summary>The padding, in graph units, around the nodes that <see cref="FrameNodes"/> frames.</summary>
    public const float FramePadding = 40f;

    /// <summary>The ids of the nodes whose position is inside <paramref name="group"/> (a frame holds no nodes: "inside" is geometry).</summary>
    public IReadOnlyList<string> NodesInside(GraphGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var ids = new List<string>();
        foreach (GraphNode node in Document.Nodes)
        {
            if (node.X >= group.X && node.X <= group.X + group.Width && node.Y >= group.Y && node.Y <= group.Y + group.Height)
            {
                ids.Add(node.Id);
            }
        }

        return ids;
    }

    /// <summary>Adds a titled frame (one undo step). A size that is not above 0 is made 1.</summary>
    /// <returns>The index of the frame.</returns>
    public int AddGroup(string title, float x, float y, float width, float height)
    {
        ArgumentNullException.ThrowIfNull(title);
        var group = new GraphGroup(title.Length > GraphDocument.MaxTitleLength ? title[..GraphDocument.MaxTitleLength] : title, x, y, MathF.Max(1f, width), MathF.Max(1f, height));
        if (ReadOnly || Document.Groups.Count >= GraphDocument.MaxGroups)
        {
            return -1;
        }

        PushMutation(Document with { Groups = [.. Document.Groups, group] });
        return Document.Groups.Count - 1;
    }

    /// <summary>
    /// Adds a frame around the nodes <paramref name="nodeIds"/> (one undo step), <see cref="FramePadding"/> wider than the nodes on each side. A node is as large as <paramref name="sizeOf"/> says (the size it was drawn
    /// with: a node with a preview picture or a long body is taller than a plain one), or <paramref name="nodeWidth"/> by <paramref name="nodeHeight"/> where it says nothing.
    /// </summary>
    /// <returns>The index of the frame, or -1 when no node is named or the graph is read-only.</returns>
    public int FrameNodes(IReadOnlyCollection<string> nodeIds, string title, float nodeWidth = 220f, float nodeHeight = 120f, Func<string, (float Width, float Height)?>? sizeOf = null)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;
        foreach (string id in nodeIds)
        {
            if (Document.FindNode(id) is { } node)
            {
                minX = MathF.Min(minX, node.X);
                minY = MathF.Min(minY, node.Y);
                (float width, float height) = sizeOf?.Invoke(id) ?? (nodeWidth, nodeHeight);
                maxX = MathF.Max(maxX, node.X + width);
                maxY = MathF.Max(maxY, node.Y + height);
            }
        }

        return minX > maxX ? -1 : AddGroup(title, minX - FramePadding, minY - (FramePadding * 1.5f), maxX - minX + (2 * FramePadding), maxY - minY + (FramePadding * 2.5f));
    }

    /// <summary>Replaces the frame at <paramref name="index"/> (a rename, a resize; one undo step). Nothing is changed when it is the same frame.</summary>
    public bool SetGroup(int index, GraphGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (ReadOnly || index < 0 || index >= Document.Groups.Count || Document.Groups[index] == group)
        {
            return false;
        }

        var groups = new List<GraphGroup>(Document.Groups) { [index] = group };
        PushMutation(Document with { Groups = groups });
        return true;
    }

    /// <summary>
    /// Moves the frame at <paramref name="index"/> by (<paramref name="dx"/>, <paramref name="dy"/>) and, with <paramref name="nodeIds"/>, the nodes they name by the same distance, as one undo step: the nodes
    /// a frame drags along are the ones that were inside it when the drag began (<see cref="NodesInside"/>).
    /// </summary>
    public bool MoveGroup(int index, float dx, float dy, IEnumerable<string> nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (ReadOnly || index < 0 || index >= Document.Groups.Count || (MathF.Abs(dx) < 0.01f && MathF.Abs(dy) < 0.01f))
        {
            return false;
        }

        GraphGroup old = Document.Groups[index];
        var groups = new List<GraphGroup>(Document.Groups) { [index] = old with { X = old.X + dx, Y = old.Y + dy } };
        var moving = new HashSet<string>(nodeIds, StringComparer.Ordinal);
        var nodes = new List<GraphNode>(Document.Nodes.Count);
        foreach (GraphNode node in Document.Nodes)
        {
            nodes.Add(moving.Contains(node.Id) ? node with { X = node.X + dx, Y = node.Y + dy } : node);
        }

        PushMutation(Document with { Nodes = nodes, Groups = groups });
        return true;
    }

    /// <summary>Removes the frame at <paramref name="index"/> (the nodes in it stay).</summary>
    public bool RemoveGroup(int index)
    {
        if (ReadOnly || index < 0 || index >= Document.Groups.Count)
        {
            return false;
        }

        var groups = new List<GraphGroup>(Document.Groups);
        groups.RemoveAt(index);
        PushMutation(Document with { Groups = groups });
        return true;
    }

    /// <summary>Reverts the last edit, and enters the graph it was made in.</summary>
    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }

        _gesture = null;
        Step step = _undo.Pop();
        _redo.Push(new Step(Root, step.Level));
        Show(step.Root, step.Level ?? Level);
        Dirty = true;
        Compile();
        return true;
    }

    /// <summary>Re-applies the last undone edit, and enters the graph it was made in.</summary>
    public bool Redo()
    {
        if (_redo.Count == 0)
        {
            return false;
        }

        _gesture = null;
        Step step = _redo.Pop();
        _undo.Push(new Step(Root, step.Level));
        Show(step.Root, step.Level ?? Level);
        Dirty = true;
        Compile();
        return true;
    }

    /// <summary>Compiles the current document: a visual shader to Slang, an animation graph to its runtime form.</summary>
    public void Compile()
    {
        LastCompile = Root.Format == AssetFormats.VisualShader
            ? MaterialGraphCompiler.Compile(Root)
            : null;
        LastAnimationCompile = Root.Format == AssetFormats.AnimationGraph
            ? AnimationGraphCompiler.Compile(Root, _open, Path)
            : null;
        Problems = LastCompile is { Success: false } shader ? [.. shader.Diagnostics.Select(ProblemOf)]
            : LastAnimationCompile is { Success: false } animation ? [.. animation.Problems.Select(ProblemOf)]
            : [];
    }

    /// <summary>
    /// Writes the graph XML to disk. Nothing else is written: a visual shader is compiled from the <c>.vshd</c> itself, by the importer and by everything that reads a material's shader, so a generated <c>.slang</c>
    /// beside it would only be a second shader in the asset browser and the shader pickers (<see cref="GeneratedCode"/> shows the code). A file that something else changed or deleted since it was read is left as it is
    /// (<see cref="ChangedOnDisk"/>), unless <paramref name="overwrite"/> says to write over it.
    /// </summary>
    public bool Save(bool overwrite = false)
    {
        if (ReadOnly)
        {
            SaveProblem = "This graph is read-only.";
            return false;
        }

        SaveProblem = null;
        ChangedOnDisk = !overwrite && _disk.IsStale(_files, Path);
        if (ChangedOnDisk)
        {
            SaveProblem = $"{VfsPath.FileName(Path)} was changed or deleted on disk since it was opened, so it was not saved: choose Reload (your changes are lost) or Overwrite in its editor.";
            return false;
        }

        try
        {
            _disk.Write(_files, Path, Root.ToXml());
            Compile();
            Dirty = false;
            return true;
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            SaveProblem = e.Message;
            return false;
        }
    }

    /// <summary>The Slang source a visual shader compiles to as it is now (what the importer compiles once it is saved), or null for another format and while the graph does not compile.</summary>
    public string? GeneratedCode => LastCompile is { Success: true } compile ? compile.SlangSource : null;

    // No nodes, in the format of the file's extension (a visual shader when it has none a graph has): what the editor shows until the file is read, and when it cannot be.
    private static GraphDocument Empty(string path) => new() { Format = AssetFormats.Find(path) is { } format && GraphDocument.IsGraphFormat(format) ? format : AssetFormats.VisualShader };

    // An id no node has; the counter only goes up, so the copies made in one step get different ones too.
    private string NewNodeId()
    {
        string id;
        do
        {
            id = $"n{_nextId++}";
        }
        while (Document.FindNode(id) is not null);

        return id;
    }

    // A mutation with a gesture key that is the key of the last one, and no other edit in between, replaces the document the last one made instead of adding a step: a drag over a number is one step.
    private void PushMutation(GraphDocument next, string? gesture = null) => PushRoot(Replace(Root, Level, 0, BlendInputs.Fit(Document, next)), gesture);

    private void PushRoot(GraphDocument root, string? gesture = null, bool isOfLevel = true)
    {
        if (ReadOnly)
        {
            return;
        }

        bool joins = gesture is not null && gesture == _gesture && _undo.Count > 0;
        _gesture = gesture;
        if (!joins)
        {
            _undo.Push(new Step(Root, isOfLevel ? Level : null));
        }

        _redo.Clear();
        Show(root, Level);
        Dirty = true;
        Compile();
    }
}
