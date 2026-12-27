using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;

namespace Weft.Editor.Assets;

/// <summary>
/// The names of the animation clips each model file has, for the picker of clips and the fields that name one, and of the joints of each character, to find one that a clip moves. A file is read once and again only when it has changed (its imported artifact, or the source when it was not
/// imported): the clips are in the middle of it, and a game has thousands of models. Safe to use from several threads.
/// </summary>
internal sealed class ClipIndex(VirtualFileSystem files)
{
    private readonly ContentLoader _content = new(files);
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _checked = new(StringComparer.Ordinal);

    private sealed record Known(string Read, DateTime Written, long Length, string[] Names, string[] Joints, AssetRef Skeleton);

    /// <summary>The clips of the model at <paramref name="file"/>, in its order; none for a file that has none or does not load. Reads the file when it is not known, or has changed.</summary>
    public IReadOnlyList<string> Of(string file) => Look(file).Names;

    /// <summary>The names of the joints of the character at <paramref name="file"/>; none for a file without a mesh that a skeleton moves. Reads the file as <see cref="Of"/> does.</summary>
    public IReadOnlyList<string> JointsOf(string file) => Look(file).Joints;

    /// <summary>The skeleton that the model at <paramref name="file"/> names in its import settings, or the empty reference. Reads the file as <see cref="Of"/> does.</summary>
    public AssetRef SkeletonOf(string file) => Look(file).Skeleton;

    private Known Look(string file)
    {
        _checked[file] = true;
        string read = _content.ArtifactPathFor(file) ?? file;
        FileInfo? info = files.TryGetPhysicalPath(read) is { } path ? new FileInfo(path) : null; // a file of a pack does not change
        (DateTime written, long length) = info is { Exists: true } ? (info.LastWriteTimeUtc, info.Length) : default;
        if (_known.TryGetValue(file, out Known? known) && known.Read == read && known.Written == written && known.Length == length)
        {
            return known;
        }

        string[] names = [];
        string[] joints = [];
        AssetRef skeleton = default;
        try
        {
            ModelAnimations model = _content.LoadAnimations(file);
            names = [.. model.Clips.Select(clip => clip.Name)];
            skeleton = model.Skeleton;
            joints = model.HasSkinnedMesh ? [.. model.Skins[0].Joints.Select(joint => joint.Name)] : [];
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // What is wrong with a model is said where it is used and imported.
        }

        return _known[file] = new Known(read, written, length, names, joints, skeleton);
    }

    /// <summary>What <see cref="Of"/> said last, without waiting: null until the file was read, which begins on a worker thread. For what is drawn every frame.</summary>
    public IReadOnlyList<string>? AtHand(string file) => LookedAt(file)?.Names;

    /// <summary>What <see cref="JointsOf"/> said last, in the same way.</summary>
    public IReadOnlyList<string>? JointsAtHand(string file) => LookedAt(file)?.Joints;

    /// <summary>What <see cref="SkeletonOf"/> said last, in the same way.</summary>
    public AssetRef? SkeletonAtHand(string file) => LookedAt(file)?.Skeleton;

    private Known? LookedAt(string file)
    {
        if (_checked.TryAdd(file, true))
        {
            _ = Task.Run(() => Of(file));
        }

        return _known.TryGetValue(file, out Known? known) ? known : null;
    }

    /// <summary>Files changed: they are looked at again when they are next asked for.</summary>
    public void Invalidate()
    {
        _content.Refresh();
        _checked.Clear();
    }
}
