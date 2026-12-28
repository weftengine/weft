using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Weft.Content.Animation;

/// <summary>Finds the <see cref="HumanoidMap"/> of a skeleton: a kind and a side for each joint from its name, then one joint for each role from the tree.</summary>
internal sealed class HumanoidGuess
{
    private enum Kind
    {
        Other,
        Hips,
        Spine,
        Neck,
        Head,
        Jaw,
        Eye,
        Shoulder,
        UpperArm,
        LowerArm,
        Hand,
        UpperLeg,
        LowerLeg,
        Foot,
        Toes,
        Thumb,
        Index,
        Middle,
        Ring,
        Little,
    }

    private enum Side
    {
        None,
        Left,
        Right,
    }

    // Joints that go with one of a person's and are none: twist and roll joints, the ends of chains, and what rigs add for their controls.
    private static readonly HashSet<string> s_helpers = new(StringComparer.Ordinal)
    {
        "twist", "roll", "end", "nub", "tip", "ik", "fk", "pole", "target", "share", "helper", "ctrl", "ctl", "control", "mch", "org", "top", "metacarpal", "metacarpals", "metatarsal", "metatarsals", "palm", "attach", "socket", "weapon",
        "corrective", "sec", "jiggle", "lid", "eyelid", "brow", "eyebrow", "lash", "eyelash", "heel", "gun",
    };

    private readonly SkeletonJoint[] _joints;
    private readonly int[] _depth;
    private readonly List<int>[] _children;
    private readonly Kind[] _kind;
    private readonly Side[] _side;
    private readonly bool[] _helper;
    private readonly Dictionary<HumanoidRole, int> _found = [];
    private readonly HashSet<int> _taken = [];

    public HumanoidGuess(SkinData skin)
    {
        _joints = skin.Joints;
        int n = _joints.Length;
        _depth = new int[n];
        _children = new List<int>[n];
        _kind = new Kind[n];
        _side = new Side[n];
        _helper = new bool[n];
        for (int i = 0; i < n; i++)
        {
            _children[i] = [];
        }

        for (int i = 0; i < n; i++)
        {
            int parent = ParentOf(i);
            if (parent >= 0)
            {
                _children[parent].Add(i);
            }

            for (int up = parent; up >= 0 && _depth[i] <= n; up = ParentOf(up))
            {
                _depth[i]++;
            }
        }

        // Parents first: what a "Leg" is depends on what it hangs from.
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        float extent = 0f;
        foreach (Matrix4x4 matrix in rest)
        {
            extent = MathF.Max(extent, MathF.Abs(matrix.Translation.X - rest[0].Translation.X));
        }

        foreach (int i in Enumerable.Range(0, n).OrderBy(i => _depth[i]))
        {
            Read(i);
            if (_side[i] == Side.None && !Named(i, Kind.Hips, Kind.Spine, Kind.Neck, Kind.Head, Kind.Jaw, Kind.Other) && extent > 0f)
            {
                // The left of a character that faces +Z is +X.
                float aside = rest[i].Translation.X - rest[0].Translation.X;
                _side[i] = aside > extent * 0.02f ? Side.Left : aside < extent * -0.02f ? Side.Right : Side.None;
            }
        }
    }

    // A parent that is no joint, or the joint itself, is none. A loop, which the importers refuse, ends with the count of the joints.
    private int ParentOf(int joint) => (uint)_joints[joint].ParentIndex < (uint)_joints.Length && _joints[joint].ParentIndex != joint ? _joints[joint].ParentIndex : -1;

    private bool Named(int joint, params ReadOnlySpan<Kind> kinds) => kinds.Contains(_kind[joint]);

    public HumanoidMap Run()
    {
        Limb(Side.Left);
        Limb(Side.Right);
        Middle();
        Hand(Side.Left);
        Hand(Side.Right);
        return new HumanoidMap(_found);
    }

