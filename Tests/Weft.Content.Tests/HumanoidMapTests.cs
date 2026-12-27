using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>What the joints of a person are, told from the names that the common tools give them.</summary>
public sealed class HumanoidMapTests
{
    /// <summary>A skeleton from its tree: a joint on each line, two spaces deeper than the one it hangs from.</summary>
    internal static SkinData Tree(string tree)
    {
        var joints = new List<SkeletonJoint>();
        var path = new List<int>();
        foreach (string line in tree.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int depth = (line.Length - line.TrimStart().Length) / 2;
            path.RemoveRange(depth, path.Count - depth);
            joints.Add(new SkeletonJoint(line.Trim(), depth == 0 ? -1 : path[^1], Matrix4x4.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One));
            path.Add(joints.Count - 1);
        }

        return new SkinData("Rig", [.. joints]);
    }

    /// <summary>The lines for a pattern with a part for each side: <c>{0}</c> is <paramref name="left"/>, then <paramref name="right"/>.</summary>
    private static string Both(string pattern, string left, string right) => pattern.Replace("{0}", left, StringComparison.Ordinal) + "\n" + pattern.Replace("{0}", right, StringComparison.Ordinal);

    private static string Fingers(string indent, params string[] chains) => string.Concat(chains.Select(chain => "\n" + string.Join('\n', chain.Split(' ').Select((name, i) => indent + new string(' ', i * 2) + name))));

    private static readonly string s_mixamo = """
        mixamorig:Hips
          mixamorig:Spine
            mixamorig:Spine1
              mixamorig:Spine2
                mixamorig:Neck
                  mixamorig:Head
                    mixamorig:HeadTop_End
                    mixamorig:LeftEye
                    mixamorig:RightEye

        """ + Both("        mixamorig:{0}Shoulder\n          mixamorig:{0}Arm\n            mixamorig:{0}ForeArm\n              mixamorig:{0}Hand"
            + Fingers("                ", [.. new[] { "Thumb", "Index", "Middle", "Ring", "Pinky" }.Select(f => string.Join(' ', Enumerable.Range(1, 4).Select(i => $"mixamorig:{{0}}Hand{f}{i}")))]), "Left", "Right") + "\n"
        + Both("  mixamorig:{0}UpLeg\n    mixamorig:{0}Leg\n      mixamorig:{0}Foot\n        mixamorig:{0}ToeBase\n          mixamorig:{0}Toe_End", "Left", "Right");

    private static readonly string s_unreal = """
        root
          pelvis
            spine_01
              spine_02
                spine_03
                  spine_04
                    spine_05
                      neck_01
                        neck_02
                          head

        """ + Both("              clavicle_{0}\n                upperarm_{0}\n                  upperarm_twist_01_{0}\n                  lowerarm_{0}\n                    lowerarm_twist_01_{0}\n                    hand_{0}"
            + Fingers("                      ", "thumb_01_{0} thumb_02_{0} thumb_03_{0}", "index_metacarpal_{0} index_01_{0} index_02_{0} index_03_{0}", "pinky_metacarpal_{0} pinky_01_{0} pinky_02_{0} pinky_03_{0}"), "l", "r") + "\n"
        + Both("    thigh_{0}\n      thigh_twist_01_{0}\n      calf_{0}\n        calf_twist_01_{0}\n        foot_{0}\n          ball_{0}", "l", "r")
        + "\n  ik_foot_root\n    ik_foot_l\n    ik_foot_r\n  ik_hand_root\n    ik_hand_gun\n      ik_hand_l\n      ik_hand_r";

