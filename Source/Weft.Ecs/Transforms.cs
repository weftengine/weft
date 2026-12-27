using System;
using Weft.Core.Numerics;
using Weft.Native.Flecs;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs;

public sealed unsafe partial class World
{
    /// <summary>
    /// The world placement of <paramref name="entity"/> computed now, from its <see cref="Transform"/> and those of its parents. <see cref="WorldTransform"/> is only up to date after the
    /// last <see cref="Progress"/>; this is for code that changes transforms and needs the result before the next one (physics placing a body it was just given). An entity with no
    /// <see cref="Transform"/> counts as the identity.
    /// </summary>
    public Trs ComputeWorldTransform(Entity entity)
    {
        // Top down, exactly as the transform system composes: the space the entity is in, then this local one in it. A parent with no Transform counts as the identity.
        Trs local = TryGet(entity, out Transform transform) ? transform.ToTrs() : Trs.Identity;
        return GetParent(entity).IsNull ? local : local.InWorldOf(ComputeParentSpace(entity));
    }

    /// <summary>
    /// The space that the <see cref="Transform"/> of <paramref name="entity"/> is relative to, as a placement in the world computed now: that of its parent, or the place in it that the entity hangs from
    /// (<see cref="ParentAnchor"/>). The identity for an entity with no parent. A world placement seen from it (<see cref="Trs.InLocalOf(in Trs)"/>) is the transform that puts the entity there.
    /// </summary>
    public Trs ComputeParentSpace(Entity entity)
    {
        Entity parent = GetParent(entity);
        if (parent.IsNull)
        {
            return Trs.Identity;
        }

        Trs space = ComputeWorldTransform(parent);
        return TryGet(entity, out ParentAnchor anchor) ? anchor.ToTrs().InWorldOf(space) : space;
    }

    /// <summary>
    /// Where <paramref name="entity"/> is in the space of its parent: its <see cref="Transform"/>, seen from the place it hangs from (<see cref="ParentAnchor"/>). For code that goes up the parents by itself. An entity with no
    /// <see cref="Transform"/> counts as the identity.
    /// </summary>
    public Trs ComputePlaceInParent(Entity entity)
    {
        Trs local = TryGet(entity, out Transform transform) ? transform.ToTrs() : Trs.Identity;
        return TryGet(entity, out ParentAnchor anchor) ? local.InWorldOf(anchor.ToTrs()) : local;
    }

    /// <summary>
    /// Registers <see cref="Transform"/> and <see cref="WorldTransform"/> and keeps the second equal to the first composed with the parents'
    /// (<c>ChildOf</c>), top down, in the <see cref="Phase.PostUpdate"/> of every <see cref="Progress"/>. A root entity's world transform is
    /// its own; an entity with a <see cref="ParentAnchor"/> hangs from that place of its parent. Adding a <see cref="Transform"/> also adds its <see cref="WorldTransform"/> (the <c>With</c> trait), so the system never
    /// misses one. Every world has it.
    /// </summary>
    private Entity _transformSystem;

    /// <summary>
    /// Composes every <see cref="WorldTransform"/> again now, as the transform system does in <see cref="Phase.PostUpdate"/>: for code that runs after it in a frame and moves things (the behaviours' <c>on_late_update</c>), so that
    /// what it changed is in the world transforms the frame is drawn with.
    /// </summary>
    public void PropagateTransforms() => _ = Flecs.Run(Native, _transformSystem.Id, 0f, null);

    private void InstallTransforms()
    {
        Entity local = Component<Transform>();
        Entity world = Component<WorldTransform>();
        Entity anchor = Component<ParentAnchor>();
        Flecs.AddId(Native, local.Id, Flecs.MakePair(Flecs.With, world.Id));

        _transformSystem = AddSystem(
            "TransformSystem",
            [new QueryTerm(local), new QueryTerm(world), new QueryTerm(world, QueryOperator.Optional, QuerySource.ParentCascade), new QueryTerm(anchor, QueryOperator.Optional)],
            Phase.PostUpdate,
            static (in TableView view) =>
            {
                Span<Transform> locals = view.Field<Transform>(0);
                Span<WorldTransform> worlds = view.Field<WorldTransform>(1);
                var parent = (WorldTransform*)view.FieldPointer(2, sizeof(WorldTransform));
                var anchors = (ParentAnchor*)view.FieldPointer(3, sizeof(ParentAnchor));
                Trs parentTrs = parent is null ? Trs.Identity : parent->ToTrs();
                if (anchors is not null)
                {
                    for (int i = 0; i < locals.Length; i++)
                    {
                        worlds[i] = WorldTransform.From(locals[i].ToTrs().InWorldOf(anchors[i].ToTrs().InWorldOf(parentTrs)));
                    }
                }
                else if (parent is null)
                {
                    for (int i = 0; i < locals.Length; i++)
                    {
                        worlds[i] = WorldTransform.From(locals[i].ToTrs());
                    }
                }
                else
                {
                    for (int i = 0; i < locals.Length; i++)
                    {
                        worlds[i] = WorldTransform.From(locals[i].ToTrs().InWorldOf(parentTrs));
                    }
                }
            },
            afterChanges: true); // a new Transform is there at once, and a new parent is not: composed with the old one, the entity would be in a wrong place for a frame
    }
}
