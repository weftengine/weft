using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

// What the queries drew while PhysicsWorld.DebugQueries was on: each query makes a little picture of what it asked and found, the last DebugQueryCapacity are kept, and DrawQueryDebug puts them in a DebugDraw.
public sealed unsafe partial class PhysicsWorld
{
    private const int DebugQueryCapacity = 64;

    private readonly Queue<DebugDraw> _debugQueries = new();

    /// <summary>
    /// Draw what the queries ask and find (rays, the shapes swept and where they stop, the shapes of overlaps, the closest points, the points looked at, and the hits as red marks with their normals) over the world,
    /// so that a game maker sees what a script asks for. The last 64 queries since the picture was last drawn are kept. The host that renders the world calls <see cref="DrawQueryDebug"/> for this; scripts turn it
    /// on with <c>physics.debug_queries = true</c>. It costs a little for each query, so it is for developing, not for shipping.
    /// </summary>
    [Property]
    public bool DebugQueries { get; set; }

    /// <summary>Adds what the queries drew since the last call to <paramref name="draw"/> (for the last 64 of them) and forgets it. Does nothing when <see cref="DebugQueries"/> is off.</summary>
    /// <param name="draw">Where the lines go.</param>
    public void DrawQueryDebug(DebugDraw draw)
    {
        System.ArgumentNullException.ThrowIfNull(draw);
        ThrowIfDisposed();
        if (!DebugQueries)
        {
            _debugQueries.Clear();
            return;
        }

        foreach (DebugDraw query in _debugQueries)
        {
            draw.AddLines(query.Lines);
        }

        _debugQueries.Clear();
    }

    private DebugDraw BeginDebugQuery()
    {
        if (_debugQueries.Count >= DebugQueryCapacity)
        {
            _ = _debugQueries.Dequeue();
        }

        var picture = new DebugDraw();
        _debugQueries.Enqueue(picture);
        return picture;
    }

    private static void HitMark(DebugDraw picture, Double3 point, Vector3 normal)
    {
        picture.Sphere(point, 0.05f, DebugColor.Red, 8);
        picture.Arrow(point, point + (normal * 0.4f), DebugColor.Green);
    }

    // The outline of a shape at a pose, as Jolt draws it, copied out of its collector (which is shared by the whole process).
    private static void ShapeOutline(DebugDraw picture, AjShape* shape, Double3 position, Quaternion rotation, uint color)
    {
        lock (s_debugGate)
        {
            JoltApi.DebugClear();
            JoltApi.ShapeDrawDebug(shape, Convert.ToJolt(position), Convert.ToJolt(rotation), color, true);
            picture.AddLines(new System.ReadOnlySpan<DebugLine>(JoltApi.DebugLines(), (int)JoltApi.DebugLineCount()));
            JoltApi.DebugClear();
        }
    }

    private void DebugRay(Double3 origin, Vector3 reach, List<PhysicsHit> hits)
    {
        DebugDraw picture = BeginDebugQuery();
        picture.Line(origin, origin + reach, hits.Count > 0 ? DebugColor.Yellow : DebugColor.Gray);
        foreach (PhysicsHit hit in hits)
        {
            HitMark(picture, hit.Point, hit.Normal);
        }
    }

    private void DebugCast(AjShape* shape, Double3 position, Quaternion rotation, Vector3 reach, PhysicsHit? first, List<PhysicsHit>? all = null)
    {
        DebugDraw picture = BeginDebugQuery();
        float stop = first?.Fraction ?? 1;
        Double3 end = position + (reach * stop);
        ShapeOutline(picture, shape, position, rotation, DebugColor.Cyan);
        ShapeOutline(picture, shape, end, rotation, first is null ? DebugColor.Cyan : DebugColor.Orange);
        picture.Line(position, end, first is null ? DebugColor.Gray : DebugColor.Yellow);
        if (all is not null)
        {
            foreach (PhysicsHit hit in all)
            {
                HitMark(picture, hit.Point, hit.Normal);
            }
        }
        else if (first is { } one)
        {
            HitMark(picture, one.Point, one.Normal);
        }
    }

    private void DebugOverlap(AjShape* shape, Double3 position, Quaternion rotation, List<PhysicsHit> hits)
    {
        DebugDraw picture = BeginDebugQuery();
        ShapeOutline(picture, shape, position, rotation, hits.Count > 0 ? DebugColor.Orange : DebugColor.Cyan);
        foreach (PhysicsHit hit in hits)
        {
            HitMark(picture, hit.Point, hit.Normal);
        }
    }

    private void DebugClosestPoint(Double3 point, Double3? found)
    {
        DebugDraw picture = BeginDebugQuery();
        picture.Sphere(point, 0.05f, DebugColor.Cyan, 8);
        if (found is { } closest)
        {
            picture.Line(point, closest, DebugColor.Magenta);
            picture.Sphere(closest, 0.05f, DebugColor.Red, 8);
        }
    }

    private void DebugPoint(Double3 point, int count)
    {
        DebugDraw picture = BeginDebugQuery();
        uint color = count > 0 ? DebugColor.Red : DebugColor.Cyan;
        picture.Line(point - new Double3(0.1, 0, 0), point + new Double3(0.1, 0, 0), color);
        picture.Line(point - new Double3(0, 0.1, 0), point + new Double3(0, 0.1, 0), color);
        picture.Line(point - new Double3(0, 0, 0.1), point + new Double3(0, 0, 0.1), color);
    }
}
