using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

/// <summary>
/// A walking character: a capsule that slides along walls, climbs stairs and slopes, sticks to the ground going down and stands on moving platforms, without being a rigid body
/// (Jolt's <c>CharacterVirtual</c>). Make one with <see cref="PhysicsWorld.CreateCharacter"/>; it moves in every fixed step toward <see cref="DesiredVelocity"/>, and its entity's
/// transform (the feet) follows, blended between steps like a dynamic body's. Dynamic bodies are pushed by it and do not push it.
/// </summary>
[WeftClass]
public sealed unsafe partial class CharacterController : EngineObject
{
    internal const float MaxSlopeDegreesValue = 50;
    internal const float GroundDrag = 6f;

    private readonly PhysicsWorld _world;
    private readonly float _height;
    private readonly float _radius;
    private readonly uint _layers;
    private readonly uint _mask;
    private AjCharacter* _native;
    private AjShape* _overlapShape;
    private float _verticalSpeed;
    private Vector3 _pushVelocity;
    private bool _jumpRequested;
    private float _jumpSpeed;

    // What MoveBy still has to do, how fast it went last, and how much of that time the steps have not covered yet.
    private Vector3 _way;
    private Vector3 _wayVelocity;
    private float _wayTime;

    internal CharacterController(PhysicsWorld world, Entity entity, AjCharacter* native, float height, float radius, uint layers, uint mask, Double3 position, Quaternion rotation)
    {
        _world = world;
        Entity = entity;
        _native = native;
        _height = height;
        _radius = radius;
        _layers = layers;
        _mask = mask;
        CurrentPosition = PreviousPosition = position;
        CurrentRotation = PreviousRotation = rotation;
        Adopt();
    }

    /// <summary>The entity that follows the character.</summary>
    [Property]
    public Entity Entity { get; }

    /// <summary>The velocity the character tries to have, in meters per second, in world space. Only the horizontal part matters while it has gravity (<see cref="UseGravity"/>): gravity and jumps decide the vertical one.</summary>
    [Property]
    public Vector3 DesiredVelocity
    {
        get;
        set
        {
            _ = Convert.ToJolt(value, "desired velocity");
            field = value;
        }
    }

    /// <summary>
    /// Whether the character falls and jumps. Without it nothing pulls it down, and it goes up and down as <see cref="DesiredVelocity"/> and <see cref="MoveBy"/> say: to climb a ladder or over a wall, to swim, to fly.
    /// </summary>
    [Property]
    public bool UseGravity { get; set; } = true;

    /// <summary>Whether the character stands on something that holds it (not a slope too steep to stand on).</summary>
    [Property]
    public bool IsOnGround => JoltApi.CharacterIsSupported(Native);

    /// <summary>The velocity of the ground under the character (a moving platform), or zero in the air.</summary>
    [Property]
    public Vector3 GroundVelocity => Convert.FromJolt(JoltApi.CharacterGetGroundVelocity(Native));

    /// <summary>How fast the character actually moved in the last step.</summary>
    [Property]
    public Vector3 Velocity => Convert.FromJolt(JoltApi.CharacterGetVelocity(Native));

    /// <summary>The steepest slope in degrees the character can stand and walk on.</summary>
    [Property]
    public float MaxSlopeDegrees { get; } = MaxSlopeDegreesValue;

    /// <summary>Where the feet are, after the last step.</summary>
    [Property]
    public Double3 Position => CurrentPosition;

    /// <summary>Where the feet are when the next steps have done what is left of <see cref="MoveBy"/>, if nothing stops them.</summary>
    public Double3 PositionAhead => CurrentPosition + _way;

    /// <summary>Which way the character is turned (<see cref="SetRotation"/>).</summary>
    [Property]
    public Quaternion Rotation => CurrentRotation;

    internal Double3 CurrentPosition { get; private set; }

    internal Quaternion CurrentRotation { get; private set; }

    internal Double3 PreviousPosition { get; set; }

    internal Quaternion PreviousRotation { get; set; }

    internal AjCharacter* Native => _native != null ? _native : throw new ObjectDisposedException(nameof(CharacterController));

    /// <summary>Starts a jump of this upward speed (m/s) at the next step, if the character is on the ground then.</summary>
    [Method]
    public void Jump(float speed)
    {
        _jumpSpeed = Convert.Finite(speed);
        _jumpRequested = true;
    }

    /// <summary>
    /// Moves the character by <paramref name="offset"/> (in world space) in its next steps, on top of <see cref="DesiredVelocity"/>: walls stop it and the ground carries it, as when it walks. It is for a movement that is made frame
    /// by frame, such as that of an animation: call it every frame with what the frame moved. What is up and down in it only counts without gravity (<see cref="UseGravity"/>).
    /// </summary>
    /// <param name="offset">How far, in meters.</param>
    /// <param name="seconds">The game time that the movement took, which is that of the frame: the steps, which are not as long as the frames, spread it evenly with it.</param>
    [Method]
    public void MoveBy(Vector3 offset, float seconds)
    {
        _ = Convert.ToJolt(offset, "offset");
        _way += offset;
        _wayVelocity = seconds > 0 && float.IsFinite(seconds) ? offset / seconds : Vector3.Zero;
        _wayTime = _world.TimeAhead;
    }

    /// <summary>Puts the character (its feet) here at once; its entity follows with no blend.</summary>
    [Method]
    public void Teleport(Double3 position)
    {
        JoltApi.CharacterSetPosition(Native, Convert.ToJolt(position));
        _verticalSpeed = 0;
        _pushVelocity = Vector3.Zero;
        ForgetWay();
        CurrentPosition = PreviousPosition = position;
        _world.WriteTransform(Entity, position, CurrentRotation);
    }

