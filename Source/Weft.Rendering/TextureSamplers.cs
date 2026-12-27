using System;
using System.Collections.Generic;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// The samplers of the textures of models and materials on a device, one for each distinct <see cref="SamplerData"/> with its bindless slot: there are few ways to sample a texture and only <see cref="BindlessHeap.MaxSamplers"/>
/// slots, so a model does not have its own. They are freed together, with the last texture set (<see cref="DeviceShared{T}"/>).
/// </summary>
internal sealed class TextureSamplers(GraphicsDevice device) : IDisposable
{
    private readonly Dictionary<SamplerData, (GpuSampler Sampler, uint Slot)> _samplers = [];

    /// <summary>The bindless slot of the sampler for <paramref name="settings"/>.</summary>
    public uint SlotOf(SamplerData settings)
    {
        lock (_samplers)
        {
            if (!_samplers.TryGetValue(settings, out (GpuSampler Sampler, uint Slot) made))
            {
                GpuSampler sampler = Create(device, settings);
                made = (sampler, device.Bindless.AddSampler(sampler));
                _samplers[settings] = made;
            }

            return made.Slot;
        }
    }

    public void Dispose()
    {
        foreach ((GpuSampler sampler, uint slot) in _samplers.Values)
        {
            device.Bindless.RemoveSampler(slot);
            sampler.Dispose();
        }
    }

    private static GpuSampler Create(GraphicsDevice device, SamplerData sampler)
    {
        static AddressMode Wrap(TextureWrap w) => w switch
        {
            TextureWrap.ClampToEdge => AddressMode.ClampToEdge,
            TextureWrap.MirroredRepeat => AddressMode.MirroredRepeat,
            _ => AddressMode.Repeat,
        };

        return device.CreateSampler(
            new SamplerDescription(
                sampler.Filter == TextureFilter.Nearest ? Filter.Nearest : Filter.Linear,
                sampler.Mipmaps && sampler.Filter == TextureFilter.Linear ? MipmapMode.Linear : MipmapMode.Nearest,
                Wrap(sampler.WrapU),
                sampler.Filter == TextureFilter.Linear ? TextureStreamPolicy.MaxAnisotropy : 1f,
                AddressModeV: Wrap(sampler.WrapV)),
            "Material sampler");
    }
}
