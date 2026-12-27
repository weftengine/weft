using System;
using System.Collections.Generic;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// The textures of a model or a material on the GPU: each one streamed (<see cref="TextureStreamer"/>, which then owns its image and slot) or uploaded whole, and the samplers they need (one per distinct
/// <see cref="SamplerData"/>), with their bindless slots. <see cref="Images"/>, <see cref="Samplers"/> and <see cref="Streamed"/> are indexed like the textures, which is how a material refers to them.
/// </summary>
internal sealed class GpuTextureSet
{
    private readonly GraphicsDevice _device;
    private readonly List<GpuImage> _images = [];
    private readonly List<GpuSampler> _samplers = [];
    private readonly List<uint> _imageSlots = [];
    private readonly List<uint> _samplerSlots = [];
    private readonly List<StreamedTexture> _streamed = [];

    /// <param name="device">The device.</param>
    /// <param name="textures">The textures.</param>
    /// <param name="quality">The texture quality: the levels above the one it allows are not uploaded.</param>
    /// <param name="streamer">The streamer the textures that can be streamed go to; null uploads every texture whole.</param>
    /// <param name="instrumented">Whether the forward pass records the levels the streamed textures are sampled at (<see cref="TextureStreamer.TryCreate"/>).</param>
    public GpuTextureSet(GraphicsDevice device, IReadOnlyList<TextureData> textures, TextureQuality quality, TextureStreamer? streamer, bool instrumented)
    {
        _device = device;
        Images = new uint[textures.Count];
        Samplers = new uint[textures.Count];
        Streamed = new StreamedTexture?[textures.Count];
        try
        {
            var samplerBySettings = new Dictionary<SamplerData, uint>();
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

                if (!samplerBySettings.TryGetValue(texture.Sampler, out uint slot))
                {
                    GpuSampler sampler = GpuModel.CreateSampler(device, texture.Sampler);
                    _samplers.Add(sampler);
                    slot = device.Bindless.AddSampler(sampler);
                    _samplerSlots.Add(slot);
                    samplerBySettings[texture.Sampler] = slot;
                }

                Samplers[i] = slot;
            }
        }
        catch
        {
            ReleaseStreamed(null); // no frame has seen what was made so far
            Free();
            throw;
        }
    }

    /// <summary>The bindless slot of each texture's image (a streamed texture's slot when it was made: it changes, and the streamer writes it again where the material registered it).</summary>
    public uint[] Images { get; }

    /// <summary>The bindless slot of each texture's sampler.</summary>
    public uint[] Samplers { get; }

    /// <summary>Each texture's streamed texture, null for one uploaded whole.</summary>
    public StreamedTexture?[] Streamed { get; }

    /// <summary>Whether some texture is streamed.</summary>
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

    /// <summary>Frees the images uploaded whole, the samplers and their slots: the GPU must be done with them.</summary>
    public void Free()
    {
        foreach (uint slot in _imageSlots)
        {
            _device.Bindless.RemoveSampledImage(slot);
        }

        foreach (uint slot in _samplerSlots)
        {
            _device.Bindless.RemoveSampler(slot);
        }

        _images.ForEach(i => i.Dispose());
        _samplers.ForEach(s => s.Dispose());
    }
}
