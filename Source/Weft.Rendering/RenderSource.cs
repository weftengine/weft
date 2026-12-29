using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Environments;
using Weft.Content.Terrain;
using Weft.Core.Numerics;

namespace Weft.Rendering;

/// <summary>
/// One mesh instance, ready to draw: which instance record to read (it has the vertices, the materials and the indices to draw), the index buffer those indices are in, and where it is (an offset from
/// the camera, to sort blended draws). <c>Custom</c> is the pipelines of its material's custom shader, when it has one that is built: each pass picks its own from them.
/// </summary>
internal readonly record struct Draw(uint Instance, uint FirstIndex, uint IndexCount, DrawClass Class, bool DoubleSided, Vector3 Center, Vector3 Extents, Weft.Graphics.GpuBuffer Indices, bool IsSkinned = false, CustomPipelines? Custom = null, bool Mirrored = false);

/// <summary>
/// One placement of a model in the world: where it is, in double precision, and how it is turned and scaled. <c>MaterialOverride</c> replaces every material of the model; the <c>SlotCount</c>
/// entries of <see cref="SceneGather.SlotOverrides"/> from <c>SlotStart</c> replace single ones (entry <c>i</c> is for the model's material <c>i</c>, null for none) and win over it. <c>Key</c> is what tells the placement
/// from the others from one frame to the next (the entity's id): what a skinned mesh's acceleration structure is kept under.
/// </summary>
internal readonly record struct Placement(GpuModel Model, Double3 Position, Quaternion Rotation, Vector3 Scale, GpuMaterialResource? MaterialOverride = null, ReadOnlyMemory<Matrix4x4> JointMatrices = default, int SlotStart = 0, int SlotCount = 0, ulong Key = 0)
{
    public bool IsUpright => Rotation == Quaternion.Identity && Scale == Vector3.One;

    /// <summary>The material to draw a mesh instance that uses the model's material <paramref name="slot"/> with, or null for the model's own: the slot's override, else the one for every slot.</summary>
    public GpuMaterialResource? MaterialFor(uint slot, List<GpuMaterialResource?> slotOverrides) => SlotOverrides.Pick(slot, SlotStart, SlotCount, slotOverrides, MaterialOverride);
}

/// <summary>
/// One terrain to draw: its ground, where its -x/-z corner is (double precision, like a placement's position), and which materials its layers have (<see cref="SceneGather.TerrainLayers"/> from <c>LayerStart</c>, one for each
/// layer of the ground, null for a layer whose material did not load). <c>Key</c> tells it from the other terrains from one frame to the next (the entity's id).
/// </summary>
internal readonly record struct TerrainPlacement(ulong Key, Double3 Position, TerrainData Data, bool CastsShadows, int LayerStart);

/// <summary>Which material a mesh instance is drawn with when there are overrides.</summary>
internal static class SlotOverrides
{
    /// <summary>
    /// The override for <paramref name="slot"/>: entry <c>start + slot</c> of <paramref name="slots"/> when the placement has <paramref name="count"/> entries, it is in them and it is not null;
    /// otherwise <paramref name="all"/> (the override of every slot, null for none).
    /// </summary>
    public static T? Pick<T>(uint slot, int start, int count, IReadOnlyList<T?> slots, T? all)
        where T : class => slot < (uint)count && slots[start + (int)slot] is { } own ? own : all;
}

/// <summary>What a source of renderable things hands the renderer for one frame. Lights are already offsets from the camera. The lists are reused between frames.</summary>
internal sealed class SceneGather
{
    public List<Placement> Placements { get; } = [];

    /// <summary>The per-slot material overrides of the placements (<see cref="Placement.SlotStart"/>): a placement's run is one entry for each material slot it overrides, null where it does not.</summary>
    public List<GpuMaterialResource?> SlotOverrides { get; } = [];

    /// <summary>The terrains of the source (<see cref="Terrain"/> components that are on).</summary>
    public List<TerrainPlacement> Terrains { get; } = [];

    /// <summary>The layers' materials of <see cref="Terrains"/>: a terrain's run starts at <see cref="TerrainPlacement.LayerStart"/> and has one entry for each layer of its ground (null: none, the renderer's grey is used).</summary>
    public List<GpuMaterialResource?> TerrainLayers { get; } = [];

    public List<GpuLight> Lights { get; } = [];

    /// <summary>Whether each entry in <see cref="Lights"/> casts shadows.</summary>
    public List<bool> LightCastsShadows { get; } = [];

    /// <summary>The light probe volumes of the source (all of them: the renderer picks the nearest to the camera).</summary>
    public List<GiVolumeSource> GiVolumes { get; } = [];

    /// <summary>
    /// What every live particle effect instance did since the last frame (<see cref="ParticleSystem.TakeSteps"/>): the source's merged updates, one entry for each instance, also those with nothing to do. <see cref="ParticleSpawns"/>
    /// holds their spawn counts. The renderer plays them on the GPU (<see cref="ParticleRenderer"/>).
    /// </summary>
    public List<ParticleStep> Particles { get; } = [];

    /// <summary>The spawn counts of <see cref="Particles"/>: each step names its own run (<see cref="ParticleStep.SpawnStart"/>, <see cref="ParticleStep.SpawnCount"/>).</summary>
    public List<int> ParticleSpawns { get; } = [];

    /// <summary>
    /// How the renderer gets the texture an emitter names (<see cref="Weft.Content.Effects.EmitterDesc.Texture"/>), made for the compressed formats the device samples: <see cref="EffectLibrary"/> reads it from the game's files. Null (a source that
    /// has no files) draws every emitter with the engine's dot. Called when an effect instance starts, on the renderer's thread.
    /// </summary>
    public Func<Weft.Core.Assets.AssetRef, Weft.Content.TextureCaps, Weft.Content.TextureData?>? ParticleTextures { get; set; }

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

    /// <summary>The fog and the haze of the air, or null for none.</summary>
    public Fog? Fog { get; set; }

    /// <summary>
    /// What a source gave up while gathering that a frame in flight may still use (a model the library gave back): the renderer frees it when the frame it is gathering for has finished (<see cref="Weft.Graphics.Frame.Defer"/>)
    /// and empties the list.
    /// </summary>
    public List<IDisposable> Retired { get; } = [];

    /// <summary>The state of the model library the source drew from, for the overlay (<see cref="RenderStats.Models"/>).</summary>
    public ModelLibraryStats Models { get; set; }

    /// <summary>Who has pictures to show on quads in the world (a game's UI panels), or null.</summary>
    public IScenePanels? Panels { get; set; }

    public void Clear()
    {
        Models = default;
        Placements.Clear();
        SlotOverrides.Clear();
        Terrains.Clear();
        TerrainLayers.Clear();
        Lights.Clear();
        LightCastsShadows.Clear();
        GiVolumes.Clear();
        Particles.Clear();
        ParticleSpawns.Clear();
        ParticleTextures = null;
        SunCastsShadows = false;
        Sky = null;
        SkyMap = null;
        Fog = null;
        Panels = null;
    }
}

/// <summary>Something the renderer can draw: a <see cref="RenderScene"/> (one model) or a <see cref="RenderWorld"/> (the entities of an ECS world).</summary>
internal interface IRenderSource
{
    /// <summary>Fills <paramref name="into"/> with the frame's placements and lights, seen from <paramref name="camera"/>.</summary>
    void Gather(SceneGather into, Double3 camera);
}
