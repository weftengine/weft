using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The terrain's choice of patches (<see cref="TerrainSelector"/>) against a brute-force twin that works on the grid of leaf cells: the patches cover the ground exactly once, neighbours differ by one level at most, the edge
/// flags say what each side borders, the vertices of neighbouring patches meet without a crack (<see cref="TerrainMath"/> is the shader's twin), a level has finished morphing before it is replaced, a view's volume culls and the cap on
/// patches holds. No device.
/// </summary>
public class TerrainSelectorTests
{
    private const int Samples = 1025;   // 32 leaves a side, 6 levels

    // A hilly ground of 1024 m, 0 to 80 metres: the boxes of the nodes differ a lot.
    private static readonly Lazy<TerrainData> s_ground = new(() => Ground(1));

    private static TerrainData Ground(int seed)
    {
        var asset = new TerrainAsset { HeightsFile = "g.png", Size = 1024f, Samples = Samples, MinHeight = 0f, MaxHeight = 80f };
        var random = new Random(seed);
        float phaseX = random.NextSingle() * 6f;
        float phaseZ = random.NextSingle() * 6f;
        var heights = new ushort[Samples * Samples];
        for (int z = 0; z < Samples; z++)
        {
            for (int x = 0; x < Samples; x++)
            {
                float h = 40f + (22f * MathF.Sin((x * 0.021f) + phaseX) * MathF.Cos((z * 0.017f) + phaseZ)) + (14f * MathF.Sin((x + z) * 0.07f));
                heights[(z * Samples) + x] = TerrainData.ToRaw(asset, h);
            }
        }

        return new TerrainData(asset, heights);
    }

    private static IEnumerable<Vector3> Origins()
    {
        // The corner of the ground relative to the camera: the camera over the middle, over a corner, on the ground, high above, far away on each side.
        yield return new Vector3(-512f, -60f, -512f);
        yield return new Vector3(0f, -40f, 0f);
        yield return new Vector3(-1000f, -45f, -30f);
        yield return new Vector3(-300f, -500f, -700f);
        yield return new Vector3(-5000f, -100f, -9000f);
        yield return new Vector3(2000f, 0f, 1500f);
        var random = new Random(7);
        for (int i = 0; i < 40; i++)
        {
            yield return new Vector3(-(random.NextSingle() * 1100f), -(random.NextSingle() * 300f) + 20f, -(random.NextSingle() * 1100f));
        }
    }

    /// <summary>The leaf cell grid: the level of the node that covers each cell (or -1), and how many nodes cover it.</summary>
    private static (int[,] Levels, int[,] Covers) Grid(TerrainData data, IEnumerable<TerrainNode> nodes)
    {
        int across = data.LeavesAcross;
        var levels = new int[across, across];
        var covers = new int[across, across];
        for (int z = 0; z < across; z++)
        {
            for (int x = 0; x < across; x++)
            {
                levels[x, z] = -1;
            }
        }

        foreach (TerrainNode node in nodes)
        {
            int span = 1 << node.Level;
            for (int dz = 0; dz < span; dz++)
            {
                for (int dx = 0; dx < span; dx++)
                {
                    int x = (node.X * span) + dx;
                    int z = (node.Z * span) + dz;
                    levels[x, z] = node.Level;
                    covers[x, z]++;
                }
            }
        }

        return (levels, covers);
    }

    private static float Distance(TerrainData data, Vector3 origin, int level, int x, int z)
    {
        data.NodeBounds(level, x, z, out Vector3 min, out Vector3 max);
        Vector3 center = origin + ((min + max) * 0.5f);
        Vector3 extents = (max - min) * 0.5f;
        return Vector3.Max(Vector3.Abs(center) - extents, Vector3.Zero).Length();
    }

