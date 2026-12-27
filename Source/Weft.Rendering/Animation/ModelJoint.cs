using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Numerics;

namespace Weft.Rendering.Animation;

/// <summary>A joint or a socket of a model, as <see cref="ModelLibrary.JointsOf"/> lists them.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Parent">The place in the list of the joint it hangs from, or -1 for the root of the skeleton and for a socket on the model itself.</param>
/// <param name="IsSocket">Whether it is a socket, which the import settings add to the model, and not a joint of the skeleton.</param>
/// <param name="Rest">Where it is in the space of the model when nothing is animated.</param>
public readonly record struct ModelJoint(string Name, int Parent, bool IsSocket, Trs Rest)
{
    /// <summary>The joints in the order of the skin, then the sockets that are on one of them or on the model.</summary>
    internal static IReadOnlyList<ModelJoint> ListOf(SkinData? skin, IReadOnlyList<ImportSocket> sockets)
    {
        var joints = new List<ModelJoint>((skin?.Joints.Length ?? 0) + sockets.Count);
        for (int i = 0; i < (skin?.Joints.Length ?? 0); i++)
        {
            var point = new AnimationSystem.JointPoint(i, Vector3.Zero, Quaternion.Identity);
            joints.Add(new ModelJoint(skin!.Joints[i].Name, skin.Joints[i].ParentIndex, false, AnimationSystem.PlaceOf(skin, default, point)));
        }

        foreach (ImportSocket socket in sockets)
        {
            if (AnimationSystem.TryFindPoint(skin, sockets, socket.Name, out AnimationSystem.JointPoint point))
            {
                joints.Add(new ModelJoint(socket.Name, point.Joint, true, AnimationSystem.PlaceOf(skin, default, point)));
            }
        }

        return joints;
    }
}
