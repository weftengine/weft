using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// One thing a query found: the body's entity, where, and how. Which numbers count depends on the query (the remarks of each field say), the others are zero.
/// </summary>
/// <param name="Entity">The entity of the body that was hit.</param>
/// <param name="Point">Where it was hit, on that body's surface, in world space (for an overlap, the deepest point of contact).</param>
/// <param name="Normal">The surface's normal there, pointing out of the body that was hit (toward the ray or the swept shape; for an overlap, the way to push the query shape out).</param>
/// <param name="Distance">Rays and casts: how far along the direction the hit is, in meters (for a shape, how far its pose got before it touched). Overlaps: 0.</param>
/// <param name="Fraction">Rays and casts: <paramref name="Distance"/> as a fraction of the distance that was asked for, 0 to 1. Overlaps: 0.</param>
/// <param name="Penetration">Overlaps, and casts that start touching (a swept shape that is already inside something has a fraction of 0): how deep the shapes sink into each other, in meters. Rays: 0.</param>
/// <param name="SubShape">Which part of the body's shape was hit (one of the colliders of a body that has several), as an opaque number: two hits with the same body and the same sub shape are the same part.</param>
/// <param name="Part">The name of the skeleton joint of the ragdoll part that was hit (<see cref="Ragdoll"/>), or null when the body is not a ragdoll's.</param>
public readonly record struct PhysicsHit(Entity Entity, Double3 Point, Vector3 Normal, float Distance, float Fraction, float Penetration, uint SubShape, string? Part = null);

/// <summary>Where the surface of a body is nearest to a point (<see cref="PhysicsWorld.ClosestPoint"/>).</summary>
/// <param name="Point">The nearest point of the body's surface, in world space.</param>
/// <param name="Normal">The surface's normal there, pointing out of the body.</param>
/// <param name="Distance">How far the query point is from <paramref name="Point"/> in meters; 0 when it is inside the body.</param>
/// <param name="Inside">The query point is inside the body's shape (solid shapes: a triangle mesh has no inside).</param>
public readonly record struct PhysicsClosestPoint(Double3 Point, Vector3 Normal, float Distance, bool Inside);

/// <summary>
/// What a physics query looks at, for the queries that take it (<see cref="PhysicsWorld.RaycastAll(Double3, Vector3, float, List{PhysicsHit}, QueryOptions)"/>, the shape casts, the overlaps, <see cref="PhysicsWorld.EntitiesAt(Double3, List{Entity}, QueryOptions)"/>).
/// <c>default</c> (and <c>new QueryOptions()</c>) is every layer, no ignored entity, no triggers, no back faces and no limit.
/// </summary>
/// <param name="Mask">The collision layers that count (a bit each, see <see cref="PhysicsLayers"/>); 0 is every layer.</param>
/// <param name="Ignore">Entities whose bodies the query passes through (the shooter's own body, the things it carries); null for none.</param>
/// <param name="Triggers">Sensors (<see cref="BodyDesc.Sensor"/>) are hit too. By default they are not, as for <see cref="PhysicsWorld.Raycast"/>.</param>
/// <param name="BackFaces">A hit on the back of a triangle of a mesh or height field counts (<see cref="PhysicsWorld.Raycast"/> counts them); by default only its front does, so a ray from inside a closed mesh passes through.</param>
/// <param name="Limit">Queries that give a list: the most hits, the nearest ones (the deepest for overlaps); 0 for all. The count the query returns is still of every hit, so that a list cut short is known.</param>
public readonly record struct QueryOptions(uint Mask = 0, IReadOnlyList<Entity>? Ignore = null, bool Triggers = false, bool BackFaces = false, int Limit = 0);