    /// <summary>The twin: the leaf cells' levels by the plain rule (split what is within the next finer level's range), then the balance by repeating "split what has a neighbour two levels finer" until it holds.</summary>
    private static int[,] BruteForce(TerrainData data, Vector3 origin, float scale)
    {
        int across = data.LeavesAcross;
        var levels = new int[across, across];
        void Assign(int level, int x, int z)
        {
            if (level > 0 && Distance(data, origin, level, x, z) < TerrainSelector.Range(data, level - 1, scale))
            {
                for (int c = 0; c < 4; c++)
                {
                    Assign(level - 1, (x * 2) + (c & 1), (z * 2) + (c >> 1));
                }

                return;
            }

            int span = 1 << level;
            for (int dz = 0; dz < span; dz++)
            {
                for (int dx = 0; dx < span; dx++)
                {
                    levels[(x * span) + dx, (z * span) + dz] = level;
                }
            }
        }

        Assign(data.LevelCount - 1, 0, 0);
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int z = 0; z < across; z++)
            {
                for (int x = 0; x < across; x++)
                {
                    foreach ((int dx, int dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                    {
                        int nx = x + dx;
                        int nz = z + dz;
                        if ((uint)nx >= (uint)across || (uint)nz >= (uint)across || levels[nx, nz] < levels[x, z] + 2)
                        {
                            continue;
                        }

                        // The neighbour's node is split: its cells go one level down.
                        int level = levels[nx, nz];
                        int span = 1 << level;
                        int x0 = nx / span * span;
                        int z0 = nz / span * span;
                        for (int cz = z0; cz < z0 + span; cz++)
                        {
                            for (int cx = x0; cx < x0 + span; cx++)
                            {
                                levels[cx, cz] = level - 1;
                            }
                        }

                        changed = true;
                    }
                }
            }
        }

        return levels;
    }

    [Fact]
    public void ThePatchesCoverTheGroundExactlyOnceAndAreTheBruteForceTwinsChoice()
    {
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        foreach (Vector3 origin in Origins())
        {
            selector.Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
            (int[,] levels, int[,] covers) = Grid(data, selector.Nodes);
            int[,] twin = BruteForce(data, origin, 5f);
            for (int z = 0; z < data.LeavesAcross; z++)
            {
                for (int x = 0; x < data.LeavesAcross; x++)
                {
                    Assert.True(covers[x, z] == 1, $"cell {x},{z} is covered {covers[x, z]} times from {origin}");
                    Assert.True(levels[x, z] == twin[x, z], $"cell {x},{z} is level {levels[x, z]}, the twin says {twin[x, z]} (from {origin})");
                }
            }

            // Each node is whole: its cells all have its level.
            Assert.Equal(selector.Nodes.Count, selector.Nodes.Distinct().Count());
        }
    }

    [Fact]
    public void NeighbouringPatchesDifferByOneLevelAtMost()
    {
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        foreach (Vector3 origin in Origins())
        {
            selector.Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
            (int[,] levels, _) = Grid(data, selector.Nodes);
            int across = data.LeavesAcross;
            for (int z = 0; z < across; z++)
            {
                for (int x = 0; x < across; x++)
                {
                    if (x + 1 < across)
                    {
                        Assert.True(Math.Abs(levels[x, z] - levels[x + 1, z]) <= 1, $"levels {levels[x, z]} and {levels[x + 1, z]} meet at {x},{z} from {origin}");
                    }

                    if (z + 1 < across)
                    {
                        Assert.True(Math.Abs(levels[x, z] - levels[x, z + 1]) <= 1, $"levels {levels[x, z]} and {levels[x, z + 1]} meet at {x},{z} from {origin}");
                    }
                }
            }
        }
    }

    [Fact]
    public void TheEdgeFlagsSayWhatEachSideBorders()
    {
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        foreach (Vector3 origin in Origins())
        {
            selector.Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
            (int[,] levels, _) = Grid(data, selector.Nodes);
            int across = data.LeavesAcross;
            foreach (TerrainNode node in selector.Nodes)
            {
                int span = 1 << node.Level;
                for (int side = 0; side < 4; side++)
                {
                    // The cell just outside the middle of the side.
                    int cx = side == 0 ? (node.X * span) - 1 : side == 1 ? (node.X + 1) * span : (node.X * span) + (span / 2);
                    int cz = side == 2 ? (node.Z * span) - 1 : side == 3 ? (node.Z + 1) * span : (node.Z * span) + (span / 2);
                    TerrainEdges coarser = (TerrainEdges)(1 << side);
                    TerrainEdges finer = (TerrainEdges)(16 << side);
                    if ((uint)cx >= (uint)across || (uint)cz >= (uint)across)
                    {
                        Assert.Equal(TerrainEdges.None, node.Edges & (coarser | finer));
                        continue;
                    }

                    int other = levels[cx, cz];
                    // A higher level is a coarser patch.
                    Assert.True(other > node.Level == ((node.Edges & coarser) != 0), $"node {node} side {side}: the cell {cx},{cz} outside is level {other}, from {origin}");
                    Assert.True(other < node.Level == ((node.Edges & finer) != 0), $"node {node} side {side}: the cell {cx},{cz} outside is level {other}, from {origin}");
                }
            }
        }
    }

