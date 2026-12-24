using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Terrain;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>One tile of a terrain as the top-level structure has it this frame.</summary>
internal readonly record struct TerrainTileInstance(Double3 Position, ulong Vertices, ulong Indices, ulong Material, uint IndexCount, ulong Blas, bool CastsShadows, int Revision);

/// <summary>
/// The geometry ray tracing sees of the frame's terrains: a coarse triangle mesh of each (every <see cref="Step"/>th sample, at most <see cref="MaxQuadsPerSide"/> quads a side), cut into tiles of
/// <see cref="TileQuads"/> x <see cref="TileQuads"/> quads with a bottom-level structure each (holes leave triangles out), and a colour map the hits are shaded with. An edit of the heights or of the holes builds
/// again the tiles it touched and no others, within the frame's triangle budget; a tile still waiting shows what it was.
/// </summary>
internal sealed unsafe class TerrainRayTracing : IDisposable
{
    public const int TileQuads = 64;
    public const int MaxQuadsPerSide = 1024;
    public const int ColorMapSize = 512;

    // The colour map is baked again this often (in frames) besides when it has to: a layer's streamed texture may have arrived since.
    private const int ColorRefreshFrames = 64;

    private readonly GraphicsDevice _device;
    private readonly uint _samplerIndex;
    private readonly Dictionary<TerrainData, Ground> _grounds = [];
    private readonly List<TerrainData> _unused = [];
    private readonly List<TerrainTileInstance> _instances = [];

    public TerrainRayTracing(GraphicsDevice device, uint linearClampSamplerIndex)
    {
        _device = device;
        _samplerIndex = linearClampSamplerIndex;
    }

    /// <summary>The tiles of the frame, in the order their instances are written.</summary>
    public List<TerrainTileInstance> Instances => _instances;

    /// <summary>The tile structures the last <see cref="Prepare"/> queued.</summary>
    public int LastBuilt { get; private set; }

    /// <summary>The colour maps baked so far (tests).</summary>
    public int ColorBakes { get; private set; }

    /// <summary>The samples of the heightmap a quad of the mesh spans: every 2nd, more for a terrain so wide that it would have more than <see cref="MaxQuadsPerSide"/> quads a side.</summary>
    public static int Step(int samples) => Math.Max(2, (samples - 1 + MaxQuadsPerSide - 1) / MaxQuadsPerSide);

    public void Prepare(Frame frame, RayTracingScene scene, List<TerrainPlacement> terrains)
    {
        LastBuilt = 0;
        _instances.Clear();
        foreach (Ground ground in _grounds.Values)
        {
            ground.Seen = false;
        }

        foreach (TerrainPlacement terrain in terrains)
        {
            TerrainData data = terrain.Data;
            if (!_grounds.TryGetValue(data, out Ground? ground))
            {
                _grounds[data] = ground = new Ground(_device, data, _samplerIndex);
            }

            if (!ground.Seen)
            {
                ground.Seen = true;
                Update(frame, scene, data, ground);
            }

            float tileMetres = TileQuads * ground.Step * data.CellSize;
            for (int i = 0; i < ground.Tiles.Length; i++)
            {
                ref Tile tile = ref ground.Tiles[i];
                if (tile.Blas is null)
                {
                    continue;
                }

                var offset = new Vector3((i % ground.Across) * tileMetres, 0f, (i / ground.Across) * tileMetres);
                _instances.Add(new TerrainTileInstance(terrain.Position + offset, tile.Vertices!.Address, tile.Indices!.Address, ground.Material.Address, tile.IndexCount, tile.Blas.Address, terrain.CastsShadows, data.Revision));
            }
        }

        _unused.Clear();
        foreach ((TerrainData data, Ground ground) in _grounds)
        {
            if (!ground.Seen)
            {
                _unused.Add(data);
            }
        }

        foreach (TerrainData data in _unused)
        {
            frame.Defer(_grounds[data]);
            _grounds.Remove(data);
        }
    }

    public bool NeedsColorBake(TerrainData data, int layers)
    {
        if (!_grounds.TryGetValue(data, out Ground? ground))
        {
            return false;
        }

        ground.Age++;
        if (ground.BakedSplats == data.SplatRevision && ground.BakedLayers == layers && ground.Age < ColorRefreshFrames)
        {
            return false;
        }

        ground.BakedSplats = data.SplatRevision;
        ground.BakedLayers = layers;
        ground.Age = 0;
        return true;
    }

