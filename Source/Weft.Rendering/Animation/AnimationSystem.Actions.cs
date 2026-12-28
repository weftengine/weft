using System.Collections.Generic;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

public sealed partial class AnimationSystem
{
    /// <summary>
    /// Fired when an action (<see cref="PlayAction"/>) has ended: the entity, the clip as it was named, and whether it played to its end. That is false for one that was stopped, that another took the slot of, or whose clip turned out
    /// not to be there. It is told at the end of an update, when every entity has its pose; an action that is played then goes on from the one that ended.
    /// </summary>
    [Signal]
    public Signal<Entity, string, bool> ActionEnded { get; } = new();

    /// <summary>
    /// Plays a clip once over whatever else <paramref name="entity"/> plays, its graph or a clip: an attack, a wave, a reload. It fades in and, at its end, out again. <c>animation:play_action(hero, "Wave", "", 0.2, 1, "arm_r")</c>
    /// waves with one arm while the legs walk on.
    /// </summary>
    /// <param name="entity">An entity with a skinned model.</param>
    /// <param name="clip">A clip of its model, by name, or one of another file, <c>res://anims/attacks.glb#Slash</c>: then it begins when that has been read.</param>
    /// <param name="slot">Where it plays. A slot has one action: the one before it fades out under it, and those of other slots go on. With a graph that has an Action Slot node of that name it shows there, as the node says; else over the whole pose.</param>
    /// <param name="fade">How many seconds it takes to show, and to go again at its end.</param>
    /// <param name="speed">1 as it was made. Below 0 it plays from its end to its start; at 0 it stays at its start until it is stopped (<see cref="SetActionTime"/>).</param>
    /// <param name="mask">The part of the body it is for, a mask of the model's skeleton or a joint with those that hang from it. Empty for that of the node, or the whole body.</param>
    /// <returns>Whether it plays: false when the entity has no such clip or part, which is in the log.</returns>
    [Method]
    public bool PlayAction(Entity entity, string clip, string slot = "", float fade = 0.15f, float speed = 1f, string mask = "")
    {
        if (!IsValidEntity(entity) || string.IsNullOrEmpty(clip) || EnsureAnimated(entity) is not { } state)
        {
            return false;
        }

        slot ??= "";
        mask ??= "";
        uint model = _world.Get<ModelRenderer>(entity).Model;
        uint shared = 0;
        if (VfsPath.IsVirtual(clip) ? !_models.Animations.TryLoad(clip, out shared) : !_models.IsReadingAnimationOf(model) && !HasClip(model, clip))
        {
            Log.Warn("Animation", $"The action '{clip}' cannot be played on {_models.PathOf(model)}: there is no such clip.");
            return false;
        }

        if (mask.Length > 0 && !_models.IsReadingAnimationOf(model) && _models.AnimationDataOf(model) is { Skins: { Count: > 0 } skins } && JointMasks.Find(skins[0], SkeletonOf(state, model), mask) is null)
        {
            Log.Warn("Animation", $"The action '{clip}' cannot be played on {_models.PathOf(model)}: '{mask}' is neither a mask of the model's skeleton nor a joint of it.");
            return false;
        }

        if (slot.Length > 0 && mask.Length == 0 && GraphOf(entity, out _) is { } graph && !graph.HasSlot(slot))
        {
            _models.AnimationGraphs.Warn(state.Graph, "slot " + slot, $"has no Action Slot node for '{slot}', which a script plays an action in: it shows over the whole pose");
        }

        (state.Actions ??= new ActionPlayer(_models.Animations)).Play(clip, shared, slot, fade, speed, mask);
        return true;
    }

    /// <summary>Fades out the action that plays in a slot, over <paramref name="fade"/> seconds. Returns whether one did.</summary>
    [Method]
    public bool StopAction(Entity entity, string slot = "", float fade = 0.15f) => ActionsOf(entity)?.Stop(slot ?? "", fade) ?? false;

    /// <summary>The clip of the action that plays in a slot, as <see cref="PlayAction"/> named it. Empty when none does, or it was stopped and only fades out.</summary>
    [Method]
    public string Action(Entity entity, string slot = "") => ActionsOf(entity)?.ClipIn(slot ?? "") ?? "";

