using System;
using System.Collections.Generic;

namespace Weft.Rendering;

/// <summary>
/// What a streamed texture needs, as numbers with no GPU in them: which levels are always resident (the tail), the finest level a camera can use of a texture (from how many texels cover a world unit and how many pixels
/// do), how that wish settles into a target that does not flip every frame, and which textures lose their top levels when the memory is full. <see cref="TextureStreamer"/> runs them every frame; the tests run them alone.
/// Levels are numbered as in the texture's file: 0 is the largest, so a <b>smaller</b> number is a <b>finer</b> level.
/// </summary>
internal static class TextureStreamPolicy
{
    /// <summary>Levels whose larger side is at most this many texels are always resident.</summary>
    public const int TailMaxSize = 128;

    /// <summary>At least this many of the smallest levels are always resident (all of them when the texture has fewer).</summary>
    public const int TailMinLevels = 4;

    /// <summary>
    /// The finest level of the always-resident tail: the first level whose larger side is at most <see cref="TailMaxSize"/> texels, but never one that leaves fewer than <see cref="TailMinLevels"/> levels in the tail.
    /// A texture whose tail starts at <paramref name="cap"/> or above it has nothing to stream.
    /// </summary>
    /// <param name="width">The width of level 0.</param>
    /// <param name="height">The height of level 0.</param>
    /// <param name="levelCount">How many levels the texture has.</param>
    /// <param name="cap">The finest level the texture may ever reach (what <see cref="TextureQuality"/> and the LOD bias of the texture skip).</param>
    public static int TailTop(int width, int height, int levelCount, int cap)
    {
        int bySize = levelCount;
        for (int level = 0; level < levelCount; level++)
        {
            if (Math.Max(Math.Max(1, width >> level), Math.Max(1, height >> level)) <= TailMaxSize)
            {
                bySize = level;
                break;
            }
        }

        int byCount = Math.Max(0, levelCount - TailMinLevels);
        return Math.Max(Math.Min(bySize, byCount), cap);
    }

    /// <summary>
    /// The finest level a camera could sample of a texture that covers <paramref name="texelsPerUnit"/> texels of a world unit, at <paramref name="distance"/> from the camera: the level whose texels are about as big as the
    /// pixels there, <paramref name="detailBias"/> levels finer (the GPU samples a finer level than that on a surface seen at a slant). Clamped to <paramref name="cap"/> (finest) and <paramref name="tail"/> (coarsest).
    /// </summary>
    /// <param name="texelsPerUnit">How many texels of the texture's level 0 cover one world unit of the surface (<c>0</c> for a surface that shows no more than a point of the texture).</param>
    /// <param name="distance">The distance from the camera to the surface, in world units.</param>
    /// <param name="viewportHeight">The height of the view in pixels.</param>
    /// <param name="verticalFov">The vertical field of view in radians.</param>
    /// <param name="cap">The finest level allowed.</param>
    /// <param name="tail">The coarsest level wanted.</param>
    /// <param name="detailBias">How many levels finer than the pixel size to ask for.</param>
    public static int WantedTop(float texelsPerUnit, float distance, float viewportHeight, float verticalFov, int cap, int tail, float detailBias = 1f)
    {
        if (!(texelsPerUnit > 0f))
        {
            return tail;
        }

        float pixelsPerUnit = viewportHeight / (2f * MathF.Max(distance, 1e-3f) * MathF.Tan(verticalFov * 0.5f));
        float ratio = texelsPerUnit / MathF.Max(pixelsPerUnit, 1e-9f);
        float lod = ratio <= 1f ? 0f : MathF.Log2(ratio);
        int top = (int)MathF.Floor(lod - detailBias);
        return Math.Clamp(top, cap, Math.Max(cap, tail));
    }

    /// <summary>
    /// Settles what the frames ask for into a target: a finer level than the target is taken at once, a coarser one only when it is two or more levels coarser (one level of margin) and the target has not been needed
    /// for <paramref name="dropDelayFrames"/> frames, and then the target is a level finer than what is asked.
    /// </summary>
    /// <param name="target">The current target.</param>
    /// <param name="lastNeeded">The last tick the target (or a finer one) was asked for.</param>
    /// <param name="requested">The finest level asked for this tick.</param>
    /// <param name="tick">This tick.</param>
    /// <param name="dropDelayFrames">How many ticks a coarser request must last before the target gives detail up.</param>
    public static void Settle(ref int target, ref long lastNeeded, int requested, long tick, int dropDelayFrames)
    {
        if (requested <= target)
        {
            target = requested;
            lastNeeded = tick;
        }
        else if (requested > target + 1 && tick - lastNeeded >= dropDelayFrames)
        {
            target = requested - 1;
        }
    }

