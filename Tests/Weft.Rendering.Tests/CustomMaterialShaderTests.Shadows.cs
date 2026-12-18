using System.Numerics;
using Weft.Content;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Core.Graphics;
using Weft.Rendering.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

// What a shader that reads the normal and the view direction cuts out of a shadow, against what it cuts out on the screen.
public sealed partial class CustomMaterialShaderTests
{
    [Fact]
    public void ADoubleSidedMaskedShaderThatReadsTheNormalCastsTheShadowOfWhatTheCameraSees()
    {
        using var world = new WorldRig(Device, _folder);

        // Opaque on the screen wherever the camera sees the surface (the normal it is given faces the viewer), cut away wherever it faces away from the viewer.
        world.Write("shaders/facing.slang", FlatShader("0.2, 0.9, 0.2", "dot(worldNormal, viewDir) > 0.0 ? 1.0 : 0.0"));
        world.Write("materials/facing.wmat", "<Material version=\"1\" shader=\"res://shaders/facing.slang\" alphaMode=\"mask\" alphaCutoff=\"0.5\" doubleSided=\"true\"/>");
        uint facing = world.Materials.Load("res://materials/facing.wmat");
        var ground = new TestScene();
        ground.AddGround(12f, ground.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), RoughnessFactor = 0.85f }));
        var wall = new TestScene();
        wall.AddWall(new Vector3(0f, 1.5f, 0f), 2f, 1.5f, wall.AddMaterial(new MaterialData { DoubleSided = true }));
        world.Spawn(world.Models.Add(ground.ToModel()));
        world.Spawn(world.Models.Add(wall.ToModel()), facing);

        // The sun is on the +Z side of the wall and shines toward -Z; the camera is on the -Z side: the light sees one face of the wall and the camera the other.
        Vector3 shines = Vector3.Normalize(new Vector3(0f, -1f, -0.5f));
        var sun = world.Ecs.CreateEntity();
        world.Ecs.Set(sun, new Transform(Double3.Zero, Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, shines, Vector3.UnitX)), Vector3.One));
        world.Ecs.Set(sun, Light.Sun(Vector3.One, 4f));
        world.View.AmbientSky = new Vector3(0.05f);
        world.View.AmbientGround = new Vector3(0.03f);
        var camera = new Camera { Position = new Double3(0, 6, -5) };
        camera.LookAt(new Double3(0, 0, -0.7));

        world.Render(camera);
        world.Rig.Renderer.WaitForShaderRebuilds();
        byte[] picture = world.Render(camera);

        // The wall is all there for the camera, so it shades the ground behind it from z = -1.5 to 0.
        float inTheShadow = Luma(picture, Project(camera, new Double3(0, 0, -0.7)));
        float inTheLight = Luma(picture, Project(camera, new Double3(4, 0, -3)));
        Assert.True(inTheLight > inTheShadow * 1.8f, $"lit {inTheLight}, in the shadow of the wall {inTheShadow}");
    }
}
