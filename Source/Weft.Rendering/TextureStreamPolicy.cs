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

    /// <summary>The widest anisotropic filtering the materials' samplers allow: <c>MAX_ANISOTROPY</c> in <c>forward.slang</c> and the sampler's maximum (<see cref="GpuModel.CreateSampler"/>).</summary>
    public const float MaxAnisotropy = 8f;

    /// <summary>What the feedback buffer holds for a stream id nothing sampled in the frame.</summary>
    public const uint NoFeedback = 0xFFFFFFFFu;

    /// <summary>"No request" for the functions below: a level that is coarser than any.</summary>
    public const int None = int.MaxValue;

    /// <summary>
    /// The level of detail the sampler uses for a footprint of <paramref name="dx"/> and <paramref name="dy"/> (how far the texture coordinates move over a pixel along the screen's x and y), in texels of the texture's
    /// full size <paramref name="width"/> by <paramref name="height"/>: what <c>footprintLevel</c> in <c>forward.slang</c> computes. It is absolute: the same whatever levels the texture's image has resident.
    /// The footprint is the ellipse of the two vectors; its longer axis is the isotropic footprint, and the anisotropic filtering takes as many samples along it as the ratio of the longer to the shorter axis, at most
    /// <see cref="MaxAnisotropy"/>, each seen at the footprint of the longer axis over their number: so the level is that of the SHORTER axis, unless the ratio is over the limit, where it is the longer axis over the
    /// limit. A surface seen at a slant is thereby sampled at a finer level than its longer axis suggests. (The GPUs round the number of samples in ways that differ; this is the finest of them, the safe one to load for.)
    /// Returns <see cref="float.NaN"/> for a footprint without width (the texture coordinates do not vary: nothing asks for detail).
    /// </summary>
    public static float FootprintLevel(System.Numerics.Vector2 dx, System.Numerics.Vector2 dy, int width, int height)
    {
        var size = new System.Numerics.Vector2(width, height);
        System.Numerics.Vector2 tx = dx * size;
        System.Numerics.Vector2 ty = dy * size;
        float lx = tx.LengthSquared();
        float ly = ty.LengthSquared();
        float major = MathF.Sqrt(MathF.Max(lx, ly));
        float minor = MathF.Sqrt(MathF.Min(lx, ly));
        if (!(major > 1e-10f) || major > 1e10f)
        {
            return float.NaN;
        }

        return MathF.Log2(MathF.Max(minor, major / MaxAnisotropy));
    }

    /// <summary>The whole level a footprint is sampled at that the feedback records: <see cref="FootprintLevel"/> rounded down, and never below 0 (what the shader writes); <see cref="NoFeedback"/> for a footprint without width.</summary>
    public static uint FeedbackValue(float footprintLevel) => float.IsNaN(footprintLevel) ? NoFeedback : footprintLevel <= 0f ? 0u : (uint)MathF.Min(footprintLevel, 30f);

    /// <summary>
    /// The finest level a texture should have for a value of the feedback buffer: the level it was sampled at, one finer (a margin: the camera moves, and the load takes frames), between <paramref name="cap"/> and
    /// <paramref name="tail"/>; <see cref="None"/> when nothing sampled the texture.
    /// </summary>
    public static int WantedFromFeedback(uint value, int cap, int tail) =>
        value == NoFeedback ? None : Math.Clamp((int)Math.Min(value, 1000u) - 1, cap, Math.Max(cap, tail));

    /// <summary>What the GPU's feedback and the CPU's estimate have told about one texture, and when (see <see cref="Demand"/>).</summary>
    internal struct FeedbackState
    {
        /// <summary>A tick that is long ago.</summary>
        public const long Never = long.MinValue / 4;

        /// <summary>The last tick the feedback saw the texture.</summary>
        public long LastObserved;

        /// <summary>The finest level the feedback has asked for lately: a coarser one replaces it only when no finer one was seen for the grace period.</summary>
        public int Held;

        /// <summary>The last tick the feedback asked for <see cref="Held"/> or finer.</summary>
        public long HeldTick;

        /// <summary>The last tick the estimate had the texture in view (with the margin).</summary>
        public long LastCandidate;

        /// <summary>The tick the texture came in view (the first of a run of ticks the estimate had it).</summary>
        public long CandidateSince;

        /// <summary>A state for a texture nobody has told anything about.</summary>
        public static FeedbackState New => new() { LastObserved = Never, Held = None, HeldTick = Never, LastCandidate = Never, CandidateSince = Never };
    }

    /// <summary>
    /// What a texture that the GPU's feedback watches asks for this tick, as the finest level wanted, or <see cref="None"/> when it asks for nothing (it wants only its tail, and the memory it takes beyond is the
    /// first to go). The feedback is the authority: a texture seen by it in the last <paramref name="graceFrames"/> ticks wants the finest level it was seen at in that time (the feedback is sparse, and a texture that few pixels show
    /// is missed by some frames; the grace period is also how long an occluded or off-screen texture takes to give its detail up). A texture it has not seen lately is asked for only as a prefetch: while the estimate has
    /// it in view (a box in front of the camera, with a margin, which does not know occlusion) for the first <paramref name="prefetchFrames"/> ticks of a run, so that a turn of the camera finds the textures that come
    /// into view already loaded, <paramref name="prefetchSlack"/> levels coarser than the estimate, so that a wall behind another does not get full detail. After the prefetch period the texture has to be seen.
    /// </summary>
    /// <param name="state">What was told before; updated.</param>
    /// <param name="tick">This tick.</param>
    /// <param name="feedbackTop">The finest level the feedback wants this tick (<see cref="WantedFromFeedback"/>), or <see cref="None"/> when it did not see the texture.</param>
    /// <param name="estimateTop">The finest level the estimate wants this tick, or <see cref="None"/> when the texture is not in view.</param>
    /// <param name="cap">The finest level the texture may reach.</param>
    /// <param name="tail">The coarsest level wanted.</param>
    /// <param name="graceFrames">For how many ticks the feedback's word stands after the last time it saw the texture.</param>
    /// <param name="prefetchFrames">For how many ticks after it came in view the estimate may ask for a texture the feedback has not seen.</param>
    /// <param name="prefetchSlack">How many levels coarser than the estimate the prefetch asks.</param>
    public static int Demand(ref FeedbackState state, long tick, int feedbackTop, int estimateTop, int cap, int tail, int graceFrames, int prefetchFrames, int prefetchSlack = 2)
    {
        if (feedbackTop != None)
        {
            // Sightings are sparse (a pixel in 16) and come from several renderers a frame or two apart: the finest level of the grace period stands, so that the request does not follow the noise.
            state.LastObserved = tick;
            if (feedbackTop <= state.Held || tick - state.HeldTick >= graceFrames)
            {
                state.Held = feedbackTop;
                state.HeldTick = tick;
            }
        }

        if (estimateTop != None)
        {
            if (tick - state.LastCandidate > 1)
            {
                state.CandidateSince = tick;
            }

            state.LastCandidate = tick;
        }

        if (tick - state.LastObserved <= graceFrames)
        {
            return state.Held;
        }

        if (estimateTop != None && tick - state.CandidateSince < prefetchFrames)
        {
            return Math.Clamp(estimateTop + prefetchSlack, cap, Math.Max(cap, tail));
        }

        return None;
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
