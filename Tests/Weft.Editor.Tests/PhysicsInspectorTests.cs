using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Models;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Editor.Tests;

/// <summary>The inspector's rows for <see cref="Rigidbody"/> and <see cref="Collider"/> (the fields of the shape, the layer and mask, the locked axes, the warnings), the Add Component and Create entries, and fitting a collider to its model.</summary>
[Collection("editor")]
public sealed class PhysicsInspectorTests
{
    // A model of two triangles side by side: its box is 3 wide, 1 high and flat (the same as the material slot tests use).
    private const string TwoTriangles = """
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0,1]}],"nodes":[{"mesh":0},{"mesh":1,"translation":[2,0,0]}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":1}]}],"materials":[{"name":"body"},{"name":"glass"}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962},{"buffer":0,"byteOffset":36,"byteLength":6,"target":34963}],"buffers":[{"byteLength":44,"uri":"data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAAAAABAAIAAAA="}]}
        """;

    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Collider).Module.ModuleHandle);
            ColliderInfo = TypeRegistry.GetComponent<Collider>();
            ColliderId = World.Component<Collider>();
            BodyInfo = TypeRegistry.GetComponent<Rigidbody>();
            BodyId = World.Component<Rigidbody>();
            _inspector.Write("game/models/car.gltf", TwoTriangles);
            Project.Catalog.Refresh();
        }

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public FakeInspectorUi Ui => _inspector.Ui;

        public InspectorEditor Editor => _inspector.Editor;

        public ComponentInfo ColliderInfo { get; }

        public Entity ColliderId { get; }

        public ComponentInfo BodyInfo { get; }

        public Entity BodyId { get; }

        public uint Car => Project.Session.Models.Load("res://models/car.gltf");

        /// <summary>An entity with a collider of <paramref name="shape"/>, selected, with the history forgotten.</summary>
        public Entity WithCollider(Collider collider, bool model = false, string name = "Thing")
        {
            Entity e = World.CreateEntity(name);
            if (model)
            {
                World.Set(e, new ModelRenderer { Model = Car });
            }

            World.Set(e, collider);
            _inspector.Select([e]);
            _inspector.ForgetHistory();
            return e;
        }

        public Entity WithBody(Rigidbody body, string name = "Crate")
        {
            Entity e = World.CreateEntity(name);   // not "Body": that is the name of a component, and a name is one entity's
            World.Set(e, body);
            _inspector.Select([e]);
            _inspector.ForgetHistory();
            return e;
        }

        public void ForgetHistory() => _inspector.ForgetHistory();

        public void DrawCollider(Entity e, bool keep = false) => Draw(e, ColliderInfo, ColliderId, keep);

        public void DrawBody(Entity e, bool keep = false) => Draw(e, BodyInfo, BodyId, keep);

        private void Draw(Entity e, ComponentInfo info, Entity id, bool keep)
        {
            if (keep)
            {
                _inspector.DrawKeeping(e, info: info, id: id);
            }
            else
            {
                _inspector.Draw(e, info: info, id: id);
            }
        }

        public void Dispose() => _inspector.Dispose();
    }

    private static string[] Labels(Rig rig) => [.. rig.Ui.Drawn.Select(w => w.Label)];

    [Fact]
    public void AColliderShowsTheFieldsOfItsShapeAndNoOthers()
    {
        using var rig = new Rig();
        (ColliderShape Shape, string[] Has, string[] Lacks)[] cases =
        [
            (ColliderShape.Box, ["Size", "Center", "Rotation"], ["Radius", "Height", "Model"]),
            (ColliderShape.Sphere, ["Radius", "Center", "Rotation"], ["Size", "Height", "Model"]),
            (ColliderShape.Capsule, ["Radius", "Height", "Center"], ["Size", "Model"]),
            (ColliderShape.Cylinder, ["Radius", "Height", "Center"], ["Size", "Model"]),
            (ColliderShape.Model, ["Model", "Center", "Rotation"], ["Size", "Radius", "Height"]),
        ];

        foreach ((ColliderShape shape, string[] has, string[] lacks) in cases)
        {
            Entity e = rig.WithCollider(new Collider { Shape = shape });
            rig.Ui.NextFrame();
            rig.DrawCollider(e, keep: true);

            string[] labels = Labels(rig);
            Assert.All(has, name => Assert.Contains(name, labels));
            Assert.All(lacks, name => Assert.DoesNotContain(name, labels));
            Assert.Contains("Is trigger", labels);
            Assert.Contains("Layer", labels);
            Assert.Contains("Mask", labels);
            Assert.Contains("Material", labels);
        }
    }

    [Fact]
    public void TheTurnOfAShapeIsShownAndEditedInDegrees()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(new Collider { Rotation = new Vector3(0, 0, 90) });
        rig.Ui.DragTo["Rotation"] = [10, 20, 30];
        rig.DrawCollider(e, keep: true);

        DrawnWidget row = rig.Ui.Single("drag", "Rotation");
        Assert.Contains("°", row.Format, StringComparison.Ordinal);
        Assert.Equal([0, 0, 90], row.Numbers);
        Assert.Equal(new Vector3(10, 20, 30), rig.World.Get<Collider>(e).Rotation);
    }

    [Fact]
    public void ARowCarriesTheTooltipFromItsDocComment()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(default);
        rig.DrawCollider(e, keep: true);

        Assert.Contains(rig.Ui.Tooltips, t => t.StartsWith("The full size of a box", StringComparison.Ordinal));
        Assert.Contains(rig.Ui.Tooltips, t => t.StartsWith("Does not block", StringComparison.Ordinal));
    }

    [Fact]
    public void ASizeLeftAtZeroSaysItFitsTheModelAndTheMaterialSaysDefault()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(default);
        rig.DrawCollider(e, keep: true);

        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("A side of 0 fits the model", StringComparison.Ordinal));
        Assert.Equal("default", rig.Ui.Single("asset", "Material").Asset!.Value.ShownText);

        rig.Ui.NextFrame();
        rig.World.Set(e, new Collider { Size = new Vector3(1, 2, 3) });
        rig.DrawCollider(e, keep: true);
        Assert.DoesNotContain(rig.Ui.Texts, t => t.StartsWith("A side of 0", StringComparison.Ordinal));
    }

    [Fact]
    public void ChoosingTheShapeIsOneUndoableEditAndTheRowsFollow()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(default);
        rig.Ui.PickIndex["Shape"] = (int)ColliderShape.Capsule;
        rig.DrawCollider(e);

        Assert.Equal(ColliderShape.Capsule, rig.World.Get<Collider>(e).Shape);
        Assert.Single(rig.Project.History.Steps);

        rig.DrawCollider(e, keep: true);
        Assert.Contains("Height", Labels(rig));
        Assert.DoesNotContain("Size", Labels(rig));

        rig.Project.History.Undo();
        Assert.Equal(ColliderShape.Box, rig.World.Get<Collider>(e).Shape);
    }

    [Fact]
    public void TheLayerIsAListOfTheFourteenLayersAndTheDefaultComesFirst()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(new Collider { Layer = 2 });
        rig.DrawCollider(e, keep: true);

        DrawnWidget layer = rig.Ui.Single("combo", "Layer");
        Assert.Equal(PhysicsLayers.Count, layer.Items!.Count);
        Assert.Equal("Default", layer.Items[0]);
        Assert.Equal("Layer 13", layer.Items[13]);
        Assert.Equal(2, layer.Selected);
        Assert.Equal("Layer 2", layer.Text);

        rig.Ui.NextFrame();
        rig.Ui.PickIndex["Layer"] = 9;
        rig.DrawCollider(e);
        Assert.Equal(9, rig.World.Get<Collider>(e).Layer);
        rig.Project.History.Undo();
        Assert.Equal(2, rig.World.Get<Collider>(e).Layer);
    }

    [Fact]
    public void AMaskOfZeroShowsEveryLayerCheckedAndUncheckingOneMakesItAnExplicitMask()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(default);
        rig.DrawCollider(e, keep: true);

        DrawnWidget mask = rig.Ui.Single("node", "Mask");
        Assert.Equal("Mask: all layers", mask.Text);
        DrawnWidget[] layers = [.. rig.Ui.Drawn.Where(w => w.Kind == "toggle" && (w.Label == "Default" || w.Label.StartsWith("Layer ", StringComparison.Ordinal)))];
        Assert.Equal(PhysicsLayers.Count, layers.Length);
        Assert.All(layers, w => Assert.Equal(1, w.Numbers[0]));

        rig.Ui.NextFrame();
        rig.Ui.ToggleTo["Layer 3"] = false;
        rig.DrawCollider(e);
        Assert.Equal(PhysicsLayers.All & ~(1u << 3), rig.World.Get<Collider>(e).Mask);

        // Checking it again is all layers, which is written as 0.
        rig.Ui.NextFrame();
        rig.Ui.ToggleTo["Layer 3"] = true;
        rig.DrawCollider(e);
        Assert.Equal(0u, rig.World.Get<Collider>(e).Mask);

        rig.Project.History.Undo();
        Assert.Equal(PhysicsLayers.All & ~(1u << 3), rig.World.Get<Collider>(e).Mask);
    }

    [Fact]
    public void TheLastLayerOfAMaskCannotBeUncheckedBecauseNoLayersWouldMeanAll()
    {
        Assert.Equal(0u, PhysicsRows.ToggledMask(0, 5, true, out bool refused));
        Assert.False(refused);
        Assert.Equal(PhysicsLayers.All & ~(1u << 5), PhysicsRows.ToggledMask(0, 5, false, out refused));
        Assert.False(refused);
        Assert.Equal(0b101u, PhysicsRows.ToggledMask(0b111, 1, false, out refused));
        Assert.Equal(0b1u, PhysicsRows.ToggledMask(0b101, 2, false, out refused));
        Assert.False(refused);

        Assert.Equal(0b1u, PhysicsRows.ToggledMask(0b1, 0, false, out refused));   // nothing is left: refused, and the mask stays
        Assert.True(refused);

        using var rig = new Rig();
        Entity e = rig.WithCollider(new Collider { Mask = 1 });
        rig.Ui.ToggleTo["Default"] = false;
        rig.DrawCollider(e);
        Assert.Equal(1u, rig.World.Get<Collider>(e).Mask);
        Assert.Empty(rig.Project.History.Steps);
    }

    [Fact]
    public void ALayerOrAnAxisSwitchedOnSeveralEntitiesLeavesEachItsOthers()
    {
        using var rig = new Rig();
        Entity a = rig.WithCollider(new Collider { Mask = 0b0111 }, name: "a");
        Entity b = rig.WithCollider(new Collider { Mask = 0b1100 }, name: "b");
        Entity all = rig.WithCollider(default, name: "all");
        Entity one = rig.WithCollider(new Collider { Mask = 0b0100 }, name: "one");
        rig.Project.Selected.Set([a, b, all, one], a);
        rig.Ui.ToggleTo["Layer 2"] = false;
        rig.DrawCollider(a);
        Assert.Equal([0b0011u, 0b1000u, PhysicsLayers.All & ~0b0100u, 0b0100u], new[] { a, b, all, one }.Select(e => rig.World.Get<Collider>(e).Mask));      // the last one has no other layer to be left with

        Entity c = rig.WithBody(Rigidbody.Default with { LockRotation = AxisLock.X }, "c");
        Entity d = rig.WithBody(Rigidbody.Default with { LockRotation = AxisLock.Y }, "d");
        rig.Project.Selected.Set([c, d], c);
        rig.ForgetHistory();
        rig.Ui.ToggleTo["Z##LockRotation"] = true;
        rig.DrawBody(c);
        Assert.Equal([AxisLock.X | AxisLock.Z, AxisLock.Y | AxisLock.Z], new[] { c, d }.Select(e => rig.World.Get<Rigidbody>(e).LockRotation));
        Assert.Single(rig.Project.History.Steps);
    }

    [Fact]
    public void ALockedAxisIsACheckboxAndTheRowSaysWhichAreLocked()
    {
        using var rig = new Rig();
        Entity e = rig.WithBody(Rigidbody.Default);
        rig.World.Add<Collider>(e);
        rig.DrawBody(e, keep: true);

        Assert.Equal("Lock position: none", rig.Ui.Single("node", "LockPosition").Text);
        Assert.Equal(["X##LockPosition", "Y##LockPosition", "Z##LockPosition", "X##LockRotation", "Y##LockRotation", "Z##LockRotation"], rig.Ui.Drawn.Where(w => w.Kind == "toggle" && w.Label.Length > 1 && w.Label[1] == '#').Select(w => w.Label));

        rig.Ui.NextFrame();
        rig.Ui.ToggleTo["X##LockRotation"] = true;
        rig.DrawBody(e);
        Assert.Equal(AxisLock.X, rig.World.Get<Rigidbody>(e).LockRotation);
        Assert.Equal(AxisLock.None, rig.World.Get<Rigidbody>(e).LockPosition);
        Assert.Single(rig.Project.History.Steps);

        rig.Ui.ToggleTo["Z##LockRotation"] = true;
        rig.DrawBody(e);
        Assert.Equal(AxisLock.X | AxisLock.Z, rig.World.Get<Rigidbody>(e).LockRotation);

        rig.Ui.ToggleTo["X##LockRotation"] = false;
        rig.DrawBody(e);
        Assert.Equal(AxisLock.Z, rig.World.Get<Rigidbody>(e).LockRotation);

        rig.Project.History.Undo();
        Assert.Equal(AxisLock.X | AxisLock.Z, rig.World.Get<Rigidbody>(e).LockRotation);
        rig.Project.History.Undo();
        rig.Project.History.Undo();
        Assert.Equal(AxisLock.None, rig.World.Get<Rigidbody>(e).LockRotation);

        rig.Ui.NextFrame();
        rig.World.Set(e, new Rigidbody { LockPosition = AxisLock.Y | AxisLock.Z });
        rig.DrawBody(e, keep: true);
        Assert.Equal("Lock position: Y, Z", rig.Ui.Single("node", "LockPosition").Text);
    }

    [Fact]
    public void GravityScaleShowsTheWholeOfGravityForZeroAndGivesWayToNoGravity()
    {
        using var rig = new Rig();
        Entity e = rig.WithBody(Rigidbody.Default);
        rig.DrawBody(e, keep: true);

        Assert.Equal(1, rig.Ui.Single("drag", "Gravity scale").Numbers[0]);          // 0 in the component, and 1 is what it does
        Assert.Contains(rig.Ui.Drawn, w => w.Label == "No gravity");

        rig.Ui.NextFrame();
        rig.Ui.DragTo["Gravity scale"] = [0.5];
        rig.DrawBody(e);
        Assert.Equal(0.5f, rig.World.Get<Rigidbody>(e).GravityScale);

        rig.Ui.DragTo["Gravity scale"] = [1];
        rig.DrawBody(e);
        Assert.Equal(0f, rig.World.Get<Rigidbody>(e).GravityScale);                  // the whole of it is the empty value

        rig.Ui.DragTo["Gravity scale"] = [0];
        rig.DrawBody(e);
        Assert.NotEqual(0f, rig.World.Get<Rigidbody>(e).GravityScale);               // a drag through 0 stays just off it, which is no gravity to the simulation, not the whole of it
        Assert.True(Math.Abs(rig.World.Get<Rigidbody>(e).GravityScale) < 1e-3f);

        rig.World.Set(e, new Rigidbody { NoGravity = true, GravityScale = 2 });
        rig.DrawBody(e, keep: true);
        Assert.DoesNotContain("Gravity scale", Labels(rig));                         // with no gravity at all the scale means nothing
        Assert.Equal(1, rig.Ui.Single("toggle", "No gravity").Numbers[0]);
    }

    [Fact]
    public void AStaticOrKinematicBodyShowsItsMotionAndASentenceNotTheDynamicRows()
    {
        using var rig = new Rig();
        Entity e = rig.WithBody(new Rigidbody { Motion = RigidbodyMotion.Static });
        rig.DrawBody(e, keep: true);

        Assert.Equal(["Motion"], Labels(rig));
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("A static body never moves", StringComparison.Ordinal));

        rig.Ui.NextFrame();
        rig.World.Set(e, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        rig.DrawBody(e, keep: true);
        Assert.Equal(["Motion"], Labels(rig));
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("A kinematic body", StringComparison.Ordinal));

        rig.Ui.NextFrame();
        rig.World.Set(e, Rigidbody.Default);
        rig.DrawBody(e, keep: true);
        Assert.Contains("Mass", Labels(rig));
        Assert.Contains("Linear damping", Labels(rig));
        Assert.Contains("Bullet", Labels(rig));
    }

    [Fact]
    public void AMassOfZeroSaysWhereTheMassComesFrom()
    {
        using var rig = new Rig();
        Entity e = rig.WithBody(Rigidbody.Default);
        rig.DrawBody(e, keep: true);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("0 takes the mass", StringComparison.Ordinal));

        rig.Ui.NextFrame();
        rig.World.Set(e, new Rigidbody { Mass = 4 });
        rig.DrawBody(e, keep: true);
        Assert.DoesNotContain(rig.Ui.Texts, t => t.StartsWith("0 takes the mass", StringComparison.Ordinal));
    }

    [Fact]
    public void ARigidbodyWithoutAColliderOfItsOwnOrBelowItIsWarnedAboutAndOneBelowSilencesIt()
    {
        using var rig = new Rig();
        Entity body = rig.WithBody(Rigidbody.Default);
        rig.DrawBody(body, keep: true);
        Assert.Single(rig.Ui.Errors);
        Assert.StartsWith("No collider", rig.Ui.Errors[0], StringComparison.Ordinal);

        Entity child = rig.Project.CreateEmpty(body);
        rig.World.Set(child, new Collider());
        rig.Ui.NextFrame();
        rig.DrawBody(body, keep: true);
        Assert.Empty(rig.Ui.Errors);

        // A child with a rigidbody of its own is a body of its own: its collider is not this one's.
        rig.World.Set(child, Rigidbody.Default);
        rig.Ui.NextFrame();
        rig.DrawBody(body, keep: true);
        Assert.Single(rig.Ui.Errors);
    }

    [Fact]
    public void FittingACollidersToItsModelWritesTheNumbersAsOneStepAndUndoRestoresThem()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(new Collider { Rotation = new Vector3(0, 45, 0) }, model: true);
        rig.Ui.Pressed.Add("Shape/Fit to model bounds");
        rig.DrawCollider(e);

        Collider box = rig.World.Get<Collider>(e);
        Assert.Equal(new Vector3(3, 1, ColliderGeometry.MinimumSize), box.Size);          // the model is flat: a side of nothing would mean "fit" again
        Assert.Equal(new Vector3(1.5f, 0.5f, 0), box.Center);
        Assert.Equal(new Vector3(0, 45, 0), box.Rotation);
        Assert.Single(rig.Project.History.Steps);
        Assert.Equal("Fit collider to model bounds", rig.Project.History.UndoName);

        rig.Project.History.Undo();
        Assert.Equal(Vector3.Zero, rig.World.Get<Collider>(e).Size);
        Assert.Equal(Vector3.Zero, rig.World.Get<Collider>(e).Center);
    }

    [Fact]
    public void FittingASphereACapsuleAndACylinderUsesTheRightSides()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(new Collider { Shape = ColliderShape.Sphere }, model: true);
        Assert.Equal(1, ColliderFit.Fit(rig.Project, rig.Project.Selected.Items));
        Assert.Equal(1.5f, rig.World.Get<Collider>(e).Radius);
        Assert.Equal(new Vector3(1.5f, 0.5f, 0), rig.World.Get<Collider>(e).Center);

        rig.World.Set(e, new Collider { Shape = ColliderShape.Capsule });
        Assert.Equal(1, ColliderFit.Fit(rig.Project, rig.Project.Selected.Items));
        Assert.Equal(1.5f, rig.World.Get<Collider>(e).Radius);
        Assert.Equal(1f, rig.World.Get<Collider>(e).Height);

        // Already fitted: nothing to do, no step.
        int steps = rig.Project.History.Steps.Count;
        Assert.Equal(0, ColliderFit.Fit(rig.Project, rig.Project.Selected.Items));
        Assert.Equal(steps, rig.Project.History.Steps.Count);

        // A model collider has nothing to fit.
        rig.World.Set(e, new Collider { Shape = ColliderShape.Model });
        Assert.False(ColliderFit.CanFit(rig.Project, e));
        Assert.Equal(0, ColliderFit.Fit(rig.Project, rig.Project.Selected.Items));
    }

    [Fact]
    public void TheFitButtonIsGreyWithoutAModelAndNeverWritesThen()
    {
        using var rig = new Rig();
        Entity e = rig.WithCollider(default);
        rig.Ui.Pressed.Add("Shape/Fit to model bounds");
        rig.DrawCollider(e, keep: true);

        Assert.True(rig.Ui.Single("button", "Shape/Fit to model bounds").Disabled);
        Assert.Empty(rig.Project.History.Steps);
        Assert.False(ColliderFit.CanFit(rig.Project, e));
    }

    [Fact]
    public void SeveralSelectedCollidersAreFittedTogetherAsOneStep()
    {
        using var rig = new Rig();
        Entity a = rig.WithCollider(default, model: true);
        Entity b = rig.World.CreateEntity("B");
        rig.World.Set(b, new ModelRenderer { Model = rig.Car });
        rig.World.Set(b, new Collider { Shape = ColliderShape.Sphere });
        rig.Project.Selected.Set([a, b], b);
        rig.Project.History.Clear();

        Assert.Equal(2, ColliderFit.Fit(rig.Project, rig.Project.Selected.Items));
        Assert.Single(rig.Project.History.Steps);
        Assert.Equal(new Vector3(3, 1, ColliderGeometry.MinimumSize), rig.World.Get<Collider>(a).Size);
        Assert.Equal(1.5f, rig.World.Get<Collider>(b).Radius);
        rig.Project.History.Undo();
        Assert.Equal(0f, rig.World.Get<Collider>(b).Radius);
        Assert.Equal(Vector3.Zero, rig.World.Get<Collider>(a).Size);
    }

    [Fact]
    public void ThePhysicsMenuAddsTheComponentsAsOneStepAndTheCombinationFitsTheModel()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Car");
        rig.World.Set(e, new ModelRenderer { Model = rig.Car });
        rig.Project.Selected.Set(e);
        rig.Project.History.Clear();
        IReadOnlyList<Entity> targets = rig.Project.Selected.Items;

        InspectorEditor.PhysicsEntry[] menu = [.. rig.Editor.PhysicsMenu(targets)];
        Assert.Equal(["Rigidbody", "Collider", "Rigidbody and box collider", "Joint", "Ragdoll", "Force zone"], menu.Select(m => m.Label));
        Assert.All(menu, m => Assert.True(m.Enabled));

        Assert.True(menu[2].Add());
        Assert.True(rig.World.Has<Rigidbody>(e) && rig.World.Has<Collider>(e));
        Assert.Equal(0.05f, rig.World.Get<Rigidbody>(e).LinearDamping);               // the usual damping of a new rigidbody
        Assert.Equal(new Vector3(3, 1, ColliderGeometry.MinimumSize), rig.World.Get<Collider>(e).Size);
        Assert.Equal(new Vector3(1.5f, 0.5f, 0), rig.World.Get<Collider>(e).Center);
        Assert.Single(rig.Project.History.Steps);
        Assert.Equal([false, false, false, true, true, true], rig.Editor.PhysicsMenu(targets).Select(m => m.Enabled));     // the body and the collider are there: only a joint, a ragdoll and a force zone are left to add

        rig.Project.History.Undo();
        Assert.False(rig.World.Has<Rigidbody>(e) || rig.World.Has<Collider>(e));
    }

    [Fact]
    public void TheSingleEntriesAddOnlyTheirOwnComponentAndAModelFreeBodyGetsAUnitBox()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Empty");
        rig.Project.Selected.Set(e);
        IReadOnlyList<Entity> targets = rig.Project.Selected.Items;

        Assert.True(rig.Editor.PhysicsMenu(targets)[0].Add());
        Assert.True(rig.World.Has<Rigidbody>(e));
        Assert.False(rig.World.Has<Collider>(e));
        Assert.False(rig.Editor.PhysicsMenu(targets)[0].Enabled);
        Assert.True(rig.Editor.PhysicsMenu(targets)[1].Enabled);

        Assert.True(rig.Editor.PhysicsMenu(targets)[2].Add());                        // the rigidbody is there: only the collider is added
        Assert.Equal(Vector3.Zero, rig.World.Get<Collider>(e).Size);                  // no model to fit: the box stays at 0, which is 1 by 1 by 1 to the simulation
        Assert.False(rig.Editor.AddBody(targets));
        Assert.True(InspectorEditor.IsPhysicsComponent("Collider") && InspectorEditor.IsPhysicsComponent("Rigidbody") && InspectorEditor.IsPhysicsComponent("Joint") && InspectorEditor.IsPhysicsComponent("Ragdoll") && !InspectorEditor.IsPhysicsComponent("Light"));
    }

    [Fact]
    public void EveryPhysicsPresetMakesAnEntityWithTheRightComponentsSelectedAndUndoable()
    {
        using var rig = new Rig();
        EditorProject project = rig.Project;

        Entity floor = project.CreatePhysics(PhysicsPreset.StaticBox);
        Assert.False(rig.World.Has<Rigidbody>(floor));
        Assert.Equal(Vector3.One, rig.World.Get<Collider>(floor).Size);
        Assert.Equal("Static box", rig.World.GetName(floor));

        Entity crate = project.CreatePhysics(PhysicsPreset.BoxBody, default, new Weft.Core.Numerics.Double3(0, 5, 0));
        Assert.Equal(RigidbodyMotion.Dynamic, rig.World.Get<Rigidbody>(crate).Motion);
        Assert.Equal(0.05f, rig.World.Get<Rigidbody>(crate).LinearDamping);
        Assert.Equal(crate, project.Selection);

        Entity ball = project.CreatePhysics(PhysicsPreset.SphereBody);
        Assert.Equal((ColliderShape.Sphere, 0.5f), (rig.World.Get<Collider>(ball).Shape, rig.World.Get<Collider>(ball).Radius));
        Entity capsule = project.CreatePhysics(PhysicsPreset.CapsuleBody);
        Assert.Equal((ColliderShape.Capsule, 2f), (rig.World.Get<Collider>(capsule).Shape, rig.World.Get<Collider>(capsule).Height));
        Entity zone = project.CreatePhysics(PhysicsPreset.Trigger);
        Assert.True(rig.World.Get<Collider>(zone).IsTrigger);
        Assert.False(rig.World.Has<Rigidbody>(zone));

        Assert.Equal(6, Enum.GetValues<PhysicsPreset>().Length);
        Assert.Equal(6, Enum.GetValues<PhysicsPreset>().Select(PhysicsPresets.LabelOf).Distinct().Count());
        project.History.Undo();
        Assert.False(rig.World.IsAlive(zone));
    }
}

