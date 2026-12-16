using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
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
    private uint _tick;

    private sealed class EntityAnimState
    {
        public AnimationPose CurrentPose;
        public AnimationPose BlendFromPose;
        public Matrix4x4[] SkinMatrices;
        public Matrix4x4[] WorldScratch;
        public int BlendFromClip = -1;
        public float BlendFromTime;
        public bool BlendFromLoop = true;
        public float BlendFromSpeed = 1f;
        public float BlendElapsed;
        public float BlendDuration;
        public uint LastTick;

        public EntityAnimState(SkinData skin, int morphCount)
        {
            CurrentPose = AnimationPose.FromRestPose(skin, morphCount);
            BlendFromPose = AnimationPose.FromRestPose(skin, morphCount);
            SkinMatrices = new Matrix4x4[skin.Joints.Length];
            WorldScratch = new Matrix4x4[skin.Joints.Length];
        }

        public void EnsureCapacity(SkinData skin)
        {
            int n = skin.Joints.Length;
            if (CurrentPose.JointCount != n)
            {
                CurrentPose = AnimationPose.FromRestPose(skin);
                BlendFromPose = AnimationPose.FromRestPose(skin);
                SkinMatrices = new Matrix4x4[n];
                WorldScratch = new Matrix4x4[n];
                BlendDuration = 0f;
                BlendFromClip = -1;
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
    }

    /// <summary>Advances all active <see cref="Animator"/> components by <paramref name="deltaSeconds"/> and updates skinning matrices.</summary>
    public void Update(float deltaSeconds)
    {
        _tick++;
        uint currentTick = _tick;

        _animators.Each((Entity entity, ref Animator animator, ref ModelRenderer renderer) =>
        {
            if (renderer.Model == 0 || _models.AnimationDataOf(renderer.Model) is not { } animData || animData.Skins.Count == 0)
            {
                return;
            }

            SkinData skin = animData.Skins[0];
            if (skin.Joints.Length == 0)
            {
                return;
            }

            if (!_states.TryGetValue(entity.Id, out EntityAnimState? state))
            {
                state = new EntityAnimState(skin, 0);
                _states[entity.Id] = state;
            }
            else
            {
                state.EnsureCapacity(skin);
            }

            state.LastTick = currentTick;
            IReadOnlyList<AnimationClipData> clips = animData.Animations;

            if (animator.Clip >= 0 && animator.Clip < clips.Count)
            {
                AnimationClipData clip = clips[animator.Clip];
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
            }

            if (animator.Playing && state.BlendDuration > 0f && state.BlendFromClip >= 0 && state.BlendFromClip < clips.Count)
            {
                AnimationClipData fromClip = clips[state.BlendFromClip];
                float dt = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
                state.BlendFromTime = AnimationSampler.WrapTime(
                    state.BlendFromTime + (dt * state.BlendFromSpeed),
                    fromClip.Duration,
                    state.BlendFromLoop);
                AnimationSampler.Sample(fromClip, skin, state.BlendFromTime, state.BlendFromPose, state.BlendFromLoop);

                state.BlendElapsed += dt;
                float weight = Math.Clamp(state.BlendElapsed / state.BlendDuration, 0f, 1f);
                PoseBlender.Blend(state.BlendFromPose, state.CurrentPose, weight, state.CurrentPose);

                if (state.BlendElapsed >= state.BlendDuration)
                {
                    state.BlendDuration = 0f;
                    state.BlendFromClip = -1;
                }
            }

            state.CurrentPose.ComputeSkinningMatrices(skin, state.SkinMatrices, state.WorldScratch);
        });

        _staleKeys.Clear();
        foreach (KeyValuePair<ulong, EntityAnimState> pair in _states)
        {
            if (pair.Value.LastTick != currentTick)
            {
                _staleKeys.Add(pair.Key);
            }
        }

        for (int i = 0; i < _staleKeys.Count; i++)
        {
            _states.Remove(_staleKeys[i]);
        }
    }

    /// <summary>Returns the evaluated skinning matrices for <paramref name="entity"/>, or empty if none.</summary>
    internal ReadOnlyMemory<Matrix4x4> GetSkinMatrices(Entity entity) =>
        _states.TryGetValue(entity.Id, out EntityAnimState? state) ? state.SkinMatrices : ReadOnlyMemory<Matrix4x4>.Empty;

    /// <summary>Starts playing <paramref name="clipName"/> on <paramref name="entity"/> from the beginning. Returns false if the entity or clip is missing.</summary>
    [Method]
    public bool Play(Entity entity, string clipName, bool loop = true, float speed = 1f)
    {
        if (!TryResolveClip(entity, clipName, out int clipIndex))
        {
            return false;
        }

        if (_states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.BlendDuration = 0f;
            state.BlendFromClip = -1;
        }

        _world.Set(entity, new Animator
        {
            Clip = clipIndex,
            Time = 0f,
            Loop = loop,
            Speed = float.IsFinite(speed) ? speed : 1f,
            Playing = true,
        });
        return true;
    }

    /// <summary>Smoothly cross-fades <paramref name="entity"/> from its current clip to <paramref name="clipName"/> over <paramref name="duration"/> seconds.</summary>
    [Method]
    public bool CrossFade(Entity entity, string clipName, float duration, bool loop = true, float speed = 1f)
    {
        if (!TryResolveClip(entity, clipName, out int clipIndex))
        {
            return false;
        }

        if (!float.IsFinite(duration) || duration <= 0f || !_world.Has<Animator>(entity))
        {
            return Play(entity, clipName, loop, speed);
        }

        Animator anim = _world.Get<Animator>(entity);
        if (anim.Clip < 0)
        {
            return Play(entity, clipName, loop, speed);
        }

        if (!_states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            if (_world.Has<ModelRenderer>(entity)
                && _models.AnimationDataOf(_world.Get<ModelRenderer>(entity).Model) is { } animData
                && animData.Skins.Count > 0)
            {
                state = new EntityAnimState(animData.Skins[0], 0);
                _states[entity.Id] = state;
            }
        }

        if (state is not null)
        {
            state.BlendFromClip = anim.Clip;
            state.BlendFromTime = anim.Time;
            state.BlendFromLoop = anim.Loop;
            state.BlendFromSpeed = anim.Speed;
            state.BlendElapsed = 0f;
            state.BlendDuration = duration;
        }

        _world.Set(entity, new Animator
        {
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

    /// <summary>Returns whether <paramref name="entity"/>'s <see cref="Animator"/> is currently playing.</summary>
    [Method]
    public bool IsPlaying(Entity entity) => IsValidEntity(entity) && _world.Has<Animator>(entity) && _world.Get<Animator>(entity).Playing;

    private bool IsValidEntity(Entity entity) => entity.Id != 0 && _world.IsAlive(entity);

    private bool TryResolveClip(Entity entity, string clipName, out int clipIndex)
    {
        clipIndex = -1;
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(clipName) || !_world.Has<ModelRenderer>(entity))
        {
            return false;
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
        _states.Clear();
    }
}
