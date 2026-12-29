using System;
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
[Component(Local = true)]
public struct NavMeshVolume
{
    /// <summary>The size of the box in metres, along the world's axes. A side of 0 is the default (20, 10, 20); a side is at most 4 km.</summary>
    [Property(Min = 0, Step = 0.5, Category = "Volume")]
    public Vector3 Size;

    /// <summary>The radius of the agents that walk this mesh, in metres: the mesh keeps this far from walls and ledges. 0 is 0.4, and 50 is the most.</summary>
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

    /// <summary>
    /// The mesh can be carved while the game runs: <see cref="NavObstacle"/>s that stand in the volume cut holes in it (a crate pushed into a corridor, a door that closes), and it is rebuilt tile by tile as they move. A dynamic volume is
    /// baked in layers that a tile cache keeps (more memory, a slower load, and tiles of at most 255 cells), and its <c>.wnav</c> is version 2. Off by default: a static mesh is smaller, loads sooner and ignores obstacles.
    /// </summary>
    [Property(Category = "Mesh")]
    public bool Dynamic;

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
[Component(Local = true)]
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

/// <summary>The shape of a <see cref="NavObstacle"/>. Cylinder is 0 so that a component a scene file leaves the field out of is the usual shape.</summary>
public enum NavObstacleShape : byte
{
    /// <summary>A vertical cylinder of <see cref="NavObstacle.Radius"/> and <see cref="NavObstacle.Height"/>.</summary>
    Cylinder = 0,

    /// <summary>A box of <see cref="NavObstacle.Size"/>, turned about the up axis by its entity's yaw.</summary>
    Box = 1,
}

/// <summary>
/// Something that stands in the way of agents while the game runs: a crate, a barricade, a closed door. It cuts a hole in the mesh of every <see cref="NavMeshVolume.Dynamic"/> volume it stands in (a volume that is not dynamic
/// ignores it, and the log says so once), and moves it as the entity moves: the tiles it touches are rebuilt, at most <see cref="NavigationSystem.TilesPerUpdate"/> a frame. The entity's position is the <b>centre</b> of the shape;
/// the agent keeps its radius away from the hole's edge. Zero fields stand for the usual: a cylinder of 0.5 metres radius and 2 metres height, or a box of 1 by 2 by 1 metres.
/// </summary>
[Component(Local = true)]
public struct NavObstacle
{
    /// <summary>The shape: a cylinder (0) or a box.</summary>
    [Property(Category = "Obstacle")]
    public NavObstacleShape Shape;

    /// <summary>The radius of a cylinder, in metres. 0 is 0.5.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Obstacle")]
    public float Radius;

    /// <summary>The height of a cylinder, in metres. 0 is 2.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Obstacle")]
    public float Height;

    /// <summary>The size of a box in metres (its entity's scale does not change it); a side of 0 is 1 (2 for the height). The box is turned about the up axis by the entity's yaw.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Obstacle")]
    public Vector3 Size;

    /// <summary>The radius that 0 stands for.</summary>
    public const float DefaultRadius = 0.5f;

    /// <summary>The height that 0 stands for.</summary>
    public const float DefaultHeight = 2f;

    /// <summary>The size of a box that a size of 0 stands for.</summary>
    public static readonly Vector3 DefaultSize = new(1, 2, 1);

    /// <summary>The radius of a cylinder as the system uses it: 0, a negative number or one that is not finite is <see cref="DefaultRadius"/>.</summary>
    public readonly float ResolvedRadius => Side(Radius, DefaultRadius);

    /// <summary>The height of a cylinder as the system uses it: 0, a negative number or one that is not finite is <see cref="DefaultHeight"/>.</summary>
    public readonly float ResolvedHeight => Side(Height, DefaultHeight);

    /// <summary>The size of a box as the system uses it: each side that is 0, negative or not finite is the side of <see cref="DefaultSize"/>.</summary>
    public readonly Vector3 ResolvedSize => new(Side(Size.X, DefaultSize.X), Side(Size.Y, DefaultSize.Y), Side(Size.Z, DefaultSize.Z));

    // An obstacle that covers the biggest volume from anywhere in it is as big as it gets.
    private static float Side(float value, float fallback) => float.IsFinite(value) && value > 0 ? MathF.Min(value, 2 * NavBakeSettings.MaxSide) : fallback;

    /// <summary>The usual obstacle with its numbers written out: a cylinder of 0.5 metres radius and 2 metres height.</summary>
    public static NavObstacle Default => new() { Radius = DefaultRadius, Height = DefaultHeight, Size = DefaultSize };
}

/// <summary>How agents are moved over a <see cref="NavLink"/>. Walk is 0 so that a scene file that leaves it out gets it.</summary>
public enum NavLinkMotion : byte
{
    /// <summary>In a straight line from one end to the other: a ladder, a plank, a gap in the mesh.</summary>
    Walk = 0,

