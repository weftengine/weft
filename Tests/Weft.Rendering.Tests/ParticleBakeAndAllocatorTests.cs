using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Effects;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>What the particle renderer works out on the CPU before the GPU sees it: where in the pool each emitter's slots are, and the record each emitter is baked into. No GPU.</summary>
public class ParticleBakeAndAllocatorTests
{
    [Fact]
    public void TheKindsOfARecordAreTheirNumbersAfterTheBakeIsOptimised()
    {
        // Baked again and again for a while, so that the JIT compiles the bake's optimised code (after 30 calls, in the background): that code once read four bytes for an enum of one, and the fields after it got into the
        // kind. The shape's and the blend's neighbours are not zero here.
        EmitterDesc emitter = new() { ShapeKind = EmitterShapeKind.Cone, ShapeSurface = true, Blend = ParticleBlend.Premultiplied, Space = EmitterSpace.Local, FrameOverLife = true, RandomFrame = true };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int calls = 0;
        while (clock.Elapsed < TimeSpan.FromSeconds(1.5))
        {
            GpuEmitter record = ParticleBake.Bake(emitter);
            Assert.Equal((uint)EmitterShapeKind.Cone, BitConverter.SingleToUInt32Bits(record.Shape.X));
            Assert.Equal((uint)ParticleBlend.Premultiplied, BitConverter.SingleToUInt32Bits(record.Render.Z));
            if (++calls % 100 == 0)
            {
                System.Threading.Thread.Sleep(10);
            }
        }
    }

    [Fact]
    public void TheAllocatorHandsOutRunsFromTheStartAndFailsWhenFull()
    {
        var allocator = new ParticleRangeAllocator(100);
        Assert.True(allocator.TryAllocate(30, out int a));
        Assert.True(allocator.TryAllocate(50, out int b));
        Assert.Equal(0, a);
        Assert.Equal(30, b);
        Assert.Equal(80, allocator.Used);
        Assert.Equal(20, allocator.LargestFree);

        Assert.False(allocator.TryAllocate(21, out _));   // does not fit in what is left
        Assert.True(allocator.TryAllocate(20, out int c));
        Assert.Equal(80, c);
        Assert.Equal(0, allocator.FreeRuns);
        Assert.False(allocator.TryAllocate(1, out _));
        Assert.Equal(100, allocator.Used);
    }

    [Fact]
    public void RunsGivenBackMergeWithTheirNeighboursInAnyOrder()
    {
        var allocator = new ParticleRangeAllocator(90);
        Assert.True(allocator.TryAllocate(30, out int a));
        Assert.True(allocator.TryAllocate(30, out int b));
        Assert.True(allocator.TryAllocate(30, out int c));

        allocator.Free(b, 30);          // a hole between two taken runs
        Assert.Equal(1, allocator.FreeRuns);
        Assert.False(allocator.TryAllocate(31, out _));
        allocator.Free(a, 30);          // touches the hole after it
        Assert.Equal(60, allocator.LargestFree);
        allocator.Free(c, 30);          // closes the pool
        Assert.Equal(1, allocator.FreeRuns);
        Assert.Equal(90, allocator.LargestFree);
        Assert.Equal(0, allocator.Used);
        Assert.True(allocator.TryAllocate(90, out int all));
        Assert.Equal(0, all);
    }

    [Fact]
    public void GivingBackWhatWasNotHandedOutIsRefused()
    {
        var allocator = new ParticleRangeAllocator(10);
        Assert.True(allocator.TryAllocate(4, out int offset));
        Assert.Throws<ArgumentException>(() => allocator.Free(offset + 2, 8));   // past the end of the pool
        Assert.Throws<ArgumentException>(() => allocator.Free(4, 2));            // inside the free run
        allocator.Free(offset, 4);
    }

    [Fact]
    public void AThousandStartsAndEndsLeaveNothingTaken()
    {
        var allocator = new ParticleRangeAllocator(10_000);
        var random = new Random(7);
        var live = new List<(int Offset, int Size)>();
        for (int cycle = 0; cycle < 1000; cycle++)
        {
            int size = random.Next(1, 400);
            if (allocator.TryAllocate(size, out int offset))
            {
                live.Add((offset, size));
            }

            // Every third cycle, or when many are live, one run (not always the oldest) ends.
            if (live.Count > 0 && (cycle % 3 == 0 || live.Count > 12))
            {
                int pick = random.Next(live.Count);
                allocator.Free(live[pick].Offset, live[pick].Size);
                live.RemoveAt(pick);
            }

            // What is taken is the sum of what is live, and no two runs overlap.
            int sum = 0;
            foreach ((_, int runSize) in live)
            {
                sum += runSize;
            }

            Assert.Equal(sum, allocator.Used);
        }

        foreach ((int offset, int size) in live)
        {
            allocator.Free(offset, size);
        }

        Assert.Equal(0, allocator.Used);
        Assert.Equal(1, allocator.FreeRuns);
        Assert.Equal(10_000, allocator.LargestFree);
    }

