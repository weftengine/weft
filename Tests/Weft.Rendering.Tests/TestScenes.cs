using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Models built in code, so rendering tests need no files.</summary>
internal sealed class TestScene
{
    private readonly List<MeshData> _meshes = [];
    private readonly List<MeshInstance> _instances = [];
    private readonly List<MaterialData> _materials = [];
    private readonly List<LightData> _lights = [];
    private readonly List<TextureData> _textures = [];

    public int AddMaterial(MaterialData material)
    {
        _materials.Add(material);
        return _materials.Count - 1;
    }

    /// <summary>Adds a texture the materials can refer to by its index (the first is 0).</summary>
    public int AddTexture(TextureData texture)
    {
        _textures.Add(texture);
        return _textures.Count - 1;
    }

    public TestScene AddBox(Vector3 center, Vector3 size, int material)
    {
        MeshData mesh = Box(size, material);
        _meshes.Add(mesh);
        _instances.Add(new MeshInstance(_meshes.Count - 1, Matrix4x4.CreateTranslation(center)));
        return this;
    }

    /// <summary>A sphere (a latitude-longitude mesh with smooth normals) around <paramref name="center"/>.</summary>
    public TestScene AddSphere(Vector3 center, float radius, int material, int rings = 24, int segments = 48)
    {
        var vertices = new List<Vertex>();
        var indices = new List<uint>();
        for (int ring = 0; ring <= rings; ring++)
        {
            float theta = MathF.PI * ring / rings;
            for (int segment = 0; segment <= segments; segment++)
            {
                float phi = 2f * MathF.PI * segment / segments;
                var normal = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                vertices.Add(new Vertex
                {
                    Position = normal * radius,
                    Normal = normal,
                    Tangent = new Vector4(-MathF.Sin(phi), 0, MathF.Cos(phi), 1),
                    Uv0 = new Vector2(segment / (float)segments, ring / (float)rings),
                });
            }
        }

        for (int ring = 0; ring < rings; ring++)
        {
            for (int segment = 0; segment < segments; segment++)
            {
                uint a = (uint)((ring * (segments + 1)) + segment);
                uint b = a + (uint)segments + 1;
                // Counter-clockwise seen from outside.
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }

        _meshes.Add(new MeshData("sphere", [.. vertices], [.. indices], material, new Vector3(-radius), new Vector3(radius)));
        _instances.Add(new MeshInstance(_meshes.Count - 1, Matrix4x4.CreateTranslation(center)));
        return this;
    }

    /// <summary>A horizontal square on y = 0, facing up.</summary>
    public TestScene AddGround(float half, int material)
    {
        Vertex[] vertices =
        [
            Vertex(new Vector3(-half, 0, half), Vector3.UnitY, new Vector2(0, 0)),
            Vertex(new Vector3(half, 0, half), Vector3.UnitY, new Vector2(1, 0)),
            Vertex(new Vector3(half, 0, -half), Vector3.UnitY, new Vector2(1, 1)),
            Vertex(new Vector3(-half, 0, -half), Vector3.UnitY, new Vector2(0, 1)),
        ];
        _meshes.Add(new MeshData("ground", vertices, [0, 1, 2, 0, 2, 3], material, new Vector3(-half, 0, -half), new Vector3(half, 0, half)));
        _instances.Add(new MeshInstance(_meshes.Count - 1, Matrix4x4.Identity));
        return this;
    }

    /// <summary>A vertical square facing +Z, centered at <paramref name="center"/>.</summary>
    public TestScene AddWall(Vector3 center, float halfWidth, float halfHeight, int material)
    {
        Vertex[] vertices =
        [
            Vertex(new Vector3(-halfWidth, -halfHeight, 0), Vector3.UnitZ, new Vector2(0, 1)),
            Vertex(new Vector3(halfWidth, -halfHeight, 0), Vector3.UnitZ, new Vector2(1, 1)),
            Vertex(new Vector3(halfWidth, halfHeight, 0), Vector3.UnitZ, new Vector2(1, 0)),
            Vertex(new Vector3(-halfWidth, halfHeight, 0), Vector3.UnitZ, new Vector2(0, 0)),
        ];
        _meshes.Add(new MeshData("wall", vertices, [0, 1, 2, 0, 2, 3], material, new Vector3(-halfWidth, -halfHeight, 0), new Vector3(halfWidth, halfHeight, 0)));
        _instances.Add(new MeshInstance(_meshes.Count - 1, Matrix4x4.CreateTranslation(center)));
        return this;
    }

    /// <summary>A mesh of the caller's, placed by <paramref name="world"/>.</summary>
    public TestScene AddMesh(MeshData mesh, Matrix4x4 world)
    {
        _meshes.Add(mesh);
        _instances.Add(new MeshInstance(_meshes.Count - 1, world));
        return this;
    }

    /// <summary>The mesh with <paramref name="world"/> worked into its vertices, its triangles turned over when the matrix mirrors: what an instance of the mesh placed by it has to look like.</summary>
    public static MeshData Baked(MeshData mesh, Matrix4x4 world)
    {
        bool mirrors = world.GetDeterminant() < 0f;
        Assert.True(Matrix4x4.Invert(world, out Matrix4x4 inverse));
        Matrix4x4 normals = Matrix4x4.Transpose(inverse);
        Vertex[] vertices = [.. mesh.Vertices];
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (ref Vertex v in vertices.AsSpan())
        {
            v.Position = Vector3.Transform(v.Position, world);
            v.Normal = Vector3.Normalize(Vector3.TransformNormal(v.Normal, normals));
            v.Tangent = new Vector4(Vector3.Normalize(Vector3.TransformNormal(v.Tangent.AsVector3(), world)), mirrors ? -v.Tangent.W : v.Tangent.W);
            min = Vector3.Min(min, v.Position);
            max = Vector3.Max(max, v.Position);
        }

        uint[] indices = [.. mesh.Indices];
        for (int i = 0; mirrors && i < indices.Length; i += 3)
        {
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        }

        return new MeshData(mesh.Name, vertices, indices, mesh.MaterialIndex, min, max);
    }

    public TestScene AddLight(LightData light)
    {
        _lights.Add(light);
        return this;
    }

    public ModelData ToModel() => new()
    {
        Name = "test",
        Meshes = _meshes,
        Instances = _instances,
        Materials = _materials.Count > 0 ? _materials : [new MaterialData()],
        Textures = _textures,
        Lights = _lights,
        BoundsMin = new Vector3(-10, 0, -10),
        BoundsMax = new Vector3(10, 5, 10),
    };

    public static LightData Point(Vector3 position, Vector3 color, float intensity, float range = 0f) =>
        new("point", LightKind.Point, color, intensity, range, 0f, 0f, position, -Vector3.UnitY);

    public static LightData Spot(Vector3 position, Vector3 direction, Vector3 color, float intensity, float inner, float outer) =>
        new("spot", LightKind.Spot, color, intensity, 0f, inner, outer, position, Vector3.Normalize(direction));

    public static LightData Sun(Vector3 shinesAlong, Vector3 color, float illuminance) =>
        new("sun", LightKind.Directional, color, illuminance, 0f, 0f, 0f, Vector3.Zero, Vector3.Normalize(shinesAlong));

    private static Vertex Vertex(Vector3 position, Vector3 normal, Vector2 uv) => new() { Position = position, Normal = normal, Tangent = new Vector4(1, 0, 0, 1), Uv0 = uv };

    private static MeshData Box(Vector3 size, int material)
    {
        Vector3 h = size * 0.5f;
        var vertices = new List<Vertex>();
        var indices = new List<uint>();
        void Face(Vector3 normal, Vector3 right, Vector3 up)
        {
            uint first = (uint)vertices.Count;
            // The face is `half extent along the normal` out from the center, and spans the half extents along right and up.
            Vector3 center = normal * Vector3.Dot(Vector3.Abs(normal), h);
            Vector3 r = right * Vector3.Dot(Vector3.Abs(right), h);
            Vector3 u = up * Vector3.Dot(Vector3.Abs(up), h);
            vertices.Add(Vertex(center - r - u, normal, new Vector2(0, 1)));
            vertices.Add(Vertex(center + r - u, normal, new Vector2(1, 1)));
            vertices.Add(Vertex(center + r + u, normal, new Vector2(1, 0)));
            vertices.Add(Vertex(center - r + u, normal, new Vector2(0, 0)));
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }

        Face(Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY);
        Face(-Vector3.UnitZ, -Vector3.UnitX, Vector3.UnitY);
        Face(Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitY);
        Face(-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY);
        Face(Vector3.UnitY, Vector3.UnitX, -Vector3.UnitZ);
        Face(-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ);
        return new MeshData("box", [.. vertices], [.. indices], material, -h, h);
    }
}

/// <summary>
/// The settings that leave the renderer's image as it was before physical exposure and GT7: the Khronos PBR Neutral tone mapper and an exposure of exactly 1, so the existing tests' scenes (a sun of
/// "3 lux", a point light of 80 "candela") keep the values they were written for. Tests of the new behavior set their own.
/// </summary>
internal static class Legacy
{
    /// <summary>The EV100 at which <see cref="ExposureMath.Scale"/> is 1.</summary>
    public static readonly float Ev100 = -MathF.Log2(ExposureMath.SaturationFactor);

