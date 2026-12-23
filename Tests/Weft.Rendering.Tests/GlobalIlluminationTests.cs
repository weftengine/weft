using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// Dynamic diffuse global illumination (Docs/engine/graphics/gi.md): the probe volumes of a <see cref="GiVolume"/>, the light they gather from rays and the ambient light the forward pass reads from them. GPU tests, which
/// skip on a device that cannot trace rays (<see cref="GraphicsDevice.SupportsRayQuery"/>), except the ones of the device that cannot, which turn ray queries off to try that path on any GPU. They read the picture back and
/// compare colors at points of the world whose content is worked out from the geometry (a Cornell-like room, a wall between two rooms); there are no reference images. The volumes are small and updated every frame
/// (the budget is the whole volume), so a few dozen frames converge.
/// </summary>
public partial class GlobalIlluminationTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private void RequireRayQuery()
    {
        if (!Device.SupportsRayQuery)
        {
            Assert.Skip($"{Device.Name} cannot trace rays (acceleration structures and ray queries).");
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Global illumination test target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public static RenderSettings Settings(GiMode gi, int budget = 8192, bool pathTracing = false, int samples = 1, int bounces = 3) => new()
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            ShadowMapSize = 1024,
            LocalShadowAtlasSize = 1024,
            LocalShadowTileSize = 256,
            OcclusionCulling = false,
            SunAngularDiameter = 0f,
            Gi = gi,
            GiProbesPerFrame = budget,
            PathTracing = pathTracing,
            PathTracerSamples = samples,
            PathTracerMaxBounces = bounces,
            DeltaTime = 1f / 60f,
        };

        public byte[] Render(RenderScene scene, Camera camera, RenderSettings settings, int frames = 1)
        {
            byte[] pixels = [];
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
                pixels = _device.ReadImage(_target, ImageState.TransferSource);
            }

            return pixels;
        }

        /// <summary>Renders a source that is not a <see cref="RenderScene"/> (its placements can move between frames).</summary>
        internal byte[] RenderSource(IRenderSource source, Camera camera, RenderSettings settings, int frames = 1)
        {
            byte[] pixels = [];
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(_target), settings, null);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
                pixels = _device.ReadImage(_target, ImageState.TransferSource);
            }

            return pixels;
        }

        public IReadOnlyList<string> Passes => Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name).ToList();

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    // ---- Reading the picture ---------------------------------------------------------------------------------------------------

    private static (int X, int Y) Project(Camera camera, Double3 worldPoint)
    {
        Vector3 rel = worldPoint.RelativeTo(camera.Position);
        Matrix4x4 vp = camera.View * camera.Projection(Width / (float)Height);
        Vector4 clip = Vector4.Transform(new Vector4(rel, 1f), vp);
        int px = Math.Clamp((int)((((clip.X / clip.W) * 0.5f) + 0.5f) * Width), 1, (int)Width - 2);
        int py = Math.Clamp((int)((((clip.Y / clip.W) * 0.5f) + 0.5f) * Height), 1, (int)Height - 2);
        return (px, py);
    }

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    /// <summary>
    /// The radiance (the exposed value: the test's exposure scales by 1) a pixel's bytes stand for: the sRGB curve and the PBR Neutral tone mapper's dark offset undone. Exact for a color under the mapper's compression
    /// point (0.76), which is all the rooms here make.
    /// </summary>
    private static Vector3 Radiance(byte[] rgba, int x, int y)
    {
        int i = ((y * (int)Width) + x) * 4;
        var c = new Vector3(SrgbToLinear(rgba[i] / 255f), SrgbToLinear(rgba[i + 1] / 255f), SrgbToLinear(rgba[i + 2] / 255f));
        float min = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
        float offset = min < 0.04f ? ((1f - MathF.Sqrt(MathF.Max(1f - (25f * min), 0f))) / 12.5f) - min : 0.04f;
        return c + new Vector3(offset);
    }

    /// <summary>The mean radiance of the pixels within <paramref name="radius"/> of the pixel that shows a point of the world.</summary>
    private static Vector3 RadianceAt(byte[] rgba, Camera camera, double x, double y, double z, int radius = 1)
    {
        (int px, int py) = Project(camera, new Double3(x, y, z));
        Vector3 sum = Vector3.Zero;
        int count = 0;
        for (int yy = py - radius; yy <= py + radius; yy++)
        {
            for (int xx = px - radius; xx <= px + radius; xx++)
            {
                sum += Radiance(rgba, xx, yy);
                count++;
            }
        }

        return sum / count;
    }

    // ---- The rooms -------------------------------------------------------------------------------------------------------------

    private static int Matte(TestScene scene, Vector3 color) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(color, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, SpecularFactor = 0f });

    private static readonly Vector3 s_white = new(0.75f);
    private static readonly Vector3 s_red = new(0.8f, 0.05f, 0.05f);
    private static readonly Vector3 s_green = new(0.05f, 0.7f, 0.05f);

    /// <summary>
    /// A Cornell-like room: 6 m wide (x from -3 to 3), 4 m high and 6 m deep (z from -3 to 3), the walls 0.2 m thick slabs around it (the ceiling only with <paramref name="roof"/>). The left wall (x = -3) is red, the right one green, the rest white. The front (z = 3)
    /// is a white wall too, with a door 2 m wide of nothing in it only when <paramref name="openFront"/>.
    /// </summary>
    private static TestScene Room(bool openFront = true, Vector3? left = null, Vector3? right = null, bool roof = true)
    {
        var model = new TestScene();
        int white = Matte(model, s_white);
        int red = Matte(model, left ?? s_red);
        int green = Matte(model, right ?? s_green);
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(6.4f, 0.2f, 6.4f), white);
        if (roof)
        {
            model.AddBox(new Vector3(0f, 4.1f, 0f), new Vector3(6.4f, 0.2f, 6.4f), white);
        }

        model.AddBox(new Vector3(0f, 2f, -3.1f), new Vector3(6.4f, 4f, 0.2f), white)
            .AddBox(new Vector3(-3.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), red)
            .AddBox(new Vector3(3.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), green);
        if (!openFront)
        {
            model.AddBox(new Vector3(0f, 2f, 3.1f), new Vector3(6.4f, 4f, 0.2f), white);
        }

        return model;
    }

    /// <summary>A scene lit by nothing but its lights: no sun, no sky, no ambient light.</summary>
    private static RenderScene Dark(SceneRenderer renderer, TestScene model)
    {
        RenderScene scene = renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = Vector3.Zero;
        scene.AmbientGround = Vector3.Zero;
        scene.SunCastsShadows = false;
        scene.LocalLightsCastShadows = true;
        return scene;
    }

    private static Camera LookingAt(Double3 position, Double3 target)
    {
        var camera = new Camera { Position = position };
        camera.LookAt(target);
        return camera;
    }

    /// <summary>A volume around the room that updates at once (the hysteresis is low so a few dozen frames converge).</summary>
    private static GiVolume Volume(Vector3 size, float spacing = 1f, float hysteresis = 0.9f, int rays = 128, float bias = 0f) =>
        new() { Size = size, ProbeSpacing = spacing, RaysPerProbe = rays, Hysteresis = hysteresis, NormalBias = bias, ViewBias = bias };

    /// <summary>The light of the room: a point light 1.5 m under the ceiling, bright enough for the bounces to show and dim enough for the picture to stay under the tone mapper's compression point.</summary>
    private static LightData RoomLight() => TestScene.Point(new Vector3(0f, 2.5f, 0f), Vector3.One, 8f, range: 30f);

    private const int Frames = 48;

    // ---- Color bleeding --------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheFloorNextToARedWallIsRedderThanGreenAndNextToAGreenWallGreenerWithGiAndTheSameWithout()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        TestScene model = Room()
            .AddLight(RoomLight());
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f))));
        Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));

        byte[] off = rig.Render(scene, camera, Rig.Settings(GiMode.Off), Frames);
        Assert.False(rig.Renderer.LastFrameUsedGi);
        Assert.DoesNotContain("GI trace", rig.Passes);
        byte[] on = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), Frames);
        Assert.True(rig.Renderer.LastFrameUsedGi);
        Assert.Contains("GI trace", rig.Passes);

        // The light the probes add is the difference of the two pictures: the direct light is the same in both.
        Vector3 leftOff = RadianceAt(off, camera, -2.7, 0, 0);
        Vector3 leftOn = RadianceAt(on, camera, -2.7, 0, 0);
        Vector3 rightOff = RadianceAt(off, camera, 2.7, 0, 0);
        Vector3 rightOn = RadianceAt(on, camera, 2.7, 0, 0);
        Vector3 leftGi = leftOn - leftOff;
        Vector3 rightGi = rightOn - rightOff;
        Assert.True(leftGi.X > leftGi.Y * 1.25f, $"next to the red wall the added light is red: {leftGi} (without {leftOff}, with {leftOn})");
        Assert.True(rightGi.Y > rightGi.X * 1.25f, $"next to the green wall the added light is green: {rightGi} (without {rightOff}, with {rightOn})");
        Assert.True(leftGi.X - leftGi.Y > rightGi.X - rightGi.Y, $"the red wall's side is redder than the green wall's: {leftGi}, {rightGi}");
        Assert.True(leftGi.X > 0.01f && rightGi.Y > 0.01f, $"the walls give light: {leftGi}, {rightGi}");

        // Without GI the floor's ambient light is nothing: the direct light of a point light has no color from a wall.
        Assert.True(MathF.Abs(leftOff.X - leftOff.Y) < 0.01f, $"the white floor is white without GI: {leftOff}");
    }

    // ---- The light changes -----------------------------------------------------------------------------------------------------

    /// <summary>The light GI adds at a point of the floor: the picture with probes minus the one without (rendered by another renderer, since drawing without GI frees the volume's probes).</summary>
    private static float Added(Rig on, Rig off, RenderScene sceneOn, RenderScene sceneOff, Camera camera, RenderSettings settings, int frames, double x, double z)
    {
        byte[] with = on.Render(sceneOn, camera, settings, frames);
        byte[] without = off.Render(sceneOff, camera, Rig.Settings(GiMode.Off));
        Vector3 d = RadianceAt(with, camera, x, 0, z) - RadianceAt(without, camera, x, 0, z);
        return Luminance(d);
    }

    private static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    private static void Place(RenderScene scene, GiVolume volume) => scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), volume));

    [Fact]
    public void ALightSwitchedOffFadesFromTheRoomAtTheHysteresisPaceAndOneSwitchedOnFillsItAgainAtOnce()
    {
        RequireRayQuery();
        using var on = new Rig(Device);
        using var off = new Rig(Device);
        TestScene model = Room().AddLight(RoomLight());
        using RenderScene sceneOn = Dark(on.Renderer, model);
        using RenderScene sceneOff = Dark(off.Renderer, model);
        Place(sceneOn, Volume(new Vector3(8f, 6f, 8f)));
        Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);

        float lit = Added(on, off, sceneOn, sceneOff, camera, gi, 150, 0, -1);
        Assert.True(lit > 0.03f, $"the lit room has bounce light on the floor: {lit}");

        // The light goes out. Every frame the probes keep 0.9 of what they hold and take 0.1 of what their rays bring, which is the room's light bounced once more off the walls and so a little less than they hold: the light
        // fades, but not at once.
        List<LightData> lights = [.. sceneOn.Lights];
        sceneOn.Lights.Clear();
        sceneOff.Lights.Clear();
        float soon = Added(on, off, sceneOn, sceneOff, camera, gi, 4, 0, -1);
        Assert.InRange(soon, 0.3f * lit, 0.98f * lit);
        float later = Added(on, off, sceneOn, sceneOff, camera, gi, 400, 0, -1);
        Assert.True(later < 0.03f * lit, $"400 frames after the light went out the bounce light is {later} of {lit}");

        // It comes back. The room had gone nearly dark, so the change is large and the probes take the light of the first bounce at once; the others follow over a few frames.
        sceneOn.Lights.AddRange(lights);
        sceneOff.Lights.AddRange(lights);
        float back = Added(on, off, sceneOn, sceneOff, camera, gi, 3, 0, -1);
        Assert.InRange(back, 0.4f * lit, 1.1f * lit);
        float settled = Added(on, off, sceneOn, sceneOff, camera, gi, 150, 0, -1);
        Assert.InRange(settled / lit, 0.95f, 1.05f);
    }

    [Fact]
    public void ASmallChangeOfALightIsFollowedSlowlyBecauseTheHysteresisKeepsMostOfTheOldValue()
    {
        RequireRayQuery();
        using var on = new Rig(Device);
        using var off = new Rig(Device);
        TestScene model = Room().AddLight(RoomLight());
        using RenderScene sceneOn = Dark(on.Renderer, model);
        using RenderScene sceneOff = Dark(off.Renderer, model);
        Place(sceneOn, Volume(new Vector3(8f, 6f, 8f), hysteresis: 0.97f));
        Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);

        // The room's light settles first (0.97^200 leaves nothing of the first, empty frames).
        float full = Added(on, off, sceneOn, sceneOff, camera, gi, 200, 0, -1);

        // The light is dimmed by a fifth: the picture it is compared with changes at once, and the probes' value by 3 % of the way a frame (a change this small is not large enough for the probes to drop the old value).
        sceneOn.Lights[0] = sceneOn.Lights[0] with { Intensity = 6.4f };
        sceneOff.Lights[0] = sceneOff.Lights[0] with { Intensity = 6.4f };
        float oneFrame = Added(on, off, sceneOn, sceneOff, camera, gi, 1, 0, -1);
        float settled = Added(on, off, sceneOn, sceneOff, camera, gi, 300, 0, -1);
        Assert.InRange(settled / full, 0.7f, 0.9f);
        Assert.True(oneFrame > settled * 1.05f && oneFrame < full * 1.05f, $"one frame after the change: {oneFrame} between the old {full} and the new {settled}");
    }

    [Fact]
    public void TheProbesOfASunlitCourtyardHoldStillFromFrameToFrame()
    {
        // A room whose roof is slats, under a sun of daylight (100 000 lux) that casts shadows, and pillars in it: each ray of a probe that hits a surface in the stripes of sun and shade traces a shadow ray, which sees the sun
        // or does not, so the probes' rays are noisy. The probes keep 0.97 of what they hold each frame, which smooths the noise; a frame of noise once passed the test for a large change (a light switched on, where the old
        // value is dropped), and the texel showed it raw for that frame: the bounce light blinked.
        RequireRayQuery();
        using var rig = new Rig(Device);
        TestScene model = Room(roof: false);
        int white = Matte(model, s_white);
        for (int i = 0; i < 4; i++)
        {
            model.AddBox(new Vector3(i % 2 == 0 ? -1.2f : 1.2f, 2f, i < 2 ? -1.2f : 1.2f), new Vector3(0.5f, 4f, 0.5f), white);
        }

        using RenderScene scene = Dark(rig.Renderer, WithSlattedRoof(model, white));
        scene.SunColor = new Vector3(100_000f);
        scene.SunDirection = Vector3.Normalize(new Vector3(0.5f, 1f, 0.3f));
        scene.SunCastsShadows = true;
        Place(scene, Volume(new Vector3(6f, 4f, 6f), hysteresis: 0.97f));
        Camera camera = LookingAt(new Double3(0, 2, 2.5), new Double3(0, 1, -2));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);
        rig.Render(scene, camera, gi, 200);

        // Every interior texel that holds light, from frame to frame: how often its irradiance moves by more than a fifth.
        Half[] before = ReadIrradiance(rig, 1, out _);
        int jumps = 0;
        int seen = 0;
        for (int frame = 0; frame < 20; frame++)
        {
            rig.Render(scene, camera, gi);
            Half[] after = ReadIrradiance(rig, 1, out _);
            for (int i = 0; i < after.Length; i += 4)
            {
                float old = MathF.Pow((float)before[i + 1], GiMath.IrradianceGamma);
                float now = MathF.Pow((float)after[i + 1], GiMath.IrradianceGamma);
                if (old > 1f)
                {
                    seen++;
                    jumps += MathF.Abs(now - old) > 0.2f * old ? 1 : 0;
                }
            }

            before = after;
        }

        Assert.True(seen > 1000, $"the probes hold light: {seen} texels");
        Assert.True(jumps < seen / 100, $"{jumps} of {seen} texels moved by more than a fifth from one frame to the next");
    }

    /// <summary><paramref name="model"/> with a roof of 0.3 m slats 0.6 m apart over it, along z, at the room's top (y = 4): the sun comes in as stripes.</summary>
    private static TestScene WithSlattedRoof(TestScene model, int material)
    {
        for (float x = -2.85f; x < 3f; x += 0.6f)
        {
            model.AddBox(new Vector3(x, 4.1f, 0f), new Vector3(0.3f, 0.2f, 6.4f), material);
        }

        return model;
    }

    /// <summary>The atlas of a volume's irradiance: the texels of every tile (with its border), row by row, as the half floats of RGBA16F.</summary>
    private static Half[] ReadIrradiance(Rig rig, ulong key, out GiVolumeState state)
    {
        state = rig.Renderer.GiVolume(key)!;
        byte[] bytes = rig.Renderer.Device.ReadImage(state.Irradiance, ImageState.ShaderRead);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes).ToArray();
    }

    /// <summary>The mean over a probe's tile interior of the irradiance (over pi) it holds (the atlas stores it to the power of 1/5), per channel.</summary>
    private static Vector3 ProbeMean(Half[] atlas, GiVolumeState state, int probe)
    {
        uint tile = GiMath.IrradianceTile;
        uint width = state.TilesAcross * tile;
        uint ox = ((uint)probe % state.TilesAcross) * tile;
        uint oy = ((uint)probe / state.TilesAcross) * tile;
        Vector3 sum = Vector3.Zero;
        for (uint y = 1; y <= GiMath.IrradianceInterior; y++)
        {
            for (uint x = 1; x <= GiMath.IrradianceInterior; x++)
            {
                int i = (int)((((oy + y) * width) + ox + x) * 4);
                sum += new Vector3(MathF.Pow((float)atlas[i], GiMath.IrradianceGamma), MathF.Pow((float)atlas[i + 1], GiMath.IrradianceGamma), MathF.Pow((float)atlas[i + 2], GiMath.IrradianceGamma));
            }
        }

        return sum / (GiMath.IrradianceInterior * GiMath.IrradianceInterior);
    }

    // ---- Leaks -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Two closed rooms side by side (x from -6 to -0.1 and from 0.1 to 6, 4 m high, 6 m deep) with a 0.2 m wall between them; the left one has a light, the right one has none, so what the right one's floor
    /// gets from a volume over both rooms is light that went through the wall.
    /// </summary>
    private static TestScene TwoRooms()
    {
        var model = new TestScene();
        int white = Matte(model, s_white);
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(12.8f, 0.2f, 6.4f), white)
            .AddBox(new Vector3(0f, 4.1f, 0f), new Vector3(12.8f, 0.2f, 6.4f), white)
            .AddBox(new Vector3(0f, 2f, -3.1f), new Vector3(12.8f, 4f, 0.2f), white)
            .AddBox(new Vector3(0f, 2f, 3.1f), new Vector3(12.8f, 4f, 0.2f), white)
            .AddBox(new Vector3(-6.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), white)
            .AddBox(new Vector3(6.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), white)
            .AddBox(new Vector3(0f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), white)
            .AddLight(TestScene.Point(new Vector3(-3f, 3f, 0f), Vector3.One, 25f, range: 30f));
        return model;
    }

    [Fact]
    public void TheFloorOfADarkRoomNextToALitOneGetsNoLightThroughTheWallBecauseTheProbesBeyondItAreNotSeen()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using RenderScene scene = Dark(rig.Renderer, TwoRooms());
        // The probes (spacing 1, from x = -7.5 and y = -1.5) lie 0.5 m either side of the middle of the wall: the nearest ones to a floor point just beside the wall are the lit room's. The biases, which move the lookup
        // away from the wall and so away from the lit probes, are all but off, to leave the visibility alone against the leak.
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(15f, 7f, 8f), bias: 0.01f)));
        Camera camera = LookingAt(new Double3(1.5, 1.0, 1.2), new Double3(0.15, 0, 0));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);

        byte[] with = rig.Render(scene, camera, gi, Frames);
        float dark = Luminance(RadianceAt(with, camera, 0.15, 0, 0, radius: 0));

        // The light of the other room's probes, were they not hidden by the wall they are behind.
        rig.Renderer.GiNoVisibility = true;
        byte[] without = rig.Render(scene, camera, gi, 4);
        rig.Renderer.GiNoVisibility = false;
        float leaked = Luminance(RadianceAt(without, camera, 0.15, 0, 0, radius: 0));

        Assert.True(dark < 0.01f, $"the dark room's floor beside the wall: {dark}");
        Assert.True(leaked > 0.03f + (3f * dark), $"without the visibility test the lit room's probes shine through: {leaked} against {dark}");
    }

    // ---- Against the path tracer -----------------------------------------------------------------------------------------------

    /// <summary>The average radiance, per pixel, of the path tracer's picture of a scene after <paramref name="samples"/> samples.</summary>
    private static Vector3[] PathTraced(Rig rig, RenderScene scene, Camera camera, int bounces, int samples)
    {
        RenderSettings settings = Rig.Settings(GiMode.Off, pathTracing: true, samples: samples, bounces: bounces);
        for (int i = 0; i < samples; i++)
        {
            rig.Render(scene, camera, settings);
        }

        Assert.Equal(samples, rig.Renderer.PathTracerSamples);
        return rig.Renderer.ReadPathTracerAverage()!;
    }

    [Fact]
    public void TheLightTheProbesAddToTheRoomIsWhatThePathTracerFindsInTheBouncesAfterTheFirst()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using var tracer1 = new Rig(Device);
        using var tracer = new Rig(Device);
        TestScene model = Room().AddLight(RoomLight());
        using RenderScene scene = Dark(rig.Renderer, model);
        using RenderScene scene1 = Dark(tracer1.Renderer, model);
        using RenderScene sceneN = Dark(tracer.Renderer, model);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f), hysteresis: 0.95f)));
        Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));

        byte[] off = rig.Render(scene, camera, Rig.Settings(GiMode.Off));
        byte[] on = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 150);

        // The path tracer's first bounce is the light the forward pass draws without GI; everything it finds after that is what the probes stand for (they have all the bounces, so the tracer is given as many as it takes).
        Vector3[] direct = PathTraced(tracer1, scene1, camera, bounces: 1, samples: 256);
        Vector3[] all = PathTraced(tracer, sceneN, camera, bounces: 8, samples: 256);

        (double X, double Y, double Z)[] points = [(0, 0, 0), (0, 0, -2), (-2, 0, 0), (2, 0, 0), (0, 0, 2), (0, 1.5, -2.95)];
        var report = new List<string>();
        var failures = new List<string>();
        foreach ((double x, double y, double z) in points)
        {
            (int px, int py) = Project(camera, new Double3(x, y, z));
            float traced = Luminance(all[(py * (int)Width) + px] - direct[(py * (int)Width) + px]);
            float directRaster = Luminance(Radiance(off, px, py));
            float directTraced = Luminance(direct[(py * (int)Width) + px]);
            float added = Luminance(Radiance(on, px, py) - Radiance(off, px, py));
            report.Add($"({x},{y},{z}): probes {added:F3}, path tracer {traced:F3} (direct: raster {directRaster:F3}, tracer {directTraced:F3}), ratio {added / traced:F2}");
            Assert.InRange(directRaster / directTraced, 0.9f, 1.1f);
            if (added / traced is < 0.75f or > 1.25f)
            {
                failures.Add(report[^1]);
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", report));
    }

    // ---- The probes reproduce the sky ----------------------------------------------------------------------------------------

    [Fact]
    public void AMetalFloorInAClosedRoomReflectsNoSkyWithGiAndTheSameFloorUnderTheOpenSkyReflectsAllOfIt()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        static int Metal(TestScene scene) => scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.9f, 0.9f, 0.9f, 1f), MetallicFactor = 1f, RoughnessFactor = 0.4f });

        // A closed room: the probes see its unlit walls and no sky, so the sky's specular light the floor would reflect is hidden from it (giSpecularScale), which a metal floor (no diffuse light) shows alone.
        TestScene closed = Room(openFront: false);
        closed.AddBox(new Vector3(0f, 0.01f, 0f), new Vector3(5.8f, 0.02f, 5.8f), Metal(closed));
        using RenderScene room = rig.Renderer.CreateScene(closed.ToModel());
        room.SunColor = Vector3.Zero;
        room.AmbientSky = new Vector3(0.6f);
        room.AmbientGround = new Vector3(0.6f);
        Place(room, Volume(new Vector3(8f, 6f, 8f)));
        Camera inside = LookingAt(new Double3(0, 2.2, 2.6), new Double3(0, 0, -1));
        byte[] roomOff = rig.Render(room, inside, Rig.Settings(GiMode.Off));
        byte[] roomOn = rig.Render(room, inside, Rig.Settings(GiMode.Ddgi), Frames);
        float lit = Luminance(RadianceAt(roomOff, inside, 0, 0.02, -1));
        float hidden = Luminance(RadianceAt(roomOn, inside, 0, 0.02, -1));
        Assert.True(lit > 0.05f, $"without GI the metal floor reflects the sky: {lit}");
        Assert.True(hidden < 0.1f * lit, $"with GI the closed room's floor reflects no sky: {hidden} against {lit}");

        // The same floor under the open sky: the probes see the sky the environment is, and its reflection is left whole.
        var open = new TestScene();
        open.AddGround(30f, Metal(open));
        using RenderScene outside = rig.Renderer.CreateScene(open.ToModel());
        outside.SunColor = Vector3.Zero;
        outside.AmbientSky = new Vector3(0.6f);
        outside.AmbientGround = new Vector3(0.6f);
        outside.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 1.5f, 0f), Volume(new Vector3(8f, 6f, 8f))));
        Camera above = LookingAt(new Double3(0, 3, 4), new Double3(0, 0, 0));
        float openOff = Luminance(RadianceAt(rig.Render(outside, above, Rig.Settings(GiMode.Off)), above, 0, 0, 0));
        float openOn = Luminance(RadianceAt(rig.Render(outside, above, Rig.Settings(GiMode.Ddgi), Frames), above, 0, 0, 0));
        Assert.True(MathF.Abs(openOn - openOff) < 0.05f * openOff, $"under the open sky the reflection is the same with GI: {openOn} against {openOff}");
    }

    [Fact]
    public void UnderAUniformSkyTheProbesGiveTheGroundTheLightTheEnvironmentDoes()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(30f, Matte(model, new Vector3(0.5f)));
        RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        using RenderScene owned = scene;
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.6f);
        scene.AmbientGround = new Vector3(0.6f);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 1.5f, 0f), Volume(new Vector3(8f, 6f, 8f))));
        Camera camera = LookingAt(new Double3(0, 3, 4), new Double3(0, 0, 0));

        byte[] off = rig.Render(scene, camera, Rig.Settings(GiMode.Off));
        byte[] on = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), Frames);
        Vector3 without = RadianceAt(off, camera, 0, 0, 0);
        Vector3 with = RadianceAt(on, camera, 0, 0, 0);
        Assert.True(rig.Renderer.LastFrameUsedGi);
        Assert.True(Math.Abs(with.Y - without.Y) < 0.03f * without.Y, $"{with} against {without}");
    }

    [Fact]
    public void InsideARoomThatGlowsEvenlyAWhiteFloorIsLitByTheWallsAsTheirEmissionSays()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = Matte(model, new Vector3(0.5f));
        int glow = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, SpecularFactor = 0f, EmissiveFactor = new Vector3(0.4f) });
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(6.4f, 0.2f, 6.4f), white)
            .AddBox(new Vector3(0f, 4.1f, 0f), new Vector3(6.4f, 0.2f, 6.4f), glow)
            .AddBox(new Vector3(0f, 2f, -3.1f), new Vector3(6.4f, 4f, 0.2f), glow)
            .AddBox(new Vector3(0f, 2f, 3.1f), new Vector3(6.4f, 4f, 0.2f), glow)
            .AddBox(new Vector3(-3.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), glow)
            .AddBox(new Vector3(3.1f, 2f, 0f), new Vector3(0.2f, 4f, 6.4f), glow);
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f))));
        Camera camera = LookingAt(new Double3(0, 2.2, 2.5), new Double3(0, 0.3, -2.5));

        byte[] on = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), Frames);
        Vector3 floor = RadianceAt(on, camera, 0, 0, 0);
        Vector3 wall = RadianceAt(on, camera, 0, 2, -2.95);
        Assert.True(Math.Abs(floor.Y - 0.2f) < 0.01f, $"the white floor (albedo 0.5) under walls of 0.4: {floor}");
        Assert.True(Math.Abs(floor.X - floor.Z) < 0.005f, $"the floor stays gray: {floor}");
        Assert.True(Math.Abs(wall.Y - 0.4f) < 0.02f, $"the wall shows its emission: {wall}");
    }

    // ---- The budget ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AVolumeUpdatesEachProbeOnceInAsManyFramesAsTheBudgetNeeds()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(30f, Matte(model, new Vector3(0.5f)));
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.6f);
        scene.AmbientGround = new Vector3(0.6f);
        // 5 by 3 by 5 probes, all above the ground and all under the sky.
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 1.5f, 0f), Volume(new Vector3(4f, 2f, 4f))));
        Camera camera = LookingAt(new Double3(0, 3, 6), new Double3(0, 0, 0));
        const int probes = 75;
        const int budget = 20;

        // A budget of 20 of 75 probes is 4 frames of 19, 19, 19 and 18 probes. A probe that has not been updated holds nothing (the atlas is cleared when it is made): the number that hold light says how many were.
        int[] expected = [19, 38, 57, 75, 75];
        int[] traced = [19, 19, 19, 18, 19];
        for (int frame = 0; frame < expected.Length; frame++)
        {
            rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi, budget: budget));
            GiStats stats = rig.Renderer.GiStats;
            Assert.Equal(probes, stats.Probes);
            Assert.Equal(traced[frame], stats.ProbesTraced);
            Half[] atlas = ReadIrradiance(rig, 1, out GiVolumeState state);
            int lit = Enumerable.Range(0, probes).Count(p => ProbeMean(atlas, state, p).Y > 0.01f);
            Assert.Equal(expected[frame], lit);
        }

        Assert.Equal(1, rig.Renderer.GiStats.Volumes);
        Assert.Equal(128 * 19, rig.Renderer.GiStats.Rays);
    }

    // ---- Settings and devices --------------------------------------------------------------------------------------------------

    [Fact]
    public void ASceneWithoutAVolumeDrawsNoGiPassAndASettingOfOffDoesNotEither()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        TestScene model = Room().AddLight(RoomLight());
        using RenderScene scene = Dark(rig.Renderer, model);
        Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));

        byte[] none = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 2);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI ", StringComparison.Ordinal));
        Assert.DoesNotContain("Build TLAS", rig.Passes);
        Assert.False(rig.Renderer.LastFrameUsedGi);
        Assert.Equal(0, rig.Renderer.GiStats.Volumes);

        // A volume that is switched off is not there either.
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f)) with { Disabled = true }));
        byte[] disabled = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 2);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI ", StringComparison.Ordinal));
        Assert.Equal(none, disabled);

        scene.GiVolumes[0] = new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f)));
        byte[] off = rig.Render(scene, camera, Rig.Settings(GiMode.Off), 2);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI ", StringComparison.Ordinal));
        Assert.Equal(none, off);
        Assert.Null(rig.Renderer.GiVolume(1));

        _ = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 2);
        Assert.Contains("GI trace", rig.Passes);
        Assert.Contains("GI blend irradiance", rig.Passes);
        Assert.Contains("GI blend distance", rig.Passes);
        Assert.Contains("GI borders", rig.Passes);
    }

    private sealed class GiLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains("ay tracing", StringComparison.Ordinal) || entry.Message.Contains("Global illumination", StringComparison.Ordinal))
            {
                lock (Lines)
                {
                    Lines.Add($"{entry.Level}: {entry.Message}");
                }
            }
        }
    }

    [Fact]
    public void ADeviceThatCannotTraceRaysIgnoresGiWithOneLogLineAndDrawsTheFrameExactlyAsWithoutIt()
    {
        var log = new GiLog();
        Log.AddSink(log);
        try
        {
            Assert.True(GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft tests (no ray queries)", AllowRayQuery = false }, out GraphicsDevice? device, out string? error), error);
            using (device)
            {
                Assert.False(device!.SupportsRayQuery);
                using var rig = new Rig(device);
                TestScene model = Room().AddLight(RoomLight());
                using RenderScene scene = Dark(rig.Renderer, model);
                scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(8f, 6f, 8f))));
                Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));

                byte[] with = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 3);
                Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI ", StringComparison.Ordinal));
                Assert.DoesNotContain("Build TLAS", rig.Passes);
                Assert.False(rig.Renderer.LastFrameUsedGi);
                byte[] without = rig.Render(scene, camera, Rig.Settings(GiMode.Off), 3);

                Assert.Equal(without, with);
                Assert.Equal(0, device.AccelerationStructureCount);
                Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("Gi", StringComparison.Ordinal) && line.Contains("setting is ignored", StringComparison.Ordinal));
                Assert.Empty(device.TakeValidationErrors());
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }

    // ---- The limits ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AVolumeOverTheLimitsGetsALargerSpacingWithOneWarningAndAtMostFourVolumesAreActive()
    {
        RequireRayQuery();
        var log = new GiLog();
        Log.AddSink(log);
        try
        {
            using var rig = new Rig(Device);
            TestScene model = Room().AddLight(RoomLight());
            using RenderScene scene = Dark(rig.Renderer, model);
            Camera camera = LookingAt(new Double3(0, 2.2, 2.9), new Double3(0, 0.3, -2.5));

            // 100 by 20 by 100 metres with a probe every half metre would be 201 by 41 by 201.
            scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(100f, 20f, 100f), spacing: 0.5f, rays: 32)));
            for (int i = 0; i < 3; i++)
            {
                rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi, budget: 256));
            }

            GiGrid grid = rig.Renderer.GiVolume(1)!.Grid;
            Assert.True(grid.Grown);
            Assert.True(grid.Spacing > 0.5f);
            Assert.True(grid.CountX <= GiMath.MaxProbesPerAxis && grid.Probes <= GiMath.MaxProbes, $"{grid}");
            Assert.Equal(grid.Probes, rig.Renderer.GiStats.Probes);
            Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("Global illumination", StringComparison.Ordinal) && line.Contains("the spacing is", StringComparison.Ordinal));

            // Six volumes in a row, 4 m apart (x from -8 to 12): the four nearest the camera, at x = 0, are active.
            scene.GiVolumes.Clear();
            for (int i = 0; i < 6; i++)
            {
                scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(i * 4f - 8f, 2f, 0f), Volume(new Vector3(3f, 3f, 3f), spacing: 1.5f, rays: 32)));
            }

            rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi));
            Assert.Equal(4, rig.Renderer.GiStats.Volumes);
            Assert.NotNull(rig.Renderer.GiVolume(3));    // x = 0: the camera is inside it
            Assert.NotNull(rig.Renderer.GiVolume(2));    // x = -4 and 4: 2.5 m from the camera
            Assert.NotNull(rig.Renderer.GiVolume(4));
            Assert.NotNull(rig.Renderer.GiVolume(1));    // x = -8 and 8 are 6.5 m away, and the one found first is kept
            Assert.Null(rig.Renderer.GiVolume(5));
            Assert.Null(rig.Renderer.GiVolume(6));       // x = 12: the farthest
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }
}
