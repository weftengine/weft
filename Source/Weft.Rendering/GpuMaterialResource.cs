using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// A single material on the GPU: its <see cref="GpuMaterial"/> storage buffer, uploaded textures, samplers, and bindless slots.
/// Used to override a model's material via <see cref="ModelRenderer.Material"/> or <see cref="RenderScene.MaterialOverride"/>.
/// </summary>
public sealed unsafe class GpuMaterialResource : IDisposable
{
    private static long s_nextId;

    /// <summary>A number that is this object's alone for the life of the process: the path tracer tells a model or a material that took the place of another (at the same addresses) from the one it was.</summary>
    internal long Id { get; } = Interlocked.Increment(ref s_nextId);

    private readonly GraphicsDevice _device;
    private readonly GpuTextureSet _textures;
    private bool _disposed;

    /// <param name="device">The device.</param>
    /// <param name="material">The material.</param>
    /// <param name="textures">Its textures, which are the material's from here on (freed with it, and when it cannot be made).</param>
    /// <param name="shader">Its custom shader, or null.</param>
    internal GpuMaterialResource(GraphicsDevice device, MaterialData material, GpuTextureSet textures, CustomShader? shader)
    {
        _device = device;
        Shader = shader;
        Class = material.AlphaMode switch
        {
            AlphaMode.Mask => DrawClass.Mask,
            AlphaMode.Blend => DrawClass.Blend,
            _ => DrawClass.Opaque,
        };
        DoubleSided = material.DoubleSided;

        _textures = textures;
        try
        {
            GpuMaterial gpuMaterial = GpuModel.MakeMaterial(material, _textures.Images, _textures.Samplers, _textures.Streamed);
            Buffer = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref gpuMaterial, 1)), BufferUsage.Storage, $"Material {material.Name}");
            Uses = StreamedUse.Register(material, _textures.Streamed, Buffer, 0);
        }
        catch
        {
            FreeTextures(); // no frame has seen what was made so far
            Buffer?.Dispose();
            throw;
        }
    }

    internal GpuBuffer Buffer { get; }

    /// <summary>The streamed textures the material samples, for the demand the renderer asks of the texture streamer.</summary>
    internal StreamedUse[] Uses { get; }

    internal DrawClass Class { get; }

    internal bool DoubleSided { get; }

    /// <summary>The material's custom shader (held until this is disposed), or null.</summary>
    internal CustomShader? Shader { get; }

    /// <summary>Frees the GPU resources after waiting for the device to finish using them.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _device.WaitIdle();
        DisposeAfterWaitIdle();
    }

    /// <summary>Frees the GPU resources without waiting for the device (the caller has already called <see cref="GraphicsDevice.WaitIdle"/>).</summary>
    internal void DisposeAfterWaitIdle()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FreeTextures();
        Buffer.Dispose();
        Shader?.Release();
    }

    private void FreeTextures()
    {
        foreach (StreamedTexture? streamed in _textures.Streamed)
        {
            streamed?.RemoveReferences(Buffer);
        }

        _textures.ReleaseStreamed(null);
        _textures.Free();
    }
}