    public static RenderSettings Settings() => new() { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = Ev100 };
}

/// <summary>The scene of the golden image: a ground, four boxes, a glass pane, an emissive block, a sun, three point lights and a spot.</summary>
internal static class GoldenScene
{
    public static ModelData Build()
    {
        var scene = new TestScene();
        int ground = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.45f, 0.5f, 0.42f, 1), RoughnessFactor = 0.9f, MetallicFactor = 0 });
        int red = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.12f, 0.1f, 1), RoughnessFactor = 0.45f, MetallicFactor = 0 });
        int metal = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.95f, 0.8f, 0.45f, 1), RoughnessFactor = 0.25f, MetallicFactor = 1 });
        int blue = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.1f, 0.25f, 0.8f, 1), RoughnessFactor = 0.15f, MetallicFactor = 0 });
        int glass = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.4f, 0.9f, 0.6f, 0.35f), RoughnessFactor = 0.2f, AlphaMode = AlphaMode.Blend, DoubleSided = true });
        int emissive = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.1f, 0.1f, 0.1f, 1), EmissiveFactor = new Vector3(4f, 1.6f, 0.4f) });

        scene.AddGround(14, ground)
            .AddBox(new Vector3(-3.2f, 0.9f, -1f), new Vector3(1.8f, 1.8f, 1.8f), red)
            .AddBox(new Vector3(0f, 0.6f, 0.5f), new Vector3(1.2f, 1.2f, 1.2f), metal)
            .AddBox(new Vector3(3.0f, 1.2f, -2f), new Vector3(1.4f, 2.4f, 1.4f), blue)
            .AddBox(new Vector3(1.5f, 0.15f, 2.2f), new Vector3(0.8f, 0.3f, 0.8f), emissive)
            .AddWall(new Vector3(-0.5f, 1.1f, 2.8f), 1.6f, 1.1f, glass)
            .AddLight(TestScene.Sun(new Vector3(-0.4f, -1f, -0.3f), new Vector3(1f, 0.95f, 0.85f), 1.2f))
            .AddLight(TestScene.Point(new Vector3(-1.6f, 1.6f, 1.6f), new Vector3(1f, 0.4f, 0.25f), 30f, range: 7f))
            .AddLight(TestScene.Point(new Vector3(2.4f, 2.6f, 0.2f), new Vector3(0.3f, 0.5f, 1f), 40f, range: 8f))
            .AddLight(TestScene.Point(new Vector3(1.5f, 0.7f, 2.2f), new Vector3(1f, 0.5f, 0.1f), 12f, range: 4f))
            .AddLight(TestScene.Spot(new Vector3(-4f, 4f, 3f), new Vector3(0.9f, -1f, -0.9f), new Vector3(1f, 1f, 0.9f), 180f, 0.12f, 0.35f));
        return scene.ToModel();
    }
}
