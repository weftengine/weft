using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Import;

namespace Weft.Editor.Assets;

/// <summary>
/// What the clips of a model move of a character that has root motion, as the import settings form edits it: the <c>travel</c>, <c>height</c> and <c>turn</c> of the <c>&lt;Clip/&gt;</c> elements of its <c>.wimp</c>. A clip
/// without an element moves all of it. The rest of an element is kept as it is.
/// </summary>
public sealed class ImportClipsField
{
    private readonly Dictionary<string, RootMotionParts> _original = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RootMotionParts> _now;

    internal ImportClipsField(IReadOnlyList<ImportClip> clips)
    {
        foreach (ImportClip clip in clips.Where(static c => c.RootMotion != RootMotionParts.All))
        {
            _original[clip.Name] = clip.RootMotion;
        }

        _now = new Dictionary<string, RootMotionParts>(_original, StringComparer.Ordinal);
    }

    /// <summary>The clips that keep some of their movement in the pose.</summary>
    public IEnumerable<string> Named => _now.Keys;

    /// <summary>What <paramref name="clip"/> moves.</summary>
    public RootMotionParts this[string clip]
    {
        get => _now.GetValueOrDefault(clip, RootMotionParts.All);
        internal set
        {
            if (value == RootMotionParts.All)
            {
                _ = _now.Remove(clip);
            }
            else
            {
                _now[clip] = value;
            }
        }
    }

    /// <summary>What the file would hold now differs from what it held.</summary>
    public bool Changed => Changes().Any();

    /// <summary>The clips that differ from what the file held, with what it held and what it would hold.</summary>
    internal IEnumerable<(string Clip, RootMotionParts Before, RootMotionParts Now)> Changes() =>
        _original.Keys.Union(_now.Keys).Select(clip => (clip, _original.GetValueOrDefault(clip, RootMotionParts.All), this[clip])).Where(static c => c.Item2 != c.Item3);
}