    private static readonly string s_rigify = """
        DEF-spine
          DEF-spine.001
            DEF-spine.002
              DEF-spine.003
                DEF-spine.004
                  DEF-spine.005
                    DEF-spine.006

        """ + Both("        DEF-shoulder.{0}\n          DEF-upper_arm.{0}\n            DEF-upper_arm.{0}.001\n              DEF-forearm.{0}\n                DEF-forearm.{0}.001\n                  DEF-hand.{0}"
            + Fingers("                    ", "DEF-palm.01.{0} DEF-f_index.01.{0} DEF-f_index.02.{0} DEF-f_index.03.{0}", "DEF-thumb.01.{0} DEF-thumb.02.{0} DEF-thumb.03.{0}", "DEF-palm.03.{0} DEF-f_ring.01.{0} DEF-f_ring.02.{0} DEF-f_ring.03.{0}")
            + "\n        DEF-breast.{0}", "L", "R") + "\n"
        + Both("  DEF-pelvis.{0}\n  DEF-thigh.{0}\n    DEF-thigh.{0}.001\n      DEF-shin.{0}\n        DEF-shin.{0}.001\n          DEF-foot.{0}\n            DEF-toe.{0}", "L", "R");

    private static readonly string s_vrm = """
        Root
          J_Bip_C_Hips
            J_Bip_C_Spine
              J_Bip_C_Chest
                J_Bip_C_UpperChest
                  J_Bip_C_Neck
                    J_Bip_C_Head
                      J_Adj_L_FaceEye
                      J_Adj_R_FaceEye
                      J_Sec_Hair1_01
                  J_Sec_L_Bust1
                  J_Sec_R_Bust1

        """ + Both("          J_Bip_{0}_Shoulder\n            J_Bip_{0}_UpperArm\n              J_Bip_{0}_LowerArm\n                J_Bip_{0}_Hand"
            + Fingers("                  ", "J_Bip_{0}_Index1 J_Bip_{0}_Index2 J_Bip_{0}_Index3", "J_Bip_{0}_Little1 J_Bip_{0}_Little2 J_Bip_{0}_Little3"), "L", "R") + "\n"
        + Both("    J_Bip_{0}_UpperLeg\n      J_Bip_{0}_LowerLeg\n        J_Bip_{0}_Foot\n          J_Bip_{0}_ToeBase", "L", "R");

    private static readonly string s_characterCreator = """
        CC_Base_BoneRoot
          CC_Base_Hip
            CC_Base_Waist
              CC_Base_Spine01
                CC_Base_Spine02
                  CC_Base_NeckTwist01
                    CC_Base_NeckTwist02
                      CC_Base_Head
                        CC_Base_JawRoot
                        CC_Base_L_Eye
                        CC_Base_R_Eye

        """ + Both("          CC_Base_{0}_Clavicle\n            CC_Base_{0}_Upperarm\n              CC_Base_{0}_UpperarmTwist01\n              CC_Base_{0}_Forearm\n                CC_Base_{0}_ElbowShareBone\n                CC_Base_{0}_ForearmTwist01\n                CC_Base_{0}_Hand"
            + Fingers("                  ", "CC_Base_{0}_Mid1 CC_Base_{0}_Mid2 CC_Base_{0}_Mid3", "CC_Base_{0}_Thumb1 CC_Base_{0}_Thumb2 CC_Base_{0}_Thumb3"), "L", "R")
        + "\n    CC_Base_Pelvis\n" + Both("      CC_Base_{0}_Thigh\n        CC_Base_{0}_ThighTwist01\n        CC_Base_{0}_Calf\n          CC_Base_{0}_KneeShareBone\n          CC_Base_{0}_Foot\n            CC_Base_{0}_ToeBaseShareBone\n            CC_Base_{0}_ToeBase\n              CC_Base_{0}_BigToe1", "L", "R");

    private static readonly string s_biped = """
        Bip01
          Bip01 Pelvis
            Bip01 Spine
              Bip01 Spine1
                Bip01 Neck
                  Bip01 Head
                    Bip01 HeadNub

        """ + Both("          Bip01 {0} Clavicle\n            Bip01 {0} UpperArm\n              Bip01 {0} Forearm\n                Bip01 {0} Hand"
            + Fingers("                  ", "Bip01_{0}_Finger0 Bip01_{0}_Finger01 Bip01_{0}_Finger02 Bip01_{0}_Finger0Nub", "Bip01_{0}_Finger1 Bip01_{0}_Finger11 Bip01_{0}_Finger12"), "L", "R") + "\n"
        + Both("      Bip01 {0} Thigh\n        Bip01 {0} Calf\n          Bip01 {0} Foot\n            Bip01 {0} Toe0", "L", "R");