    [Fact]
    public void AnEmitterIsBakedIntoItsRows()
    {
        var emitter = new EmitterDesc
        {
            Capacity = 300,
            Space = EmitterSpace.Local,
            ShapeKind = EmitterShapeKind.Cone,
            ShapeRadius = 0.25f,
            LifetimeMin = 1f,
            LifetimeMax = 2f,
            SpeedMin = 3f,
            SpeedMax = 4f,
            SizeMin = 0.5f,
            SizeMax = 0.75f,
            Gravity = new Vector3(0, -9.8f, 0),
            Drag = 0.5f,
            Color = new Vector4(1, 0.5f, 0.25f, 0.5f),
            Intensity = 2f,
            Blend = ParticleBlend.Premultiplied,
            Softness = 0.3f,
            FlipbookColumns = 4,
            FlipbookRows = 2,
            FrameOverLife = true,
            Sort = ParticleSort.Depth,
        };

        GpuEmitter record = ParticleBake.Bake(emitter, 17);

        Assert.Equal((uint)EmitterShapeKind.Cone, BitConverter.SingleToUInt32Bits(record.Shape.X));
        Assert.Equal(0.25f, record.Shape.Y);
        Assert.Equal(new Vector4(1f, 2f, 3f, 4f), record.Life);
        Assert.Equal(0.5f, record.StartSize.X);
        Assert.Equal(0.5f, record.Motion.Z);
        Assert.Equal(ParticleBake.MotionBits.Local | ParticleBake.MotionBits.FrameOverLife, BitConverter.SingleToUInt32Bits(record.Motion.W));
        Assert.Equal(new Vector4(0, -9.8f, 0, 0), record.Gravity);
        Assert.Equal(new Vector4(2f, 1f, 0.5f, 0.5f), record.Color);   // red, green and blue times the intensity; alpha is not
        Assert.Equal(0.3f, record.Render.X);
        Assert.Equal((uint)ParticleBlend.Premultiplied, BitConverter.SingleToUInt32Bits(record.Render.Z));
        Assert.Equal(17u, BitConverter.SingleToUInt32Bits(record.Render.W));
        Assert.Equal(4u, BitConverter.SingleToUInt32Bits(record.Flipbook.X));
        Assert.Equal(2u, BitConverter.SingleToUInt32Bits(record.Flipbook.Y));
        Assert.Equal(300u, BitConverter.SingleToUInt32Bits(record.Misc.Y));
        Assert.Equal(ParticleBake.MiscBits.SortByDepth, BitConverter.SingleToUInt32Bits(record.Misc.Z));
        Assert.Equal(GpuEmitter.NoTexture, BitConverter.SingleToUInt32Bits(ParticleBake.Bake(emitter).Render.W));
    }

    [Fact]
    public void TheCurvesAndTheGradientAreSampledFromBirthToDeath()
    {
        var emitter = new EmitterDesc
        {
            SizeOverLife = new Curve([new CurveKey(0f, 0.5f), new CurveKey(1f, 1.5f)]),
            SpeedOverLife = new Curve([new CurveKey(0f, 2f), new CurveKey(1f, 0f)]),
            ColorOverLife = [new ColorStop(0f, new Vector4(1, 1, 1, 0)), new ColorStop(0.5f, new Vector4(1, 1, 1, 1)), new ColorStop(1f, new Vector4(1, 0, 0, 0))],
        };

        GpuEmitter record = ParticleBake.Bake(emitter);

        // Sample 0 is birth (element 0, xy), sample 63 death (element 31, zw), sample 1 is element 0's zw.
        Assert.Equal(0.5f, record.SizeSpeed[0].X, 5);
        Assert.Equal(2f, record.SizeSpeed[0].Y, 5);
        Assert.Equal(1.5f, record.SizeSpeed[31].Z, 5);
        Assert.Equal(0f, record.SizeSpeed[31].W, 5);
        float oneStep = 1f / (GpuEmitter.Samples - 1);
        Assert.Equal(0.5f + oneStep, record.SizeSpeed[0].Z, 5);
        Assert.Equal(2f - (2f * oneStep), record.SizeSpeed[0].W, 5);

        Assert.Equal(new Vector4(1, 1, 1, 0), record.Colors[0]);
        Assert.Equal(new Vector4(1, 0, 0, 0), record.Colors[GpuEmitter.Samples - 1]);
        Assert.Equal(ParticleBake.Gradient(emitter.ColorOverLife, 21f / 63f), record.Colors[21]);
        Assert.Equal(2f / 3f, record.Colors[21].W, 4);   // 21 / 63 is a third of the way: two thirds of the first half's way up
    }

    [Fact]
    public void AGradientHoldsItsEndsAndIsWhiteWithoutStops()
    {
        Assert.Equal(Vector4.One, ParticleBake.Gradient([], 0.3f));
        ColorStop[] stops = [new(0.25f, new Vector4(1, 0, 0, 1)), new(0.75f, new Vector4(0, 0, 1, 1))];
        Assert.Equal(new Vector4(1, 0, 0, 1), ParticleBake.Gradient(stops, 0f));
        Assert.Equal(new Vector4(0, 0, 1, 1), ParticleBake.Gradient(stops, 1f));
        Assert.Equal(new Vector4(0.5f, 0, 0.5f, 1), ParticleBake.Gradient(stops, 0.5f));
    }
}
