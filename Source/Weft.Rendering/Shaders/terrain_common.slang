// The records of a terrain that its passes (terrain.slang) and the bake of its colour map (terrain_colormap.slang) share. Include common.slang first.
#pragma once

static const uint TERRAIN_HOLES = 1;       // TerrainDraw::splats.w: the terrain has a map of holes
static const uint TERRAIN_MAX_LAYERS = 8;

// One painted layer (GpuTerrainLayer mirrors it, 16 bytes).
struct TerrainLayer
{
    Material* material;
    float tiling;
    float pad;
};

// What a draw reads (GpuTerrainDraw mirrors it, 288 bytes).
struct TerrainDraw
{
    float4 origin;            // xyz: the terrain's -x/-z corner relative to the camera; w: the length of a side in metres
    float4 heights;           // x: the height of the lowest value of the heightmap, y: the metres up to the highest, z: the metres between two samples, w: the samples along a side
    uint4 maps;               // x: the heightmap, y: the linear clamped sampler, z: the map of holes (0 for none), w: the nearest clamped sampler
    uint4 splats;             // x, y: the splat maps (0 for none), z: the layers, w: TERRAIN_* bits
    float4 misc;              // x: the levels of the tree
    float4 morph[5];          // the start and the end of each level's morph, two floats a level
    TerrainLayer layers[TERRAIN_MAX_LAYERS];
};