    private static readonly string s_daz = """
        hip
          abdomenLower
            abdomenUpper
              chestLower
                chestUpper
                  neckLower
                    neckUpper
                      head
                        lEye
                        rEye

        """ + Both("          {0}Collar\n            {0}ShldrBend\n              {0}ShldrTwist\n                {0}ForearmBend\n                  {0}ForearmTwist\n                    {0}Hand", "l", "r")
        + "\n  pelvis\n" + Both("    {0}ThighBend\n      {0}ThighTwist\n        {0}Shin\n          {0}Foot\n            {0}Metatarsals\n              {0}Toe", "l", "r");

    private static readonly string s_capture = """
        Pelvis
          Spine1
            Spine2
              Spine3
                Neck
                  Head

        """ + Both("        {0}_Collar\n          {0}_Shoulder\n            {0}_Elbow\n              {0}_Wrist\n                {0}_Hand", "L", "R") + "\n"
        + Both("  {0}_Hip\n    {0}_Knee\n      {0}_Ankle\n        {0}_Foot", "L", "R");

    public static TheoryData<string, string, string> Rigs => new()
    {
        {
            "Mixamo", s_mixamo,
            "Hips=mixamorig:Hips Spine=mixamorig:Spine Chest=mixamorig:Spine1 UpperChest=mixamorig:Spine2 Neck=mixamorig:Neck Head=mixamorig:Head LeftEye=mixamorig:LeftEye LeftShoulder=mixamorig:LeftShoulder LeftUpperArm=mixamorig:LeftArm "
            + "LeftLowerArm=mixamorig:LeftForeArm LeftHand=mixamorig:LeftHand LeftUpperLeg=mixamorig:LeftUpLeg LeftLowerLeg=mixamorig:LeftLeg LeftFoot=mixamorig:LeftFoot LeftToes=mixamorig:LeftToeBase LeftThumbProximal=mixamorig:LeftHandThumb1 "
            + "LeftThumbDistal=mixamorig:LeftHandThumb3 LeftRingIntermediate=mixamorig:LeftHandRing2 LeftLittleProximal=mixamorig:LeftHandPinky1"
        },
        {
            "Unreal", s_unreal,
            "Hips=pelvis Spine=spine_01 Chest=spine_03 UpperChest=spine_05 Neck=neck_01 Head=head LeftShoulder=clavicle_l LeftUpperArm=upperarm_l LeftLowerArm=lowerarm_l LeftHand=hand_l LeftUpperLeg=thigh_l LeftLowerLeg=calf_l LeftFoot=foot_l LeftToes=ball_l "
            + "LeftThumbProximal=thumb_01_l LeftIndexProximal=index_01_l LeftIndexDistal=index_03_l LeftLittleProximal=pinky_01_l"
        },
        {
            "Rigify", s_rigify,
            "Hips=DEF-spine Spine=DEF-spine.001 Chest=DEF-spine.002 UpperChest=DEF-spine.003 Neck=DEF-spine.004 Head=DEF-spine.006 LeftShoulder=DEF-shoulder.L LeftUpperArm=DEF-upper_arm.L LeftLowerArm=DEF-forearm.L LeftHand=DEF-hand.L LeftUpperLeg=DEF-thigh.L "
            + "LeftLowerLeg=DEF-shin.L LeftFoot=DEF-foot.L LeftToes=DEF-toe.L LeftIndexProximal=DEF-f_index.01.L LeftIndexDistal=DEF-f_index.03.L LeftThumbProximal=DEF-thumb.01.L LeftRingProximal=DEF-f_ring.01.L"
        },
        {
            "VRM", s_vrm,
            "Hips=J_Bip_C_Hips Spine=J_Bip_C_Spine Chest=J_Bip_C_Chest UpperChest=J_Bip_C_UpperChest Neck=J_Bip_C_Neck Head=J_Bip_C_Head LeftEye=J_Adj_L_FaceEye LeftShoulder=J_Bip_L_Shoulder LeftUpperArm=J_Bip_L_UpperArm LeftLowerArm=J_Bip_L_LowerArm LeftHand=J_Bip_L_Hand "
            + "LeftUpperLeg=J_Bip_L_UpperLeg LeftLowerLeg=J_Bip_L_LowerLeg LeftFoot=J_Bip_L_Foot LeftToes=J_Bip_L_ToeBase LeftIndexDistal=J_Bip_L_Index3 LeftLittleProximal=J_Bip_L_Little1"
        },
        {
            "Character Creator", s_characterCreator,
            "Hips=CC_Base_Hip Spine=CC_Base_Waist Chest=CC_Base_Spine01 UpperChest=CC_Base_Spine02 Neck=CC_Base_NeckTwist01 Head=CC_Base_Head Jaw=CC_Base_JawRoot LeftEye=CC_Base_L_Eye LeftShoulder=CC_Base_L_Clavicle LeftUpperArm=CC_Base_L_Upperarm LeftLowerArm=CC_Base_L_Forearm "
            + "LeftHand=CC_Base_L_Hand LeftUpperLeg=CC_Base_L_Thigh LeftLowerLeg=CC_Base_L_Calf LeftFoot=CC_Base_L_Foot LeftToes=CC_Base_L_ToeBase LeftMiddleProximal=CC_Base_L_Mid1 LeftThumbDistal=CC_Base_L_Thumb3"
        },
        {
            "3ds Max", s_biped,
            "Hips=Bip01_Pelvis Spine=Bip01_Spine Chest=Bip01_Spine1 Neck=Bip01_Neck Head=Bip01_Head LeftShoulder=Bip01_L_Clavicle LeftUpperArm=Bip01_L_UpperArm LeftLowerArm=Bip01_L_Forearm LeftHand=Bip01_L_Hand LeftUpperLeg=Bip01_L_Thigh LeftLowerLeg=Bip01_L_Calf LeftFoot=Bip01_L_Foot "
            + "LeftToes=Bip01_L_Toe0 LeftThumbProximal=Bip01_L_Finger0 LeftThumbDistal=Bip01_L_Finger02 LeftIndexProximal=Bip01_L_Finger1 LeftIndexDistal=Bip01_L_Finger12"
        },
        {
            "DAZ", s_daz,
            "Hips=hip Spine=abdomenLower Chest=chestLower UpperChest=chestUpper Neck=neckLower Head=head LeftEye=lEye LeftShoulder=lCollar LeftUpperArm=lShldrBend LeftLowerArm=lForearmBend LeftHand=lHand LeftUpperLeg=lThighBend LeftLowerLeg=lShin LeftFoot=lFoot LeftToes=lToe"
        },
        {
            "Motion capture", s_capture,
            "Hips=Pelvis Spine=Spine1 Chest=Spine2 UpperChest=Spine3 Neck=Neck Head=Head LeftShoulder=L_Collar LeftUpperArm=L_Shoulder LeftLowerArm=L_Elbow LeftHand=L_Wrist LeftUpperLeg=L_Hip LeftLowerLeg=L_Knee LeftFoot=L_Ankle LeftToes=L_Foot"
        },
    };

