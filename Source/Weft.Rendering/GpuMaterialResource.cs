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
    private readonly List<GpuImage> _images = [];
    private readonly List<GpuSampler> _samplers = [];
    private readonly List<uint> _imageSlots = [];
    private readonly List<uint> _samplerSlots = [];
    private readonly List<StreamedTexture> _streamed = [];
    private bool _disposed;

    internal GpuMaterialResource(
        GraphicsDevice device,
        MaterialData material,
        IReadOnlyList<TextureData>? textures = null,
        TextureQuality quality = TextureQuality.High,
        CustomShader? shader = null,
        TextureStreamer? streamer = null)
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

        int count = textures?.Count ?? 0;
        uint[] imageIndex = new uint[count];
        uint[] samplerIndex = new uint[count];
        var streamedTextures = new StreamedTexture?[count];
        var samplerBySettings = new Dictionary<SamplerData, uint>();

        for (int i = 0; i < count; i++)
        {
            TextureData texture = textures![i];
            if (streamer?.TryCreate(texture, quality, instrumented: shader is null) is { } streamedTexture)
            {
                streamedTextures[i] = streamedTexture;
                _streamed.Add(streamedTexture);
                imageIndex[i] = streamedTexture.Slot;
            }
            else
            {
                GpuImage image = GpuTextureUpload.Upload(device, texture, quality);
                _images.Add(image);
                imageIndex[i] = device.Bindless.AddSampledImage(image);
                _imageSlots.Add(imageIndex[i]);
            }

            if (!samplerBySettings.TryGetValue(texture.Sampler, out uint slot))
            {
                GpuSampler gpuSampler = GpuModel.CreateSampler(device, texture.Sampler);
                _samplers.Add(gpuSampler);
                slot = device.Bindless.AddSampler(gpuSampler);
                _samplerSlots.Add(slot);
                samplerBySettings[texture.Sampler] = slot;
            }

            samplerIndex[i] = slot;
        }

        GpuMaterial gpuMaterial = GpuModel.MakeMaterial(material, imageIndex, samplerIndex, streamedTextures);
        Buffer = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref gpuMaterial, 1)), BufferUsage.Storage, $"Material {material.Name}");
        Uses = StreamedUse.Register(material, streamedTextures, Buffer, 0);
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
        foreach (uint slot in _imageSlots)
        {
            _device.Bindless.RemoveSampledImage(slot);
        }

        foreach (uint slot in _samplerSlots)
        {
            _device.Bindless.RemoveSampler(slot);
        }

        foreach (StreamedTexture texture in _streamed)
        {
            texture.Owner.Release(texture);
        }

        foreach (GpuImage image in _images)
        {
            image.Dispose();
        }

        foreach (GpuSampler sampler in _samplers)
        {
            sampler.Dispose();
        }

        Buffer.Dispose();
        Shader?.Release();
    }
}