    /// <summary>The second of its clip that the action of a slot is at, or -1 when none plays: to begin the next blow of a combo, or to open a parry, at the right moment.</summary>
    [Method]
    public float ActionTime(Entity entity, string slot = "") => ActionsOf(entity)?.TimeIn(slot ?? "") ?? -1f;

    /// <summary>Has the action of a slot go on from another second of its clip: to skip a part of it, or with the speed 0 to show it as far as a bow is drawn. Returns whether one plays there, and its clip has been read.</summary>
    [Method]
    public bool SetActionTime(Entity entity, float seconds, string slot = "") => ActionsOf(entity)?.SetTime(slot ?? "", seconds) ?? false;

    /// <summary>
    /// Has the action of a slot bring the entity exactly to a place: over a wall, onto a ledge, to an enemy. Between two seconds of the clip, what it moves is bent, evenly, so that the entity is there at the second one. It needs
    /// <see cref="RootMotion"/>, or a script that moves it (<see cref="SetRootMotion"/>). Call it after <see cref="PlayAction"/>, once for each part of the clip that ends at a place of its own, or every frame for a place that moves.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="position">Where it is to be, in the world. A character that has gravity, and an agent, stay on the ground: only the way over it is bent.</param>
    /// <param name="from">The second of the clip from which on it is bent.</param>
    /// <param name="to">The second it is there at.</param>
    /// <param name="rotation">Which way it is to face there. Without one it turns as the clip has it turn.</param>
    /// <param name="slot">The slot of the action.</param>
    /// <returns>Whether an action plays in the slot, on an entity with root motion.</returns>
    /// <exception cref="ValueException"><paramref name="to"/> is not after <paramref name="from"/>, or a number is not finite.</exception>
    [Method]
    public bool WarpAction(Entity entity, Double3 position, float from, float to, Quaternion? rotation = null, string slot = "")
    {
        if (!float.IsFinite(from) || !float.IsFinite(to) || !(to > from))
        {
            throw new ValueException($"the part of the clip has to begin before it ends, got {from} to {to}");
        }

        if (!double.IsFinite(position.LengthSquared()) || (rotation is { } facing && !(facing.LengthSquared() is > 0f and < float.PositiveInfinity)))
        {
            throw new ValueException("the place has to be made of finite numbers, and the rotation has to be one");
        }

        return ActionsOf(entity) is { } actions && (_world.Has<RootMotion>(entity) || _states[entity.Id].RootMotion)
            && actions.Warp(slot ?? "", position, rotation is { } way ? Quaternion.Normalize(way) : null, from, to);
    }

    private ActionPlayer? ActionsOf(Entity entity) => IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state) ? state.Actions : null;

    private bool HasClip(uint model, string name)
    {
        if (_models.AnimationDataOf(model) is { } data)
        {
            foreach (AnimationClipData clip in data.Animations)
            {
                if (clip.Name == name)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Moves the actions of an entity on. Null when it has none to show.
    private ActionPlayer? AdvanceActions(EntityAnimState state, uint model, SkinData skin, IReadOnlyList<AnimationClipData> clips, float deltaSeconds)
    {
        if (state.Actions is not { IsIdle: false } actions)
        {
            return null;
        }

        actions.Advance(skin, clips, SkeletonOf(state, model), deltaSeconds);
        return actions;
    }

    // After all entities have moved: what a script does then, a new action too, counts from the next update on.
    private void TellEndedActions()
    {
        foreach ((Entity entity, ActionEnd end) in _endedActions)
        {
            if (!IsValidEntity(entity))
            {
                continue; // one that was told before it had it removed
            }

            if (end.Problem is { } problem)
            {
                Log.Warn("Animation", $"The action '{end.Clip}' cannot be played on {(_world.Has<ModelRenderer>(entity) ? _models.PathOf(_world.Get<ModelRenderer>(entity).Model) : "its model")}: {problem}.");
            }

            ActionEnded.Emit(entity, end.Clip, end.Finished);
        }

        _endedActions.Clear();
    }
}
