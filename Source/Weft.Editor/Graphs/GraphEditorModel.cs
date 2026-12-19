using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;

namespace Weft.Editor.Graphs;

/// <summary>
/// Reusable, undoable editing model for any <see cref="GraphDocument"/> asset (a <c>.vshd</c> visual shader or a <c>.wagh</c> animation graph).
/// No ImGui dependency; drives <see cref="MaterialGraphCompiler"/> automatically for visual shaders and <see cref="AnimationGraphCompiler"/> for animation graphs.
/// </summary>
public sealed class GraphEditorModel
{
    private readonly VirtualFileSystem _files;
    private readonly Func<string, string, float, float, GraphNode> _nodeFactory;
    private readonly Stack<GraphDocument> _undo = new();
    private readonly Stack<GraphDocument> _redo = new();
    private int _nextId = 1;

    /// <summary>Creates an editing model for the graph file at <paramref name="path"/>: its extension says which format it is.</summary>
    public GraphEditorModel(
        VirtualFileSystem files,
        string path,
        Func<string, string, float, float, GraphNode>? nodeFactory = null,
        bool disallowCycles = true)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        _files = files;
        Path = VfsPath.Normalize(path);
        _nodeFactory = nodeFactory ?? MaterialGraphRegistry.CreateNode;
        DisallowCycles = disallowCycles;
        ReadOnly = !Path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
        Document = Empty(Path);
        Reload();
    }

    /// <summary>Normalized virtual path of the graph document.</summary>
    public string Path { get; }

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

    /// <summary>The current graph document.</summary>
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
        _undo.Clear();
        _redo.Clear();
        Dirty = false;
        try
        {
            Document = GraphDocument.Load(_files, Path);
            _nextId = Document.Nodes.Count + 1;
            Compile();
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            Document = Empty(Path);
            LoadProblem = e.Message;
            LastCompile = null;
        }
    }

    /// <summary>Adds a new node of <paramref name="type"/> at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public GraphNode AddNode(string type, float x, float y)
    {
        GraphNode node = _nodeFactory(NewNodeId(), type, x, y);
        PushMutation(Clone(Document, nodes: [.. Document.Nodes, node]));
        return node;
    }

    /// <summary>
    /// Adds a copy of each node of <paramref name="nodeIds"/> (its type and properties, not its links), moved by (<paramref name="offsetX"/>, <paramref name="offsetY"/>), as one undo step.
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
                copies.Add(copy with { Properties = [.. source.Properties] });
            }
        }

        if (copies.Count > 0)
        {
            PushMutation(Clone(Document, nodes: [.. Document.Nodes, .. copies]));
        }

        return copies;
    }

    /// <summary>Adds a copy of <paramref name="nodeId"/> with its properties (one undo step), or returns null when there is no such node.</summary>
    public GraphNode? DuplicateNode(string nodeId, float offsetX, float offsetY) =>
        DuplicateNodes([nodeId], offsetX, offsetY) is [{ } copy] ? copy : null;

    /// <summary>Removes <paramref name="nodeId"/> and any links connected to it.</summary>
    public bool RemoveNode(string nodeId) => Remove([nodeId], []);

    /// <summary>
    /// Removes <paramref name="nodeIds"/> with the links connected to them and <paramref name="links"/>, as one undo step. Ids and links that are not in the graph are skipped.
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

        PushMutation(Clone(Document, nodes: nodes, links: kept));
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

        PushMutation(Clone(Document, nodes: nodes));
        return true;
    }

    /// <summary>Validates and adds a link from an output pin to an input pin, replacing any existing link on a single-link input.</summary>
    public bool TryAddLink(string fromNode, string fromPin, string toNode, string toPin, out string? error)
    {
        error = null;
        if (fromNode == toNode)
        {
            error = "Cannot link a node to itself.";
            return false;
        }

        GraphNode? src = Document.FindNode(fromNode);
        GraphNode? dst = Document.FindNode(toNode);
        if (src is null || dst is null)
        {
            error = "Source or target node does not exist.";
            return false;
        }

        GraphPin? outPin = src.FindPin(fromPin, GraphPinDirection.Out);
        GraphPin? inPin = dst.FindPin(toPin, GraphPinDirection.In);
        if (outPin is null || inPin is null)
        {
            error = "Invalid pin direction or name.";
            return false;
        }

        int maxLinks = inPin.MaxLinks ?? Document.InputLinks;
        var links = new List<GraphLink>(Document.Links.Count + 1);
        foreach (GraphLink existing in Document.Links)
        {
            if (existing.FromNode == fromNode && existing.FromPin == fromPin && existing.ToNode == toNode && existing.ToPin == toPin)
            {
                return true; // already linked
            }

            if (maxLinks == 1 && existing.ToNode == toNode && existing.ToPin == toPin)
            {
                continue; // replace existing single-input link
            }

            links.Add(existing);
        }

        links.Add(new GraphLink(fromNode, fromPin, toNode, toPin));
        GraphDocument candidate = Clone(Document, links: links);
        if (DisallowCycles && candidate.HasCycle())
        {
            error = "Link would create a cycle.";
            return false;
        }

        PushMutation(candidate);
        return true;
    }

    /// <summary>Removes <paramref name="link"/> from the graph.</summary>
    public bool RemoveLink(GraphLink link)
    {
        var links = new List<GraphLink>(Document.Links);
        if (!links.Remove(link))
        {
            return false;
        }

        PushMutation(Clone(Document, links: links));
        return true;
    }

    /// <summary>Sets or replaces <paramref name="property"/> on <paramref name="nodeId"/>.</summary>
    public void SetProperty(string nodeId, GraphProperty property)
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
        PushMutation(Clone(Document, nodes: nodes));
    }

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
        PushMutation(Clone(Document, nodes: nodes));
    }

    /// <summary>Reverts the last edit.</summary>
    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }

        _redo.Push(Document);
        Document = _undo.Pop();
        Dirty = true;
        Compile();
        return true;
    }

    /// <summary>Re-applies the last undone edit.</summary>
    public bool Redo()
    {
        if (_redo.Count == 0)
        {
            return false;
        }

        _undo.Push(Document);
        Document = _redo.Pop();
        Dirty = true;
        Compile();
        return true;
    }

    /// <summary>Compiles the current document: a visual shader to Slang, an animation graph to its runtime form.</summary>
    public void Compile()
    {
        LastCompile = Document.Format == AssetFormats.VisualShader
            ? MaterialGraphCompiler.Compile(Document)
            : null;
        LastAnimationCompile = Document.Format == AssetFormats.AnimationGraph
            ? AnimationGraphCompiler.Compile(Document)
            : null;
    }

    /// <summary>Writes the graph XML to disk and, for a visual shader that compiles, writes the generated <c>.slang</c> beside it.</summary>
    public bool Save()
    {
        if (ReadOnly)
        {
            SaveProblem = "This graph is read-only.";
            return false;
        }

        SaveProblem = null;
        try
        {
            _files.WriteAllText(Path, Document.ToXml());
            Compile();
            if (LastCompile is { Success: true } compile)
            {
                string slangPath = System.IO.Path.ChangeExtension(Path, ".slang").Replace('\\', '/');
                _files.WriteAllText(slangPath, compile.SlangSource);
            }

            Dirty = false;
            return true;
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            SaveProblem = e.Message;
            return false;
        }
    }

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

    private void PushMutation(GraphDocument next)
    {
        if (ReadOnly)
        {
            return;
        }

        _undo.Push(Document);
        _redo.Clear();
        Document = next;
        Dirty = true;
        Compile();
    }

    private static GraphDocument Clone(
        GraphDocument doc,
        IReadOnlyList<GraphNode>? nodes = null,
        IReadOnlyList<GraphLink>? links = null) =>
        new()
        {
            Uid = doc.Uid,
            Version = doc.Version,
            Format = doc.Format,
            InputLinks = doc.InputLinks,
            Nodes = nodes ?? doc.Nodes,
            Links = links ?? doc.Links,
            Comments = doc.Comments,
            Groups = doc.Groups,
        };
}
