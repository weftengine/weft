using System;
using Weft.Native.Metal;
using MtlSampler = Weft.Native.Metal.Sampler;

namespace Weft.Graphics.Metal;

public sealed unsafe class MetalSampler : GpuSampler
{
    private MtlSampler* _handle;

    internal MetalSampler(MetalDevice device, in SamplerDescription description)
    {
        if (description.Reduction != SamplerReduction.WeightedAverage)
        {
            throw new MetalException($"Metal has no min/max samplers: a {description.Reduction} sampler cannot be made. Check GraphicsDevice.SupportsSamplerFilterMinMax.");
        }

        var desc = new SamplerDesc
        {
            Filter = (int)description.Filter,
            MipFilter = (int)description.MipmapMode,
            AddressMode = (int)description.AddressMode,
            AddressModeV = (int)(description.AddressModeV ?? description.AddressMode),
            MaxAnisotropy = description.MaxAnisotropy > 1f ? (int)Math.Min(description.MaxAnisotropy, device.MaxSamplerAnisotropy) : 1,
            Compare = description.Compare ? 1 : 0,
        };
        _handle = Mtl.SamplerCreate(device.Handle, &desc);
        if (_handle is null)
        {
            throw new MetalException("The Metal device could not make a sampler.");
        }
    }

    internal ulong ResourceId => Mtl.SamplerResourceId(_handle);

    public override void Dispose()
    {
        if (_handle is not null)
        {
            Mtl.Release(_handle);
            _handle = null;
        }
    }
}