/// <summary>The rows that need a model that was really imported, to read its baked collision shape.</summary>
[Collection("editor")]
public sealed class PhysicsInspectorModelTests
{
    public PhysicsInspectorModelTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    /// <summary>A project with <c>car.glb</c> imported with <paramref name="collision"/> (an element of its sidecar, or none).</summary>
    private static ProjectRig ImportedCar(string? collision)
    {
        var rig = new ProjectRig();
        string game = Path.Combine(rig.Root, "game");
        File.WriteAllBytes(Path.Combine(game, "car.glb"), TestAssets.Glb());
        File.WriteAllText(Path.Combine(game, "car.glb.wimp"), collision is null ? "<Import/>\n" : $"<Import>\n  {collision}\n</Import>\n", new UTF8Encoding(false));
        ImportedProject.Mark(rig.Project);
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Collider).Module.ModuleHandle);
        return rig;
    }

    private static void Draw(EditorProject project, FakeInspectorUi ui, Entity e, bool body)
    {
        var view = new InspectorView(project);
        var editor = new InspectorEditor(project);
        ComponentInfo info = body ? TypeRegistry.GetComponent<Rigidbody>() : TypeRegistry.GetComponent<Collider>();
        Entity id = project.World.RegisterComponent(info);
        view.DrawComponent(ui, editor.Targets, e, id, info, locked: false);
    }

    [Fact]
    public void AModelColliderSaysWhatItsModelWasImportedWith()
    {
        using ProjectRig rig = ImportedCar("<Collision kind=\"box\"/>");
        uint car = rig.Project.Session.Models.Load("res://car.glb");
        Entity e = rig.World.CreateEntity("Car");
        rig.World.Set(e, new ModelRenderer { Model = car });
        rig.World.Set(e, new Collider { Shape = ColliderShape.Model });
        rig.Project.Selected.Set(e);
        var ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: false);

        Assert.Contains("Model collision: a box", ui.Texts);
        Assert.DoesNotContain(ui.Texts, t => t.Contains("import settings", StringComparison.Ordinal));
        Assert.Equal("the entity's model", ui.Single("asset", "Model").Asset!.Value.ShownText);
        Assert.Empty(ui.Errors);
    }

    [Fact]
    public void AModelWithoutACollisionShapeSaysWhereToSetOne()
    {
        using ProjectRig rig = ImportedCar(null);
        uint car = rig.Project.Session.Models.Load("res://car.glb");
        Entity e = rig.World.CreateEntity("Car");
        rig.World.Set(e, new ModelRenderer { Model = car });
        rig.World.Set(e, new Collider { Shape = ColliderShape.Model });
        rig.Project.Selected.Set(e);
        var ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: false);

        Assert.Contains("Model collision: no collision shape", ui.Texts);
        Assert.Contains(ui.Texts, t => t.StartsWith("Set Collision in the model's import settings", StringComparison.Ordinal));
    }

    [Fact]
    public void ATriangleMeshOnADynamicBodyIsWarnedAboutOnTheColliderAndOnTheRigidbody()
    {
        using ProjectRig rig = ImportedCar("<Collision kind=\"mesh\"/>");
        uint car = rig.Project.Session.Models.Load("res://car.glb");
        Entity e = rig.World.CreateEntity("Car");
        rig.World.Set(e, new ModelRenderer { Model = car });
        rig.World.Set(e, new Collider { Shape = ColliderShape.Model });
        rig.World.Set(e, Rigidbody.Default);
        rig.Project.Selected.Set(e);

        var ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: false);
        Assert.Contains("Model collision: a triangle mesh, 1 triangle", ui.Texts);
        Assert.Single(ui.Errors);
        Assert.Contains("cannot be on a dynamic body", ui.Errors[0], StringComparison.Ordinal);

        ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: true);
        Assert.Single(ui.Errors);
        Assert.Contains("triangle mesh", ui.Errors[0], StringComparison.Ordinal);

        // A kinematic body can have it.
        rig.World.Set(e, new Rigidbody { Motion = RigidbodyMotion.Kinematic });
        ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: true);
        Assert.Empty(ui.Errors);
        ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: false);
        Assert.Empty(ui.Errors);
    }

    [Fact]
    public void AModelColliderOnABodyWhoseModelHasNoShapeIsWarnedAboutOnTheRigidbody()
    {
        using ProjectRig rig = ImportedCar(null);
        uint car = rig.Project.Session.Models.Load("res://car.glb");
        Entity e = rig.World.CreateEntity("Car");
        rig.World.Set(e, new ModelRenderer { Model = car });
        rig.World.Set(e, new Collider { Shape = ColliderShape.Model });
        rig.World.Set(e, Rigidbody.Default);
        rig.Project.Selected.Set(e);
        var ui = new FakeInspectorUi();
        Draw(rig.Project, ui, e, body: true);

        Assert.Single(ui.Errors);
        Assert.Contains("has no collision shape", ui.Errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public void TheBakedShapeIsReadOnceAndAgainWhenTheFilesChange()
    {
        using ProjectRig rig = ImportedCar("<Collision kind=\"box\"/>");
        ModelCollisionCache cache = rig.Project.ModelCollisions;
        ModelCollisionSummary box = cache.SummaryOf("res://car.glb");
        Assert.Equal((CollisionKind.Box, "box", "a box", null), (box.Kind, box.KindName, box.Describe(), box.Problem));
        Assert.Same(cache.Of("res://car.glb"), cache.Of("res://car.glb"));

        ModelCollisionSummary missing = cache.SummaryOf("res://nothing.glb");
        Assert.Equal(CollisionKind.None, missing.Kind);
        Assert.NotNull(missing.Problem);
        Assert.Null(cache.Of("res://nothing.glb"));
        Assert.Equal(CollisionKind.None, cache.SummaryOf(0u).Kind);

        // Imported again with another shape and told so: the cache looks again.
        File.WriteAllText(Path.Combine(rig.Root, "game", "car.glb.wimp"), "<Import>\n  <Collision kind=\"mesh\"/>\n</Import>\n", new UTF8Encoding(false));
        ImportedProject.Mark(rig.Project);
        Assert.Equal(CollisionKind.Box, cache.SummaryOf("res://car.glb").Kind);       // not told yet
        rig.Project.NotifyAssetsChanged();
        Assert.Equal(CollisionKind.Mesh, cache.SummaryOf("res://car.glb").Kind);
    }

    [Fact]
    public void TheSummaryOfEveryKindReadsInWords()
    {
        Assert.Equal("12 hulls, 1,204 points", new ModelCollisionSummary(CollisionKind.Decomposed, 12, 1204, 0, null).Describe());
        Assert.Equal("1 hull, 1 point", new ModelCollisionSummary(CollisionKind.ConvexHull, 1, 1, 0, null).Describe());
        Assert.Equal("a triangle mesh, 3,000 triangles", new ModelCollisionSummary(CollisionKind.Mesh, 0, 99, 3000, null).Describe());
        Assert.Equal("a box", new ModelCollisionSummary(CollisionKind.Box, 0, 0, 0, null).Describe());
        Assert.Equal("no collision shape", new ModelCollisionSummary(CollisionKind.None, 0, 0, 0, null).Describe());
        Assert.Equal("it did not load", new ModelCollisionSummary(CollisionKind.None, 0, 0, 0, "it did not load").Describe());
        Assert.Equal(["none", "box", "convex_hull", "decomposed", "mesh"], Enum.GetValues<CollisionKind>().Select(ModelCollisionSummary.KindNameOf));
    }
}
