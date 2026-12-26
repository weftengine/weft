using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Models;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Host;

/// <summary>Physics shapes from the collision shape a model was imported with (<see cref="ModelCollision"/>, the model's <c>&lt;Collision/&gt;</c> setting): what <c>assets:load_physics_shape</c> returns.</summary>
public static class ModelPhysics
{
    /// <summary>The thinnest half extent a box shape gets: a flat model (a plane, a sheet) has none, and a box of no thickness is not a shape.</summary>
    public const float MinimumHalfExtent = 0.005f;

    /// <summary>
    /// The physics shape of a collision shape: a box is a box (offset to where the model's bounds are), a convex hull is a hull, a decomposed shape is a compound of its hulls (any body can have it, dynamic ones too), and a mesh is
    /// a triangle mesh, which only static and kinematic bodies can have (<see cref="PhysicsWorld.AddBody"/> refuses it for a dynamic one).
    /// </summary>
    /// <param name="collision">The shape; <see cref="CollisionKind.None"/> has no physics shape.</param>
    /// <exception cref="ValueException">The model has no collision shape, or Jolt cannot make a shape of its numbers (a hull that is flat).</exception>
    public static PhysicsShape CreateShape(ModelCollision collision)
    {
        ArgumentNullException.ThrowIfNull(collision);
        switch (collision.Kind)
        {
            case CollisionKind.Box:
            {
                Vector3 half = Vector3.Max(collision.BoxHalfExtents, new Vector3(MinimumHalfExtent));
                PhysicsShape box = PhysicsShape.Box(half);
                if (collision.BoxCenter == Vector3.Zero)
                {
                    return box;
                }

                try
                {
                    return PhysicsShape.Offset(box, collision.BoxCenter, Quaternion.Identity);
                }
                finally
                {
                    box.Destroy(); // the offset shape holds its own reference
                }
            }

            case CollisionKind.ConvexHull:
            case CollisionKind.Decomposed:
                return PhysicsShape.FromHulls(collision.Hulls);

            case CollisionKind.Mesh:
            {
                int[] indices = new int[collision.MeshIndices.Length];
                for (int i = 0; i < indices.Length; i++)
                {
                    indices[i] = (int)collision.MeshIndices[i];
                }

                return PhysicsShape.Mesh(collision.MeshVertices, indices);
            }

            default:
                throw new ValueException("the model has no collision shape: import it with <Collision kind=\"box\"/>, \"convex_hull\", \"decomposed\" or \"mesh\" in its .wimp file");
        }
    }

    /// <summary>
    /// The ragdoll of a model as the physics world's template: each part with the bind pose of its joint (from the inverse of the joint's inverse bind matrix in <paramref name="skin"/>, in the model's space), so that the world can put the parts
    /// where an animation has the joints.
    /// </summary>
    /// <exception cref="ArgumentException">A part names a joint the skin does not have, or a joint whose matrix cannot be read.</exception>
    public static RagdollTemplate CreateRagdoll(ModelRagdoll ragdoll, SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(ragdoll);
        ArgumentNullException.ThrowIfNull(skin);
        var parts = new RagdollPartTemplate[ragdoll.Parts.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            Content.Models.RagdollPart part = ragdoll.Parts[i];
            if (part.Joint < 0 || part.Joint >= skin.Joints.Length || !Matrix4x4.Invert(skin.Joints[part.Joint].InverseBindMatrix, out Matrix4x4 bind) || !Matrix4x4.Decompose(bind * skin.MeshToModel, out _, out Quaternion rotation, out Vector3 position))
            {
                throw new ArgumentException($"the ragdoll part '{part.Name}' names the joint {part.Joint}, which the skin does not have or cannot place");
            }

            parts[i] = new RagdollPartTemplate(
                part.Name,
                part.Joint,
                part.Parent,
                (RagdollPartShape)(byte)part.Shape,
                part.Radius,
                part.Length,
                part.Mass,
                part.Position,
                part.Rotation,
                position,
                Quaternion.Normalize(rotation),
                part.Anchor,
                part.TwistAxis,
                part.PlaneAxis,
                part.TwistMin,
                part.TwistMax,
                part.SwingNormal,
                part.SwingPlane);
        }

        return new RagdollTemplate(parts, skin.Joints.Length);
    }
}
