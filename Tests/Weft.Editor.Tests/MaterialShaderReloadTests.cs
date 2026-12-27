using System;
using System.IO;
using System.Threading;
using Weft.Graphics;
using Weft.Native.Tests;
using Weft.Graphics.Tests;
using Weft.Rendering;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A material's <c>.slang</c> shader edited on disk while the editor is open: the viewport's materials follow it, through the same hot reloader the runtime uses.</summary>
[Collection("editor")]
public sealed class MaterialShaderReloadTests
{
    private const string Shader = """
        #include "common.slang"

        MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
        {
            MaterialGraphOutput o;
            o.baseColor = float3(COLOR);
            o.alpha = 1.0;
            o.metallic = 0.0;
            o.roughness = 0.5;
            o.normal = worldNormal;
            o.occlusion = 1.0;
            o.emissive = float3(0.0, 0.0, 0.0);
            return o;
        }
        """;

    private static GraphicsDevice Device()
    {
        if (!GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft editor tests" }, out GraphicsDevice? device, out string? error))
        {
            if (Environment.GetEnvironmentVariable("WEFT_REQUIRE_VULKAN") == "1")
            {
                Assert.Fail($"A GPU is required here: {error}");
            }

            Assert.Skip(error ?? "no GPU");
        }

        return device!;
    }

    [Fact]
    public void AnEditToAMaterialsSlangShaderIsFollowedByTheViewportsMaterialThroughTheHotReloader()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using GraphicsDevice device = Device();
        using var rig = new ProjectRig();
        rig.Write("game/shaders/a.slang", Shader.Replace("COLOR", "1.0, 0.0, 0.0", StringComparison.Ordinal));
        rig.Write("game/materials/m.wmat", "<Material version=\"1\" shader=\"res://shaders/a.slang\"><Bool name=\"unlit\" value=\"true\"/></Material>");
        EditorProject project = rig.Project;
        ShaderLibrary shaders = ShaderLibrary.Standard(GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = device.CreateFrameLoop();
        var viewport = new ViewportRenderer(device, shaders, project.Session, loop.FramesInFlight, playing: false, () => false, () => false);
        try
        {
            uint id = project.Session.Materials.Load("res://materials/m.wmat");
            Assert.NotNull(project.Session.Materials.FindBlocking(id));
            Thread.Sleep(400);                  // longer than the reloader's quiet time: the files written above are reported (and their materials reloaded) before the edit that is looked at
            project.Update(0f);
            GpuMaterialResource before = project.Session.Materials.FindBlocking(id)!;

            rig.Write("game/shaders/a.slang", Shader.Replace("COLOR", "0.0, 0.0, 1.0", StringComparison.Ordinal));
            GpuMaterialResource? after = before;
            DateTime until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (ReferenceEquals(after, before) && DateTime.UtcNow < until)
            {
                Thread.Sleep(100);
                project.Update(0f);             // what the editor does every frame: the reloader notices the file, and tells the shader library
                after = project.Session.Materials.FindBlocking(id);
            }

            Assert.NotSame(before, after);
        }
        finally
        {
            viewport.Dispose();
        }
    }
}