    // How far apart two neighbouring patches' vertices are along their shared side, worst over all the sides of a selection, with the vertices morphed by ranges made from `morphScale` (which the selection used 5 for) and the
    // nodes' edge flags used or left out.
    private static float WorstCrack(TerrainData data, Vector3 origin, float morphScale, bool useFlags, out int sides)
    {
        var selector = new TerrainSelector();
        selector.Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
        var byCell = new Dictionary<(int, int), TerrainNode>();
        foreach (TerrainNode node in selector.Nodes)
        {
            int span = 1 << node.Level;
            for (int dz = 0; dz < span; dz++)
            {
                for (int dx = 0; dx < span; dx++)
                {
                    byCell[((node.X * span) + dx, (node.Z * span) + dz)] = node;
                }
            }
        }

        float worst = 0f;
        sides = 0;
        foreach (TerrainNode a in selector.Nodes)
        {
            int span = 1 << a.Level;
            for (int along = 0; along < span; along++)
            {
                foreach (bool alongX in new[] { false, true })
                {
                    // The neighbour past the +x side (or the +z side) of a, one cell of the side at a time.
                    int cx = alongX ? (a.X * span) + along : (a.X + 1) * span;
                    int cz = alongX ? (a.Z + 1) * span : (a.Z * span) + along;
                    if (!byCell.TryGetValue((cx, cz), out TerrainNode b))
                    {
                        continue;
                    }

                    sides++;
                    worst = Math.Max(worst, SideCrack(data, useFlags ? a : a with { Edges = TerrainEdges.None }, useFlags ? b : b with { Edges = TerrainEdges.None }, origin, morphScale, alongX));
                }
            }
        }

        return worst;
    }

    // The shared side of a (at the lower x or z) and b: every vertex of the finer one on it is at the height of the coarser one's edge there (a straight line between its vertices).
    private static float SideCrack(TerrainData data, TerrainNode a, TerrainNode b, Vector3 origin, float morphScale, bool alongX)
    {
        Vector3[] Edge(TerrainNode node, bool far)
        {
            var edge = new Vector3[TerrainMath.PatchVertices];
            for (int i = 0; i < edge.Length; i++)
            {
                int vx = alongX ? i : (far ? TerrainMath.PatchQuads : 0);
                int vz = alongX ? (far ? TerrainMath.PatchQuads : 0) : i;
                edge[i] = TerrainMath.Vertex(data, node, vx, vz, origin, morphScale);
            }

            return edge;
        }

        Vector3[] edgeA = Edge(a, far: true);
        Vector3[] edgeB = Edge(b, far: false);
        float HeightAt(Vector3[] edge, float t)
        {
            for (int i = 0; i + 1 < edge.Length; i++)
            {
                float t0 = alongX ? edge[i].X : edge[i].Z;
                float t1 = alongX ? edge[i + 1].X : edge[i + 1].Z;
                if (t >= t0 - 1e-3f && t <= t1 + 1e-3f)
                {
                    float k = t1 > t0 ? Math.Clamp((t - t0) / (t1 - t0), 0f, 1f) : 0f;
                    return edge[i].Y + ((edge[i + 1].Y - edge[i].Y) * k);
                }
            }

            return float.NaN;
        }

        Vector3[] finer = a.Level <= b.Level ? edgeA : edgeB;
        Vector3[] coarser = a.Level <= b.Level ? edgeB : edgeA;
        float worst = 0f;
        foreach (Vector3 v in finer)
        {
            float at = HeightAt(coarser, alongX ? v.X : v.Z);
            if (!float.IsNaN(at))   // the finer side is longer than the coarser one's only where they do not share the stretch
            {
                worst = Math.Max(worst, Math.Abs(at - v.Y));
            }
        }

        return worst;
    }

