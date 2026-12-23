using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Network.Replication;
using Xunit;

namespace Weft.Network.Tests.Replication;

/// <summary>What a client shows between the placements the server sent: blended, carried on for a moment when they stop, then held.</summary>
public sealed class InterpolationTests
{
    private static Transform At(double x, Quaternion? rotation = null, float scale = 1f) => new(new Double3(x, 0, 0), rotation ?? Quaternion.Identity, new Vector3(scale));

    [Fact]
    public void BetweenTwoSamplesTheValuesAreBlended()
    {
        var buffer = new InterpolationBuffer();
        buffer.Add(1.0, At(0, scale: 1));
        buffer.Add(2.0, At(10, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), 3));

        Assert.True(buffer.Sample(1.25, 2.0, out Transform quarter));
        Assert.Equal(2.5, quarter.Position.X, 9);
        Assert.Equal(1.5f, quarter.Scale.X, 4);
        Assert.Equal(MathF.PI / 8, 2 * MathF.Asin(quarter.Rotation.Y), 3);

        Assert.True(buffer.Sample(1.5, 2.0, out Transform half));
        Assert.Equal(5.0, half.Position.X, 9);
        Assert.Equal(MathF.PI / 4, 2 * MathF.Asin(half.Rotation.Y), 3);
    }

    [Fact]
    public void BeforeTheFirstSampleItIsHeld()
    {
        var buffer = new InterpolationBuffer();
        Assert.False(buffer.Sample(0, 0, out _));
        buffer.Add(5.0, At(7));
        Assert.True(buffer.Sample(1.0, 5.0, out Transform before));
        Assert.Equal(7.0, before.Position.X);
    }

    [Fact]
    public void AfterTheLastSampleOfAnEntityThatSimplyStoppedItIsHeld()
    {
        var buffer = new InterpolationBuffer();
        buffer.Add(1.0, At(0));
        buffer.Add(1.1, At(1));

        // The newest news the client has is later than the time it shows: the server had nothing more to say about this one, so it stands still.
        Assert.True(buffer.Sample(1.5, 2.0, out Transform held));
        Assert.Equal(1.0, held.Position.X, 9);
    }

    [Fact]
    public void WhenTheNewsStopsTheMovementIsCarriedOnForAQuarterOfASecondThenHeld()
    {
        var buffer = new InterpolationBuffer();
        buffer.Add(1.0, At(0));
        buffer.Add(1.1, At(1)); // 10 metres a second

        Assert.True(buffer.Sample(1.2, 1.1, out Transform soon));
        Assert.Equal(2.0, soon.Position.X, 6);
        Assert.True(buffer.Sample(1.1 + 0.25, 1.1, out Transform limit));
        Assert.Equal(1.0 + 2.5, limit.Position.X, 6);
        Assert.True(buffer.Sample(5.0, 1.1, out Transform later));
        Assert.Equal(limit.Position.X, later.Position.X, 6); // held, not carried on for ever
    }

    [Fact]
    public void ASampleThatCameLateGoesInItsPlaceAndADuplicateIsDropped()
    {
        var buffer = new InterpolationBuffer();
        buffer.Add(1.0, At(0));
        buffer.Add(1.2, At(2));
        buffer.Add(1.1, At(1)); // late
        buffer.Add(1.1, At(99)); // again
        Assert.Equal(3, buffer.Count);
        Assert.True(buffer.Sample(1.15, 1.2, out Transform between));
        Assert.Equal(1.5, between.Position.X, 9);
    }

    [Fact]
    public void WhatIsOlderThanTheMomentShownIsForgotten()
    {
        var buffer = new InterpolationBuffer();
        for (int i = 0; i < 10; i++)
        {
            buffer.Add(i * 0.1, At(i));
        }

        buffer.Trim(0.55);
        Assert.Equal(5, buffer.Count); // the sample at 0.5 stays: it is the start of the span that holds the moment
        Assert.True(buffer.Sample(0.55, 0.9, out Transform at));
        Assert.Equal(5.5, at.Position.X, 9);
    }

    [Fact]
    public void AZeroedRotationIsNotBlended()
    {
        var buffer = new InterpolationBuffer();
        buffer.Add(0, new Transform(Double3.Zero, default, Vector3.One));
        buffer.Add(1, new Transform(new Double3(1, 0, 0), default, Vector3.One));
        Assert.True(buffer.Sample(0.5, 1, out Transform half));
        Assert.False(float.IsNaN(half.Rotation.W));
        Assert.Equal(0.5, half.Position.X, 9);
    }
}
