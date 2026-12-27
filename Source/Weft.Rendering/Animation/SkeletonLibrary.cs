using System;
using System.Collections.Generic;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Rendering.Animation;

/// <summary>
/// The skeletons (<c>.wskl</c>) that models share, each read once whatever the number of models that name it (<see cref="ModelLibrary.SkeletonOf"/>). Any thread may ask: the worker that reads a model reads its skeleton too, so that no
/// frame does.
/// </summary>
public sealed class SkeletonLibrary
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, SkeletonAsset?> _byPath = new(StringComparer.Ordinal); // null: it did not load, and is not tried again until it changes
    private readonly HashSet<AssetRef> _missing = []; // what is named and is no file: logged once
    private int _version;

    internal SkeletonLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>A number that is another one when <see cref="Find"/> may give something else.</summary>
    internal int Version => Volatile.Read(ref _version);

    /// <summary>The skeleton that <paramref name="reference"/> names, read when it is first asked for; null for the empty reference and for one that is not there or does not load, which is logged once.</summary>
    public SkeletonAsset? Find(AssetRef reference)
    {
        if (reference.IsEmpty)
        {
            return null;
        }

        lock (_lock)
        {
            if (_missing.Contains(reference))
            {
                return null;
            }

            if (_content.Assets.Resolve(reference) is not { } path)
            {
                _missing.Add(reference);
                Log.Error("Animation", $"There is no skeleton {reference}, which a model names.");
                return null;
            }

            if (!_byPath.TryGetValue(path, out SkeletonAsset? skeleton))
            {
                _byPath[path] = skeleton = Read(path, "");
            }

            return skeleton;
        }
    }

    /// <summary>
    /// Reads the skeleton at <paramref name="path"/> again when a model has asked for it (or for one that was not there). Returns whether there is a new one: what is wrong with a file that does not load is logged, and the old skeleton
    /// stays.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (!AssetFormats.Skeleton.Matches(canonical))
        {
            return false;
        }

        lock (_lock)
        {
            bool known = _byPath.TryGetValue(canonical, out SkeletonAsset? old);
            if ((!known && _missing.Count == 0) || Read(canonical, old is null ? "" : ", the old one stays") is not { } skeleton)
            {
                return false;
            }

            _byPath[canonical] = skeleton;
            _missing.Clear();
            Interlocked.Increment(ref _version);
            return true;
        }
    }

    private SkeletonAsset? Read(string path, string otherwise)
    {
        try
        {
            return SkeletonAsset.Load(_files, path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Error("Animation", $"The skeleton {path} does not load{otherwise}: {exception.Message}");
            return null;
        }
    }
}