    /// <summary>Records the bake of the colour map of <paramref name="data"/>, which <paramref name="draw"/> (a <see cref="GpuTerrainDraw"/>) describes.</summary>
    public void BakeColor(Frame frame, TerrainData data, Pipeline pipeline, ulong draw)
    {
        Ground ground = _grounds[data];
        CommandRecorder recorder = frame.Recorder;
        ImageState from = ground.Baked ? ImageState.ShaderRead : ImageState.Undefined;
        recorder.Barrier(ImageBarrier.For(ground.Color, from, ImageState.StorageReadWrite));
        recorder.Barrier(ImageBarrier.For(ground.Surface, from, ImageState.StorageReadWrite));
        recorder.BindPipeline(pipeline);
        recorder.PushConstants(new GpuTerrainColorPush { Draw = draw, Color = ground.ColorStorage, Surface = ground.SurfaceStorage, Size = ColorMapSize });
        recorder.Dispatch((ColorMapSize + 7) / 8, (ColorMapSize + 7) / 8);
        recorder.Barrier(ImageBarrier.For(ground.Color, ImageState.StorageReadWrite, ImageState.ShaderRead));
        recorder.Barrier(ImageBarrier.For(ground.Surface, ImageState.StorageReadWrite, ImageState.ShaderRead));
        ground.Baked = true;
        ColorBakes++;
    }

    public void Dispose()
    {
        foreach (Ground ground in _grounds.Values)
        {
            ground.Dispose();
        }

        _grounds.Clear();
    }

