using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Numerics;

namespace Weft.Rendering.Animation;

public sealed partial class ActionPlayer
{
    // A part of a clip that ends with the character at a place of the world.
    private readonly record struct Window(float From, float To, Double3 Position, Quaternion? Rotation);

    private sealed partial class Action
    {
        /// <summary>What is bent of its movement, in the order of its clip. Null for nothing.</summary>
        public List<Window>? Windows;
    }

    /// <summary>
    /// Has the action of a slot bring the character to a place: what its clip moves between two seconds is bent so that it is there at the second one. It takes the place of what was asked for the same part of the clip. Returns whether an
    /// action plays there.
    /// </summary>
    /// <param name="slot">The slot.</param>
    /// <param name="position">Where to, in the world.</param>
    /// <param name="rotation">Which way it is to face there, or null for the way the clip has it face.</param>
    /// <param name="from">The second of the clip from which on it is bent.</param>
    /// <param name="to">The one it is there at.</param>
    public bool Warp(string slot, Double3 position, Quaternion? rotation, float from, float to)
    {
        if (In(slot) is not { } action)
        {
            return false;
        }

        List<Window> windows = action.Windows ??= [];
        int at = 0;
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            if (windows[i].From < to && windows[i].To > from)
            {
                windows.RemoveAt(i);
            }
        }

        while (at < windows.Count && windows[at].From < from)
        {
            at++;
        }

        windows.Insert(at, new Window(from, to, position, rotation));
        return true;
    }

    /// <summary>Bends the movement of the last frame, when an action is in a part that was asked for with <see cref="Warp"/>: that action alone then moves the character.</summary>
    /// <param name="path">What takes the movement out of clips.</param>
    /// <param name="position">Where the character is.</param>
    /// <param name="rotation">Which way it faces.</param>
    /// <param name="scale">How big it is.</param>
    /// <param name="step">The movement.</param>
    internal void Bend(RootPath path, Double3 position, Quaternion rotation, Vector3 scale, ref RootStep step)
    {
        for (int i = _actions.Count - 1; i >= 0; i--)
        {
            if (_actions[i] is { Windows: { } windows, Begun: true, Held: < 0f, Leaving: < 0f, Data: { } clip } action && action.Time != action.Previous
                && Bent(path, clip, windows, action.Previous, action.Time, position, rotation, scale) is { } bent)
            {
                step = bent;
                return;
            }
        }
    }

    // The clip's own movement from one second to another, with the parts in windows bent. Null when no window is in it.
    private static RootStep? Bent(RootPath path, AnimationClipData clip, List<Window> windows, float from, float to, Double3 position, Quaternion rotation, Vector3 scale)
    {
        bool back = to < from;
        float at = from;
        RootStep moved = default;
        bool any = false;
        for (int i = 0; i < windows.Count; i++)
        {
            Window window = windows[back ? windows.Count - 1 - i : i];
            float first = Math.Clamp(back ? window.To : window.From, 0f, clip.Duration);
            float last = Math.Clamp(back ? window.From : window.To, 0f, clip.Duration);
            float begins = back ? MathF.Min(at, first) : MathF.Max(at, first);
            float ends = back ? MathF.Max(to, last) : MathF.Min(to, last);
            if (back ? ends >= begins : ends <= begins)
            {
                continue;
            }

            any = true;
            moved = moved.Then(path.Between(clip, at, begins));
            RootStep whole = path.Between(clip, begins, last);
            RootStep part = path.Between(clip, begins, ends);

            // The way from here to the place, and what the rest of the clip does not do of it. That is made up for evenly, a little in each frame; the last one ends there.
            Vector3 away = Vector3.Transform((Vector3)(window.Position - position), Quaternion.Conjugate(rotation));
            var place = new RootStep(new Vector3(Unscaled(away.X, scale.X), Unscaled(away.Y, scale.Y), Unscaled(away.Z, scale.Z)), window.Rotation is { } facing ? TurnOf(Quaternion.Conjugate(rotation) * facing) : 0f);
            RootStep missing = moved.Back().Then(place);
            float share = (ends - begins) / (last - begins);
            Vector3 travel = missing.Travel - whole.Travel;
            travel = new Vector3(
                (path.Parts & RootMotionParts.Travel) != 0 ? travel.X : 0f,
                (path.Parts & RootMotionParts.Height) != 0 ? travel.Y : 0f,
                (path.Parts & RootMotionParts.Travel) != 0 ? travel.Z : 0f);
            float turn = window.Rotation is not null && (path.Parts & RootMotionParts.Turn) != 0 ? RootStep.Wrapped(missing.Turn - whole.Turn) : 0f;
            moved = moved.Then(new RootStep(part.Travel + (travel * share), part.Turn + (turn * share)));
            at = ends;
        }

        return any ? moved.Then(path.Between(clip, at, to)) : null;
    }

    private static float Unscaled(float value, float scale) => MathF.Abs(scale) > 1e-6f ? value / scale : 0f;

    private static float TurnOf(Quaternion rotation) => RootStep.Wrapped(2f * MathF.Atan2(rotation.Y, rotation.W));
}
