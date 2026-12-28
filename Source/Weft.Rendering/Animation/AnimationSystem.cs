using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

/// <summary>
/// Advances <see cref="Animator"/> components each frame, samples and cross-fades <see cref="AnimationClipData"/>,
/// and computes per-entity skinning matrices for <see cref="RenderWorld"/>.
/// Exposed to Luau scripts as the <c>animation</c> global.
/// </summary>
[WeftClass]
public sealed partial class AnimationSystem : EngineObject, IDisposable
{
    private readonly World _world;
    private readonly ModelLibrary _models;
    private readonly VirtualFileSystem? _files;
    private readonly Query<Animator, ModelRenderer> _animators;
    private readonly Dictionary<ulong, EntityAnimState> _states = [];
    private readonly Dictionary<string, AnimationGraphCompileResult> _graphCache = new(StringComparer.Ordinal); // those with something wrong too, without a graph
    private readonly List<ulong> _staleKeys = [];
    private readonly EachAction<Animator, ModelRenderer> _updateEntity;
    private readonly AttachmentSystem _attachments;
    private uint _tick;
    private float _deltaSeconds;

    /// <summary>
    /// What changes the pose of an entity after its animation made it (the physics ragdoll, through the host): asked once a frame for each animated entity, between the pose and the skinning matrices. Null, the default, for
    /// nothing.
    /// </summary>
    public IPoseModifier? PoseModifier { get; set; }

    // The joints are kept by name too: the model can be replaced (by another, or by the same one read again) and the indices are of one skin.
    private readonly record struct TwoBoneIkRequest((string Root, string Mid, string Tip) Names, int Root, int Mid, int Tip, Vector3 Target, Vector3 Pole, float Weight);
    private readonly record struct LookAtIkRequest(string Name, int Joint, Vector3 Target, Vector3 LocalForward, float MaxAngleRadians, float Weight);

    private sealed class EntityAnimState
    {
        public SkinData Skin;
        public AnimationPose CurrentPose;
        public AnimationPose BlendFromPose;
        public AnimationPose? ModifiedPose;
        public Matrix4x4[] SkinMatrices;
        public Matrix4x4[] WorldScratch;
        public int BlendFromClip = -1;
        public uint BlendFromAnimation;
        public float BlendFromTime;
        public bool BlendFromLoop = true;
        public float BlendFromSpeed = 1f;
        public float BlendElapsed;
        public float BlendDuration;
        public AnimationGraphInstance? GraphInstance;
        public string? GraphPath;
        public bool RootMotion;
        public string RootJoint = string.Empty;
        public readonly Action<string> OnEvent;
        public List<TwoBoneIkRequest>? TwoBoneIks;
        public List<LookAtIkRequest>? LookAtIks;
        public uint LastTick;

        /// <summary>Whether <see cref="WorldScratch"/> holds the matrices of the joints in the model's space, of the pose that the skinning matrices are of.</summary>
        public bool IsPosed;

        public EntityAnimState(SkinData skin, Action<string> onEvent)
        {
            Skin = skin;
            OnEvent = onEvent;
            CurrentPose = AnimationPose.FromRestPose(skin);
            BlendFromPose = AnimationPose.FromRestPose(skin);
            SkinMatrices = new Matrix4x4[skin.Joints.Length];
            WorldScratch = new Matrix4x4[skin.Joints.Length];
        }

        /// <summary>Makes the state one of <paramref name="skin"/>: another model has other joints, and other clips under the same numbers.</summary>
        public void Use(SkinData skin)
        {
            if (ReferenceEquals(Skin, skin))
            {
                return;
            }

            Skin = skin;
            IsPosed = false;
            EndBlend();
            int n = skin.Joints.Length;
            if (CurrentPose.JointCount != n)
            {
                CurrentPose = AnimationPose.FromRestPose(skin);
                BlendFromPose = AnimationPose.FromRestPose(skin);
                ModifiedPose = null;
                SkinMatrices = new Matrix4x4[n];
                WorldScratch = new Matrix4x4[n];
            }

            for (int i = (TwoBoneIks?.Count ?? 0) - 1; i >= 0; i--)
            {
                TwoBoneIkRequest ik = TwoBoneIks![i];
                ik = ik with { Root = skin.FindJoint(ik.Names.Root), Mid = skin.FindJoint(ik.Names.Mid), Tip = skin.FindJoint(ik.Names.Tip) };
                if (IkSolver.IsChain(skin, ik.Root, ik.Mid, ik.Tip))
                {
                    TwoBoneIks[i] = ik;
                }
                else
                {
                    TwoBoneIks.RemoveAt(i);
                }
            }

            for (int i = (LookAtIks?.Count ?? 0) - 1; i >= 0; i--)
            {
                LookAtIkRequest ik = LookAtIks![i];
                LookAtIks[i] = ik with { Joint = skin.FindJoint(ik.Name) };
                if (LookAtIks[i].Joint < 0)
                {
                    LookAtIks.RemoveAt(i);
                }
            }

            ApplyRootMotion();
        }

