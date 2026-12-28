using System.Numerics;

namespace Weft.Content.Tests;

/// <summary>A person of 1.75 m as a file: arms to the sides and a little bent, straight legs of 0.9 m with the ankles 0.1 m over the ground. The front is +Z, and no joint is turned in the rest pose. <c>more</c> are joints beside those: their parents are the indices below (the left arm is 5, 6 and 7).</summary>
internal static class PersonRig
{
    public static RigGltf Make(params RigGltf.Joint[] more)
    {
        RigGltf.Joint J(string name, int parent, float x, float y, float z) => new(name, parent, new Vector3(x, y, z));
        return new RigGltf([
            J("Hips", -1, 0, 1, 0), J("Spine", 0, 0, 0.1f, 0), J("Chest", 1, 0, 0.2f, 0), J("Neck", 2, 0, 0.25f, 0), J("Head", 3, 0, 0.1f, 0.02f),
            J("LeftUpperArm", 2, 0.2f, 0.2f, 0), J("LeftLowerArm", 5, 0.29f, 0, -0.0768f), J("LeftHand", 6, 0.29f, 0, 0.0768f),
            J("RightUpperArm", 2, -0.2f, 0.2f, 0), J("RightLowerArm", 8, -0.29f, 0, -0.0768f), J("RightHand", 9, -0.29f, 0, 0.0768f),
            J("LeftUpperLeg", 0, 0.1f, 0, 0), J("LeftLowerLeg", 11, 0, -0.45f, 0.02f), J("LeftFoot", 12, 0, -0.45f, -0.02f),
            J("RightUpperLeg", 0, -0.1f, 0, 0), J("RightLowerLeg", 14, 0, -0.45f, 0.02f), J("RightFoot", 15, 0, -0.45f, -0.02f), .. more])
        { Mesh = true };
    }
}
