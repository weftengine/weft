using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Dropping a material on a mesh of the viewport: finding the mesh under a ray, what the drop says, and the undoable step that does it.</summary>
[Collection("editor")]
public sealed class MaterialDropTests
{
    // A model of two flat triangles with two materials, "body" (at the origin) and "glass" (two meters along x), each in a box of one meter.
    private const string TwoSlotModel = """
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0,1]}],"nodes":[{"mesh":0},{"mesh":1,"translation":[2,0,0]}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":1}]}],"materials":[{"name":"body"},{"name":"glass"}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962},{"buffer":0,"byteOffset":36,"byteLength":6,"target":34963}],"buffers":[{"byteLength":44,"uri":"data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAAAAABAAIAAAA="}]}
        """;

    private const string Model = "res://models/car.gltf";
    private const string Red = "res://materials/red.wmat";
    private const string Blue = "res://materials/blue.wmat";

    private sealed class Rig : IDisposable
    {
        private readonly ProjectRig _rig = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(MaterialSlots).Module.ModuleHandle);
            _rig.Write("game/models/car.gltf", TwoSlotModel);
            _rig.Write("game/materials/red.wmat", "<Material version=\"1\"><Color name=\"baseColor\" value=\"1 0 0 1\"/></Material>");
            _rig.Write("game/materials/blue.wmat", "<Material version=\"1\"><Color name=\"baseColor\" value=\"0 0 1 1\"/></Material>");
            Project.Catalog.Refresh();
        }

        public ProjectRig Inner => _rig;

        public EditorProject Project => _rig.Project;

        public World World => _rig.World;

        /// <summary>An entity named "car" that draws the model at <paramref name="at"/>, with an empty history after it.</summary>
        public Entity Car(Double3 at = default)
        {
            Entity car = Project.CreateModel(Model, at);
            World.Progress(0f);
            Project.History.Clear();
            Project.Selection = null;
            return car;
        }

        /// <summary>The ray from five meters in front of the model along -z, through (<paramref name="x"/>, <paramref name="y"/>) of its plane.</summary>
        public static PickRay Ray(float x, float y) => new(new Double3(x, y, 5), -Vector3.UnitZ);

        public PartHit? Pick(PickRay ray) => Picking.PickPart(World, ray, Project.Session.Models.PartsOf);

        public void Dispose() => _rig.Dispose();
    }

    [Fact]
    public void ARayFindsTheMeshUnderItAndItsMaterialSlot()
    {
        using var rig = new Rig();
        Entity car = rig.Car();

        PartHit body = rig.Pick(Rig.Ray(0.2f, 0.2f))!.Value;
        Assert.Equal(car, body.Entity);
        Assert.Equal(0, body.Part!.Value.Slot);
        Assert.Equal(5.0, body.Distance, 3);

        PartHit glass = rig.Pick(Rig.Ray(2.2f, 0.2f))!.Value;
        Assert.Equal(car, glass.Entity);
        Assert.Equal(1, glass.Part!.Value.Slot);

        // The gap between the two meshes is inside the model's box but over no mesh; so is the side of a mesh.
        Assert.Null(rig.Pick(Rig.Ray(1.5f, 0.2f)));
        Assert.Null(rig.Pick(Rig.Ray(0.2f, 3f)));
    }

    [Fact]
    public void ThePartsOfAModelAreReadWithoutAGpuAndFollowTheEntitysPlacement()
    {
        using var rig = new Rig();
        uint id = rig.Project.Session.Models.Load(Model);

        IReadOnlyList<ModelPart> parts = rig.Project.Session.Models.PartsOf(id)!;
        Assert.Equal([0, 1], parts.Select(p => p.Slot).Order());
        ModelPart glass = parts.Single(p => p.Slot == 1);
        Assert.Equal(2f, glass.World.Translation.X);
        Assert.Equal(Vector3.Zero, glass.Min);
        Assert.Equal(new Vector3(1, 1, 0), glass.Max);
        Assert.Null(rig.Project.Session.Models.PartsOf(9999));

        // Turned a quarter around y and moved: the body is now along z, and the entity's scale stretches it.
        Entity car = rig.Car(new Double3(10, 0, 0));
        rig.World.Set(car, new Transform(new Double3(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f), new Vector3(1, 3, 1)));
        rig.World.Progress(0f);
        var ray = new PickRay(new Double3(5, 2.5, -0.5), Vector3.UnitX);   // the body's triangle now lies along -z at x = 10, three meters high
        PartHit hit = rig.Pick(ray)!.Value;
        Assert.Equal(0, hit.Part!.Value.Slot);
        Assert.Equal(5.0, hit.Distance, 3);
        Assert.Null(rig.Pick(new PickRay(new Double3(5, 3.5, -0.5), Vector3.UnitX)));
    }

    [Fact]
    public void AMeshIsAnOrientedBoxNotItsBoundsInTheModel()
    {
        // A bar of 4 by 0.2 turned 45 degrees inside its model: its corner box in the model would cover the corner the bar does not.
        var part = new ModelPart(Matrix4x4.CreateRotationZ(MathF.PI / 4f), Vector3.Zero, new Vector3(4f, 0.2f, 1f), 0);
        Trs here = Trs.Identity;
        Assert.NotNull(Picking.HitPart(new PickRay(new Double3(1.4, 1.4, 5), -Vector3.UnitZ), here, part));       // on the bar
        Assert.Null(Picking.HitPart(new PickRay(new Double3(2.5, 0.3, 5), -Vector3.UnitZ), here, part));          // in the box around it, off the bar
        Assert.Null(Picking.HitPart(new PickRay(new Double3(1.4, 1.4, 5), Vector3.UnitZ), here, part));           // looking away from it
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 1e-45f)]
    [InlineData(0, 0, 0)]
    public void AModelScaledToNothingTakesNoDrop(float x, float y, float z)
    {
        using var rig = new Rig();
        Entity flat = rig.Car(new Double3(-1, 0, 0));
        rig.World.Set(flat, new Transform(new Double3(-1, 0, 0), Quaternion.Identity, new Vector3(x, y, z)));
        Entity car = rig.Car();
        rig.World.Progress(0f);

        Assert.Equal(car, rig.Pick(Rig.Ray(2.2f, 0.2f))!.Value.Entity);
        Assert.Null(rig.Pick(Rig.Ray(40f, 40f)));
    }

    [Fact]
    public void WithoutAModelTheEntityIsAMarkerAndNothingIsNothing()
    {
        using var rig = new Rig();
        rig.Car();
        Entity lamp = rig.Project.CreatePointLight(default, new Double3(0, 0, 0.5));
        rig.World.Progress(0f);

        PartHit hit = rig.Pick(Rig.Ray(0f, 0f))!.Value;          // the lamp's marker is in front of the model
        Assert.Equal(lamp, hit.Entity);
        Assert.Null(hit.Part);
        Assert.Null(rig.Pick(Rig.Ray(40f, 40f)));
    }

    [Fact]
    public void ThePlanNamesTheEntityAndTheSlotAndShiftMeansEverySlot()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        PartHit? glass = rig.Pick(Rig.Ray(2.2f, 0.2f));

        MaterialDropPlan one = MaterialDrop.Plan(rig.Project, glass, whole: false);
        Assert.False(one.Refused);
        Assert.Equal((car, 1, false), (one.Entity, one.Slot, one.Whole));
        Assert.Equal("car > glass", one.Hint);
        Assert.Equal("Shift: all materials", one.Detail);

        MaterialDropPlan all = MaterialDrop.Plan(rig.Project, glass, whole: true);
        Assert.False(all.Refused);
        Assert.Equal((car, -1, true), (all.Entity, all.Slot, all.Whole));
        Assert.Equal("car > all materials", all.Hint);
    }

    [Fact]
    public void ADropOnNothingOrOnAnEntityWithoutAModelIsRefusedAndSaysWhy()
    {
        using var rig = new Rig();
        rig.Car();
        Entity lamp = rig.Project.CreatePointLight(default, new Double3(30, 0, 0));
        rig.World.Progress(0f);
        rig.Project.History.Clear();

        MaterialDropPlan nothing = MaterialDrop.Plan(rig.Project, null, whole: false);
        Assert.True(nothing.Refused);
        Assert.Equal("Drop the material on a model.", nothing.Hint);

        MaterialDropPlan marker = MaterialDrop.Plan(rig.Project, rig.Pick(new PickRay(new Double3(30, 0, 5), -Vector3.UnitZ)), whole: true);
        Assert.True(marker.Refused);
        Assert.Equal(lamp, marker.Entity);
        Assert.Contains("has no model", marker.Hint, StringComparison.Ordinal);

        Assert.False(MaterialDrop.Apply(rig.Project, nothing, Red, out string? error));
        Assert.Equal(nothing.Hint, error);
        Assert.False(MaterialDrop.Apply(rig.Project, marker, Red, out _));
        Assert.Empty(rig.Project.History.Steps);
        Assert.False(rig.World.Has<MaterialSlots>(lamp));
        Assert.False(rig.World.Has<ModelRenderer>(lamp));
    }

    [Fact]
    public void ASlotBeyondWhatAComponentHoldsCanOnlyBeReplacedWithShift()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        var part = new ModelPart(Matrix4x4.Identity, Vector3.Zero, Vector3.One, MaterialSlots.Capacity + 3);

        MaterialDropPlan plan = MaterialDrop.Plan(rig.Project, new PartHit(car, part, 5), whole: false);
        Assert.True(plan.Refused);
        Assert.Contains("only the first 16", plan.Hint, StringComparison.Ordinal);
        Assert.Equal("Shift: all materials", plan.Detail);
        Assert.False(MaterialDrop.Apply(rig.Project, plan, Red, out _));
        Assert.False(rig.World.Has<MaterialSlots>(car));

        MaterialDropPlan whole = MaterialDrop.Plan(rig.Project, new PartHit(car, part, 5), whole: true);
        Assert.False(whole.Refused);
    }

    [Fact]
    public void DroppingAMaterialSetsTheSlotAddingTheComponentAsOneUndoableStepAndSelectsTheEntity()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        uint red = rig.World.AssetHandleOf("material", rig.Project.Catalog.RefOf(Red));
        uint blue = rig.World.AssetHandleOf("material", rig.Project.Catalog.RefOf(Blue));
        Assert.NotEqual(0u, red);
        Assert.NotEqual(red, blue);
        Assert.False(rig.World.Has<MaterialSlots>(car));

        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(2.2f, 0.2f)), false), Red, out string? error), error);

        MaterialSlots slots = rig.World.Get<MaterialSlots>(car);
        Assert.Equal((0u, red), (slots.Slot0, slots.Slot1));
        Assert.Equal(0u, rig.World.Get<ModelRenderer>(car).Material);
        Assert.Equal(["Set red on car"], rig.Project.History.Steps);
        Assert.Equal(car, rig.Project.Selection);

        // The other mesh goes on the component that is there now: again one step, and the first slot stays.
        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(0.2f, 0.2f)), false), Blue, out error), error);
        slots = rig.World.Get<MaterialSlots>(car);
        Assert.Equal((blue, red), (slots.Slot0, slots.Slot1));
        Assert.Equal(2, rig.Project.History.Steps.Count);

        rig.Project.History.Undo();
        slots = rig.World.Get<MaterialSlots>(car);
        Assert.Equal((0u, red), (slots.Slot0, slots.Slot1));
        rig.Project.History.Undo();
        Assert.False(rig.World.Has<MaterialSlots>(car));              // one undo takes the added component back with its value
        rig.Project.History.Redo();
        Assert.Equal(red, rig.World.Get<MaterialSlots>(car).Slot1);
        rig.Project.History.Redo();
        Assert.Equal(blue, rig.World.Get<MaterialSlots>(car).Slot0);

        // The same material on the same slot changes nothing and adds no step.
        int steps = rig.Project.History.Steps.Count;
        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(0.2f, 0.2f)), false), Blue, out _));
        Assert.Equal(steps, rig.Project.History.Steps.Count);
    }

    [Fact]
    public void AnEntitySelectedAlreadyIsSelectedAgainSoTheInspectorFollowsIt()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        rig.Project.Selection = car;
        int changes = 0;
        rig.Project.Selected.Changed += () => changes++;

        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(0.2f, 0.2f)), false), Red, out _));

        Assert.Equal(car, rig.Project.Selection);
        Assert.Equal(1, rig.Project.Selected.Count);
        Assert.True(changes >= 1);                                    // the Inspector shows what changed last: the file the drag picked in the Assets panel must lose it
    }

    [Fact]
    public void ShiftSetsTheMaterialOfTheWholeModelAndLeavesTheSlotsAlone()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        uint red = rig.World.AssetHandleOf("material", rig.Project.Catalog.RefOf(Red));

        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(2.2f, 0.2f)), whole: true), Red, out string? error), error);

        Assert.Equal(red, rig.World.Get<ModelRenderer>(car).Material);
        Assert.False(rig.World.Has<MaterialSlots>(car));
        Assert.Equal(["Set red on all of car"], rig.Project.History.Steps);
        Assert.Equal(car, rig.Project.Selection);

        rig.Project.History.Undo();
        Assert.Equal(0u, rig.World.Get<ModelRenderer>(car).Material);
        rig.Project.History.Redo();
        Assert.Equal(red, rig.World.Get<ModelRenderer>(car).Material);
    }

    [Fact]
    public void OnlyAMaterialFileCanBeDropped()
    {
        using var rig = new Rig();
        Entity car = rig.Car();
        rig.Inner.Write("game/notes.txt", "x");
        rig.Project.Catalog.Refresh();
        MaterialDropPlan plan = MaterialDrop.Plan(rig.Project, rig.Pick(Rig.Ray(0.2f, 0.2f)), false);

        Assert.True(MaterialDrop.IsMaterial(Red));
        Assert.False(MaterialDrop.IsMaterial(Model));
        Assert.False(MaterialDrop.IsMaterial("res://notes.txt"));
        Assert.False(MaterialDrop.Apply(rig.Project, plan, Model, out string? error));
        Assert.Contains("is not a material", error, StringComparison.Ordinal);
        Assert.Empty(rig.Project.History.Steps);
        Assert.False(rig.World.Has<MaterialSlots>(car));
    }

    [Fact]
    public void OnAPrefabInstanceTheDropIsAnOverrideOfTheInstanceAndNotOfThePrefab()
    {
        using var rig = new Rig();
        rig.Inner.Write("game/prefabs/car.wprf", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="uid://k3m5n7p9q1r3s" nextId="2">
              <Entity id="1" name="Car">
                <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <ModelRenderer Model="{Model}"/>
              </Entity>
            </Prefab>
            """);
        rig.Project.NotifyAssetsChanged();
        Assert.True(rig.Project.TryInstantiatePrefab("res://prefabs/car.wprf", default, Double3.Zero, out Entity instance, out string? error), error);
        Entity other = default;
        Assert.True(rig.Project.TryInstantiatePrefab("res://prefabs/car.wprf", default, new Double3(0, 0, -20), out other, out error), error);
        rig.World.Progress(0f);
        rig.Project.History.Clear();
        Assert.Empty(rig.World.PrefabOverrides(instance));

        PartHit? hit = rig.Pick(Rig.Ray(2.2f, 0.2f));
        Assert.Equal(instance, hit!.Value.Entity);
        Assert.True(MaterialDrop.Apply(rig.Project, MaterialDrop.Plan(rig.Project, hit, false), Red, out error), error);

        Assert.Contains(rig.World.PrefabOverrides(instance), o => o.Component == nameof(MaterialSlots));
        Assert.DoesNotContain(rig.World.PrefabOverrides(other), o => o.Component == nameof(MaterialSlots));      // the other instance is as the prefab has it
        Assert.False(rig.World.Has<MaterialSlots>(other));
        Assert.Equal(instance, rig.Project.Selection);
        rig.Project.History.Undo();
        Assert.DoesNotContain(rig.World.PrefabOverrides(instance), o => o.Component == nameof(MaterialSlots));
    }
}
