using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Core.Diagnostics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The instances' share of <see cref="SceneRenderer"/>: the instance record of every mesh instance of the frame's placements (where it is, relative to the camera, what it draws with, the range of commands the cull
/// pass lists it in, its bottom-level acceleration structure), the draws they make, and the skinning pass that writes the skinned meshes' vertices of the frame.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private static readonly ProfilerSite s_instancesZone = Profiler.Site("Build instances");

    private readonly List<Draw> _blendDraws = [];
    private readonly GpuBuffer?[] _instanceBuffers;
    private readonly GpuBuffer?[] _skinnedVertices;
    private readonly List<SkinDispatch> _skinDispatches = [];
    private readonly Dictionary<CustomPipelines, uint> _customBuckets = new(ReferenceEqualityComparer.Instance);
    private readonly List<CustomPipelines> _customByNumber = [];
    private readonly ReloadablePipelines<SkinningPipelines> _skinning;

    private sealed record SkinningPipelines(Pipeline SkinVertices);

    private readonly record struct SkinDispatch(ulong SourceVertices, ulong SkinVertices, ulong JointMatrices, ulong OutputVertices, uint SourceOffset, uint OutputOffset, uint VertexCount, uint JointCount);

    /// <summary>
    /// The frame's instance records (<see cref="Count"/> of them, the first <see cref="Meshes"/> of meshes and the others of terrain), how far toward the sun the boxes of the meshes reach from the camera (negative infinity without any), the buffer the skinning pass writes the skinned vertices into (null when nothing is skinned), and how many instances have a bottom-level acceleration
    /// structure (what a ray can hit).
    /// </summary>
    private readonly record struct FrameInstances(GpuBuffer Buffer, int Count, int Meshes, float TowardSun, GpuBuffer? SkinnedVertices, int RayTracingActive);

    /// <summary>How many instance records <paramref name="placements"/> make: one per mesh instance of each.</summary>
    private static int CountInstances(List<Placement> placements)
    {
        int count = 0;
        foreach (Placement placement in placements)
        {
            count += placement.Model.Nodes.Length;
        }

        return count;
    }

    /// <summary>
    /// Writes one instance per mesh instance of every placement, with its translation relative to the camera (the difference of the double positions is taken first, so a model 10 000 km from the world's origin is as
    /// precise as one at it); their boxes, in the same camera-relative space, are what culling tests. The opaque and masked ones get their range of commands (<see cref="DrawRanges"/>), which is then laid out; the blended
    /// ones are also listed for the CPU to sort. With <paramref name="rayTracing"/> each also gets its bottom-level structure (made under the frame's budget, refitted each frame for a skinned mesh). With
    /// <paramref name="pathTracing"/> what makes the picture goes into <paramref name="pathHash"/>. With a threshold in <paramref name="lod"/> (<see cref="ClusterLodMath.Parameters"/>) the opaque and masked meshes that have levels of detail are
    /// drawn by clusters: those of the levels their distance can choose from are listed in chunks for the cull pass (<see cref="GpuClusterChunk"/>).
    /// </summary>
    private FrameInstances WriteInstances(Frame frame, int slot, List<Placement> placements, int instanceCount, Double3 cameraPosition, bool rayTracing, bool pathTracing, LodChoice lod, Vector3 toSun, ref PathTraceHash pathHash)
    {
        using ProfilerZone zone = Profiler.Zone(s_instancesZone);
        GpuBuffer instances = InstanceBuffer(frame, slot, instanceCount);
        var destination = (GpuInstance*)instances.Mapped;
        int written = 0;
        float towardSun = float.NegativeInfinity;
        Vector3 sunAxis = Vector3.Abs(toSun);
        _blendDraws.Clear();
        _ranges.Clear();
        _clusterChunks.Clear();
        _customBuckets.Clear();
        _customByNumber.Clear();
        _skinDispatches.Clear();
        uint skinnedVertexCount = 0;
        foreach (Placement placement in placements)
        {
            if (placement.JointMatrices.Length > 0 && placement.Model.IsSkinned)
            {
                foreach (ModelNode node in placement.Model.Nodes)
                {
                    if (node.SkinIndex >= 0)
                    {
                        skinnedVertexCount += node.VertexCount;
                    }
                }
            }
        }

        GpuBuffer? skinnedBuffer = skinnedVertexCount > 0 ? SkinnedVertexBuffer(frame, slot, skinnedVertexCount) : null;
        uint skinnedWriteOffset = 0;
        int rayTracingActive = 0;
        List<GpuMaterialResource?> slotOverrides = _gather.SlotOverrides;
        foreach (Placement placement in placements)
        {
            Double3 fromCamera = placement.Position - cameraPosition;
            bool upright = placement.IsUpright;
            Matrix4x4 orientation = default;
            Matrix4x4 normalOrientation = default;
            if (!upright)
            {
                // The model's own matrices come first, then the placement's scale and rotation: x' = x * node * (S * R). Normals take transpose(inverse(S * R)) = S^-1 * R.
                orientation = Matrix4x4.CreateScale(placement.Scale) * Matrix4x4.CreateFromQuaternion(placement.Rotation);
                Vector3 s = placement.Scale;
                normalOrientation = Matrix4x4.CreateScale(new Vector3(SafeInverse(s.X), SafeInverse(s.Y), SafeInverse(s.Z))) * Matrix4x4.CreateFromQuaternion(placement.Rotation);
            }

            ulong jointAddress = 0;
            uint jointCount = 0;
            bool mirroringJoints = false;
            if (skinnedBuffer is not null && placement.JointMatrices.Length > 0 && placement.Model.IsSkinned)
            {
                ReadOnlySpan<Matrix4x4> joints = placement.JointMatrices.Span;
                jointCount = (uint)joints.Length;
                mirroringJoints = joints[0].GetDeterminant() < 0f; // a skeleton is mirrored as a whole (its root is scaled)
                FrameAllocation jointAlloc = frame.Allocate(joints.Length * sizeof(Matrix4x4), 16);
                joints.CopyTo(new Span<Matrix4x4>(jointAlloc.Memory, joints.Length));
                jointAddress = jointAlloc.Address;
                if (pathTracing)
                {
                    pathHash.Add(MemoryMarshal.AsBytes(joints));
                }
            }

            int nodeIndex = -1;
            foreach (ModelNode node in placement.Model.Nodes)
            {
                nodeIndex++;
                // A slot's own material wins over the one for every slot, which wins over the model's.
                GpuMaterialResource? materialOverride = placement.MaterialFor(node.Material, slotOverrides);
                int index = written++;
                GpuInstance instance = default;
                bool isSkinnedNode = jointAddress != 0 && node.SkinIndex >= 0 && node.VertexCount > 0;
                Vector3 offset = isSkinnedNode ? Vector3.Zero : node.Offset;
                Vector3 boxCenter = node.BoxCenter;
                Vector3 boxExtents = node.BoxExtents;
                if (isSkinnedNode)
                {
                    // Per glTF 2.0 §3.7.3.1, skinned meshes ignore the node's own local transform.
                    instance.World = upright ? Matrix4x4.Identity : orientation;
                    instance.NormalMatrix = upright ? Matrix4x4.Identity : normalOrientation;
                    if (!upright)
                    {
                        boxCenter = Vector3.TransformNormal(boxCenter, orientation);
                        boxExtents = RenderScene.WorldExtents(boxExtents, orientation);
                    }
                }
                else if (upright)
                {
                    instance.World = node.World;
                    instance.NormalMatrix = node.Normal;
                }
                else
                {
                    instance.World = node.World * orientation;
                    instance.NormalMatrix = node.Normal * normalOrientation;
                    offset = Vector3.TransformNormal(offset, orientation);
                    boxCenter = Vector3.TransformNormal(boxCenter, orientation);
                    boxExtents = RenderScene.WorldExtents(boxExtents, orientation);
                }

                instance.World.Translation = (Vector3)(fromCamera + offset);
                ulong verticesAddress;
                if (isSkinnedNode)
                {
                    uint outOffset = skinnedWriteOffset;
                    skinnedWriteOffset += node.VertexCount;
                    instance.VertexOffset = outOffset;
                    verticesAddress = skinnedBuffer!.Address;
                    _skinDispatches.Add(new SkinDispatch(
                        placement.Model.Vertices.Address,
                        placement.Model.SkinVertices!.Address,
                        jointAddress,
                        skinnedBuffer.Address,
                        node.VertexOffset,
                        outOffset,
                        node.VertexCount,
                        jointCount));
                }
                else
                {
                    instance.VertexOffset = node.VertexOffset;
                    verticesAddress = placement.Model.Vertices.Address;
                }

                instance.Material = materialOverride is not null ? 0u : node.Material;
                DrawClass drawClass = materialOverride?.Class ?? node.Class;
                bool doubleSided = materialOverride?.DoubleSided ?? node.DoubleSided;
                bool mirroredSkin = isSkinnedNode && mirroringJoints;
                bool mirrored = instance.World.GetDeterminant() < 0f != mirroredSkin;
                CustomPipelines? custom = materialOverride?.Shader?.Current;
                GpuBuffer materialsBuffer = materialOverride?.Buffer ?? placement.Model.Materials;
                Vector3 center = (Vector3)fromCamera + boxCenter;
                instance.BoxCenter = new Vector4(center, 0f);
                instance.BoxExtents = new Vector4(boxExtents, 0f);
                instance.Vertices = verticesAddress;
                instance.Materials = materialsBuffer.Address;
                instance.FirstIndex = node.FirstIndex;
                instance.IndexCount = node.IndexCount;
                instance.Flags = DrawBuckets.FlagsOf(drawClass, doubleSided, isSkinnedNode) | (mirroredSkin ? GpuInstanceFlags.MirroredSkin : 0u);
                instance.Bucket = DrawBuckets.BucketOf(drawClass, mirrored, doubleSided, CustomShaderNumber(custom));

                // The GPU culls and lists the opaque and masked draws that have something to draw: the instance says which range of commands it goes in. Blended ones are sorted, and drawn, by the CPU. A mesh with
                // levels of detail is drawn by the clusters the cull pass chooses: its range has room for the most it can choose.
                bool ranged = drawClass != DrawClass.Blend && node.IndexCount > 0;
                bool clustered = ranged && lod.Parameters.W > 0f && !node.Lod.IsEmpty && !isSkinnedNode;
                uint clusters = 0;
                if (clustered)
                {
                    instance.Flags |= GpuInstanceFlags.Clustered;
                    clusters = AddClusterChunks((uint)index, node.Lod, instance.World, lod);
                }

                instance.Range = ranged ? _ranges.Add(instance.Bucket, placement.Model.IndexRange.Buffer, clusters) : GpuInstance.NoRange;

                if (rayTracing)
                {
                    instance.Indices = placement.Model.IndexRange.Buffer.Address;
                    if (!isSkinnedNode)
                    {
                        instance.Blas = _rayTracing!.BlasAddress(placement.Model, nodeIndex);
                    }
                    else if (node.IndexCount > 0)
                    {
                        // A skinned mesh's triangles are this frame's skinned vertices: its structure is built from them after the skinning pass, and refitted every frame (RayTracingScene.SkinnedBlasAddress).
                        var skinnedGeometry = new TriangleGeometry(
                            verticesAddress + ((ulong)instance.VertexOffset * (ulong)sizeof(Vertex)),
                            (uint)sizeof(Vertex),
                            node.VertexCount,
                            placement.Model.IndexRange.Buffer.Address + ((ulong)node.FirstIndex * sizeof(uint)),
                            node.IndexCount,
                            node.Class == DrawClass.Opaque);
                        instance.Blas = _rayTracing!.SkinnedBlasAddress(frame, placement.Key, nodeIndex, placement.Model, skinnedGeometry);
                    }

                    if (instance.Blas != 0)
                    {
                        rayTracingActive++;
                    }
                }

                destination[index] = instance;
                if (pathTracing)
                {
                    pathHash.Add((ulong)(materialOverride?.Id ?? placement.Model.Id));
                    pathHash.Add((ulong)placement.Model.Id);
                    pathHash.Add(in instance);
                }

                towardSun = MathF.Max(towardSun, Vector3.Dot(center, toSun) + Vector3.Dot(boxExtents, sunAxis));
                if (drawClass == DrawClass.Blend)
                {
                    _blendDraws.Add(new Draw((uint)index, node.FirstIndex, node.IndexCount, drawClass, doubleSided, center, boxExtents, placement.Model.IndexRange.Buffer, isSkinnedNode, custom, mirrored));
                }
            }
        }

        if (rayTracing)
        {
            rayTracingActive += WriteTerrainInstances(destination + written, cameraPosition, pathTracing, ref pathHash);
        }

        _ranges.Layout();
        if (rayTracing)
        {
            _rayTracing!.EndFrame(frame);
        }

        return new FrameInstances(instances, instanceCount, written, towardSun, skinnedBuffer, rayTracingActive);
    }

    /// <summary>
    /// Lists the clusters of instance <paramref name="instance"/> for the cull pass, a workgroup's to a chunk (<see cref="CullGroupSize"/>), and returns the most that are drawn of them. The levels that none can be drawn of
    /// at the instance's distance are left out, so what a mesh costs follows what is seen of it.
    /// </summary>
    private uint AddClusterChunks(uint instance, in LodClusters lod, in Matrix4x4 world, in LodChoice choice)
    {
        float scale = ClusterLodMath.Scale(world);
        float distance = Vector3.Distance(Vector3.Transform(lod.Center, world), choice.Eye);
        uint most = 0;
        uint first = 0; // of the run of levels that is not listed yet
        uint end = 0;
        foreach (LodLevel level in lod.Levels)
        {
            uint drawn = ClusterLodMath.MostDrawn(level, distance, scale, choice.Parameters);
            if (drawn == 0)
            {
                continue;
            }

            if (level.First != end)
            {
                AddClusterChunks(instance, lod.Address, first, end);
                first = level.First;
            }

            end = level.First + level.Count;
            most += drawn;
        }

        AddClusterChunks(instance, lod.Address, first, end);
        return Math.Clamp(most, 1, lod.Level0);
    }

    private void AddClusterChunks(uint instance, ulong clusters, uint first, uint end)
    {
        for (; first < end; first += CullGroupSize)
        {
            _clusterChunks.Add(new GpuClusterChunk { Clusters = clusters + ((ulong)first * (ulong)sizeof(GpuLodCluster)), Instance = instance, Count = Math.Min(CullGroupSize, end - first) });
        }
    }

    /// <summary>
    /// The skinning pass (when the frame has skinned meshes): each skinned mesh instance's vertices, moved by its joints, into the frame slot's buffer of skinned vertices. Returns the graph's handle of that buffer
    /// (default without), which the passes that draw or trace the skinned meshes read.
    /// </summary>
    private BufferHandle AddSkinningPass(RenderGraph graph, GpuBuffer? skinnedBuffer)
    {
        if (_skinDispatches.Count == 0 || skinnedBuffer is null)
        {
            return default;
        }

        BufferHandle skinnedVertices = graph.ImportBuffer("Skinned vertices", skinnedBuffer, BufferState.ShaderRead, BufferState.ShaderRead);
        graph.AddPass("Skinning", PassType.Compute, pass =>
        {
            pass.Write(skinnedVertices);
            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                recorder.BindPipeline(_skinning.Current.SkinVertices);
                for (int i = 0; i < _skinDispatches.Count; i++)
                {
                    SkinDispatch d = _skinDispatches[i];
                    recorder.PushConstants(new GpuSkinningPush
                    {
                        SourceVertices = d.SourceVertices,
                        SkinVertices = d.SkinVertices,
                        JointMatrices = d.JointMatrices,
                        OutputVertices = d.OutputVertices,
                        SourceOffset = d.SourceOffset,
                        OutputOffset = d.OutputOffset,
                        VertexCount = d.VertexCount,
                        JointCount = d.JointCount,
                    });
                    recorder.Dispatch((d.VertexCount + 63) / 64);
                }
            });
        });

        return skinnedVertices;
    }

    /// <summary>The instance buffer of a frame slot, big enough for <paramref name="count"/> instances. A buffer that is too small goes to <paramref name="frame"/> to be freed when the GPU is done with it.</summary>
    private GpuBuffer InstanceBuffer(Frame frame, int slot, int count)
    {
        ulong needed = (ulong)Math.Max(1, count) * (ulong)sizeof(GpuInstance);
        GpuBuffer? buffer = _instanceBuffers[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            ulong grown = buffer is null ? 0 : buffer.Size + (buffer.Size / 2);
            buffer = _instanceBuffers[slot] = _device.CreateBuffer(Math.Max(needed, Math.Max(grown, 256UL * (ulong)sizeof(GpuInstance))), BufferUsage.Storage, MemoryKind.Upload, $"Instances {slot}");
        }

        return buffer;
    }

    /// <summary>The skinned vertices' buffer of a frame slot, big enough for <paramref name="vertexCount"/> vertices (what a bottom-level structure of a skinned mesh is built from, too).</summary>
    private GpuBuffer SkinnedVertexBuffer(Frame frame, int slot, uint vertexCount)
    {
        ulong needed = (ulong)Math.Max(1u, vertexCount) * (ulong)sizeof(Vertex);
        GpuBuffer? buffer = _skinnedVertices[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            ulong grown = buffer is null ? 0 : buffer.Size + (buffer.Size / 2);
            buffer = _skinnedVertices[slot] = _device.CreateBuffer(Math.Max(needed, Math.Max(grown, 1024UL * (ulong)sizeof(Vertex))), BufferUsage.Storage | BufferUsage.AccelerationStructureInput, MemoryKind.DeviceLocal, $"Skinned vertices {slot}");
        }

        return buffer;
    }

    /// <summary>1 / <paramref name="scale"/>, kept finite for a scale of zero (a flattened object has no meaningful normal anyway).</summary>
    private static float SafeInverse(float scale) => 1f / (MathF.Abs(scale) < 1e-6f ? (scale < 0f ? -1e-6f : 1e-6f) : scale);

    /// <summary>The number of a custom shader's pipelines among those the frame uses (<see cref="DrawBuckets.BucketOf"/>): 0 for a draw without one, then 1, 2, ... in the order the frame meets them.</summary>
    private uint CustomShaderNumber(CustomPipelines? custom)
    {
        if (custom is null)
        {
            return 0;
        }

        if (!_customBuckets.TryGetValue(custom, out uint number))
        {
            number = (uint)_customBuckets.Count + 1;
            _customBuckets[custom] = number;
            _customByNumber.Add(custom);
        }

        return number;
    }
}