        public void EndBlend()
        {
            BlendDuration = 0f;
            BlendFromClip = -1;
            BlendFromAnimation = 0;
        }

        /// <summary>Gives the graph the entity's root motion setting, which is kept apart from it: it can be set before the graph is, and stays when the graph is replaced.</summary>
        public void ApplyRootMotion()
        {
            if (GraphInstance is { } graph)
            {
                graph.RootMotion = RootMotion;
                graph.RootJointIndex = RootJoint.Length > 0 ? Skin.FindJoint(RootJoint) : 0;
            }
        }
    }

    /// <summary>Creates an animation system operating on <paramref name="world"/> and <paramref name="models"/>.</summary>
    public AnimationSystem(World world, ModelLibrary models, VirtualFileSystem? files = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        _world = world;
        _models = models;
        _files = files;
        _animators = world.Query<Animator, ModelRenderer>();
        _updateEntity = UpdateEntity;
        _attachments = new AttachmentSystem(world, models, this);
    }

    /// <summary>Fired when an animation event is crossed on an entity's <see cref="AnimationGraphInstance"/>.</summary>
    [Signal]
    public Signal<Entity, string> EventFired { get; } = new();

    /// <summary>Advances all active <see cref="Animator"/> components by <paramref name="deltaSeconds"/>, updates skinning matrices and puts the entities with an <see cref="Attachment"/> where the joints now are.</summary>
    public void Update(float deltaSeconds)
    {
        _tick++;
        _deltaSeconds = deltaSeconds;
        PoseModifier?.BeginFrame();
        _animators.Each(_updateEntity);

        _staleKeys.Clear();
        foreach (KeyValuePair<ulong, EntityAnimState> pair in _states)
        {
            if (pair.Value.LastTick != _tick)
            {
                _staleKeys.Add(pair.Key);
            }
        }

        for (int i = 0; i < _staleKeys.Count; i++)
        {
            _states.Remove(_staleKeys[i]);
        }

        _attachments.Update();
    }

    private EntityAnimState NewState(Entity entity, SkinData skin)
    {
        var state = new EntityAnimState(skin, name => EventFired.Emit(entity, name));
        _states[entity.Id] = state;
        return state;
    }

