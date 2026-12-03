using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The glTF layers in the forward pass, one extension at a time: a sphere with a material that uses it, rendered by <see cref="SceneRenderer"/> in a white furnace (ambient light only) and under a sun,
/// compared pixel by pixel with the CPU twin, with the material's textures read the way the extension says (the channel and the colour space). A material whose layers are all at their defaults
/// draws exactly what the plain material does.
/// </summary>
public class BsdfLayerForwardTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Size = 256;
    private const float Radius = 1.5f;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private static readonly Vector3 s_sun = Vector3.Normalize(new Vector3(0.5f, 0.6f, 0.7f));

    private static readonly Vector3 s_sunColor = new(2f, 1.9f, 1.8f);

    /// <summary>The probes: pixel coordinates on the sphere with the point they see.</summary>
    private sealed record Probe(int X, int Y, Vector3 N, Vector3 T, Vector3 V);

    private static TextureRef Ref(int texture) => new(texture, 0, Vector2.Zero, Vector2.One, 0f);

    private static TextureData Pixel(string name, byte r, byte g, byte b, byte a, bool srgb = false) =>
        new(name, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, 1, 1, [[r, g, b, a]], false, SamplerData.Default);

    private static float Linear(byte value) => value / 255f;

    private static float SrgbToLinear(byte value)
    {
        float c = value / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    private static (Camera Camera, List<Probe> Probes) Setup()
    {
        var camera = new Camera { Position = new Vector3(0, 0, 24), VerticalFov = 0.2f };
        camera.LookAt(Vector3.Zero);
        var probes = new List<Probe>();
        foreach (Vector2 offset in new[] { new Vector2(0f, 0f), new Vector2(0.55f, 0.1f), new Vector2(-0.4f, 0.5f), new Vector2(0.1f, -0.7f) })
        {
            Vector3 target = new(offset * Radius, 0f);
            Vector3 toTarget = target - (Vector3)camera.Position;
            float tan = MathF.Tan(camera.VerticalFov * 0.5f);
            int x = (int)MathF.Floor(((toTarget.X / (-toTarget.Z * tan)) * 0.5f + 0.5f) * Size);
            int y = (int)MathF.Floor((0.5f - ((toTarget.Y / (-toTarget.Z * tan)) * 0.5f)) * Size);
            Vector3 ray = Ray(camera, x, y);
            Vector3 oc = (Vector3)camera.Position;
            float b = Vector3.Dot(oc, ray);
            float discriminant = (b * b) - (Vector3.Dot(oc, oc) - (Radius * Radius));
            float t = -b - MathF.Sqrt(discriminant);
            Vector3 n = Vector3.Normalize(oc + (ray * t));
            // The test sphere's tangent: along the longitude (see TestScene.AddSphere).
            float phi = MathF.Atan2(n.Z, n.X);
            probes.Add(new Probe(x, y, n, new Vector3(-MathF.Sin(phi), 0f, MathF.Cos(phi)), -ray));
        }

        return (camera, probes);
    }

    private static Vector3 Ray(Camera camera, int x, int y)
    {
        float tan = MathF.Tan(camera.VerticalFov * 0.5f);
        float ndcX = (((x + 0.5f) / Size) * 2f) - 1f;
        float ndcY = 1f - (((y + 0.5f) / Size) * 2f);
        Vector3 up = Vector3.Cross(camera.Right, camera.Forward);
        return Vector3.Normalize(camera.Forward + (camera.Right * (ndcX * tan)) + (up * (ndcY * tan)));
    }

    private static ModelData Model(MaterialData material, TextureData[] textures)
    {
        var scene = new TestScene();
        foreach (TextureData texture in textures)
        {
            scene.AddTexture(texture);
        }

        int index = scene.AddMaterial(material);
        scene.AddSphere(Vector3.Zero, Radius, index, rings: 64, segments: 128);
        return scene.ToModel();
    }

    private byte[] Render(ModelData model, Vector3 ambient, Vector3 sunColor, Camera camera, Vector3? sunDirection = null)
    {
        RenderSettings settings = Legacy.Settings();
        settings.Exposure = 0.5f;
        using var renderer = new SceneRenderer(Device, cacheDirectory: s_shaderCache);
        using var loop = Device.CreateFrameLoop();
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment), "layer target");
        using RenderScene scene = renderer.CreateScene(model);
        scene.SunColor = sunColor;
        scene.SunDirection = sunDirection ?? s_sun;
        scene.AmbientSky = ambient;
        scene.AmbientGround = ambient;
        Frame frame = loop.BeginFrame()!;
        renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), settings);
        loop.EndFrame(frame);
        loop.WaitIdle();
        return Device.ReadImage(target, ImageState.TransferSource);
    }

    private static Vector3 Display(Vector3 hdr)
    {
        Vector3 c = ToneTwins.Neutral(Vector3.Max(hdr * 0.5f, Vector3.Zero));
        static float Srgb(float v) => (v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f) * 255f;
        return new Vector3(Srgb(c.X), Srgb(c.Y), Srgb(c.Z));
    }

    private static Vector3 At(byte[] rgba, Probe probe) => new(rgba[((probe.Y * Size) + probe.X) * 4], rgba[(((probe.Y * Size) + probe.X) * 4) + 1], rgba[(((probe.Y * Size) + probe.X) * 4) + 2]);

    /// <summary>What the twin says the probe shows: the ambient light (uniform, so the same everywhere) and the sun.</summary>
    private static Vector3 Expected(BsdfSurface surface, Probe probe, Vector3 nc, Vector3 ambient, Vector3 sunColor, Vector3? sunDirection = null, Vector3 emissive = default)
    {
        Vector3 sun = sunDirection ?? s_sun;
        Vector3 n = probe.N;
        float nov = MathF.Max(Vector3.Dot(n, probe.V), 1e-4f);
        float novc = MathF.Max(Vector3.Dot(nc, probe.V), 1e-4f);
        BsdfEnergy energy = BsdfMath.Energy(surface, BsdfLayerTests.Lookups(surface, nov, novc), true);
        Vector3 hdr = BsdfMath.Ambient(surface, energy, ambient, ambient, ambient, 1f, BsdfMath.SpecularOcclusion(nov, 1f, surface.Alpha), BsdfMath.SpecularOcclusion(novc, 1f, surface.ClearcoatAlpha));
        hdr += emissive * (1f - energy.CoatAlbedo);
        if (sunColor != Vector3.Zero && (Vector3.Dot(n, sun) > 0f || Vector3.Dot(nc, sun) > 0f))
        {
            float nol = Vector3.Dot(n, sun);
            float sheenEL = surface.SheenMax > 0f ? BsdfMath.LookupSheen(BsdfSheenTable.Value, DfgLut.Size, MathF.Max(nol, 0f), surface.ClampedSheenRoughness) : 0f;
            BsdfAngles angles = BsdfMath.Angles(surface, n, nc, probe.V, sun) with { SheenAlbedoL = sheenEL };
            hdr += BsdfMath.Evaluate(surface, energy, angles).Lit(nol, Vector3.Dot(nc, sun)) * sunColor;
        }

        return Display(hdr);
    }

    private static class BsdfSheenTable
    {
        public static readonly float[] Value = BsdfMath.BuildSheenTable(DfgLut.Size, DfgLut.SampleCount);
    }

    private static void AssertPixel(Vector3 expected, Vector3 actual, string at)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= 3.5f && MathF.Abs(expected.Y - actual.Y) <= 3.5f && MathF.Abs(expected.Z - actual.Z) <= 3.5f,
            $"{at}: expected about {expected}, got {actual}");
    }

    /// <summary>Renders the material in a furnace and under the sun and checks every probe against the surface <paramref name="surface"/> builds for it.</summary>
    private void Check(string name, MaterialData material, TextureData[] textures, Func<Probe, (BsdfSurface Surface, Vector3 CoatNormal)> surface, float minimumDifferenceFromPlain = 0f, Vector3 emissive = default)
    {
        (Camera camera, List<Probe> probes) = Setup();
        ModelData model = Model(material, textures);
        foreach ((string light, Vector3 ambient, Vector3 sun) in new[] { ("a white furnace", Vector3.One, Vector3.Zero), ("a sun", new Vector3(0.15f), s_sunColor) })
        {
            byte[] image = Render(model, ambient, sun, camera);
            double difference = 0;
            foreach (Probe probe in probes)
            {
                (BsdfSurface s, Vector3 nc) = surface(probe);
                Vector3 expected = Expected(s, probe, nc, ambient, sun, emissive: emissive);
                AssertPixel(expected, At(image, probe), $"{name} in {light}, pixel {probe.X},{probe.Y} (NoV {Vector3.Dot(probe.N, probe.V):F2}, NoL {Vector3.Dot(probe.N, s_sun):F2})");
                if (minimumDifferenceFromPlain > 0f)
                {
                    var color = new Vector3(material.BaseColorFactor.X, material.BaseColorFactor.Y, material.BaseColorFactor.Z);
                    difference += (Expected(BsdfMath.MakeSurface(color, material.MetallicFactor, material.RoughnessFactor), probe, probe.N, ambient, sun) - expected).Length();
                }
            }

            // The layer is visible: the picture is not the plain material's.
            Assert.True(difference >= minimumDifferenceFromPlain, $"{name} in {light} differs from the plain material by {difference}");
        }
    }

    [Fact]
    public void AClearcoatLayerMatchesTheTwin()
    {
        var color = new Vector4(0.7f, 0.15f, 0.1f, 1f);
        var material = new MaterialData { BaseColorFactor = color, MetallicFactor = 0f, RoughnessFactor = 0.6f, ClearcoatFactor = 1f, ClearcoatRoughnessFactor = 0.35f };
        Check("a clearcoat", material, [], p => (BsdfMath.MakeSurface(new Vector3(0.7f, 0.15f, 0.1f), 0f, 0.6f) with { Clearcoat = 1f, ClearcoatRoughness = 0.35f }, p.N), 0.5f);
    }

    [Fact]
    public void AClearcoatsTexturesAreReadFromTheirChannelsAndItsNormalMapIsItsOwn()
    {
        // Weight in red (128), roughness in green (64): the factors multiply them. The coat's normal map tips its normal; the base layer has no normal map.
        TextureData[] textures = [Pixel("coat", 128, 200, 10, 255), Pixel("coat roughness", 10, 128, 10, 255), Pixel("coat normal", 192, 128, 224, 255)];
        var material = new MaterialData
        {
            BaseColorFactor = new Vector4(0.2f, 0.4f, 0.8f, 1f),
            MetallicFactor = 0f,
            RoughnessFactor = 0.5f,
            ClearcoatFactor = 1f,
            ClearcoatTexture = Ref(0),
            ClearcoatRoughnessFactor = 0.9f,
            ClearcoatRoughnessTexture = Ref(1),
            ClearcoatNormalTexture = Ref(2),
            ClearcoatNormalScale = 1f,
        };
        float weight = Linear(128);
        float roughness = 0.9f * Linear(128);
        Vector3 tangentNormal = new(((192 / 255f) * 2f) - 1f, ((128 / 255f) * 2f) - 1f, ((224 / 255f) * 2f) - 1f);
        Check("a textured clearcoat", material, textures, p =>
        {
            Vector3 bitangent = Vector3.Cross(p.N, p.T);
            Vector3 nc = Vector3.Normalize((p.T * tangentNormal.X) + (bitangent * tangentNormal.Y) + (p.N * tangentNormal.Z));
            return (BsdfMath.MakeSurface(new Vector3(0.2f, 0.4f, 0.8f), 0f, 0.5f) with { Clearcoat = weight, ClearcoatRoughness = roughness }, nc);
        }, 0.2f);
    }

    [Fact]
    public void ASheenLayerMatchesTheTwinWithItsColorTextureInSrgbAndItsRoughnessInAlpha()
    {
        var plain = new MaterialData { BaseColorFactor = new Vector4(0.3f, 0.1f, 0.5f, 1f), MetallicFactor = 0f, RoughnessFactor = 0.7f, SheenColorFactor = new Vector3(0.9f, 0.6f, 0.3f), SheenRoughnessFactor = 0.45f };
        Check("a sheen", plain, [], p => (BsdfMath.MakeSurface(new Vector3(0.3f, 0.1f, 0.5f), 0f, 0.7f) with { SheenColor = new Vector3(0.9f, 0.6f, 0.3f), SheenRoughness = 0.45f }, p.N), 0.3f);

        TextureData[] textures = [Pixel("sheen color", 200, 120, 60, 255, srgb: true), Pixel("sheen roughness", 255, 255, 255, 160)];
        var textured = new MaterialData
        {
            BaseColorFactor = new Vector4(0.3f, 0.1f, 0.5f, 1f),
            MetallicFactor = 0f,
            RoughnessFactor = 0.7f,
            SheenColorFactor = Vector3.One,
            SheenColorTexture = Ref(0),
            SheenRoughnessFactor = 1f,
            SheenRoughnessTexture = Ref(1),
        };
        var color = new Vector3(SrgbToLinear(200), SrgbToLinear(120), SrgbToLinear(60));
        Check("a textured sheen", textured, textures, p => (BsdfMath.MakeSurface(new Vector3(0.3f, 0.1f, 0.5f), 0f, 0.7f) with { SheenColor = color, SheenRoughness = Linear(160) }, p.N), 0.2f);
    }

    [Fact]
    public void ASpecularColorAndWeightAndAnIorMatchTheTwin()
    {
        var baseColor = new Vector3(0.6f, 0.6f, 0.2f);
        var material = new MaterialData
        {
            BaseColorFactor = new Vector4(baseColor, 1f), MetallicFactor = 0f, RoughnessFactor = 0.3f,
            SpecularFactor = 0.5f, SpecularColorFactor = new Vector3(1f, 0.5f, 0.25f), Ior = 2f,
        };
        Check("a specular color, weight and ior", material, [], p => (BsdfMath.MakeSurface(baseColor, 0f, 0.3f, 2f, new Vector3(1f, 0.5f, 0.25f), 0.5f), p.N), 0.3f);

        // The textures: the weight in alpha, the color in sRGB.
        TextureData[] textures = [Pixel("specular", 0, 0, 0, 100), Pixel("specular color", 255, 128, 64, 255, srgb: true)];
        var textured = new MaterialData
        {
            BaseColorFactor = new Vector4(baseColor, 1f), MetallicFactor = 0.3f, RoughnessFactor = 0.3f,
            SpecularFactor = 1f, SpecularTexture = Ref(0), SpecularColorFactor = new Vector3(2f, 2f, 2f), SpecularColorTexture = Ref(1),
        };
        Vector3 color = new Vector3(SrgbToLinear(255), SrgbToLinear(128), SrgbToLinear(64)) * 2f;
        Check("a textured specular", textured, textures, p => (BsdfMath.MakeSurface(baseColor, 0.3f, 0.3f, 1.5f, color, Linear(100)), p.N), 0.2f);
    }

    [Fact]
    public void AnIorAloneMovesTheDielectricsReflectance()
    {
        var baseColor = new Vector3(0.5f, 0.5f, 0.5f);
        foreach (float ior in new[] { 1f, 1.33f, 2.4f })
        {
            var material = new MaterialData { BaseColorFactor = new Vector4(baseColor, 1f), MetallicFactor = 0f, RoughnessFactor = 0.25f, Ior = ior };
            Check($"an ior of {ior}", material, [], p => (BsdfMath.MakeSurface(baseColor, 0f, 0.25f, ior, Vector3.One, 1f), p.N), ior == 1.33f ? 0f : 0.2f);
        }
    }

    [Fact]
    public void AnisotropyMatchesTheTwinWithItsRotationAndItsTexture()
    {
        var gold = new Vector3(1f, 0.77f, 0.34f);
        var material = new MaterialData { BaseColorFactor = new Vector4(gold, 1f), MetallicFactor = 1f, RoughnessFactor = 0.45f, AnisotropyStrength = 0.8f, AnisotropyRotation = 0.7f };
        (BsdfSurface, Vector3) Aniso(Probe p, float strength, float rotation)
        {
            Vector3 bitangent = Vector3.Cross(p.N, p.T);
            Vector3 t = Vector3.Normalize((p.T * MathF.Cos(rotation)) + (bitangent * MathF.Sin(rotation)));
            return (BsdfMath.MakeSurface(gold, 1f, 0.45f) with { Anisotropy = strength, Tangent = t, Bitangent = Vector3.Cross(p.N, t) }, p.N);
        }

        Check("an anisotropic metal", material, [], p => Aniso(p, 0.8f, 0.7f), 0.3f);

        // A texture: direction in red and green (rotated by the rotation), strength in blue.
        TextureData[] textures = [Pixel("anisotropy", 40, 200, 192, 255)];
        var textured = new MaterialData { BaseColorFactor = new Vector4(gold, 1f), MetallicFactor = 1f, RoughnessFactor = 0.45f, AnisotropyStrength = 1f, AnisotropyRotation = 0.3f, AnisotropyTexture = Ref(0) };
        var direction = Vector2.Normalize(new Vector2(((40 / 255f) * 2f) - 1f, ((200 / 255f) * 2f) - 1f));
        float angle = MathF.Atan2(direction.Y, direction.X) + 0.3f;
        Check("an anisotropy texture", textured, textures, p => Aniso(p, Linear(192), angle), 0.2f);
    }

    [Fact]
    public void AMaterialWithEveryLayerAtItsDefaultDrawsExactlyThePlainMaterial()
    {
        (Camera camera, _) = Setup();
        var plain = new MaterialData { BaseColorFactor = new Vector4(0.6f, 0.3f, 0.2f, 1f), MetallicFactor = 0.2f, RoughnessFactor = 0.4f };
        var explicitDefaults = new MaterialData
        {
            BaseColorFactor = new Vector4(0.6f, 0.3f, 0.2f, 1f), MetallicFactor = 0.2f, RoughnessFactor = 0.4f,
            ClearcoatFactor = 0f, ClearcoatRoughnessFactor = 0.7f, SheenColorFactor = Vector3.Zero, SheenRoughnessFactor = 0.5f,
            SpecularFactor = 1f, SpecularColorFactor = Vector3.One, Ior = 1.5f, AnisotropyStrength = 0f, AnisotropyRotation = 1f,
        };
        foreach ((Vector3 ambient, Vector3 sun) in new[] { (Vector3.One, Vector3.Zero), (new Vector3(0.15f), s_sunColor) })
        {
            Assert.Equal(Render(Model(plain, []), ambient, sun, camera), Render(Model(explicitDefaults, []), ambient, sun, camera));
        }
    }

    /// <summary>A small wall facing the camera whose first texture coordinates are all in the left half of a two-texel texture and whose second ones are in the right half (white and opaque on the left, black and transparent on the right).</summary>
    private static ModelData TwoSetsWall(MaterialData material)
    {
        var scene = new TestScene();
        scene.AddTexture(new TextureData("halves", PixelFormat.R8G8B8A8Unorm, 2, 1, [[255, 255, 255, 255, 0, 0, 0, 0]], false, SamplerData.Default));
        int index = scene.AddMaterial(material);
        scene.AddWall(Vector3.Zero, 0.5f, 0.5f, index);
        ModelData model = scene.ToModel();
        Vertex[] vertices = model.Meshes[0].Vertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i].Uv0 = new Vector2(0.25f, 0.5f);
            vertices[i].Uv1 = new Vector2(0.75f, 0.5f);
        }

        return model;
    }

    private static Camera FacingCamera()
    {
        var camera = new Camera { Position = new Vector3(0, 0, 5), VerticalFov = 0.8f };
        camera.LookAt(Vector3.Zero);
        return camera;
    }

    [Fact]
    public void AnOcclusionMapAndABaseColorMapReadTheSecondSetOfTextureCoordinatesWhenTheirTexCoordIsOne()
    {
        Camera camera = FacingCamera();
        var center = new Probe(Size / 2, Size / 2, Vector3.UnitZ, Vector3.UnitX, Vector3.UnitZ);
        var corner = new Probe(2, 2, Vector3.UnitZ, Vector3.UnitX, Vector3.UnitZ);
        TextureRef Ref(int texCoord) => new(0, texCoord, Vector2.Zero, Vector2.One, 0f);

        // The ambient occlusion: the red of the texture, white on the left, black on the right.
        foreach ((int texCoord, bool bright) in new[] { (0, true), (1, false) })
        {
            var material = new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, OcclusionTexture = Ref(texCoord) };
            byte[] image = Render(TwoSetsWall(material), Vector3.One, Vector3.Zero, camera);
            Vector3 pixel = At(image, center);
            Assert.True(bright ? pixel.X > 120f : pixel.X < 5f, $"occlusion map on TEXCOORD_{texCoord}: the wall is {pixel}");
        }

        // The alpha of an alpha-masked base color goes through the depth prepass and the forward pass: opaque on the left, a hole on the right.
        Vector3 background = Vector3.Zero;
        foreach ((int texCoord, bool wall) in new[] { (0, true), (1, false) })
        {
            var material = new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, BaseColorTexture = Ref(texCoord), AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f };
            byte[] image = Render(TwoSetsWall(material), Vector3.One, Vector3.Zero, camera);
            background = At(image, corner);
            Vector3 pixel = At(image, center);
            Assert.Equal(wall, (pixel - background).Length() > 30f);
        }
    }

    // ---- Back faces, emission under a coat, degenerate tangents ---------------------------------------------------------------------------

    private static readonly Vector3 s_backSun = Vector3.Normalize(new Vector3(0.5f, 0.4f, -0.77f));

    /// <summary>A double-sided wall (facing +Z, tangent +X, bitangent +Y) seen from behind, and the points on it that some pixels see.</summary>
    private static (Camera Camera, List<Probe> Probes) BackOfAWall(Vector3 normal)
    {
        var camera = new Camera { Position = new Vector3(0, 0, -5), VerticalFov = 0.8f };
        camera.LookAt(Vector3.Zero);
        var probes = new List<Probe>();
        foreach ((int x, int y) in new[] { (128, 128), (60, 90), (200, 70), (90, 190) })
        {
            Vector3 ray = Ray(camera, x, y);
            probes.Add(new Probe(x, y, normal, Vector3.UnitX, -ray));
        }

        return (camera, probes);
    }

    private static ModelData DoubleSidedWall(MaterialData material, TextureData[] textures)
    {
        var scene = new TestScene();
        foreach (TextureData texture in textures)
        {
            scene.AddTexture(texture);
        }

        scene.AddWall(Vector3.Zero, 3f, 3f, scene.AddMaterial(material));
        return scene.ToModel();
    }

    [Fact]
    public void ABackFaceKeepsTheAnisotropyAndTheNormalMapsDirections()
    {
        // Seen from behind the whole frame is turned over (normal, tangent and bitangent negated), so a brush at 40 degrees from the tangent is still at 40 degrees, and the maps are not mirrored.
        var gold = new Vector3(1f, 0.77f, 0.34f);
        var aniso = new MaterialData { BaseColorFactor = new Vector4(gold, 1f), MetallicFactor = 1f, RoughnessFactor = 0.45f, AnisotropyStrength = 0.8f, AnisotropyRotation = 0.7f, DoubleSided = true };
        (Camera camera, List<Probe> probes) = BackOfAWall(-Vector3.UnitZ);
        byte[] image = Render(DoubleSidedWall(aniso, []), new Vector3(0.1f), s_sunColor, camera, s_backSun);
        var line = Vector3.Normalize(new Vector3(MathF.Cos(0.7f), MathF.Sin(0.7f), 0f));        // the brush's direction in the wall's plane, the same line from both sides
        var mirrored = Vector3.Normalize(new Vector3(MathF.Cos(0.7f), -MathF.Sin(0.7f), 0f));
        double difference = 0;
        foreach (Probe probe in probes)
        {
            BsdfSurface Surface(Vector3 t) => BsdfMath.MakeSurface(gold, 1f, 0.45f) with { Anisotropy = 0.8f, Tangent = t, Bitangent = Vector3.Cross(probe.N, t) };
            AssertPixel(Expected(Surface(line), probe, probe.N, new Vector3(0.1f), s_sunColor, s_backSun), At(image, probe), $"the back of an anisotropic wall, pixel {probe.X},{probe.Y}");
            difference += (Expected(Surface(mirrored), probe, probe.N, new Vector3(0.1f), s_sunColor, s_backSun) - Expected(Surface(line), probe, probe.N, new Vector3(0.1f), s_sunColor, s_backSun)).Length();
        }

        Assert.True(difference > 20.0, $"the mirrored brush would look different: {difference}");

        // A normal map and a clearcoat's own normal map, each a constant tilted normal: from behind the shading normals are the negatives of the front's.
        TextureData[] textures = [Pixel("normal", 192, 128, 224, 255), Pixel("coat normal", 100, 170, 230, 255)];
        var mapped = new MaterialData
        {
            BaseColorFactor = new Vector4(0.6f, 0.3f, 0.2f, 1f), MetallicFactor = 0f, RoughnessFactor = 0.4f, DoubleSided = true,
            NormalTexture = Ref(0), ClearcoatFactor = 1f, ClearcoatRoughnessFactor = 0.3f, ClearcoatNormalTexture = Ref(1),
        };
        Vector3 Tilted(byte r, byte g, byte b) => Vector3.Normalize(new Vector3(((r / 255f) * 2f) - 1f, ((g / 255f) * 2f) - 1f, ((b / 255f) * 2f) - 1f));      // the frame is (X, Y, Z) at the front
        Vector3 baseNormal = -Tilted(192, 128, 224);
        Vector3 coatNormal = -Tilted(100, 170, 230);
        (camera, probes) = BackOfAWall(baseNormal);
        image = Render(DoubleSidedWall(mapped, textures), new Vector3(0.1f), s_sunColor, camera, s_backSun);
        BsdfSurface surface = BsdfMath.MakeSurface(new Vector3(0.6f, 0.3f, 0.2f), 0f, 0.4f) with { Clearcoat = 1f, ClearcoatRoughness = 0.3f };
        foreach (Probe probe in probes)
        {
            AssertPixel(Expected(surface, probe, coatNormal, new Vector3(0.1f), s_sunColor, s_backSun), At(image, probe), $"the back of a normal-mapped wall, pixel {probe.X},{probe.Y}");
        }
    }

    [Fact]
    public void EmissionUnderAClearcoatIsDimmedByIt()
    {
        var material = new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), MetallicFactor = 0f, RoughnessFactor = 0.5f, EmissiveFactor = new Vector3(1.5f, 1f, 0.5f), ClearcoatFactor = 1f, ClearcoatRoughnessFactor = 0.3f };
        BsdfSurface Surface(Probe p) => BsdfMath.MakeSurface(Vector3.Zero, 0f, 0.5f) with { Clearcoat = 1f, ClearcoatRoughness = 0.3f };
        Check("an emissive material under a clearcoat", material, [], p => (Surface(p), p.N), emissive: material.EmissiveFactor);

        // The dimming is there: at the edge of the sphere (a grazing view) the coat reflects a good part of what arrives and the emission loses it.
        (Camera camera, List<Probe> probes) = Setup();
        Probe edge = probes[1];
        BsdfSurface surface = Surface(edge);
        Vector3 dimmed = Expected(surface, edge, edge.N, Vector3.Zero, Vector3.Zero, emissive: material.EmissiveFactor);
        Vector3 bare = Expected(surface with { Clearcoat = 0f }, edge, edge.N, Vector3.Zero, Vector3.Zero, emissive: material.EmissiveFactor);
        Assert.True(bare.X > dimmed.X + 2f, $"the coat dims the emission: {bare} against {dimmed}");
    }

    [Fact]
    public void AMeshWithoutTangentsStillGetsAnAnisotropicLobeAndNothingIsNaN()
    {
        var gold = new Vector3(1f, 0.77f, 0.34f);
        var material = new MaterialData { BaseColorFactor = new Vector4(gold, 1f), MetallicFactor = 1f, RoughnessFactor = 0.5f, AnisotropyStrength = 0.7f };
        (Camera camera, List<Probe> probes) = Setup();
        ModelData model = Model(material, []);
        foreach (Vertex[] vertices in model.Meshes.Select(m => m.Vertices))
        {
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i].Tangent = Vector4.Zero;       // a tangent that is not there: normalizing it would be NaN
            }
        }

        byte[] image = Render(model, Vector3.One, s_sunColor, camera);
        foreach (Probe probe in probes)
        {
            Vector3 pixel = At(image, probe);
            Assert.True(pixel.X > 60f && pixel.Y > 40f, $"pixel {probe.X},{probe.Y} is {pixel}: gold in a white furnace is bright, a NaN is black");
        }
    }
}
