using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Graphics;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

// Who owns what a custom material shader registers in the shader library (its error, the files its modules depend on), and what a shader that nothing holds any more still does.
public sealed partial class CustomMaterialShaderTests
{
    private static MaterialData Opaque() => new() { Name = "Opaque", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };

    private static MaterialData Masked() => new() { Name = "Masked", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true, AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f };

    private static void RenderFrames(Rig rig, RenderScene scene, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            _ = rig.Render(scene, FacingTheQuad());
        }
    }

    [Fact]
    public void FreeingTheMaskedInstanceOfAShaderThatDoesNotCompileLeavesTheErrorOfTheOpaqueOneAlone()
    {
        using var rig = new Rig(Device);
        MaterialShader broken = ShaderOf("// does not define evaluateMaterialGraph");
        using RenderScene scene = rig.Renderer.CreateScene(Quad(Opaque()));
        using GpuMaterialResource opaque = rig.Renderer.CreateMaterial(Opaque(), null, broken);
        GpuMaterialResource masked = rig.Renderer.CreateMaterial(Masked(), null, broken);   // the same file, another instance (it also builds a depth and a shadow pass)
        scene.MaterialOverride = opaque;
        rig.Renderer.WaitForShaderRebuilds();
        RenderFrames(rig, scene, 1);
        Assert.NotEmpty(rig.Renderer.Shaders.Errors);

        masked.Dispose();
        RenderFrames(rig, scene, 4);                                  // the masked instance is freed by the frames that follow

        Assert.Single(rig.Renderer.Shaders.Errors);                   // the opaque one still does not compile, and the overlay still says so
    }

    [Fact]
    public void AShaderThatIsAcquiredAgainBeforeItIsFreedIsTheSameBuildAndStaysWatched()
    {
        using var rig = new Rig(Device);
        MaterialShader shader = ShaderOf(FlatShader("0.0, 1.0, 0.0"));
        using RenderScene scene = rig.Renderer.CreateScene(Quad(Opaque()));
        GpuMaterialResource first = rig.Renderer.CreateMaterial(Opaque(), null, shader);
        scene.MaterialOverride = first;
        rig.Renderer.WaitForShaderRebuilds();
        RenderFrames(rig, scene, 1);
        CustomShader built = first.Shader!;
        CustomPipelines before = built.Current!;

        // The material is made again from the same shader (a graph saved, then undone): the old one is let go of first, so for a moment nothing holds the shader.
        first.Dispose();
        using GpuMaterialResource second = rig.Renderer.CreateMaterial(Opaque(), null, shader);
        scene.MaterialOverride = second;
        Assert.Same(built, second.Shader);                            // not a second build of the same source
        Assert.Equal(1, rig.Renderer.CustomShaders.Count);
        Assert.Equal(0, rig.Renderer.CustomShaders.Retired);
        rig.Renderer.WaitForShaderRebuilds();
        RenderFrames(rig, scene, 4);

        // An engine shader it is made with changes: the shader that the material holds is rebuilt (it is still the one the library names).
        rig.Renderer.Shaders.NotifyChanged(["shaders://forward.slang"]);
        rig.Renderer.WaitForShaderRebuilds();
        RenderFrames(rig, scene, 2);
        Assert.NotSame(before, second.Shader!.Current);
    }

    [Fact]
    public void TwoRenderersOnOneLibraryDoNotFreeEachOthersShaderOrItsError()
    {
        var files = new Weft.Content.FileSystem.VirtualFileSystem();
        files.Mount("shaders://", new Weft.Content.FileSystem.DirectorySource(System.IO.Path.Combine(AppContext.BaseDirectory, "Shaders")));
        var library = new ShaderLibrary(files);
        using var viewport = new Rig(Device, library);                // the editor's viewport renderer and its thumbnail renderer share one library
        using var thumbnail = new Rig(Device, library);
        MaterialShader shader = ShaderOf(FlatShader("0.0, 1.0, 0.0"));
        MaterialShader broken = ShaderOf("// does not define evaluateMaterialGraph", "res://shaders/broken.slang");
        using RenderScene viewScene = viewport.Renderer.CreateScene(Quad(Opaque()));
        using GpuMaterialResource inViewport = viewport.Renderer.CreateMaterial(Opaque(), null, shader);
        using GpuMaterialResource brokenInViewport = viewport.Renderer.CreateMaterial(Opaque(), null, broken);
        viewScene.MaterialOverride = inViewport;
        viewport.Renderer.WaitForShaderRebuilds();
        RenderFrames(viewport, viewScene, 2);
        CustomPipelines before = inViewport.Shader!.Current!;
        Assert.Single(library.Errors);

        // A thumbnail of a material with the same shaders: made, drawn once, freed.
        using RenderScene thumbScene = thumbnail.Renderer.CreateScene(Quad(Opaque()));
        GpuMaterialResource thumb = thumbnail.Renderer.CreateMaterial(Opaque(), null, shader, waitForShader: true);
        GpuMaterialResource thumbBroken = thumbnail.Renderer.CreateMaterial(Opaque(), null, broken, waitForShader: true);
        thumbScene.MaterialOverride = thumb;
        RenderFrames(thumbnail, thumbScene, 1);
        thumbScene.MaterialOverride = null;
        thumb.Dispose();
        thumbBroken.Dispose();
        RenderFrames(thumbnail, thumbScene, 4);

        Assert.Single(library.Errors);                                // the viewport's broken shader still says so
        library.NotifyChanged(["shaders://forward.slang"]);
        viewport.Renderer.WaitForShaderRebuilds();
        RenderFrames(viewport, viewScene, 2);
        Assert.NotSame(before, inViewport.Shader.Current);            // and the viewport's shader still follows the engine's
    }

    [Fact]
    public void AShaderThatNothingHoldsDoesNotStartABuildWhenAnEngineShaderChanges()
    {
        using var rig = new Rig(Device);
        MaterialShader shader = ShaderOf(FlatShader("0.0, 1.0, 0.0"));
        using RenderScene scene = rig.Renderer.CreateScene(Quad(Opaque()));
        using GpuMaterialResource keep = rig.Renderer.CreateMaterial(Opaque(), null, ShaderOf(FlatShader("0.0, 0.0, 1.0")));
        scene.MaterialOverride = keep;
        GpuMaterialResource gone = rig.Renderer.CreateMaterial(Opaque(), null, shader);
        CustomShader retired = gone.Shader!;
        rig.Renderer.WaitForShaderRebuilds();
        RenderFrames(rig, scene, 1);
        gone.Dispose();
        Assert.Equal(1, rig.Renderer.CustomShaders.Retired);

        // The engine shader changes while the shader waits to be freed: freeing it would have to wait for the build, on the render thread.
        rig.Renderer.Shaders.NotifyChanged(["shaders://forward.slang"]);

        Assert.False(retired.IsBuilding);
    }
}
