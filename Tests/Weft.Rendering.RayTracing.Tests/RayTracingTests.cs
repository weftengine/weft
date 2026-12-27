using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// Ray tracing's foundation: bottom-level acceleration structures per mesh, a top-level one per frame, and ray queries in a compute shader. The traced rays are compared with a CPU ray-triangle reference
/// (Moller-Trumbore, in double precision). Every test that needs the GPU to trace rays skips on a device without <see cref="GraphicsDevice.SupportsRayQuery"/> (an older Mesa on CI, a Mac).
/// </summary>
public unsafe class RayTracingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static readonly string s_shaderFolder = Path.Combine(AppContext.BaseDirectory, "Shaders");
    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private void RequireRayQuery()
    {
        if (!Device.SupportsRayQuery)
        {
            Assert.Skip($"{Device.Name} cannot trace rays (acceleration structures and ray queries).");
        }
    }

    // ---- The CPU reference ---------------------------------------------------------------------------------------------------

    private static Double3 Cross(Double3 a, Double3 b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    /// <summary>A point carried by a row-vector matrix (<c>x' = x * M</c>, the translation in the fourth row), in double precision.</summary>
    private static Double3 Transform(Matrix4x4 m, Vector3 p) => new(
        (p.X * m.M11) + (p.Y * m.M21) + (p.Z * m.M31) + m.M41,
        (p.X * m.M12) + (p.Y * m.M22) + (p.Z * m.M32) + m.M42,
        (p.X * m.M13) + (p.Y * m.M23) + (p.Z * m.M33) + m.M43);

    /// <param name="Mirrored">The instance's transform mirrors (a negative determinant): the front is still the mesh's own counter-clockwise side, which seen in the world is clockwise.</param>
    private readonly record struct Triangle(uint Instance, uint Primitive, Double3 P0, Double3 P1, Double3 P2, bool Mirrored);

    private readonly record struct Expected(bool Hit, bool Ambiguous, uint Instance, uint Primitive, double T, double U, double V, bool Front);

    /// <summary>The nearest of <paramref name="triangles"/> the ray hits, or a miss; <c>Ambiguous</c> when a surface is so close to the ray's edge of a triangle that float rounding may decide it either way.</summary>
    private static Expected Reference(GpuTraceRay ray, IReadOnlyList<Triangle> triangles, double margin)
    {
        var origin = new Double3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z);
        var direction = new Double3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z);
        Expected best = new(false, false, 0, 0, double.MaxValue, 0, 0, true);
        bool ambiguous = false;
        foreach (Triangle triangle in triangles)
        {
            Double3 e1 = triangle.P1 - triangle.P0;
            Double3 e2 = triangle.P2 - triangle.P0;
            Double3 pv = Cross(direction, e2);
            double det = Double3.Dot(e1, pv);
            if (Math.Abs(det) < 1e-12)
            {
                continue;
            }

            Double3 tv = origin - triangle.P0;
            double u = Double3.Dot(tv, pv) / det;
            Double3 qv = Cross(tv, e1);
            double v = Double3.Dot(direction, qv) / det;
            double t = Double3.Dot(e2, qv) / det;
            double edge = Math.Min(Math.Min(u, v), 1 - u - v);
            bool inside = edge >= 0 && t >= ray.TMin && t <= ray.TMax;
            if (Math.Abs(edge) < margin && t >= ray.TMin && t <= ray.TMax)
            {
                ambiguous = true;
            }

            if (inside && t < best.T)
            {
                best = new Expected(true, false, triangle.Instance, triangle.Primitive, t, u, v, (det > 0) != triangle.Mirrored);
            }
        }

        return best with { Ambiguous = ambiguous };
    }

    /// <summary>Checks every traced ray against the reference; returns how many rays hit and how many were left out as ambiguous.</summary>
    private static (int Hits, int Misses, int Skipped) AssertMatchesReference(GpuTraceRay[] rays, GpuTraceResult[] results, IReadOnlyList<Triangle> triangles, double tolerance, double margin)
    {
        int hits = 0;
        int misses = 0;
        int skipped = 0;
        for (int i = 0; i < rays.Length; i++)
        {
            Expected expected = Reference(rays[i], triangles, margin);
            if (expected.Ambiguous)
            {
                skipped++;
                continue;
            }

            GpuTraceResult actual = results[i];
            bool hit = (actual.Flags & 1) != 0;
            Assert.True(expected.Hit == hit, $"ray {i} ({rays[i].Origin} -> {rays[i].Direction}): expected {(expected.Hit ? "a hit" : "a miss")}, got {(hit ? "a hit" : "a miss")}");
            if (!hit)
            {
                Assert.Equal(uint.MaxValue, actual.Instance);
                misses++;
                continue;
            }

            hits++;
            Assert.Equal(expected.Instance, actual.Instance);
            Assert.Equal(expected.Primitive, actual.Primitive);
            Assert.True(Math.Abs(actual.T - expected.T) <= tolerance * (1 + expected.T), $"ray {i}: t {actual.T}, expected {expected.T}");
            Assert.True(Math.Abs(actual.U - expected.U) <= tolerance && Math.Abs(actual.V - expected.V) <= tolerance, $"ray {i}: barycentrics ({actual.U}, {actual.V}), expected ({expected.U}, {expected.V})");
            Assert.Equal(expected.Front, (actual.Flags & 2) != 0);
        }

        return (hits, misses, skipped);
    }

    // ---- The harness: acceleration structures built and rays traced on the test device -----------------------------------------

    /// <summary>The 64 bytes of an instance of a top-level structure, written by the CPU (the layout of <c>VkAccelerationStructureInstanceKHR</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceRecord
    {
        public Vector4 Row0;
        public Vector4 Row1;
        public Vector4 Row2;
        public uint CustomIndexAndMask;
        public uint OffsetAndFlags;
        public ulong Blas;
    }

    private sealed class Mesh(AccelerationStructure structure, TriangleGeometry geometry, Vertex[] vertices, uint[] indices)
    {
        public AccelerationStructure Structure { get; } = structure;

        public TriangleGeometry Geometry { get; } = geometry;

        public Vertex[] Vertices { get; } = vertices;

        public uint[] Indices { get; } = indices;
    }

    private sealed class Rt : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly List<IDisposable> _owned = [];
        private readonly Pipeline _trace;
        private readonly Pipeline _instances;

        public Rt(GraphicsDevice device)
        {
            _device = device;
            var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = device.ShaderBackend, SearchPaths = [s_shaderFolder] });
            CompiledShader trace = compiler.CompileFile(Path.Combine(s_shaderFolder, "rt_trace.slang"));
            _trace = Own(device.CreateComputePipeline(trace.Code("traceRays"), "Trace rays"));
            CompiledShader instances = compiler.CompileFile(Path.Combine(s_shaderFolder, "tlas_instances.slang"));
            _instances = Own(device.CreateComputePipeline(instances.Code("buildTlasInstances"), "Write TLAS instances"));
        }

        /// <summary>The records of the last <see cref="BuildTlas(GpuInstance[])"/>.</summary>
        public GpuBuffer? Records { get; private set; }

        public T Own<T>(T disposable)
            where T : IDisposable
        {
            _owned.Add(disposable);
            return disposable;
        }

        public GpuBuffer Upload<T>(T[] data, BufferUsage usage, BufferState state, string name)
            where T : unmanaged
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes<T>(data);
            GpuBuffer buffer = Own(_device.CreateBuffer((ulong)bytes.Length, usage, MemoryKind.DeviceLocal, name));
            _device.UploadBuffer(buffer, bytes, 0, state);
            return buffer;
        }

        /// <summary>Uploads the triangles and makes (not yet builds) the structure for them, starting at <paramref name="firstVertex"/> and <paramref name="firstIndex"/> of the buffers.</summary>
        public Mesh MakeMesh(Vertex[] vertices, uint[] indices, bool opaque)
        {
            GpuBuffer vertexBuffer = Upload(vertices, BufferUsage.Storage | BufferUsage.AccelerationStructureInput, BufferState.AccelerationStructureInput, "Test vertices");
            GpuBuffer indexBuffer = Upload(indices, BufferUsage.Index | BufferUsage.AccelerationStructureInput, BufferState.AccelerationStructureInput, "Test indices");
            var geometry = new TriangleGeometry(vertexBuffer.Address, (uint)sizeof(Vertex), (uint)vertices.Length, indexBuffer.Address, (uint)indices.Length, opaque);
            return new Mesh(Own(_device.CreateBlas(geometry, "Test BLAS")), geometry, vertices, indices);
        }

        private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

        public void Build(params Mesh[] meshes)
        {
            ulong alignment = _device.AccelerationStructureScratchAlignment;
            ulong[] offsets = new ulong[meshes.Length];
            ulong total = 0;
            for (int i = 0; i < meshes.Length; i++)
            {
                offsets[i] = total;
                total += AlignUp(meshes[i].Structure.BuildScratchBytes, alignment);
            }

            GpuBuffer scratch = Own(_device.CreateBuffer(total + alignment, BufferUsage.Storage, MemoryKind.DeviceLocal, "BLAS scratch"));
            ulong start = AlignUp(scratch.Address, alignment);
            BlasBuild[] builds = [.. meshes.Select((m, i) => new BlasBuild(m.Structure, m.Geometry, start + offsets[i]))];
            _device.Immediate.Submit(recorder =>
            {
                recorder.BuildBlas(builds);
                recorder.AccelerationStructureBarrier();
            });
        }

        public static InstanceRecord Record(Matrix4x4 world, ulong blas, uint index, uint mask, uint flags = 0) => new()
        {
            Row0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
            Row1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
            Row2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
            CustomIndexAndMask = (index & 0xFFFFFF) | (mask << 24),
            OffsetAndFlags = flags << 24,
            Blas = blas,
        };

        /// <summary>Builds a top-level structure from instance records the CPU wrote.</summary>
        public AccelerationStructure BuildTlas(InstanceRecord[] records)
        {
            GpuBuffer buffer = Upload(records, BufferUsage.Storage | BufferUsage.AccelerationStructureInput, BufferState.AccelerationStructureInput, "Test instances");
            AccelerationStructure tlas = Own(_device.CreateTlas((uint)records.Length, "Test TLAS"));
            return Build(tlas, buffer, (uint)records.Length);
        }

        /// <summary>Builds a top-level structure the way the renderer does: the compute pass turns the frame's instance records into the structure's.</summary>
        public AccelerationStructure BuildTlas(GpuInstance[] instances)
        {
            GpuBuffer source = Upload(instances, BufferUsage.Storage, BufferState.ShaderRead, "Test frame instances");
            GpuBuffer records = Own(_device.CreateBuffer((ulong)instances.Length * AccelerationStructure.InstanceBytes, BufferUsage.Storage | BufferUsage.AccelerationStructureInput, MemoryKind.DeviceLocal, "Test records"));
            Records = records;
            AccelerationStructure tlas = Own(_device.CreateTlas((uint)instances.Length, "Test TLAS"));
            ulong alignment = _device.AccelerationStructureScratchAlignment;
            GpuBuffer scratch = Own(_device.CreateBuffer(tlas.BuildScratchBytes + alignment, BufferUsage.Storage, MemoryKind.DeviceLocal, "TLAS scratch"));
            _device.Immediate.Submit(recorder =>
            {
                recorder.BindPipeline(_instances);
                recorder.PushConstants(new GpuTlasPush { Instances = source.Address, Output = records.Address, Count = (uint)instances.Length });
                recorder.Dispatch(((uint)instances.Length + 63) / 64);
                recorder.Barriers([], [new BufferBarrier(records, BufferState.ShaderWrite, BufferState.AccelerationStructureInput)]);
                recorder.AccelerationStructureBarrier();
                recorder.BuildTlas(tlas, records.Address, (uint)instances.Length, AlignUp(scratch.Address, alignment));
                recorder.AccelerationStructureBarrier();
            });
            return tlas;
        }

        private AccelerationStructure Build(AccelerationStructure tlas, GpuBuffer records, uint count)
        {
            ulong alignment = _device.AccelerationStructureScratchAlignment;
            GpuBuffer scratch = Own(_device.CreateBuffer(tlas.BuildScratchBytes + alignment, BufferUsage.Storage, MemoryKind.DeviceLocal, "TLAS scratch"));
            _device.Immediate.Submit(recorder =>
            {
                recorder.AccelerationStructureBarrier();
                recorder.BuildTlas(tlas, records.Address, count, AlignUp(scratch.Address, alignment));
                recorder.AccelerationStructureBarrier();
            });
            return tlas;
        }

        public GpuTraceResult[] Trace(AccelerationStructure tlas, GpuTraceRay[] rays, uint mode = 0, uint mask = 0xFF)
        {
            GpuBuffer rayBuffer = Upload(rays, BufferUsage.Storage, BufferState.ShaderRead, "Test rays");
            GpuBuffer results = Own(_device.CreateBuffer((ulong)rays.Length * (ulong)sizeof(GpuTraceResult), BufferUsage.Storage, MemoryKind.DeviceLocal, "Test results"));
            _device.Immediate.Submit(recorder =>
            {
                recorder.AccelerationStructureBarrier();
                recorder.BindPipeline(_trace);
                recorder.PushConstants(new GpuTracePush { Rays = rayBuffer.Address, Results = results.Address, Tlas = tlas.Address, Count = (uint)rays.Length, Mode = mode, Mask = mask });
                recorder.Dispatch(((uint)rays.Length + 63) / 64);
            });
            byte[] bytes = _device.ReadBuffer(results, 0, rays.Length * sizeof(GpuTraceResult));
            return MemoryMarshal.Cast<byte, GpuTraceResult>(bytes).ToArray();
        }

        public void Dispose()
        {
            _device.WaitIdle();
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                _owned[i].Dispose();
            }

            _owned.Clear();
        }
    }

    private static Vertex Corner(float x, float y, float z) => new() { Position = new Vector3(x, y, z), Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1) };

    private static readonly Vertex[] s_triangle = [Corner(-1, -1, 0), Corner(1, -1, 0), Corner(0, 1, 0)];

    private static readonly uint[] s_triangleIndices = [0, 1, 2];

    /// <summary>Two triangles: a square from (-1, -1) to (1, 1), the diagonal from (-1, -1) to (1, 1).</summary>
    private static readonly Vertex[] s_quad = [Corner(-1, -1, 0), Corner(1, -1, 0), Corner(1, 1, 0), Corner(-1, 1, 0)];

    private static readonly uint[] s_quadIndices = [0, 1, 2, 0, 2, 3];

    private static IEnumerable<Triangle> TrianglesOf(Mesh mesh, uint instance, Matrix4x4 world) => TrianglesOf(mesh.Vertices, mesh.Indices, instance, world);

    private static IEnumerable<Triangle> TrianglesOf(Vertex[] vertices, uint[] indices, uint instance, Matrix4x4 world)
    {
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            yield return new Triangle(
                instance,
                (uint)(i / 3),
                Transform(world, vertices[(int)indices[i]].Position),
                Transform(world, vertices[(int)indices[i + 1]].Position),
                Transform(world, vertices[(int)indices[i + 2]].Position),
                world.GetDeterminant() < 0);
        }
    }

    /// <summary>Rays along -z from a jittered grid over a rectangle, at a height, in a fixed order.</summary>
    private static GpuTraceRay[] DownwardRays(int count, float x0, float x1, float y0, float y1, float z, int seed)
    {
        var random = new Random(seed);
        var rays = new GpuTraceRay[count];
        for (int i = 0; i < count; i++)
        {
            rays[i] = new GpuTraceRay
            {
                Origin = new Vector3(x0 + (float)(random.NextDouble() * (x1 - x0)), y0 + (float)(random.NextDouble() * (y1 - y0)), z),
                TMin = 0.001f,
                Direction = new Vector3(0, 0, -1),
                TMax = 1000f,
            };
        }

        return rays;
    }

    // ---- Tests -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ATriangleAndAGridOfRaysAgreeWithTheCpuReferenceIncludingMisses()
    {
        RequireRayQuery();
        using var rt = new Rt(Device);
        Mesh triangle = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: true);
        rt.Build(triangle);
        AccelerationStructure tlas = rt.BuildTlas([Rt.Record(Matrix4x4.Identity, triangle.Structure.Address, index: 7, mask: 0xFF)]);

        // Some rays are tilted, so the barycentrics and the distance are not trivial.
        GpuTraceRay[] rays = DownwardRays(400, -1.6f, 1.6f, -1.6f, 1.6f, 5f, seed: 11);
        for (int i = 0; i < rays.Length; i += 3)
        {
            rays[i].Direction = Vector3.Normalize(new Vector3(0.2f * ((i % 5) - 2), 0.15f * ((i % 7) - 3), -1f));
        }

        GpuTraceResult[] results = rt.Trace(tlas, rays);
        (int hits, int misses, int skipped) = AssertMatchesReference(rays, results, [.. TrianglesOf(triangle, 7, Matrix4x4.Identity)], tolerance: 1e-4, margin: 1e-3);

        Assert.True(hits > 50, $"only {hits} rays hit");
        Assert.True(misses > 50, $"only {misses} rays missed");
        Assert.True(skipped < 20, $"{skipped} rays were left out as ambiguous");
        Assert.All(results.Where(r => (r.Flags & 1) != 0), r => Assert.Equal(7u, r.Instance));
    }

    [Fact]
    public void InstancesWithRotationScaleMirroringAndAFiveKilometreOffsetAreWhereTheMatricesPutThem()
    {
        RequireRayQuery();
        using var rt = new Rt(Device);
        Mesh quad = rt.MakeMesh(s_quad, s_quadIndices, opaque: true);
        Mesh triangle = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: true);
        rt.Build(quad, triangle);

        // The engine's row-vector matrices: scale, then rotate, then translate. The second instance is mirrored (a negative scale turns its winding inside out) and 5 km from the camera;
        // the third has no structure and is inactive, whatever its transform.
        Matrix4x4 first = Matrix4x4.CreateScale(2f, 0.5f, 1.5f) * Matrix4x4.CreateFromYawPitchRoll(0.4f, 0.3f, 0.2f) * Matrix4x4.CreateTranslation(1f, -0.5f, 2f);
        Matrix4x4 second = Matrix4x4.CreateScale(1.25f, 1f, -1f) * Matrix4x4.CreateFromYawPitchRoll(-0.3f, 0.1f, 0.5f) * Matrix4x4.CreateTranslation(5000f, 12f, -3f);
        Matrix4x4 third = Matrix4x4.CreateScale(4f) * Matrix4x4.CreateTranslation(-6f, 0f, 0f);
        GpuInstance[] instances =
        [
            new GpuInstance { World = first, Blas = quad.Structure.Address },
            new GpuInstance { World = second, Blas = triangle.Structure.Address },
            new GpuInstance { World = third, Blas = 0 },
        ];
        AccelerationStructure tlas = rt.BuildTlas(instances);

        GpuTraceRay[] near = DownwardRays(1200, -2.8f, 3.2f, -1.2f, 1.2f, 20f, seed: 21);
        GpuTraceRay[] far = DownwardRays(1200, 5000f - 1.8f, 5000f + 1.8f, 12f - 1.8f, 12f + 1.8f, 20f, seed: 22);
        GpuTraceRay[] rays = [.. near, .. far];
        GpuTraceResult[] results = rt.Trace(tlas, rays);

        List<Triangle> triangles = [.. TrianglesOf(quad, 0, first), .. TrianglesOf(triangle, 1, second)];
        (int hits, int misses, _) = AssertMatchesReference(rays, results, triangles, tolerance: 4e-3, margin: 0.02);

        Assert.True(hits > 100 && misses > 100, $"{hits} hits and {misses} misses");
        Assert.Contains(results, r => (r.Flags & 1) != 0 && r.Instance == 0);
        Assert.Contains(results, r => (r.Flags & 1) != 0 && r.Instance == 1);
        Assert.DoesNotContain(results, r => (r.Flags & 1) != 0 && r.Instance == 2);
    }

    [Fact]
    public void TheInstanceRecordsHoldTheTransformTheClassMaskTheFlagsAndTheStructure()
    {
        RequireRayQuery();
        using var rt = new Rt(Device);
        Mesh triangle = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: true);
        rt.Build(triangle);
        ulong blas = triangle.Structure.Address;
        Matrix4x4 world = Matrix4x4.CreateScale(1f, 2f, 3f) * Matrix4x4.CreateFromYawPitchRoll(0.1f, 0.2f, 0.3f) * Matrix4x4.CreateTranslation(4f, 5f, 6f);
        Matrix4x4 mirrored = Matrix4x4.CreateScale(-1f, 1f, 1f) * Matrix4x4.CreateTranslation(1f, 2f, 3f);
        GpuInstance[] instances =
        [
            new GpuInstance { World = world, Blas = blas, Flags = 0 },
            new GpuInstance { World = world, Blas = blas, Flags = GpuInstanceFlags.Mask },
            new GpuInstance { World = world, Blas = blas, Flags = GpuInstanceFlags.Blend | GpuInstanceFlags.DoubleSided },
            new GpuInstance { World = mirrored, Blas = blas, Flags = GpuInstanceFlags.Skinned },
            new GpuInstance { World = world, Blas = 0, Flags = 0 },
        ];
        rt.BuildTlas(instances);

        byte[] bytes = Device.ReadBuffer(rt.Records!, 0, instances.Length * AccelerationStructure.InstanceBytes);
        InstanceRecord[] records = MemoryMarshal.Cast<byte, InstanceRecord>(bytes).ToArray();

        // The structure's rows are the engine's columns: x' = row0 . (x, y, z, 1).
        Assert.Equal(new Vector4(world.M11, world.M21, world.M31, world.M41), records[0].Row0);
        Assert.Equal(new Vector4(world.M12, world.M22, world.M32, world.M42), records[0].Row1);
        Assert.Equal(new Vector4(world.M13, world.M23, world.M33, world.M43), records[0].Row2);

        const uint CullDisable = 1;
        const uint ForceOpaque = 4;
        const uint ForceNoOpaque = 8;
        (uint mask, uint flags)[] expected =
        [
            (1, CullDisable | ForceOpaque),
            (2, CullDisable | ForceNoOpaque),
            (4, CullDisable | ForceNoOpaque),
            (1 | 8, CullDisable | ForceOpaque), // mirrored: no flag, the front stays the mesh's own side
            (0, CullDisable | ForceOpaque),
        ];
        for (int i = 0; i < records.Length; i++)
        {
            Assert.Equal((uint)i, records[i].CustomIndexAndMask & 0xFFFFFF);
            Assert.Equal(expected[i].mask, records[i].CustomIndexAndMask >> 24);
            Assert.Equal(expected[i].flags, records[i].OffsetAndFlags >> 24);
            Assert.Equal(0u, records[i].OffsetAndFlags & 0xFFFFFF);
            Assert.Equal(i == 4 ? 0UL : blas, records[i].Blas);
        }
    }

    private static ModelData TwoMeshModel(out Matrix4x4 firstWorld, out Matrix4x4 secondWorld)
    {
        firstWorld = Matrix4x4.CreateRotationZ(0.3f) * Matrix4x4.CreateTranslation(0f, 0f, 1f);
        secondWorld = Matrix4x4.CreateScale(1.5f, 1f, 1f) * Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateTranslation(4f, 1f, -2f);
        return new ModelData
        {
            Name = "two meshes",
            Meshes =
            [
                new MeshData("quad", s_quad, s_quadIndices, 0, new Vector3(-1, -1, 0), new Vector3(1, 1, 0)),
                new MeshData("triangle", s_triangle, s_triangleIndices, 0, new Vector3(-1, -1, 0), new Vector3(1, 1, 0)),
            ],
            Instances = [new MeshInstance(0, firstWorld), new MeshInstance(1, secondWorld)],
            Materials = [new MaterialData { Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = new Vector3(-2, -2, -2),
            BoundsMax = new Vector3(6, 3, 3),
        };
    }

    [Fact]
    public void AMeshOfARealModelAtANonZeroIndexAndVertexOffsetIsHitWhereItsTrianglesAre()
    {
        RequireRayQuery();
        using var renderer = new SceneRenderer(Device, cacheDirectory: s_shaderCache);
        using var rt = new Rt(Device);

        // Another model first, so that this one's indices are not at the start of the geometry pool; its second mesh starts after the first's vertices and indices.
        using GpuModel filler = renderer.CreateModel(TwoMeshModel(out _, out _));
        ModelData data = TwoMeshModel(out Matrix4x4 firstWorld, out Matrix4x4 secondWorld);
        using GpuModel model = renderer.CreateModel(data);
        Assert.True(model.IndexRange.First > 0, "the model's indices are not at the start of the pool");
        Assert.True(model.Nodes[1].VertexOffset > 0 && model.Nodes[1].FirstIndex > model.IndexRange.First);

        var builds = new List<(AccelerationStructure Structure, TriangleGeometry Geometry)>();
        var records = new InstanceRecord[2];
        for (int node = 0; node < 2; node++)
        {
            AccelerationStructure blas = model.CreateBlas(node, out TriangleGeometry geometry, out bool isNew);
            Assert.True(isNew);
            builds.Add((blas, geometry));
            Matrix4x4 world = model.Nodes[node].World with { Translation = model.Nodes[node].Offset };
            records[node] = Rt.Record(world, blas.Address, (uint)node, 0xFF);
        }

        // The same mesh again is the same structure.
        Assert.Same(builds[0].Structure, model.CreateBlas(0, out _, out bool again));
        Assert.False(again);

        BuildModelStructures(rt, builds);
        AccelerationStructure tlas = rt.BuildTlas(records);

        GpuTraceRay[] rays = [.. DownwardRays(250, -2.5f, 2.5f, -2.5f, 2.5f, 20f, seed: 31), .. DownwardRays(250, 1.5f, 7f, -1.5f, 3.5f, 20f, seed: 32)];
        List<Triangle> triangles =
        [
            .. TrianglesOf(data.Meshes[0].Vertices, data.Meshes[0].Indices, 0, firstWorld),
            .. TrianglesOf(data.Meshes[1].Vertices, data.Meshes[1].Indices, 1, secondWorld),
        ];
        (int hits, int misses, _) = AssertMatchesReference(rays, rt.Trace(tlas, rays), triangles, tolerance: 2e-4, margin: 2e-3);
        Assert.True(hits > 50 && misses > 50, $"{hits} hits and {misses} misses");
    }

    private void BuildModelStructures(Rt rt, List<(AccelerationStructure Structure, TriangleGeometry Geometry)> builds)
    {
        GraphicsDevice device = Device;
        ulong alignment = device.AccelerationStructureScratchAlignment;
        ulong total = 0;
        var offsets = new ulong[builds.Count];
        for (int i = 0; i < builds.Count; i++)
        {
            offsets[i] = total;
            total += (builds[i].Structure.BuildScratchBytes + alignment - 1) / alignment * alignment;
        }

        GpuBuffer scratch = rt.Own(device.CreateBuffer(total + alignment, BufferUsage.Storage, MemoryKind.DeviceLocal, "Model BLAS scratch"));
        ulong start = (scratch.Address + alignment - 1) / alignment * alignment;
        BlasBuild[] work = [.. builds.Select((b, i) => new BlasBuild(b.Structure, b.Geometry, start + offsets[i]))];
        device.Immediate.Submit(recorder =>
        {
            recorder.BuildBlas(work);
            recorder.AccelerationStructureBarrier();
        });
    }

    [Fact]
    public void OpaqueAndNonOpaqueSurfacesAreCandidatesOnlyWhereTheInstanceAndTheGeometryLeaveThemOpenAndTheMaskSelectsWhatIsTraced()
    {
        RequireRayQuery();
        using var rt = new Rt(Device);
        Mesh opaque = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: true);
        Mesh open = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: false);
        rt.Build(opaque, open);

        // Along x: the opaque class of an opaque mesh, the masked class of an opaque mesh, the opaque class of a non-opaque mesh, the blended class of one, and an instance with no structure.
        (Mesh? mesh, uint flags)[] layout =
        [
            (opaque, 0), (opaque, GpuInstanceFlags.Mask), (open, 0), (open, GpuInstanceFlags.Blend), (null, 0),
        ];
        GpuInstance[] instances = [.. layout.Select((l, i) => new GpuInstance { World = Matrix4x4.CreateTranslation(3f * i, 0f, 0f), Blas = l.mesh?.Structure.Address ?? 0, Flags = l.flags })];
        AccelerationStructure tlas = rt.BuildTlas(instances);
        GpuTraceRay[] rays = [.. layout.Select((_, i) => new GpuTraceRay { Origin = new Vector3((3f * i) + 0.1f, -0.3f, 5f), TMin = 0.001f, Direction = new Vector3(0, 0, -1), TMax = 100f })];

        // A query that counts the non-opaque candidates and commits none: an opaque surface is committed by itself, a non-opaque one is only offered.
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [s_shaderFolder] });
        CompiledShader counting = compiler.CompileSource("candidates", """
            #include "rt.slang"
            struct Push { float4* rays; uint2* results; uint64_t tlas; uint count; };
            [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

            [shader("compute")]
            [numthreads(64, 1, 1)]
            void countCandidates(uint3 id : SV_DispatchThreadID)
            {
                if (id.x >= push.count) { return; }
                float4 o = push.rays[id.x];
                RayDesc ray;
                ray.Origin = o.xyz;
                ray.Direction = float3(0, 0, -1);
                ray.TMin = 0.001;
                ray.TMax = 100.0;
                RayQuery<RAY_FLAG_NONE> query;
                query.TraceRayInline(rtStructure(push.tlas), RAY_FLAG_NONE, 0xFF, ray);
                uint candidates = 0;
                while (query.Proceed())
                {
                    if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE) { candidates++; }
                }
                push.results[id.x] = uint2(candidates, query.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 1u : 0u);
            }
            """);
        using Pipeline pipeline = Device.CreateComputePipeline(counting.Code("countCandidates"), "Count candidates");
        Vector4[] origins = [.. rays.Select(r => new Vector4(r.Origin, 0f))];
        GpuBuffer rayBuffer = rt.Upload(origins, BufferUsage.Storage, BufferState.ShaderRead, "Candidate rays");
        GpuBuffer resultBuffer = rt.Own(Device.CreateBuffer((ulong)(origins.Length * 8), BufferUsage.Storage, MemoryKind.DeviceLocal, "Candidate results"));
        Device.Immediate.Submit(recorder =>
        {
            recorder.AccelerationStructureBarrier();
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(new CandidatePush { Rays = rayBuffer.Address, Results = resultBuffer.Address, Tlas = tlas.Address, Count = (uint)origins.Length });
            recorder.Dispatch(1);
        });
        uint[] counted = MemoryMarshal.Cast<byte, uint>(Device.ReadBuffer(resultBuffer, 0, origins.Length * 8)).ToArray();

        (uint candidates, uint committed)[] expected = [(0, 1), (1, 0), (0, 1), (1, 0), (0, 0)];
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], (counted[2 * i], counted[(2 * i) + 1]));
        }

        // The engine's own trace commits the candidates the (default) alpha test accepts; the mask picks the classes: opaque 1, masked 2, blended 4.
        (uint Mask, bool[] Hits)[] masks =
        [
            (1, [true, false, true, false, false]),
            (2, [false, true, false, false, false]),
            (4, [false, false, false, true, false]),
            (0xFF, [true, true, true, true, false]),
        ];
        foreach ((uint mask, bool[] hits) in masks)
        {
            GpuTraceResult[] closest = rt.Trace(tlas, rays, mode: 0, mask: mask);
            GpuTraceResult[] any = rt.Trace(tlas, rays, mode: 1, mask: mask);
            for (int i = 0; i < hits.Length; i++)
            {
                Assert.True(((closest[i].Flags & 1) != 0) == hits[i], $"mask {mask}, closest, instance {i}");
                Assert.True(((any[i].Flags & 1) != 0) == hits[i], $"mask {mask}, any hit, instance {i}");
            }
        }
    }

    /// <summary>The number of the sample only grows: the noise of the rays is as fine after days as in the first second, and its samples stay spread evenly.</summary>
    [Theory]
    [InlineData(0u)]
    [InlineData(20_000_000u)]
    [InlineData(4_294_967_000u)]
    public void TheNoiseOfTheRaysDoesNotWearOut(uint first)
    {
        RequireRayQuery();
        const int Count = 256;
        using var rt = new Rt(Device);
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [s_shaderFolder] }).CompileSource("noise", """
            #include "rt_shadows.slang"
            struct Push { float2* results; uint first; };
            [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

            [shader("compute")]
            [numthreads(64, 1, 1)]
            void noise(uint3 id : SV_DispatchThreadID)
            {
                push.results[id.x] = rtNoise2(uint2(17, 5), push.first + id.x, 0u);
            }
            """);
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("noise"), "Ray noise");
        GpuBuffer results = rt.Own(Device.CreateBuffer(Count * 8, BufferUsage.Storage, MemoryKind.DeviceLocal, "Ray noise"));
        Device.Immediate.Submit(recorder =>
        {
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(new NoisePush { Results = results.Address, First = first });
            recorder.Dispatch(Count / 64);
        });
        Vector2[] noise = MemoryMarshal.Cast<byte, Vector2>(Device.ReadBuffer(results, 0, Count * 8)).ToArray();

        Assert.All(noise, n => Assert.True(n is { X: >= 0f and < 1f, Y: >= 0f and < 1f }, $"{n}"));
        Assert.True(noise.Distinct().Count() > Count - 4, $"{noise.Distinct().Count()} different samples");
        int[] cells = new int[16];
        foreach (Vector2 n in noise)
        {
            cells[((int)(n.Y * 4) * 4) + (int)(n.X * 4)]++;
        }

        Assert.All(cells, c => Assert.InRange(c, 10, 22)); // 16 each when they are spread evenly
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NoisePush
    {
        public ulong Results;
        public uint First;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CandidatePush
    {
        public ulong Rays;
        public ulong Results;
        public ulong Tlas;
        public uint Count;
    }

    [Fact]
    public void ADisposedStructureGivesItsMemoryBack()
    {
        RequireRayQuery();
        int count = Device.AccelerationStructureCount;
        ulong bytes = Device.AccelerationStructureBytes;
        using (var rt = new Rt(Device))
        {
            Mesh triangle = rt.MakeMesh(s_triangle, s_triangleIndices, opaque: true);
            rt.Build(triangle);
            rt.BuildTlas([Rt.Record(Matrix4x4.Identity, triangle.Structure.Address, 0, 0xFF)]);
            Assert.Equal(count + 2, Device.AccelerationStructureCount);
            Assert.True(Device.AccelerationStructureBytes > bytes);
            Assert.True(triangle.Structure.SizeBytes > 0 && triangle.Structure.Storage.Size == triangle.Structure.SizeBytes);
        }

        Assert.Equal(count, Device.AccelerationStructureCount);
        Assert.Equal(bytes, Device.AccelerationStructureBytes);
    }

    // ---- The renderer's passes -------------------------------------------------------------------------------------------------

    private const uint Width = 64;
    private const uint Height = 64;

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.AmbientSky = new Vector3(0.1f);
            into.AmbientGround = new Vector3(0.1f);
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
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Ray tracing target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public int LastSlot { get; private set; }

        public Camera Camera { get; } = new() { Position = new Double3(0, 0, 10) };

        public void Render(IRenderSource source, RayTracingMode mode)
        {
            var settings = new RenderSettings { ExposureMode = ExposureMode.Fixed, Ev100 = 0f, Tonemapper = Tonemapper.PbrNeutral, Shadows = false, OcclusionCulling = false, RayTracing = mode };
            Frame frame = _loop.BeginFrame()!;
            LastSlot = frame.SlotIndex;
            Renderer.RenderSource(frame, source, Camera, RenderTarget.Offscreen(_target), settings, null);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
        }

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static ModelData Quad(float half = 0.5f)
    {
        Vertex[] vertices = [Corner(-half, -half, 0), Corner(half, -half, 0), Corner(half, half, 0), Corner(-half, half, 0)];
        return new ModelData
        {
            Name = "quad",
            Meshes = [new MeshData("quad", vertices, s_quadIndices, 0, new(-half, -half, 0f), new(half, half, 0f))],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [new MaterialData { BaseColorFactor = Vector4.One, Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = new(-half, -half, 0f),
            BoundsMax = new(half, half, 0f),
        };
    }

    private static Placement At(GpuModel model, double x, double y, double z) => new(model, new Double3(x, y, z), Quaternion.Identity, Vector3.One);

    /// <summary>One ray straight down the -z axis at the camera-relative position (x, y).</summary>
    private static GpuTraceRay Probe(float x, float y) => new() { Origin = new Vector3(x, y, 0f), TMin = 0.001f, Direction = new Vector3(0, 0, -1), TMax = 100f };

    [Fact]
    public void TheTopLevelStructureIsRebuiltEveryFrameFromTheInstancesWhereTheyAre()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using var rt = new Rt(Device);
        using GpuModel model = rig.Renderer.CreateModel(Quad());
        var source = new Source();
        GpuTraceRay[] probes = [Probe(0, 0), Probe(3, 0), Probe(-3, 0)];

        // Frame 1: the quad is at the origin, 10 m in front of the camera; its structure is built now, and the instance is in the top-level one.
        source.Placements.Add(At(model, 0, 0, 0));
        rig.Render(source, RayTracingMode.On);
        Assert.Equal(1, rig.Renderer.RayTracingStats.BlasBuilt);
        Assert.Equal(2, rig.Renderer.RayTracingStats.BlasTriangles);
        Assert.Equal(1, rig.Renderer.RayTracingStats.TlasInstances);
        Assert.Equal(1, rig.Renderer.RayTracingStats.TlasActive);
        AccelerationStructure first = rig.Renderer.RayTracingStructure(rig.LastSlot)!;
        GpuTraceResult[] results = rt.Trace(first, probes);
        Assert.True((results[0].Flags & 1) != 0 && Math.Abs(results[0].T - 10f) < 1e-3f);
        Assert.Equal(0u, results[0].Instance);
        Assert.True((results[1].Flags & 1) == 0 && (results[2].Flags & 1) == 0);

        // Frame 2: it moved 3 m to the right. Nothing is built again, and the new top-level structure has it there.
        source.Placements.Clear();
        source.Placements.Add(At(model, 3, 0, 0));
        rig.Render(source, RayTracingMode.On);
        Assert.Equal(0, rig.Renderer.RayTracingStats.BlasBuilt);
        AccelerationStructure second = rig.Renderer.RayTracingStructure(rig.LastSlot)!;
        results = rt.Trace(second, probes);
        Assert.True((results[0].Flags & 1) == 0);
        Assert.True((results[1].Flags & 1) != 0 && Math.Abs(results[1].T - 10f) < 1e-3f);
        Assert.True((results[2].Flags & 1) == 0);

        // Frame 3: two copies, one more instance: the first still holds what it did (it is another frame's), the new one has both.
        source.Placements.Add(At(model, -3, 0, 0));
        rig.Render(source, RayTracingMode.On);
        Assert.Equal(2, rig.Renderer.RayTracingStats.TlasInstances);
        Assert.Equal(0, rig.Renderer.RayTracingStats.BlasBuilt);
        results = rt.Trace(rig.Renderer.RayTracingStructure(rig.LastSlot)!, probes);
        Assert.True((results[0].Flags & 1) == 0 && (results[1].Flags & 1) != 0 && (results[2].Flags & 1) != 0);
        Assert.Equal(new uint[] { 0, 1 }, new[] { results[1].Instance, results[2].Instance }.Order().ToArray());
    }

    [Fact]
    public void ModelsThatArriveTogetherAreBuiltUnderTheFramesBudgetAndTheRestWaitForTheNextFrames()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using var rt = new Rt(Device);
        Vertex[] vertices = [Corner(-0.5f, -0.5f, 0), Corner(0.5f, -0.5f, 0), Corner(0.5f, 0.5f, 0), Corner(-0.5f, 0.5f, 0)];
        MeshData Mesh(string name) => new(name, vertices, s_quadIndices, 0, new(-0.5f, -0.5f, 0f), new(0.5f, 0.5f, 0f));
        var data = new ModelData
        {
            Name = "three quads",
            Meshes = [Mesh("a"), Mesh("b"), Mesh("c")],
            Instances = [new MeshInstance(0, Matrix4x4.CreateTranslation(-3, 0, 0)), new MeshInstance(1, Matrix4x4.Identity), new MeshInstance(2, Matrix4x4.CreateTranslation(3, 0, 0))],
            Materials = [new MaterialData { Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = new(-4, -1, 0),
            BoundsMax = new(4, 1, 0),
        };
        using GpuModel model = rig.Renderer.CreateModel(data);
        rig.Renderer.RayTracingTrianglesPerFrame = 3; // one quad is two triangles: one is built a frame
        var source = new Source();
        source.Placements.Add(At(model, 0, 0, 0));
        GpuTraceRay[] probes = [Probe(-3, 0), Probe(0, 0), Probe(3, 0)];

        bool[][] expectedHits = [[true, false, false], [true, true, false], [true, true, true], [true, true, true]];
        int[] expectedBuilt = [1, 1, 1, 0];
        int[] expectedDeferred = [2, 1, 0, 0];
        for (int frame = 0; frame < 4; frame++)
        {
            rig.Render(source, RayTracingMode.On);
            RayTracingStats stats = rig.Renderer.RayTracingStats;
            Assert.Equal(expectedBuilt[frame], stats.BlasBuilt);
            Assert.Equal(expectedDeferred[frame], stats.BlasDeferred);
            Assert.Equal(3, stats.TlasInstances);
            Assert.Equal(expectedHits[frame].Count(h => h), stats.TlasActive);
            GpuTraceResult[] results = rt.Trace(rig.Renderer.RayTracingStructure(rig.LastSlot)!, probes);
            Assert.Equal(expectedHits[frame], results.Select(r => (r.Flags & 1) != 0));
        }

        Assert.Equal(3, model.BlasCount);
    }

    [Fact]
    public void ADisposedModelFreesItsStructuresAndTurningRayTracingOffFreesTheFramesStructure()
    {
        RequireRayQuery();
        int count = Device.AccelerationStructureCount;
        using (var rig = new Rig(Device))
        {
            GpuModel model = rig.Renderer.CreateModel(Quad());
            var source = new Source();
            source.Placements.Add(At(model, 0, 0, 0));
            rig.Render(source, RayTracingMode.On);
            rig.Render(source, RayTracingMode.On);
            Assert.Equal(count + 3, Device.AccelerationStructureCount); // the mesh's, and the top-level one of each of the two frames in flight

            rig.Render(source, RayTracingMode.Off);
            rig.Render(source, RayTracingMode.Off);
            rig.Render(source, RayTracingMode.Off); // the frames that used them have finished by now
            Assert.Null(rig.Renderer.RayTracingStructure(0));
            Assert.Null(rig.Renderer.RayTracingStructure(1));
            Assert.Equal(default(RayTracingStats), rig.Renderer.RayTracingStats);
            Assert.Equal(count + 1, Device.AccelerationStructureCount);

            model.Dispose();
            Assert.Equal(count, Device.AccelerationStructureCount);
        }

        Assert.Equal(count, Device.AccelerationStructureCount);
    }

    [Fact]
    public void WithRayTracingOffNoPassRunsAndNothingIsMade()
    {
        using var rig = new Rig(Device);
        int count = Device.AccelerationStructureCount;
        using GpuModel model = rig.Renderer.CreateModel(Quad());
        var source = new Source();
        source.Placements.Add(At(model, 0, 0, 0));

        for (int i = 0; i < 3; i++)
        {
            rig.Render(source, RayTracingMode.Off); // the first frames have passes the later ones do not (the first use of a buffer, of an image)
        }

        int passesOff = rig.Renderer.ReadExactStats()!.PassesRun;
        Assert.Equal(default(RayTracingStats), rig.Renderer.RayTracingStats);
        Assert.Null(rig.Renderer.RayTracingStructure(0));
        Assert.Equal(0, model.BlasCount);
        Assert.Equal(count, Device.AccelerationStructureCount);

        if (Device.SupportsRayQuery)
        {
            // On adds the structure builds ("Build BLAS" the first time, "TLAS instances" and "Build TLAS" every frame), and nothing else.
            rig.Render(source, RayTracingMode.On);
            Assert.Equal(1, rig.Renderer.RayTracingStats.BlasBuilt);
            Assert.True(passesOff + 3 == rig.Renderer.ReadExactStats()!.PassesRun, $"{passesOff} passes off, {rig.Renderer.ReadExactStats()!.PassesRun} on");
            rig.Render(source, RayTracingMode.On);
            Assert.True(passesOff + 2 == rig.Renderer.ReadExactStats()!.PassesRun, $"{passesOff} passes off, {rig.Renderer.ReadExactStats()!.PassesRun} on");
        }
    }

    private sealed class RayTracingLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains("ay tracing", StringComparison.Ordinal))
            {
                lock (Lines)
                {
                    Lines.Add($"{entry.Level}: {entry.Message}");
                }
            }
        }
    }

    [Fact]
    public void ADeviceThatCannotTraceRaysIgnoresTheSettingWithOneLogLineAndMakesNothing()
    {
        var log = new RayTracingLog();
        Log.AddSink(log);
        try
        {
            Assert.True(GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft tests (no ray queries)", AllowRayQuery = false }, out GraphicsDevice? device, out string? error), error);
            using (device)
            {
                Assert.False(device!.SupportsRayQuery);
                Assert.Single(log.Lines, line => line.Contains("Ray tracing: not available (turned off)", StringComparison.Ordinal));
                Assert.Throws<NotSupportedException>(() => device.CreateTlas(16));
                Assert.Throws<NotSupportedException>(() => device.CreateBlas(default));

                using var rig = new Rig(device);
                using GpuModel model = rig.Renderer.CreateModel(Quad());
                var source = new Source();
                source.Placements.Add(At(model, 0, 0, 0));
                for (int i = 0; i < 3; i++)
                {
                    rig.Render(source, RayTracingMode.On);
                }

                Assert.Equal(default(RayTracingStats), rig.Renderer.RayTracingStats);
                Assert.Equal(0, device.AccelerationStructureCount);
                Assert.Equal(0, model.BlasCount);
                Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("setting is ignored", StringComparison.Ordinal));
                Assert.Empty(device.TakeValidationErrors());
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }
}
