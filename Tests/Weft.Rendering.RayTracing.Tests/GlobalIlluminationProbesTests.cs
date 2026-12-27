using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Core.Numerics;
using Weft.Graphics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// Relocation and classification of the probes of a volume, and the visualisation of the probes (Docs/engine/graphics/gi.md): a probe inside geometry is moved out of it, within 0.45 of the spacing, or made inactive when it cannot
/// get out; an inactive probe is not traced and weighs nothing, and is looked at again after a while. The tests read the probes' data (the offsets and states) back from the GPU, and the picture where the light shows it.
/// </summary>
public partial class GlobalIlluminationTests
{
    private readonly record struct Probe(Vector3 Offset, float State)
    {
        public bool Inactive => State >= 1f;
    }

    private static int ProbeIndex(GiGrid grid, int x, int y, int z) => x + (grid.CountX * (y + (grid.CountY * z)));

    /// <summary>The probes of a volume as the GPU holds them now: the offset relocation gave each, and its state.</summary>
    private static Probe[] ReadProbes(Rig rig, ulong key = 1)
    {
        GiVolumeState state = rig.Renderer.GiVolume(key)!;
        byte[] bytes = rig.Renderer.Device.ReadBuffer(state.ProbeData, 0, state.Grid.Probes * 16);
        ReadOnlySpan<Vector4> data = MemoryMarshal.Cast<byte, Vector4>(bytes);
        var probes = new Probe[data.Length];
        for (int i = 0; i < probes.Length; i++)
        {
            probes[i] = new Probe(new Vector3(data[i].X, data[i].Y, data[i].Z), data[i].W);
        }

        return probes;
    }

    private static int Active(IEnumerable<Probe> probes) => probes.Count(p => !p.Inactive);

    /// <summary>A source whose placements, lights and volumes the test moves between frames.</summary>
    private sealed class MovableSource : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public List<GiVolumeSource> Volumes { get; } = [];

