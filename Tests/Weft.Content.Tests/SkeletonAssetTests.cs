using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Skeleton documents (<c>.wskl</c>): reading and writing, what is refused, and how one is made from the skeleton of a model.</summary>
public sealed class SkeletonAssetTests
{
    private const string Example = """
        <Skeleton version="1" uid="uid://0123456789abc">
          <Joint name="Hips" role="Hips" position="0 1 0"/>
          <Joint name="Armature|Spine" parent="Hips" role="Spine" position="0 0.2 0" rotation="0 0 0.70710677 0.70710677"/>
          <Joint name="Tail" parent="Hips" position="0, 0, -0.1"/>
          <Joint name="Hand &amp; glove" parent="Armature|Spine" role="LeftHand" position="0.5 0 0"/>
          <Socket name="grip" joint="Hand &amp; glove" position="0 0.1 0" rotation="0 2 0 0"/>
          <Socket name="above"/>
          <Mask name="Top">
            <Part joint="Armature|Spine"/>
            <Part joint="Hand &amp; glove" weight="0.5" below="false"/>
          </Mask>
          <Mask name="Nothing"/>
          <Constraint joint="Tail" kind="Twist" source="Hand &amp; glove" weight="-0.5"/>
          <Constraint joint="Tail" kind="FollowRotation" source="Hips"/>
          <Collider joint="Hips" radius="0.2" position="0 0.1 0"/>
          <Collider joint="Hand &amp; glove" radius="0.05" end="0 0.2 0"/>
          <Spring joint="Tail" frequency="2.5" damping="0.4" gravity="0.5" radius="0.03" limit="60" tip="0 0 -0.2"/>
          <Spring joint="Armature|Spine"/>
        </Skeleton>
        """;

    private static string Doc(string content) => $"<Skeleton version=\"1\">{content}</Skeleton>";

    private static string Refusal(string text)
    {
        string message = Assert.Throws<ContentException>(() => SkeletonAsset.Parse(text, "res://a.wskl")).Message;
        Assert.Contains("a.wskl", message, StringComparison.Ordinal);
        return message;
    }

    [Fact]
    public void ADocumentSaysItsJointsSocketsAndMasks()
    {
        var skeleton = SkeletonAsset.Parse(Example, "a.wskl");
        Assert.Equal("uid://0123456789abc", skeleton.Uid.ToString());
        Assert.Equal(["Hips", "Armature|Spine", "Tail", "Hand & glove"], skeleton.Joints.Select(j => j.Name));
        Assert.Equal([-1, 0, 0, 1], skeleton.Joints.Select(j => j.Parent));
        Assert.Equal(new Vector3(0, 0, -0.1f), skeleton.Joints[2].Position);
        Assert.Null(skeleton.Joints[2].Role);
        Assert.Equal((0, 1, 3, -1), (skeleton.Humanoid[HumanoidRole.Hips], skeleton.Humanoid[HumanoidRole.Spine], skeleton.Humanoid[HumanoidRole.LeftHand], skeleton.Humanoid[HumanoidRole.RightHand]));
        Assert.False(skeleton.Humanoid.IsHumanoid);
        Assert.Equal((2, -1), (skeleton.FindJoint("Tail"), skeleton.FindJoint("tail")));

        Assert.Equal([new ImportSocket("grip", "Hand & glove", new Vector3(0, 0.1f, 0), new Quaternion(0, 1, 0, 0)), new ImportSocket("above", "", Vector3.Zero, Quaternion.Identity)], skeleton.Sockets);
        Assert.Equal(["Top", "Nothing"], skeleton.Masks.Select(m => m.Name));
        Assert.Equal([new SkeletonMaskPart("Armature|Spine"), new SkeletonMaskPart("Hand & glove", 0.5f, false)], skeleton.Masks[0].Parts);
        Assert.Empty(skeleton.Masks[1].Parts);
        Assert.Equal([new SkeletonConstraint("Tail", SkeletonConstraintKind.Twist, "Hand & glove", -0.5f), new SkeletonConstraint("Tail", SkeletonConstraintKind.FollowRotation, "Hips")], skeleton.Constraints);
        Assert.Equal([new SkeletonCollider("Hips", 0.2f, new Vector3(0, 0.1f, 0)), new SkeletonCollider("Hand & glove", 0.05f, Vector3.Zero, new Vector3(0, 0.2f, 0))], skeleton.Colliders);
        Assert.Equal([new SkeletonSpring("Tail", 2.5f, 0.4f, 0.5f, 0.03f, 60f, new Vector3(0, 0, -0.2f)), new SkeletonSpring("Armature|Spine")], skeleton.Springs);
        Assert.Equal([null, "Armature|Spine", "Tail", "Armature|Spine"], Enumerable.Range(0, 4).Select(joint => skeleton.SpringOver(joint)?.Joint));

        // The spine is turned a quarter about Z: what hangs along its X is above it.
        JointPlace hand = skeleton.ReferencePlaces()[3];
        Assert.Equal(new Vector3(0, 1.7f, 0), hand.Position, Near);
    }

