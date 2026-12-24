using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Putting joints where a ragdoll has them: the pose maths, and the animation system taking the ragdoll's pose into the skin matrices, blending to it and back.</summary>
public class RagdollPoseTests(GpuFixture gpu) : GpuTest(gpu)
{
    // A column of three joints, a metre apart.
    private static SkinData Column() => new("Column",
    [
        new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        new SkeletonJoint("Mid", 0, Matrix4x4.CreateTranslation(0, -1, 0), new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One),
        new SkeletonJoint("Tip", 1, Matrix4x4.CreateTranslation(0, -2, 0), new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One),
    ]);

    private static Vector3 TipOf(AnimationPose pose, SkinData skin)
    {
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        return world[2].Translation;
    }

    private static Quaternion Quarter => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);

    [Fact]
    public void AJointGoesWhereTheOverrideSaysByTheWeightAndTheJointsBelowItFollow()
    {
        SkinData skin = Column();
        foreach ((float weight, float expectedX) in new[] { (0f, 0f), (0.5f, -MathF.Sin(MathF.PI / 4)), (1f, -1f) })
        {
            AnimationPose pose = AnimationPose.FromRestPose(skin);
            var world = new Matrix4x4[3];
            pose.ComputeWorldMatrices(skin, world);
            var final = new Matrix4x4[3];

            pose.ApplyWorldOverrides(skin, [new JointWorldOverride(1, new Vector3(0, 1, 0), Quarter)], weight, world, final);

            Vector3 tip = TipOf(pose, skin);
            Assert.Equal(expectedX, tip.X, 1e-4f); // the mid joint turned a quarter (at weight 1), and the tip hangs from it
            Assert.Equal(weight == 0 ? 2f : weight == 1 ? 1f : 1f + MathF.Cos(MathF.PI / 4), tip.Y, 1e-4f);
            Assert.Equal(Vector3.Zero, pose.Translations[0]); // the root is not overridden: its local pose stays
            Assert.Equal(Quaternion.Identity, pose.Rotations[0]);
        }
    }

    [Fact]
    public void AnOverrideMovesAJointWhereItsParentWasMovedToToo()
    {
        SkinData skin = Column();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);

        // The root goes 3 m to the side and the tip is told where it is in the model's space: its local pose is what lands it there, whatever the middle did.
        pose.ApplyWorldOverrides(skin, [new JointWorldOverride(0, new Vector3(3, 0, 0), Quaternion.Identity), new JointWorldOverride(2, new Vector3(3, 5, 0), Quaternion.Identity)], 1f, world, new Matrix4x4[3]);

        Assert.Equal(new Vector3(3, 5, 0), TipOf(pose, skin));
        Assert.Equal(new Vector3(3, 0, 0), pose.Translations[0]);
    }

    [Fact]
    public void NothingToOverrideOrNoWeightLeavesThePoseAsItWas()
    {
        SkinData skin = Column();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        AnimationPose copy = AnimationPose.FromRestPose(skin);
        copy.CopyFrom(pose);

        pose.ApplyWorldOverrides(skin, [], 1f, world, new Matrix4x4[3]);
        pose.ApplyWorldOverrides(skin, [new JointWorldOverride(1, Vector3.One, Quarter)], 0f, world, new Matrix4x4[3]);
        pose.ApplyWorldOverrides(skin, [new JointWorldOverride(99, Vector3.One, Quarter)], 1f, world, new Matrix4x4[3]); // a joint the skin does not have

        Assert.Equal(copy.Translations, pose.Translations);
        Assert.Equal(copy.Rotations, pose.Rotations);
        Assert.Throws<ArgumentException>(() => pose.ApplyWorldOverrides(skin, [new JointWorldOverride(1, Vector3.One, Quarter)], 1f, world, new Matrix4x4[2]));
    }

    private static ModelData ColumnModel()
    {
        Vertex[] vertices = [new() { Position = Vector3.Zero, Normal = Vector3.UnitZ }, new() { Position = new Vector3(1, 0, 0), Normal = Vector3.UnitZ }, new() { Position = new Vector3(0, 1, 0), Normal = Vector3.UnitZ }];
        var mesh = new MeshData("column", vertices, [0, 1, 2], 0, Vector3.Zero, new Vector3(1, 1, 0)) { SkinVertices = [new(0, 0, 0, 0, Vector4.UnitX), new(1, 0, 0, 0, Vector4.UnitX), new(2, 0, 0, 0, Vector4.UnitX)] };
        return new ModelData
        {
            Name = "column",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity, SkinIndex: 0)],
            Materials = [new MaterialData { Name = "m", Unlit = true }],
            Textures = [],
            Lights = [],
            Skins = [Column()],
            BoundsMin = Vector3.Zero,
            BoundsMax = new Vector3(1, 1, 0),
        };
    }

    // What the physics ragdoll does, as a test double: the animation pose it was given is kept, and the mid joint is put where it says by a weight the test sets.
    private sealed class Ragdolled : IPoseModifier
    {
        public bool On { get; set; } = true;

        public float Weight { get; set; }

        public List<Matrix4x4[]> Given { get; } = [];

        public List<float> Seconds { get; } = [];

        public bool Wants(Entity entity) => On;

        public void Modify(Entity entity, SkinData skin, AnimationPose pose, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds)
        {
            Given.Add(joints.ToArray());
            Seconds.Add(deltaSeconds);
            pose.ApplyWorldOverrides(skin, [new JointWorldOverride(1, new Vector3(0, 1, 0), Quarter)], Weight, joints, new Matrix4x4[joints.Length]);
        }
    }

    [Fact]
    public void TheSkinMatricesCarryTheRagdollsPoseByItsWeightAndTheAnimationsComesBackWithoutLeftovers()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        var files = new VirtualFileSystem();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        uint modelId = models.Add(ColumnModel());
        using var world = new World();
        using var anim = new AnimationSystem(world, models);
        Entity entity = world.CreateEntity("Person");
        world.Set(entity, Transform.Identity);
        world.Set(entity, new ModelRenderer { Model = modelId });
        world.Set(entity, new Animator { Clip = -1, Playing = true, Speed = 1 });
        world.Progress(0f);

        float TipX() => Vector3.Transform(new Vector3(0, 2, 0), anim.GetSkinMatrices(entity).Span[2]).X;

        anim.Update(0.016f);
        Assert.Equal(0f, TipX(), 1e-5f); // no modifier: the animation's (the rest pose), and the skin matrices are the identity

        var modifier = new Ragdolled();
        anim.PoseModifier = modifier;
        var tips = new List<float>();
        for (int i = 0; i <= 10; i++)
        {
            modifier.Weight = i / 10f;
            anim.Update(0.016f);
            tips.Add(TipX());
        }

        Assert.Equal(tips.OrderDescending(), tips); // the tip swings round monotonically as the weight rises
        Assert.Equal(0f, tips[0], 1e-5f);
        Assert.Equal(-1f, tips[^1], 1e-4f);
        Assert.All(modifier.Given, joints => Assert.Equal(new Vector3(0, 2, 0), joints[2].Translation)); // it was given the animation's pose, not its own earlier work
        Assert.All(modifier.Seconds, s => Assert.Equal(0.016f, s, 1e-6f));

        for (int i = 9; i >= 0; i--)
        {
            modifier.Weight = i / 10f;
            anim.Update(0.016f);
            tips.Add(TipX());
        }

        Assert.Equal(0f, tips[^1], 1e-5f); // back to the animation
        modifier.On = false; // asked no more: the animation alone, and nothing of the ragdoll is left in its pose
        modifier.Weight = 1f;
        anim.Update(0.016f);
        Assert.Equal(0f, TipX(), 1e-5f);
        Assert.Equal(11 + 10, modifier.Given.Count);
    }
}
