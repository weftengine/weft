using System;

namespace Weft.Physics;

/// <summary>Axes of the world, as flags: which ones a body cannot move along (<see cref="BodyDesc.LockPosition"/>) or turn around (<see cref="BodyDesc.LockRotation"/>).</summary>
[Flags]
public enum AxisLock : byte
{
    /// <summary>No axis: the body moves and turns freely.</summary>
    None = 0,

    /// <summary>The X axis.</summary>
    X = 1,

    /// <summary>The Y axis (up).</summary>
    Y = 2,

    /// <summary>The Z axis.</summary>
    Z = 4,
}