    /// <summary>One texture as the budget sees it.</summary>
    internal struct BudgetEntry
    {
        /// <summary>The bytes of the levels from level <c>i</c> to the last, so that <c>[i]</c> is what a texture whose top is <c>i</c> takes and <c>[levelCount]</c> is 0.</summary>
        public ulong[] SuffixBytes;

        /// <summary>The finest level that is resident now.</summary>
        public int Resident;

        /// <summary>The finest level the demand asks for (the tail for a texture nothing has asked for lately).</summary>
        public int Target;

        /// <summary>The finest level of the tail: nothing is ever made coarser than this.</summary>
        public int Tail;

        /// <summary>The finest level allowed.</summary>
        public int Cap;

        /// <summary>The last tick the texture was needed: of two textures the one needed longer ago loses detail first.</summary>
        public long LastNeeded;

        /// <summary>The finest level the texture should have once the plan is carried out (the result).</summary>
        public int Planned;
    }

    /// <summary>The result of <see cref="Plan"/>.</summary>
    /// <param name="Bytes">What the planned levels of all the textures take.</param>
    /// <param name="OverBudget">Whether it is more than the budget even with every texture at its tail.</param>
    internal readonly record struct BudgetResult(ulong Bytes, bool OverBudget);

    /// <summary>
    /// Plans how much of each texture is to be resident so that all fit in <paramref name="budget"/>. A texture keeps the finer of what it has and what is wanted. When that is too much, the detail beyond what is wanted goes
    /// first, the texture with the most of it first and, of two with the same, the one needed longer ago; then, if wanted detail still does not fit, whichever texture's top level takes the most bytes loses it, again the one needed
    /// longer ago first. No texture goes below its tail: when the tails alone do not fit, they stay and the result says so.
    /// </summary>
    public static BudgetResult Plan(Span<BudgetEntry> entries, ulong budget)
    {
        ulong total = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            ref BudgetEntry e = ref entries[i];
            int target = Math.Clamp(e.Target, e.Cap, e.Tail);
            int resident = Math.Clamp(e.Resident, e.Cap, e.Tail);
            e.Planned = Math.Min(resident, target);
            total += e.SuffixBytes[e.Planned];
        }

        if (total <= budget)
        {
            return new BudgetResult(total, false);
        }

        // Detail beyond what is wanted first.
        var excess = new PriorityQueue<int, (int Neg, long LastNeeded)>();
        for (int i = 0; i < entries.Length; i++)
        {
            ref BudgetEntry e = ref entries[i];
            int wanted = Math.Clamp(e.Target, e.Cap, e.Tail);
            if (e.Planned < wanted)
            {
                excess.Enqueue(i, (-(wanted - e.Planned), e.LastNeeded));
            }
        }

        while (total > budget && excess.TryDequeue(out int index, out _))
        {
            ref BudgetEntry e = ref entries[index];
            int wanted = Math.Clamp(e.Target, e.Cap, e.Tail);
            total -= e.SuffixBytes[e.Planned] - e.SuffixBytes[e.Planned + 1];
            e.Planned++;
            if (e.Planned < wanted)
            {
                excess.Enqueue(index, (-(wanted - e.Planned), e.LastNeeded));
            }
        }

        if (total <= budget)
        {
            return new BudgetResult(total, false);
        }

        // Then wanted detail: the biggest top level goes first.
        var biggest = new PriorityQueue<int, (long NegBytes, long LastNeeded)>();
        for (int i = 0; i < entries.Length; i++)
        {
            ref BudgetEntry e = ref entries[i];
            if (e.Planned < e.Tail)
            {
                biggest.Enqueue(i, (-(long)(e.SuffixBytes[e.Planned] - e.SuffixBytes[e.Planned + 1]), e.LastNeeded));
            }
        }

        while (total > budget && biggest.TryDequeue(out int index, out _))
        {
            ref BudgetEntry e = ref entries[index];
            total -= e.SuffixBytes[e.Planned] - e.SuffixBytes[e.Planned + 1];
            e.Planned++;
            if (e.Planned < e.Tail)
            {
                biggest.Enqueue(index, (-(long)(e.SuffixBytes[e.Planned] - e.SuffixBytes[e.Planned + 1]), e.LastNeeded));
            }
        }

        return new BudgetResult(total, total > budget);
    }

    /// <summary>The bytes of levels <c>i</c> to the last, for <see cref="BudgetEntry.SuffixBytes"/>, from the size of each level.</summary>
    public static ulong[] SuffixSums(IReadOnlyList<ulong> levelBytes)
    {
        ulong[] sums = new ulong[levelBytes.Count + 1];
        for (int i = levelBytes.Count - 1; i >= 0; i--)
        {
            sums[i] = sums[i + 1] + levelBytes[i];
        }

        return sums;
    }
}
