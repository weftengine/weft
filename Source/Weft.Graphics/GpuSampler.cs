using System;

namespace Weft.Graphics;

/// <summary>What a sampler does. <see cref="Reduction"/> other than the average needs <see cref="GraphicsDevice.SupportsSamplerFilterMinMax"/> and is not combined with <see cref="Compare"/>. <see cref="AddressModeV"/> is for a texture that wraps another way across its height; null is as <see cref="AddressMode"/>.</summary>
public readonly record struct SamplerDescription(
    Filter Filter = Filter.Linear,
    MipmapMode MipmapMode = MipmapMode.Linear,
    AddressMode AddressMode = AddressMode.Repeat,
    float MaxAnisotropy = 1f,
    bool Compare = false,
    SamplerReduction Reduction = SamplerReduction.WeightedAverage,
    AddressMode? AddressModeV = null)
{
    public static SamplerDescription LinearRepeat { get; } = new(MaxAnisotropy: 8f);

    public static SamplerDescription LinearClamp { get; } = new(AddressMode: AddressMode.ClampToEdge);

    public static SamplerDescription NearestClamp { get; } = new(Filter.Nearest, MipmapMode.Nearest, AddressMode.ClampToEdge);

    /// <summary>Clamped, nearest between mips, with the minimum or maximum of the filter footprint instead of its average (needs <see cref="GraphicsDevice.SupportsSamplerFilterMinMax"/>).</summary>
    public static SamplerDescription MinMax(SamplerReduction reduction) => new(MipmapMode: MipmapMode.Nearest, AddressMode: AddressMode.ClampToEdge, Reduction: reduction);

    /// <summary>Depth comparison (shadow maps): returns how much of a texel passes <c>reference &gt;= depth</c>.</summary>
    public static SamplerDescription Shadow { get; } = new(AddressMode: AddressMode.ClampToEdge, Compare: true);
}

public abstract class GpuSampler : IDisposable
{
    public abstract void Dispose();
}
