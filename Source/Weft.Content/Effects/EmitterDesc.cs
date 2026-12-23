using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Assets;
using Weft.Core.Numerics;

namespace Weft.Content.Effects;

/// <summary>Whether the particles of an emitter stay where they were spawned or move with the emitter.</summary>
public enum EmitterSpace : byte
{
    /// <summary>A particle stays where it was spawned, however the emitter moves later.</summary>
    World = 0,

    /// <summary>Particles move with the emitter.</summary>
    Local = 1,
}

/// <summary>The shape particles are spawned in; it also gives them their direction.</summary>
public enum EmitterShapeKind : byte
{
    /// <summary>One point, every direction.</summary>
    Point = 0,

    /// <summary>A ball, going outward.</summary>
    Sphere = 1,

    /// <summary>The upper half of a ball, going outward.</summary>
    Hemisphere = 2,

    /// <summary>A box, going up.</summary>
    Box = 3,

    /// <summary>A disc going up and spreading by <see cref="EmitterDesc.ShapeAngle"/>.</summary>
    Cone = 4,

    /// <summary>A ring or a disc in the horizontal plane, going outward.</summary>
    Circle = 5,
}

/// <summary>What a particle does when it meets a surface.</summary>
public enum ParticleCollisionKind : byte
{
    /// <summary>Nothing: particles pass through everything.</summary>
    None = 0,

    /// <summary>Particles bounce off the surfaces the frame's depth buffer shows.</summary>
    Depth = 1,
}

/// <summary>How a particle mixes with the picture behind it.</summary>
public enum ParticleBlend : byte
{
    /// <summary>Adds its light.</summary>
    Additive = 0,

    /// <summary>A see-through layer.</summary>
    Alpha = 1,

    /// <summary>The colour is multiplied by the alpha already.</summary>
    Premultiplied = 2,
}

/// <summary>How a particle's quad is turned.</summary>
public enum ParticleFacing : byte
{
    /// <summary>Towards the camera.</summary>
    Camera = 0,

    /// <summary>Along its motion, stretched by its speed.</summary>
    Velocity = 1,

    /// <summary>Flat, facing up.</summary>
    Horizontal = 2,
}

/// <summary>The order the particles of one emitter are drawn in.</summary>
public enum ParticleSort : byte
{
    /// <summary>The order they are kept in.</summary>
    None = 0,

    /// <summary>Far to near.</summary>
    Depth = 1,
}

/// <summary>A number of particles spawned at once (<c>&lt;Burst&gt;</c>).</summary>
/// <param name="Time">Seconds after the emitter's delay (in each cycle of a looping emitter), 0 or more.</param>
/// <param name="Count">How many particles, 0 to 65536.</param>
/// <param name="Cycles">How many times it goes off, one <paramref name="Interval"/> after the one before; 0 for as long as the emitter plays.</param>
/// <param name="Interval">Seconds between two goings off, 0.01 or more.</param>
public sealed record BurstDesc(float Time = 0f, int Count = 10, int Cycles = 1, float Interval = 0.1f);

/// <summary>A colour of a particle's colour gradient (<c>&lt;Stop&gt;</c>).</summary>
/// <param name="T">The age as a fraction of the particle's life, 0 to 1.</param>
/// <param name="Color">The linear colour: red, green, blue and alpha.</param>
public readonly record struct ColorStop(float T, Vector4 Color);

/// <summary>
/// One emitter of an <see cref="EffectAsset"/>, with every value resolved: the default of the format where the file said nothing, and a value that was out of its range brought into it. Angles are in radians (the file has degrees),
/// colours are linear, lengths are in metres and times in seconds. The object is immutable; a <c>with</c> copy changes some of it. The meaning of each field, and its range and default, is the page of the <c>.wfx</c> format in the manual.
/// </summary>
public sealed record EmitterDesc
{
    /// <summary>The most particles one emitter may hold alive.</summary>
    public const int MaxCapacity = 65536;

    /// <summary>The most bursts an emitter may have.</summary>
    public const int MaxBursts = 16;

    /// <summary>The most stops a colour gradient may have.</summary>
    public const int MaxStops = 16;

    /// <summary>The longest life a particle may have, in seconds.</summary>
    public const float MaxLifetime = 600f;

    /// <summary>The shortest life a particle may have, in seconds.</summary>
    public const float MinLifetime = 0.01f;

