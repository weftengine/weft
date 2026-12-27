using System;

namespace Weft.Content.Animation;

/// <summary>What a joint is in a person: the places that every humanoid skeleton has, whatever its joints are called. Left and right are the character's own.</summary>
public enum HumanoidRole : byte
{
    /// <summary>The joint that everything hangs from: the pelvis.</summary>
    Hips,

    /// <summary>The first joint of the back, over the hips.</summary>
    Spine,

    /// <summary>The middle of the back; a skeleton with one joint between the hips and the neck has none.</summary>
    Chest,

    /// <summary>The last joint of the back, which the shoulders hang from; a skeleton with fewer than three joints between the hips and the neck has none.</summary>
    UpperChest,

    /// <summary>The neck.</summary>
    Neck,

    /// <summary>The head.</summary>
    Head,

    /// <summary>The jaw.</summary>
    Jaw,

    /// <summary>The left eye.</summary>
    LeftEye,

    /// <summary>The right eye.</summary>
    RightEye,

    /// <summary>The left collar bone.</summary>
    LeftShoulder,

    /// <summary>The left arm from the shoulder to the elbow.</summary>
    LeftUpperArm,

    /// <summary>The left arm from the elbow to the wrist.</summary>
    LeftLowerArm,

    /// <summary>The left hand.</summary>
    LeftHand,

    /// <summary>The right collar bone.</summary>
    RightShoulder,

    /// <summary>The right arm from the shoulder to the elbow.</summary>
    RightUpperArm,

    /// <summary>The right arm from the elbow to the wrist.</summary>
    RightLowerArm,

    /// <summary>The right hand.</summary>
    RightHand,

    /// <summary>The left leg from the hip to the knee.</summary>
    LeftUpperLeg,

    /// <summary>The left leg from the knee to the ankle.</summary>
    LeftLowerLeg,

    /// <summary>The left foot.</summary>
    LeftFoot,

    /// <summary>The toes of the left foot.</summary>
    LeftToes,

    /// <summary>The right leg from the hip to the knee.</summary>
    RightUpperLeg,

    /// <summary>The right leg from the knee to the ankle.</summary>
    RightLowerLeg,

    /// <summary>The right foot.</summary>
    RightFoot,

    /// <summary>The toes of the right foot.</summary>
    RightToes,

    /// <summary>The first joint of the left thumb, nearest to the wrist.</summary>
    LeftThumbProximal,

    /// <summary>The second joint of the left thumb.</summary>
    LeftThumbIntermediate,

    /// <summary>The last joint of the left thumb.</summary>
    LeftThumbDistal,

    /// <summary>The first joint of the left index finger.</summary>
    LeftIndexProximal,

    /// <summary>The second joint of the left index finger.</summary>
    LeftIndexIntermediate,

    /// <summary>The last joint of the left index finger.</summary>
    LeftIndexDistal,

    /// <summary>The first joint of the left middle finger.</summary>
    LeftMiddleProximal,

    /// <summary>The second joint of the left middle finger.</summary>
    LeftMiddleIntermediate,

    /// <summary>The last joint of the left middle finger.</summary>
    LeftMiddleDistal,

    /// <summary>The first joint of the left ring finger.</summary>
    LeftRingProximal,

    /// <summary>The second joint of the left ring finger.</summary>
    LeftRingIntermediate,

    /// <summary>The last joint of the left ring finger.</summary>
    LeftRingDistal,

    /// <summary>The first joint of the left little finger.</summary>
    LeftLittleProximal,

    /// <summary>The second joint of the left little finger.</summary>
    LeftLittleIntermediate,

    /// <summary>The last joint of the left little finger.</summary>
    LeftLittleDistal,

    /// <summary>The first joint of the right thumb, nearest to the wrist.</summary>
    RightThumbProximal,

    /// <summary>The second joint of the right thumb.</summary>
    RightThumbIntermediate,

    /// <summary>The last joint of the right thumb.</summary>
    RightThumbDistal,

    /// <summary>The first joint of the right index finger.</summary>
    RightIndexProximal,

    /// <summary>The second joint of the right index finger.</summary>
    RightIndexIntermediate,

    /// <summary>The last joint of the right index finger.</summary>
    RightIndexDistal,

    /// <summary>The first joint of the right middle finger.</summary>
    RightMiddleProximal,

    /// <summary>The second joint of the right middle finger.</summary>
    RightMiddleIntermediate,

    /// <summary>The last joint of the right middle finger.</summary>
    RightMiddleDistal,

    /// <summary>The first joint of the right ring finger.</summary>
    RightRingProximal,

    /// <summary>The second joint of the right ring finger.</summary>
    RightRingIntermediate,

    /// <summary>The last joint of the right ring finger.</summary>
    RightRingDistal,

    /// <summary>The first joint of the right little finger.</summary>
    RightLittleProximal,

    /// <summary>The second joint of the right little finger.</summary>
    RightLittleIntermediate,

    /// <summary>The last joint of the right little finger.</summary>
    RightLittleDistal,
}

/// <summary>Which of the <see cref="HumanoidRole"/>s belong together.</summary>
public static class HumanoidRoles
{
    /// <summary>How many roles there are.</summary>
    public const int Count = (int)HumanoidRole.RightLittleDistal + 1;

    /// <summary>Whether a skeleton has to have a joint for the role to be a person's: the hips, the back, the head and the four limbs, without the collar bones, the toes, the fingers and the face.</summary>
    public static bool IsRequired(HumanoidRole role) => role switch
    {
        HumanoidRole.Hips or HumanoidRole.Spine or HumanoidRole.Head => true,
        HumanoidRole.LeftUpperArm or HumanoidRole.LeftLowerArm or HumanoidRole.LeftHand or HumanoidRole.RightUpperArm or HumanoidRole.RightLowerArm or HumanoidRole.RightHand => true,
        HumanoidRole.LeftUpperLeg or HumanoidRole.LeftLowerLeg or HumanoidRole.LeftFoot or HumanoidRole.RightUpperLeg or HumanoidRole.RightLowerLeg or HumanoidRole.RightFoot => true,
        _ => false,
    };

    /// <summary>The same place on the other side (<see cref="HumanoidRole.LeftHand"/> for <see cref="HumanoidRole.RightHand"/>), or the role itself when it is in the middle.</summary>
    public static HumanoidRole Mirror(HumanoidRole role)
    {
        const int fingers = HumanoidRole.RightThumbProximal - HumanoidRole.LeftThumbProximal;
        return role switch
        {
            HumanoidRole.LeftEye => HumanoidRole.RightEye,
            HumanoidRole.RightEye => HumanoidRole.LeftEye,
            >= HumanoidRole.LeftShoulder and <= HumanoidRole.LeftHand or >= HumanoidRole.LeftUpperLeg and <= HumanoidRole.LeftToes => role + 4,
            >= HumanoidRole.RightShoulder and <= HumanoidRole.RightHand or >= HumanoidRole.RightUpperLeg and <= HumanoidRole.RightToes => role - 4,
            >= HumanoidRole.LeftThumbProximal and <= HumanoidRole.LeftLittleDistal => role + fingers,
            >= HumanoidRole.RightThumbProximal and <= HumanoidRole.RightLittleDistal => role - fingers,
            _ => role,
        };
    }
}