    // ---- Names ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The words of a name: apart at what is no letter or digit, where a capital follows a small letter, and between letters and digits; in small letters.</summary>
    internal static List<string> WordsOf(string name)
    {
        // Of "mixamorig:LeftHand", "ValveBiped.Bip01_L_Hand" and "Armature|Hand.L" the last part that a colon or a bar cuts off is the joint's own name.
        name = name[(name.LastIndexOfAny([':', '|']) + 1)..];
        var words = new List<string>();
        int start = 0;
        for (int i = 0; i <= name.Length; i++)
        {
            bool cut = i == name.Length || !char.IsAsciiLetterOrDigit(name[i]);
            bool turn = !cut && i > start
                && (char.IsAsciiDigit(name[i]) != char.IsAsciiDigit(name[i - 1])
                    || (char.IsAsciiLetterUpper(name[i]) && (char.IsAsciiLetterLower(name[i - 1]) || (i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1])))));
            if (cut || turn)
            {
                if (i > start)
                {
                    words.Add(name[start..i].ToLowerInvariant());
                }

                start = cut ? i + 1 : i;
            }
        }

        return words;
    }

    /// <summary>The same with the side as a word of its own in "leftarm" and "armright" too.</summary>
    internal static List<string> SidedWordsOf(string name)
    {
        List<string> words = WordsOf(name);
        for (int i = 0; i < words.Count; i++)
        {
            foreach (string side in new[] { "left", "right" })
            {
                if (words[i].Length > side.Length && words[i].StartsWith(side, StringComparison.Ordinal))
                {
                    words[i] = words[i][side.Length..];
                    words.Insert(i, side);
                }
                else if (words[i].Length > side.Length && words[i].EndsWith(side, StringComparison.Ordinal))
                {
                    words[i] = words[i][..^side.Length];
                    words.Add(side);
                }
            }
        }

        return words;
    }

    /// <summary>Which side a word says, 1 for left and -1 for right; 0 for a word that says none.</summary>
    internal static int SideOf(string word) => word switch { "left" or "l" or "lft" or "lt" => 1, "right" or "r" or "rgt" or "rt" => -1, _ => 0 };

    private void Read(int joint)
    {
        List<string> words = SidedWordsOf(_joints[joint].Name);
        foreach (string word in words)
        {
            _side[joint] = _side[joint] != Side.None ? _side[joint] : SideOf(word) switch { 1 => Side.Left, -1 => Side.Right, _ => Side.None };
        }

        string name = string.Concat(words.Where(static w => !char.IsAsciiDigit(w[0]) && SideOf(w) == 0));
        _kind[joint] = KindOf(name, words, joint);
        _helper[joint] = words.Exists(s_helpers.Contains) && !(_kind[joint] == Kind.Neck && !words.Contains("end")); // the neck of Character Creator is called a twist joint
    }

    private Kind KindOf(string name, List<string> words, int joint)
    {
        bool Has(params ReadOnlySpan<string> parts)
        {
            foreach (string part in parts)
            {
                if (name.Contains(part, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        // Fingers first: they are called after the hand by many ("LeftHandIndex1").
        if (!Has("toe"))
        {
            if (Has("thumb"))
            {
                return Kind.Thumb;
            }

            if (Has("index", "pointer"))
            {
                return Kind.Index;
            }

            if (Has("middle") || words.Contains("mid"))
            {
                return Kind.Middle;
            }

            if (Has("pinky", "pinkie", "little"))
            {
                return Kind.Little;
            }

            if (words.Contains("ring") || Has("ringfinger", "handring", "fring"))
            {
                return Kind.Ring;
            }

            if (words.Contains("finger"))
            {
                // 3ds Max numbers them: Finger0 is the thumb, Finger1 the index, and Finger11 its second joint.
                string number = words.SkipWhile(w => w != "finger").Skip(1).FirstOrDefault() ?? "";
                return number.Length > 0 && number[0] is >= '0' and <= '4' ? Kind.Thumb + (number[0] - '0') : Kind.Other;
            }
        }

        Kind above = Kind.Other;
        for (int up = ParentOf(joint), steps = 0; up >= 0 && above == Kind.Other && steps <= _joints.Length; up = ParentOf(up), steps++)
        {
            above = _helper[up] ? Kind.Other : _kind[up];
        }

        if (Has("forearm", "lowerarm", "armlower", "lowarm", "elbow"))
        {
            return Kind.LowerArm;
        }

        if (Has("upperarm", "armupper", "uparm", "shldr", "bicep"))
        {
            return Kind.UpperArm;
        }

        if (Has("clavicle", "collar"))
        {
            return Kind.Shoulder;
        }

        if (Has("shoulder"))
        {
            return above == Kind.Shoulder ? Kind.UpperArm : Kind.Shoulder; // a shoulder under a collar bone is where the arm begins
        }

        if (Has("hand", "wrist"))
        {
            return Kind.Hand;
        }

        if (Has("upleg", "upperleg", "legupper", "thigh", "femur"))
        {
            return Kind.UpperLeg;
        }

        if (Has("calf", "shin", "lowerleg", "leglower", "lowleg", "knee"))
        {
            return Kind.LowerLeg;
        }

        if (Has("toe") || words.Contains("ball"))
        {
            return Kind.Toes;
        }

        if (Has("foot", "ankle"))
        {
            return above == Kind.Foot ? Kind.Toes : Kind.Foot; // a foot under an ankle is the front of it
        }

        if (Has("neck"))
        {
            return Kind.Neck;
        }

        if (Has("jaw"))
        {
            return Kind.Jaw;
        }

        if (words.Contains("eye") || words.Contains("eyeball"))
        {
            return Kind.Eye;
        }

        if (Has("head"))
        {
            return Kind.Head;
        }

        if (Has("spine", "chest", "abdomen", "torso", "waist"))
        {
            return Kind.Spine;
        }

        if (Has("pelvis", "hip"))
        {
            // In motion capture skeletons each leg begins with a hip.
            return _side[joint] != Side.None && Has("hip") ? Kind.UpperLeg : Kind.Hips;
        }

        if (words.Contains("leg"))
        {
            return above == Kind.UpperLeg ? Kind.LowerLeg : Kind.UpperLeg;
        }

        return words.Contains("arm") ? above == Kind.UpperArm ? Kind.LowerArm : Kind.UpperArm : Kind.Other;
    }

    // ---- The tree ---------------------------------------------------------------------------------------------------------------------------

    private bool IsUnder(int joint, int above)
    {
        for (int up = joint, steps = 0; up >= 0 && steps <= _joints.Length; up = ParentOf(up), steps++)
        {
            if (up == above)
            {
                return true;
            }
        }

        return false;
    }

    private int CommonAbove(int a, int b)
    {
        for (int up = a, steps = 0; up >= 0 && steps <= _joints.Length; up = ParentOf(up), steps++)
        {
            if (IsUnder(b, up))
            {
                return up;
            }
        }

        return -1;
    }

    // The joint of a kind that is nearest to the root, below a joint (-1 for anywhere); of two at one depth the one with more below it.
    private int First(Kind kind, Side side, int below)
    {
        int best = -1;
        for (int i = 0; i < _joints.Length; i++)
        {
            if (_kind[i] == kind && _side[i] == side && !_helper[i] && !_taken.Contains(i) && (below < 0 || (i != below && IsUnder(i, below)))
                && (best < 0 || _depth[i] < _depth[best] || (_depth[i] == _depth[best] && SizeOf(i) > SizeOf(best))))
            {
                best = i;
            }
        }

        return best;
    }

    private int SizeOf(int joint)
    {
        int size = 0;
        for (int i = 0; i < _joints.Length; i++)
        {
            size += IsUnder(i, joint) ? 1 : 0;
        }

        return size;
    }

    private int Get(HumanoidRole role) => _found.GetValueOrDefault(role, -1);

    private bool Set(HumanoidRole role, int joint)
    {
        if (joint < 0 || !_taken.Add(joint))
        {
            return false;
        }

        _found[role] = joint;
        return true;
    }

    private void Limb(Side side)
    {
        HumanoidRole arm = side == Side.Left ? HumanoidRole.LeftShoulder : HumanoidRole.RightShoulder;
        int shoulder = First(Kind.Shoulder, side, -1);
        int upper = First(Kind.UpperArm, side, shoulder);
        if (upper < 0 && shoulder >= 0 && First(Kind.LowerArm, side, shoulder) >= 0)
        {
            (shoulder, upper) = (-1, shoulder); // the arm begins with what is called the shoulder
        }

        _ = Set(arm, shoulder);
        Chain(upper, side, [(arm + 1, Kind.UpperArm), (arm + 2, Kind.LowerArm), (arm + 3, Kind.Hand)]);

        HumanoidRole leg = side == Side.Left ? HumanoidRole.LeftUpperLeg : HumanoidRole.RightUpperLeg;
        Chain(First(Kind.UpperLeg, side, -1), side, [(leg, Kind.UpperLeg), (leg + 1, Kind.LowerLeg), (leg + 2, Kind.Foot), (leg + 3, Kind.Toes)]);
    }

    // Each joint below the one before it: what is not is of another chain.
    private void Chain(int first, Side side, ReadOnlySpan<(HumanoidRole Role, Kind Kind)> links)
    {
        int above = first;
        foreach ((HumanoidRole role, Kind kind) in links)
        {
            int joint = role == links[0].Role ? first : First(kind, side, above);
            if (!Set(role, joint))
            {
                return;
            }

            above = joint;
        }
    }

    private void Middle()
    {
        int legs = Get(HumanoidRole.LeftUpperLeg) >= 0 && Get(HumanoidRole.RightUpperLeg) >= 0 ? CommonAbove(Get(HumanoidRole.LeftUpperLeg), Get(HumanoidRole.RightUpperLeg)) : -1;
        int arms = Get(HumanoidRole.LeftUpperArm) >= 0 && Get(HumanoidRole.RightUpperArm) >= 0 ? CommonAbove(Get(HumanoidRole.LeftUpperArm), Get(HumanoidRole.RightUpperArm)) : -1;

        // The hips are where the legs and the back meet, or the joint called so right above that.
        int hips = legs >= 0 && arms >= 0 ? CommonAbove(legs, arms) : -1;
        for (int up = hips, steps = 0; up >= 0 && steps <= _joints.Length; up = ParentOf(up), steps++)
        {
            if (_kind[up] == Kind.Hips && _side[up] == Side.None && !_helper[up])
            {
                hips = up;
                break;
            }
        }

        hips = hips >= 0 ? hips : First(Kind.Hips, Side.None, -1);
        if (!Set(HumanoidRole.Hips, hips))
        {
            return;
        }

        int neck = First(Kind.Neck, Side.None, hips);
        int head = First(Kind.Head, Side.None, neck >= 0 ? neck : hips);
        if (neck < 0 && head < 0 && arms >= 0)
        {
            // Rigify calls the whole back, the neck and the head the spine: what goes on over the arms in the middle is the neck, and its end the head.
            List<int> over = Over(arms);
            if (over.Count > 0)
            {
                head = over[^1];
                neck = over.Count > 1 ? over[0] : -1;
            }
        }

        _ = Set(HumanoidRole.Neck, neck);
        _ = Set(HumanoidRole.Head, head);
        if (head >= 0)
        {
            _ = Set(HumanoidRole.Jaw, First(Kind.Jaw, Side.None, head));
            _ = Set(HumanoidRole.LeftEye, First(Kind.Eye, Side.Left, head));
            _ = Set(HumanoidRole.RightEye, First(Kind.Eye, Side.Right, head));
        }

        // The back is what is between the hips and the neck, or the arms of a character without one.
        int top = neck >= 0 ? neck : head >= 0 ? head : -1;
        var back = new List<int>();
        for (int up = top >= 0 ? ParentOf(top) : arms, steps = 0; up >= 0 && up != hips && steps <= _joints.Length; up = ParentOf(up), steps++)
        {
            if (!_helper[up] && !_taken.Contains(up))
            {
                back.Insert(0, up);
            }
        }

        if (back.Count > 0)
        {
            _ = Set(HumanoidRole.Spine, back[0]);
        }

        if (back.Count == 2)
        {
            _ = Set(HumanoidRole.Chest, back[1]);
        }
        else if (back.Count > 2)
        {
            _ = Set(HumanoidRole.Chest, back[back.Count / 2]);
            _ = Set(HumanoidRole.UpperChest, back[^1]);
        }
    }

    // The joints that go up from where the arms meet, along the middle: none of a side, each the one with the most below it.
    private List<int> Over(int arms)
    {
        var over = new List<int>();
        for (int at = arms; over.Count <= _joints.Length;)
        {
            int next = -1;
            foreach (int child in _children[at])
            {
                if (_kind[child] == Kind.Spine && _side[child] == Side.None && !_helper[child] && (next < 0 || SizeOf(child) > SizeOf(next)))
                {
                    next = child;
                }
            }

            if (next < 0)
            {
                return over;
            }

            over.Add(next);
            at = next;
        }

        return over;
    }

    private void Hand(Side side)
    {
        int hand = Get(side == Side.Left ? HumanoidRole.LeftHand : HumanoidRole.RightHand);
        if (hand < 0)
        {
            return;
        }

        HumanoidRole first = side == Side.Left ? HumanoidRole.LeftThumbProximal : HumanoidRole.RightThumbProximal;
        for (Kind finger = Kind.Thumb; finger <= Kind.Little; finger++)
        {
            int above = hand;
            for (int link = 0; link < 3; link++)
            {
                int joint = First(finger, side, above);
                if (!Set((HumanoidRole)((int)first + ((finger - Kind.Thumb) * 3) + link), joint))
                {
                    break;
                }

                above = joint;
            }
        }
    }
}