    [Fact]
    public void TheVerticesOfNeighbouringPatchesMeetWithoutACrack()
    {
        TerrainData data = s_ground.Value;
        int checkedSides = 0;
        foreach (Vector3 origin in Origins())
        {
            Assert.True(WorstCrack(data, origin, 5f, useFlags: true, out int sides) < 2e-3f, $"a crack from {origin}");
            checkedSides += sides;
        }

        Assert.True(checkedSides > 1000, $"{checkedSides} sides checked");
    }

    [Fact]
    public void TheEdgeFlagsKeepTheSidesTogetherWhateverTheMorphRangesAre()
    {
        // The ranges the selection chooses make every vertex of a finer patch's side morph all the way before a coarser one can be its neighbour, so the flags are what guarantees it (float rounding at the range, a mismatch
        // between the selection's and the draw's ranges): with ranges twice as long as the ones the patches were chosen by, the vertices on a side do not match without the flags, and do with them.
        TerrainData data = s_ground.Value;
        float without = 0f;
        foreach (Vector3 origin in Origins())
        {
            Assert.True(WorstCrack(data, origin, 10f, useFlags: true, out _) < 2e-3f, $"a crack with the flags from {origin}");
            without = Math.Max(without, WorstCrack(data, origin, 10f, useFlags: false, out _));
        }

        Assert.True(without > 0.01f, $"without the flags the worst crack is {without} m: the test does not see them");
    }