    /// <summary>In an arc that rises <see cref="NavLink.JumpHeight"/> above the higher end: a jump over a gap, up a ledge or down from it.</summary>
    Jump = 1,

    /// <summary>
    /// Not at all: a script moves the entity (a lift, a climbing animation, a teleporter), from <c>navigation.link_started</c> until the entity is at the other end or the script calls <c>navigation:finish_link</c>.
    /// </summary>
    Manual = 2,
}

/// <summary>
/// A way from one place of the navigation mesh to another that is not ground: a jump over a gap, a ladder, a drop from a ledge, a teleporter. It starts at the entity and leads to <see cref="Target"/> or <see cref="End"/>; paths go
/// through it, and a <see cref="NavAgent"/> that comes to it is moved over (<see cref="Motion"/>). It works in every volume that its start is in, dynamic or not, <b>at once and without a bake</b>: it can be added, moved and
/// switched off while the game runs. Each end is moved to the ground near it (about twice the agent's radius away at most, so an end can be put right at a ledge), and a link reaches no further than the next tile of the mesh.
/// </summary>
[Component(Local = true)]
public struct NavLink
{
    /// <summary>The entity the link leads to: its position is the other end. None (0) is <see cref="End"/>.</summary>
    [Property(Category = "Link")]
    public Entity Target;

    /// <summary>The other end in the entity's own space (turned and scaled with it), when there is no <see cref="Target"/>. 0 is 3 metres forward (+Z).</summary>
    [Property(Step = 0.1, Category = "Link")]
    public Vector3 End;

    /// <summary>The link can only be crossed from the entity to the other end (a drop from a ledge, a slide).</summary>
    [Property(Category = "Link")]
    public bool OneWay;

    /// <summary>How agents are moved over the link: in a straight line, in an arc, or by a script.</summary>
    [Property(Category = "Movement")]
    public NavLinkMotion Motion;

    /// <summary>How fast agents cross the link, in metres per second along it. 0 is the agent's own top speed.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Movement")]
    public float Speed;

    /// <summary>How far a <see cref="NavLinkMotion.Jump"/> rises above the higher end, in metres. 0 is 0.5.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Movement")]
    public float JumpHeight;

    /// <summary>The area the link counts as for queries, which can leave it out or give it a cost, as they do the area of a <see cref="NavArea"/>. 0 is 1, plain ground.</summary>
    [Property(Min = 0, Max = 63, Step = 1, Category = "Path")]
    public byte Area;

    /// <summary>
    /// What it costs to cross, as a multiple of the same distance on plain ground: more makes agents prefer to walk round. It is the cost of the <see cref="Area"/>'s number, everywhere in the volume, so it counts only for an area of
    /// its own (2 to 63). 0 is 1.
    /// </summary>
    [Property(Min = 0, Step = 0.1, Category = "Path")]
    public float Cost;

    /// <summary>True switches the link off: no path goes through it (a locked door, a broken ladder). An agent that is on it crosses it to the end.</summary>
    [Property(Category = "Link")]
    public bool Disabled;

    /// <summary>The other end that a zero <see cref="End"/> stands for.</summary>
    public static readonly Vector3 DefaultEnd = new(0, 0, 3);

    /// <summary>The jump height that 0 stands for.</summary>
    public const float DefaultJumpHeight = 0.5f;

    /// <summary>The other end as the system uses it: a zero or not finite <see cref="End"/> is <see cref="DefaultEnd"/>.</summary>
    public readonly Vector3 ResolvedEnd => End != default && float.IsFinite(End.LengthSquared()) ? End : DefaultEnd;

    /// <summary>The jump height as the system uses it: 0, a negative number or one that is not finite is <see cref="DefaultJumpHeight"/>.</summary>
    public readonly float ResolvedJumpHeight => float.IsFinite(JumpHeight) && JumpHeight > 0 ? JumpHeight : DefaultJumpHeight;

    /// <summary>The usual link with its numbers written out: 3 metres forward, both ways, crossed in a straight line.</summary>
    public static NavLink Default => new() { End = DefaultEnd, JumpHeight = DefaultJumpHeight };

