using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>A <see cref="PhysicsMaterial"/> on a <see cref="BodyDesc"/>: what the body is made with, what an explicit value on the description does to it, and how the bodies behave.</summary>
public class PhysicsMaterialTests : PhysicsFixture
{
    private static BodySettings SettingsOf(PhysicsWorld world, Entity entity) => world.RecordOf(entity)!.Settings;

    // ---- The value ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMaterialWithNothingGivenHasTheDefaults()
    {
        var material = new PhysicsMaterial();

        Assert.Equal((0.5f, 0f, 1000f, ""), (material.Friction, material.Restitution, material.Density, material.Surface));
        Assert.Equal((PhysicsMaterial.DefaultFriction, PhysicsMaterial.DefaultRestitution, PhysicsMaterial.DefaultDensity), (0.5f, 0f, 1000f));
    }

    [Theory]
    [InlineData(-0.1f, 0f, 1f)]
    [InlineData(10.5f, 0f, 1f)]
    [InlineData(float.NaN, 0f, 1f)]
    [InlineData(float.PositiveInfinity, 0f, 1f)]
    [InlineData(0.5f, -0.1f, 1f)]
    [InlineData(0.5f, 1.1f, 1f)]
    [InlineData(0.5f, float.NaN, 1f)]
    [InlineData(0.5f, 0f, 0f)]
    [InlineData(0.5f, 0f, -3f)]
    [InlineData(0.5f, 0f, 100001f)]
    [InlineData(0.5f, 0f, float.NaN)]
    [InlineData(0.5f, 0f, float.PositiveInfinity)]
    public void ANumberOutOfItsRangeOrNotFiniteIsRefused(float friction, float restitution, float density) =>
        Assert.Throws<ValueException>(() => new PhysicsMaterial(friction, restitution, density));

    [Fact]
    public void TheEdgesOfTheRangesAreAllowed()
    {
        var low = new PhysicsMaterial(0, 0, 0.001f);
        var high = new PhysicsMaterial(PhysicsMaterial.MaxFriction, 1, PhysicsMaterial.MaxDensity, "x");

        Assert.Equal((0f, 0f, 0.001f), (low.Friction, low.Restitution, low.Density));
        Assert.Equal((10f, 1f, 100000f, "x"), (high.Friction, high.Restitution, high.Density, high.Surface));
    }

    // ---- The description ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADescriptionWithoutAMaterialHasTheOldDefaults()
    {
        var desc = new BodyDesc();

        Assert.Null(desc.Material);
        Assert.Equal((0.5f, 0f, 1000f), (desc.Friction, desc.Restitution, desc.Density));
    }

    [Fact]
    public void ADescriptionShowsTheValuesOfItsMaterial()
    {
        var desc = new BodyDesc { Material = new PhysicsMaterial(0.1f, 0.7f, 917, "ice") };

        Assert.Equal((0.1f, 0.7f, 917f), (desc.Friction, desc.Restitution, desc.Density));
    }

    [Fact]
    public void AValueTheDescriptionSetsItselfWinsOverTheMaterial()
    {
        var desc = new BodyDesc { Material = new PhysicsMaterial(0.1f, 0.7f, 917, "ice"), Friction = 0.9f };

        Assert.Equal((0.9f, 0.7f, 917f), (desc.Friction, desc.Restitution, desc.Density));

        desc.Restitution = 0; // an explicit zero is a value too
        desc.Density = 1000;  // and so is the default
        Assert.Equal((0.9f, 0f, 1000f), (desc.Friction, desc.Restitution, desc.Density));
    }

    [Fact]
    public void ASetValueStaysWhenTheMaterialChangesAndAnUnsetOneFollows()
    {
        var desc = new BodyDesc { Friction = 0.9f };

        desc.Material = new PhysicsMaterial(0.1f, 0.2f, 300);
        Assert.Equal((0.9f, 0.2f, 300f), (desc.Friction, desc.Restitution, desc.Density));

        desc.Material = null;
        Assert.Equal((0.9f, 0f, 1000f), (desc.Friction, desc.Restitution, desc.Density));
    }