        public Vector3 Ambient { get; set; }

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.GiVolumes.AddRange(Volumes);
            into.AmbientSky = Ambient;
            into.AmbientGround = Ambient;
        }
    }

    private static Placement At(GpuModel model, double x, double y, double z) => new(model, new Double3(x, y, z), Quaternion.Identity, Vector3.One);

    private static int Glowing(TestScene scene, float emission) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, SpecularFactor = 0f, EmissiveFactor = new Vector3(emission) });

    // ---- Relocation ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AProbeInsideAColumnIsMovedOutOfItWithinAFractionOfTheSpacingAndStaysThere()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = Matte(model, s_white);
        // The probes (every metre, from x = -3 and z = -3, y = -0.5) at x = 0, z = 0 lie inside the column; its nearest face is the -x one, 0.2 m away.
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(12f, 0.2f, 12f), white)
            .AddBox(new Vector3(0.1f, 2f, 0f), new Vector3(0.6f, 4f, 0.6f), white);
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.6f);
        scene.AmbientGround = new Vector3(0.6f);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 1.5f, 0f), Volume(new Vector3(6f, 4f, 6f))));
        Camera camera = LookingAt(new Double3(0, 3, 5), new Double3(0, 1, 0));

        rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 6);
        GiGrid grid = rig.Renderer.GiVolume(1)!.Grid;
        Assert.Equal((7, 5, 7), (grid.CountX, grid.CountY, grid.CountZ));
        Probe[] early = ReadProbes(rig);
        rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 6);
        Probe[] settled = ReadProbes(rig);

        // The column's box is x from -0.2 to 0.4, z from -0.3 to 0.3. The probes at y = 0.5, 1.5 and 2.5 are inside it.
        float limit = GiMath.MaxOffsetSpacings * grid.Spacing;
        foreach (int y in new[] { 1, 2, 3 })
        {
            int index = ProbeIndex(grid, 3, y, 3);
            Probe probe = settled[index];
            Assert.False(probe.Inactive, $"the probe at y = {y - 0.5} is relocated, not inactive: {probe}");
            Assert.True(MathF.Abs(probe.Offset.X) <= limit + 1e-4f && MathF.Abs(probe.Offset.Y) <= limit + 1e-4f && MathF.Abs(probe.Offset.Z) <= limit + 1e-4f, $"within {limit} m: {probe}");
            bool outside = probe.Offset.X < -0.2f || probe.Offset.X > 0.4f || MathF.Abs(probe.Offset.Z) > 0.3f;
            Assert.True(outside, $"the relocated probe is out of the column: {probe}");
            Assert.True(probe.Offset.Length() > 0.1f, $"moved: {probe}");

            // It settled: a few updates later it is where it was.
            Assert.True((probe.Offset - early[index].Offset).Length() < 1e-3f, $"settled: {early[index]} then {probe}");
        }

        // The probes that were not in anything have not moved.
        Assert.True(settled[ProbeIndex(grid, 0, 2, 0)].Offset.Length() < 1e-4f);
        Assert.True(settled[ProbeIndex(grid, 5, 2, 5)].Offset.Length() < 1e-4f);
        Assert.Equal(settled.Count(probe => !probe.Inactive && probe.Offset.LengthSquared() > 1e-6f), rig.Renderer.GiStats.ProbesRelocated);
    }

    [Fact]
    public void ALargeVolumeCostsTheCpuNoMoreEachFrameThanASmallOne()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(12f, 0.2f, 12f), Matte(model, s_white));
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        Camera camera = LookingAt(new Double3(0, 3, 5), new Double3(0, 1, 0));
        long BytesAFrame(float size)
        {
            scene.GiVolumes.Clear();
            scene.GiVolumes.Add(new GiVolumePlacement(Vector3.Zero, Volume(new Vector3(size))));
            rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 4);
            GiStats stats = rig.Renderer.GiStats;
            Assert.Equal(stats.Probes, stats.ProbesActive + stats.ProbesInactive);
            long before = GC.GetAllocatedBytesForCurrentThread();
            rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 8);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 8;
        }

        long small = BytesAFrame(4f);
        long large = BytesAFrame(30f);   // 29,791 probes, half a megabyte of records
        Assert.InRange(large, 0, small + (64 * 1024));
    }

    [Fact]
    public void ThePathBetweenTwoWallsWhoseProbesAreInsideThemIsLitOnceRelocationHasMovedThemOutAndIsDarkWithoutIt()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = Matte(model, new Vector3(0.5f));
        int glow = Glowing(model, 0.4f);
        // A path 0.9 m wide between two glowing walls 0.4 m thick and 6 m high, 8 m long. The probes (every metre) are at x = -0.5 and 0.5: 5 cm inside the walls, whose inner faces are at x = -0.45 and 0.45.
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(3f, 0.2f, 8f), white)
            .AddBox(new Vector3(-0.65f, 3f, 0f), new Vector3(0.4f, 6f, 8f), glow)
            .AddBox(new Vector3(0.65f, 3f, 0f), new Vector3(0.4f, 6f, 8f), glow);
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(3f, 5f, 6f), hysteresis: 0.9f)));
        Camera camera = LookingAt(new Double3(0, 3.2, 3.6), new Double3(0, 0, 0));

        byte[] with = rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), Frames);
        Vector3 lit = RadianceAt(with, camera, 0, 0, 0);
        GiGrid grid = rig.Renderer.GiVolume(1)!.Grid;
        Probe[] probes = ReadProbes(rig);
        Probe left = probes[ProbeIndex(grid, 1, 1, 3)];       // x = -0.5, y = 0.5, z = 0
        Probe right = probes[ProbeIndex(grid, 2, 1, 3)];
        Assert.True(left.Offset.X > 0.1f && right.Offset.X < -0.1f && !left.Inactive && !right.Inactive, $"the probes moved into the path: {left}, {right}");

        // What the floor shows: the walls' emission (0.4) over the floor's albedo (0.5), less the sliver of sky: 0.185 at most.
        Assert.InRange(lit.Y, 0.12f, 0.22f);

        using var plain = new Rig(Device);
        plain.Renderer.GiNoRelocation = true;
        using RenderScene sceneNo = Dark(plain.Renderer, model);
        sceneNo.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2f, 0f), Volume(new Vector3(3f, 5f, 6f), hysteresis: 0.9f)));
        byte[] without = plain.Render(sceneNo, camera, Rig.Settings(GiMode.Ddgi), Frames);
        Vector3 dark = RadianceAt(without, camera, 0, 0, 0);
        Assert.True(dark.Y < 0.4f * lit.Y, $"without relocation the probes inside the walls leave the path dark: {dark.Y} against {lit.Y}");
        Assert.True(Active(ReadProbes(plain)) == grid.Probes, "without relocation no probe is made inactive either");
    }

    // ---- Classification --------------------------------------------------------------------------------------------------------

    [Fact]
    public void AProbeDeepInsideABlockIsInactiveAndNotTracedAndIsLookedAtAgainWhenTheBlockGoes()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var ground = new TestScene();
        ground.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(16f, 0.2f, 16f), Matte(ground, new Vector3(0.5f)));
        var block = new TestScene();
        block.AddBox(new Vector3(0f, 2f, 0f), new Vector3(4f, 4f, 4f), Matte(block, s_white));
        using GpuModel groundModel = rig.Renderer.CreateModel(ground.ToModel());
        using GpuModel blockModel = rig.Renderer.CreateModel(block.ToModel());
        var source = new MovableSource { Ambient = new Vector3(0.6f) };
        source.Placements.Add(At(groundModel, 0, 0, 0));
        source.Placements.Add(At(blockModel, 0, 0, 0));
        // Probes every metre at y = 0.5 ... 4.5 and x, z from -3 to 3: the block (x and z from -2 to 2, y from 0 to 4) holds the 3 by 4 by 3 ... of them, the ones at its middle more than half a metre from every face.
        source.Volumes.Add(new GiVolumeSource(1, new Double3(0, 2.5, 0), Volume(new Vector3(6f, 4f, 6f))));
        Camera camera = LookingAt(new Double3(0, 5, 9), new Double3(0, 1, 0));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);

        rig.RenderSource(source, camera, gi, 8);
        GiVolumeState volume = rig.Renderer.GiVolume(1)!;
        GiGrid grid = volume.Grid;
        int middle = ProbeIndex(grid, 3, 1, 3);   // x = 0, y = 1.5, z = 0: 1.5 m from the floor of the block, 2 m from its sides
        int open = ProbeIndex(grid, 0, 4, 0);     // a corner above the block's height: in the open
        Probe[] probes = ReadProbes(rig);
        Assert.True(probes[middle].Inactive, $"a probe in the middle of the block cannot get out: {probes[middle]}");
        Assert.False(probes[open].Inactive);
        int inside = 0;
        for (int z = 0; z < grid.CountZ; z++)
        {
            for (int y = 0; y < grid.CountY; y++)
            {
                for (int x = 0; x < grid.CountX; x++)
                {
                    bool inBlock = Math.Abs(x - 3) < 2 && Math.Abs(z - 3) < 2 && y < 4;
                    inside += inBlock && probes[ProbeIndex(grid, x, y, z)].Inactive ? 1 : 0;
                }
            }
        }

        Assert.True(inside >= 3 * 3 * 2, $"the probes in the block's middle are inactive: {inside}");

        // It is not traced: nothing is blended into its tiles any more (they keep what the first updates, before it was classified, left), while a probe in the open holds light and keeps being updated.
        Half[] atlas = ReadIrradiance(rig, 1, out _);
        Vector3 middleBefore = ProbeMean(atlas, volume, middle);
        Vector3 openBefore = ProbeMean(atlas, volume, open);
        Assert.True(openBefore.Y > 0.01f);

        // The overlay's counts agree with the probes (they are read back a few frames late: the probes have settled).
        rig.RenderSource(source, camera, gi, 4);
        Half[] later = ReadIrradiance(rig, 1, out _);
        Assert.Equal(middleBefore, ProbeMean(later, volume, middle));
        Assert.True(ProbeMean(later, volume, open).Y > 0.01f);
        GiStats stats = rig.Renderer.GiStats;
        probes = ReadProbes(rig);
        Assert.Equal(Active(probes), stats.ProbesActive);
        Assert.Equal(grid.Probes - Active(probes), stats.ProbesInactive);

        // The block goes. The probes are looked at again once in 16 of their updates: within that, the one in the middle sees the ground 1.5 m below it and is active, and a frame later it holds light.
        source.Placements.RemoveAt(1);
        rig.RenderSource(source, camera, gi, GiMath.RecheckUpdates + 3);
        probes = ReadProbes(rig);
        Assert.False(probes[middle].Inactive, $"looked at again: {probes[middle]}");
        rig.RenderSource(source, camera, gi, 6);
        atlas = ReadIrradiance(rig, 1, out volume);
        Assert.True(ProbeMean(atlas, volume, middle).Y > 0.01f, "and it holds light now");
    }

    [Fact]
    public void AProbeInsideAThinWallIsMovedOutOrInactiveAndTheDarkRoomBesideItStaysDark()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using RenderScene scene = Dark(rig.Renderer, TwoRooms());
        // The probes (every metre, from x = -7) are at x = 0, in the middle of the 0.2 m wall: its faces are 10 cm away on each side.
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0.5f, 2f, 0f), Volume(new Vector3(15f, 7f, 8f), bias: 0.01f)));
        Camera camera = LookingAt(new Double3(1.5, 1.0, 1.2), new Double3(0.15, 0, 0));
        RenderSettings gi = Rig.Settings(GiMode.Ddgi);

        byte[] with = rig.Render(scene, camera, gi, Frames);
        float dark = Luminance(RadianceAt(with, camera, 0.15, 0, 0, radius: 0));
        GiGrid grid = rig.Renderer.GiVolume(1)!.Grid;
        Probe[] probes = ReadProbes(rig);
        int moved = 0;
        int inWall = 0;
        for (int z = 0; z < grid.CountZ; z++)
        {
            for (int y = 0; y < grid.CountY; y++)
            {
                // The wall is 4 m high from the floor (y = 0), 6.4 m long; the probes are at y = -1.5 + k and z = -4 + k.
                float py = -1.5f + y;
                float pz = -4f + z;
                if (py < 0.6f || py > 3.4f || MathF.Abs(pz) > 2.9f)
                {
                    continue;
                }

                Probe probe = probes[ProbeIndex(grid, 7, y, z)];
                inWall++;
                moved += probe.Inactive || MathF.Abs(probe.Offset.X) >= 0.15f ? 1 : 0;
            }
        }

        Assert.True(inWall >= 8 && moved == inWall, $"the {inWall} probes in the wall are relocated out of it or inactive: {moved}");
        Assert.True(dark < 0.01f, $"the dark room's floor beside the wall: {dark}");
    }

    [Fact]
    public void WithoutRelocationEveryProbeStaysActiveWhereItIsInTheGrid()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        rig.Renderer.GiNoRelocation = true;
        var model = new TestScene();
        model.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(12f, 0.2f, 12f), Matte(model, s_white))
            .AddBox(new Vector3(0.1f, 2f, 0f), new Vector3(0.6f, 4f, 0.6f), Matte(model, s_white));
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 1.5f, 0f), Volume(new Vector3(6f, 4f, 6f))));
        Camera camera = LookingAt(new Double3(0, 3, 5), new Double3(0, 1, 0));

        rig.Render(scene, camera, Rig.Settings(GiMode.Ddgi), 4);
        Assert.DoesNotContain("GI relocate", rig.Passes);
        Probe[] probes = ReadProbes(rig);
        Assert.All(probes, p => Assert.True(p.Offset == Vector3.Zero && p.State == 0f));
    }

    // ---- The visualisation -----------------------------------------------------------------------------------------------------

    [Fact]
    public void TheProbeVisualisationDrawsOneSphereForEachActiveProbeAndNothingIsAddedWhenItIsOff()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var ground = new TestScene();
        ground.AddBox(new Vector3(0f, -0.1f, 0f), new Vector3(16f, 0.2f, 16f), Matte(ground, new Vector3(0.5f)))
            .AddBox(new Vector3(0f, 2f, 0f), new Vector3(4f, 4f, 4f), Matte(ground, s_white));
        using RenderScene scene = rig.Renderer.CreateScene(ground.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.6f);
        scene.AmbientGround = new Vector3(0.6f);
        scene.GiVolumes.Add(new GiVolumePlacement(new Vector3(0f, 2.5f, 0f), Volume(new Vector3(6f, 4f, 6f))));
        Camera camera = LookingAt(new Double3(0, 5, 9), new Double3(0, 1, 0));

        RenderSettings off = Rig.Settings(GiMode.Ddgi);
        byte[] plain = rig.Render(scene, camera, off, 8);
        byte[] plainNext = rig.Render(scene, camera, off, 1);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI probes", StringComparison.Ordinal));
        Assert.Null(rig.Renderer.GiVolume(1)!.VisArguments);

        // With the toggle on, the gather and the draw are in the frame, and the draw's instance count is what the gather counted: the active probes. The inactive ones are not drawn.
        RenderSettings on = Rig.Settings(GiMode.Ddgi);
        on.GiDebugProbes = true;
        byte[] drawn = rig.Render(scene, camera, on, 1);
        Assert.Contains("GI probes gather", rig.Passes);
        Assert.Contains("GI probes", rig.Passes);
        GiVolumeState volume = rig.Renderer.GiVolume(1)!;
        Probe[] probes = ReadProbes(rig);
        Assert.True(Active(probes) < volume.Grid.Probes && Active(probes) > 0, "some probes are inactive (the ones inside the block)");
        uint[] arguments = MemoryMarshal.Cast<byte, uint>(rig.Renderer.Device.ReadBuffer(volume.VisArguments!, 0, 64)).ToArray();
        Assert.Equal((uint)Active(probes), arguments[1]);
        Assert.Equal(0u, arguments[9]);
        Assert.True(arguments[0] > 0 && arguments[0] % 3 == 0);
        Assert.True(Changed(plainNext, drawn) > 150 && Changed(plain, plainNext) < 20, $"the spheres are in the picture: {Changed(plainNext, drawn)} pixels changed, against {Changed(plain, plainNext)} between two frames without them");

        // With the second toggle the inactive probes are listed (and drawn small and grey) too.
        on.GiDebugInactive = true;
        rig.Render(scene, camera, on, 1);
        probes = ReadProbes(rig);
        arguments = MemoryMarshal.Cast<byte, uint>(rig.Renderer.Device.ReadBuffer(volume.VisArguments!, 0, 64)).ToArray();
        Assert.Equal((uint)Active(probes), arguments[1]);
        Assert.Equal((uint)(volume.Grid.Probes - Active(probes)), arguments[9]);

        // And off again, nothing of it is in the frame.
        rig.Render(scene, camera, off, 1);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("GI probes", StringComparison.Ordinal));
    }

    /// <summary>How many pixels differ by more than 24 in a channel.</summary>
    private static int Changed(byte[] a, byte[] b)
    {
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > 24 || Math.Abs(a[i + 1] - b[i + 1]) > 24 || Math.Abs(a[i + 2] - b[i + 2]) > 24)
            {
                count++;
            }
        }

        return count;
    }
}
