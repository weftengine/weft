using System.Linq;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>Parts of a body by name, as layers and actions take them.</summary>
internal static class JointMasks
{
    /// <summary>
    /// How much of each joint is in the part <paramref name="name"/>: as much as a mask of <paramref name="skeleton"/> says, or all of a joint of that name and those that hang from it. Null when there is neither.
    /// </summary>
    public static float[]? Find(SkinData skin, SkeletonAsset? skeleton, string name)
    {
        if (skeleton?.Masks.FirstOrDefault(mask => mask.Name == name) is { } named)
        {
            return skeleton.WeightsOf(named, skin);
        }

        int root = skin.FindJoint(name);
        if (root < 0)
        {
            return null;
        }

        var weights = new float[skin.Joints.Length];
        for (int joint = 0; joint < weights.Length; joint++)
        {
            weights[joint] = skin.IsInSubtree(joint, root) ? 1f : 0f;
        }

        return weights;
    }
}
