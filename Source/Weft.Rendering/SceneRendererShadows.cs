using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Graphics;
using Weft.Rendering.Graph;

namespace Weft.Rendering;

/// <summary>The shadows' share of <see cref="SceneRenderer"/>: what a frame shadows with maps (the sun's cascades, the local lights' atlas) or with rays, and the passes that draw the maps.</summary>
public sealed unsafe partial class SceneRenderer
{
    /// <summary>
    /// A frame's shadows. The maps: four stabilized cascades for the sun (<see cref="Cascades"/>, empty without), and tiles of an atlas for the closest shadow-casting spot and point lights (<see cref="LocalTiles"/>),
    /// with their records for the shaders. Or, when the frame traces its shadows, no maps: <see cref="SunShadowed"/> and <see cref="TracedLocal"/> say what the rays are traced for.
    /// </summary>
    private readonly record struct ShadowPlan(
        int CascadeSize,
        int AtlasSize,
        int TileSize,
        float Distance,
        bool SunShadowed,
        CascadeData[] Cascades,
        ulong CascadeAddress,
        List<LocalShadowTile> LocalTiles,
        ulong LocalAddress,
        bool TracedLocal)
    {
        /// <summary>Whether the sun's cascades are drawn.</summary>
        public bool HasSunMaps => Cascades.Length > 0;

        /// <summary>Whether the local lights' atlas is drawn.</summary>
        public bool HasLocalMaps => LocalTiles.Count > 0;
    }