    /// <summary>Turns the character about its up axis (its entity follows).</summary>
    [Method]
    public void SetRotation(Quaternion rotation)
    {
        JoltApi.CharacterSetRotation(Native, Convert.ToJolt(rotation));
        CurrentRotation = PreviousRotation = rotation;
    }

    // One fixed step: the horizontal velocity asked for, force zones, the vertical one from gravity and jumps, then the capsule moves.
    internal void Step(float dt, Vector3 gravity)
    {
        PreviousPosition = CurrentPosition;
        PreviousRotation = CurrentRotation;

        bool grounded = IsOnGround;
        if (grounded && _verticalSpeed < 0)
        {
            _verticalSpeed = 0;
        }

        Vector3 ground = grounded ? GroundVelocity : Vector3.Zero;
        Vector3 wanted = DesiredVelocity + NextOfWay(dt);
        if (_jumpRequested && grounded)
        {
            _verticalSpeed = _jumpSpeed;
        }

        _jumpRequested = false;

        if (!UseGravity)
        {
            _pushVelocity = Vector3.Zero;
            _verticalSpeed = wanted.Y;
        }
        else if (!_world.ForceZones.HasEnabledZones && _pushVelocity == Vector3.Zero)
        {
            _verticalSpeed = grounded && _verticalSpeed <= 0 ? 0 : _verticalSpeed + (gravity.Y * dt);
        }
        else
        {
            Double3 center = CurrentPosition + (Double3)Vector3.Transform(new Vector3(0f, _height * 0.5f, 0f), CurrentRotation);
            _world.ForceZones.ComputeCharacterEffect(
                center,
                CurrentRotation,
                EnsureOverlapShape(),
                _layers,
                _mask,
                out bool gravityOff,
                out Vector3 zoneAccel,
                out Vector3 weightedWind,
                out float totalWindRate,
                out float totalLinearDrag);

            float accelY = zoneAccel.Y + (gravityOff ? 0f : gravity.Y);
            float vertRate = totalWindRate + totalLinearDrag;
            double vertFactor = ForceZones.DragFactor(vertRate, dt);
            _verticalSpeed += (float)((weightedWind.Y + accelY - (vertRate * _verticalSpeed)) * vertFactor * dt);
            if (grounded && _verticalSpeed < 0f)
            {
                _verticalSpeed = 0f;
            }

            float horizRate = totalWindRate + totalLinearDrag + (grounded ? GroundDrag : 0f);
            double horizFactor = ForceZones.DragFactor(horizRate, dt);
            _pushVelocity.X += (float)((weightedWind.X + zoneAccel.X - (horizRate * _pushVelocity.X)) * horizFactor * dt);
            _pushVelocity.Z += (float)((weightedWind.Z + zoneAccel.Z - (horizRate * _pushVelocity.Z)) * horizFactor * dt);
            if (!Convert.IsFinite(_pushVelocity))
            {
                _pushVelocity = Vector3.Zero;
            }
        }

        var velocity = new Vector3(wanted.X + _pushVelocity.X + ground.X, _verticalSpeed + ground.Y, wanted.Z + _pushVelocity.Z + ground.Z);
        JoltApi.CharacterStep(Native, dt, Convert.ToJolt(Convert.IsFinite(velocity) ? velocity : Vector3.Zero));

        CurrentPosition = Convert.FromJolt(JoltApi.CharacterGetPosition(Native));
        if (!IsOnGround)
        {
            _verticalSpeed = Velocity.Y; // a ceiling stops a jump
        }

        // A wall stops a push: without this, a wind that holds a character against one would throw it when the wall ends.
        float push = _pushVelocity.Length();
        if (push > 0f)
        {
            Vector3 moved = Velocity - wanted - ground;
            float along = ((moved.X * _pushVelocity.X) + (moved.Z * _pushVelocity.Z)) / push;
            _pushVelocity = along <= 0f || push < 0.001f ? Vector3.Zero : _pushVelocity * MathF.Min(1f, along / push);
        }
    }

    private AjShape* EnsureOverlapShape()
    {
        if (_overlapShape == null)
        {
            float halfCylinder = MathF.Max(0f, (_height * 0.5f) - _radius);
            _overlapShape = halfCylinder > 0f ? JoltApi.ShapeCapsule(halfCylinder, _radius) : JoltApi.ShapeSphere(_radius);
        }

        return _overlapShape;
    }

    // The velocity of a step for what MoveBy asked for. A step ends at a time that no frame has: it goes to where the movement is then, by the speed that it has now. So steps go evenly when frames are shorter or longer than they are.
    private Vector3 NextOfWay(float dt)
    {
        _wayTime -= dt;
        Vector3 step = _way + (_wayVelocity * -_wayTime);
        _way -= step;
        return step / dt;
    }

    /// <summary>The end of a frame: a movement that is not asked for again has come to its end, and does not go on by its speed.</summary>
    internal void EndFrame() => _wayVelocity = Vector3.Zero;

    internal void ForgetWay() => _way = _wayVelocity = Vector3.Zero;

    protected override void OnDestroyed()
    {
        if (_overlapShape != null)
        {
            JoltApi.ShapeRelease(_overlapShape);
            _overlapShape = null;
        }

        if (_native != null)
        {
            _world.ForgetCharacter(this);
            JoltApi.CharacterDestroy(_native);
            _native = null;
        }
    }
}
