using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

/// <summary>
/// Puts the entities of a world that have an <see cref="Attachment"/> on the joints of their parents' models: it writes the <see cref="ParentAnchor"/> that the transforms are composed with. The <see cref="AnimationSystem"/> has one
/// for its world, and runs it when the poses of the frame are made; a tool that shows a world without animation has one of its own, which puts them where the joints are at rest.
/// </summary>
public sealed unsafe class AttachmentSystem : IDisposable
{
    private readonly record struct Resolved(SkinData? Skin, IReadOnlyList<ImportSocket> Sockets, AnimationSystem.JointPoint Point, bool Found);

    private readonly World _world;
    private readonly ModelLibrary _models;
    private readonly AnimationSystem? _animation;
    private readonly Query _attached;
    private readonly Query _detached;
    private readonly TableAction _place;
    private readonly TableAction _collect;
    private readonly List<(Entity Entity, ParentAnchor Anchor)> _added = [];
    private readonly List<Entity> _removed = [];
    private readonly Dictionary<(uint Model, uint Joint), Resolved> _points = [];
    private bool _moved;

    /// <summary>Makes the system for <paramref name="world"/>.</summary>
    /// <param name="world">The world of the entities.</param>
    /// <param name="models">The models, and the names of their joints.</param>
    /// <param name="animation">Where the joints are now; null for the rest pose.</param>
    public AttachmentSystem(World world, ModelLibrary models, AnimationSystem? animation = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(models);
        _world = world;
        _models = models;
        _animation = animation;
        Entity attachment = world.Component<Attachment>();
        Entity anchor = world.Component<ParentAnchor>();
        _attached = world.CreateQuery([new QueryTerm(attachment), new QueryTerm(anchor, QueryOperator.Optional)]);
        _detached = world.CreateQuery([new QueryTerm(anchor), new QueryTerm(attachment, QueryOperator.Not)]);
        _place = Place;
        _collect = Collect;
    }

    /// <summary>Puts every attached entity where its joint is now, and composes the world's transforms again when one of them has moved.</summary>
    /// <param name="moved">Whether transforms were changed since the world's were composed: they are then composed again even when nothing that is attached has moved.</param>
    public void Update(bool moved = false)
    {
        _moved = moved;
        _attached.ForEachTable(_place);
        _detached.ForEachTable(_collect);
        foreach ((Entity entity, ParentAnchor anchor) in _added)
        {
            _world.Set(entity, anchor);
        }

        foreach (Entity entity in _removed)
        {
            _world.Remove<ParentAnchor>(entity);
        }

        _moved |= _added.Count > 0 || _removed.Count > 0;
        _added.Clear();
        _removed.Clear();
        if (_moved)
        {
            _world.PropagateTransforms();
        }
    }

    private void Place(in TableView view)
    {
        Span<Attachment> attachments = view.Field<Attachment>(0);
        var anchors = (ParentAnchor*)view.FieldPointer(1, sizeof(ParentAnchor));
        ReadOnlySpan<Entity> entities = view.Entities;
        for (int i = 0; i < entities.Length; i++)
        {
            Entity parent = _world.GetParent(entities[i]);
            if (!TryPlace(entities[i], parent, attachments[i].Joint, out Trs place))
            {
                continue;
            }

            var anchor = ParentAnchor.From(place);
            if (anchors is null)
            {
                _added.Add((entities[i], anchor));
            }
            else if (anchors[i].Position != anchor.Position || anchors[i].Rotation != anchor.Rotation || anchors[i].Scale != anchor.Scale)
            {
                anchors[i] = anchor;
                _moved = true;
            }
        }
    }

    private void Collect(in TableView view) => _removed.AddRange(view.Entities);

    // The place in the parent's space. False while the model is being read: the entity stays where it is until it is known.
    internal bool TryPlace(Entity entity, Entity parent, uint joint, out Trs place)
    {
        place = Trs.Identity;
        if (joint == 0 || parent.IsNull || !_world.TryGet(parent, out ModelRenderer renderer) || renderer.Model == 0)
        {
            return true;
        }

        if (_models.IsReadingAnimationOf(renderer.Model))
        {
            return false;
        }

        if (_models.AnimationDataOf(renderer.Model) is not { } data)
        {
            return true;
        }

        SkinData? skin = data.Skins.Count > 0 ? data.Skins[0] : null;
        IReadOnlyList<ImportSocket> sockets = _models.SocketsOf(renderer.Model);
        if (!_points.TryGetValue((renderer.Model, joint), out Resolved known) || !ReferenceEquals(known.Skin, skin) || !ReferenceEquals(known.Sockets, sockets))
        {
            string name = _models.Joints.NameOf(joint) ?? "";
            bool found = AnimationSystem.TryFindPoint(skin, sockets, name, out AnimationSystem.JointPoint point);
            _points[(renderer.Model, joint)] = known = new Resolved(skin, sockets, point, found);
            if (!found)
            {
                Log.Warn("Animation", $"{_models.PathOf(renderer.Model) ?? "A model"} has no socket and no joint named '{name}': {_world.GetName(entity) ?? entity.ToString()} is attached to the model itself");
            }
        }

        if (known.Found)
        {
            place = AnimationSystem.PlaceOf(skin, _animation is null ? default : _animation.PoseOf(parent, skin), known.Point);
        }

        return true;
    }

    /// <summary>Lets go of the world's queries.</summary>
    public void Dispose()
    {
        _attached.Dispose();
        _detached.Dispose();
    }
}
