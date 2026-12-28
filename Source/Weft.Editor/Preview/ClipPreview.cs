using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Weft.Rendering.Animation;

namespace Weft.Editor.Preview;

/// <summary>Moves a body on by <paramref name="seconds"/> and writes the pose it is in then.</summary>
/// <param name="skin">The skeleton of the body.</param>
/// <param name="clips">The clips of the body's file, bound to its skeleton: the same list until the file is read again.</param>
/// <param name="seconds">How much time has gone by.</param>
/// <param name="pose">Where the pose goes.</param>
public delegate void BodyPlayer(SkinData skin, IReadOnlyList<AnimationClipData> clips, float seconds, AnimationPose pose);

/// <summary>
/// The animation clips of the model file that is selected, played on a model: the file's own when it has a mesh, else the one of the project whose skeleton has the most of the joints the clips move, or the one the person chose.
/// For a skeleton (<c>.wskl</c>) it is a model that has it, and the clips are those of <see cref="ClipsFrom"/>. For an animation graph
/// (<c>.wagh</c>) it is the model that has the most of the clips the graph names (<see cref="Wanted"/>), and <see cref="Player"/> moves it. The files are read on a worker; the model stays on the GPU (<see cref="IThumbnailGpu.Open"/>) and is drawn again when the pose or the camera changed. Everything but the reading runs on the main thread.
/// </summary>
public sealed class ClipPreview : IDisposable
{
    private const string LogCategory = "Preview";
    private const float MaxPitch = 1.4f;

    private readonly EditorProject _project;
    private readonly Func<IThumbnailGpu?> _gpu;
    private readonly TextureCaps _caps;
    private readonly Func<Action, Task> _runWorker;
    private readonly List<Task> _workers = []; // every load that was started and may still read the project's files
    private readonly List<IDisposable> _retired = [];
    private CancellationTokenSource _cancel = new();
    private Task<Loaded>? _load;
    private string? _path;
    private string? _chosen;
    private string? _clipsFrom;
    private bool _atRest;
    private ThumbnailView? _camera;
    private bool _stale; // what is shown is not, or may not be, what the files say
    private int _version = -1;
    private int _listing; // the catalog's, when the load began
    private object? _session;
    private ContentLoader? _versions;
    private Loaded? _shown;
    private ILiveModel? _model;
    private AnimationClipData? _clip; // the selected one, for the joints of the model
    private const double ShakeSeconds = 4 / 3.0; // twice to and fro
    private AnimationPose _pose = new(0);
    private SkeletonAsset? _edited;
    private JointConstraints? _constraints; // for the joints of the model, found when they are first needed
    private SpringMotion? _springs;
    private (IReadOnlyList<SkeletonSpring> Springs, IReadOnlyList<SkeletonCollider> Colliders) _sprung; // what _springs was made of
    private float _swung; // the time that what swings has not had yet
    private float _shaken = float.PositiveInfinity; // since the button
    private Matrix4x4[] _joints = [];
    private Matrix4x4[] _world = [];
    private int _traveller = -1;
    private Vector3 _start;
    private Vector3 _min; // the box that the camera sees: of the model, and of all that the clip does with it
    private Vector3 _max;
    private float _time;
    private string? _problem;
    private string? _drawProblem;
    private bool _wanted;
    private bool _dirty;
    private IReadOnlyList<string> _wantedClips = [];
    private IReadOnlyList<AnimationClipData> _bound = []; // for a graph: the clips of the body, for its joints
    private float _elapsed;
    private bool _posed; // _world is what was drawn
    private bool _disposed;

    /// <summary>What a worker read: the clips, and the model they are shown on, when there is one.</summary>
    private sealed record Loaded(IReadOnlyList<AnimationClipData> Clips, string? Body, ModelData? Model, string? Problem, string Version)
    {
        /// <summary>The sockets that the body was imported with.</summary>
        public IReadOnlyList<ImportSocket> Sockets { get; init; } = [];

        /// <summary>The skeleton that the body names.</summary>
        public AssetRef Skeleton { get; init; }