    /// <summary>
    /// A point of the way over a link, for <paramref name="t"/> from 0 (<paramref name="start"/>) to 1 (<paramref name="end"/>): on the straight line for every motion but <see cref="NavLinkMotion.Jump"/>, whose arc is highest
    /// <paramref name="jumpHeight"/> above the higher end.
    /// </summary>
    public static Vector3 PointOn(NavLinkMotion motion, Vector3 start, Vector3 end, float jumpHeight, float t)
    {
        Vector3 point = Vector3.Lerp(start, end, t);
        if (motion == NavLinkMotion.Jump)
        {
            // y = the line + 4 h t (1 - t), with the h whose highest point is the jump height above the higher end.
            float rise = MathF.Abs(end.Y - start.Y);
            float h = (rise + (2 * jumpHeight) + (2 * MathF.Sqrt(jumpHeight * (rise + jumpHeight)))) / 4;
            point.Y += 4 * h * t * (1 - t);
        }

        return point;
    }
}

/// <summary>How hard an agent works to keep out of the way of other agents and obstacles it meets; a better quality looks at more directions to step to and costs more time for each agent. Medium is 0 so that a scene file that leaves it out gets it.</summary>
public enum NavAvoidance : byte
{
    /// <summary>The usual quality.</summary>
    Medium = 0,

    /// <summary>The fewest directions looked at: the cheapest, and a crowd that bumps into itself more.</summary>
    Low = 1,

    /// <summary>More directions: agents pass each other more smoothly.</summary>
    High = 2,

    /// <summary>The most directions: the smoothest, and the most expensive.</summary>
    Highest = 3,

    /// <summary>No avoidance of other agents' paths: the agent walks its path and is only pushed apart (<see cref="NavAgent.SeparationWeight"/>) when it touches one.</summary>
    None = 4,
}

/// <summary>
/// An entity that walks the navigation mesh by itself: it follows the path to the destination a script gives it (<c>navigation:set_destination</c>), keeps clear of other agents, and its <see cref="Transform"/> is written for it
/// each frame (<c>Docs/manual/navigation/navigation.md</c>). The entity's position is its <b>feet</b>. It joins the crowd of the first <see cref="NavMeshVolume"/> that has a mesh and whose box holds it, and an agent that is
/// not on a mesh stands still until it is. Every field is made so that 0 is the usual value, which is what a scene file that leaves it out gets.
/// </summary>
[Component(Local = true)]
public struct NavAgent
{
    /// <summary>The radius of the agent, in metres. 0 is the volume's agent radius, and 50 is the most. An agent wider than its volume's radius can touch walls (the mesh keeps only the volume's radius from them): give wide agents a volume of their own.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Agent")]
    public float Radius;

    /// <summary>The height of the agent, in metres. 0 is the volume's agent height.</summary>
    [Property(Min = 0, Step = 0.05, Category = "Agent")]
    public float Height;

    /// <summary>The top speed, in metres per second. 0 is 3.5.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Movement")]
    public float MaxSpeed;

    /// <summary>The most the speed changes by, in metres per second each second. 0 is 8.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Movement")]
    public float MaxAcceleration;

    /// <summary>How well the agent steers round others: more quality looks at more directions and costs more time for each agent.</summary>
    [Property(Category = "Movement")]
    public NavAvoidance Avoidance;

    /// <summary>How hard neighbours push the agent away so that they do not stand inside each other. 0 is 2; a very small number (0.001) leaves them nearly alone.</summary>
    [Property(Min = 0, Step = 0.1, Category = "Movement")]
    public float SeparationWeight;

    /// <summary>The system turns the entity (about the up axis) to the way it walks, at up to 720 degrees a second.</summary>
    [Property(Category = "Movement")]
    public bool FaceMovement;

    /// <summary>
    /// The agent only finds the way and says how fast to go (<c>navigation:get_velocity</c>), and does not move the entity: the clips of a <c>RootMotion</c>, a character controller or a script does, and the agent follows it. It has arrived
    /// when it is within its radius of the destination.
    /// </summary>
    [Property(Category = "Movement")]
    public bool SteerOnly;

    /// <summary>True takes the agent out of its crowd: it stands where it is and the system leaves its entity alone (so a scene file that leaves it out has the agent on).</summary>
    [Property(Category = "Agent")]
    public bool Disabled;

    /// <summary>The speed that 0 stands for, in metres per second.</summary>
    public const float DefaultMaxSpeed = 3.5f;

    /// <summary>The acceleration that 0 stands for.</summary>
    public const float DefaultMaxAcceleration = 8f;

    /// <summary>The separation weight that 0 stands for.</summary>
    public const float DefaultSeparationWeight = 2f;

    /// <summary>The usual agent with its numbers written out (the radius and height of its volume are filled in when it joins).</summary>
    public static NavAgent Default => new() { MaxSpeed = DefaultMaxSpeed, MaxAcceleration = DefaultMaxAcceleration, SeparationWeight = DefaultSeparationWeight };
}

#pragma warning restore CA1051
