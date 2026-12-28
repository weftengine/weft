using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Weft.Content.Animation;

// The masks as weights, and the changes that a tool makes to a skeleton: each gives another skeleton.
public sealed partial record SkeletonAsset
{
    /// <summary>How much of each joint of <see cref="Joints"/> is in <paramref name="mask"/>, 0 to 1. A line about a joint that the skeleton does not have says nothing.</summary>
    public float[] WeightsOf(SkeletonMask mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        int[] says = LineOfEach(mask.Parts);
        return [.. says.Select(line => line < 0 ? 0f : mask.Parts[line].Weight)];
    }

    /// <summary>The same for the joints of <paramref name="skin"/>, a model's that has this skeleton: they are found by their names, and one that the skeleton does not have (a cape, a twist joint) is in the mask as much as what it hangs from.</summary>
    public float[] WeightsOf(SkeletonMask mask, SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        float[] own = WeightsOf(mask);
        var weights = new float[skin.Joints.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            int guard = weights.Length;
            for (int joint = i; (uint)joint < (uint)weights.Length && guard-- > 0; joint = skin.Joints[joint].ParentIndex)
            {
                if (FindJoint(skin.Joints[joint].Name) is >= 0 and var known)
                {
                    weights[i] = own[known];
                    break;
                }
            }
        }

        return weights;
    }

    // The line of a mask that says how much of each joint is in it, the last one that is about the joint; -1 for none.
    private int[] LineOfEach(IReadOnlyList<SkeletonMaskPart> parts)
    {
        var says = new int[Joints.Count];
        Array.Fill(says, -1);
        for (int line = 0; line < parts.Count; line++)
        {
            if (FindJoint(parts[line].Joint) is >= 0 and int joint)
            {
                foreach (int at in parts[line].Below ? Below(joint) : [joint])
                {
                    says[at] = line;
                }
            }
        }

        return says;
    }

    /// <summary><paramref name="joint"/> and every joint that hangs from it, in the order of <see cref="Joints"/>.</summary>
    public IReadOnlyList<int> Below(int joint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(joint);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(joint, Joints.Count);
        var below = new List<int> { joint };
        var isBelow = new bool[Joints.Count];
        isBelow[joint] = true;
        for (int i = joint + 1; i < Joints.Count; i++) // each comes after the one it hangs from
        {
            if (Joints[i].Parent >= 0 && isBelow[Joints[i].Parent])
            {
                isBelow[i] = true;
                below.Add(i);
            }
        }

        return below;
    }

    /// <summary>The spring that the joint number <paramref name="joint"/> swings by: its own, or that of the nearest joint above it that has one. Null for a joint that does not swing.</summary>
    public SkeletonSpring? SpringOver(int joint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(joint);
        for (; joint >= 0; joint = Joints[joint].Parent)
        {
            if (Springs.FirstOrDefault(s => s.Joint == Joints[joint].Name) is { } spring)
            {
                return spring;
            }
        }

        return null;
    }

    /// <summary>
    /// <paramref name="mask"/> with <paramref name="weight"/> of the joint number <paramref name="joint"/> in it, and of everything that hangs from it when <paramref name="below"/> is true; nothing else changes. What earlier lines said
    /// about those joints is taken out where it does not count any more, so that a mask that is edited for a while stays as short as one that is written by hand.
    /// </summary>
    public SkeletonMask WithWeight(SkeletonMask mask, int joint, float weight, bool below = true)
    {
        ArgumentNullException.ThrowIfNull(mask);
        weight = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        List<SkeletonMaskPart> parts = [.. mask.Parts, new SkeletonMaskPart(Joints[joint].Name, weight, below)];
        HashSet<int> count = [.. LineOfEach(parts)];
        parts = [.. parts.Where((_, line) => count.Contains(line))];

        // The new line says nothing when the ones before it say the same without it: an arm that is put back into the upper body it hangs from.
        var made = new SkeletonMask(mask.Name, parts);
        var without = new SkeletonMask(mask.Name, [.. parts.Take(parts.Count - 1)]);
        return WeightsOf(without).AsSpan().SequenceEqual(WeightsOf(made)) ? without : made;
    }

    /// <summary>The skeleton with the joint number <paramref name="joint"/> being <paramref name="role"/> in a person, or nothing for null. A joint that was that role is nothing then.</summary>
    public SkeletonAsset WithRole(int joint, HumanoidRole? role) => this with { Joints = [.. Joints.Select((j, i) => i == joint ? j with { Role = role } : role is not null && j.Role == role ? j with { Role = null } : j)] };

    /// <summary>The skeleton with the roles of <paramref name="map"/>, whose joints are those of <see cref="Joints"/>, in place of the ones it has.</summary>
    public SkeletonAsset WithRoles(HumanoidMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return this with { Joints = [.. Joints.Select((j, i) => j with { Role = map.RoleOf(i) })] };
    }

    /// <summary>What the joints are in a person as far as their names and their places tell (<see cref="HumanoidMap.Guess"/>), whatever roles they have.</summary>
    public HumanoidMap GuessRoles() =>
        HumanoidMap.Guess(new SkinData("skeleton", [.. Joints.Select(j => new SkeletonJoint(j.Name, j.Parent, Matrix4x4.Identity, j.Position, j.Rotation, Vector3.One))]));

    /// <summary>The roles that a person has to have (<see cref="HumanoidRoles.IsRequired"/>) and no joint is.</summary>
    public IReadOnlyList<HumanoidRole> MissingRoles()
    {
        HumanoidMap map = Humanoid;
        return [.. Enumerable.Range(0, HumanoidRoles.Count).Select(i => (HumanoidRole)i).Where(role => HumanoidRoles.IsRequired(role) && map[role] < 0)];
    }

    /// <summary>
    /// The skeleton with the joints and the reference pose of <paramref name="skin"/>, for a model that has changed since: joints of the same name keep what they are in a person, and the sockets, the masks, the constraints and the springs stay, but for what
    /// is about joints that are gone.
    /// </summary>
    /// <exception cref="ContentException">No skeleton can be made from the skin (<see cref="FromSkin"/>).</exception>
    public SkeletonAsset WithJointsOf(SkinData skin)
    {
        SkeletonAsset made = FromSkin(skin);
        Dictionary<string, HumanoidRole?> roles = Joints.ToDictionary(j => j.Name, j => j.Role, StringComparer.Ordinal);
        bool person = roles.Values.Any(role => role is not null);
        HashSet<string> names = [.. made.Joints.Select(j => j.Name)];
        var taken = Joints.Where(j => names.Contains(j.Name)).Select(j => j.Role).OfType<HumanoidRole>().ToHashSet();
        return this with
        {
            // A new joint is what it is guessed to be, when the skeleton is a person's and nothing else is that.
            Joints = [.. made.Joints.Select(j => j with { Role = roles.TryGetValue(j.Name, out HumanoidRole? role) ? role : person && j.Role is { } guess && taken.Add(guess) ? guess : null })],
            Sockets = [.. Sockets.Where(s => s.Node.Length == 0 || names.Contains(s.Node))],
            Masks = [.. Masks.Select(m => m with { Parts = [.. m.Parts.Where(p => names.Contains(p.Joint))] })],
            Constraints = [.. Constraints.Where(c => made.FindJoint(c.Joint) is >= 0 and var joint && made.FindJoint(c.Source) is >= 0 and var source && !made.Below(joint).Contains(source))],
            Springs = [.. Springs.Where(s => names.Contains(s.Joint))],
            Colliders = [.. Colliders.Where(c => names.Contains(c.Joint))],
        };
    }
}
