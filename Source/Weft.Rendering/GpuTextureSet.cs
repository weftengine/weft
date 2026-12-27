using System;
using System.Collections.Generic;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// The textures of a model or a material on the GPU: each one streamed (<see cref="TextureStreamer"/>, which then owns its image and slot) or uploaded whole, and the sampler each needs
/// (<see cref="TextureSamplers"/>, shared by the device), with their bindless slots. <see cref="Images"/>, <see cref="Samplers"/> and <see cref="Streamed"/> are indexed like the textures, which is how a material refers to them.
/// </summary>
internal sealed class GpuTextureSet
{
    private readonly GraphicsDevice _device;
    private readonly List<GpuImage> _images = [];
    private readonly List<uint> _imageSlots = [];
    private readonly DeviceShared<TextureSamplers>? _samplers;
    private readonly List<StreamedTexture> _streamed = [];
    private readonly IReadOnlyList<MaterialTexture> _shared = [];

    /// <param name="device">The device.</param>
    /// <param name="textures">The textures.</param>
    /// <param name="quality">The texture quality: the levels above the one it allows are not uploaded.</param>
    /// <param name="streamer">The streamer the textures that can be streamed go to; null uploads every texture whole.</param>
    /// <param name="instrumented">Whether the forward pass records the levels the streamed textures are sampled at (<see cref="TextureStreamer.TryCreate"/>).</param>
    public GpuTextureSet(GraphicsDevice device, IReadOnlyList<TextureData> textures, TextureQuality quality, TextureStreamer? streamer, bool instrumented)
    {
        _device = device;
        _samplers = DeviceShared<TextureSamplers>.Acquire(device, static d => new TextureSamplers(d));
        Images = new uint[textures.Count];
        Samplers = new uint[textures.Count];
        Streamed = new StreamedTexture?[textures.Count];
        try
        {
            for (int i = 0; i < textures.Count; i++)
            {
                TextureData texture = textures[i];
                if (streamer?.TryCreate(texture, quality, instrumented: instrumented) is { } streamed)
                {
                    Streamed[i] = streamed;
                    _streamed.Add(streamed);
                    Images[i] = streamed.Slot;
                }
                else
                {
                    GpuImage image = GpuTextureUpload.Upload(device, texture, quality);
                    _images.Add(image);
                    Images[i] = device.Bindless.AddSampledImage(image);
                    _imageSlots.Add(Images[i]);
                }

                Samplers[i] = _samplers.Value.SlotOf(texture.Sampler);
            }
        }
        catch
        {
            ReleaseStreamed(null); // no frame has seen what was made so far
            Free();
            throw;
        }
    }

    /// <summary>A set of textures that other materials have too, on the GPU already: it holds them (the caller's hold passes to it) and lets go of them in <see cref="Free"/>.</summary>
    public GpuTextureSet(GraphicsDevice device, IReadOnlyList<MaterialTexture> shared)
    {
        _device = device;
        _shared = shared;
        Images = new uint[shared.Count];
        Samplers = new uint[shared.Count];
        Streamed = new StreamedTexture?[shared.Count];
        for (int i = 0; i < shared.Count; i++)
        {
            GpuTextureSet texture = shared[i].Gpu!;
            Streamed[i] = texture.Streamed[0];
            Images[i] = Streamed[i]?.Slot ?? texture.Images[0]; // the slot it has now: it may have streamed since it was made
            Samplers[i] = texture.Samplers[0];
        }
    }

    /// <summary>The bindless slot of each texture's image (a streamed texture's slot when it was made: it changes, and the streamer writes it again where the material registered it).</summary>
    public uint[] Images { get; }

    /// <summary>The bindless slot of each texture's sampler.</summary>
    public uint[] Samplers { get; }

    /// <summary>Each texture's streamed texture, null for one uploaded whole.</summary>
    public StreamedTexture?[] Streamed { get; }

    /// <summary>Whether some texture of its own is streamed.</summary>
    public bool HasStreamed => _streamed.Count > 0;

    /// <summary>
    /// Takes the streamed textures from the streamer at once; their images and slots are freed through <paramref name="retire"/> once the frames in flight have finished, or now with null (the GPU is done with them).
    /// </summary>
    public void ReleaseStreamed(Action<IDisposable>? retire)
    {
        foreach (StreamedTexture texture in _streamed)
        {
            texture.Owner.Release(texture, retire);
        }
    }

    /// <summary>Frees the images uploaded whole and their slots, and gives up the samplers and the textures it shares: the GPU must be done with them.</summary>
    public void Free()
    {
        foreach (uint slot in _imageSlots)
        {
            _device.Bindless.RemoveSampledImage(slot);
        }

        _images.ForEach(i => i.Dispose());
        _samplers?.Dispose();
        foreach (MaterialTexture texture in _shared)
        {
            texture.Release();
        }
    }
}