    /// <summary>
    /// Decides the frame's shadows and writes their records: the cascades fit the camera's view out to the shadow distance (and reach back to the furthest draw toward the sun); the local lights get their tiles closest
    /// first, as many as the atlas and the cull pass's views have room for (<see cref="DrawRanges.LocalViewBudget"/>). With <paramref name="traced"/> (ray-traced shadows, or the path tracer) there are no maps: every light
    /// that casts a shadow is traced. Sets each light's <c>Spot.Z</c>: its first tile, 0 for a traced light, -1 for none (forward.slang, pathtrace.slang).
    /// </summary>
    private ShadowPlan PlanShadows(Frame frame, RenderSettings settings, Camera camera, float aspect, Vector3 toSun, Vector3 sunColor, bool traced, GpuLight* lights, int lightCount)
    {
        int csmSize = Math.Clamp(settings.ShadowMapSize, 128, 8192);
        int atlasSize = Math.Clamp(settings.LocalShadowAtlasSize, 128, 8192);
        int tileSize = Math.Clamp(settings.LocalShadowTileSize, 64, atlasSize);
        float distance = MathF.Max(settings.ShadowDistance, camera.Near + 1f);
        bool sunShadowed = settings.Shadows && _gather.SunCastsShadows && sunColor.LengthSquared() > 0f;

        CascadeData[] cascades = [];
        ulong cascadeAddress = 0;
        if (sunShadowed && !traced)
        {
            float sceneMaxLightZ = float.NegativeInfinity;
            foreach (Draw draw in _allDraws)
            {
                float extentAlongSun = (MathF.Abs(toSun.X) * draw.Extents.X) + (MathF.Abs(toSun.Y) * draw.Extents.Y) + (MathF.Abs(toSun.Z) * draw.Extents.Z);
                sceneMaxLightZ = MathF.Max(sceneMaxLightZ, Vector3.Dot(draw.Center, toSun) + extentAlongSun);
            }

            sceneMaxLightZ = MathF.Max(sceneMaxLightZ, TerrainMaxLightZ(camera.Position, toSun));
            if (float.IsNegativeInfinity(sceneMaxLightZ))
            {
                sceneMaxLightZ = 0f;
            }

            Span<float> splits = stackalloc float[ShadowMath.CascadeCount + 1];
            ShadowMath.ComputeSplitDistances(camera.Near, distance, settings.ShadowSplitLambda, splits);
            cascades = new CascadeData[ShadowMath.CascadeCount];
            FrameAllocation cascadeMemory = frame.Allocate(ShadowMath.CascadeCount * sizeof(GpuShadowCascade), 16);
            var gpuCascades = (GpuShadowCascade*)cascadeMemory.Memory;
            for (int c = 0; c < ShadowMath.CascadeCount; c++)
            {
                CascadeData cascade = ShadowMath.ComputeDirectionalCascade(camera, aspect, toSun, splits[c], splits[c + 1], csmSize, sceneMaxLightZ);
                cascades[c] = cascade;

                // A cascade reaches up to the caster furthest toward the sun, so its depth is as long as the world is high there. The bias is a part of what the cascade covers: it stays the same length whatever stands far away.
                float depthBias = settings.ShadowDepthBias * (cascade.Right - cascade.Left) / (cascade.ZMax - cascade.ZMin);
                gpuCascades[c] = new GpuShadowCascade
                {
                    ViewProj = cascade.ViewProj,
                    Params = new Vector4(cascade.SplitFar, cascade.WorldTexelSize, settings.ShadowNormalBias, depthBias),
                };
            }

            cascadeAddress = cascadeMemory.Address;
        }

        List<LocalShadowTile> tiles = [];
        ulong localAddress = 0;
        bool tracedLocal = false;
        if (traced)
        {
            // There is no atlas to win a tile of.
            for (int i = 0; i < lightCount; i++)
            {
                bool casts = _gather.LightCastsShadows[i];
                lights[i].Spot.Z = casts ? 0f : -1f;
                tracedLocal |= casts;
            }
        }
        else if (settings.Shadows && lightCount > 0)
        {
            Span<int> baseTiles = stackalloc int[lightCount];

            // Every light that has tiles has a view of commands in the cull pass: the frame's instances make the commands of a view many, so the closest lights get theirs and the others no shadow (DrawRanges.MaxCommands).
            // The camera has a second view when what it hides is tested again.
            int maxShadowLights = _ranges.LocalViewBudget(1 + cascades.Length + (settings.OcclusionCulling && settings.CullDraws ? 1 : 0));
            tiles = ShadowMath.AllocateLocalShadowTiles(_gather.Lights, _gather.LightCastsShadows, lightCount, atlasSize, tileSize, baseTiles, maxShadowLights);
            for (int i = 0; i < lightCount; i++)
            {
                lights[i].Spot.Z = baseTiles[i] >= 0 ? baseTiles[i] : -1f;
            }

            WarnOfLightsWithoutRoom(maxShadowLights, baseTiles);
            if (tiles.Count > 0)
            {
                FrameAllocation localMemory = frame.Allocate(tiles.Count * sizeof(GpuLocalShadow), 16);
                var gpuLocal = (GpuLocalShadow*)localMemory.Memory;
                for (int t = 0; t < tiles.Count; t++)
                {
                    LocalShadowTile tile = tiles[t];
                    bool isPoint = lights[tile.LightIndex].ColorType.W <= 0.5f;
                    gpuLocal[t] = new GpuLocalShadow
                    {
                        ViewProj = tile.ViewProj,
                        AtlasRect = tile.AtlasRect,
                        Params = new Vector4(tile.WorldTexelScale, settings.ShadowNormalBias, settings.ShadowDepthBias, isPoint ? 1f : 0f),
                    };
                }

                localAddress = localMemory.Address;
            }
        }

        return new ShadowPlan(csmSize, atlasSize, tileSize, distance, sunShadowed, cascades, cascadeAddress, tiles, localAddress, tracedLocal);
    }

    private bool _warnedOfShadowRoom;

