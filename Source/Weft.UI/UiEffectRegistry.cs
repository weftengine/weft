using System.Collections.Generic;
using System.Numerics;
using Weft.Native.RmlUi;

namespace Weft.UI;

/// <summary>A filter RmlUi compiled (a blur, a drop shadow, a color transform), or a mask image: kept here so that it exists whether or not a renderer does.</summary>
internal sealed record UiFilter(ArFilterKind Kind, float Sigma, Vector2 Offset, Vector4 Color, float[] Matrix, int MaskLayer = -1);

/// <summary>A gradient RmlUi compiled: the shape and the stops.</summary>
internal sealed record UiShader(ArShaderKind Kind, Vector2 P0, Vector2 P1, Vector2 Center, Vector2 Radius, float Angle, bool Repeating, (Vector4 Color, float Position)[] Stops);

internal sealed class UiEffectRegistry
{
    public readonly Dictionary<ulong, UiFilter> Filters = [];
    public readonly Dictionary<ulong, UiShader> Shaders = [];
    public ulong NextEffect = 1;
    public ulong NextLayer = 1;

    public UiFilter? FilterOf(ulong handle) => Filters.GetValueOrDefault(handle);

    public UiShader? ShaderOf(ulong handle) => Shaders.GetValueOrDefault(handle);

    public ulong AddFilter(UiFilter filter)
    {
        ulong handle = NextEffect++;
        Filters[handle] = filter;
        return handle;
    }
}
