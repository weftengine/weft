using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Rendering.Animation;

namespace Weft.Editor.Preview;

/// <summary>
/// An animation graph being tried in its editor: it plays on the body of a <see cref="ClipPreview"/> with parameters that are moved by hand, and says what it does. The graph is the one that is edited, saved or not, and goes on from where it
/// was with each edit; one that does not compile leaves the last that did.
/// </summary>
public sealed class GraphTrial
{
    private AnimationLibrary? _library;

    /// <summary>What plays, or null before there was a graph that compiles.</summary>
    public AnimationGraphInstance? Playing { get; private set; }

    /// <summary>Why nothing plays, whatever the model: the graph has not been right since it is tried. Null when it plays.</summary>
    public string? Problem => Playing is null ? "The graph has a mistake: it plays once that is put right." : null;

    /// <summary>The skeleton that the model it is seen on shares with others, or null (<see cref="ClipPreview.BodySkeleton"/>).</summary>
    public SkeletonAsset? Skeleton { get; set; }

    /// <summary>The clips the graph names (<see cref="ClipPreview.Wanted"/>), each once.</summary>
    public IReadOnlyList<string> Clips { get; private set; } = [];

    /// <summary>The event that scripts would have been told of last, or null.</summary>
    public string? LastEvent { get; private set; }

    /// <summary>How many events there were: it changes with each, also when it is the same as the one before.</summary>
    public int Events { get; private set; }

    /// <summary>Plays <paramref name="graph"/> from now on. Null, and the graph it plays already, change nothing.</summary>
    /// <param name="graph">The graph.</param>
    /// <param name="library">Where the clips of other files are.</param>
    public void Use(CompiledAnimationGraph? graph, AnimationLibrary? library)
    {
        if (graph is null || (ReferenceEquals(graph, Playing?.Graph) && ReferenceEquals(library, _library)))
        {
            return;
        }

        Playing = new AnimationGraphInstance(graph, library, Playing);
        _library = library;
        Clips = [.. graph.Nodes.SelectMany(static node => node.Play is { } play ? [play] : node.States).Select(static play => play.ClipName).Where(static clip => clip.Length > 0).Distinct()];
    }

    /// <summary>Begins again: the first states, the start of the clips, and the parameters as they start.</summary>
    public void Restart()
    {
        LastEvent = null;
        Events = 0;
        Playing = Playing is { } playing ? new AnimationGraphInstance(playing.Graph, _library) : null;
    }

    /// <summary>Moves the graph on and writes its pose (<see cref="BodyPlayer"/>).</summary>
    public void Play(SkinData skin, IReadOnlyList<AnimationClipData> clips, float seconds, AnimationPose pose)
    {
        ArgumentNullException.ThrowIfNull(pose);
        if (Playing is not { } playing)
        {
            pose.ResetToRestPose(skin);
            return;
        }

        playing.Skeleton = Skeleton;
        playing.Evaluate(skin, clips, seconds, pose, Hear);
    }

    private void Hear(string name)
    {
        LastEvent = name;
        Events++;
    }

    /// <summary>The clips that the graph names by the name alone and <paramref name="body"/>, the clips of the model, has not: the nodes that play them stand still.</summary>
    public IEnumerable<string> MissingFrom(IReadOnlyList<AnimationClipData> body) => Clips.Where(clip => !VfsPath.IsVirtual(clip) && !body.Any(has => has.Name == clip));
}
