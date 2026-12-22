using System;
using System.Threading;

namespace Weft.Graphics;

/// <summary>Whether an acceleration structure holds triangles (bottom level, one per mesh) or instances of bottom-level structures (top level, one per frame).</summary>
public enum AccelerationStructureKind
{
    BottomLevel,
    TopLevel,
}

/// <summary>
/// The triangles of one bottom-level acceleration structure, read where they already are: positions are three 32-bit floats at the start of each vertex (the engine's vertex starts with its position), indices
/// are 32-bit. The addresses are those of the first vertex and the first index to use (a mesh in a shared buffer starts part of the way in).
/// </summary>
/// <param name="VertexAddress">The device address of the first vertex's position.</param>
/// <param name="VertexStride">The bytes from one vertex to the next.</param>
/// <param name="VertexCount">How many vertices the indices may refer to.</param>
/// <param name="IndexAddress">The device address of the first index (four-byte aligned); the indices count from <paramref name="VertexAddress"/>.</param>
/// <param name="IndexCount">The number of indices: three to a triangle.</param>
/// <param name="Opaque">Every hit is final. Without it a ray query offers each triangle it meets as a candidate, which the shader accepts or rejects (alpha testing).</param>
public readonly record struct TriangleGeometry(ulong VertexAddress, uint VertexStride, uint VertexCount, ulong IndexAddress, uint IndexCount, bool Opaque);

/// <summary>One bottom-level structure to build: its triangles, and where the build may use scratch memory.</summary>
/// <param name="Structure">The structure made by <see cref="GraphicsDevice.CreateBlas"/> for the same geometry.</param>
/// <param name="Geometry">The triangles.</param>
/// <param name="ScratchAddress">The device address of <see cref="AccelerationStructure.BuildScratchBytes"/> bytes of a storage buffer (<see cref="AccelerationStructure.UpdateScratchBytes"/> for an update), a multiple of <see cref="GraphicsDevice.AccelerationStructureScratchAlignment"/>; builds in one call need separate ranges.</param>
/// <param name="Update">Refit the structure in place from the new positions of the same triangles (the structure was made with <c>allowUpdate</c> and built once before, and <paramref name="Geometry"/> has the same triangle count) instead of building it from scratch: much cheaper, and the quality of the tree degrades the further the vertices move from the shape it was built for, so rebuild now and then.</param>
public readonly record struct BlasBuild(AccelerationStructure Structure, TriangleGeometry Geometry, ulong ScratchAddress, bool Update = false);

/// <summary>
/// A ray tracing acceleration structure: the memory the GPU searches rays in. A bottom-level one is built from the triangles of a mesh and kept as long as the mesh lives; a top-level one is built every frame from
/// instances (a transform, a mask and the address of a bottom-level structure each) and is what a shader traces against. Only on a device with <see cref="GraphicsDevice.SupportsRayQuery"/>. It is built by the
/// commands of a <see cref="CommandRecorder"/> and freed by <see cref="Dispose"/> once no frame in flight uses it.
/// </summary>
public abstract class AccelerationStructure : IDisposable
{
    /// <summary>The bytes of one instance record of a top-level structure (<c>VkAccelerationStructureInstanceKHR</c>: a 3x4 transform, custom index and mask, flags, and the address of the bottom-level structure).</summary>
    public const int InstanceBytes = 64;

    private readonly GraphicsDevice _device;
    private int _disposed;

    protected AccelerationStructure(GraphicsDevice device, AccelerationStructureKind kind, ulong sizeBytes, ulong buildScratchBytes, ulong updateScratchBytes = 0)
    {
        _device = device;
        Kind = kind;
        SizeBytes = sizeBytes;
        BuildScratchBytes = buildScratchBytes;
        UpdateScratchBytes = updateScratchBytes;
        device.TrackAccelerationStructure(1, (long)sizeBytes);
    }

    public AccelerationStructureKind Kind { get; }

    /// <summary>The bytes of the structure's own memory.</summary>
    public ulong SizeBytes { get; }

    /// <summary>The scratch memory a build needs (at most, for a top-level one made for a number of instances).</summary>
    public ulong BuildScratchBytes { get; }

    /// <summary>The scratch memory a refit (<see cref="BlasBuild.Update"/>) needs; 0 for a structure that was not made to be updated.</summary>
    public ulong UpdateScratchBytes { get; }

    /// <summary>Whether the structure can be refitted in place (<see cref="BlasBuild.Update"/>): it was made with <c>allowUpdate</c>.</summary>
    public bool AllowsUpdate => UpdateScratchBytes != 0;

    /// <summary>The address instances of a top-level structure (and shaders that trace against a top-level one) refer to it by: not the address of <see cref="Storage"/>.</summary>
    public abstract ulong Address { get; }

    /// <summary>The buffer that holds the structure: what a render graph imports (in <see cref="BufferState.AccelerationStructureWrite"/> while it is built, <see cref="BufferState.AccelerationStructureRead"/> after) to order the passes that build and trace.</summary>
    public abstract GpuBuffer Storage { get; }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _device.TrackAccelerationStructure(-1, -(long)SizeBytes);
            Release();
        }
    }

    protected abstract void Release();
}
