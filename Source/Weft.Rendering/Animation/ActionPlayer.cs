using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>How a place that shows actions puts them over the pose under it: as a layer of an animation graph is.</summary>
/// <param name="Mask">How much of each joint, for an action that names no part of the body itself. Null for all of them.</param>
/// <param name="Adds">Whether an action is added to the pose, as what it does away from another one, and not shown in its place.</param>
/// <param name="FromRest">Whether that other pose is the rest pose, and not the start of the clip.</param>
/// <param name="InCharacter">Whether the joints are turned as they are in the character, and not relative to what they hang from.</param>
public readonly record struct ActionPlace(float[]? Mask, bool Adds = false, bool FromRest = false, bool InCharacter = false);

/// <summary>An action that has ended.</summary>
/// <param name="Clip">Its clip, as it was named.</param>
/// <param name="Finished">Whether it played to its end; false for one that was stopped, or that another took the slot of, or that could not play.</param>
/// <param name="Problem">Why it could not play, when nothing else said so yet.</param>
public readonly record struct ActionEnd(string Clip, bool Finished, string? Problem = null);

/// <summary>
/// The actions of one body: clips that play once over whatever else it plays, an attack or a wave, each in a slot. A new action in a slot fades from the one before. What plays the body moves them on (<see cref="Advance"/>) and shows
/// them over its pose (<see cref="Show"/>, <see cref="ShowOthers"/>).
/// </summary>
public sealed class ActionPlayer
{
    private const int MostInSlot = 4; // that fade over each other: a fifth takes the place of the oldest

    private readonly AnimationLibrary? _library;
    private readonly List<Action> _actions = []; // in the order they were started in
    private readonly List<ActionEnd> _ended = [];
    private SkinData? _skin;
    private IReadOnlyList<AnimationClipData>? _clips;
    private SkeletonAsset? _skeleton;
    private LayerBlender? _layers;
    private AnimationPose? _pose;
    private AnimationPose? _from;

    private sealed class Action(string clip, uint shared, string slot, string mask, float speed, float fade)
    {
        public readonly string Clip = clip;
        public readonly uint Shared = shared;
        public readonly string Slot = slot;
        public readonly string MaskName = mask;
        public readonly float Speed = speed;
        public readonly float Fade = fade;
        public AnimationClipData? Data;
        public float[]? Mask;

        /// <summary>Whether it has begun: a clip of another file begins when it has been read.</summary>
        public bool Begun;
        public float Time;
        public float Previous;

        /// <summary>For how long it has played.</summary>
        public float Elapsed;

        /// <summary>How much of it showed when another took its slot, which stays so until that one covers it. -1 while it has the slot.</summary>
        public float Held = -1f;

        /// <summary>For how long it has been fading out since it was stopped, -1 for one that was not.</summary>
        public float Leaving = -1f;
        public float LeavingFade;

        /// <summary>Whether its end has been told, or that it will not come to it.</summary>
        public bool Told;

        /// <summary>Whether it has come to its end: it stays there for one more frame, so that what is played when that is told goes on from it.</summary>
        public bool IsOver;

        public float Begins => Fade > 0f ? MathF.Min(1f, Elapsed / Fade) : 1f;

        /// <summary>How many seconds are left of it: those of its fade at the end are the last ones.</summary>
        public float Left => Speed > 0f ? (Data!.Duration - Time) / Speed : Speed < 0f ? Time / -Speed : float.PositiveInfinity;

        /// <summary>How much of it shows, before what takes its place does.</summary>
        public float Share => (Held >= 0f ? Held : Begins * (Fade > 0f ? MathF.Min(1f, Left / Fade) : 1f)) * (Leaving < 0f ? 1f : LeavingFade > 0f ? MathF.Max(0f, 1f - (Leaving / LeavingFade)) : 0f);

        public bool Is(string slot) => string.Equals(Slot, slot, StringComparison.Ordinal);
    }

    /// <summary>Creates a player with no actions.</summary>
    /// <param name="library">Where the clips of other files are; without it only those of the model are played.</param>
    public ActionPlayer(AnimationLibrary? library = null) => _library = library;

    /// <summary>Whether there is nothing to move on or to show.</summary>
    public bool IsIdle => _actions.Count == 0;

