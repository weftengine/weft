using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>What the navigation debug view puts in a <see cref="DebugDraw"/>: no GPU is needed, the buffers are looked at.</summary>
public sealed class DebugDrawTests : NavigationFixture
{
    private static readonly NavDebugOptions Nothing = new() { Polygons = false, Edges = false, TileBorders = false, Agents = false, Paths = false, Obstacles = false };

    private Entity Level(NavMeshVolume? settings = null)
    {
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
        Entity volume = AddVolume(settings: settings ?? Volume(tile: 32));
        _ = BakeToFile(volume);
        return volume;
    }

    private DebugDraw Draw(NavDebugOptions options)
    {
        var draw = new DebugDraw();
        Navigation.DrawDebug(draw, options);
        return draw;
    }

    // What the mesh has, counted by the native library on a copy of the mesh made from the same bytes.
    private (int Triangles, int Edges, int Portals, int Tiles) CountsOf(Entity volume)
    {
        using NavMeshInstance copy = NavMeshInstance.Create(Navigation.Find(Ecs.Get<NavMeshVolume>(volume).NavMesh)!);
        return (copy.GetTriangles().Length, copy.GetEdges().Length, copy.GetEdges().Count(e => (e.Flags & 2) != 0), copy.TileCount);
    }

    [Fact]
    public void ThePolygonsAreTheTrianglesTheMeshHasAndTheirEdgesAreTheLines()
    {
        Entity volume = Level();
        (int triangles, int edges, int portals, int tiles) = CountsOf(volume);
        Assert.True(tiles > 1 && triangles > 20 && edges > 20 && portals > 0, "the level needs tiles, a wall and a few polygons");

        DebugDraw polygons = Draw(Nothing with { Polygons = true });
        DebugDraw all = Draw(Nothing with { Edges = true, TileBorders = true });
        DebugDraw inner = Draw(Nothing with { Edges = true });
        DebugDraw borders = Draw(Nothing with { TileBorders = true });

        Assert.Equal(triangles, polygons.TriangleCount);
        Assert.Equal(0, polygons.LineCount);
        Assert.Equal(edges, all.LineCount);
        Assert.Equal(0, all.TriangleCount);
        Assert.Equal(edges - portals, inner.LineCount);
        Assert.Equal(portals, borders.LineCount);
        Assert.Equal(DebugColor.Yellow, borders.Lines[0].Color);
    }

    [Fact]
    public void TheTrianglesAreWhereTheMeshIsAndLiftedClearOfTheGround()
    {
        _ = Level();

        DebugDraw draw = Draw(Nothing with { Polygons = true, Lift = 0.2f, PolygonAlpha = 77 });

        Assert.True(draw.TriangleCount > 0);
        foreach (DebugTriangle t in draw.Triangles)
        {
            // The floor is at 0 and the mesh a cell above it; the lift is on top of that.
            Assert.InRange(t.A.Y, 0.2, 0.7);
            Assert.InRange(t.A.X, -14, 14);
            Assert.Equal(77u, t.Color >> 24);
        }
    }

    [Fact]
    public void ADrawingOfAVolumeThatMovedFollowsIt()
    {
        AddFloor();
        Entity volume = AddVolume(0, 0, 3, Volume(tile: 32));
        _ = BakeToFile(volume);
        DebugDraw before = Draw(Nothing with { Polygons = true });
        Ecs.Set(volume, Transform.At(new Double3(40, 3, 0)));
        Frame();

        DebugDraw after = Draw(Nothing with { Polygons = true });

        Assert.Equal(before.TriangleCount, after.TriangleCount);
        Assert.Equal(before.Triangles[0].A.X + 40, after.Triangles[0].A.X, 3);
    }

    [Fact]
    public void AnAgentIsACylinderWithItsVelocityAndPathAndAnObstacleIsItsShape()
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume() with { Dynamic = true });
        _ = BakeToFile(volume);
        Entity agent = Spawn(new Double3(-6, 0, 0));
        Ecs.Set(agent, default(NavAgent));
        Entity box = Spawn(new Double3(0, 1, 6));
        Ecs.Set(box, new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(2, 2, 2) });
        Entity post = Spawn(new Double3(3, 1, 6));
        Ecs.Set(post, new NavObstacle { Radius = 0.5f, Height = 2 });
        Frame();
        Assert.True(Navigation.SetDestination(agent, new Double3(6, 0, 0)));
        for (int i = 0; i < 30; i++)
        {
            Frame();
        }

        DebugDraw idle = Draw(Nothing);
        DebugDraw obstacles = Draw(Nothing with { Obstacles = true });
        DebugDraw agents = Draw(Nothing with { Agents = true });
        DebugDraw paths = Draw(Nothing with { Paths = true });

        Assert.True(idle.IsEmpty);
        Assert.Equal(12 + 36, obstacles.LineCount);                  // a box's twelve edges, a cylinder's two circles of 16 and four sides
        Assert.Equal(0, obstacles.TriangleCount);
        Assert.True(agents.LineCount >= 36 + 1, "a cylinder and an arrow for where it goes");
        Assert.Contains(agents.Lines.ToArray(), line => line.Color == DebugColor.Yellow);
        Assert.Contains(agents.Lines.ToArray(), line => line.Color == DebugColor.Green);
        Assert.True(paths.LineCount >= 1);
        Assert.All(paths.Lines.ToArray(), line => Assert.Equal(DebugColor.Magenta, line.Color));

        // The cylinder stands on the agent: its circles are at its feet and its head.
        Double3 feet = Ecs.ComputeWorldTransform(agent).Position;
        Assert.Contains(agents.Lines.ToArray(), line => System.Math.Abs(line.From.Y - feet.Y) < 0.3 && System.Math.Abs(line.From.X - feet.X) < 0.6);
    }

    [Fact]
    public void AVolumeWithoutAMeshDrawsNothingAndTheDebugSwitchIsAPlainProperty()
    {
        AddFloor();
        _ = AddVolume();
        Frame();

        Assert.True(Draw(new NavDebugOptions()).IsEmpty);
        Assert.False(Navigation.DebugDraw);
        Navigation.DebugDraw = true;
        Assert.True(Navigation.DebugDraw);
    }
}
