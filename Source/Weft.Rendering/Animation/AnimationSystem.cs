using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Logging;
using Weft.Core.Numerics;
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
    private readonly Query<Animator, ModelRenderer> _animators;
    private readonly Dictionary<ulong, EntityAnimState> _states = [];
    private readonly List<ulong> _staleKeys = [];
    private readonly EachAction<Animator, ModelRenderer> _updateEntity;
    private readonly List<EntityAnimState> _posed = [];
    private readonly AttachmentSystem _attachments;
    private uint _tick;
    private float _deltaSeconds;
    private readonly List<(Entity Entity, ActionEnd End)> _endedActions = [];

    /// <summary>
    /// What changes the pose of an entity after its animation made it (the physics ragdoll, through the host): asked once a frame for each animated entity, between the pose and the skinning matrices. Null, the default, for
    /// nothing.
    /// </summary>
    public IPoseModifier? PoseModifier { get; set; }

    /// <summary>What moves the entities with a <see cref="RootMotion"/> that are not moved by their transform, such as characters; null when there is nothing of the kind.</summary>
    public IRootMotionMover? RootMotionMover { get; set; }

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
        public ActionPlayer? Actions;

        /// <summary>The graph that <see cref="GraphInstance"/> is of (<see cref="Animator.Graph"/>), and its <see cref="AnimationGraphLibrary.VersionOf"/>.</summary>
        public uint Graph;
        public int GraphVersion;
        public bool RootMotion;

        /// <summary>The skeleton that the model shares with others, and when it was looked up (<see cref="SkeletonLibrary.Version"/>): -1 for not yet.</summary>
        public SkeletonAsset? Skeleton;
        public int SkeletonVersion = -1;

        /// <summary>The masks that the graph names and the model has not, which the log has been told of.</summary>
        public IReadOnlyList<string> UnknownMasks = [];
        public string RootJoint = string.Empty;
        public RootMotionParts RootParts;
        public RootPath? Path;

        /// <summary>The entity's <see cref="RootMotion"/>, null without one, and the name of its joint.</summary>
        public RootMotion? Moves;
        public RootMotionParts Movable;
        public string MovesJoint = string.Empty;

        /// <summary>What the last update moved the root by.</summary>
        public RootStep RootStep;
        public readonly Entity Entity;
        public readonly Action<string> OnEvent;
        public List<TwoBoneIkRequest>? TwoBoneIks;
        public List<LookAtIkRequest>? LookAtIks;

        /// <summary>Whether the pose is that of the frame before, with all that was done to it: nothing is done to it again.</summary>
        public bool IsKept;

        /// <summary>Whether <see cref="CurrentPose"/> has the constraints of the skeleton in it: not when a pose modifier has the last word.</summary>
        public bool IsConstrained;

        /// <summary>How its hair swings.</summary>
        public SpringMotion? Springs;

        /// <summary>The ground under its feet.</summary>
        public FeetOf? Feet;

        /// <summary>What it looks at, and how far it has turned to it.</summary>
        public LookOf? Look;

        /// <summary>Its goals of this frame, in the system's list.</summary>
        public int FirstGoal;
        public int Goals;
        public uint LastTick;

        /// <summary>Whether <see cref="WorldScratch"/> holds the matrices of the joints in the model's space, of the pose that the skinning matrices are of.</summary>
        public bool IsPosed;

        public EntityAnimState(Entity entity, SkinData skin, Action<string> onEvent)
        {
            Entity = entity;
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
            SkeletonVersion = -1;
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

        /// <summary>Gives the graph, and what plays the clips without one, the entity's root motion setting, which is kept apart from it: it can be set before the graph is, and stays when the graph is replaced.</summary>
        public void ApplyRootMotion()
        {
            bool enabled = Moves is not null || RootMotion;
            string name = Moves is null ? RootJoint : MovesJoint;
            RootMotionParts parts = Moves is { } moves ? Movable & ~(moves.HeightInPose ? RootMotionParts.Height : 0) & ~(moves.TurnsInPose ? RootMotionParts.Turn : 0) : RootParts;
            int joint = name.Length > 0 ? Skin.FindJoint(name) : 0;
            Path = enabled && (uint)joint < (uint)Skin.Joints.Length ? new RootPath(Skin, joint, parts) : null;
            if (GraphInstance is { } graph)
            {
                (graph.RootMotion, graph.RootJointIndex, graph.RootParts) = (enabled, joint, parts);
            }
        }
    }

    /// <summary>Creates an animation system operating on <paramref name="world"/> and <paramref name="models"/>.</summary>
    public AnimationSystem(World world, ModelLibrary models)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        _world = world;
        _models = models;
        _animators = world.Query<Animator, ModelRenderer>();
        _updateEntity = UpdateEntity;
        _goalQuery = world.Query<IkGoal>();
        _findGoal = FindGoal;
        _lookQuery = world.Query<LookAt>();
        _findLook = FindLook;
        _feetQuery = world.Query<FootIk>();
        _findFeet = FindFeet;
        _attachments = new AttachmentSystem(world, models, this);
    }

    /// <summary>Fired when an animation event is crossed on an entity's <see cref="AnimationGraphInstance"/>.</summary>
    [Signal]
    public Signal<Entity, string> EventFired { get; } = new();

    /// <summary>Advances all active <see cref="Animator"/> components by <paramref name="deltaSeconds"/>, updates skinning matrices, moves the entities with a <see cref="RootMotion"/> and puts those with an <see cref="Attachment"/> where the joints now are.</summary>
    public void Update(float deltaSeconds)
    {
        _tick++;
        _deltaSeconds = deltaSeconds;
        _posed.Clear(); // of an update that did not come to its end
        _steps.Clear();
        PoseModifier?.BeginFrame();
        _animators.Each(_updateEntity);

        _staleKeys.Clear();
        foreach (KeyValuePair<ulong, EntityAnimState> pair in _states)
        {
            if (pair.Value.LastTick != _tick)
            {
                _staleKeys.Add(pair.Key);
            }
            else
            {
                while (pair.Value.Actions is { } actions && actions.TakeEnded(out ActionEnd end))
                {
                    _endedActions.Add((pair.Value.Entity, end));
                }
            }
        }

        for (int i = 0; i < _staleKeys.Count; i++)
        {
            _states.Remove(_staleKeys[i]);
        }

        bool moved = MoveEntities(deltaSeconds);
        CollectGoals();
        _lookQuery.Each(_findLook);
        _feetQuery.Each(_findFeet);
        foreach (EntityAnimState state in _posed)
        {
            Complete(state, deltaSeconds);
        }

        _attachments.Update(moved);
        TellEndedActions();
    }

    // What an entity has whose model has not been read yet: what scripts say about its animation is kept in its state until then.
    private static readonly SkinData s_unread = new("", []);

    private EntityAnimState NewState(Entity entity, SkinData skin)
    {
        var state = new EntityAnimState(entity, skin, name => EventFired.Emit(entity, name));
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
            state.RootStep = default;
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
        Follow(state, animator.Graph);
        FollowRootMotion(entity, state, renderer.Model);

        if (state.GraphInstance is { } graph)
        {
            if (graph.IsReading)
            {
                Finish(entity, state, isKept: true); // it starts when its clips are there, and the entity keeps its pose until then
                return;
            }

            graph.Skeleton = SkeletonOf(state, renderer.Model);
            graph.Actions = AdvanceActions(state, renderer.Model, skin, clips, deltaSeconds);
            graph.Evaluate(skin, clips, deltaSeconds, state.CurrentPose, state.OnEvent);
            state.RootStep = new RootStep(graph.LastRootMotionDelta, graph.LastRootMotionTurn);
            if (!ReferenceEquals(state.UnknownMasks, graph.UnknownMasks))
            {
                state.UnknownMasks = graph.UnknownMasks;
                foreach (string mask in graph.UnknownMasks)
                {
                    _models.AnimationGraphs.Warn(animator.Graph, "mask " + mask, $"has something for the part '{mask}', which is neither a mask of the skeleton of {_models.PathOf(renderer.Model)} nor a joint of it: it does not show");
                }
            }

            Finish(entity, state);
            return;
        }

        AnimationClipData? fromClip = state.BlendDuration > 0f ? ClipOf(state.BlendFromAnimation, state.BlendFromClip, clips, skin) : null;
        float dt = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
        if (animator.Animation != 0 && _models.Animations.IsReading(animator.Animation))
        {
            // The clip comes in from a worker: until it is there the entity keeps its pose, or goes on with what the clip will be faded in from.
            if (fromClip is not null)
            {
                AdvanceBlendFrom(state, fromClip, dt, state.CurrentPose);
                state.RootStep = StepOf(state);
            }

            Finish(entity, state, isKept: fromClip is null);
            return;
        }

        if (ClipOf(animator.Animation, animator.Clip, clips, skin) is { } clip)
        {
            float before = animator.Time;
            float after = before;
            if (animator.Playing && float.IsFinite(deltaSeconds) && deltaSeconds != 0f && float.IsFinite(animator.Speed))
            {
                float nextTime = animator.Time + (deltaSeconds * animator.Speed);
                if (animator.Loop)
                {
                    animator.Time = AnimationSampler.WrapTime(nextTime, clip.Duration, loop: true);
                    after = nextTime;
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

                    after = animator.Time;
                }
            }

            Pose(state, clip, before, after, animator.Loop, state.CurrentPose);
        }
        else
        {
            state.CurrentPose.ResetToRestPose(skin);
            animator.Playing &= animator.Animation == 0 || animator.Loop; // a clip that turned out not to be there has ended, for a script that waits for its end
        }

        // The fade goes on when the clip has stopped, or ended inside it: the pose would jump otherwise.
        if (fromClip is not null)
        {
            AdvanceBlendFrom(state, fromClip, dt, state.BlendFromPose);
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

        AdvanceActions(state, renderer.Model, skin, clips, deltaSeconds)?.ShowOthers([], state.CurrentPose, state.Path?.Joint ?? 0, state.Path);
        state.RootStep = StepOf(state);
        Finish(entity, state);
    }

    // The skeleton of the entity's model: looked up again when the model is another one, or a skeleton was read again.
    private SkeletonAsset? SkeletonOf(EntityAnimState state, uint model)
    {
        int version = _models.Skeletons.Version;
        if (state.SkeletonVersion != version)
        {
            (state.Skeleton, state.SkeletonVersion) = (_models.SkeletonOf(model), version);
        }

        return state.Skeleton;
    }

    // The clip that is played: the one of another file when there is one, else the model's own.
    private AnimationClipData? ClipOf(uint animation, int index, IReadOnlyList<AnimationClipData> own, SkinData skin) =>
        animation != 0 ? _models.Animations.ClipFor(animation, skin) : index >= 0 && index < own.Count ? own[index] : null;

    private static void AdvanceBlendFrom(EntityAnimState state, AnimationClipData clip, float dt, AnimationPose pose)
    {
        float before = state.BlendFromTime;
        float after = before + (dt * state.BlendFromSpeed);
        state.BlendFromTime = AnimationSampler.WrapTime(after, clip.Duration, state.BlendFromLoop);
        Pose(state, clip, before, state.BlendFromLoop ? after : state.BlendFromTime, state.BlendFromLoop, pose);
    }

    // The pose of a clip that played from one second to another, counted on through the end when it loops.
    private static void Pose(EntityAnimState state, AnimationClipData clip, float before, float after, bool loop, AnimationPose pose)
    {
        AnimationSampler.Sample(clip, state.Skin, AnimationSampler.WrapTime(after, clip.Duration, loop), pose, loop);
        state.Path?.Take(clip, pose, clip.Duration > 0f ? (double)before / clip.Duration : 0, clip.Duration > 0f ? (double)after / clip.Duration : 0, loop);
    }

    private static RootStep StepOf(EntityAnimState state) => state.Path is null ? default : new RootStep(state.CurrentPose.RootTravel, state.CurrentPose.RootTurn);

    // The first half of an entity's frame ends with its pose, and with how far that moves it.
    private void Finish(Entity entity, EntityAnimState state, bool isKept = false)
    {
        if (state is { Path: { } path, Actions: { IsIdle: false } actions })
        {
            Trs at = _world.ComputeWorldTransform(entity);
            actions.Bend(path, RootMotionMover?.PlaceOf(entity, at.Position) ?? at.Position, at.Rotation, at.Scale, ref state.RootStep);
        }

        if (state.Moves is not null && state.RootStep != default)
        {
            _steps.Add((entity, state.RootStep));
        }

        state.IsKept = isKept;
        state.IsConstrained &= isKept;
        _posed.Add(state);
    }

    // The second half of an entity's frame, when all of them have their poses and stand where those have moved them: what reaches for places in the world, and the matrices.
    private void Complete(EntityAnimState state, float deltaSeconds)
    {
        Entity entity = state.Entity;
        SkinData skin = state.Skin;
        if (!_world.IsAlive(entity))
        {
            return; // a handler of an event has destroyed it
        }

        state.IsPosed = true;
        if (!state.IsKept)
        {
            ApplyIk(state, skin);
            PlantFeet(state, deltaSeconds); // first: they move the hips, and all that is above them
            Look(state, deltaSeconds);
            ReachGoals(state);
        }

        // What the skeleton has its joints do. A part of the way is gone once for each pose: a constraint would take a pose that is kept farther each time.
        (JointConstraints? constraints, JointSprings? springs) = _world.TryGet(entity, out ModelRenderer renderer) ? _models.MovedJointsOf(renderer.Model) : default;
        bool isModified = PoseModifier is { } modifier && modifier.Wants(entity);
        if (!isModified && !state.IsConstrained)
        {
            constraints?.Apply(state.CurrentPose, skin, state.WorldScratch);
            state.IsConstrained = true;
        }

        AnimationPose output = state.CurrentPose;
        if (isModified || springs is not null)
        {
            // These work on a copy, so that what the clips do not animate is not left as they put it.
            output = state.ModifiedPose ??= AnimationPose.FromRestPose(skin, state.CurrentPose.MorphWeightCount);
            if (output.JointCount != state.CurrentPose.JointCount)
            {
                output = state.ModifiedPose = AnimationPose.FromRestPose(skin, state.CurrentPose.MorphWeightCount);
            }

            output.CopyFrom(state.CurrentPose);
        }

        if (isModified)
        {
            state.CurrentPose.ComputeWorldMatrices(skin, state.WorldScratch);
            PoseModifier!.Modify(entity, skin, output, state.WorldScratch, float.IsFinite(deltaSeconds) ? Math.Max(deltaSeconds, 0f) : 0f);
            if (!state.IsConstrained)
            {
                constraints?.Apply(output, skin, state.WorldScratch);
            }
        }

        Swing(state, springs, output, deltaSeconds);
        output.ComputeSkinningMatrices(skin, state.SkinMatrices, state.WorldScratch);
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
    /// Assigns an animation graph (<c>.wagh</c>) to <paramref name="entity"/>, whose clips it plays from now on, and those of other files that it names (<c>res://anims/walk.glb#Walk</c>): it starts when they have been read. It is
    /// the graph of the entity's <see cref="Animator"/>, where a scene has it. Returns false if the entity has no skinned model or the graph does not load; what is wrong with the graph is in the log, and with hot reload the entity gets
    /// it when the file is right.
    /// </summary>
    [Method]
    public bool SetGraph(Entity entity, string graphPath)
    {
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(graphPath))
        {
            return false;
        }

        if (EnsureAnimated(entity) is not { } state)
        {
            return false;
        }

        uint graph;
        try
        {
            graph = _models.AnimationGraphs.IdOf(graphPath);
        }
        catch (ContentException exception)
        {
            Log.Error("Animation", $"The animation graph {graphPath} cannot be played: {exception.Message}");
            return false;
        }

        ref Animator animator = ref _world.Ensure<Animator>(entity);
        animator.Graph = graph;
        _world.Modified<Animator>(entity);
        bool isFound = _models.AnimationGraphs.FindAgain(graph) is not null;
        state.GraphInstance = null; // the same graph begins again too
        state.Graph = 0;
        Follow(state, graph);
        return isFound;
    }

    /// <summary>
    /// The id of an animation graph (<c>res://hero.wagh</c>), which <see cref="Animator.Graph"/> takes: to make an entity with its graph at once. <see cref="SetGraph"/> does it for one that is there.
    /// </summary>
    [Method]
    public uint LoadGraph(string path) => _models.AnimationGraphs.Load(path);

    // Has the state play the graph that the Animator names, as it is now: one that was read again goes on with the parameters it had.
    private void Follow(EntityAnimState state, uint graph)
    {
        int version = graph == 0 ? 0 : _models.AnimationGraphs.VersionOf(graph);
        if (state.Graph == graph && state.GraphVersion == version)
        {
            return;
        }

        AnimationGraphInstance? previous = state.Graph == graph ? state.GraphInstance : null;
        state.Graph = graph;
        state.GraphVersion = version;
        state.GraphInstance = _models.AnimationGraphs.Find(graph) is { } compiled ? new AnimationGraphInstance(compiled, _models.Animations, previous) : null;
        state.ApplyRootMotion();
    }

    /// <summary>Takes the animation graph off <paramref name="entity"/>: <see cref="Play"/> and <see cref="CrossFade"/> play its clips again.</summary>
    [Method]
    public void ClearGraph(Entity entity)
    {
        if (!IsValidEntity(entity) || !_world.Has<Animator>(entity))
        {
            return;
        }

        ref Animator animator = ref _world.Ensure<Animator>(entity);
        animator.Graph = 0;
        _world.Modified<Animator>(entity);
        if (_states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            Follow(state, 0);
        }
    }

    // The graph that the entity plays, also when it was given it in this frame, by a scene or a script, or when its model has not been read yet.
    private AnimationGraphInstance? GraphOf(Entity entity, out EntityAnimState? state)
    {
        state = null;
        if (!IsValidEntity(entity))
        {
            return null;
        }

        if (_states.TryGetValue(entity.Id, out state) && state.GraphInstance is { } playing)
        {
            return playing;
        }

        if (!_world.Has<Animator>(entity) || _world.Get<Animator>(entity).Graph is not (not 0 and var graph) || EnsureEntityState(entity) is not { } made)
        {
            return null;
        }

        state = made;
        Follow(made, graph);
        return made.GraphInstance;
    }

    private bool Set(Entity entity, string name, float value, bool isTrigger = false)
    {
        if (GraphOf(entity, out EntityAnimState? state) is not { } graph)
        {
            return false;
        }

        if (!graph.SetParam(name, value))
        {
            IReadOnlyList<AnimationParameterDef> has = graph.Graph.Parameters;
            _models.AnimationGraphs.Warn(state!.Graph, name, $"has no parameter '{name}', which a script sets: {(has.Count == 0 ? "it has none" : $"it has '{string.Join("', '", has.Select(static parameter => parameter.Name))}'")}");
            return false;
        }

        if (isTrigger && graph.Graph.Parameters[graph.Graph.FindParameter(name)].Type != GraphParameterType.Trigger)
        {
            _models.AnimationGraphs.Warn(state!.Graph, name, $"has a parameter '{name}' that is no trigger, which a script sets as one: it stays set");
        }

        return true;
    }

    /// <summary>
    /// Sets a parameter of the animation graph that <paramref name="entity"/> plays to a number: the nearest whole one for a parameter that is a whole number. It can be set as soon as the entity has its graph, before its model has
    /// been read. Returns whether the graph has the parameter; a name that it has not is in the log, once.
    /// </summary>
    [Method]
    public bool SetParam(Entity entity, string name, float value) => Set(entity, name, value);

    /// <summary>The value of a parameter of the animation graph that <paramref name="entity"/> plays; 1 or 0 for yes or no (<see cref="GetFlag"/>). 0 when there is no such parameter.</summary>
    [Method]
    public float GetParam(Entity entity, string name) => GraphOf(entity, out _)?.GetParam(name) ?? 0f;

    /// <summary>Sets a parameter that is yes or no, <c>animation:set_flag(hero, "grounded", true)</c>. Returns what <see cref="SetParam"/> would.</summary>
    [Method]
    public bool SetFlag(Entity entity, string name, bool value) => Set(entity, name, value ? 1f : 0f);

    /// <summary>Whether a parameter that is yes or no is yes, or a trigger is set and no transition has used it yet.</summary>
    [Method]
    public bool GetFlag(Entity entity, string name) => GetParam(entity, name) != 0f;

    /// <summary>
    /// Sets a trigger, <c>animation:set_trigger(hero, "jump")</c>: the first transition that asks for it uses it up. Until then it stays set (<see cref="ResetTrigger"/>). Returns what <see cref="SetParam"/> would.
    /// </summary>
    [Method]
    public bool SetTrigger(Entity entity, string name) => Set(entity, name, 1f, isTrigger: true);

    /// <summary>Takes back a trigger that no transition has used: a jump that was asked for in the air, and is not to begin on landing.</summary>
    [Method]
    public bool ResetTrigger(Entity entity, string name) => Set(entity, name, 0f);

    /// <summary>
    /// The name of the state that <paramref name="entity"/>'s animation graph is in: while it goes from one to another, the one it goes to. Empty without a graph, or before its first frame. A graph with several state machines has the
    /// state of the one nearest its output, or of the one whose node <paramref name="machine"/> names, with the nodes it is inside (<c>machine/run/turns</c>).
    /// </summary>
    [Method]
    public string State(Entity entity, string machine = "") => GraphOf(entity, out _)?.StateOf(machine) ?? "";

    /// <summary>
    /// Takes the movement of <paramref name="rootJoint"/> (the first joint of the skin, when it is empty) out of the poses of <paramref name="entity"/>, of its animation graph, its clips and its actions, to move the entity by
    /// (<see cref="RootMotionDelta"/>). With <paramref name="turn"/> its turns about the up axis are taken too (<see cref="RootMotionTurn"/>); without it they stay in the pose. It can be set before the graph or after.
    /// This is for a script that moves the entity by itself; an entity with a <see cref="RootMotion"/> component is moved, as the component says.
    /// </summary>
    [Method]
    public void SetRootMotion(Entity entity, bool enabled, string rootJoint = "", bool turn = false)
    {
        if (IsValidEntity(entity) && EnsureAnimated(entity) is { } state)
        {
            state.RootMotion = enabled;
            state.RootJoint = rootJoint ?? "";
            state.RootParts = RootMotionParts.Travel | RootMotionParts.Height | (turn ? RootMotionParts.Turn : 0);
            state.ApplyRootMotion();
        }
    }

    /// <summary>What the last update moved the root of <paramref name="entity"/> by, in the space of the model as it stood before: turn it by the entity's rotation to move the entity.</summary>
    [Method]
    public Vector3 RootMotionDelta(Entity entity) => RootStepOf(entity).Travel;

    /// <summary>How the last update turned the root of <paramref name="entity"/>, for one whose turns are taken (<see cref="SetRootMotion"/>): what the entity's rotation is multiplied by, after it was moved.</summary>
    [Method]
    public Quaternion RootMotionTurn(Entity entity) => RootStepOf(entity).Turn is not 0f and var turn ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn) : Quaternion.Identity;

    private RootStep RootStepOf(Entity entity) => IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state) ? state.RootStep : default;

    private EntityAnimState? EnsureEntityState(Entity entity)
    {
        if (_states.TryGetValue(entity.Id, out EntityAnimState? existing))
        {
            return existing;
        }

        if (!_world.Has<ModelRenderer>(entity))
        {
            return null;
        }

        uint model = _world.Get<ModelRenderer>(entity).Model;
        if (_models.IsReadingAnimationOf(model))
        {
            return NewState(entity, s_unread);
        }

        return _models.AnimationDataOf(model) is { Skins: { Count: > 0 } skins } ? NewState(entity, skins[0]) : null;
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

    private bool HasGraph(Entity entity) => IsValidEntity(entity) && _world.Has<Animator>(entity) && _world.Get<Animator>(entity).Graph != 0;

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
        _goalQuery.Dispose();
        _lookQuery.Dispose();
        _feetQuery.Dispose();
        _attachments.Dispose();
        _states.Clear();
    }
}