        /// <summary>The file of that skeleton, when what it does to the body is shown, and what is in it.</summary>
        public string? SkeletonPath { get; init; }
        public SkeletonAsset? Worn { get; init; }
    }

    /// <summary>A preview over the files of <paramref name="project"/>.</summary>
    /// <param name="project">The open project.</param>
    /// <param name="gpu">What draws the model; asked when there is something to draw, and null when there is no GPU.</param>
    /// <param name="caps">The texture formats the GPU samples.</param>
    /// <param name="runWorker">Starts a load on a worker; the thread pool by default, a test runs it at once.</param>
    public ClipPreview(EditorProject project, Func<IThumbnailGpu?> gpu, TextureCaps caps, Func<Action, Task>? runWorker = null)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        _caps = caps;
        _runWorker = runWorker ?? (static work => Task.Run(work));
    }

    /// <summary>The model file the clips are of.</summary>
    public string? Path => _path;

    /// <summary>The clips of the file, in its order; none until they were read.</summary>
    public IReadOnlyList<AnimationClipData> Clips => _shown?.Clips ?? [];

    /// <summary>Which of <see cref="Clips"/> plays.</summary>
    public int Selected { get; private set; }

    /// <summary>The model the clip is shown on, or null when there is none.</summary>
    public string? Body => _shown?.Body;

    /// <summary>The model the person chose to see the clips on, or null for the one that is found (<see cref="Body"/>).</summary>
    public string? ChosenBody
    {
        get => _chosen;
        set
        {
            if (_chosen != value)
            {
                _chosen = value;
                _stale = true;
            }
        }
    }

    /// <summary>For a skeleton: the file whose clips are listed, or null for those of the body.</summary>
    public string? ClipsFrom
    {
        get => _clipsFrom;
        set
        {
            if (_clipsFrom != value)
            {
                _clipsFrom = value;
                _stale = true;
            }
        }
    }

    /// <summary>For an animation graph: what moves the body; without it the body stands in the pose its skeleton rests in.</summary>
    public BodyPlayer? Player { get; set; }

    /// <summary>For an animation graph: the clips it names, those of the model by their names and those of other files by their paths. They say which model is found.</summary>
    public IReadOnlyList<string> Wanted
    {
        get => _wantedClips;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!_wantedClips.SequenceEqual(value))
            {
                _wantedClips = value;
                _stale |= IsGraph && _shown is not { Model: not null }; // a body that is there stays: the graph is being edited
            }
        }
    }

    private bool IsGraph => _path is { } path && AssetFormats.AnimationGraph.Matches(path);

    /// <summary>Whether the body stands in the pose its skeleton rests in, whatever clip there is.</summary>
    public bool AtRest
    {
        get => _atRest;
        set
        {
            _dirty |= _atRest != value;
            _atRest = value;
        }
    }

    /// <summary>The camera of a window that has its own, for the box that <see cref="Box"/> says; null for the one that <see cref="Orbit"/> moves.</summary>
    public ThumbnailView? Camera
    {
        get => _camera;
        set
        {
            _dirty |= _camera != value;
            _camera = value;
        }
    }

    /// <summary>The camera that <see cref="Picture"/> was drawn with, with <see cref="Joints"/>.</summary>
    public ThumbnailView View { get; private set; }

    /// <summary>The box that holds the body and what the clip does with it; null when there is no body.</summary>
    public (Vector3 Min, Vector3 Max)? Box => _shown?.Model is null ? null : (_min, _max);

    /// <summary>The skeleton of the body, null when there is none.</summary>
    public SkinData? Skin => _shown?.Model is { Skins: [var skin, ..] } ? skin : null;

    /// <summary>Where the joints of <see cref="Skin"/> are in the space of the model in the pose that was drawn last; empty before.</summary>
    public ReadOnlySpan<Matrix4x4> Joints => Skin is { } skin && _posed && _world.Length == skin.Joints.Length ? _world : default;

    /// <summary>The sockets that the body was imported with, which go before those of its skeleton.</summary>
    public IReadOnlyList<ImportSocket> BodySockets => _shown?.Sockets ?? [];

    /// <summary>The skeleton that the body names in its import settings, or the empty reference.</summary>
    public AssetRef BodySkeleton => _shown?.Skeleton ?? default;

    /// <summary>The skeleton that is being edited, whose constraints and springs the body has; null for those of the skeleton that it names.</summary>
    public SkeletonAsset? Edited
    {
        get => _edited;
        set
        {
            if (!ReferenceEquals(_edited, value))
            {
                _edited = value;
                _constraints = null;
                _dirty = true;
            }
        }
    }

    /// <summary>Shakes the body, for what hangs from it to swing.</summary>
    public void Shake() => _shaken = 0f;

    /// <summary>The way the selected clip takes a character with root motion; null without a clip that plays on the body.</summary>
    public ClipWay? Way { get; private set; }

    /// <summary>Whether the clip plays.</summary>
    public bool Playing { get; set; } = true;

    /// <summary>Whether the clip starts again at its end.</summary>
    public bool Loop { get; set; } = true;

    /// <summary>How fast the clip plays: 1 as it was made.</summary>
    public float Speed { get; set; } = 1f;

    /// <summary>How long the clip is, in seconds.</summary>
    public float Duration => Selected < Clips.Count ? Clips[Selected].Duration : 0f;

    /// <summary>Where in the clip the pose is, in seconds.</summary>
    public float Time
    {
        get => _time;
        set
        {
            _time = Math.Clamp(value, 0f, Duration);
            _dirty = true;
        }
    }

    /// <summary>The side the camera is on, around the vertical axis, in radians: 0 is in front of the model.</summary>
    public float Yaw { get; private set; } = MathF.Atan2(ThumbnailFraming.Direction.X, ThumbnailFraming.Direction.Z);

    /// <summary>How far the camera is above the model, in radians.</summary>
    public float Pitch { get; private set; } = MathF.Asin(ThumbnailFraming.Direction.Y);

    /// <summary>The index in the bindless heap of the picture, 0 when there is none.</summary>
    public uint Picture => _model?.Picture ?? 0;

    /// <summary>Whether the files are being read.</summary>
    public bool Loading => _load is not null || (_stale && _shown is null);

    /// <summary>Why the clip cannot be seen, or not all of it; null when it can.</summary>
    public string? Problem => _drawProblem ?? _problem;

    /// <summary>Says which file is looked at, in every frame that shows it: in the others nothing is played or drawn. The clips of another file begin with the first one.</summary>
    public void Show(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (_disposed)
        {
            return;
        }

        _wanted = true;
        if (path != _path)
        {
            StopLoad();
            Close();
            _path = path;
            _chosen = null;
            _clipsFrom = null;
            _shown = null;
            _time = 0f;
            Selected = 0;
            Playing = true;
            _problem = null;
            _stale = true;
        }
    }

    /// <summary>Plays the clip number <paramref name="index"/> from its start.</summary>
    public void Play(int index)
    {
        Selected = Math.Clamp(index, 0, Math.Max(0, Clips.Count - 1));
        Playing = true;
        _time = 0f;
        Bind();
    }

    /// <summary>Plays the clip or holds it. One that has ended plays from its start.</summary>
    public void TogglePlaying()
    {
        Playing = !Playing;
        if (Playing && !Loop && _time >= Duration)
        {
            Time = 0f;
        }
    }

    /// <summary>Moves the camera around the model, by angles in radians.</summary>
    public void Orbit(float yaw, float pitch)
    {
        Yaw = MathF.IEEERemainder(Yaw + yaw, MathF.Tau);
        Pitch = Math.Clamp(Pitch + pitch, -MaxPitch, MaxPitch);
        _dirty = true;
    }

    /// <summary>
    /// Once a frame, before the frame is recorded: takes in what was read, moves the clip on by <paramref name="seconds"/> and draws the model. What is no longer shown goes to <paramref name="defer"/>, which frees it when the frame is
    /// finished.
    /// </summary>
    public void Update(float seconds, Action<IDisposable> defer)
    {
        ArgumentNullException.ThrowIfNull(defer);
        if (_disposed)
        {
            return;
        }

        if (_load is { IsCompleted: true } done)
        {
            _load = null;
            TakeIn(done);
        }

        if (_wanted)
        {
            _wanted = false;
            LookForChanges();
            Start();
            Advance(seconds);
            Draw();
        }

        _retired.ForEach(defer);
        _retired.Clear();
    }

    // ---- Reading ---------------------------------------------------------------------------------------------------------------------

    private void LookForChanges()
    {
        object session = _project.Session;
        if (_version == _project.AssetsVersion && ReferenceEquals(session, _session))
        {
            _stale |= _shown is { Body: null } && _project.Catalog.Version != _listing; // a new model is listed a moment after its file is there
            return;
        }

        if (!ReferenceEquals(session, _session) || _versions is null)
        {
            _versions = _project.Session.Files is { } files ? new ContentLoader(files) : null;
        }
        else
        {
            _versions.Refresh();
        }

        _version = _project.AssetsVersion;
        _session = session;

        // Any file of the project may be the one that changed. Without a model to show the clips on, a new one may be it.
        _stale |= _shown is not { Model: not null } shown || VersionOf(shown.Body, shown.SkeletonPath) != shown.Version;
    }

    private string VersionOf(string? body, string? skeleton)
    {
        if (_project.Session.Files is not { } files || _versions is not { } loader || _path is not { } path)
        {
            return "";
        }

        return VersionOf(files, loader, path, _clipsFrom, body) + SkeletonVersionOf(files, loader, skeleton);
    }

    // A skeleton and a graph are not in it: they say which body to look for, and nothing of what is drawn.
    private static string VersionOf(VirtualFileSystem files, ContentLoader loader, string path, string? clipsFrom, string? body) =>
        string.Join('|', new[] { AssetFormats.Skeleton.Matches(path) || AssetFormats.AnimationGraph.Matches(path) ? null : path, clipsFrom, body }.OfType<string>().Distinct().Select(file => ProjectThumbnailContent.VersionOf(files, loader, file)));

    private static string SkeletonVersionOf(VirtualFileSystem files, ContentLoader loader, string? skeleton) => skeleton is null ? "" : "|" + ProjectThumbnailContent.VersionOf(files, loader, skeleton);

    private void Start()
    {
        AssetCatalog catalog = _project.Catalog;
        if (!_stale || _path is not { } path || _project.Session.Files is not { } files)
        {
            return;
        }

        _ = catalog.Entries("model"); // a listing is made when one is asked for
        if (catalog.IsLoading)
        {
            return;
        }

        _stale = false;
        _listing = catalog.Version;
        StopLoad();
        string? chosen = _chosen;
        string? clipsFrom = _clipsFrom;
        IReadOnlyList<string> wanted = _wantedClips;
        TextureCaps caps = _caps;
        string[] roots = [.. _project.Session.World.Assets?.Roots ?? []];
        CancellationToken token = _cancel.Token;
        var source = new TaskCompletionSource<Loaded>(TaskCreationOptions.RunContinuationsAsynchronously);
        _load = source.Task;
        _workers.RemoveAll(static worker => worker.IsCompleted);
        _workers.Add(_runWorker(() =>
        {
            try
            {
                source.SetResult(Read(files, roots, catalog, path, chosen, clipsFrom, wanted, caps, token));
            }
#pragma warning disable CA1031 // The worker's last line of defence: whatever went wrong is the preview's error text.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                source.SetException(e);
            }
        }));
    }

    private static Loaded Read(VirtualFileSystem files, string[] roots, AssetCatalog catalog, string path, string? chosen, string? clipsFrom, IReadOnlyList<string> wanted, TextureCaps caps, CancellationToken token)
    {
        ContentLoader loader = ProjectThumbnailContent.NewLoader(files, roots);
        if (AssetFormats.Skeleton.Matches(path))
        {
            var skeleton = SkeletonAsset.Load(files, path);
            string? wearer = chosen ?? catalog.CharacterOf(path, skeleton.Uid, [.. skeleton.Joints.Select(joint => joint.Name)], token);
            string? from = clipsFrom ?? wearer;
            IReadOnlyList<AnimationClipData> clips = from is null ? [] : loader.LoadAnimations(from).Clips;
            return wearer is null
                ? new Loaded(clips, null, null, "No model of the project has these joints. Choose a model to see them on.", "")
                : WithBody(files, roots, loader, path, clipsFrom, wearer, clips, caps, token);
        }

        if (AssetFormats.AnimationGraph.Matches(path))
        {
            string? player = chosen ?? catalog.CharacterThatPlays([.. wanted.Where(static clip => !VfsPath.IsVirtual(clip))], token) ?? catalog.CharacterWith(MovedBy(loader, wanted), token);
            return player is null
                ? new Loaded([], null, null, "No model of the project has the clips that the graph names. Choose a model to try it on.", "")
                : WithBody(files, roots, loader, path, null, player, loader.LoadAnimations(player).Clips, caps, token);
        }

        ModelAnimations animations = loader.LoadAnimations(path);
        string[] moved = [.. animations.Clips.SelectMany(clip => clip.Channels).Where(channel => channel.Path != AnimationTargetPath.Weights).Select(channel => channel.TargetName).Distinct()];
        string? body = chosen ?? (animations.HasSkinnedMesh ? path : catalog.CharacterWith(moved, token));
        if (body is null)
        {
            return new Loaded(animations.Clips, null, null, "This file has no model, and no model of the project has the joints that its clips move. Choose a model to see them on.", "");
        }

        return WithBody(files, roots, loader, path, null, body, animations.Clips, caps, token);
    }

    // The joints that the clips of other files move.
    private static string[] MovedBy(ContentLoader loader, IReadOnlyList<string> clips)
    {
        var joints = new HashSet<string>(StringComparer.Ordinal);
        foreach (string clip in clips.Where(VfsPath.IsVirtual))
        {
            try
            {
                joints.UnionWith(loader.LoadAnimations(AssetPart.TrySplit(clip, out string file, out _) ? file : clip).Clips.SelectMany(static c => c.Channels).Where(static c => c.Path != AnimationTargetPath.Weights).Select(static c => c.TargetName));
            }
            catch (Exception e) when (e is ContentException or System.IO.IOException or VfsException or UnauthorizedAccessException)
            {
                // A file that is not there, or does not load, says so where the clip is played.
            }
        }

        return [.. joints];
    }

    private static Loaded WithBody(VirtualFileSystem files, string[] roots, ContentLoader loader, string path, string? clipsFrom, string body, IReadOnlyList<AnimationClipData> clips, TextureCaps caps, CancellationToken token)
    {
        string version = VersionOf(files, loader, path, clipsFrom, body);
        try
        {
            ModelData model = ProjectThumbnailContent.LoadModel(files, roots, body, caps, token);
            var loaded = new Loaded(clips, body, model, null, version) { Sockets = model.Sockets, Skeleton = model.Skeleton };
            return AssetFormats.Skeleton.Matches(path) || loader.Assets.Resolve(model.Skeleton) is not { } skeleton ? loaded : WithSkeleton(loaded, files, loader, skeleton);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            return new Loaded(clips, body, null, $"{VfsPath.FileName(body)} does not load: {e.Message}", version); // the clips are listed all the same
        }
    }

    private static Loaded WithSkeleton(Loaded loaded, VirtualFileSystem files, ContentLoader loader, string skeleton)
    {
        loaded = loaded with { SkeletonPath = skeleton, Version = loaded.Version + SkeletonVersionOf(files, loader, skeleton) };
        try
        {
            return loaded with { Worn = SkeletonAsset.Load(files, skeleton) };
        }
        catch (Exception e) when (e is ContentException or System.IO.IOException or VfsException or UnauthorizedAccessException)
        {
            Log.Warn(LogCategory, $"{VfsPath.FileName(loaded.Body!)} is shown without its skeleton: {e.Message}");
            return loaded;
        }
    }

    private void TakeIn(Task<Loaded> done)
    {
        if (!done.IsCompletedSuccessfully)
        {
            if (done.Exception?.GetBaseException() is { } e and not OperationCanceledException)
            {
                _problem = e.Message;
                Log.Warn(LogCategory, $"The clips of {_path} do not load: {e.Message}");
            }

            return;
        }

        string? playing = Selected < Clips.Count ? Clips[Selected].Name : null;
        Close();
        _shown = done.Result;

        // A file that was read again goes on with the clip of the same name, from where it was.
        int same = playing is null ? -1 : _shown.Clips.ToList().FindIndex(clip => clip.Name == playing);
        Selected = Math.Max(same, 0);
        _time = same < 0 ? 0f : Math.Min(_time, Duration);
        Bind();
    }

    // A load that is replaced is told to stop and is not waited for: its result is dropped. It stays in _workers, which CancelLoads and Dispose wait for before the files go.
    private void StopLoad()
    {
        _cancel.Cancel();
        _cancel = new CancellationTokenSource();
        _load = null;
    }

    private void JoinWorkers()
    {
        try
        {
            _ = Task.WaitAll([.. _workers], TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // A worker's failure (or its stop) was the preview's error text, or is of no interest: the load was replaced.
        }

        _workers.Clear();
    }

    /// <summary>Stops the load that is running and waits for it, because the files it reads go next. What is shown stays.</summary>
    public void CancelLoads()
    {
        if (_disposed)
        {
            return;
        }

        _stale |= _load is not null;
        StopLoad();
        JoinWorkers();
    }

    // ---- The pose --------------------------------------------------------------------------------------------------------------------

    private void Bind()
    {
        _clip = null;
        Way = null;
        _traveller = -1;
        _dirty = true;
        _posed = false;
        (_constraints, _springs) = (null, null);
        _problem = _shown?.Problem;
        if (_shown is not { Model: { } model } shown)
        {
            return;
        }

        (_min, _max) = BoundsOf(model);
        string name = VfsPath.FileName(shown.Body!);
        if (model.Skins.Count == 0)
        {
            _problem = $"{name} has no skeleton for a clip to move.";
            return;
        }

        SkinData skin = model.Skins[0];
        if (_joints.Length != skin.Joints.Length || _pose.JointCount != skin.Joints.Length)
        {
            _pose = new AnimationPose(skin.Joints.Length);
            _joints = new Matrix4x4[skin.Joints.Length];
            _world = new Matrix4x4[skin.Joints.Length];
        }

        if (IsGraph)
        {
            BindAll(skin);
            return;
        }

        if (Selected >= Clips.Count)
        {
            return;
        }

        var missing = new List<string>();
        AnimationClipData clip = Clips[Selected].BindTo(skin, missing);
        if (!clip.Channels.Any(channel => channel.Path != AnimationTargetPath.Weights))
        {
            _problem = $"This clip moves none of the joints of {name}.";
            return;
        }

        if (missing.Count > 0)
        {
            _problem = $"{name} does not have {(missing.Count == 1 ? $"the joint '{missing[0]}'" : $"{missing.Count} of the joints")} that this clip moves.";
        }

        _clip = clip;

        _traveller = TravellerOf([clip], skin);
        Way = ClipWay.Of(clip, skin, Math.Max(_traveller, 0));
        Frame(clip, skin);
    }

    // For a graph, which may play any of the clips.
    private void BindAll(SkinData skin)
    {
        _bound = [.. Clips.Select(clip => clip.BindTo(skin, []))];
        AnimationClipData[] played = [.. _bound.Where(clip => _wantedClips.Contains(clip.Name))];
        _traveller = TravellerOf(played.Length > 0 ? played : _bound, skin) is >= 0 and var carried ? carried : skin.Joints.Length > 0 ? 0 : -1; // the clips of other files are not known here: they move the root
        foreach (AnimationClipData clip in played)
        {
            Frame(clip, skin);
        }

        _pose.ResetToRestPose(skin);
        _pose.ComputeWorldMatrices(skin, _world);
        _start = _traveller >= 0 ? _world[_traveller].Translation : default;
    }

    // A clip that walks away is followed: the camera goes with the topmost joint that a clip carries somewhere.
    private static int TravellerOf(IReadOnlyList<AnimationClipData> clips, SkinData skin)
    {
        int traveller = -1;
        int depth = int.MaxValue;
        foreach (AnimationChannelData channel in clips.SelectMany(static clip => clip.Channels))
        {
            if (channel.Path == AnimationTargetPath.Translation && channel.TargetIndex >= 0 && channel.Moves() && DepthOf(skin, channel.TargetIndex) is var at && at < depth)
            {
                (traveller, depth) = (channel.TargetIndex, at);
            }
        }

        return traveller;
    }

    // Makes the box hold what the clip does, so that the camera stays where it is while someone jumps or raises an arm.
    private void Frame(AnimationClipData clip, SkinData skin)
    {
        const int Poses = 24;
        (Vector3 min, Vector3 max) = (_min, _max);
        for (int i = 0; i <= Poses; i++)
        {
            Pose(clip, skin, clip.Duration * i / Poses);
            if (i == 0)
            {
                _start = _traveller >= 0 ? _world[_traveller].Translation : default;
            }

            Vector3 travelled = Travelled();
            float up = _traveller >= 0 ? _world[_traveller].Translation.Y - _start.Y : 0f;
            _min.Y = MathF.Min(_min.Y, min.Y + up);
            _max.Y = MathF.Max(_max.Y, max.Y + up);
            foreach (Matrix4x4 joint in _world)
            {
                _min = Vector3.Min(_min, joint.Translation - travelled);
                _max = Vector3.Max(_max, joint.Translation - travelled);
            }
        }
    }

    private void Pose(AnimationClipData clip, SkinData skin, float time)
    {
        AnimationSampler.Sample(clip, skin, time, _pose, loop: false); // at its end a clip shows its last key, not its first
        _pose.ComputeWorldMatrices(skin, _world);
    }

    // How far the clip has carried the model over the ground, which the camera follows.
    private Vector3 Travelled() => _traveller >= 0 ? (_world[_traveller].Translation - _start) with { Y = 0f } : default;

    private static int DepthOf(SkinData skin, int joint)
    {
        int depth = 0;
        for (int up = skin.Joints[joint].ParentIndex; up >= 0 && up < skin.Joints.Length && depth < skin.Joints.Length; up = skin.Joints[up].ParentIndex)
        {
            depth++;
        }

        return depth;
    }

    // What the skeleton has the joints do on top of what plays: its constraints, and its springs.
    private void Wear(SkinData skin)
    {
        if ((_edited ?? _shown?.Worn) is not { } worn)
        {
            return;
        }

        _constraints ??= new JointConstraints(worn.Constraints, skin);
        _constraints.Apply(_pose, skin, _world);
        if (_springs is null || !ReferenceEquals(_sprung.Springs, worn.Springs) || !ReferenceEquals(_sprung.Colliders, worn.Colliders))
        {
            _springs = new SpringMotion(new JointSprings(worn.Springs, worn.Colliders, skin));
            _sprung = (worn.Springs, worn.Colliders);
        }

        // To and fro, sideways: what swings notices, and the picture stands still.
        double aside = _shaken < ShakeSeconds ? Math.Sin(_shaken * Math.Tau * 1.5) * 0.12 : 0;
        _springs.Update(_pose, skin, _world, new Trs(new Double3(aside, 0, 0), Quaternion.Identity, Vector3.One), new Vector3(0f, -9.81f, 0f), _swung);
        _swung = 0f;
    }

    private void Advance(float seconds)
    {
        float gone = float.IsFinite(seconds) ? Math.Clamp(seconds, 0f, 0.1f) : 0f;
        _shaken += gone;
        if (gone > 0f && (_edited ?? _shown?.Worn) is { Springs.Count: > 0 })
        {
            _swung += Playing && !AtRest ? gone * MathF.Abs(Speed) : gone; // it comes to rest when the clip is held
            _dirty = true;
        }

        if (IsGraph)
        {
            if (Playing && Player is not null && float.IsFinite(seconds) && seconds > 0f)
            {
                _elapsed += seconds * Speed;
                _dirty = true;
            }

            return;
        }

        if (!Playing || AtRest || _clip is not { Duration: > 0f } clip || !float.IsFinite(seconds) || seconds <= 0f || Speed == 0f)
        {
            return;
        }

        float next = _time + (seconds * Speed);
        if (Loop)
        {
            next = AnimationSampler.WrapTime(next, clip.Duration, loop: true);
        }
        else if (next >= clip.Duration)
        {
            next = clip.Duration;
            Playing = false;
        }

        Time = next;
    }

    private void Draw()
    {
        if (!_dirty || _shown is not { Model: { } model } || _gpu() is not { IsUsable: true } gpu)
        {
            return;
        }

        _dirty = false;
        ReadOnlyMemory<Matrix4x4> joints = default;
        Vector3 travelled = default;
        if (model.Skins.Count > 0)
        {
            SkinData skin = model.Skins[0];
            if (IsGraph && Player is { } player)
            {
                player(skin, _bound, _elapsed, _pose);
                _elapsed = 0f;
            }
            else if (_clip is { } clip && !AtRest)
            {
                AnimationSampler.Sample(clip, skin, _time, _pose, loop: false);
            }
            else
            {
                _pose.ResetToRestPose(skin);
            }

            Wear(skin);
            _pose.ComputeSkinningMatrices(skin, _joints, _world);
            joints = _joints;
            travelled = AtRest ? default : Travelled();
            _posed = true;
        }

        var direction = new Vector3(MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Cos(Yaw) * MathF.Cos(Pitch));
        try
        {
            _model ??= gpu.Open(model);
            View = _camera is { } camera ? camera with { Center = camera.Center + travelled, Position = camera.Position + travelled } : ThumbnailFraming.For(_min + travelled, _max + travelled, direction);
            _model.Draw(joints, View);
            _drawProblem = null;
        }
#pragma warning disable CA1031 // The GPU's failure (a lost device, out of memory) is the preview's error text; the editor goes on.
        catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            _drawProblem = $"The model could not be drawn: {e.Message}";
            Playing = false; // not tried again every frame
            Log.Error(LogCategory, $"{_shown.Body}: {_drawProblem}");
        }
    }

    // The box of the meshes where the skeleton at rest puts them: a file may leave them in the units of the tool they were made in.
    private static (Vector3 Min, Vector3 Max) BoundsOf(ModelData model)
    {
        if (model.Skins.Count == 0)
        {
            return (model.BoundsMin, model.BoundsMax);
        }

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (MeshInstance instance in model.Instances)
        {
            MeshData mesh = model.Meshes[instance.Mesh];
            Matrix4x4 place = instance.SkinIndex >= 0 ? model.Skins[0].MeshToModel : instance.World;
            for (int corner = 0; corner < 8; corner++)
            {
                var point = new Vector3((corner & 1) != 0 ? mesh.BoundsMax.X : mesh.BoundsMin.X, (corner & 2) != 0 ? mesh.BoundsMax.Y : mesh.BoundsMin.Y, (corner & 4) != 0 ? mesh.BoundsMax.Z : mesh.BoundsMin.Z);
                point = Vector3.Transform(point, place);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }
        }

        return (min, max);
    }

    private void Close()
    {
        if (_model is not null)
        {
            _retired.Add(_model);
            _model = null;
        }

        _clip = null;
        Way = null;
        _drawProblem = null;
    }

    /// <summary>Stops the worker, waits for the GPU and frees the model. No frame that draws the picture may be in flight after it.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancel.Cancel();
        JoinWorkers();
        _load = null;
        Close();
        if (_retired.Count > 0)
        {
            _gpu()?.WaitIdle();
            _retired.ForEach(static model => model.Dispose());
            _retired.Clear();
        }
    }
}