    /// <summary>A name to tell the emitter from the others.</summary>
    public string Name { get; init; } = "";

    /// <summary>The most particles alive at once, 1 to <see cref="MaxCapacity"/>.</summary>
    public int Capacity { get; init; } = 256;

    /// <summary>Whether particles stay in the world or move with the emitter.</summary>
    public EmitterSpace Space { get; init; } = EmitterSpace.World;

    /// <summary>The seconds the emitter spawns for in each cycle, 0.01 or more.</summary>
    public float Duration { get; init; } = 1f;

    /// <summary>Whether the emitter starts again when its duration is over.</summary>
    public bool Loop { get; init; } = true;

    /// <summary>Seconds before the emitter begins, 0 or more.</summary>
    public float Delay { get; init; }

    /// <summary>For a looping emitter: it starts as if it had run one duration already.</summary>
    public bool Prewarm { get; init; }

    /// <summary>The emitter's own seed for its random choices; 0 leaves it to the instance.</summary>
    public uint Seed { get; init; }

    /// <summary>Particles per second, 0 to 100000.</summary>
    public float Rate { get; init; } = 10f;

    /// <summary>Particles per metre the emitter moves, 0 to 100000.</summary>
    public float RateOverDistance { get; init; }

    /// <summary>The bursts, at most <see cref="MaxBursts"/>.</summary>
    public IReadOnlyList<BurstDesc> Bursts { get; init; } = [];

    /// <summary>The shape particles spawn in.</summary>
    public EmitterShapeKind ShapeKind { get; init; } = EmitterShapeKind.Point;

    /// <summary>The radius in metres of a sphere, hemisphere, cone or circle.</summary>
    public float ShapeRadius { get; init; } = 0.5f;

    /// <summary>The half angle of a cone in radians, 0 to a quarter turn.</summary>
    public float ShapeAngle { get; init; } = EffectAsset.Radians(25f);

    /// <summary>The size in metres of a box.</summary>
    public Vector3 ShapeSize { get; init; } = Vector3.One;

    /// <summary>Whether particles spawn on the surface of the shape instead of inside it.</summary>
    public bool ShapeSurface { get; init; }

    /// <summary>The part of a circle, sphere, hemisphere or cone that is used, in radians, 0 to a full turn.</summary>
    public float ShapeArc { get; init; } = EffectAsset.Radians(360f);

    /// <summary>The shortest life of a particle in seconds, <see cref="MinLifetime"/> to <see cref="MaxLifetime"/>.</summary>
    public float LifetimeMin { get; init; } = 1f;

    /// <summary>The longest life of a particle in seconds, not below <see cref="LifetimeMin"/>.</summary>
    public float LifetimeMax { get; init; } = 1f;

    /// <summary>The slowest start speed in metres per second.</summary>
    public float SpeedMin { get; init; } = 1f;

    /// <summary>The fastest start speed in metres per second.</summary>
    public float SpeedMax { get; init; } = 1f;

    /// <summary>How much of the emitter's velocity a particle starts with, 0 to 1.</summary>
    public float InheritVelocity { get; init; }

    /// <summary>The smallest start size in metres.</summary>
    public float SizeMin { get; init; } = 0.1f;

    /// <summary>The largest start size in metres.</summary>
    public float SizeMax { get; init; } = 0.1f;

    /// <summary>The smallest start rotation in radians.</summary>
    public float RotationMin { get; init; }

    /// <summary>The largest start rotation in radians.</summary>
    public float RotationMax { get; init; }

    /// <summary>The slowest turn in radians per second.</summary>
    public float SpinMin { get; init; }

    /// <summary>The fastest turn in radians per second.</summary>
    public float SpinMax { get; init; }

    /// <summary>The acceleration in metres per second squared, in the world's axes.</summary>
    public Vector3 Gravity { get; init; }

    /// <summary>How quickly the air slows a particle, 0 to 1000.</summary>
    public float Drag { get; init; }

    /// <summary>The strength of the curl noise, 0 to 1000.</summary>
    public float Noise { get; init; }

    /// <summary>The swirls of the noise per metre, 0.001 to 1000.</summary>
    public float NoiseFrequency { get; init; } = 1f;

    /// <summary>How fast the noise pattern moves, in metres per second.</summary>
    public float NoiseScroll { get; init; }