    // Marks the tiles the edits since the last frame touched, and builds what the budget allows of the marked ones.
    private void Update(Frame frame, RayTracingScene scene, TerrainData data, Ground ground)
    {
        if (ground.HeightsRevision != data.HeightsRevision)
        {
            TerrainRect? changed = ground.HeightsRevision < 0 ? null : data.HeightsChangedSince(ground.HeightsRevision);
            if (changed is { } rect)
            {
                if (!rect.IsEmpty)
                {
                    ground.Mark(rect);
                }
            }
            else
            {
                ground.MarkAll();
            }

            ground.HeightsRevision = data.HeightsRevision;
        }

        if (ground.HolesRevision != data.HolesRevision)
        {
            // The holes have no record of what changed: a tile is marked when the pixels over it are not what they were.
            for (int i = 0; i < ground.Tiles.Length; i++)
            {
                ulong hash = ground.HoleHash(data, i);
                if (ground.Tiles[i].Holes != hash)
                {
                    ground.Tiles[i].Holes = hash;
                    ground.Tiles[i].Dirty = true;
                }
            }

            ground.HolesRevision = data.HolesRevision;
        }

        for (int i = 0; i < ground.Tiles.Length; i++)
        {
            if (!ground.Tiles[i].Dirty || !scene.HasBudget(TileQuads * TileQuads * 2))
            {
                continue;
            }

            Build(frame, scene, data, ground, i);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Build(Frame frame, RayTracingScene scene, TerrainData data, Ground ground, int index)
    {
        ref Tile tile = ref ground.Tiles[index];
        tile.Release(frame);
        tile.Dirty = false;

        int step = ground.Step;
        int last = data.Samples - 1;
        int firstX = index % ground.Across * TileQuads * step;
        int firstZ = index / ground.Across * TileQuads * step;
        int quadsX = Math.Min(TileQuads, (last - firstX + step - 1) / step);
        int quadsZ = Math.Min(TileQuads, (last - firstZ + step - 1) / step);
        int across = quadsX + 1;
        var vertices = new Vertex[across * (quadsZ + 1)];

        // The heights the tile reads, one vertex beyond each side for the normals (clamped to the map's edge), so that each is read once.
        int row = quadsX + 3;
        float[] grid = new float[row * (quadsZ + 3)];
        ReadOnlySpan<ushort> heights = data.Heights;
        int samples = data.Samples;
        float low = data.MinHeight;
        float scale = (data.MaxHeight - low) / ushort.MaxValue;
        for (int z = -1; z <= quadsZ + 1; z++)
        {
            ReadOnlySpan<ushort> line = heights.Slice(Math.Clamp(firstZ + (z * step), 0, last) * samples, samples);
            for (int x = -1; x <= quadsX + 1; x++)
            {
                grid[((z + 1) * row) + x + 1] = low + (line[Math.Clamp(firstX + (x * step), 0, last)] * scale);
            }
        }

        float cell = data.CellSize;
        float up = 2f * step * cell;
        for (int z = 0; z <= quadsZ; z++)
        {
            int sz = Math.Min(firstZ + (z * step), last);
            for (int x = 0; x <= quadsX; x++)
            {
                int sx = Math.Min(firstX + (x * step), last);
                int at = ((z + 1) * row) + x + 1;
                vertices[(z * across) + x] = new Vertex
                {
                    Position = new Vector3((sx - firstX) * cell, grid[at], (sz - firstZ) * cell),
                    Normal = Vector3.Normalize(new Vector3(grid[at - 1] - grid[at + 1], up, grid[at - row] - grid[at + row])),
                    Tangent = new Vector4(1f, 0f, 0f, 1f),
                    Uv0 = new Vector2(sx / (float)last, sz / (float)last),
                };
            }
        }

        var indices = new uint[quadsX * quadsZ * 6];
        int count = 0;
        for (int z = 0; z < quadsZ; z++)
        {
            for (int x = 0; x < quadsX; x++)
            {
                uint a = (uint)((z * across) + x);
                uint b = a + (uint)across;
                int sx = firstX + (x * step);
                int sz = firstZ + (z * step);

                // A triangle whose middle is over a hole is left out. (a, b, b + 1) has its middle a third across and two thirds down; (a, b + 1, a + 1) the other way.
                if (!IsHole(data, sx + (step / 3f), sz + (step * 2 / 3f)))
                {
                    indices[count++] = a;
                    indices[count++] = b;
                    indices[count++] = b + 1;
                }

                if (!IsHole(data, sx + (step * 2 / 3f), sz + (step / 3f)))
                {
                    indices[count++] = a;
                    indices[count++] = b + 1;
                    indices[count++] = a + 1;
                }
            }
        }

        if (count == 0)
        {
            return;
        }

        tile.Vertices = Upload(frame, MemoryMarshal.AsBytes(vertices.AsSpan()), "Terrain tile vertices");
        tile.Indices = Upload(frame, MemoryMarshal.AsBytes(indices.AsSpan(0, count)), "Terrain tile indices");
        tile.IndexCount = (uint)count;
        var geometry = new TriangleGeometry(tile.Vertices.Address, (uint)sizeof(Vertex), (uint)vertices.Length, tile.Indices.Address, (uint)count, true);
        tile.Blas = _device.CreateBlas(geometry, "Terrain tile BLAS");
        scene.AddBuild(tile.Blas, geometry);
        LastBuilt++;
    }

    // A buffer of the device filled by the frame's commands (which run before its passes), without waiting for the GPU: an edit builds tiles every frame of a stroke.
    private GpuBuffer Upload(Frame frame, ReadOnlySpan<byte> bytes, string name)
    {
        GpuBuffer buffer = _device.CreateBuffer((ulong)bytes.Length, BufferUsage.Storage | BufferUsage.AccelerationStructureInput | BufferUsage.TransferDestination, MemoryKind.DeviceLocal, name);
        GpuBuffer staging = _device.CreateBuffer((ulong)bytes.Length, BufferUsage.TransferSource, MemoryKind.Upload, "Terrain tile staging");
        staging.Write(bytes);
        frame.Recorder.CopyBuffer(staging, buffer, (ulong)bytes.Length);
        frame.Recorder.Barriers([], [new BufferBarrier(buffer, BufferState.TransferDestination, BufferState.AccelerationStructureInput), new BufferBarrier(buffer, BufferState.TransferDestination, BufferState.ShaderRead)]);
        frame.Defer(staging);
        return buffer;
    }

    // Whether the ground is cut out at a place measured in samples: the pixel of the map of holes there is 0, as the shader reads it.
    private static bool IsHole(TerrainData data, float x, float z)
    {
        if (data.Holes is not { } holes)
        {
            return false;
        }

        float last = data.Samples - 1;
        int px = Math.Clamp((int)(x / last * holes.Width), 0, holes.Width - 1);
        int pz = Math.Clamp((int)(z / last * holes.Height), 0, holes.Height - 1);
        return holes.Pixels[(pz * holes.Width) + px] == 0;
    }

    private struct Tile
    {
        public GpuBuffer? Vertices;
        public GpuBuffer? Indices;
        public AccelerationStructure? Blas;
        public uint IndexCount;
        public bool Dirty;
        public ulong Holes;

        public void Release(Frame frame)
        {
            if (Blas is not null)
            {
                frame.Defer(Blas);
                frame.Defer(Vertices!);
                frame.Defer(Indices!);
                Blas = null;
                Vertices = null;
                Indices = null;
            }
        }
    }

    /// <summary>What one ground has: its tiles, its colour map and the material that reads it.</summary>
    private sealed class Ground : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly uint _colorSampled;
        private readonly uint _surfaceSampled;

        public Ground(GraphicsDevice device, TerrainData data, uint samplerIndex)
        {
            _device = device;
            Step = TerrainRayTracing.Step(data.Samples);
            int quads = (data.Samples - 1 + Step - 1) / Step;
            Across = (quads + TileQuads - 1) / TileQuads;
            Tiles = new Tile[Across * Across];
            Samples = data.Samples;

            const ImageUsage Usage = ImageUsage.Storage | ImageUsage.Sampled;
            Color = device.CreateImage(new ImageDescription(PixelFormat.R16G16B16A16Sfloat, ColorMapSize, ColorMapSize, Usage), "Terrain colour map");
            Surface = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, ColorMapSize, ColorMapSize, Usage), "Terrain surface map");
            ColorStorage = device.Bindless.AddStorageImage(Color.View);
            SurfaceStorage = device.Bindless.AddStorageImage(Surface.View);
            _colorSampled = device.Bindless.AddSampledImage(Color);
            _surfaceSampled = device.Bindless.AddSampledImage(Surface);

            GpuMaterial material = GpuModel.MakeMaterial(new MaterialData { Name = "Terrain (ray tracing)", BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = 1f, DoubleSided = true }, [], []);
            material.Textures0 = new UInt4(_colorSampled, _surfaceSampled, 0, 0);
            material.Samplers0 = new UInt4(samplerIndex, samplerIndex, 0, 0);
            Material = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref material, 1)), BufferUsage.Storage, "Terrain material (ray tracing)");
        }

        public int Step { get; }

        public int Across { get; }

        private int Samples { get; }

        public Tile[] Tiles { get; }

        public GpuImage Color { get; }

        public GpuImage Surface { get; }

        public uint ColorStorage { get; }

        public uint SurfaceStorage { get; }

        public GpuBuffer Material { get; }

        public bool Seen { get; set; }

        public int HeightsRevision { get; set; } = -1;

        public int HolesRevision { get; set; } = -1;

        public int BakedSplats { get; set; } = -1;

        public int BakedLayers { get; set; }

        public int Age { get; set; }

        public bool Baked { get; set; }

        public void MarkAll()
        {
            for (int i = 0; i < Tiles.Length; i++)
            {
                Tiles[i].Dirty = true;
            }
        }

        // The tiles whose vertices or normals read a sample of the rectangle: a normal looks a step to each side.
        public void Mark(TerrainRect rect)
        {
            int span = TileQuads * Step;
            int fromX = Math.Max(0, (rect.X - Step - 1) / span);
            int fromZ = Math.Max(0, (rect.Z - Step - 1) / span);
            int toX = Math.Min(Across - 1, (rect.Right - 1 + Step) / span);
            int toZ = Math.Min(Across - 1, (rect.Bottom - 1 + Step) / span);
            for (int z = fromZ; z <= toZ; z++)
            {
                for (int x = fromX; x <= toX; x++)
                {
                    Tiles[(z * Across) + x].Dirty = true;
                }
            }
        }

        // A hash of the pixels of the map of holes over a tile (0 for ground that has no map).
        public ulong HoleHash(TerrainData data, int index)
        {
            if (data.Holes is not { } holes)
            {
                return 0;
            }

            float last = Samples - 1;
            int span = TileQuads * Step;
            int fromX = Math.Clamp((int)(index % Across * span / last * holes.Width), 0, holes.Width - 1);
            int fromZ = Math.Clamp((int)(index / Across * span / last * holes.Height), 0, holes.Height - 1);
            int toX = Math.Clamp((int)MathF.Ceiling((index % Across + 1) * span / last * holes.Width), fromX + 1, holes.Width);
            int toZ = Math.Clamp((int)MathF.Ceiling((index / Across + 1) * span / last * holes.Height), fromZ + 1, holes.Height);
            return HashRows(holes, fromX, fromZ, toX, toZ);
        }

        private static ulong HashRows(TerrainMap map, int fromX, int fromZ, int toX, int toZ)
        {
            ulong hash = 14695981039346656037UL;
            for (int z = fromZ; z < toZ; z++)
            {
                foreach (byte value in map.Pixels.AsSpan((z * map.Width) + fromX, toX - fromX))
                {
                    hash = (hash ^ value) * 1099511628211UL;
                }
            }

            return hash;
        }

        public void Dispose()
        {
            foreach (Tile tile in Tiles)
            {
                tile.Blas?.Dispose();
                tile.Vertices?.Dispose();
                tile.Indices?.Dispose();
            }

            _device.Bindless.RemoveSampledImage(_colorSampled);
            _device.Bindless.RemoveSampledImage(_surfaceSampled);
            _device.Bindless.RemoveStorageImage(ColorStorage);
            _device.Bindless.RemoveStorageImage(SurfaceStorage);
            Color.Dispose();
            Surface.Dispose();
            Material.Dispose();
        }
    }
}