    /// <summary>Says once that lights have no shadow for want of draw commands: the picture is wrong without anything in the scene being.</summary>
    private void WarnOfLightsWithoutRoom(int room, ReadOnlySpan<int> baseTiles)
    {
        if (_warnedOfShadowRoom)
        {
            return;
        }

        int casting = 0;
        int drawn = 0;
        for (int i = 0; i < baseTiles.Length; i++)
        {
            casting += _gather.LightCastsShadows[i] ? 1 : 0;
            drawn += baseTiles[i] >= 0 ? 1 : 0;
        }

        if (drawn == room && casting > drawn)
        {
            _warnedOfShadowRoom = true;
            Log.Warn("Rendering", $"The {_ranges.Instances} mesh instances of the frame (and {_ranges.TotalCommands - (uint)_ranges.Instances} clusters) leave room for the shadows of {room} point and spot lights: {casting - drawn} have none (shown once).");
        }
    }

    /// <summary>
    /// The passes that draw the shadow maps the frame has, from what the cull pass listed for their views: a pass for each cascade (a layer of the sun's map; cascade c is view 1 + c) and one for the local lights' atlas (a
    /// viewport for each tile, which draws its light's view). Returns the two maps (default for one the frame does not have).
    /// </summary>
    private (ImageHandle Sun, ImageHandle Local) AddShadowPasses(RenderGraph graph, in ShadowPlan shadows, in CullHandles cull, ulong frameAddress, BufferHandle skinnedVertices)
    {
        CullHandles handles = cull;
        ImageHandle sunMap = default;
        if (shadows.HasSunMaps)
        {
            sunMap = graph.CreateImage(
                "Sun shadow map",
                new ImageDescription(PixelFormat.D32Sfloat, (uint)shadows.CascadeSize, (uint)shadows.CascadeSize, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled, ArrayLayers: ShadowMath.CascadeCount));
            for (int c = 0; c < ShadowMath.CascadeCount; c++)
            {
                int cascadeIndex = c;
                ulong vpAddress = shadows.CascadeAddress + (ulong)(cascadeIndex * sizeof(GpuShadowCascade));
                graph.AddPass($"Shadow cascade {cascadeIndex}", PassType.Graphics, pass =>
                {
                    pass.WriteDepth(sunMap, clear: 0f, range: SubresourceRange.Layer((uint)cascadeIndex));
                    ReadIfValid(pass, skinnedVertices);
                    handles.DeclareReads(pass);
                    pass.Execute(context =>
                    {
                        if (handles.IsValid)
                        {
                            DrawShadow(context.Recorder, frameAddress, context.Buffer(handles.Commands), context.Buffer(handles.Counts), 1 + cascadeIndex, vpAddress);
                        }

                        DrawTerrain(context.Recorder, frameAddress, 1, 1 + cascadeIndex, vpAddress);
                    });
                });
            }
        }

        ImageHandle localAtlas = default;
        if (shadows.HasLocalMaps)
        {
            List<LocalShadowTile> tiles = shadows.LocalTiles;
            ulong localAddress = shadows.LocalAddress;
            uint tileSize = (uint)shadows.TileSize;
            localAtlas = graph.CreateImage(
                "Local shadow atlas",
                new ImageDescription(PixelFormat.D32Sfloat, (uint)shadows.AtlasSize, (uint)shadows.AtlasSize, ImageUsage.DepthStencilAttachment | ImageUsage.Sampled));
            graph.AddPass("Local shadows", PassType.Graphics, pass =>
            {
                pass.WriteDepth(localAtlas, clear: 0f);
                ReadIfValid(pass, skinnedVertices);
                handles.DeclareReads(pass);
                pass.Execute(context =>
                {
                    CommandRecorder recorder = context.Recorder;
                    for (int t = 0; t < tiles.Count; t++)
                    {
                        LocalShadowTile tile = tiles[t];
                        ulong viewProj = localAddress + (ulong)(t * sizeof(GpuLocalShadow));
                        recorder.SetViewport(tile.TileX, tile.TileY, tileSize, tileSize);
                        if (handles.IsValid)
                        {
                            DrawShadow(recorder, frameAddress, context.Buffer(handles.Commands), context.Buffer(handles.Counts), _viewOfTile[t], viewProj);
                        }

                        DrawTerrain(recorder, frameAddress, 1, LocalShadowView + t, viewProj);
                    }
                });
            });
        }

        return (sunMap, localAtlas);
    }
}
