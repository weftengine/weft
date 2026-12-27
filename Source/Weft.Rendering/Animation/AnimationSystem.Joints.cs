using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

// Where the joints and the sockets of the characters are.
public sealed partial class AnimationSystem
{
    /// <summary>A joint or a socket of a model: the joint (-1 for the model itself) and what is between it and the place, in metres and along the axes of the joint.</summary>
    internal readonly record struct JointPoint(int Joint, Vector3 Position, Quaternion Rotation);

    /// <summary>
    /// Whether the model of <paramref name="entity"/> has a socket or a joint named <paramref name="name"/> (<see cref="JointPose"/>). False for an entity without a model.
    /// </summary>
    [Method]
    public bool HasJoint(Entity entity, string name) => TryFindPoint(entity, name, out _, out _);

    /// <summary>
    /// Where the socket or the joint named <paramref name="name"/> of <paramref name="entity"/>'s model is in the world, and how it is turned: that of the pose it has now, which is the one of the last frame until the animation has been
    /// updated in this one. A socket goes before a joint of the same name. A scale that the skeleton has from the tool it was made in is left out. An error when the model has neither (<see cref="HasJoint"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The entity has no model, or the model has no such socket or joint.</exception>
    [Method]
    public (Double3 Position, Quaternion Rotation) JointPose(Entity entity, string name)
    {
        if (!TryGetJoint(entity, name, out Trs place))
        {
            throw new ArgumentException(IsValidEntity(entity) && _world.Has<ModelRenderer>(entity)
                ? $"The model of {entity} has no socket and no joint named '{name}'."
                : $"{entity} has no model, so it has no joints.");
        }

        return (place.Position, place.Rotation);
    }

    /// <summary>
    /// The id of the name of a joint or a socket, which <see cref="Attachment.Joint"/> takes: an entity with that component hangs from that joint of its parent's model. 0 for an empty name.
    /// </summary>
    [Method]
    public uint Joint(string name) => _models.Joints.IdOf(name);

    /// <summary>
    /// As <see cref="JointPose"/>, with a scale: that of the entity, times what the animation has made of the joint's size since the rest pose. False when the entity has no model, or the model no such socket or joint.
    /// </summary>
    public bool TryGetJoint(Entity entity, string name, out Trs place)
    {
        if (!TryFindPoint(entity, name, out SkinData? skin, out JointPoint point))
        {
            place = Trs.Identity;
            return false;
        }

        place = PlaceOf(skin, PoseOf(entity, skin), point).InWorldOf(_world.ComputeWorldTransform(entity));
        return true;
    }

    private bool TryFindPoint(Entity entity, string name, out SkinData? skin, out JointPoint point)
    {
        skin = null;
        point = default;
        if (string.IsNullOrEmpty(name) || !IsValidEntity(entity) || !_world.Has<ModelRenderer>(entity))
        {
            return false;
        }

        uint model = _world.Get<ModelRenderer>(entity).Model;
        if (_models.AnimationDataOf(model) is not { } data)
        {
            return false;
        }

        skin = data.Skins.Count > 0 ? data.Skins[0] : null;
        return TryFindPoint(skin, _models.SocketsOf(model), name, out point);
    }

    // A socket on a joint that the model does not have is no place: the import has said so.
    internal static bool TryFindPoint(SkinData? skin, IReadOnlyList<ImportSocket> sockets, string name, out JointPoint point)
    {
        for (int i = 0; i < sockets.Count; i++)
        {
            ImportSocket socket = sockets[i];
            if (socket.Name == name)
            {
                int on = socket.Node.Length == 0 ? -1 : skin?.FindJoint(socket.Node) ?? -1;
                point = new JointPoint(on, socket.Position, Quaternion.Normalize(socket.Rotation));
                return on >= 0 || socket.Node.Length == 0;
            }
        }

        int joint = skin?.FindJoint(name) ?? -1;
        point = new JointPoint(joint, Vector3.Zero, Quaternion.Identity);
        return joint >= 0;
    }

    /// <summary>The joints of <paramref name="entity"/> in the space of its model, in the pose it was drawn with last; empty when nothing animates it.</summary>
    internal ReadOnlySpan<Matrix4x4> PoseOf(Entity entity, SkinData? skin) =>
        _states.TryGetValue(entity.Id, out EntityAnimState? state) && state.IsPosed && ReferenceEquals(state.Skin, skin) ? state.WorldScratch : default;

    /// <summary>Where a point is in the space of its model, in the pose <paramref name="pose"/>, or in the rest pose when that is empty.</summary>
    internal static Trs PlaceOf(SkinData? skin, ReadOnlySpan<Matrix4x4> pose, in JointPoint point)
    {
        if (point.Joint < 0 || skin is null)
        {
            return new Trs((Double3)point.Position, point.Rotation, Vector3.One);
        }

        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        JointPlace now = JointPlace.Of(pose.IsEmpty ? rest[point.Joint] : pose[point.Joint]);
        Vector3 before = JointPlace.Of(rest[point.Joint]).Scale;
        Vector3 scale = now.Scale / before;
        scale = new Vector3(float.IsFinite(scale.X) ? scale.X : 1f, float.IsFinite(scale.Y) ? scale.Y : 1f, float.IsFinite(scale.Z) ? scale.Z : 1f);
        return new Trs((Double3)point.Position, point.Rotation, Vector3.One).InWorldOf(new Trs((Double3)now.Position, now.Rotation, scale));
    }
}