    // ---- The body -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ABodyIsMadeWithTheValuesOfItsMaterial()
    {
        Entity box = Spawn(new Double3(0, 5, 0));

        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = new PhysicsMaterial(0.2f, 0.6f, 500, "wood") });

        BodySettings settings = SettingsOf(Physics, box);
        Assert.Equal((0.2f, 0.6f), (settings.Friction, settings.Restitution));
        Assert.Equal(500f, settings.Mass, 0.01f); // 1 m³ of 500 kg/m³
        Assert.Equal(500f, Physics.GetMass(box), 0.5f);
        Assert.Equal("wood", Physics.GetSurface(box));
    }

    [Fact]
    public void ABodyWithoutAMaterialHasNoSurfaceAndTheDefaults()
    {
        Entity box = AddBox(new Double3(0, 5, 0));

        BodySettings settings = SettingsOf(Physics, box);
        Assert.Equal((0.5f, 0f), (settings.Friction, settings.Restitution));
        Assert.Equal("", Physics.GetSurface(box));
        Assert.Equal("", new PhysicsMaterial().Surface);
    }

    [Fact]
    public void WhatTheDescriptionSetsWinsInTheBodyToo()
    {
        Entity box = Spawn(new Double3(0, 5, 0));
        Entity heavy = Spawn(new Double3(5, 5, 0));
        var material = new PhysicsMaterial(0.2f, 0.6f, 500, "wood");

        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = material, Friction = 0.95f, Restitution = 0f, Density = 200 });
        Physics.AddBody(heavy, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = material, Mass = 42 });

        BodySettings settings = SettingsOf(Physics, box);
        Assert.Equal((0.95f, 0f), (settings.Friction, settings.Restitution));
        Assert.Equal(200f, Physics.GetMass(box), 0.5f);
        Assert.Equal("wood", Physics.GetSurface(box)); // the surface has no field on the description
        Assert.Equal(42f, Physics.GetMass(heavy), 0.01f); // a mass beats the density of the material
    }

    [Fact]
    public void ADensityOf1000FromTheMaterialIsTheEnginesDefaultMass()
    {
        Entity a = Spawn(new Double3(0, 5, 0));
        Entity b = Spawn(new Double3(5, 5, 0));

        Physics.AddBody(a, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = new PhysicsMaterial(density: 1000) });
        Physics.AddBody(b, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)) });

        Assert.Equal(Physics.GetMass(b), Physics.GetMass(a));
    }

    [Fact]
    public void TheBodyKeepsWhatItWasMadeWithWhenTheDescriptionChangesAfterwards()
    {
        Entity first = Spawn(new Double3(0, 5, 0));
        Entity second = Spawn(new Double3(5, 5, 0));
        var desc = new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = new PhysicsMaterial(0.2f, 0.6f, 500, "wood") };

        Physics.AddBody(first, desc);
        desc.Material = new PhysicsMaterial(0.9f, 0.1f, 100, "rubber");
        Physics.AddBody(second, desc);

        Assert.Equal("wood", Physics.GetSurface(first));
        Assert.Equal(0.2f, SettingsOf(Physics, first).Friction);
        Assert.Equal("rubber", Physics.GetSurface(second));
        Assert.Equal(0.9f, SettingsOf(Physics, second).Friction);
    }

    [Fact]
    public void GetSurfaceRefusesAnEntityWithoutABody()
    {
        Entity none = Spawn(new Double3(0, 0, 0));

        Assert.Throws<ValueException>(() => Physics.GetSurface(none));
    }

    // ---- How the bodies behave ----------------------------------------------------------------------------------------------------

    // The highest upward speed a ball dropped from 3 m has after its first landing.
    private float BounceSpeed(PhysicsMaterial? material)
    {
        AddGround();
        Entity ball = Spawn(new Double3(0, 3.5, 0));
        Physics.AddBody(ball, new BodyDesc { Shape = PhysicsShape.Sphere(0.5f), Material = material });
        float best = 0;
        bool landed = false;
        for (int i = 0; i < 128; i++)
        {
            Run(Step);
            Vector3 velocity = Physics.GetLinearVelocity(ball);
            landed |= velocity.Y < -3;
            if (landed)
            {
                best = Math.Max(best, velocity.Y);
            }
        }

        return best;
    }

    [Fact]
    public void ABouncyMaterialMakesABallBounceAndTheDefaultDoesNot()
    {
        Assert.True(BounceSpeed(new PhysicsMaterial(restitution: 0.9f)) > 4, "a restitution of 0.9 should send the ball back up");
    }

    [Fact]
    public void ADeadMaterialDoesNotBounce()
    {
        Assert.True(BounceSpeed(new PhysicsMaterial(restitution: 0)) < 0.5f);
        Assert.True(BounceSpeed(null) < 0.5f);
    }

    // The speed a box that starts at 5 m/s along the ground still has after a second.
    private float SlideSpeed(PhysicsMaterial? material)
    {
        AddGround();
        Entity box = Spawn(new Double3(0, 0.5, 0));
        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(0.5f)), Material = material, LinearVelocity = new Vector3(5, 0, 0), AllowSleeping = false });
        Run(1);
        return Physics.GetLinearVelocity(box).X;
    }

    [Fact]
    public void ASlipperyMaterialSlidesFarther()
    {
        float ice = SlideSpeed(new PhysicsMaterial(friction: 0));
        Assert.True(ice > 4.5f, $"on ice the box keeps most of its speed (only the damping slows it) ({ice})");
    }

    [Fact]
    public void AGrippyMaterialStopsABoxThatSlides()
    {
        float rubber = SlideSpeed(new PhysicsMaterial(friction: 2));
        Assert.True(rubber < 1, $"with friction the box slows down ({rubber})");
    }
}
