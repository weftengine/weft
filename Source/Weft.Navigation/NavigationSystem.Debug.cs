using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Native.Recast;
using Weft.Reflection;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

/// <summary>What <see cref="NavigationSystem.DrawDebug"/> puts in a <see cref="DebugDraw"/>.</summary>
public sealed record NavDebugOptions
{
    /// <summary>The polygons of every mesh as translucent triangles, coloured by area (plain ground is blue).</summary>
    public bool Polygons { get; init; } = true;

    /// <summary>The outlines of the polygons as lines: the borders of the mesh (walls and ledges) bright, the edges between polygons dim.</summary>
    public bool Edges { get; init; } = true;

    /// <summary>The borders between tiles, where the mesh crosses from one to the next, as yellow lines.</summary>
    public bool TileBorders { get; init; } = true;

    /// <summary>Every agent as a cylinder of its size, with the way it is moving as an arrow.</summary>
    public bool Agents { get; init; } = true;

    /// <summary>The corners of the path each agent follows, as magenta lines from the agent.</summary>
    public bool Paths { get; init; } = true;

    /// <summary>The shapes of the obstacles that carve dynamic meshes, in orange.</summary>
    public bool Obstacles { get; init; } = true;

    /// <summary>The links of the meshes as lines with an arrow at each end they can be crossed to: green ones are connected, red ones are not (no ground near an end, or something stands on it).</summary>
    public bool Links { get; init; } = true;

    /// <summary>The volumes to draw, by the id of their entity (<c>Entity.Id</c>), with their agents and obstacles: null draws every volume. A volume that is not in the set is left out whole.</summary>
    public IReadOnlySet<ulong>? Volumes { get; init; }

    /// <summary>How far above the ground the mesh is drawn, in metres, so that it is not hidden by the floor it was made from.</summary>
    public float Lift { get; init; } = 0.05f;

    /// <summary>The opacity of the polygons, 0 to 255.</summary>
    public byte PolygonAlpha { get; init; } = 100;
}

public sealed partial class NavigationSystem
{
    private static readonly uint[] s_areaColors =
    [
        DebugColor.Gray,
        DebugColor.Rgba(60, 140, 240),
        DebugColor.Rgba(60, 200, 110),
        DebugColor.Rgba(230, 170, 50),
        DebugColor.Rgba(200, 80, 200),
        DebugColor.Rgba(60, 210, 220),
        DebugColor.Rgba(230, 100, 70),
        DebugColor.Rgba(150, 120, 240),
    ];

    /// <summary>
    /// Draw the navigation meshes, the agents and the obstacles over the world: the host that renders the world calls <see cref="DrawDebug"/> when this is on. Scripts turn it on with <c>navigation.debug_draw = true</c>; the dev overlay
    /// and the editor have a switch.
    /// </summary>
    [Property]
    public bool DebugDraw { get; set; }

    /// <summary>
    /// Adds the picture of every mesh (<paramref name="options"/> says what) to <paramref name="draw"/>, in world positions: polygons as triangles (their area's colour), their outlines and the borders between tiles as lines, each agent as a
    /// cylinder with its velocity and the corners of its path, and the obstacles. The drawing is of the state the last <see cref="Update"/> left.
    /// </summary>
    public void DrawDebug(DebugDraw draw, NavDebugOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ThrowIfDisposed();
        options ??= new NavDebugOptions();
        var lift = new Vector3(0, options.Lift, 0);
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Mesh is not { } mesh || (options.Volumes is { } only && !only.Contains(volume.Entity.Id)))
            {
                continue;
            }

            if (options.Polygons)
            {
                foreach (NvDebugTriangle t in mesh.GetTriangles())
                {
                    uint color = (s_areaColors[Math.Clamp(t.Area, 0, s_areaColors.Length - 1)] & 0x00FFFFFFu) | ((uint)options.PolygonAlpha << 24);
                    draw.Triangle(World(volume, Point(t.A) + lift), World(volume, Point(t.B) + lift), World(volume, Point(t.C) + lift), color);
                }
            }

            if (options.Edges || options.TileBorders)
            {
                foreach (NvDebugEdge e in mesh.GetEdges())
                {
                    bool portal = (e.Flags & (uint)RecastApi.EdgePortal) != 0;
                    bool border = (e.Flags & (uint)RecastApi.EdgeBorder) != 0;
                    if (portal ? options.TileBorders : options.Edges)
                    {
                        draw.Line(World(volume, Point(e.A) + lift), World(volume, Point(e.B) + lift), portal ? DebugColor.Yellow : border ? DebugColor.White : EdgeColor);
                    }
                }
            }

            if (options.Obstacles)
            {
                DrawObstacles(draw, volume);
            }