    [Fact]
    public void WhatIsWrittenIsReadBackTheSameAsTextAndCooked()
    {
        var skeleton = SkeletonAsset.Parse(Example, "a.wskl");
        string text = skeleton.ToXml();
        foreach (SkeletonAsset again in new[] { SkeletonAsset.Parse(text, "a.wskl"), SkeletonAsset.Parse(XmlBinary.Write(XmlNode.Parse(text)), "a.wskl") })
        {
            Assert.Equal(skeleton.Uid, again.Uid);
            Assert.Equal(skeleton.Joints, again.Joints);
            Assert.Equal(skeleton.Sockets, again.Sockets);
            Assert.Equal(skeleton.Constraints, again.Constraints);
            Assert.Equal(skeleton.Colliders, again.Colliders);
            Assert.Equal(skeleton.Springs, again.Springs);
            Assert.Equal(skeleton.Masks.Select(m => m.Name), again.Masks.Select(m => m.Name));
            Assert.Equal(skeleton.Masks.SelectMany(m => m.Parts), again.Masks.SelectMany(m => m.Parts));
            Assert.Equal(text, again.ToXml());
        }

        Assert.DoesNotContain("rotation=\"0 0 0 1\"", text, StringComparison.Ordinal); // what is the default is not written
    }

    [Theory]
    [InlineData("", "Joint")]
    [InlineData("<Joint/>", "name")]
    [InlineData("<Joint name=\"\"/>", "name")]
    [InlineData("<Joint name=\" a\"/>", "white space")]
    [InlineData("<Joint name=\"a&#10;b\"/>", "control character")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"a\"/>", "two joints called 'a'")]
    [InlineData("<Joint name=\"a\" parent=\"b\"/><Joint name=\"b\"/>", "hangs from 'b'")]
    [InlineData("<Joint name=\"a\" parent=\"a\"/>", "hangs from 'a'")]
    [InlineData("<Joint name=\"a\" role=\"Tail\"/>", "role")]
    [InlineData("<Joint name=\"a\" role=\"1\"/>", "role")]
    [InlineData("<Joint name=\"a\" role=\"Hips\"/><Joint name=\"b\" role=\"Hips\"/>", "'b' is the Hips")]
    [InlineData("<Joint name=\"a\" position=\"1 2\"/>", "position")]
    [InlineData("<Joint name=\"a\" position=\"1e30 0 0\"/>", "too large")]
    [InlineData("<Joint name=\"a\" rotation=\"0 0 0 0\"/>", "not a rotation")]
    [InlineData("<Joint name=\"a\" rotation=\"0 0 1\"/>", "rotation")]
    [InlineData("<Joint name=\"a\"/><Socket name=\"s\" joint=\"b\"/>", "on 'b'")]
    [InlineData("<Joint name=\"a\"/><Socket name=\"s\"/><Socket name=\"s\"/>", "two sockets called 's'")]
    [InlineData("<Joint name=\"a\"/><Mask name=\"m\"><Part joint=\"b\"/></Mask>", "'m' has 'b'")]
    [InlineData("<Joint name=\"a\"/><Mask name=\"m\"><Part joint=\"a\" weight=\"2\"/></Mask>", "weight")]
    [InlineData("<Joint name=\"a\"/><Mask name=\"m\"/><Mask name=\"m\"/>", "two masks called 'm'")]
    [InlineData("<Joint name=\"a\"/><Bone name=\"b\"/>", "Bone")]
    [InlineData("<Joint name=\"a\"/><Constraint joint=\"a\" kind=\"Aim\" source=\"b\"/>", "has 'b', which is not a joint")]
    [InlineData("<Joint name=\"a\"/><Constraint joint=\"a\" kind=\"Aim\" source=\"a\"/>", "constrained to itself")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\" parent=\"a\"/><Joint name=\"c\" parent=\"b\"/><Constraint joint=\"a\" kind=\"Aim\" source=\"c\"/>", "'c', which hangs from it")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\"/><Constraint joint=\"a\" kind=\"Aim\" source=\"b\" weight=\"-0.1\"/>", "only a Twist")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\"/><Constraint joint=\"a\" kind=\"Twist\" source=\"b\" weight=\"1.5\"/>", "weight")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\"/><Constraint joint=\"a\" kind=\"Twist\" source=\"b\" weight=\"NaN\"/>", "weight")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\"/><Constraint joint=\"a\" kind=\"Spin\" source=\"b\"/>", "kind")]
    [InlineData("<Joint name=\"a\"/><Joint name=\"b\"/><Constraint joint=\"a\" kind=\"Aim\"/>", "source")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"b\"/>", "the spring is on 'b'")]
    [InlineData("<Joint name=\"a\"/><Spring/>", "joint")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\"/><Spring joint=\"a\"/>", "two springs on 'a'")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\" frequency=\"0\"/>", "frequency")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\" damping=\"-1\"/>", "damping")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\" gravity=\"NaN\"/>", "gravity")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\" limit=\"181\"/>", "limit")]
    [InlineData("<Joint name=\"a\"/><Spring joint=\"a\" tip=\"1e30 0 0\"/>", "too large")]
    [InlineData("<Joint name=\"a\"/><Collider joint=\"b\" radius=\"1\"/>", "the collider is on 'b'")]
    [InlineData("<Joint name=\"a\"/><Collider joint=\"a\"/>", "radius")]
    [InlineData("<Joint name=\"a\"/><Collider joint=\"a\" radius=\"-1\"/>", "radius")]
    [InlineData("<Joint name=\"a\"/><Collider joint=\"a\" radius=\"1\" end=\"1 2\"/>", "end")]
    public void WhatBreaksARuleIsRefusedWithWhatIsWrong(string content, string mention) => Assert.Contains(mention, Refusal(Doc(content)), StringComparison.Ordinal);

    [Fact]
    public void AnotherKindOfDocumentANewerOneAndOneThatIsTooLargeAreRefused()
    {
        Assert.Contains("<Curve>", Refusal("<Curve/>"), StringComparison.Ordinal);
        Assert.Contains("2", Refusal("<Skeleton version=\"2\"><Joint name=\"a\"/></Skeleton>"), StringComparison.Ordinal);
        Assert.Contains("larger", Refusal(new string(' ', SkeletonAsset.MaxBytes + 1)), StringComparison.Ordinal);

        using var folder = new TempFolder();
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));
        folder.Write("big.wskl", new string(' ', SkeletonAsset.MaxBytes + 1));
        folder.Write("a.wskl", Example);
        Assert.Contains("larger", Assert.Throws<ContentException>(() => SkeletonAsset.Load(files, "res://big.wskl")).Message, StringComparison.Ordinal);
        Assert.Equal(4, SkeletonAsset.Load(files, "res://a.wskl").Joints.Count);
        Assert.Throws<FileNotFoundException>(() => SkeletonAsset.Load(files, "res://none.wskl"));
    }

    [Fact]
    public void ADamagedFileIsRefusedAndNeverMoreThanThat()
    {
        var random = new Random(5);
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));
        foreach (byte[] whole in new[] { Encoding.UTF8.GetBytes(Example), cooked })
        {
            for (int i = 0; i < 2000; i++)
            {
                byte[] damaged = [.. whole];
                for (int hits = random.Next(1, 5); hits > 0; hits--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                try
                {
                    _ = SkeletonAsset.Parse(random.Next(4) == 0 ? damaged.AsSpan(0, random.Next(damaged.Length)) : damaged, "a.wskl").ReferencePlaces();
                }
                catch (ContentException)
                {
                }
            }
        }
    }

    // ---- From a model ---------------------------------------------------------------------------------------------------------------

    private static readonly IEqualityComparer<Vector3> Near = EqualityComparer<Vector3>.Create((a, b) => Vector3.Distance(a, b) < 1e-4f, v => 0);

    /// <summary>A person of a tool that works in centimetres with Z up, whose armature is scaled and turned, with the joints in an order in which children come first.</summary>
    private static SkinData InCentimetres()
    {
        SkinData tree = HumanoidMapTests.Tree("Hips\n  Spine\n    Head\n    Arm.L\n      Forearm.L\n        Hand.L\n    Arm.R\n      Forearm.R\n        Hand.R\n  Thigh.L\n    Shin.L\n      Foot.L\n  Thigh.R\n    Shin.R\n      Foot.R");
        Matrix4x4 armature = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationX(-MathF.PI / 2);
        int last = tree.Joints.Length - 1;
        SkeletonJoint[] joints =
        [
            .. tree.Joints.Select((j, i) => j with
            {
                ParentIndex = j.ParentIndex < 0 ? -1 : last - j.ParentIndex,
                RestTranslation = new Vector3(j.Name.EndsWith(".L", StringComparison.Ordinal) ? 20 : j.Name.EndsWith(".R", StringComparison.Ordinal) ? -20 : 0, 0, i == 0 ? 100 : 10),
                RestRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.1f * i),
                ParentTransform = i == 0 ? armature : Matrix4x4.Identity,
            }).Reverse(),
        ];
        return new SkinData("Armature", joints);
    }

    [Fact]
    public void ASkeletonMadeFromAModelRestsWhereTheModelDoesInMetres()
    {
        SkinData skin = InCentimetres();
        var skeleton = SkeletonAsset.FromSkin(skin, [new ImportSocket("grip", "Hand.L", new Vector3(0, 0.1f, 0), Quaternion.Identity), new ImportSocket("lost", "Camera", Vector3.Zero, Quaternion.Identity), new ImportSocket("root", "", Vector3.UnitY, Quaternion.Identity)]);
        Assert.False(skeleton.Uid.IsNone);
        Assert.Equal("Hips", skeleton.Joints[0].Name);
        Assert.Equal(new Vector3(0, 1, 0), skeleton.Joints[0].Position, Near);
        Assert.Equal(["grip", "root"], skeleton.Sockets.Select(s => s.Name));

        // Read back from its file, each joint is where the model has it, and turned the same way.
        skeleton = SkeletonAsset.Parse(skeleton.ToXml(), "a.wskl");
        JointPlace[] places = skeleton.ReferencePlaces();
        Assert.Equal(skin.Joints.Length, places.Length);
        for (int i = 0; i < places.Length; i++)
        {
            int joint = skin.FindJoint(skeleton.Joints[i].Name);
            var rest = JointPlace.Of(skin.RestMatrices[joint]);
            Assert.True(skeleton.Joints[i].Parent < i);
            Assert.Equal(rest.Position, places[i].Position, Near);
            Assert.Equal(1f, MathF.Abs(Quaternion.Dot(rest.Rotation, places[i].Rotation)), 1e-4f);
        }

        // A person: what each joint is, and the masks of its parts.
        Assert.True(skeleton.Humanoid.IsHumanoid);
        Assert.Equal(HumanoidRole.LeftHand, skeleton.Joints[skeleton.FindJoint("Hand.L")].Role);
        Assert.Equal(["UpperBody", "LowerBody", "LeftArm", "RightArm", "Head"], skeleton.Masks.Select(m => m.Name));
        Assert.Equal([new SkeletonMaskPart("Hips"), new SkeletonMaskPart("Spine", 0f)], skeleton.Masks[1].Parts);
        Assert.Equal([new SkeletonMaskPart("Arm.L")], skeleton.Masks[2].Parts);
    }

    [Fact]
    public void AnAnimalHasASkeletonWithoutRolesOrMasks()
    {
        var skeleton = SkeletonAsset.FromSkin(HumanoidMapTests.Tree("Root\n  Hips\n    Tail\n  Head"));
        Assert.All(skeleton.Joints, j => Assert.Null(j.Role));
        Assert.Empty(skeleton.Masks);
        Assert.Equal(["Root", "Hips", "Tail", "Head"], skeleton.Joints.Select(j => j.Name));
    }

    [Fact]
    public void AModelWhoseJointsCannotBeToldApartIsRefusedWithTheName()
    {
        Assert.Contains("'Bone'", Assert.Throws<ContentException>(() => SkeletonAsset.FromSkin(HumanoidMapTests.Tree("Bone\n  Bone"))).Message, StringComparison.Ordinal);
        Assert.Contains("no joints", Assert.Throws<ContentException>(() => SkeletonAsset.FromSkin(new SkinData("Rig", []))).Message, StringComparison.Ordinal);
        var circle = new SkinData("Rig", [Joint("a", 1), Joint("b", 0)]);
        Assert.Contains("circle", Assert.Throws<ContentException>(() => SkeletonAsset.FromSkin(circle)).Message, StringComparison.Ordinal);
        Assert.Contains("control character", Assert.Throws<ContentException>(() => SkeletonAsset.FromSkin(new SkinData("Rig", [Joint("a\u0001", -1)]))).Message, StringComparison.Ordinal);

        static SkeletonJoint Joint(string name, int parent) => new(name, parent, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One);
    }

    [Fact]
    public void EverySchemaRoleIsARoleAndTheOtherWayRound()
    {
        using Stream stream = typeof(SkeletonAsset).Assembly.GetManifestResourceStream(AssetFormats.Skeleton.SchemaResource!)!;
        using var reader = new StreamReader(stream);
        var roles = XmlNode.Parse(reader.ReadToEnd()).Children.Single(c => c.Attribute("name") == "Role").Children.Single(c => c.LocalName == "restriction").Children.Select(c => c.Attribute("value")).ToArray();
        Assert.Equal(Enum.GetNames<HumanoidRole>(), roles);
        Assert.Equal(HumanoidRoles.Count, roles.Length);
    }

    // Hips with a back, two arms with a hand each, and a leg.
    private static SkeletonAsset Body() => SkeletonAsset.Parse(Doc("<Joint name='Hips'/><Joint name='Spine' parent='Hips'/><Joint name='ArmL' parent='Spine'/><Joint name='Leg' parent='Hips'/><Joint name='HandL' parent='ArmL'/><Joint name='ArmR' parent='Spine'/>"), "a.wskl");

    [Fact]
    public void AMaskSaysHowMuchOfEachJointIsInIt()
    {
        SkeletonAsset body = Body();
        Assert.Equal([1, 2, 4, 5], body.Below(1));
        Assert.Equal([4], body.Below(4));
        Assert.Equal([0, 0, 0, 0, 0, 0], body.WeightsOf(new SkeletonMask("none", [])));
        Assert.Equal([0, 1, 0.5f, 0, 1, 1], body.WeightsOf(new SkeletonMask("m", [new("Spine"), new("ArmL", 0.5f, false), new("Gone")])));
        Assert.Equal([0, 1, 1, 0, 1, 1], body.WeightsOf(new SkeletonMask("m", [new("ArmL", 0.5f, false), new("Spine")]))); // the later line
    }

    [Fact]
    public void AMaskThatIsEditedStaysShort()
    {
        SkeletonAsset body = Body();
        SkeletonMask mask = body.WithWeight(new SkeletonMask("m", []), 1, 1f);
        Assert.Equal([new SkeletonMaskPart("Spine")], mask.Parts);
        mask = body.WithWeight(mask, 2, 0.25f);
        mask = body.WithWeight(mask, 2, 0.5f);
        Assert.Equal([new("Spine"), new("ArmL", 0.5f)], mask.Parts);
        Assert.Equal([0, 1, 0.5f, 0, 0.5f, 1], body.WeightsOf(mask));
        mask = body.WithWeight(mask, 4, 1f, below: false);
        Assert.Equal([0, 1, 0.5f, 0, 1, 1], body.WeightsOf(mask));
        mask = body.WithWeight(mask, 2, 1f); // as the back it hangs from: no line is left that says so
        Assert.Equal([new SkeletonMaskPart("Spine")], mask.Parts);
        Assert.Empty(body.WithWeight(mask, 0, 0f).Parts);
        Assert.Equal([new SkeletonMaskPart("Leg", 1f)], body.WithWeight(new SkeletonMask("m", []), 3, 7f).Parts);
        Assert.Empty(body.WithWeight(new SkeletonMask("m", []), 3, float.NaN).Parts);

        // Whatever is done, the weights are what was asked for.
        var random = new Random(5);
        var wanted = new float[6];
        mask = new SkeletonMask("m", []);
        for (int i = 0; i < 500; i++)
        {
            (int joint, float weight, bool below) = (random.Next(6), random.Next(3) / 2f, random.Next(2) == 0);
            foreach (int at in below ? body.Below(joint) : [joint])
            {
                wanted[at] = weight;
            }

            mask = body.WithWeight(mask, joint, weight, below);
            Assert.Equal(wanted, body.WeightsOf(mask));
            Assert.True(mask.Parts.Count <= 6, $"{mask.Parts.Count} lines for 6 joints");
        }
    }

    [Fact]
    public void ARoleIsOfOneJoint()
    {
        SkeletonAsset body = Body().WithRole(2, HumanoidRole.LeftUpperArm).WithRole(5, HumanoidRole.LeftUpperArm);
        Assert.Equal([null, null, null, null, null, HumanoidRole.LeftUpperArm], body.Joints.Select(j => j.Role));
        Assert.Null(body.WithRole(5, null).Joints[5].Role);
        Assert.Contains(HumanoidRole.Hips, body.MissingRoles());
        Assert.DoesNotContain(HumanoidRole.LeftUpperArm, body.MissingRoles());
        Assert.DoesNotContain(HumanoidRole.Jaw, body.MissingRoles());
        Assert.Equal(body.ToXml(), SkeletonAsset.Parse(body.ToXml(), "a.wskl").ToXml());
    }

    [Fact]
    public void TheRolesAreGuessedFromTheSkeletonAsFromTheModel()
    {
        SkinData skin = HumanoidMapTests.Tree(HumanoidMapTests.Mixamo);
        var made = SkeletonAsset.FromSkin(skin);
        Assert.True(made.Humanoid.IsHumanoid);
        SkeletonAsset again = made.WithRoles(HumanoidMap.None);
        Assert.Equal(0, again.Humanoid.Count);
        Assert.Equal(made.Joints, again.WithRoles(again.GuessRoles()).Joints);
        Assert.Empty(made.MissingRoles());
    }

    [Fact]
    public void AModelThatChangedGivesItsJointsAndTheRestStays()
    {
        SkeletonAsset old = SkeletonAsset.Parse(Doc("<Joint name='Hips' role='Spine'/><Joint name='Hand' parent='Hips'/><Joint name='Tail' parent='Hips'/><Socket name='palm' joint='Hand'/><Socket name='tip' joint='Tail'/><Socket name='over'/><Mask name='all'><Part joint='Hips'/><Part joint='Tail' weight='0'/></Mask><Constraint joint='Tail' kind='Aim' source='Hand'/><Constraint joint='Hand' kind='Aim' source='Tail'/><Collider joint='Hips' radius='1'/><Collider joint='Tail' radius='1'/><Spring joint='Tail'/><Spring joint='Hand'/>"), "a.wskl") with { Uid = AssetUid.New() };
        var skin = new SkinData("skin", [new SkeletonJoint("Hips", -1, Matrix4x4.Identity, new Vector3(0, 2, 0), Quaternion.Identity, Vector3.One), new SkeletonJoint("Hand", 0, Matrix4x4.Identity, Vector3.UnitX, Quaternion.Identity, Vector3.One), new SkeletonJoint("Hat", 0, Matrix4x4.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One)]);
        SkeletonAsset now = old.WithJointsOf(skin);
        Assert.Equal(old.Uid, now.Uid);
        Assert.Equal(["Hips", "Hand", "Hat"], now.Joints.Select(j => j.Name));
        Assert.Equal(new Vector3(0, 2, 0), now.Joints[0].Position);
        Assert.Equal(HumanoidRole.Spine, now.Joints[0].Role); // what a person said
        Assert.Equal(["palm", "over"], now.Sockets.Select(s => s.Name));
        Assert.Equal([new SkeletonMaskPart("Hips")], now.Masks.Single().Parts);
        Assert.Empty(now.Constraints);
        Assert.Equal("Hips", now.Colliders.Single().Joint);
        Assert.Equal("Hand", now.Springs.Single().Joint);
        Assert.Equal(now.ToXml(), SkeletonAsset.Parse(now.ToXml(), "a.wskl").ToXml());
    }

    [Fact]
    public void AJointThatIsCalledOtherwiseInTheNewModelIsWhatTheOldOneWas()
    {
        var old = SkeletonAsset.FromSkin(HumanoidMapTests.Tree(HumanoidMapTests.Mixamo));
        ReferenceJoint[] joints = [.. old.Joints];
        int hand = old.Humanoid[HumanoidRole.LeftHand];
        SkinData renamed = new("skin", [.. joints.Select((j, i) => new SkeletonJoint(i == hand ? "hand_l" : j.Name, j.Parent, Matrix4x4.Identity, j.Position, j.Rotation, Vector3.One))]);
        SkeletonAsset now = old.WithJointsOf(renamed);
        Assert.Equal("hand_l", now.Joints[now.Humanoid[HumanoidRole.LeftHand]].Name);
    }
}
