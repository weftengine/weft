using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Environments;
using Weft.Core.Numerics;

namespace Weft.Rendering;

/// <summary>One mesh instance, ready to draw: which instance record to read, which indices of its model to draw, and where it is (an offset from the camera, to sort blended draws). <c>Custom</c> is the pipelines of its material's custom shader, when it has one that is built: each pass picks its own from them.</summary>
internal readonly record struct Draw(uint Instance, uint FirstIndex, uint IndexCount, DrawClass Class, bool DoubleSided, Vector3 Center, Vector3 Extents, GpuModel Model, Weft.Graphics.GpuBuffer MaterialsBuffer, ulong VerticesAddress, bool IsSkinned = false, CustomPipelines? Custom = null);

/// <summary>One placement of a model in the world: where it is, in double precision, and how it is turned and scaled.</summary>
internal readonly record struct Placement(GpuModel Model, Double3 Position, Quaternion Rotation, Vector3 Scale, GpuMaterialResource? MaterialOverride = null, ReadOnlyMemory<Matrix4x4> JointMatrices = default)
{
    public bool IsUpright => Rotation == Quaternion.Identity && Scale == Vector3.One;
}

/// <summary>What a source of renderable things hands the renderer for one frame. Lights are already offsets from the camera. The lists are reused between frames.</summary>
internal sealed class SceneGather
{
    public List<Placement> Placements { get; } = [];

    public List<GpuLight> Lights { get; } = [];

    /// <summary>Whether each entry in <see cref="Lights"/> casts shadows.</summary>
    public List<bool> LightCastsShadows { get; } = [];

    /// <summary>The direction toward the sun (unit length), and its color times illuminance.</summary>
    public Vector3 SunDirection { get; set; }

    public Vector3 SunColor { get; set; }

    /// <summary>Whether the directional sun light casts shadows.</summary>
    public bool SunCastsShadows { get; set; }

    public Vector3 AmbientSky { get; set; }

    public Vector3 AmbientGround { get; set; }

    /// <summary>The sky, or null for none; <see cref="SkyMap"/> is its environment map when it is one.</summary>
    public SkyEnvironment? Sky { get; set; }

    public EnvironmentData? SkyMap { get; set; }

    public void Clear()
    {
        Placements.Clear();
        Lights.Clear();
        LightCastsShadows.Clear();
        SunCastsShadows = false;
        Sky = null;
        SkyMap = null;
    }
}

/// <summary>Something the renderer can draw: a <see cref="RenderScene"/> (one model) or a <see cref="RenderWorld"/> (the entities of an ECS world).</summary>
internal interface IRenderSource
{
    /// <summary>Fills <paramref name="into"/> with the frame's placements and lights, seen from <paramref name="camera"/>.</summary>
    void Gather(SceneGather into, Double3 camera);
}