    [Theory]
    [MemberData(nameof(Rigs))]
    public void TheJointsOfTheCommonRigsAreFoundOnBothSides(string tool, string tree, string expected)
    {
        SkinData skin = Tree(tree);
        var map = HumanoidMap.Guess(skin);
        string Name(HumanoidRole role) => map[role] < 0 ? "none" : skin.Joints[map[role]].Name.Replace(' ', '_');
        Assert.True(map.IsHumanoid, tool);
        string[] wanted = expected.Split(' ');
        Assert.Equal(wanted, wanted.Select(w => Enum.Parse<HumanoidRole>(w[..w.IndexOf('=', StringComparison.Ordinal)])).Select(role => $"{role}={Name(role)}"));

        // The other side has the same joints, and no more than these are taken for something.
        for (int i = 0; i < HumanoidRoles.Count; i++)
        {
            var role = (HumanoidRole)i;
            HumanoidRole other = HumanoidRoles.Mirror(role);
            Assert.Equal(role, HumanoidRoles.Mirror(other));
            Assert.Equal(role.ToString().Replace("Left", "Right", StringComparison.Ordinal), other.ToString().Replace("Left", "Right", StringComparison.Ordinal));
            Assert.Equal(map[role] >= 0, map[other] >= 0);
            if (role != other)
            {
                Assert.NotEqual(role.ToString(), other.ToString());
            }

            if (map[role] >= 0)
            {
                Assert.Equal(role, map.RoleOf(map[role]));
            }
        }

        foreach (string helper in new[] { "Twist01", "twist", "ik_", "_End", "Nub", "metacarpal", "palm", "Share" })
        {
            Assert.DoesNotContain(skin.Joints.Index(), j => j.Item.Name.Contains(helper, StringComparison.Ordinal) && !j.Item.Name.Contains("Neck", StringComparison.Ordinal) && map.RoleOf(j.Index) is not null);
        }
    }