    /// <summary>What a particle does when it meets a surface.</summary>
    public ParticleCollisionKind Collision { get; init; } = ParticleCollisionKind.None;

    /// <summary>The part of its speed a bouncing particle keeps, 0 to 1.</summary>
    public float Bounce { get; init; } = 0.5f;

    /// <summary>The part of its sideways speed a bouncing particle loses, 0 to 1.</summary>
    public float Friction { get; init; }

    /// <summary>The part of its remaining life a particle loses at each bounce, 0 to 1.</summary>
    public float LifetimeLoss { get; init; }

    /// <summary>How big a particle is for collisions compared to its size, 0 to 10.</summary>
    public float RadiusScale { get; init; } = 1f;

    /// <summary>The linear colour a particle starts with: red, green and blue of 0 or more, alpha of 0 to 1.</summary>
    public Vector4 Color { get; init; } = Vector4.One;

    /// <summary>A multiplier of the colour's red, green and blue, 0 or more.</summary>
    public float Intensity { get; init; } = 1f;

    /// <summary>The colour gradient over a particle's life, sorted by <see cref="ColorStop.T"/>, at most <see cref="MaxStops"/> stops; empty multiplies by nothing.</summary>
    public IReadOnlyList<ColorStop> ColorOverLife { get; init; } = [];

    /// <summary>The multiplier of the size over the particle's age (0 to 1), constant 1 by default.</summary>
    public Curve SizeOverLife { get; init; } = Curve.Constant(1f);

    /// <summary>The <c>.wcur</c> file <see cref="SizeOverLife"/> is taken from, or the empty reference when its keys are in the effect. <see cref="EffectAsset.Resolve"/> reads the file.</summary>
    public AssetRef SizeOverLifeCurve { get; init; }

    /// <summary>The multiplier of the speed over the particle's age (0 to 1), constant 1 by default.</summary>
    public Curve SpeedOverLife { get; init; } = Curve.Constant(1f);

    /// <summary>The <c>.wcur</c> file <see cref="SpeedOverLife"/> is taken from, or the empty reference.</summary>
    public AssetRef SpeedOverLifeCurve { get; init; }

    /// <summary>How particles mix with the picture behind them.</summary>
    public ParticleBlend Blend { get; init; } = ParticleBlend.Additive;

    /// <summary>The texture of a particle, or the empty reference for the engine's soft round dot.</summary>
    public AssetRef Texture { get; init; }

    /// <summary>The columns of the texture's flipbook, 1 to 64.</summary>
    public int FlipbookColumns { get; init; } = 1;

    /// <summary>The rows of the texture's flipbook, 1 to 64.</summary>
    public int FlipbookRows { get; init; } = 1;

    /// <summary>The frames per second a particle plays its flipbook at, 0 or more.</summary>
    public float FramesPerSecond { get; init; }

    /// <summary>Whether the flipbook plays from its first frame to its last over a particle's life.</summary>
    public bool FrameOverLife { get; init; }

    /// <summary>Whether each particle starts on a frame of its own.</summary>
    public bool RandomFrame { get; init; }

    /// <summary>How a particle's quad is turned.</summary>
    public ParticleFacing Facing { get; init; } = ParticleFacing.Camera;

    /// <summary>For velocity facing, the length per metre per second of speed, 0 to 100.</summary>
    public float Stretch { get; init; }

    /// <summary>The distance in metres over which a particle fades near a surface, 0 (a hard edge) to 100.</summary>
    public float Softness { get; init; } = 0.1f;

    /// <summary>Whether the scene's lights light the particles.</summary>
    public bool Lit { get; init; }

    /// <summary>The order the emitter's particles are drawn in.</summary>
    public ParticleSort Sort { get; init; } = ParticleSort.None;

    /// <summary>The longest a particle of this emitter lives, in seconds: what an instance waits for after the last spawn before it is finished.</summary>
    public float LongestLifetime => LifetimeMax;

    /// <summary>
    /// For a looping emitter that prewarms, the seconds it has already run when it starts: its <see cref="Duration"/>, or its longest life when that is shorter (older particles would be dead). 0 for an emitter that does not.
    /// </summary>
    public float PrewarmSpan => Prewarm && Loop ? MathF.Min(Duration, LifetimeMax) : 0f;
}
