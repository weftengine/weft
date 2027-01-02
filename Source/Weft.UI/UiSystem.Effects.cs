using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Core.Logging;
using Weft.Native.RmlUi;

namespace Weft.UI;

/// <summary>A filter RmlUi compiled (a blur, a drop shadow, a color transform), or a mask image: kept here so that it exists whether or not a renderer does.</summary>
internal sealed record UiFilter(ArFilterKind Kind, float Sigma, Vector2 Offset, Vector4 Color, float[] Matrix, int MaskLayer = -1);

/// <summary>A gradient RmlUi compiled: the shape and the stops.</summary>
internal sealed record UiShader(ArShaderKind Kind, Vector2 P0, Vector2 P1, Vector2 Center, Vector2 Radius, float Angle, bool Repeating, (Vector4 Color, float Position)[] Stops);

public sealed unsafe partial class UiSystem
{
    internal readonly Dictionary<ulong, UiFilter> _filters = [];
    internal readonly Dictionary<ulong, UiShader> _shaders = [];
    internal ulong _nextEffect = 1;
    internal ulong _nextLayer = 1;

    internal UiFilter? FilterOf(ulong handle) => _filters.GetValueOrDefault(handle);

    internal UiShader? ShaderOf(ulong handle) => _shaders.GetValueOrDefault(handle);

    internal ulong AddFilter(UiFilter filter)
    {
        ulong handle = _nextEffect++;
        _filters[handle] = filter;
        return handle;
    }
}