    [Fact]
    public void AJointWithNoSideInItsNameHasTheOneItIsOn()
    {
        SkinData skin = Tree("Hips\n  Spine\n    Head\n    Arm.001\n      Forearm.001\n        Hand.001\n    Arm.002\n      Forearm.002\n        Hand.002\n  Thigh.001\n    Shin.001\n      Foot.001\n  Thigh.002\n    Shin.002\n      Foot.002");
        SkeletonJoint[] joints = [.. skin.Joints.Select(j => j with { RestTranslation = j.Name is "Arm.001" or "Thigh.001" ? new Vector3(-0.2f, 0, 0) : j.Name is "Arm.002" or "Thigh.002" ? new Vector3(0.2f, 0, 0) : j.RestTranslation })];
        skin = new SkinData("Rig", joints);
        var map = HumanoidMap.Guess(skin);
        Assert.True(map.IsHumanoid);
        Assert.Equal(("Hand.002", "Hand.001", "Foot.002"), (skin.Joints[map[HumanoidRole.LeftHand]].Name, skin.Joints[map[HumanoidRole.RightHand]].Name, skin.Joints[map[HumanoidRole.LeftFoot]].Name)); // it faces +Z: its left is +X
    }

    [Theory]
    [InlineData("root\n  tail_01\n    tail_02")]
    [InlineData("Body\n  Wheel.L\n  Wheel.R\n  Door.L")]
    [InlineData("Hips\n  Spine\n    Head")]
    [InlineData("LeftHand\nRightHand\nLeftHand")]
    [InlineData("a")]
    public void WhatIsNoPersonIsNotTakenForOne(string tree) => Assert.False(HumanoidMap.Guess(Tree(tree)).IsHumanoid);

    [Fact]
    public void ASkeletonThatGoesInCirclesEnds()
    {
        var joints = new SkeletonJoint[] { Joint("Hips", 2), Joint("LeftUpLeg", 0), Joint("RightUpLeg", 1), Joint("LeftArm", 3), Joint("RightArm", 99) };
        Assert.False(HumanoidMap.Guess(new SkinData("Rig", joints)).IsHumanoid);
        Assert.Same(HumanoidMap.None, HumanoidMap.Guess(new SkinData("Rig", [])));

        static SkeletonJoint Joint(string name, int parent) => new(name, parent, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One);
    }

    [Fact]
    public void AMapThatContradictsItselfIsRefused()
    {
        KeyValuePair<HumanoidRole, int>[] twice = [new(HumanoidRole.Hips, 0), new(HumanoidRole.Spine, 0)];
        Assert.Throws<ArgumentException>(() => new HumanoidMap(twice));
        Assert.Throws<ArgumentException>(() => new HumanoidMap([new(HumanoidRole.Hips, -1)]));
        Assert.Equal(1, new HumanoidMap([new(HumanoidRole.Hips, 4)]).Count);
    }
}