    private void UpdateEntity(Entity entity, ref Animator animator, ref ModelRenderer renderer)
    {
        float deltaSeconds = _deltaSeconds;
        _states.TryGetValue(entity.Id, out EntityAnimState? state);
        if (state is not null)
        {
            state.LastTick = _tick;
        }

        // The model comes in from a worker: the entity is drawn, and starts to move, when it is there.
        if (renderer.Model == 0 || _models.IsReadingAnimationOf(renderer.Model) || _models.AnimationDataOf(renderer.Model) is not { } animData || animData.Skins.Count == 0 || animData.Skins[0].Joints.Length == 0)
        {
            return;
        }

        SkinData skin = animData.Skins[0];
        state ??= NewState(entity, skin);
        state.LastTick = _tick;
        state.Use(skin);
        IReadOnlyList<AnimationClipData> clips = animData.Animations;

        if (state.GraphInstance is { } graph)
        {
            if (graph.IsReading)
            {
                Finish(entity, state, skin, deltaSeconds); // it starts when its clips are there, and the entity keeps its pose until then
                return;
            }

            graph.Evaluate(skin, clips, deltaSeconds, state.CurrentPose, state.OnEvent);
            ApplyIk(state, skin);
            Finish(entity, state, skin, deltaSeconds);
            return;
        }

        AnimationClipData? fromClip = state.BlendDuration > 0f ? ClipOf(state.BlendFromAnimation, state.BlendFromClip, clips, skin) : null;
        float dt = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
        if (animator.Animation != 0 && _models.Animations.IsReading(animator.Animation))
        {
            // The clip comes in from a worker: until it is there the entity keeps its pose, or goes on with what the clip will be faded in from.
            if (fromClip is not null)
            {
                AdvanceBlendFrom(state, fromClip, dt);
                AnimationSampler.Sample(fromClip, skin, state.BlendFromTime, state.CurrentPose, state.BlendFromLoop);
                ApplyIk(state, skin);
            }

            Finish(entity, state, skin, deltaSeconds);
            return;
        }

        if (ClipOf(animator.Animation, animator.Clip, clips, skin) is { } clip)
        {
            if (animator.Playing && float.IsFinite(deltaSeconds) && deltaSeconds != 0f && float.IsFinite(animator.Speed))
            {
                float nextTime = animator.Time + (deltaSeconds * animator.Speed);
                if (animator.Loop)
                {
                    animator.Time = AnimationSampler.WrapTime(nextTime, clip.Duration, loop: true);
                }
                else
                {
                    if (nextTime >= clip.Duration)
                    {
                        animator.Time = clip.Duration;
                        animator.Playing = false;
                    }
                    else if (nextTime <= 0f)
                    {
                        animator.Time = 0f;
                        animator.Playing = false;
                    }
                    else
                    {
                        animator.Time = nextTime;
                    }
                }
            }

            AnimationSampler.Sample(clip, skin, animator.Time, state.CurrentPose, animator.Loop);
        }
        else
        {
            state.CurrentPose.ResetToRestPose(skin);
            animator.Playing &= animator.Animation == 0 || animator.Loop; // a clip that turned out not to be there has ended, for a script that waits for its end
        }

        // The fade goes on when the clip has stopped, or ended inside it: the pose would jump otherwise.
        if (fromClip is not null)
        {
            AdvanceBlendFrom(state, fromClip, dt);
            AnimationSampler.Sample(fromClip, skin, state.BlendFromTime, state.BlendFromPose, state.BlendFromLoop);

            state.BlendElapsed += dt;
            float weight = Math.Clamp(state.BlendElapsed / state.BlendDuration, 0f, 1f);
            PoseBlender.Blend(state.BlendFromPose, state.CurrentPose, weight, state.CurrentPose);

            if (state.BlendElapsed >= state.BlendDuration)
            {
                state.EndBlend();
            }
        }
        else if (state.BlendDuration > 0f)
        {
            state.EndBlend(); // nothing to fade from
        }

        ApplyIk(state, skin);
        Finish(entity, state, skin, deltaSeconds);
    }

    // The clip that is played: the one of another file when there is one, else the model's own.
    private AnimationClipData? ClipOf(uint animation, int index, IReadOnlyList<AnimationClipData> own, SkinData skin) =>
        animation != 0 ? _models.Animations.ClipFor(animation, skin) : index >= 0 && index < own.Count ? own[index] : null;

    private static void AdvanceBlendFrom(EntityAnimState state, AnimationClipData clip, float dt) =>
        state.BlendFromTime = AnimationSampler.WrapTime(state.BlendFromTime + (dt * state.BlendFromSpeed), clip.Duration, state.BlendFromLoop);

    // The skinning matrices of the pose, after whatever modifies it has had its say: the modifier works on a copy, so that what the clips do not animate is not left as it put it.
    private void Finish(Entity entity, EntityAnimState state, SkinData skin, float deltaSeconds)
    {
        state.IsPosed = true;
        if (PoseModifier is { } modifier && modifier.Wants(entity))
        {
            AnimationPose output = state.ModifiedPose ??= AnimationPose.FromRestPose(skin, state.CurrentPose.MorphWeightCount);
            if (output.JointCount != state.CurrentPose.JointCount)
            {
                output = state.ModifiedPose = AnimationPose.FromRestPose(skin, state.CurrentPose.MorphWeightCount);
            }

            output.CopyFrom(state.CurrentPose);
            state.CurrentPose.ComputeWorldMatrices(skin, state.WorldScratch);
            modifier.Modify(entity, skin, output, state.WorldScratch, float.IsFinite(deltaSeconds) ? Math.Max(deltaSeconds, 0f) : 0f);
            output.ComputeSkinningMatrices(skin, state.SkinMatrices, state.WorldScratch);
            return;
        }

        state.CurrentPose.ComputeSkinningMatrices(skin, state.SkinMatrices, state.WorldScratch);
    }