            if (options.Links)
            {
                DrawLinks(draw, volume, mesh);
            }
        }

        if (options.Agents || options.Paths)
        {
            foreach (AgentState agent in _agentList)
            {
                if (agent.Index >= 0 && agent.Volume is { } home && agent.Mesh?.Crowd is { } crowd && (options.Volumes is not { } only || only.Contains(home.Entity.Id)))
                {
                    DrawAgent(draw, options, home, crowd, agent);
                }
            }
        }
    }

    private static readonly uint EdgeColor = DebugColor.Rgba(90, 120, 170);

    private static Vector3 Point(NvVec3 v) => new(v.X, v.Y, v.Z);

    private static void DrawAgent(DebugDraw draw, NavDebugOptions options, VolumeState volume, NavCrowd crowd, AgentState agent)
    {
        NavAgentSnapshot now = crowd.Get(agent.Index);
        if (!now.Active)
        {
            return;
        }

        NavBakeSettings settings = volume.Settings;
        float radius = agent.Settings.Radius > 0 ? agent.Settings.Radius : settings.AgentRadius;
        float height = agent.Settings.Height > 0 ? agent.Settings.Height : settings.AgentHeight;
        Double3 feet = World(volume, now.Position);
        if (options.Agents)
        {
            uint color = agent.Walk == Walk.Moving ? DebugColor.Green : agent.Walk == Walk.Arrived ? DebugColor.Cyan : DebugColor.Gray;
            DrawCylinder(draw, feet, radius, height, color);
            if (now.Velocity.LengthSquared() > 0.0001f)
            {
                draw.Arrow(feet + new Vector3(0, height / 2, 0), feet + new Vector3(now.Velocity.X, (height / 2) + now.Velocity.Y, now.Velocity.Z), DebugColor.Yellow);
            }
        }

        if (options.Paths)
        {
            Double3 from = feet + new Vector3(0, 0.1f, 0);
            foreach (Vector3 corner in crowd.GetCorners(agent.Index))
            {
                Double3 to = World(volume, corner + new Vector3(0, 0.1f, 0));
                draw.Line(from, to, DebugColor.Magenta);
                from = to;
            }
        }
    }

    private static void DrawLinks(DebugDraw draw, VolumeState volume, NavMeshInstance mesh)
    {
        foreach ((uint id, LinkState link) in volume.Links)
        {
            bool placed = link.Problem == LinkProblem.None;
            uint color = placed && mesh.IsLinkConnected(id) ? DebugColor.Green : DebugColor.Red;
            DrawLink(draw, World(volume, placed ? link.Start : link.WantedStart), World(volume, placed ? link.End : link.WantedEnd), link.Link, color);
        }
    }

    /// <summary>
    /// Draws a link from <paramref name="start"/> to <paramref name="end"/> as agents cross it: a line, or the arc of a jump, with an arrow at each end it can be crossed to and a small circle at both. What
    /// <see cref="DrawDebug"/> draws of a link, for an editor that shows the ones it has selected.
    /// </summary>
    public static void DrawLink(DebugDraw draw, Double3 start, Double3 end, in NavLink link, uint color)
    {
        ArgumentNullException.ThrowIfNull(draw);
        const int Steps = 16;
        var along = (Vector3)(end - start);
        draw.Circle(start, Vector3.UnitX, Vector3.UnitZ, 0.2f, color, 12);
        draw.Circle(end, Vector3.UnitX, Vector3.UnitZ, 0.2f, color, 12);
        int steps = link.Motion == NavLinkMotion.Jump ? Steps : 3;
        Double3 from = start;
        for (int i = 1; i <= steps; i++)
        {
            Double3 to = start + NavLink.PointOn(link.Motion, default, along, link.ResolvedJumpHeight, (float)i / steps);
            if (i == steps)
            {
                draw.Arrow(from, to, color);
            }
            else if (i == 1 && !link.OneWay)
            {
                draw.Arrow(to, from, color);
            }
            else
            {
                draw.Line(from, to, color);
            }

            from = to;
        }
    }

    private static void DrawCylinder(DebugDraw draw, Double3 baseCentre, float radius, float height, uint color)
    {
        Double3 top = baseCentre + new Vector3(0, height, 0);
        draw.Circle(baseCentre, Vector3.UnitX, Vector3.UnitZ, radius, color, 16);
        draw.Circle(top, Vector3.UnitX, Vector3.UnitZ, radius, color, 16);
        foreach (Vector3 side in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ })
        {
            draw.Line(baseCentre + (side * radius), top + (side * radius), color);
        }
    }

    // The obstacles as the tile cache has them (or will have them): what shapes the mesh, not where the entity is this instant.
    private static void DrawObstacles(DebugDraw draw, VolumeState volume)
    {
        uint color = DebugColor.Orange;
        foreach (KeyValuePair<ulong, ObstacleState> pair in volume.Obstacles)
        {
            ObstacleShape shape = pair.Value.Shape;
            Double3 centre = World(volume, shape.Centre);
            if (shape.Kind == NavObstacleShape.Box)
            {
                draw.Box(centre, shape.HalfExtents, Quaternion.CreateFromAxisAngle(Vector3.UnitY, shape.Yaw), color);
            }
            else
            {
                DrawCylinder(draw, centre - new Vector3(0, shape.Height / 2, 0), shape.Radius, shape.Height, color);
            }
        }
    }
}
