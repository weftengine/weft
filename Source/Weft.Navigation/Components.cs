using System.Numerics;
using Weft.Reflection;

namespace Weft.Navigation;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// A box of the world that has a navigation mesh: the places an agent of a size can walk, built from the static collision of the physics world inside the box (<c>Docs/manual/navigation/navigation.md</c>). One volume is
/// one navmesh with the agent size it was made for, so several volumes give several sizes (a person and a truck). The box is centred on the entity and is always axis-aligned (the entity's <b>rotation and scale are
/// ignored</b>, as a <c>GiVolume</c>'s are). Every field is made so that 0 is the usual value, which is what a scene file that leaves it out gets: a size of 0 on an axis is the default's (20 by 10 by 20 metres), a radius
/// of 0 is 0.4, and so on. The mesh is baked from the physics world (<c>NavigationSystem.Bake</c>, or the editor's bake, which saves it as a <c>.wnav</c> file that <see cref="NavMesh"/> names).
/// </summary>
[Component]
public struct NavMeshVolume
{
    /// <summary>The size of the box in metres, along the world's axes. A side of 0 is the default (20, 10, 20); a side is at most 4 km.</summary>
    [Property(Min = 0, Step = 0.5, Category = "Volume")]
    public Vector3 Size;

    /// <summary>The radius of the agents that walk this mesh, in metres: the mesh keeps this far from walls and ledges. 0 is 0.4.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Agent")]
    public float AgentRadius;

    /// <summary>The height of the agents, in metres: ground with less room above it is not walkable. 0 is 1.8.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Agent")]
    public float AgentHeight;

    /// <summary>The highest step an agent climbs, in metres (stairs, kerbs). 0 is 0.4.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Agent")]
    public float MaxClimb;

    /// <summary>The steepest slope an agent walks, in degrees (up to 89). 0 is 45.</summary>
    [Property(Min = 0, Max = 89, Step = 1, Category = "Agent")]
    public float MaxSlope;

    /// <summary>The size of a voxel on the ground, in metres: smaller is more exact, slower to bake and bigger. 0 is half the agent radius; it is kept between 0.05 and 1.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Bake")]
    public float CellSize;

    /// <summary>The height of a voxel, in metres. 0 is half the cell size.</summary>
    [Property(Min = 0, Step = 0.01, Category = "Bake")]
    public float CellHeight;

    /// <summary>The size of a tile in cells (8 to 255): the mesh is baked in square tiles, in parallel. 0 is 64.</summary>
    [Property(Min = 0, Max = 255, Step = 1, Category = "Bake")]
    public int TileSize;

    /// <summary>The baked mesh, a <c>.wnav</c> file (a <c>NavigationSystem</c> handle: an asset field). 0 is none: the volume has no mesh until it is baked at run time (<see cref="BakeOnStart"/>, or <c>navigation:bake</c>).</summary>
    [Property(Category = "Mesh", Asset = "navmesh")]
    public uint NavMesh;

    /// <summary>Bakes the mesh when the session starts or the volume appears, if <see cref="NavMesh"/> is 0: for levels that are made as the game runs. The bake runs on worker threads; <c>navigation:is_ready</c> tells when it is done.</summary>
    [Property(Category = "Mesh")]
    public bool BakeOnStart;

    /// <summary>True switches the volume off: it has no mesh and no query uses it (so a scene file that leaves it out has the volume on).</summary>
    [Property(Category = "Volume")]
    public bool Disabled;

    /// <summary>The settings this volume bakes with, every 0 and every value that is out of range replaced by what it stands for.</summary>
    public readonly NavBakeSettings Resolve() => NavBakeSettings.Resolve(this);

    /// <summary>The usual volume with its numbers written out: 20 by 10 by 20 metres, for a person 1.8 metres tall and 0.4 wide that climbs 0.4 and walks slopes up to 45 degrees, in cells of 0.2 metres.</summary>
    public static NavMeshVolume Default => new()
    {
        Size = NavBakeSettings.DefaultSize,
        AgentRadius = NavBakeSettings.DefaultRadius,
        AgentHeight = NavBakeSettings.DefaultHeight,
        MaxClimb = NavBakeSettings.DefaultClimb,
        MaxSlope = NavBakeSettings.DefaultSlope,
        CellSize = NavBakeSettings.DefaultRadius / 2,
        CellHeight = NavBakeSettings.DefaultRadius / 4,
        TileSize = NavBakeSettings.DefaultTileSize,
    };
}

/// <summary>
/// A box that changes the ground inside it when a <see cref="NavMeshVolume"/> is baked: <see cref="Area"/> 0 cuts a hole that agents keep their radius away from (a pool, a closed-off yard), another area marks a region (water, a
/// road, a swamp) that queries give a <see cref="Cost"/>. The box is centred on the entity and turned by its <b>yaw</b> (rotation about the up axis; its pitch and roll are ignored); the entity's scale multiplies <see cref="Size"/>.
/// It only counts for the volumes that contain its centre. Where boxes overlap, a cut wins, then the higher area. A change to a <c>NavArea</c> shows after the volume is baked again.
/// </summary>
[Component]
public struct NavArea
{
    /// <summary>The full size of the box in metres. A side of 0 is 4.</summary>
    [Property(Min = 0, Step = 0.5, Category = "Area")]
    public Vector3 Size;

    /// <summary>The area the ground inside gets: 0 is not walkable (a cut), 1 to 63 are walkable areas (a plain mesh is area 1). A usual value is 0.</summary>
    [Property(Min = 0, Max = 63, Step = 1, Category = "Area")]
    public byte Area;

    /// <summary>What it costs to walk through this area, as a multiple of the same distance on plain ground (2 is twice as far): the cost of the area's number for the queries of the volume. 0 is 1. A cut has no cost.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Area")]
    public float Cost;

    /// <summary>The box that a size of 0 stands for.</summary>
    public static readonly Vector3 DefaultSize = new(4, 4, 4);

    /// <summary>The box with its size written out: a cut of 4 metres each way.</summary>
    public static NavArea Default => new() { Size = DefaultSize };
}

#pragma warning restore CA1051