    /// <summary>Returns the evaluated skinning matrices for <paramref name="entity"/>, or empty if none.</summary>
    internal ReadOnlyMemory<Matrix4x4> GetSkinMatrices(Entity entity) =>
        _states.TryGetValue(entity.Id, out EntityAnimState? state) ? state.SkinMatrices : ReadOnlyMemory<Matrix4x4>.Empty;

    /// <summary>
    /// The id of a clip of another file, which <see cref="Animator.Animation"/> takes: <c>res://anims/walk.glb#Walk</c>, or the file alone for its first clip. The file is read once, in the background; asking for a clip before it is
    /// needed has it ready when <see cref="Play"/> names it.
    /// </summary>
    [Method]
    public uint Load(string clip) => _models.Animations.Load(clip);

    /// <summary>
    /// Starts playing <paramref name="clipName"/> on <paramref name="entity"/> from the beginning: a clip of its model, by name, or one of another file with the same skeleton, <c>res://anims/walk.glb#Walk</c> (the file alone is its
    /// first clip), which begins when it has been read. Returns false if the entity, the clip or the file is missing, or while the entity has an animation graph (<see cref="ClearGraph"/>): the graph is what plays its clips. What a
    /// file turns out not to have when it is read is in the log.
    /// </summary>
    [Method]
    public bool Play(Entity entity, string clipName, bool loop = true, float speed = 1f)
    {
        if (HasGraph(entity) || !TryResolveClip(entity, clipName, out int clipIndex, out uint animation))
        {
            return false;
        }

        if (_states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.EndBlend();
        }

        _world.Set(entity, new Animator
        {
            Animation = animation,
            Clip = clipIndex,
            Time = 0f,
            Loop = loop,
            Speed = float.IsFinite(speed) ? speed : 1f,
            Playing = true,
        });
        return true;
    }

    /// <summary>
    /// Smoothly cross-fades <paramref name="entity"/> from its current clip to <paramref name="clipName"/> over <paramref name="duration"/> seconds. Returns false when <see cref="Play"/> would.
    /// </summary>
    [Method]
    public bool CrossFade(Entity entity, string clipName, float duration, bool loop = true, float speed = 1f)
    {
        if (HasGraph(entity) || !TryResolveClip(entity, clipName, out int clipIndex, out uint animation))
        {
            return false;
        }

        if (!float.IsFinite(duration) || duration <= 0f || !_world.Has<Animator>(entity))
        {
            return Play(entity, clipName, loop, speed);
        }

        Animator anim = _world.Get<Animator>(entity);
        if (anim.Clip < 0 && anim.Animation == 0)
        {
            return Play(entity, clipName, loop, speed);
        }

        if (EnsureEntityState(entity) is { } state)
        {
            state.BlendFromClip = anim.Clip;
            state.BlendFromAnimation = anim.Animation;
            state.BlendFromTime = anim.Time;
            state.BlendFromLoop = anim.Loop;
            state.BlendFromSpeed = anim.Speed;
            state.BlendElapsed = 0f;
            state.BlendDuration = duration;
        }

        _world.Set(entity, new Animator
        {
            Animation = animation,
            Clip = clipIndex,
            Time = 0f,
            Loop = loop,
            Speed = float.IsFinite(speed) ? speed : 1f,
            Playing = true,
        });
        return true;
    }

    /// <summary>Pauses playback on <paramref name="entity"/>.</summary>
    [Method]
    public void Stop(Entity entity)
    {
        if (IsValidEntity(entity) && _world.Has<Animator>(entity))
        {
            Animator anim = _world.Get<Animator>(entity);
            anim.Playing = false;
            _world.Set(entity, anim);
        }
    }

    /// <summary>Sets the playback speed multiplier on <paramref name="entity"/>.</summary>
    [Method]
    public void SetSpeed(Entity entity, float speed)
    {
        if (IsValidEntity(entity) && float.IsFinite(speed) && _world.Has<Animator>(entity))
        {
            Animator anim = _world.Get<Animator>(entity);
            anim.Speed = speed;
            _world.Set(entity, anim);
        }
    }

