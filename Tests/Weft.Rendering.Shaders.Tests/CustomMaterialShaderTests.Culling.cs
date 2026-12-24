using System;
using System.Numerics;
using Weft.Content;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

// How a draw with a custom shader goes through the cull pass: in a range of its own bucket, culled like any other.
public sealed partial class CustomMaterialShaderTests
{
    [Fact]
    public void ADrawWithACustomShaderIsInARangeOfItsOwnBucketAndCulledLikeAnyOther()
    {
        using var rig = new Rig(Device);
        var material = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
        using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(FlatShader("0.0, 1.0, 0.0")));
        scene.MaterialOverride = custom;
        rig.Renderer.WaitForShaderRebuilds();

        // Built: the draw is in the bucket of the first custom shader, and the shader's green is what the indirect draws put on the screen.
        (byte r, byte g, byte b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);
        Assert.True(g > 200 && r < 50 && b < 50, $"the shader's green: ({r},{g},{b})");
        DrawRanges.Range range = Assert.Single(rig.Renderer.DrawRangeLayout.Ranges.ToArray());
        Assert.Equal(1u, DrawBuckets.CustomShaderOf(range.Bucket));
        Assert.Equal(DrawClass.Opaque, DrawBuckets.ClassOf(range.Bucket));
        Assert.Equal(2, rig.Renderer.ReadExactStats()!.Draws);

        // Turned away, it is culled, and the picture is the sky.
        var away = FacingTheQuad();
        away.Yaw = MathF.PI;
        byte[] sky = rig.Render(scene, away);
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.Draws);
        Assert.Equal(1, rig.Renderer.ReadExactStats()!.Culled);
        (r, g, b) = PixelAt(sky, (int)Width / 2, (int)Height / 2);
        Assert.False(g > 200 && r < 50 && b < 50, $"the quad is behind the camera: ({r},{g},{b})");
    }

    [Fact]
    public void ADrawWithACustomShaderBehindAWallIsLeftOutByOcclusionLikeAnyOtherAndThePictureIsTheSame()
    {
        using var rig = new Rig(Device);
        using var reference = new Rig(Device);
        var material = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
        (RenderScene Scene, GpuMaterialResource Custom) Build(Rig r)
        {
            var model = new TestScene();
            int index = model.AddMaterial(material);
            model.AddWall(new Vector3(0, 0, 5), 8f, 4f, index);
            model.AddBox(Vector3.Zero, Vector3.One, index);
            RenderScene scene = r.Renderer.CreateScene(model.ToModel());
            GpuMaterialResource custom = r.Renderer.CreateMaterial(material, null, ShaderOf(FlatShader("0.0, 1.0, 0.0")));
            scene.MaterialOverride = custom;
            r.Renderer.WaitForShaderRebuilds();
            return (scene, custom);
        }

        (RenderScene scene, GpuMaterialResource custom) = Build(rig);
        (RenderScene referenceScene, GpuMaterialResource referenceCustom) = Build(reference);
        using (scene)
        using (custom)
        using (referenceScene)
        using (referenceCustom)
        {
            var camera = new Camera { Position = new Double3(0, 0, 10) };
            camera.LookAt(Double3.Zero);
            RenderSettings off = Settings();
            off.OcclusionCulling = false;
            byte[] expected = reference.Render(referenceScene, camera, off);

            // Both are in the custom shader's bucket; the box is hidden by the wall once there is a depth of the frame before.
            rig.Render(scene, camera);
            Assert.Equal(4, rig.Renderer.ReadExactStats()!.Draws);
            byte[] actual = rig.Render(scene, camera);
            RenderStats stats = rig.Renderer.ReadExactStats()!;
            Assert.Equal(expected, actual);
            Assert.Equal(1, stats.Occluded);
            Assert.Equal(2, stats.Draws);
            Assert.All(rig.Renderer.DrawRangeLayout.Ranges.ToArray(), range => Assert.Equal(1u, DrawBuckets.CustomShaderOf(range.Bucket)));
        }
    }
}
