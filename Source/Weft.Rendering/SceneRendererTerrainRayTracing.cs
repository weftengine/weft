using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The terrains' share of ray tracing (Docs/engine/terrain.md): the tiles of <see cref="TerrainRayTracing"/> kept up to date while the frame traces rays, their instances in the top-level structure, and the bake
/// of the colour map a hit is shaded with.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private TerrainRayTracing? _terrainRayTracing;
    private readonly OnDemandPipelines<TerrainColorPipelines> _terrainColorPipelines = new("Terrain: the shader of the colour map did not build, ray tracing does not see terrains");

    private sealed record TerrainColorPipelines(Pipeline Bake);

    /// <summary>The terrains' ray tracing state, null while no frame traces rays (tests).</summary>
    internal TerrainRayTracing? TerrainRayTracing => _terrainRayTracing;

    private bool EnsureTerrainColorPipelines() => _terrainColorPipelines.TryEnsure(() => new ReloadablePipelines<TerrainColorPipelines>(_shaders, "Terrain colour map pipeline", ["shaders://terrain_colormap.slang"], scope =>
    {
        CompiledShader bake = _shaders.Load("shaders://terrain_colormap.slang", backend: _device.ShaderBackend);
        return new TerrainColorPipelines(scope.Add(_device.CreateComputePipeline(bake.Code("bakeTerrainColor"), "Terrain colour map")));
    }));

    // Brings the tiles of the frame's terrains up to date and returns how many instances they are.
    private int PrepareTerrainRayTracing(Frame frame, bool rayTracing)
    {
        if (!rayTracing || _gather.Terrains.Count == 0 || !EnsureTerrainColorPipelines())
        {
            ReleaseTerrainRayTracing(frame);
            return 0;
        }

        _terrainRayTracing ??= new TerrainRayTracing(_device, _linearClampSamplerIndex);
        _terrainRayTracing.Prepare(frame, _rayTracing!, _gather.Terrains);
        return _terrainRayTracing.Instances.Count;
    }

    private void ReleaseTerrainRayTracing(Frame frame)
    {
        if (_terrainRayTracing is { } state)
        {
            frame.Defer(state);
            _terrainRayTracing = null;
        }
    }

    // One instance for each tile that has a structure, written after the meshes'. Returns how many.
    private int WriteTerrainInstances(GpuInstance* destination, Double3 cameraPosition, bool pathTracing, ref PathTraceHash pathHash)
    {
        if (_terrainRayTracing is not { } state)
        {
            return 0;
        }

        for (int i = 0; i < state.Instances.Count; i++)
        {
            TerrainTileInstance tile = state.Instances[i];
            GpuInstance instance = default;
            instance.World = Matrix4x4.CreateTranslation(tile.Position.RelativeTo(cameraPosition));
            instance.NormalMatrix = Matrix4x4.Identity;
            instance.Vertices = tile.Vertices;
            instance.Indices = tile.Indices;
            instance.Materials = tile.Material;
            instance.IndexCount = tile.IndexCount;
            instance.Flags = DrawBuckets.FlagsOf(DrawClass.Opaque, doubleSided: true, skinned: false) | (tile.CastsShadows ? 0u : GpuInstanceFlags.NoShadow);
            instance.Range = GpuInstance.NoRange;
            instance.Blas = tile.Blas;
            destination[i] = instance;
            if (pathTracing)
            {
                pathHash.Add((ulong)tile.Revision);
                pathHash.Add(in instance);
            }
        }

        return state.Instances.Count;
    }

    // The colour maps of the terrains that traced frames see, baked again when the paint or the layers changed. Recorded into the frame's commands, before the passes that trace.
    private void BakeTerrainColors(Frame frame, Double3 cameraPosition, bool pathTracing)
    {
        if (_terrainRayTracing is not { } state)
        {
            return;
        }

        foreach (TerrainPlacement terrain in _gather.Terrains)
        {
            TerrainData data = terrain.Data;
            GpuTerrain gpu = pathTracing || !_terrainPipelines.IsMade ? TerrainMapsFor(frame, data) : _gpuTerrains[data];
            var layers = new System.HashCode();
            for (int layer = 0; layer < data.Asset.Layers.Count; layer++)
            {
                layers.Add(_gather.TerrainLayers[terrain.LayerStart + layer]?.Id ?? 0);
            }

            if (state.NeedsColorBake(data, layers.ToHashCode()))
            {
                ulong draw = WriteTerrainDraw(frame, gpu, data, terrain, terrain.Position.RelativeTo(cameraPosition), TerrainSelector.DefaultRangeScale);
                state.BakeColor(frame, data, _terrainColorPipelines.Current.Bake, draw);
            }
        }
    }
}