    /// <summary>Returns the number of animation clips on <paramref name="entity"/>'s model, or 0.</summary>
    [Method]
    public int ClipCount(Entity entity)
    {
        if (!IsValidEntity(entity) || !_world.Has<ModelRenderer>(entity))
        {
            return 0;
        }

        uint modelId = _world.Get<ModelRenderer>(entity).Model;
        return _models.AnimationDataOf(modelId)?.Animations.Count ?? 0;
    }

    /// <summary>Returns the name of clip <paramref name="index"/> on <paramref name="entity"/>'s model, or empty string.</summary>
    [Method]
    public string ClipName(Entity entity, int index)
    {
        if (!IsValidEntity(entity) || !_world.Has<ModelRenderer>(entity))
        {
            return string.Empty;
        }

        uint modelId = _world.Get<ModelRenderer>(entity).Model;
        if (_models.AnimationDataOf(modelId) is not { } animData || index < 0 || index >= animData.Animations.Count)
        {
            return string.Empty;
        }

        return animData.Animations[index].Name;
    }

    /// <summary>Returns the duration in seconds of clip <paramref name="index"/> on <paramref name="entity"/>'s model, or 0.</summary>
    [Method]
    public float ClipDuration(Entity entity, int index)
    {
        if (!IsValidEntity(entity) || !_world.Has<ModelRenderer>(entity))
        {
            return 0f;
        }

        uint modelId = _world.Get<ModelRenderer>(entity).Model;
        if (_models.AnimationDataOf(modelId) is not { } animData || index < 0 || index >= animData.Animations.Count)
        {
            return 0f;
        }

        return animData.Animations[index].Duration;
    }

    /// <summary>
    /// Assigns an animation graph (<c>.wagh</c>) to <paramref name="entity"/>, whose clips it plays from now on, and those of other files that it names (<c>res://anims/walk.glb#Walk</c>): it starts when they have been read. Returns false if the entity has no skinned model or the graph does not load; what is wrong with the graph is in
    /// the log, and with hot reload the entity gets it when the file is right.
    /// </summary>
    [Method]
    public bool SetGraph(Entity entity, string graphPath)
    {
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(graphPath) || _files is null)
        {
            return false;
        }

        string canonical = VfsPath.Normalize(graphPath);
        if (EnsureAnimated(entity) is not { } state)
        {
            return false;
        }

        if (!_graphCache.TryGetValue(canonical, out AnimationGraphCompileResult? known) || known.Graph is null)
        {
            known = _graphCache[canonical] = LoadGraph(canonical);
        }

