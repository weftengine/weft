using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Rendering.Animation;

/// <summary>
/// The animation graphs (<c>.wagh</c>) that characters play, by the ids that <see cref="Animator.Graph"/> holds. Each is read and compiled once, when a character first needs it, whatever the number of characters.
/// </summary>
public sealed class AnimationGraphLibrary
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);

    private sealed class Entry(string path)
    {
        public string Path { get; } = path;

        /// <summary>What was made of the file, null while nobody has asked for it. One with something wrong has no graph.</summary>
        public AnimationGraphCompileResult? Result { get; set; }

        /// <summary>Another number for each graph that was read.</summary>
        public int Version { get; set; }

        /// <summary>The parameters that a script set and the graph does not have, which are logged once.</summary>
        public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);
    }

    internal AnimationGraphLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>The id of the graph at <paramref name="path"/> (<c>res://hero.wagh</c>, or its <c>uid://</c>), which is the same for every call.</summary>
    /// <exception cref="ContentException">The text is a <c>uid://</c> that no file has.</exception>
    /// <exception cref="FileNotFoundException">There is no such file. What is wrong in one that is there shows when it is played, and is in the log.</exception>
    public uint Load(string path)
    {
        string canonical = Resolve(path);
        return _files.FileExists(canonical) ? IdOf(canonical) : throw new FileNotFoundException($"There is no animation graph at {canonical}.");
    }

    /// <summary>As <see cref="Load"/>, but for a file that is not there too: the graph is read when it is.</summary>
    internal uint IdOf(string path)
    {
        string canonical = Resolve(path);
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            _entries.Add(new Entry(canonical));
            _byPath[canonical] = id = (uint)_entries.Count;
        }

        return id;
    }

    private string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return VfsPath.Normalize(AssetRef.TryParse(path, out AssetRef reference) && reference.HasPath && !reference.Uid.IsNone ? _content.Assets.Resolve(reference) ?? reference.Path : _content.ResolveAssetPath(path));
    }

    /// <summary>The path of the graph <paramref name="id"/>, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => EntryOf(id)?.Path;

    /// <summary>The graph <paramref name="id"/>, which is read when it is first asked for; null for an id the library does not know and for a file that does not load or compile, which is logged.</summary>
    public CompiledAnimationGraph? Find(uint id)
    {
        if (EntryOf(id) is not { } entry)
        {
            return null;
        }

        if (entry.Result is null)
        {
            Read(entry);
        }

        return entry.Result!.Graph;
    }

    /// <summary>As <see cref="Find"/>, but a file that did not load is tried again.</summary>
    internal CompiledAnimationGraph? FindAgain(uint id)
    {
        if (EntryOf(id) is { Result.Graph: null } entry)
        {
            entry.Result = null;
        }

        return Find(id);
    }

    /// <summary>A number that is another one when <see cref="Find"/> gives another graph.</summary>
    internal int VersionOf(uint id)
    {
        _ = Find(id);
        return EntryOf(id)?.Version ?? 0;
    }

    private Entry? EntryOf(uint id) => id - 1 < (uint)_entries.Count ? _entries[(int)(id - 1)] : null;

    /// <summary>
    /// Reads the graph at <paramref name="path"/> again, and those that use it, when they have been played: what plays one of them starts the new one, with its parameters. What is wrong with a file that does not load is logged, and
    /// the old graph stays. Returns whether there is a new one.
    /// </summary>
    public bool Reload(string path)
    {
        string changed = VfsPath.Normalize(path);
        bool replaced = false;
        foreach (Entry entry in _entries)
        {
            if (entry.Result is { } known && (entry.Path == changed || known.Uses.Contains(changed)))
            {
                replaced |= Read(entry);
            }
        }

        return replaced;
    }

    private bool Read(Entry entry)
    {
        CompiledAnimationGraph? old = entry.Result?.Graph;
        string otherwise = old is null ? "" : ", the old one stays";
        IReadOnlyCollection<string> uses = [];
        try
        {
            AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(GraphDocument.Load(_files, entry.Path), AnimationGraphCompiler.From(_files, _content.Assets), entry.Path);
            if (result.Success)
            {
                entry.Result = result;
                entry.Version++;
                entry.Unknown.Clear();
                return true;
            }

            uses = result.Uses;
            Log.Error("Animation", $"The animation graph {entry.Path} does not compile{otherwise}: {string.Join(" ", result.Diagnostics)}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Error("Animation", $"The animation graph {entry.Path} does not load{otherwise}: {exception.Message}");
        }

        entry.Result = new AnimationGraphCompileResult(old, []) { Uses = uses }; // with what the file uses now: that may be what is wrong
        return false;
    }

    /// <summary>Logs, once for each graph and name, that a script named a parameter that is not there or is of another type.</summary>
    internal void Warn(uint id, string parameter, string wrong)
    {
        if (EntryOf(id) is { } entry && entry.Unknown.Add(parameter))
        {
            Log.Warn("Animation", $"The animation graph {entry.Path} {wrong}.");
        }
    }
}
