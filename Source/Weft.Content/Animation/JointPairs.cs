using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Content.Animation;

/// <summary>Which joints of a skeleton are the left and the right of each other: what a motion is mirrored by.</summary>
public static class JointPairs
{
    /// <summary>
    /// For each joint of <paramref name="skin"/> the index of the one on the other side, or its own when it has none. A name with a side in it (<c>LeftHand</c>, <c>paw.L</c>, <c>l_wing_02</c>) is paired with the joint that has the same
    /// name with the other side, whatever kind of body it is; what has no such name is paired by what it is in a person (<see cref="HumanoidMap.Guess"/>).
    /// </summary>
    /// <param name="skin">The skeleton.</param>
    /// <param name="person">What its joints are in a person when that is known, as its skeleton file says it (<see cref="SkeletonAsset.HumanoidOf"/>): it goes before the names, and nothing is guessed. Null, and a map with nothing in it, for not known.</param>
    public static int[] Of(SkinData skin, HumanoidMap? person = null)
    {
        ArgumentNullException.ThrowIfNull(skin);
        int[] pairs = [.. Enumerable.Range(0, skin.Joints.Length)];
        bool isKnown = person is { Count: > 0 };
        if (isKnown)
        {
            PairByRole(pairs, person!);
        }

        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < pairs.Length; i++)
        {
            byName.TryAdd(Key(skin.Joints[i].Name, 1, out _), i);
        }

        for (int i = 0; i < pairs.Length; i++)
        {
            string other = Key(skin.Joints[i].Name, -1, out bool sided);
            if (sided && pairs[i] == i && byName.TryGetValue(other, out int pair) && pair != i && (pairs[pair] == pair || pairs[pair] == i) && byName[Key(skin.Joints[i].Name, 1, out _)] == i)
            {
                pairs[i] = pair;
            }
        }

        if (!isKnown)
        {
            PairByRole(pairs, HumanoidMap.Guess(skin));
        }

        return pairs;
    }

    // Pairs the joints that are the left and the right of a person, of those that have no pair yet.
    private static void PairByRole(int[] pairs, HumanoidMap map)
    {
        for (int i = 0; i < pairs.Length; i++)
        {
            if (pairs[i] == i && map.RoleOf(i) is { } role && map[HumanoidRoles.Mirror(role)] is >= 0 and var pair && pairs[pair] == pair)
            {
                (pairs[i], pairs[pair]) = (pair, i);
            }
        }
    }

    // The words of a name with the sides as +1 and -1, or the other way round: "LeftHand" and "hand_l" are not the same, "LeftHand" is what "RightHand" is with the sides changed.
    private static string Key(string name, int turn, out bool sided)
    {
        List<string> words = HumanoidGuess.SidedWordsOf(name);
        sided = false;
        for (int i = 0; i < words.Count; i++)
        {
            if (HumanoidGuess.SideOf(words[i]) is not 0 and var side)
            {
                sided = true;
                words[i] = side * turn > 0 ? "+" : "-";
            }
        }

        return string.Join('_', words);
    }
}
