using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Rendering.Animation;

/// <summary>
/// The animation clips that models play from other files (<see cref="Animator.Animation"/> is an id from here): one walk for every character with the same skeleton. A clip is named by its file and its name in it,
/// <c>res://anims/walk.glb#Walk</c> (<see cref="AssetPart"/>); the file alone is its first clip. A file is read once whatever the number of clips and models that use it, and a clip is fitted once to each skeleton that plays it, joint
/// by joint, by name. Ids are never reused, and stay when the file changes.
/// </summary>
/// <remarks>
/// A file is read when one of its clips is first asked for: on a worker thread when the models go on a GPU, so that no frame waits for it, and at once when there is none (a server, a test). It has no methods for scripts, which name
/// clips to the <c>animation</c> global. Everything but the reading runs on the thread that renders.
/// </remarks>
public sealed class AnimationLibrary
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClipFile> _clipFiles = new(StringComparer.Ordinal);
    private readonly List<Entry> _entries = [];
    private readonly List<Task> _reads = [];
    private readonly HashSet<string> _refused = new(StringComparer.Ordinal); // what was asked for and is not there: logged once

    private sealed class ClipFile(string path)
    {
        public string Path { get; } = path;

        /// <summary>The clips, null until the file was read.</summary>
        public IReadOnlyList<AnimationClipData>? Clips { get; set; }

        /// <summary>The read in flight.</summary>
        public Task<IReadOnlyList<AnimationClipData>>? Reading { get; set; }

        /// <summary>Whether the file did not load: it is not tried again until it changes.</summary>
        public bool Failed { get; set; }

        /// <summary>Goes up each time there are other clips.</summary>
        public int Version { get; set; }
    }

    private sealed class Entry(string path, ClipFile file, string name)
    {
        public string Path { get; } = path;

        public ClipFile File { get; } = file;

        public string Name { get; } = name;

        /// <summary>The clip as the file has it, null when it has none of that name.</summary>
        public AnimationClipData? Clip { get; set; }

        /// <summary>The <see cref="ClipFile.Version"/> that <see cref="Clip"/> and <see cref="Fitted"/> are of.</summary>
        public int Version { get; set; }

        /// <summary>The clip for each skeleton that has played it; the entry goes with the skeleton.</summary>
        public ConditionalWeakTable<SkinData, Fit> Fitted { get; } = [];
    }

    /// <summary>A clip fitted to a skeleton, or none when it does not fit.</summary>
    private sealed record Fit(AnimationClipData? Clip);

    internal AnimationLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>Whether files are read on a worker thread.</summary>
    internal bool ReadsOnWorker { get; set; }

    /// <summary>For tests: called on the worker thread just before it reads a file, with its path.</summary>
    internal Action<string>? WorkerHook { get; set; }

    /// <summary>How many clips have an id.</summary>
    public int Count => _entries.Count;

    /// <summary>
    /// The id of the clip <paramref name="clip"/> names, which is the same for every call: <c>res://anims/walk.glb#Walk</c>, or <c>uid://…#Walk</c>, or either without a <c>#</c> for the first clip of the file. With a GPU, reading the
    /// file begins here: asking for a clip before it is needed has it ready.
    /// </summary>
    /// <exception cref="ContentException">The text is a <c>uid://</c> that no file has.</exception>
    /// <exception cref="FileNotFoundException">There is no such file. Whether it has the clip shows when it is read (what is wrong is in the log).</exception>
    public uint Load(string clip)
    {
        ArgumentException.ThrowIfNullOrEmpty(clip);
        string path = AssetPart.Normalize(AssetRef.TryParse(clip, out AssetRef reference) && reference.HasPath && !reference.Uid.IsNone ? _content.Assets.Resolve(reference) ?? reference.Path : _content.ResolveAssetPath(clip));
        if (_byPath.TryGetValue(path, out uint id))
        {
            return id;
        }

        _ = AssetPart.TrySplit(path, out string file, out string name);
        if (!_files.FileExists(file) && _content.ArtifactPathFor(file) is null)
        {
            throw new FileNotFoundException($"There is no file at {file} to take a clip from.");
        }

        if (!_clipFiles.TryGetValue(file, out ClipFile? clips))
        {
            _clipFiles[file] = clips = new ClipFile(file);
        }

        _entries.Add(new Entry(path, clips, name));
        id = (uint)_entries.Count;
        _byPath[path] = id;
        if (ReadsOnWorker)
        {
            _ = IsReading(clips);
        }

        return id;
    }

    /// <summary>As <see cref="Load"/>, but false when there is no such file, which is logged the first time.</summary>
    internal bool TryLoad(string clip, out uint id)
    {
        try
        {
            id = Load(clip);
            return true;
        }
        catch (Exception exception) when (exception is ContentException or IOException)
        {
            if (_refused.Add(clip))
            {
                Log.Error("Animation", $"{clip} cannot be played: {exception.Message}");
            }

            id = 0;
            return false;
        }
    }

    /// <summary>A number that is another one when the clip <paramref name="id"/> may be: its file was read, or read again.</summary>
    internal int VersionOf(uint id)
    {
        if (Find(id) is not { } entry)
        {
            return 0;
        }

        _ = IsReading(entry.File);
        return entry.File.Version;
    }

    /// <summary>What the clip <paramref name="id"/> was loaded as (<c>res://anims/walk.glb#Walk</c>), or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => Find(id)?.Path;

    private Entry? Find(uint id) => id - 1 < (uint)_entries.Count ? _entries[(int)(id - 1)] : null;

    /// <summary>Whether the file of the clip <paramref name="id"/> is being read for the first time, which begins here when nobody has asked for it: what plays the clip waits, and plays it when this is false.</summary>
    public bool IsReading(uint id) => Find(id) is { } entry && IsReading(entry.File);

    private bool IsReading(ClipFile file)
    {
        if (file.Reading is { IsCompleted: true } done)
        {
            file.Reading = null;
            if (done.IsCompletedSuccessfully)
            {
                Take(file, done.Result);
            }
            else
            {
                Fail(file, done.Exception!.GetBaseException());
            }
        }

        if (file.Clips is not null || file.Failed)
        {
            return false;
        }

        if (file.Reading is null)
        {
            Read(file);
        }

        return file.Reading is not null;
    }

    private void Read(ClipFile file)
    {
        string path = file.Path;
        if (ReadsOnWorker)
        {
            file.Reading = Task.Run(() =>
            {
                WorkerHook?.Invoke(path);
                return _content.LoadAnimations(path).Clips;
            });
            _reads.RemoveAll(static read => read.IsCompleted);
            _reads.Add(file.Reading);
            return;
        }

        try
        {
            Take(file, _content.LoadAnimations(path).Clips);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(file, exception);
        }
    }

    private static void Take(ClipFile file, IReadOnlyList<AnimationClipData> clips)
    {
        file.Clips = clips;
        file.Failed = false;
        file.Version++;
    }

    private static void Fail(ClipFile file, Exception exception)
    {
        file.Failed = true;
        Log.Error("Animation", $"The clips of {file.Path} do not load{(file.Clips is null ? "" : ", the old ones stay")}: {exception.Message}");
    }

    /// <summary>
    /// The clip <paramref name="id"/> for the joints of <paramref name="skin"/>, or null: while its file is being read (<see cref="IsReading(uint)"/>), for an id the library does not know, for a file that does not load or has no such
    /// clip, and for a clip that moves none of the skeleton's joints. What is wrong is logged once, and the joints that the clip moves and the skeleton does not have are named.
    /// </summary>
    public AnimationClipData? ClipFor(uint id, SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        if (Find(id) is not { } entry || IsReading(entry.File) || entry.File.Clips is not { } clips)
        {
            return null;
        }

        if (entry.Version != entry.File.Version)
        {
            entry.Version = entry.File.Version;
            entry.Fitted.Clear();
            entry.Clip = Named(entry, clips);
        }

        if (entry.Clip is null)
        {
            return null;
        }

        if (!entry.Fitted.TryGetValue(skin, out Fit? fit))
        {
            fit = new Fit(FitTo(entry, entry.Clip, skin));
            entry.Fitted.Add(skin, fit);
        }

        return fit.Clip;
    }

    // On its own: what a lambda takes with it is allocated where its method begins, and ClipFor is called for each entity in each frame.
    private static AnimationClipData? Named(Entry entry, IReadOnlyList<AnimationClipData> clips)
    {
        AnimationClipData? clip = entry.Name.Length > 0 ? clips.FirstOrDefault(clip => clip.Name == entry.Name) : clips.Count > 0 ? clips[0] : null;
        if (clip is null)
        {
            Log.Error("Animation", clips.Count == 0 ? $"{entry.File.Path} has no clips." : $"{entry.File.Path} has no clip '{entry.Name}': it has {Names([.. clips.Select(clip => clip.Name)])}.");
        }

        return clip;
    }

    private static AnimationClipData? FitTo(Entry entry, AnimationClipData clip, SkinData skin)
    {
        var missing = new List<string>();
        AnimationClipData fitted = clip.BindTo(skin, missing);
        if (fitted.Channels.Count == 0 && clip.Channels.Count > 0)
        {
            Log.Error("Animation", $"{entry.Path} does not fit the skeleton '{skin.Name}', which has none of its joints: the clip moves {Names([.. clip.Channels.Select(channel => channel.TargetName).Distinct()])}, and the skeleton has {Names([.. skin.Joints.Select(joint => joint.Name)])}.");
            return null;
        }

        if (missing.Count > 0)
        {
            Log.Warn("Animation", $"{entry.Path} moves joints that the skeleton '{skin.Name}' does not have, which are left out: {Names(missing)}.");
        }

        return fitted;
    }

    // The first of the names, in quotes: a skeleton has a hundred.
    private static string Names(List<string> names)
    {
        const int Most = 8;
        string listed = string.Join(", ", names.Take(Most).Select(name => $"'{name}'"));
        return names.Count > Most ? $"{listed} and {names.Count - Most} more" : listed;
    }

    /// <summary>
    /// Reads the file at <paramref name="path"/> again, when clips of it have an id: what plays them plays the new ones, from where it is, when they are there. A file that no longer loads is logged and the old clips stay. Returns false
    /// when no clip of the file has an id.
    /// </summary>
    internal bool Reload(string path)
    {
        if (!_clipFiles.TryGetValue(VfsPath.Normalize(path), out ClipFile? file))
        {
            return false;
        }

        file.Failed = false;
        file.Reading = null; // of the old file: its result is dropped
        if (file.Clips is not null)
        {
            Read(file); // else the next one that asks for it does
        }

        return true;
    }

    /// <summary>Waits until no file is being read (one whose result nobody wants any more included). False when <paramref name="timeout"/> passed first.</summary>
    internal bool WaitForReads(TimeSpan timeout)
    {
        long start = Stopwatch.GetTimestamp();
        foreach (Task read in _reads)
        {
            TimeSpan left = timeout - Stopwatch.GetElapsedTime(start);
            if (Task.WaitAny([read], left > TimeSpan.Zero ? left : TimeSpan.Zero) < 0) // which does not throw what the read did
            {
                return false;
            }
        }

        return true;
    }
}
