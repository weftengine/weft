using System;
using System.Numerics;

namespace Weft.Navigation;

/// <summary>
/// What a navigation mesh is baked with, with every default filled in and every number kept in range: the numbers of a <see cref="NavMeshVolume"/> (<see cref="NavMeshVolume.Resolve"/>), and the numbers a <c>.wnav</c> file
/// records so that a mesh that no longer matches its volume can be told.
/// </summary>
/// <param name="AgentRadius">The radius of the agents, in metres.</param>
/// <param name="AgentHeight">The height of the agents.</param>
/// <param name="MaxClimb">The highest step an agent climbs.</param>
/// <param name="MaxSlope">The steepest slope an agent walks, in degrees.</param>
/// <param name="CellSize">The size of a voxel on the ground.</param>
/// <param name="CellHeight">The height of a voxel.</param>
/// <param name="TileSize">The size of a tile in cells.</param>
/// <param name="Size">The size of the baked box, in metres.</param>
/// <param name="Dynamic">Whether the mesh is baked as tile cache layers that obstacles can carve (<see cref="NavMeshVolume.Dynamic"/>).</param>
public readonly record struct NavBakeSettings(float AgentRadius, float AgentHeight, float MaxClimb, float MaxSlope, float CellSize, float CellHeight, int TileSize, Vector3 Size, bool Dynamic = false)
{
    /// <summary>The box a size of 0 stands for.</summary>
    public static readonly Vector3 DefaultSize = new(20, 10, 20);

    /// <summary>The agent radius that 0 stands for, in metres.</summary>
    public const float DefaultRadius = 0.4f;

    /// <summary>The agent height that 0 stands for.</summary>
    public const float DefaultHeight = 1.8f;

    /// <summary>The climb that 0 stands for.</summary>
    public const float DefaultClimb = 0.4f;

    /// <summary>The slope that 0 stands for, in degrees.</summary>
    public const float DefaultSlope = 45f;

    /// <summary>The tile size that 0 stands for, in cells.</summary>
    public const int DefaultTileSize = 64;

    /// <summary>The longest side of a volume, in metres.</summary>
    public const float MaxSide = 4000f;

    /// <summary>The widest agent, in metres of radius: of a volume, and of a crowd.</summary>
    public const float MaxRadius = 50f;

    /// <summary>The most tiles one volume may have.</summary>
    public const int MaxTiles = 16384;

    private const float MinCell = 0.05f;
    private const float MaxCell = 1f;
    private const float MaxSlopeDegrees = 89f;
    private const int MinTile = 8;
    private const int MaxTile = 255;

    /// <summary>The most voxels a column of the box may have: the height of a Recast span has 13 bits, and a bake needs room to spare.</summary>
    private const float MaxColumnCells = 6000f;

    /// <summary>The most voxels an agent's radius may have: Recast keeps the distance to a wall in a byte, and reads more cells round each tile the wider the agent is.</summary>
    private const float MaxRadiusCells = 120f;

    /// <summary>The settings of <paramref name="volume"/>: a 0 or a number that is not finite is the default, the rest is kept in range.</summary>
    public static NavBakeSettings Resolve(in NavMeshVolume volume)
    {
        float radius = Math.Min(Positive(volume.AgentRadius, DefaultRadius), MaxRadius);
        float height = Positive(volume.AgentHeight, DefaultHeight);
        float climb = Positive(volume.MaxClimb, DefaultClimb);
        float slope = Math.Min(Positive(volume.MaxSlope, DefaultSlope), MaxSlopeDegrees);
        float cell = Math.Max(Math.Clamp(Positive(volume.CellSize, radius / 2), MinCell, MaxCell), radius / MaxRadiusCells);
        var size = new Vector3(Side(volume.Size.X, DefaultSize.X), Side(volume.Size.Y, DefaultSize.Y), Side(volume.Size.Z, DefaultSize.Z));
        float cellHeight = Math.Max(Positive(volume.CellHeight, cell / 2), size.Y / MaxColumnCells);
        int tile = volume.TileSize == 0 ? DefaultTileSize : Math.Clamp(volume.TileSize, MinTile, MaxTile);
        return new NavBakeSettings(radius, height, climb, slope, cell, cellHeight, tile, size, volume.Dynamic);
    }

    private static float Positive(float value, float fallback) => float.IsFinite(value) && value > 0 ? value : fallback;

    private static float Side(float value, float fallback) => Math.Min(Positive(value, fallback), MaxSide);

    /// <summary>
    /// The size of a tile in cells that the bake uses: <see cref="TileSize"/>, made smaller so that the tiles fill the box with the least over (a box of 100 cells and tiles of 64 would be 2 tiles and 28 cells too many: they are 50).
    /// Tiles are whole, and the mesh reaches as far as the ground does inside them, so the mesh may go a few cells beyond the box, never a whole tile.
    /// </summary>
    public int BakeTileSize
    {
        get
        {
            int cellsX = (int)Math.Ceiling(Size.X / CellSize), cellsZ = (int)Math.Ceiling(Size.Z / CellSize);
            int countX = (cellsX + TileSize - 1) / TileSize, countZ = (cellsZ + TileSize - 1) / TileSize;
            return Math.Clamp(Math.Max((cellsX + countX - 1) / countX, (cellsZ + countZ - 1) / countZ), MinTile, TileSize);
        }
    }

    /// <summary>How many tiles the box makes along X and along Z.</summary>
    public (int X, int Z) TileCounts()
    {
        float tileWorld = BakeTileSize * CellSize;
        return ((int)Math.Ceiling(Size.X / tileWorld), (int)Math.Ceiling(Size.Z / tileWorld));
    }

    /// <summary>The reasons the box cannot be baked (empty when it can): too many tiles.</summary>
    public string? Problem()
    {
        (int x, int z) = TileCounts();
        return (long)x * z > MaxTiles
            ? $"the volume is too big for its cell size: it would need {(long)x * z} tiles of {BakeTileSize} cells of {CellSize} m (at most {MaxTiles}): make the volume smaller, or the cells or the tiles bigger"
            : null;
    }

    /// <summary>True when the two bake the same mesh, which is when every number is the same (they came from the same resolution, so they are compared exactly).</summary>
    public bool Matches(NavBakeSettings other) => this == other;
}