    [Fact]
    public void ALevelHasFinishedMorphingWhereItsParentTakesItsPlaceAndTheParentHasNotStarted()
    {
        TerrainData data = s_ground.Value;
        foreach (Vector3 origin in Origins())
        {
            for (int level = 0; level + 1 < data.LevelCount; level++)
            {
                (float start, float end) = TerrainSelector.MorphRange(data, level, 5f);
                (float parentStart, _) = TerrainSelector.MorphRange(data, level + 1, 5f);
                int across = data.NodesAcross(level + 1);
                for (int z = 0; z < across; z++)
                {
                    for (int x = 0; x < across; x++)
                    {
                        // The parent is drawn instead of its children when it is at least a range of the children's level away.
                        float distance = Distance(data, origin, level + 1, x, z);
                        if (distance < TerrainSelector.Range(data, level, 5f))
                        {
                            continue;
                        }

                        // Every vertex of the children is at least that far: complete.
                        for (int c = 0; c < 4; c++)
                        {
                            int cx = (x * 2) + (c & 1);
                            int cz = (z * 2) + (c >> 1);
                            foreach ((int vx, int vz) in new[] { (0, 0), (32, 0), (0, 32), (32, 32), (16, 16), (1, 1), (31, 31) })
                            {
                                Vector3 v = TerrainMath.Vertex(data, new TerrainNode(level, cx, cz, TerrainEdges.None), vx, vz, 0f) + origin;
                                Assert.True(TerrainMath.Morph(v.Length(), start, end) >= 1f - 1e-4f, $"a vertex of level {level} at {v.Length()} m has morphed {TerrainMath.Morph(v.Length(), start, end)}");
                            }
                        }

                        // The parent's own vertices start to morph at a distance of 1.7 ranges: for a node whose box is not taller than that margin, they have not yet where it replaces its children.
                        data.NodeBounds(level + 1, x, z, out Vector3 min, out Vector3 max);
                        float margin = (max - min).Length();
                        if (distance <= TerrainSelector.Range(data, level, 5f) + 1f && margin <= parentStart - TerrainSelector.Range(data, level, 5f))
                        {
                            foreach ((int vx, int vz) in new[] { (0, 0), (32, 0), (0, 32), (32, 32), (16, 16), (1, 1), (31, 31) })
                            {
                                Vector3 v = TerrainMath.Vertex(data, new TerrainNode(level + 1, x, z, TerrainEdges.None), vx, vz, 0f) + origin;
                                Assert.Equal(0f, TerrainMath.Morph(v.Length(), parentStart, TerrainSelector.MorphRange(data, level + 1, 5f).End));
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void AFullyMorphedVertexIsOnTheNextLevelsSurface()
    {
        // The surface a level has with every odd vertex moved all the way is the surface of the level above (its triangles are split along the same diagonal): at the vertices of the finer grid, the heights are the coarser triangles' heights.
        TerrainData data = s_ground.Value;
        var node = new TerrainNode(2, 3, 5, TerrainEdges.None);
        var parent = new TerrainNode(3, 1, 2, TerrainEdges.None);
        for (int vz = 0; vz <= 32; vz++)
        {
            for (int vx = 0; vx <= 32; vx++)
            {
                Vector3 fine = TerrainMath.Vertex(data, node, vx, vz, 1f);

                // The parent's vertices around this place: the node is the parent's quarter at (1, 0) (x 3 is odd, z 5 is odd: the +x/+z quarter).
                float parentX = (((node.X & 1) * 32) + vx) / 2f;
                float parentZ = (((node.Z & 1) * 32) + vz) / 2f;
                int px = (int)MathF.Floor(parentX);
                int pz = (int)MathF.Floor(parentZ);
                float fx = parentX - px;
                float fz = parentZ - pz;
                int x0 = Math.Min(px, 31);
                int z0 = Math.Min(pz, 31);
                float h00 = TerrainMath.Vertex(data, parent, x0, z0, 0f).Y;
                float h10 = TerrainMath.Vertex(data, parent, x0 + 1, z0, 0f).Y;
                float h01 = TerrainMath.Vertex(data, parent, x0, z0 + 1, 0f).Y;
                float h11 = TerrainMath.Vertex(data, parent, x0 + 1, z0 + 1, 0f).Y;
                fx = parentX - x0;
                fz = parentZ - z0;

                // The quad's two triangles along (x, z)-(x + 1, z + 1): the lower-left one has x >= z... (x, z) (x, z + 1) (x + 1, z + 1) has z >= x.
                float expected = fz >= fx ? h00 + ((h01 - h00) * fz) + ((h11 - h01) * fx) : h00 + ((h10 - h00) * fx) + ((h11 - h10) * fz);
                Assert.True(Math.Abs(fine.Y - expected) < 2e-3f, $"vertex {vx},{vz}: {fine.Y} against the parent's surface {expected}");
            }
        }
    }

    [Fact]
    public void OnlyThePatchesInTheViewsVolumeAreDrawnAndTheyCoverWhatIsSeen()
    {
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        // A camera over the ground looking along +x with a 60 degree field of view.
        var right = new Vector3(0, 0, 1);
        var up = Vector3.UnitY;
        var forward = Vector3.UnitX;
        Frustum frustum = Frustum.FromCamera(right, up, forward, MathF.Tan(0.5f), 16f / 9f, 0.1f);
        foreach (Vector3 origin in new[] { new Vector3(-100f, -60f, -512f), new Vector3(-700f, -80f, -300f), new Vector3(-20f, -50f, -900f) })
        {
            int all = new TerrainSelector().Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
            int seen = selector.Select(data, origin, TerrainCull.ForFrustum(frustum), 5f, int.MaxValue);
            Assert.True(seen < all, $"{seen} patches in view of {all}");
            foreach (TerrainNode node in selector.Nodes)
            {
                data.NodeBounds(node.Level, node.X, node.Z, out Vector3 min, out Vector3 max);
                Assert.True(frustum.Intersects(origin + ((min + max) * 0.5f), (max - min) * 0.5f), $"a patch of level {node.Level} is drawn outside the view");
            }

            // Every leaf cell whose box is in the view is covered by a patch.
            (_, int[,] covers) = Grid(data, selector.Nodes);
            for (int z = 0; z < data.LeavesAcross; z++)
            {
                for (int x = 0; x < data.LeavesAcross; x++)
                {
                    data.NodeBounds(0, x, z, out Vector3 min, out Vector3 max);
                    if (frustum.Intersects(origin + ((min + max) * 0.5f), (max - min) * 0.5f))
                    {
                        Assert.True(covers[x, z] == 1, $"cell {x},{z} is in view and covered {covers[x, z]} times");
                    }
                    else
                    {
                        // Out of view: covered by a patch that is in view, or by none.
                        Assert.True(covers[x, z] <= 1);
                    }
                }
            }
        }
    }

    [Fact]
    public void ASunCascadeSelectsWhatItsBoxTouches()
    {
        TerrainData data = s_ground.Value;
        var camera = new Camera { Position = new Weft.Core.Numerics.Double3(500, 60, 900), VerticalFov = 1f };
        camera.LookAt(new Weft.Core.Numerics.Double3(450, 40, 300));
        Vector3 toSun = Vector3.Normalize(new Vector3(0.6f, 0.5f, 0.2f));
        var origin = new Vector3(-500f, -60f, -900f);   // the corner of the ground relative to the camera
        var selector = new TerrainSelector();
        int sum = 0;
        for (int c = 0; c < 3; c++)
        {
            CascadeData cascade = ShadowMath.ComputeDirectionalCascade(camera, 16f / 9f, toSun, 1f + (c * 60f), 1f + ((c + 1) * 60f), 2048, 200f);
            int count = selector.Select(data, origin, TerrainCull.ForCascade(cascade), 5f, int.MaxValue);
            sum += count;
            foreach (TerrainNode node in selector.Nodes)
            {
                data.NodeBounds(node.Level, node.X, node.Z, out Vector3 min, out Vector3 max);
                Assert.True(ShadowMath.IntersectsOrtho(origin + ((min + max) * 0.5f), (max - min) * 0.5f, cascade), $"a patch outside cascade {c}'s box");
            }

            (_, int[,] covers) = Grid(data, selector.Nodes);
            for (int z = 0; z < data.LeavesAcross; z++)
            {
                for (int x = 0; x < data.LeavesAcross; x++)
                {
                    data.NodeBounds(0, x, z, out Vector3 min, out Vector3 max);
                    if (ShadowMath.IntersectsOrtho(origin + ((min + max) * 0.5f), (max - min) * 0.5f, cascade))
                    {
                        Assert.Equal(1, covers[x, z]);
                    }
                }
            }
        }

        Assert.True(sum > 0);
    }

    [Fact]
    public void TheCapOnPatchesHoldsAndIsSaidWhenItMakesTheRangesSmaller()
    {
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        Vector3 origin = new(-512f, -45f, -512f);   // on the ground, in the middle: the most patches
        int free = selector.Select(data, origin, TerrainCull.None, 5f, int.MaxValue);
        Assert.False(selector.Capped);
        Assert.Equal(5f, selector.RangeScale);
        Assert.True(free > 40, $"{free} patches uncapped");

        int cap = free / 2;
        int capped = selector.Select(data, origin, TerrainCull.None, 5f, cap);
        Assert.True(selector.Capped);
        Assert.True(capped <= cap, $"{capped} patches of a cap of {cap}");
        Assert.True(selector.RangeScale < 5f);

        // Still the whole ground, once, balanced.
        (int[,] levels, int[,] covers) = Grid(data, selector.Nodes);
        for (int z = 0; z < data.LeavesAcross; z++)
        {
            for (int x = 0; x < data.LeavesAcross; x++)
            {
                Assert.Equal(1, covers[x, z]);
                if (x + 1 < data.LeavesAcross)
                {
                    Assert.True(Math.Abs(levels[x, z] - levels[x + 1, z]) <= 1);
                }
            }
        }

        // The smaller ranges are what the morph is made from: the twin by the scale the selector says it used.
        int[,] twin = BruteForce(data, origin, selector.RangeScale);
        for (int z = 0; z < data.LeavesAcross; z++)
        {
            for (int x = 0; x < data.LeavesAcross; x++)
            {
                Assert.Equal(twin[x, z], levels[x, z]);
            }
        }

        // A cap under what the top of the tree needs gives what fits: never more than the cap.
        Assert.True(selector.Select(data, origin, TerrainCull.None, 5f, 1) <= 1);
    }

    [Fact]
    public void TheDefaultCapHoldsForTheGroundTheDocumentationDescribes()
    {
        // 1 km of ground, the camera on it: far fewer patches than the cap.
        TerrainData data = s_ground.Value;
        var selector = new TerrainSelector();
        int most = 0;
        foreach (Vector3 origin in Origins())
        {
            most = Math.Max(most, selector.Select(data, origin, TerrainCull.None));
            Assert.False(selector.Capped);
        }

        Assert.True(most < TerrainSelector.DefaultMaxNodes / 4, $"{most} patches at the most");
    }
}
