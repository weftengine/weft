using System;
using System.Collections.Generic;

namespace Weft.Content.Animation;

/// <summary>
/// Which joint of a skeleton is what in a person (<see cref="HumanoidRole"/>): what makes one motion mean the same on two skeletons whose joints have other names. <see cref="Guess"/> finds it from the names, the tree and the rest
/// pose, for the skeletons that the common tools make.
/// </summary>
public sealed class HumanoidMap
{
    private readonly int[] _joints;
    private readonly Dictionary<int, HumanoidRole> _roles = [];

    /// <summary>Makes a map from the joint of each role.</summary>
    /// <param name="joints">Roles and the index of their joint in the skin. A role that is left out has none.</param>
    /// <exception cref="ArgumentException">A role is given twice, two roles have one joint, or an index is negative.</exception>
    public HumanoidMap(IEnumerable<KeyValuePair<HumanoidRole, int>> joints)
    {
        ArgumentNullException.ThrowIfNull(joints);
        _joints = new int[HumanoidRoles.Count];
        Array.Fill(_joints, -1);
        foreach ((HumanoidRole role, int joint) in joints)
        {
            if (joint < 0 || (int)role >= HumanoidRoles.Count || _joints[(int)role] >= 0 || !_roles.TryAdd(joint, role))
            {
                throw new ArgumentException($"{role} is given twice, or its joint ({joint}) is that of another role or none.", nameof(joints));
            }

            _joints[(int)role] = joint;
        }
    }

    /// <summary>A map in which no joint is anything.</summary>
    public static HumanoidMap None { get; } = new([]);

    /// <summary>The index in the skin of the joint that is <paramref name="role"/>, or -1.</summary>
    public int this[HumanoidRole role] => _joints[(int)role];

    /// <summary>How many roles have a joint.</summary>
    public int Count => _roles.Count;

    /// <summary>Whether the skeleton is a person's: every role that one has to have (<see cref="HumanoidRoles.IsRequired"/>) has a joint.</summary>
    public bool IsHumanoid
    {
        get
        {
            for (int i = 0; i < _joints.Length; i++)
            {
                if (_joints[i] < 0 && HumanoidRoles.IsRequired((HumanoidRole)i))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>What <paramref name="joint"/> is, or null for a joint that is nothing in particular (a twist joint, a tail, a weapon).</summary>
    public HumanoidRole? RoleOf(int joint) => _roles.TryGetValue(joint, out HumanoidRole role) ? role : null;

    /// <summary>
    /// What the joints of <paramref name="skin"/> are, as far as it can be told: from their names (those of Mixamo, Blender and Rigify, Unreal, VRM, Character Creator, 3ds Max Biped, DAZ and motion capture files), from which hangs
    /// from which, and for a joint whose name has no side from where it is. The character is taken to face +Z, as glTF says. A skeleton that is no person's gives a map with little in it (<see cref="IsHumanoid"/> is false).
    /// </summary>
    public static HumanoidMap Guess(SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        return skin.Joints.Length == 0 ? None : new HumanoidGuess(skin).Run();
    }
}