    /// <summary>
    /// Starts an action. The one that has the slot fades out under it, and is told not to have finished.
    /// </summary>
    /// <param name="clip">The clip of the model, by name; what is told of the action when it ends.</param>
    /// <param name="shared">The clip of another file instead, by its id in the library, or 0.</param>
    /// <param name="slot">The slot: empty for the one over the whole pose.</param>
    /// <param name="fade">How many seconds it takes to show, and to go again at its end.</param>
    /// <param name="speed">1 as it was made; below 0 it plays from its end to its start, and at 0 it stays until it is stopped.</param>
    /// <param name="mask">The part of the body it is for: a mask of the skeleton or a joint. Empty for that of the place it is shown at.</param>
    public void Play(string clip, uint shared = 0, string slot = "", float fade = 0f, float speed = 1f, string mask = "")
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(mask);
        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            if (_actions[i].Is(slot) && !_actions[i].Begun)
            {
                Remove(i, finished: false); // it had not even begun
            }
        }

        _actions.Add(new Action(clip, shared, slot, mask, float.IsFinite(speed) ? speed : 1f, float.IsFinite(fade) ? MathF.Max(fade, 0f) : 0f));
        _clips = null; // its names are looked up with the next frame
    }

    /// <summary>Fades out what plays in a slot. Returns whether something did.</summary>
    public bool Stop(string slot = "", float fade = 0f)
    {
        bool any = false;
        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            Action action = _actions[i];
            if (!action.Is(slot) || action.Leaving >= 0f)
            {
                continue;
            }

            any |= action.Held < 0f;
            if (!action.Begun)
            {
                Remove(i, finished: false);
                continue;
            }

            Tell(action, finished: false);
            action.Leaving = 0f;
            action.LeavingFade = float.IsFinite(fade) ? MathF.Max(fade, 0f) : 0f;
        }

        return any;
    }

    /// <summary>The clip that plays in a slot, as it was named, or null: one that was stopped or replaced and fades out is none.</summary>
    public string? ClipIn(string slot = "") => In(slot)?.Clip;

    /// <summary>The second of its clip that the action of a slot is at, or -1 when none plays.</summary>
    public float TimeIn(string slot = "") => In(slot)?.Time ?? -1f;

    /// <summary>Has the action of a slot go on from another second of its clip. Returns whether one plays.</summary>
    public bool SetTime(string slot, float seconds)
    {
        if (In(slot) is not { Data: { } clip } action || !float.IsFinite(seconds))
        {
            return false;
        }

        action.Time = action.Previous = Math.Clamp(seconds, 0f, clip.Duration);
        return true;
    }

    private Action? In(string slot)
    {
        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            if (_actions[i] is { Leaving: < 0f, Held: < 0f, Told: false } action && action.Is(slot))
            {
                return action;
            }
        }

        return null;
    }

    /// <summary>Takes the action that ended first of those that were not taken yet.</summary>
    public bool TakeEnded(out ActionEnd end)
    {
        if (_ended.Count == 0)
        {
            end = default;
            return false;
        }

        end = _ended[0];
        _ended.RemoveAt(0);
        return true;
    }

    /// <summary>Moves every action on. The body is given with each call: it may have become another one.</summary>
    /// <param name="skin">The joints.</param>
    /// <param name="clips">The clips of the model.</param>
    /// <param name="skeleton">The skeleton the model shares with others, whose masks actions can name.</param>
    /// <param name="deltaSeconds">For how long.</param>
    public void Advance(SkinData skin, IReadOnlyList<AnimationClipData> clips, SkeletonAsset? skeleton, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(skin);
        ArgumentNullException.ThrowIfNull(clips);
        if (_actions.Count == 0)
        {
            return;
        }

        float dt = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
        bool isNew = !ReferenceEquals(_skin, skin) || !ReferenceEquals(_clips, clips) || !ReferenceEquals(_skeleton, skeleton);
        if (_skin?.Joints.Length != skin.Joints.Length)
        {
            _pose = _from = null;
        }

        (_skin, _clips, _skeleton) = (skin, clips, skeleton);
        for (int i = 0; i < _actions.Count; i++)
        {
            Action action = _actions[i];
            if (isNew)
            {
                action.Data = action.Shared == 0 ? Named(clips, action.Clip) : null;
                action.Mask = action.MaskName.Length > 0 ? JointMasks.Find(skin, skeleton, action.MaskName) : null;
            }

            if (action.Shared != 0)
            {
                if (_library?.IsReading(action.Shared) == true)
                {
                    continue; // it begins when its clip is there; one that has begun keeps its pose while the file is read again
                }

                action.Data = _library?.ClipFor(action.Shared, skin);
            }

            if (action.Data is not { } clip || (action.MaskName.Length > 0 && action.Mask is null))
            {
                Remove(i--, finished: false, action.Data is null
                    ? action.Shared == 0 ? "the model has no clip of that name" : null
                    : $"'{action.MaskName}' is neither a mask of the model's skeleton nor a joint of it");
                continue;
            }

            if (!action.Begun)
            {
                TakeSlot(ref i);
                action.Begun = true;
                action.Time = action.Speed < 0f ? clip.Duration : 0f;
            }

            action.Previous = action.Time;
            action.Time = Math.Clamp(action.Time + (dt * action.Speed), 0f, clip.Duration);
            action.Elapsed += dt;
            action.Leaving += action.Leaving >= 0f ? dt : 0f;
        }

        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            Action action = _actions[i];
            if (!action.Begun || action.Data is null)
            {
                continue;
            }

            Action? next = After(i);
            if (action.Held < 0f && action.IsOver)
            {
                Remove(i, finished: true);
            }
            else if (action.Held < 0f && action.Left <= 0f)
            {
                action.IsOver = true;
                Tell(action, finished: true);
            }
            else if (next is { Begins: >= 1f } || (action.Leaving >= 0f && action.Leaving >= action.LeavingFade))
            {
                Remove(i, finished: false);
            }
            else if (next is null && action is { Held: >= 0f, Leaving: < 0f })
            {
                (action.Leaving, action.LeavingFade) = (0f, action.Fade); // the one that took its place was over before it covered it
            }
        }
    }

    // The action that is first in its slot now holds what was there under it.
    private void TakeSlot(ref int index)
    {
        Action action = _actions[index];
        int others = 0;
        for (int i = index - 1; i >= 0; i--)
        {
            Action other = _actions[i];
            if (!other.Is(action.Slot))
            {
                continue;
            }

            if (other.Held < 0f)
            {
                Tell(other, finished: false);
                other.Held = other.Leaving < 0f ? other.Share : other.Held;
            }

            if (++others >= MostInSlot)
            {
                Remove(i, finished: false);
                index--;
            }
        }
    }

    // The next that has begun in the slot of an action.
    private Action? After(int index)
    {
        for (int i = index + 1; i < _actions.Count; i++)
        {
            if (_actions[i].Begun && _actions[i].Is(_actions[index].Slot))
            {
                return _actions[i];
            }
        }

        return null;
    }

    private void Tell(Action action, bool finished, string? problem = null)
    {
        if (!action.Told)
        {
            action.Told = true;
            _ended.Add(new ActionEnd(action.Clip, finished, problem));
        }
    }

    private void Remove(int index, bool finished, string? problem = null)
    {
        Tell(_actions[index], finished, problem);
        _actions.RemoveAt(index);
    }

    private static AnimationClipData? Named(IReadOnlyList<AnimationClipData> clips, string name)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            if (string.Equals(clips[i].Name, name, StringComparison.Ordinal))
            {
                return clips[i];
            }
        }

        return null;
    }

    /// <summary>Shows the actions of a slot over <paramref name="pose"/>, those that began first under the others.</summary>
    /// <param name="slot">The slot.</param>
    /// <param name="pose">The pose, of the body that they were moved on for.</param>
    /// <param name="place">How they are put over it.</param>
    /// <param name="root">The joint of root motion.</param>
    /// <param name="rootMotion">Whether that joint stays where the clip starts, and what it moved by goes with the pose.</param>
    internal void Show(string slot, AnimationPose pose, in ActionPlace place, int root, bool rootMotion)
    {
        for (int i = 0; i < _actions.Count; i++)
        {
            if (_actions[i].Is(slot))
            {
                Show(i, pose, place, root, rootMotion);
            }
        }
    }

    /// <summary>Shows the actions of all slots but <paramref name="shown"/>, which had their place already: over the whole pose.</summary>
    internal void ShowOthers(ReadOnlySpan<string> shown, AnimationPose pose, int root, bool rootMotion)
    {
        for (int i = 0; i < _actions.Count; i++)
        {
            bool isShown = false;
            foreach (string slot in shown)
            {
                isShown |= _actions[i].Is(slot);
            }

            if (!isShown)
            {
                Show(i, pose, default, root, rootMotion);
            }
        }
    }

    private void Show(int index, AnimationPose pose, in ActionPlace place, int root, bool rootMotion)
    {
        Action action = _actions[index];
        if (!action.Begun || action.Data is not { } clip)
        {
            return;
        }

        // Under one that shows in its place it stays as it is until it is covered: both less than whole, what is under the two would show through. What is added, or for another part of the body, has to go as the next one comes.
        float weight = action.Share;
        if (After(index) is { } next && (place.Adds || next.MaskName != action.MaskName))
        {
            weight *= 1f - next.Begins;
        }

        if (weight <= 0f)
        {
            return;
        }

        SkinData skin = _skin!;
        AnimationPose layer = _pose ??= AnimationPose.FromRestPose(skin);
        AnimationSampler.Sample(clip, skin, action.Time, layer, loop: false);
        if (rootMotion && (uint)root < (uint)skin.Joints.Length)
        {
            layer.RootTravel = layer.Translations[root] - AnimationSampler.SampleTranslation(clip, skin, root, action.Previous);
            layer.Translations[root] = AnimationSampler.SampleTranslation(clip, skin, root, 0f);
        }

        float[]? mask = action.Mask ?? place.Mask;
        if ((place.Adds || place.InCharacter) && _layers?.IsFor(skin) != true)
        {
            _layers = new LayerBlender(skin);
        }

        if (place.Adds)
        {
            AnimationPose from = _from ??= AnimationPose.FromRestPose(skin);
            if (place.FromRest)
            {
                from.ResetToRestPose(skin);
            }
            else
            {
                AnimationSampler.Sample(clip, skin, 0f, from, loop: false);
            }

            _layers!.Add(pose, layer, from, weight, mask, root, place.InCharacter);
        }
        else if (place.InCharacter)
        {
            _layers!.BlendInCharacter(pose, layer, weight, mask, root);
        }
        else
        {
            PoseBlender.Blend(pose, layer, weight, pose, mask, root);
        }
    }
}