        CompiledAnimationGraph? compiled = known.Graph;
        state.GraphPath = canonical;
        state.GraphInstance = compiled is null ? null : new AnimationGraphInstance(compiled, _models.Animations);
        state.ApplyRootMotion();
        return compiled is not null;
    }

    /// <summary>Takes the animation graph off <paramref name="entity"/>: <see cref="Play"/> and <see cref="CrossFade"/> play its clips again.</summary>
    [Method]
    public void ClearGraph(Entity entity)
    {
        if (IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.GraphPath = null;
            state.GraphInstance = null;
        }
    }

    /// <summary>
    /// Reads the graph at <paramref name="path"/> again, and those that use it, when an entity was given one of them: the entities that have it start the new one, with their parameters. What is wrong with a graph that does not load
    /// is logged, and the old one keeps playing. Returns whether one was replaced.
    /// </summary>
    public bool ReloadGraph(string path)
    {
        string changed = VfsPath.Normalize(path);
        bool replaced = false;
        foreach (string graph in _graphCache.Where(known => known.Key == changed || known.Value.Uses.Contains(changed)).Select(static known => known.Key).ToArray())
        {
            replaced |= ReloadKnownGraph(graph);
        }

        return replaced;
    }

    private bool ReloadKnownGraph(string canonical)
    {
        AnimationGraphCompileResult result = LoadGraph(canonical);
        if (result.Graph is not { } compiled)
        {
            // The old one is kept, with what the file uses now: that may be what is wrong.
            _graphCache[canonical] = new AnimationGraphCompileResult(_graphCache[canonical].Graph, []) { Uses = result.Uses };
            return false;
        }

        _graphCache[canonical] = result;
        foreach (EntityAnimState state in _states.Values)
        {
            if (state.GraphPath == canonical)
            {
                state.GraphInstance = new AnimationGraphInstance(compiled, _models.Animations, state.GraphInstance);
                state.ApplyRootMotion();
            }
        }

        return true;
    }

    private AnimationGraphCompileResult LoadGraph(string path)
    {
        try
        {
            AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(GraphDocument.Load(_files!, path), AnimationGraphCompiler.From(_files!, _models.Assets), path);
            if (!result.Success)
            {
                Log.Error("Animation", $"The animation graph {path} does not compile: {string.Join(" ", result.Diagnostics)}");
            }

            return result;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Error("Animation", $"The animation graph {path} does not load: {exception.Message}");
            return new AnimationGraphCompileResult(null, []);
        }
    }

    /// <summary>Sets a float parameter on <paramref name="entity"/>'s animation graph.</summary>
    [Method]
    public void SetParam(Entity entity, string name, float value)
    {
        if (IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.GraphInstance?.SetParam(name, value);
        }
    }

    /// <summary>Gets a float parameter from <paramref name="entity"/>'s animation graph.</summary>
    [Method]
    public float GetParam(Entity entity, string name) =>
        IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state) && state.GraphInstance is { } g
            ? g.GetParam(name)
            : 0f;

    /// <summary>
    /// Takes the movement of <paramref name="rootJoint"/> (the first joint of the skin, when it is empty) out of the poses of <paramref name="entity"/>'s animation graph, to move the entity by (<see cref="RootMotionDelta"/>).
    /// Only the translation is taken: a turn of the joint stays in the pose. The graph can be set before or after.
    /// </summary>
    [Method]
    public void SetRootMotion(Entity entity, bool enabled, string rootJoint = "")
    {
        if (IsValidEntity(entity) && EnsureAnimated(entity) is { } state)
        {
            state.RootMotion = enabled;
            state.RootJoint = rootJoint;
            state.ApplyRootMotion();
        }
    }

    /// <summary>Returns the root-motion translation delta extracted on the last update for <paramref name="entity"/>.</summary>
    [Method]
    public Vector3 RootMotionDelta(Entity entity) =>
        IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state) && state.GraphInstance is { } g
            ? g.LastRootMotionDelta
            : Vector3.Zero;

    private EntityAnimState? EnsureEntityState(Entity entity)
    {
        if (_states.TryGetValue(entity.Id, out EntityAnimState? existing))
        {
            return existing;
        }

        if (_world.Has<ModelRenderer>(entity)
            && _models.AnimationDataOf(_world.Get<ModelRenderer>(entity).Model) is { } animData
            && animData.Skins.Count > 0)
        {
            return NewState(entity, animData.Skins[0]);
        }

        return null;
    }

    // The state of an entity that is to be animated: Update looks at the entities with an Animator.
    private EntityAnimState? EnsureAnimated(Entity entity)
    {
        EntityAnimState? state = EnsureEntityState(entity);
        if (state is not null && !_world.Has<Animator>(entity))
        {
            _world.Set(entity, new Animator { Clip = -1, Speed = 1f, Loop = true, Playing = true });
        }

        return state;
    }

    private bool HasGraph(Entity entity) => _states.TryGetValue(entity.Id, out EntityAnimState? state) && state.GraphPath is not null;

    /// <summary>
    /// Adds or updates a two-bone analytical IK constraint on <paramref name="entity"/>. <paramref name="midJoint"/> is below <paramref name="rootJoint"/> and <paramref name="tipJoint"/> below it, with other joints between them or
    /// not. Returns false if the entity has no skinned model with such a chain.
    /// </summary>
    [Method]
    public bool SetTwoBoneIk(Entity entity, string rootJoint, string midJoint, string tipJoint, Vector3 target, Vector3 pole, float weight = 1f)
    {
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(rootJoint) || string.IsNullOrEmpty(midJoint) || string.IsNullOrEmpty(tipJoint))
        {
            return false;
        }

        if (!_world.Has<ModelRenderer>(entity)
            || _models.AnimationDataOf(_world.Get<ModelRenderer>(entity).Model) is not { } animData
            || animData.Skins.Count == 0)
        {
            return false;
        }

        SkinData skin = animData.Skins[0];
        int r = skin.FindJoint(rootJoint);
        int m = skin.FindJoint(midJoint);
        int t = skin.FindJoint(tipJoint);
        if (r < 0 || m < 0 || t < 0 || !IkSolver.IsChain(skin, r, m, t))
        {
            return false;
        }

        EntityAnimState? state = EnsureAnimated(entity);
        if (state is null)
        {
            return false;
        }

        state.TwoBoneIks ??= [];
        var req = new TwoBoneIkRequest((rootJoint, midJoint, tipJoint), r, m, t, target, pole, weight);
        for (int i = 0; i < state.TwoBoneIks.Count; i++)
        {
            if (state.TwoBoneIks[i].Tip == t)
            {
                state.TwoBoneIks[i] = req;
                return true;
            }
        }

        state.TwoBoneIks.Add(req);
        return true;
    }

    /// <summary>Adds or updates a look-at IK constraint on <paramref name="entity"/>.</summary>
    [Method]
    public bool SetLookAtIk(Entity entity, string jointName, Vector3 target, Vector3 localForward, float maxAngleRadians = 1.5707964f, float weight = 1f)
    {
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(jointName))
        {
            return false;
        }

        if (!_world.Has<ModelRenderer>(entity)
            || _models.AnimationDataOf(_world.Get<ModelRenderer>(entity).Model) is not { } animData
            || animData.Skins.Count == 0)
        {
            return false;
        }

        int j = animData.Skins[0].FindJoint(jointName);
        if (j < 0)
        {
            return false;
        }

        EntityAnimState? state = EnsureAnimated(entity);
        if (state is null)
        {
            return false;
        }

        state.LookAtIks ??= [];
        var req = new LookAtIkRequest(jointName, j, target, localForward, maxAngleRadians, weight);
        for (int i = 0; i < state.LookAtIks.Count; i++)
        {
            if (state.LookAtIks[i].Joint == j)
            {
                state.LookAtIks[i] = req;
                return true;
            }
        }

        state.LookAtIks.Add(req);
        return true;
    }

    /// <summary>Clears all IK constraints on <paramref name="entity"/>.</summary>
    [Method]
    public void ClearIk(Entity entity)
    {
        if (IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.TwoBoneIks?.Clear();
            state.LookAtIks?.Clear();
        }
    }

    private static void ApplyIk(EntityAnimState state, SkinData skin)
    {
        if (state.TwoBoneIks is { Count: > 0 } twoBones)
        {
            for (int i = 0; i < twoBones.Count; i++)
            {
                TwoBoneIkRequest ik = twoBones[i];
                IkSolver.SolveTwoBone(state.CurrentPose, skin, ik.Root, ik.Mid, ik.Tip, ik.Target, ik.Pole, ik.Weight);
            }
        }

        if (state.LookAtIks is { Count: > 0 } lookAts)
        {
            for (int i = 0; i < lookAts.Count; i++)
            {
                LookAtIkRequest ik = lookAts[i];
                IkSolver.SolveLookAt(state.CurrentPose, skin, ik.Joint, ik.Target, ik.LocalForward, ik.MaxAngleRadians, ik.Weight);
            }
        }
    }

    /// <summary>Returns whether <paramref name="entity"/>'s <see cref="Animator"/> is currently playing.</summary>
    [Method]
    public bool IsPlaying(Entity entity) => IsValidEntity(entity) && _world.Has<Animator>(entity) && _world.Get<Animator>(entity).Playing;

    private bool IsValidEntity(Entity entity) => entity.Id != 0 && _world.IsAlive(entity);

    // A clip of another file is named by a path or a uid://, which no clip of a model is called.
    private bool TryResolveClip(Entity entity, string clipName, out int clipIndex, out uint animation)
    {
        clipIndex = -1;
        animation = 0;
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(clipName) || !_world.Has<ModelRenderer>(entity))
        {
            return false;
        }

        if (VfsPath.IsVirtual(clipName))
        {
            return _models.Animations.TryLoad(clipName, out animation);
        }

        uint modelId = _world.Get<ModelRenderer>(entity).Model;
        if (_models.AnimationDataOf(modelId) is not { } animData)
        {
            return false;
        }

        for (int i = 0; i < animData.Animations.Count; i++)
        {
            if (string.Equals(animData.Animations[i].Name, clipName, StringComparison.Ordinal))
            {
                clipIndex = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>Disposes the animation system and its ECS query.</summary>
    public void Dispose() => Destroy();

    /// <inheritdoc/>
    protected override void OnDestroyed()
    {
        _animators.Dispose();
        _attachments.Dispose();
        _states.Clear();
    }
}
