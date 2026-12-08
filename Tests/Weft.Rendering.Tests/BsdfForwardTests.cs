using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The BSDF in the forward pass: a grid of spheres in a white furnace (a uniform white environment and no other light) and a surface lit by the sun, rendered by <see cref="SceneRenderer"/> and compared
/// with the CPU twin (<see cref="BsdfMath"/> and a table integrated on the CPU) pixel by pixel after the same tone mapping.
/// </summary>
public class BsdfForwardTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Size = 320;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    internal static readonly Lazy<float[]> DfgTable = new(() => BsdfMath.BuildDfgTable(DfgLut.Size, DfgLut.SampleCount));

    /// <summary>The columns of the grid, and the surface of each row.</summary>
    private static readonly float[] s_roughnesses = [0.3f, 0.5f, 0.75f, 1f];

    private static readonly (string Name, Vector3 Color, float Metallic)[] s_rows =
    [
        ("white dielectric", Vector3.One, 0f),
        ("black dielectric", Vector3.Zero, 0f),
        ("white metal", Vector3.One, 1f),
        ("gold", new Vector3(1.0f, 0.766f, 0.336f), 1f),
    ];

    private byte[] Render(ModelData model, Vector3 ambient, Vector3 sunDirection, Vector3 sunColor, Camera camera, RenderSettings settings, uint width, uint height)
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: s_shaderCache);
        using var loop = Device.CreateFrameLoop();
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "furnace target");
        using RenderScene scene = renderer.CreateScene(model);
        scene.SunColor = sunColor;
        scene.SunDirection = sunDirection;
        scene.AmbientSky = ambient;
        scene.AmbientGround = ambient;
        Frame frame = loop.BeginFrame()!;
        renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), settings);
        loop.EndFrame(frame);
        loop.WaitIdle();
        return Device.ReadImage(target, ImageState.TransferSource);
    }

    /// <summary>The ray through the center of pixel (x, y): its direction, from the camera (which is at <paramref name="camera"/>'s position).</summary>
    private static Vector3 RayThrough(Camera camera, int x, int y, int width, int height)
    {
        float tan = MathF.Tan(camera.VerticalFov * 0.5f);
        float aspect = width / (float)height;
        float ndcX = (((x + 0.5f) / width) * 2f) - 1f;
        float ndcY = 1f - (((y + 0.5f) / height) * 2f);
        Vector3 up = Vector3.Cross(camera.Right, camera.Forward);
        return Vector3.Normalize(camera.Forward + (camera.Right * (ndcX * tan * aspect)) + (up * (ndcY * tan)));
    }

    /// <summary>The CPU twin of tonemap.slang for the Khronos PBR Neutral tone mapper, with the exposure applied first: the pixel's bytes.</summary>
    internal static Vector3 Display(Vector3 hdr, float exposure)
    {
        Vector3 c = ToneTwins.Neutral(Vector3.Max(hdr * exposure, Vector3.Zero));
        static float Srgb(float v) => (v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f) * 255f;
        return new Vector3(Srgb(c.X), Srgb(c.Y), Srgb(c.Z));
    }

    internal static Vector3 Pixel(byte[] rgba, int x, int y, int width) => new(rgba[((y * width) + x) * 4], rgba[(((y * width) + x) * 4) + 1], rgba[(((y * width) + x) * 4) + 2]);

    internal static void AssertPixel(Vector3 expected, Vector3 actual, float tolerance, string at)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tolerance && MathF.Abs(expected.Y - actual.Y) <= tolerance && MathF.Abs(expected.Z - actual.Z) <= tolerance,
            $"{at}: expected about {expected}, got {actual}");
    }

    /// <summary>The grid of spheres, with the points to compare. With <paramref name="occlusionStrength"/> every material has an occlusion texture (a gray of 128 / 255) at that strength.</summary>
    internal static (ModelData Model, Camera Camera, List<(int X, int Y, Vector3 N, Vector3 V, BsdfSurface Surface)> Probes) FurnaceScene(float? occlusionStrength = null)
    {
        const float spacing = 1.2f;
        const float radius = 0.45f;
        const float distance = 24f;
        var model = new TestScene();
        if (occlusionStrength is not null)
        {
            model.AddTexture(new TextureData("occlusion", PixelFormat.R8G8B8A8Unorm, 1, 1, [[128, 128, 128, 255]], false, SamplerData.Default));
        }

        var camera = new Camera { Position = new Vector3(0, 0, distance), VerticalFov = 0.2f };
        camera.LookAt(Vector3.Zero);
        var probes = new List<(int, int, Vector3, Vector3, BsdfSurface)>();
        for (int row = 0; row < s_rows.Length; row++)
        {
            for (int column = 0; column < s_roughnesses.Length; column++)
            {
                (string _, Vector3 color, float metallic) = s_rows[row];
                int material = model.AddMaterial(new MaterialData
                {
                    BaseColorFactor = new Vector4(color, 1f),
                    MetallicFactor = metallic,
                    RoughnessFactor = s_roughnesses[column],
                    OcclusionTexture = occlusionStrength is null ? null : new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f),
                    OcclusionStrength = occlusionStrength ?? 1f,
                });
                var center = new Vector3((column - 1.5f) * spacing, (1.5f - row) * spacing, 0f);
                model.AddSphere(center, radius, material);

                // The sphere's center, and a point 0.7 of the way to its edge (a quarter of the light cone off the normal), as seen by the camera.
                foreach (Vector2 offset in new[] { Vector2.Zero, new Vector2(0.7f * radius, 0f) })
                {
                    Vector3 target = center + new Vector3(offset, 0f);
                    Vector3 toTarget = target - (Vector3)camera.Position;
                    float tan = MathF.Tan(camera.VerticalFov * 0.5f);
                    int x = (int)MathF.Floor(((toTarget.X / (-toTarget.Z * tan)) * 0.5f + 0.5f) * Size);
                    int y = (int)MathF.Floor((0.5f - ((toTarget.Y / (-toTarget.Z * tan)) * 0.5f)) * Size);
                    Vector3 ray = RayThrough(camera, x, y, Size, Size);
                    // Ray-sphere: the nearest hit.
                    Vector3 oc = (Vector3)camera.Position - center;
                    float b = Vector3.Dot(oc, ray);
                    float discriminant = (b * b) - (Vector3.Dot(oc, oc) - (radius * radius));
                    float t = -b - MathF.Sqrt(discriminant);
                    Vector3 normal = Vector3.Normalize((((Vector3)camera.Position) + (ray * t)) - center);
                    probes.Add((x, y, normal, -ray, BsdfMath.MakeSurface(color, metallic, s_roughnesses[column])));
                }
            }
        }

        return (model.ToModel(), camera, probes);
    }

    [Fact]
    public void TheForwardPassInAWhiteFurnaceMatchesTheCpuTwinWithAndWithoutTheCompensation()
    {
        (ModelData model, Camera camera, var probes) = FurnaceScene();
        RenderSettings settings = Legacy.Settings();
        settings.Exposure = 0.5f; // the furnace is white: exposed by half, it stays in the part of the tone mapper that is almost linear
        byte[] compensated = Render(model, Vector3.One, Vector3.UnitY, Vector3.Zero, camera, settings, Size, Size);
        settings.Debug = DebugView.SingleScattering;
        byte[] single = Render(model, Vector3.One, Vector3.UnitY, Vector3.Zero, camera, settings, Size, Size);

        float[] table = DfgTable.Value;
        double singleError = 0;
        double compensatedError = 0;
        foreach ((int x, int y, Vector3 n, Vector3 v, BsdfSurface surface) in probes)
        {
            float nov = MathF.Max(Vector3.Dot(n, v), 1e-4f);
            (float a, float b) = BsdfMath.LookupDfg(table, DfgLut.Size, nov, surface.Roughness);
            foreach (bool multiple in new[] { true, false })
            {
                BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(a, b), multiple);
                // Uniform white light: both the diffuse and the specular radiance are 1.
                Vector3 radiance = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, 1f, BsdfMath.SpecularOcclusion(nov, 1f, surface.Alpha));
                Vector3 expected = Display(radiance, 0.5f);
                Vector3 actual = Pixel(multiple ? compensated : single, x, y, Size);
                AssertPixel(expected, actual, 3.5f, $"{(multiple ? "compensated" : "single scattering")} sphere at pixel {x},{y} (roughness {surface.Roughness}, NoV {nov:F2}, f0 {surface.F0}, albedo {radiance})");

                // Nothing is brighter than the white furnace it sits in (1, exposed by half and tone mapped).
                Vector3 furnace = Display(Vector3.One, 0.5f);
                Assert.True(actual.X <= furnace.X + 3.5f && actual.Y <= furnace.Y + 3.5f && actual.Z <= furnace.Z + 3.5f, $"pixel {x},{y} is brighter than the furnace: {actual} > {furnace}");
                if (surface.F0.X > 0.9f && surface.F0.Y > 0.9f)
                {
                    float error = MathF.Abs(furnace.X - actual.X);
                    if (multiple)
                    {
                        compensatedError += error;
                    }
                    else
                    {
                        singleError += error;
                    }
                }
            }
        }

        // The white metals: with the compensation they are the color of the furnace, without they are darker, the rougher the more.
        Assert.True(compensatedError < 0.1 * singleError, $"white metals' distance from the furnace's color: compensated {compensatedError}, single scattering {singleError}");
        Assert.True(singleError / (s_roughnesses.Length * 2) > 15, $"the single-scattering metals are darker than the furnace ({singleError})");
        Assert.True(compensatedError / (s_roughnesses.Length * 2) < 5, $"the compensated white metals are the furnace's color ({compensatedError})");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(3f)]
    public void AmbientOcclusionDimsTheDiffuseAndTheSpecularLightAndAStrengthAboveOneStaysFinite(float strength)
    {
        // The occlusion texture is 128 / 255 gray: the occlusion is 1 + strength * (0.502 - 1), kept between 0 and 1 (strength 3 would make it negative, and the specular occlusion's power NaN).
        (ModelData model, Camera camera, var probes) = FurnaceScene(occlusionStrength: strength);
        (ModelData open, _, _) = FurnaceScene();
        RenderSettings settings = Legacy.Settings();
        settings.Exposure = 0.5f;
        byte[] occluded = Render(model, Vector3.One, Vector3.UnitY, Vector3.Zero, camera, settings, Size, Size);
        byte[] unoccluded = Render(open, Vector3.One, Vector3.UnitY, Vector3.Zero, camera, settings, Size, Size);

        float occlusion = Math.Clamp(1f + (strength * ((128f / 255f) - 1f)), 0f, 1f);
        float[] table = DfgTable.Value;
        int darker = 0;
        foreach ((int x, int y, Vector3 n, Vector3 v, BsdfSurface surface) in probes)
        {
            float nov = MathF.Max(Vector3.Dot(n, v), 1e-4f);
            (float a, float b) = BsdfMath.LookupDfg(table, DfgLut.Size, nov, surface.Roughness);
            BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(a, b), multipleScattering: true);
            Vector3 radiance = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, occlusion, BsdfMath.SpecularOcclusion(nov, occlusion, surface.Alpha));
            Vector3 actual = Pixel(occluded, x, y, Size);
            AssertPixel(Display(radiance, 0.5f), actual, 3.5f, $"occluded sphere at pixel {x},{y} (roughness {surface.Roughness}, NoV {nov:F2}, occlusion {occlusion})");
            if (Pixel(unoccluded, x, y, Size).X > actual.X + 20f)
            {
                darker++;
            }
        }

        // Every probe is at least as bright without the occlusion, and most are far brighter: the metals only through the specular occlusion.
        Assert.True(darker >= probes.Count * 3 / 4, $"only {darker} of {probes.Count} points are darker with the occlusion");
    }

    [Fact]
    public void ASunOnARoughMetalMatchesTheCpuTwinAndTheCompensationBrightensIt()
    {
        var model = new TestScene();
        int metal = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.95f, 0.8f, 0.45f, 1f), MetallicFactor = 1f, RoughnessFactor = 0.85f });
        model.AddGround(10, metal);
        Vector3 sunDirection = Vector3.Normalize(new Vector3(0.5f, 0.8f, 0.3f));
        var sunColor = new Vector3(2f, 1.9f, 1.7f);
        var camera = new Camera { Position = new Vector3(0f, 2.5f, 4f) };
        camera.LookAt(Vector3.Zero);
        const int width = 192;
        const int height = 108;
        RenderSettings settings = Legacy.Settings();

        byte[] compensated = Render(model.ToModel(), Vector3.Zero, sunDirection, sunColor, camera, settings, width, height);
        settings.Debug = DebugView.SingleScattering;
        byte[] single = Render(model.ToModel(), Vector3.Zero, sunDirection, sunColor, camera, settings, width, height);

        // The pixel at the center of the image sees the ground at a point the twin can compute.
        int x = width / 2;
        int y = (height / 2) + 20;
        Vector3 ray = RayThrough(camera, x, y, width, height);
        float t = -((Vector3)camera.Position).Y / ray.Y;
        Vector3 v = -ray;
        Vector3 n = Vector3.UnitY;
        BsdfSurface surface = BsdfMath.MakeSurface(new Vector3(0.95f, 0.8f, 0.45f), 1f, 0.85f);
        float nov = Vector3.Dot(n, v);
        (float a, float b) = BsdfMath.LookupDfg(DfgTable.Value, DfgLut.Size, nov, surface.Roughness);
        Assert.True(t > 0f);

        Vector3 Expected(bool multiple)
        {
            BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(a, b), multiple);
            Vector3 lit = BsdfMath.Evaluate(surface, energy, n, v, sunDirection).Total * sunColor * Vector3.Dot(n, sunDirection);
            return Display(lit, 1f);
        }

        AssertPixel(Expected(true), Pixel(compensated, x, y, width), 3.5f, "the sun on the rough metal, with the compensation");
        AssertPixel(Expected(false), Pixel(single, x, y, width), 3.5f, "the sun on the rough metal, single scattering");
        Assert.True(Pixel(compensated, x, y, width).X > Pixel(single, x, y, width).X + 10f, "the compensation brightens a rough metal");
    }
}
