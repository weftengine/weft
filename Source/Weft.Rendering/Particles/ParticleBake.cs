using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Weft.Content.Effects;

namespace Weft.Rendering;

/// <summary>
/// Turns an <see cref="EmitterDesc"/> into the <see cref="GpuEmitter"/> the particle passes read: the numbers go into the rows, and the curves of size and speed over life and the colour gradient are sampled 64 times each
/// (<see cref="GpuEmitter.Samples"/>), the first at the particle's birth and the last at its death. A pure function of the description, so an effect read again from its file bakes again.
/// </summary>
public static class ParticleBake
{
    /// <summary>The bits of <see cref="GpuEmitter.Motion"/>'s last number.</summary>
    public static class MotionBits
    {
        /// <summary>The particles move with the emitter.</summary>
        public const uint Local = 1;

        /// <summary>The flipbook plays from its first frame to its last over a particle's life.</summary>
        public const uint FrameOverLife = 2;

        /// <summary>Each particle starts on a frame of its own.</summary>
        public const uint RandomFrame = 4;
    }

    /// <summary>The bits of <see cref="GpuEmitter.Misc"/>'s third number (read by the passes of the next step of the particles; kept in the record from the start).</summary>
    public static class MiscBits
    {
        /// <summary>Particles bounce off the depth buffer.</summary>
        public const uint DepthCollision = 1;

        /// <summary>The scene's lights light the particles.</summary>
        public const uint Lit = 2;

        /// <summary>The emitter's particles are sorted far to near.</summary>
        public const uint SortByDepth = 4;
    }

    /// <summary>
    /// The record of <paramref name="emitter"/>. <paramref name="textureIndex"/> is the bindless index of its texture, <see cref="GpuEmitter.NoTexture"/> for the engine's dot. The emitter is baked as the file says: the
    /// scale of the instance that plays it is the job's, not the record's.
    /// </summary>
    public static GpuEmitter Bake(EmitterDesc emitter, uint textureIndex = GpuEmitter.NoTexture)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        var record = new GpuEmitter
        {
            Shape = new Vector4(Bits((uint)emitter.ShapeKind), emitter.ShapeRadius, emitter.ShapeAngle, emitter.ShapeArc),
            ShapeSize = new Vector4(emitter.ShapeSize, Bits(emitter.ShapeSurface ? 1u : 0u)),
            Life = new Vector4(emitter.LifetimeMin, emitter.LifetimeMax, emitter.SpeedMin, emitter.SpeedMax),
            StartSize = new Vector4(emitter.SizeMin, emitter.SizeMax, emitter.RotationMin, emitter.RotationMax),
            Motion = new Vector4(
                emitter.SpinMin,
                emitter.SpinMax,
                emitter.Drag,
                Bits((emitter.Space == EmitterSpace.Local ? MotionBits.Local : 0u) | (emitter.FrameOverLife ? MotionBits.FrameOverLife : 0u) | (emitter.RandomFrame ? MotionBits.RandomFrame : 0u))),
            Gravity = new Vector4(emitter.Gravity, 0f),
            Color = new Vector4(new Vector3(emitter.Color.X, emitter.Color.Y, emitter.Color.Z) * emitter.Intensity, emitter.Color.W),
            Render = new Vector4(emitter.Softness, emitter.FramesPerSecond, Bits((uint)emitter.Blend), Bits(textureIndex)),
            Flipbook = new Vector4(Bits((uint)Math.Max(emitter.FlipbookColumns, 1)), Bits((uint)Math.Max(emitter.FlipbookRows, 1)), Bits((uint)emitter.Facing), emitter.Stretch),
            Forces = new Vector4(emitter.Noise, emitter.NoiseFrequency, emitter.NoiseScroll, emitter.InheritVelocity),
            Misc = new Vector4(
                Bits(emitter.Seed),
                Bits((uint)emitter.Capacity),
                Bits((emitter.Collision == ParticleCollisionKind.Depth ? MiscBits.DepthCollision : 0u) | (emitter.Lit ? MiscBits.Lit : 0u) | (emitter.Sort == ParticleSort.Depth ? MiscBits.SortByDepth : 0u)),
                emitter.PrewarmSpan),
            Collision = new Vector4(emitter.Bounce, emitter.Friction, emitter.LifetimeLoss, emitter.RadiusScale),
        };

        for (int i = 0; i < GpuEmitter.Samples; i++)
        {
            float t = i / (float)(GpuEmitter.Samples - 1);
            float size = Finite(emitter.SizeOverLife.Evaluate(t), 1f);
            float speed = Finite(emitter.SpeedOverLife.Evaluate(t), 1f);
            Vector4 value = record.SizeSpeed[i / 2];
            if ((i & 1) == 0)
            {
                value.X = size;
                value.Y = speed;
            }
            else
            {
                value.Z = size;
                value.W = speed;
            }

            record.SizeSpeed[i / 2] = value;
            record.Colors[i] = Gradient(emitter.ColorOverLife, t);
        }

        return record;
    }

    /// <summary>The colour gradient at <paramref name="t"/>: the stops (sorted by their position) blended linearly, the first and last held beyond their ends; white (multiplying by nothing) with no stops.</summary>
    public static Vector4 Gradient(IReadOnlyList<ColorStop> stops, float t)
    {
        ArgumentNullException.ThrowIfNull(stops);
        if (stops.Count == 0)
        {
            return Vector4.One;
        }

        if (t <= stops[0].T)
        {
            return stops[0].Color;
        }

        for (int i = 1; i < stops.Count; i++)
        {
            ColorStop next = stops[i];
            if (t <= next.T)
            {
                ColorStop previous = stops[i - 1];
                float span = next.T - previous.T;
                return span <= 1e-6f ? next.Color : Vector4.Lerp(previous.Color, next.Color, (t - previous.T) / span);
            }
        }

        return stops[^1].Color;
    }

    private static float Finite(float value, float fallback) => float.IsFinite(value) ? value : fallback;

    // Not inlined: the optimised code of .NET 10's JIT (and so NativeAOT's) loads four bytes for `UInt32BitsToSingle((uint)x)` when x is a byte-sized property such as an enum of the emitter, and the bytes of the fields after it end
    // up in the record (a cone's kind came out as 0x01000004). A call takes the widened value in a register.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float Bits(uint value) => BitConverter.UInt32BitsToSingle(value);
}
