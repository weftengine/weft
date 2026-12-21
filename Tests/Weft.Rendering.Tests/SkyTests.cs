using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>
/// The sky and image-based lighting on the GPU: the furnace under an environment map, the irradiance and the prefiltered mips against the CPU, the atmosphere's table against its twin and what the sky looks
/// like, and the capture that follows the sun over several frames.
/// </summary>
public class SkyTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Size = 160;
    private const float SunLux = 100_000f;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    /// <summary>A renderer that keeps its sky from one frame to the next, a scene and a target.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device, ModelData model, uint size = Size)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            Scene = Renderer.CreateScene(model);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, size, size, ImageUsage.ColorAttachment), "sky target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public RenderScene Scene { get; }

        public byte[] Render(Camera camera, RenderSettings settings)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, Scene, camera, RenderTarget.Offscreen(_target), settings);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public string[] SkyPasses() =>
            [.. Renderer.LastPlan!.Passes.Where(p => !p.Culled && (p.Name.StartsWith("Sky", StringComparison.Ordinal) || p.Name.StartsWith("Environment", StringComparison.Ordinal))).Select(p => p.Name)];

        public void Dispose()
        {
            _loop.WaitIdle();
            _loop.Dispose();
            _target.Dispose();
            Scene.Dispose();
            Renderer.Dispose();
        }
    }

    private static ModelData OneSphere(float roughness = 0f, float metallic = 1f)
    {
        var model = new TestScene();
        int material = model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = metallic, RoughnessFactor = roughness });
        model.AddSphere(Vector3.Zero, 1f, material, 48, 96);
        return model.ToModel();
    }

    private static Camera Front()
    {
        var camera = new Camera { Position = new Vector3(0, 0, 5), VerticalFov = 0.9f };
        camera.LookAt(Vector3.Zero);
        return camera;
    }

    private static Vector3 At(byte[] image, int x, int y, uint width = Size) => BsdfForwardTests.Pixel(image, x, y, (int)width);

    private static RenderSettings Half()
    {
        RenderSettings settings = Legacy.Settings();
        settings.Exposure = 0.5f;
        return settings;
    }

    private Vector3[] ReadSpecular(SceneRenderer renderer, int mip, int face, int size)
    {
        byte[] bytes = Device.ReadImage(renderer.Sky!.SpecularImage, ImageState.ShaderRead, (uint)mip, (uint)face);
        var texels = new Vector3[size * size];
        for (int i = 0; i < texels.Length; i++)
        {
            ReadOnlySpan<byte> t = bytes.AsSpan(i * 8, 8);
            texels[i] = new Vector3((float)BinaryPrimitives.ReadHalfLittleEndian(t), (float)BinaryPrimitives.ReadHalfLittleEndian(t[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(t[4..]));
        }

        return texels;
    }

    // ---- The furnace -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AFurnaceOfAWhiteEnvironmentMapMatchesTheCpuTwinWithAndWithoutTheCompensation()
    {
        (ModelData model, Camera camera, var probes) = BsdfForwardTests.FurnaceScene();
        const uint Width = 320;
        using var rig = new Rig(Device, model, Width);
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = EnvironmentData.FromRadiance(16, _ => Vector3.One);

        // The two-colour ambient light is not read when there is a sky.
        rig.Scene.AmbientSky = new Vector3(50f, 0f, 0f);
        rig.Scene.AmbientGround = new Vector3(0f, 50f, 0f);

        RenderSettings settings = Half();
        byte[] compensated = rig.Render(camera, settings);
        settings.Debug = DebugView.SingleScattering;
        byte[] single = rig.Render(camera, settings);

        float[] table = BsdfForwardTests.DfgTable.Value;
        Vector3 furnace = BsdfForwardTests.Display(Vector3.One, 0.5f);
        foreach ((int x, int y, Vector3 n, Vector3 v, BsdfSurface surface) in probes)
        {
            float nov = MathF.Max(Vector3.Dot(n, v), 1e-4f);
            (float a, float b) = BsdfMath.LookupDfg(table, DfgLut.Size, nov, surface.Roughness);
            foreach (bool multiple in new[] { true, false })
            {
                BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(a, b), multiple);
                float occlusion = BsdfMath.SpecularOcclusion(nov, 1f, surface.Alpha);
                Vector3 radiance = BsdfMath.ImageBased(surface, energy, Vector3.One, Vector3.One, Vector3.One, 1f, occlusion, occlusion);
                Vector3 actual = At(multiple ? compensated : single, x, y, Width);
                BsdfForwardTests.AssertPixel(BsdfForwardTests.Display(radiance, 0.5f), actual, 3.5f, $"{(multiple ? "compensated" : "single")} sphere at {x},{y} (roughness {surface.Roughness})");
                Assert.True(actual.X <= furnace.X + 3.5f && actual.Y <= furnace.Y + 3.5f && actual.Z <= furnace.Z + 3.5f, $"{x},{y} is brighter than the furnace: {actual}");
                if (multiple && surface.F0.X > 0.9f && surface.F0.Y > 0.9f)
                {
                    // A white metal keeps all the light, whatever its roughness: it is the colour of the furnace.
                    BsdfForwardTests.AssertPixel(furnace, actual, 6f, $"white metal at {x},{y} (roughness {surface.Roughness})");
                }
            }
        }

        // Behind the spheres is the environment itself.
        BsdfForwardTests.AssertPixel(furnace, At(compensated, 2, 2, Width), 2f, "the sky");

        // What the light is made of: the irradiance of 1 every way, and 1 in every texel of every mip.
        Vector3[] sh = rig.Renderer.Sky!.ReadIrradiance();
        foreach (Vector3 n in new[] { Vector3.UnitX, -Vector3.UnitY, Vector3.Normalize(new Vector3(1, 2, -3)) })
        {
            Vector3 irradiance = IblMath.EvaluateSh(sh, n);
            Assert.True(Vector3.Distance(Vector3.One, irradiance) < 0.01f, $"irradiance facing {n}: {irradiance}");
        }

        for (int mip = 0; mip < IblMath.PrefilterMipCount(64); mip++)
        {
            for (int face = 0; face < CubeMap.Faces; face++)
            {
                Assert.All(ReadSpecular(rig.Renderer, mip, face, 64 >> mip), t => Assert.True(Vector3.Distance(Vector3.One, t) < 0.005f, $"mip {mip} face {face}: {t}"));
            }
        }
    }

    // ---- Against the CPU --------------------------------------------------------------------------------------------------------------

    private static Vector3 Studio(Vector3 d)
    {
        Vector3 key = Vector3.Normalize(new Vector3(1f, 1f, 0.5f));
        Vector3 fill = Vector3.Normalize(new Vector3(-1f, 0f, -0.5f));
        return new Vector3(0.2f, 0.2f, 0.25f)
            + (new Vector3(3f, 2.4f, 2f) * MathF.Pow(MathF.Max(0f, Vector3.Dot(d, key)), 6f))
            + (new Vector3(0.2f, 0.5f, 1f) * MathF.Pow(MathF.Max(0f, Vector3.Dot(d, fill)), 3f));
    }

    [Fact]
    public void TheIrradianceOnTheGpuIsTheOneOfTheCpu()
    {
        EnvironmentData map = EnvironmentData.FromRadiance(32, Studio);
        using var rig = new Rig(Device, OneSphere());
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = map;

        rig.Render(Front(), Legacy.Settings());

        Vector3[] gpuSh = rig.Renderer.Sky!.ReadIrradiance();
        Vector3[] cpu = IblMath.ProjectSh(32, (face, x, y) => map.Texel(0, face, x, y));
        for (int i = 0; i < IblMath.ShCount; i++)
        {
            Assert.True(Vector3.Distance(cpu[i], gpuSh[i]) < 0.006f, $"coefficient {i}: CPU {cpu[i]}, GPU {gpuSh[i]}");
        }
    }

    [Fact]
    public void EachPrefilteredMipIsTheEnvironmentSeenByALobeOfItsRoughness()
    {
        const int EnvironmentSize = 64;
        EnvironmentData map = EnvironmentData.FromRadiance(EnvironmentSize, Studio);
        using var rig = new Rig(Device, OneSphere());
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = map;
        rig.Render(Front(), Legacy.Settings());

        // The integral the prefilter estimates, summed over every texel of the map: the radiance weighted by D(h) NoL around the direction (the view along the normal).
        const int Coarse = 32;
        var texels = (from face in Enumerable.Range(0, CubeMap.Faces)
                      from y in Enumerable.Range(0, Coarse)
                      from x in Enumerable.Range(0, Coarse)
                      let d = CubeMap.TexelDirection(face, x, y, Coarse)
                      select (Direction: d, Radiance: Studio(d), SolidAngle: CubeMap.TexelSolidAngle(x, y, Coarse))).ToArray();

        Vector3 Reference(Vector3 n, float roughness)
        {
            float alpha = roughness * roughness;
            Vector3 sum = Vector3.Zero;
            float weights = 0f;
            foreach ((Vector3 l, Vector3 radiance, float solidAngle) in texels)
            {
                float nol = Vector3.Dot(n, l);
                if (nol <= 0f)
                {
                    continue;
                }

                float noh = Vector3.Dot(n, Vector3.Normalize(n + l));
                float d = (noh * noh * ((alpha * alpha) - 1f)) + 1f;
                float weight = alpha * alpha / (MathF.PI * d * d) * nol * solidAngle;
                sum += radiance * weight;
                weights += weight;
            }

            return sum / weights;
        }

        int mips = IblMath.PrefilterMipCount(64);
        for (int mip = 1; mip < mips; mip++)
        {
            int size = 64 >> mip;
            float roughness = IblMath.RoughnessForMip(mip, mips);
            for (int face = 0; face < CubeMap.Faces; face++)
            {
                Vector3[] gpuTexels = ReadSpecular(rig.Renderer, mip, face, size);
                foreach ((int x, int y) in new[] { (size / 2, size / 2), (1, 1), (size - 2, size / 3) })
                {
                    Vector3 expected = Reference(CubeMap.TexelDirection(face, x, y, size), roughness);
                    Vector3 actual = gpuTexels[(y * size) + x];
                    Assert.True(Vector3.Distance(expected, actual) < 0.04f + (0.08f * expected.Length()), $"mip {mip} (roughness {roughness}) face {face} {x},{y}: expected {expected}, got {actual}");
                }
            }
        }

        // The first mip is the environment itself.
        Vector3[] mirror = ReadSpecular(rig.Renderer, 0, 0, 64);
        Assert.True(Vector3.Distance(map.Texel(0, 0, 20, 30), mirror[(30 * 64) + 20]) < 0.01f);
    }

    [Fact]
    public void TheMapIsSeenTheWayItFacesAndTurnsWithItsRotation()
    {
        static Vector3 ByAxis(Vector3 d)
        {
            if (MathF.Abs(d.Y) > MathF.Abs(d.X) && MathF.Abs(d.Y) > MathF.Abs(d.Z))
            {
                return new Vector3(0.2f);
            }

            return MathF.Abs(d.X) > MathF.Abs(d.Z)
                ? d.X > 0 ? new Vector3(0.8f, 0f, 0f) : new Vector3(0f, 0.8f, 0f)
                : d.Z > 0 ? new Vector3(0f, 0f, 0.8f) : new Vector3(0.8f, 0.8f, 0f);
        }

        using var rig = new Rig(Device, OneSphere(roughness: 0f));
        SkyEnvironment sky = SkyEnvironment.FromMap(0);
        rig.Scene.Sky = sky;
        rig.Scene.SkyMap = EnvironmentData.FromRadiance(64, ByAxis);
        RenderSettings settings = Legacy.Settings();
        const int Centre = (int)Size / 2;

        // A mirror ball shows what is behind the camera (+Z); past the ball is what is ahead (-Z).
        byte[] image = rig.Render(Front(), settings);
        Vector3 ball = At(image, Centre, Centre);
        Vector3 behind = At(image, 3, 3);
        Assert.True(ball.Z > 150 && ball.X < 60 && ball.Y < 60, $"the ball shows +Z (blue): {ball}");
        Assert.True(behind.X > 150 && behind.Y > 150 && behind.Z < 60, $"the sky ahead is -Z (yellow): {behind}");

        // A quarter turn counterclockwise seen from above brings +X to -Z, and -X to +Z.
        sky.Rotation = MathF.PI / 2f;
        rig.Scene.Sky = sky;
        image = rig.Render(Front(), settings);
        ball = At(image, Centre, Centre);
        behind = At(image, 3, 3);
        Assert.True(ball.Y > 150 && ball.X < 60 && ball.Z < 60, $"the ball shows -X (green): {ball}");
        Assert.True(behind.X > 150 && behind.Y < 60 && behind.Z < 60, $"the sky ahead is +X (red): {behind}");
        Assert.Empty(rig.SkyPasses()); // turning computes nothing

        // A stop of brightness doubles what is seen.
        sky.BrightnessStops = -1f;
        rig.Scene.Sky = sky;
        Vector3 dimmed = At(rig.Render(Front(), settings), 3, 3);
        BsdfForwardTests.AssertPixel(BsdfForwardTests.Display(new Vector3(0.4f, 0f, 0f), 1f), dimmed, 3f, "one stop down");
    }

    private static ModelData Brushed(float roughness, float strength, float rotation)
    {
        var model = new TestScene();
        int material = model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = roughness, AnisotropyStrength = strength, AnisotropyRotation = rotation });
        model.AddSphere(Vector3.Zero, 1f, material, 48, 96);
        return model.ToModel();
    }

    private byte[] RenderUnder(ModelData model, EnvironmentData map)
    {
        using var rig = new Rig(Device, model);
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = map;
        return rig.Render(Front(), Legacy.Settings());
    }

    [Fact]
    public void AnAnisotropicSurfaceReflectsAThinBandMoreBroadlyThanAnIsotropicOneOfTheSameRoughness()
    {
        // The band is about 2 pixels thick on a mirror ball. Its reflection in a surface that is stretched along the tangent (here around the ball, so across the band) is wider than in an isotropic
        // one: the prefiltered map is read at the roughness the stretched lobe has, not at the material's.
        EnvironmentData band = EnvironmentData.FromRadiance(128, d => MathF.Abs(d.Y) < 0.04f ? new Vector3(0.6f) : Vector3.Zero);
        const int Centre = (int)Size / 2;

        float Tail(byte[] image)
        {
            float peak = Enumerable.Range(Centre - 1, 3).Max(y => At(image, Centre, y).X);
            float tail = Enumerable.Range(8, 7).Sum(k => Linear(At(image, Centre, Centre - k).X)) / 7f;
            return tail / Linear(peak);
        }

        float isotropic = Tail(RenderUnder(Brushed(0.2f, 0f, 0f), band));
        float brushed = Tail(RenderUnder(Brushed(0.2f, 1f, 0f), band));

        Assert.True(brushed > isotropic * 2f && brushed > 0.05f, $"away from the band the isotropic ball shows {isotropic} of its peak and the brushed one {brushed}");
    }

    [Fact]
    public void TheDirectionOfTheAnisotropyBendsWhereTheEnvironmentIsReadFrom()
    {
        // Two halves of the sky; a ball brushed around it and a ball brushed along it. With a reflection read along the plain mirror vector the two would show the same light.
        EnvironmentData halves = EnvironmentData.FromRadiance(64, d => d.X > 0f ? new Vector3(0.7f, 0.1f, 0.1f) : new Vector3(0.1f, 0.1f, 0.7f));
        byte[] around = RenderUnder(Brushed(0.3f, 1f, 0f), halves);
        byte[] along = RenderUnder(Brushed(0.3f, 1f, MathF.PI / 2f), halves);

        float difference = 0f;
        int count = 0;
        const int Centre = (int)Size / 2;
        for (int y = Centre - 25; y <= Centre + 25; y += 2)
        {
            for (int x = Centre - 25; x <= Centre + 25; x += 2)
            {
                if (((x - Centre) * (x - Centre)) + ((y - Centre) * (y - Centre)) < 25 * 25)
                {
                    difference += Vector3.Distance(At(around, x, y), At(along, x, y));
                    count++;
                }
            }
        }

        Assert.True(difference / count > 4f, $"the two balls differ by {difference / count} levels on average");
    }

    [Fact]
    public void WhatIsAboveIsAtTheTopOfThePicture()
    {
        using var rig = new Rig(Device, Empty(), 64);
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = EnvironmentData.FromRadiance(64, d => d.Y > 0 ? new Vector3(0.8f, 0f, 0f) : new Vector3(0f, 0.8f, 0f));
        var camera = new Camera { Position = new Vector3(0, 0, 5), VerticalFov = 2f };
        camera.LookAt(Vector3.Zero);

        byte[] image = rig.Render(camera, Legacy.Settings());

        Assert.True(At(image, 32, 4, 64) is { X: > 150, Y: < 60 }, "the sky above is at the top");
        Assert.True(At(image, 32, 59, 64) is { Y: > 150, X: < 60 }, "and what is below at the bottom");
    }

    // ---- The atmosphere ----------------------------------------------------------------------------------------------------------------

    private static RenderSettings Daylight() => new() { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = 15f };

    private static void SetSun(RenderScene scene, float elevationDegrees)
    {
        float e = elevationDegrees * MathF.PI / 180f;
        scene.SunDirection = new Vector3(0f, MathF.Sin(e), -MathF.Cos(e)); // ahead of a camera that looks along -Z
        scene.SunColor = new Vector3(SunLux);
        scene.Sky = SkyEnvironment.Atmosphere();
    }

    private static Camera Looking(Vector3 direction)
    {
        var camera = new Camera { Position = new Vector3(0, 2, 0), VerticalFov = 0.5f };
        camera.LookAt(new Double3(direction.X, 2 + direction.Y, direction.Z));
        return camera;
    }

    private static ModelData Empty()
    {
        var model = new TestScene();
        int material = model.AddMaterial(new MaterialData());
        model.AddSphere(new Vector3(0, -1000, 0), 0.1f, material, 4, 8); // out of sight
        return model.ToModel();
    }

    [Fact]
    public void TheTransmittanceTableIsTheOneOfTheCpu()
    {
        using var rig = new Rig(Device, Empty(), 32);
        SetSun(rig.Scene, 45f);
        rig.Render(Looking(new Vector3(0, 0, -1)), Daylight());

        byte[] bytes = Device.ReadImage(rig.Renderer.Sky!.TransmittanceImage, ImageState.ShaderRead);
        float worst = 0f;
        for (int y = 0; y < SkyRenderer.TransmittanceHeight; y += 3)
        {
            // The last columns graze the horizon, where rounding decides whether the ray meets the ground.
            for (int x = 0; x < SkyRenderer.TransmittanceWidth - 4; x += 7)
            {
                var uv = new Vector2(x / (SkyRenderer.TransmittanceWidth - 1f), y / (SkyRenderer.TransmittanceHeight - 1f));
                (float altitude, float mu) = AtmosphereMath.TransmittanceRay(uv);
                Vector3 expected = AtmosphereMath.Transmittance(altitude, mu);
                if (AtmosphereMath.HitsGround(altitude, mu))
                {
                    continue;
                }

                ReadOnlySpan<byte> t = bytes.AsSpan(((y * SkyRenderer.TransmittanceWidth) + x) * 8, 8);
                var actual = new Vector3((float)BinaryPrimitives.ReadHalfLittleEndian(t), (float)BinaryPrimitives.ReadHalfLittleEndian(t[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(t[4..]));
                worst = MathF.Max(worst, Vector3.Distance(expected, actual));
            }
        }

        Assert.True(worst < 0.006f, $"the table is {worst} from the CPU's");
    }

    [Fact]
    public void TheSkyIsBlueAtNoonRedAtSunsetAndDarkAtNight()
    {
        using var rig = new Rig(Device, Empty(), 64);

        SetSun(rig.Scene, 60f);
        Vector3 zenith = At(rig.Render(Looking(new Vector3(0f, 1f, 0.5f)), Daylight()), 32, 32, 64);
        Assert.True(zenith.Z > zenith.X + 40 && zenith.Z > zenith.Y + 15, $"the noon sky is blue: {zenith}");
        Assert.InRange(zenith.Z, 60f, 250f); // some thousands of cd/m2 at EV 15, neither black nor clipped

        SetSun(rig.Scene, 1f);
        RenderSettings dusk = Daylight();
        dusk.Ev100 = 11f;
        Vector3 sunset = At(rig.Render(Looking(new Vector3(0.12f, 0.03f, -1f)), dusk), 32, 32, 64);
        Assert.True(sunset.X > sunset.Z + 30, $"the sky around a setting sun is red: {sunset}");

        SetSun(rig.Scene, -30f);
        Vector3 night = At(rig.Render(Looking(new Vector3(0f, 0.5f, -1f)), Daylight()), 32, 32, 64);
        Assert.True(night.X < 3 && night.Y < 3 && night.Z < 3, $"the night sky is dark: {night}");
    }

    [Fact]
    public void TheSunsDiskIsInTheSky()
    {
        using var rig = new Rig(Device, Empty(), 64);
        SetSun(rig.Scene, 20f);
        float e = 20f * MathF.PI / 180f;
        var camera = Looking(new Vector3(0f, MathF.Sin(e), -MathF.Cos(e)));
        camera.VerticalFov = 0.05f; // the disk, 0.0093 radians across, is about a fifth of the picture

        byte[] image = rig.Render(camera, Daylight());

        Vector3 disk = At(image, 32, 32, 64);
        Vector3 beside = At(image, 2, 32, 64);
        Assert.True(disk.X > 250 && disk.Y > 250, $"the disk is blinding: {disk}");
        Assert.True(beside.X < disk.X - 20 || beside.Z < disk.Z - 20, $"and has an edge: {beside}");
    }

    [Fact]
    public void TheSkysLightOnTheGroundIsAFractionOfTheSunsAndBlue()
    {
        using var rig = new Rig(Device, Empty(), 16);
        SetSun(rig.Scene, 60f);
        rig.Render(Looking(new Vector3(0, 0, -1)), Daylight());

        // Per unit of the sun's illuminance above the air: what a surface facing up receives from the whole sky.
        Vector3[] sh = rig.Renderer.Sky!.ReadIrradiance();
        Vector3 up = IblMath.EvaluateSh(sh, Vector3.UnitY) * MathF.PI;
        Vector3 down = IblMath.EvaluateSh(sh, -Vector3.UnitY) * MathF.PI;

        // A clear sky's diffuse light is some 5 to 25 % of the sun's.
        Assert.InRange(up.Y, 0.05f, 0.25f);
        Assert.True(up.Z > up.X * 1.5f, $"the light of the sky is blue: {up}");

        // From below comes the ground: about its albedo (0.3) times the sun on it (T cos 30 degrees).
        float ground = 0.3f * AtmosphereMath.SunlightAt(0.001f, MathF.Sin(MathF.PI / 3f)).Y * MathF.Sin(MathF.PI / 3f);
        Assert.InRange(down.Y, ground * 0.7f, ground * 1.3f);
    }

    // The luminance a displayed byte stands for (the tone mapper leaves what is under its compression point as it is).
    private static float Linear(float displayed)
    {
        float v = displayed / 255f;
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }

    private static float SunDiskSolidAngle => 2f * MathF.PI * (1f - MathF.Cos(AtmosphereMath.SunAngularRadius));

    // A camera at a height of 2 m looking at the sun, which is `elevation` (radians) above the horizontal, through a lens that makes the disk some 12 pixels across.
    private static (Camera Camera, Vector3 ToSun) AtTheSun(float elevation)
    {
        var toSun = new Vector3(0f, MathF.Sin(elevation), -MathF.Cos(elevation));
        Camera camera = Looking(toSun);
        camera.VerticalFov = 0.05f;
        return (camera, toSun);
    }

    // The exposure that shows a disk of this radiance as a quarter of the sensor's range.
    private static RenderSettings ForTheDisk(float radiance) => new() { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = MathF.Log2(radiance / (ExposureMath.SaturationFactor * 0.25f)) };

    [Fact]
    public void TheSunsDiskIsTheSunsLightWhateverTheBrightnessOfTheSky()
    {
        // The brightness changes the sky, and not the sun (the directional light); the disk that stands for it must agree.
        float altitude = AtmosphereMath.AltitudeKm(2.0);
        float elevation = 20f * MathF.PI / 180f;
        float radiance = SunLux * AtmosphereMath.Transmittance(altitude, MathF.Sin(elevation)).Y / SunDiskSolidAngle;
        RenderSettings settings = ForTheDisk(radiance);
        Vector3 expected = BsdfForwardTests.Display(new Vector3(radiance), ExposureMath.Scale(settings.Ev100));

        using var rig = new Rig(Device, Empty(), 64);
        (Camera camera, Vector3 toSun) = AtTheSun(elevation);
        foreach (float stops in new[] { 0f, -2f, 1f })
        {
            rig.Scene.SunDirection = toSun;
            rig.Scene.SunColor = new Vector3(SunLux);
            rig.Scene.Sky = SkyEnvironment.Atmosphere() with { BrightnessStops = stops };

            Vector3 disk = At(rig.Render(camera, settings), 32, 32, 64);

            Assert.True(MathF.Abs(disk.Y - expected.Y) <= 4f, $"at {stops} stops the disk shows {disk.Y} of {expected.Y}");
        }
    }

    [Fact]
    public void TheSunsDiskIsNotDimmedAtTheHorizonOnTopOfBeingCutThere()
    {
        // The sun's centre on the horizon: the half of the disk that is above it is what it is, and the half below is gone, which is all the dimming there should be.
        float altitude = AtmosphereMath.AltitudeKm(2.0);
        float horizon = AtmosphereMath.HorizonCosine(altitude);
        (Camera camera, Vector3 toSun) = AtTheSun(MathF.Asin(horizon));
        float pixelAngle = 2f * MathF.Tan(0.025f) / 64f;
        float centre = AtmosphereMath.Transmittance(altitude, horizon + (3f * pixelAngle)).Y * SunLux / SunDiskSolidAngle;
        RenderSettings settings = ForTheDisk(centre);

        using var rig = new Rig(Device, Empty(), 64);
        rig.Scene.SunDirection = toSun;
        rig.Scene.SunColor = new Vector3(SunLux);
        rig.Scene.Sky = SkyEnvironment.Atmosphere();
        byte[] image = rig.Render(camera, settings);

        // Rows 29, 27 and 25 are 2.5, 4.5 and 6.5 pixels above the sun's centre; the disk's radius is about 6 pixels.
        foreach ((int row, float above) in new[] { (29, 2.5f), (27, 4.5f) })
        {
            float mu = horizon + (above * pixelAngle);
            Vector3 radiance = AtmosphereMath.Transmittance(altitude, mu) * SunLux / SunDiskSolidAngle;
            Vector3 expected = BsdfForwardTests.Display(radiance, ExposureMath.Scale(settings.Ev100));
            Vector3 actual = At(image, 32, row, 64);
            Assert.True(MathF.Abs(actual.Y - expected.Y) <= 5f, $"{above} pixels above the sun's centre the disk shows {actual.Y} of {expected.Y}");
        }

        // Below the horizon there is nothing of it.
        Assert.True(At(image, 32, 36, 64).Y < 8f, "the half of the disk under the horizon is the ground");
    }

    [Fact]
    public void TheSunsLightIsColouredByTheAirItCameThrough()
    {
        // A matte white ground seen from above, lit by the sun alone (a black sky would need no sun): compare with the same sun without a sky.
        var model = new TestScene();
        int material = model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 0f, RoughnessFactor = 1f });
        model.AddGround(20f, material);
        using var rig = new Rig(Device, model.ToModel(), 32);
        var camera = new Camera { Position = new Vector3(0, 10, 0.1f), VerticalFov = 0.5f };
        camera.LookAt(Vector3.Zero);
        RenderSettings settings = Daylight();
        settings.Ev100 = 14f;

        SetSun(rig.Scene, 5f);
        Vector3 under = At(rig.Render(camera, settings), 16, 16, 32);
        rig.Scene.Sky = null;
        rig.Scene.AmbientSky = rig.Scene.AmbientGround = Vector3.Zero;
        Vector3 space = At(rig.Render(camera, settings), 16, 16, 32);

        Assert.True(MathF.Abs(space.X - space.Z) < 8, $"a white sun on a white ground: {space}");
        Assert.True(under.Z / under.X < space.Z / space.X - 0.1f, $"a low sun through the air is warm, even with the blue of the sky added: {under} and {space}");
    }

    [Fact]
    public void AMovingSunIsCapturedOverSeveralFramesAndEndsAsAFreshCapture()
    {
        using var rig = new Rig(Device, Empty(), 16);
        Camera camera = Looking(new Vector3(0, 0, -1));
        SetSun(rig.Scene, 60f);

        rig.Render(camera, Daylight());
        string[] first = rig.SkyPasses();
        Assert.Contains("Sky transmittance", first);
        Assert.Contains("Sky capture", first);
        Assert.Contains("Environment prefilter mip 4", first);
        Assert.Equal("Environment irradiance", first[^1]);
        Vector3[] high = rig.Renderer.Sky!.ReadIrradiance();

        rig.Render(camera, Daylight());
        Assert.Empty(rig.SkyPasses()); // nothing changed

        // A change of the sun's lux or colour computes nothing either: the tables are for a sun of unit illuminance.
        rig.Scene.SunColor = new Vector3(SunLux, SunLux * 0.5f, 0f);
        rig.Render(camera, Daylight());
        Assert.Empty(rig.SkyPasses());

        SetSun(rig.Scene, 10f);
        rig.Render(camera, Daylight());
        string[] started = rig.SkyPasses();
        Assert.Equal(["Sky view", "Sky capture"], started.Take(2));
        Assert.All(started.Skip(2), p => Assert.StartsWith("Sky capture mip", p, StringComparison.Ordinal));
        Assert.Equal(high, rig.Renderer.Sky.ReadIrradiance()); // still the finished one

        for (int mip = 0; mip < IblMath.PrefilterMipCount(SkyRenderer.CaptureSize); mip++)
        {
            rig.Render(camera, Daylight());
            Assert.Equal([$"Environment prefilter mip {mip}"], rig.SkyPasses());
            Assert.Equal(high, rig.Renderer.Sky.ReadIrradiance());
        }

        rig.Render(camera, Daylight());
        Assert.Equal(["Environment irradiance"], rig.SkyPasses());
        Vector3[] low = rig.Renderer.Sky.ReadIrradiance();
        Assert.NotEqual(high, low);
        Vector3[] amortised = ReadSpecular(rig.Renderer, 2, 5, SkyRenderer.CaptureSize >> 2);

        rig.Render(camera, Daylight());
        Assert.Empty(rig.SkyPasses());

        using var fresh = new Rig(Device, Empty(), 16);
        SetSun(fresh.Scene, 10f);
        fresh.Render(camera, Daylight());
        Assert.Equal(low, fresh.Renderer.Sky!.ReadIrradiance());
        Assert.Equal(amortised, ReadSpecular(fresh.Renderer, 2, 5, SkyRenderer.CaptureSize >> 2));
    }

    [Fact]
    public void ChangingTheSourceOrTheMapReplacesTheLightInTheSameFrame()
    {
        using var rig = new Rig(Device, OneSphere(roughness: 1f, metallic: 0f));
        RenderSettings settings = Legacy.Settings();
        EnvironmentData red = EnvironmentData.FromRadiance(16, _ => new Vector3(0.7f, 0f, 0f));
        EnvironmentData green = EnvironmentData.FromRadiance(128, _ => new Vector3(0f, 0.7f, 0f));
        const int Centre = (int)Size / 2;

        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = red;
        Assert.True(At(rig.Render(Front(), settings), Centre, Centre) is { X: > 150, Y: < 60 });

        rig.Scene.SkyMap = green; // another size too
        Assert.True(At(rig.Render(Front(), settings), Centre, Centre) is { Y: > 150, X: < 60 });

        rig.Scene.Sky = SkyEnvironment.Atmosphere(); // with no sun: black
        rig.Scene.SunColor = Vector3.Zero;
        Assert.True(At(rig.Render(Front(), settings), Centre, Centre) is { X: < 3, Y: < 3, Z: < 3 });

        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = red;
        Assert.True(At(rig.Render(Front(), settings), Centre, Centre) is { X: > 150, Y: < 60 });

        // A map that is missing is no sky: the clear colour and the two-colour ambient light.
        rig.Scene.SkyMap = null;
        rig.Scene.AmbientSky = rig.Scene.AmbientGround = new Vector3(0f, 0f, 0.7f);
        settings.SkyColor = new Vector3(0.5f, 0f, 0.5f);
        byte[] image = rig.Render(Front(), settings);
        Assert.True(At(image, Centre, Centre) is { Z: > 150, X: < 60 });
        Assert.True(At(image, 3, 3) is { X: > 150, Z: > 150, Y: < 60 });
        Assert.Empty(rig.SkyPasses());
    }

    [Fact]
    public void TheSkyIsMeteredByTheAutoExposure()
    {
        // Nothing but sky: the exposure settles on its luminance. A clear colour would not be measured at all.
        using var rig = new Rig(Device, Empty(), 64);
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = EnvironmentData.FromRadiance(16, _ => new Vector3(4000f));
        var settings = new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, DeltaTime = 1f / 60f };

        rig.Render(Front(), settings);
        rig.Render(Front(), settings);

        (_, float ev, float luminance) = rig.Renderer.ReadExposureState();
        Assert.InRange(luminance, 3500f, 4500f);
        Assert.Equal(ExposureMath.TargetEv100(MathF.Log2(luminance), settings.MinEv100, settings.MaxEv100, settings.AutoDarkSceneBias), ev, 0.2f);
    }

    [Fact]
    public void ABlendedSurfaceIsDrawnOverTheSky()
    {
        var model = new TestScene();
        int glass = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 0.5f), AlphaMode = AlphaMode.Blend, Unlit = true });
        model.AddSphere(Vector3.Zero, 1f, glass);
        using var rig = new Rig(Device, model.ToModel());
        rig.Scene.Sky = SkyEnvironment.FromMap(0);
        rig.Scene.SkyMap = EnvironmentData.FromRadiance(16, _ => new Vector3(0.6f));

        byte[] image = rig.Render(Front(), Legacy.Settings());

        float open = At(image, 3, 3).X;
        float through = At(image, (int)Size / 2, (int)Size / 2).X;
        Assert.True(through < open - 20 && through > 40, $"half the sky shows through: {through} of {open}");
    }

    [Fact]
    public void AnEntityWithASkyEnvironmentIsTheWorldsSky()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var renderer = new SceneRenderer(Device, cacheDirectory: s_shaderCache);
        var files = new VirtualFileSystem();
        var content = new ContentLoader(files);
        using var models = new ModelLibrary(files, content);
        using var environments = new EnvironmentLibrary(files, content);
        using var world = new World();
        using var view = new RenderWorld(world, models, environments) { WaitForModels = true };
        using var without = new RenderWorld(world, models) { WaitForModels = true };
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, 16, 16, ImageUsage.ColorAttachment), "sky world target");
        using FrameLoop loop = Device.CreateFrameLoop();
        uint map = environments.Add(EnvironmentData.FromRadiance(16, _ => new Vector3(0f, 0.7f, 0f)));
        Entity entity = world.CreateEntity();
        world.Set(entity, SkyEnvironment.FromMap(map));
        var settings = new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, SkyColor = new Vector3(0.7f, 0f, 0f) };

        Vector3 Draw(RenderWorld source)
        {
            Frame frame = loop.BeginFrame()!;
            renderer.Render(frame, source, Front(), RenderTarget.Offscreen(target), settings);
            loop.EndFrame(frame);
            loop.WaitIdle();
            return At(Device.ReadImage(target, ImageState.TransferSource), 8, 8, 16);
        }

        Assert.True(Draw(view) is { Y: > 150, X: < 60 });
        Assert.True(Draw(without) is { X: > 150, Y: < 60 }, "without a library there is no map, and so no sky");
        world.Set(entity, SkyEnvironment.FromMap(map + 1));
        Assert.True(Draw(view) is { X: > 150, Y: < 60 }, "an id nobody has is no sky");
        world.Remove<SkyEnvironment>(entity);
        Assert.True(Draw(view) is { X: > 150, Y: < 60 });
    }
}
