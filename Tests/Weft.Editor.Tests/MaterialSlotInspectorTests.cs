using System;
using System.Linq;
using Weft.Ecs;
using Weft.Editor.Inspector;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The inspector's rows for <see cref="MaterialSlots"/>: one picker for each material slot of the entity's model, named as the model names it.</summary>
[Collection("editor")]
public sealed class MaterialSlotInspectorTests
{
    // A model of two triangles with two materials, "body" and "glass" (the same as the host tests use).
    private const string TwoSlotModel = """
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0,1]}],"nodes":[{"mesh":0},{"mesh":1,"translation":[2,0,0]}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":1}]}],"materials":[{"name":"body"},{"name":"glass"}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962},{"buffer":0,"byteOffset":36,"byteLength":6,"target":34963}],"buffers":[{"byteLength":44,"uri":"data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAAAAABAAIAAAA="}]}
        """;

    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(MaterialSlots).Module.ModuleHandle);
            Info = TypeRegistry.GetComponent<MaterialSlots>();
            Id = World.Component<MaterialSlots>();
            _inspector.Write("game/models/car.gltf", TwoSlotModel);
            _inspector.Write("game/materials/red.wmat", "<Material version=\"1\"><Color name=\"baseColor\" value=\"1 0 0 1\"/></Material>");
            Project.Catalog.Refresh();
        }

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public FakeInspectorUi Ui => _inspector.Ui;

        public ComponentInfo Info { get; }

        public Entity Id { get; }

        public Entity Car(bool withSlots = true)
        {
            Entity e = World.CreateEntity("Car");
            World.Set(e, new ModelRenderer { Model = Project.Session.Models.Load("res://models/car.gltf") });
            if (withSlots)
            {
                World.Set(e, new MaterialSlots());
            }

            _inspector.Select([e]);
            _inspector.ForgetHistory();
            return e;
        }

        public void Draw(Entity e, bool keep = false)
        {
            if (keep)
            {
                _inspector.DrawKeeping(e, info: Info, id: Id);
            }
            else
            {
                _inspector.Draw(e, info: Info, id: Id);
            }
        }

        public void Dispose() => _inspector.Dispose();
    }

    [Fact]
    public void OneRowForEachSlotOfTheModelNamedAsTheModelNamesItAndNoMore()
    {
        using var rig = new Rig();
        Entity car = rig.Car();

        rig.Draw(car, keep: true);

        Assert.Empty(rig.Ui.Headings);                                                 // the component's own header says it
        Assert.Equal(["body", "glass"], rig.Ui.Drawn.Select(w => w.Label));            // not 16 rows: the model has two slots
        Assert.All(rig.Ui.Drawn, w => Assert.Equal("asset", w.Kind));
        Assert.Empty(rig.Ui.Texts);
    }

    [Fact]
    public void AnEmptyRowSaysWhichMaterialTheModelHasThere()
    {
        using var rig = new Rig();
        Entity car = rig.Car();

        rig.Draw(car, keep: true);

        AssetFieldView body = rig.Ui.Single("asset", "body").Asset!.Value;
        Assert.True(body.Empty);
        Assert.Equal("body (model's own)", body.ShownText);
        Assert.Equal("glass (model's own)", rig.Ui.Single("asset", "glass").Asset!.Value.ShownText);
        Assert.Equal("None", body.Text);                                               // the text is still None: the placeholder is what the button shows
    }

    [Fact]
    public void PickingAMaterialSetsTheSlotAsOneUndoableStepAndTheRowShowsTheFile()
    {
        using var rig = new Rig();
        Entity car = rig.Car();

        rig.Ui.AssetPickTo["glass"] = "res://materials/red.wmat";
        rig.Draw(car);

        uint red = rig.Project.Session.Materials.Load("res://materials/red.wmat");
        MaterialSlots slots = rig.World.Get<MaterialSlots>(car);
        Assert.Equal(0u, slots.Slot0);
        Assert.Equal(red, slots.Slot1);
        Assert.Single(rig.Project.History.Steps);

        rig.Ui.NextFrame();
        rig.Draw(car, keep: true);
        AssetFieldView view = rig.Ui.Single("asset", "glass").Asset!.Value;
        Assert.Equal("red.wmat", view.ShownText);
        Assert.False(view.Empty);
        Assert.True(rig.Ui.Single("asset", "body").Asset!.Value.Empty);                // the other row is as it was

        rig.Project.History.Undo();
        Assert.Equal(0u, rig.World.Get<MaterialSlots>(car).Slot1);
        rig.Project.History.Redo();
        Assert.Equal(red, rig.World.Get<MaterialSlots>(car).Slot1);

        // Clear puts the row back to the model's own.
        rig.Ui.NextFrame();
        rig.Ui.AssetClear.Add("glass");
        rig.Draw(car);
        Assert.Equal(0u, rig.World.Get<MaterialSlots>(car).Slot1);
    }

    [Fact]
    public void WithoutAModelThereAreNoRowsAndALineSaysWhy()
    {
        using var rig = new Rig();
        Entity bare = rig.World.CreateEntity("Bare");
        rig.World.Set(bare, new MaterialSlots());
        Entity empty = rig.World.CreateEntity("Empty");
        rig.World.Set(empty, new ModelRenderer());
        rig.World.Set(empty, new MaterialSlots());

        foreach (Entity e in new[] { bare, empty })
        {
            rig.Ui.NextFrame();
            rig.Draw(e, keep: true);
            Assert.Empty(rig.Ui.Drawn);
            Assert.Single(rig.Ui.Texts);
        }
    }

    [Fact]
    public void ASlotWithNoNameOrANameAnotherSlotHasIsToldApartByItsNumber()
    {
        Assert.Equal("body", MaterialSlotRows.LabelOf(["body", "glass"], 0));
        Assert.Equal("Slot 1", MaterialSlotRows.LabelOf(["body", ""], 1));
        Assert.Equal("0: Material", MaterialSlotRows.LabelOf(["Material", "Material", "tyre"], 0));
        Assert.Equal("1: Material", MaterialSlotRows.LabelOf(["Material", "Material", "tyre"], 1));
        Assert.Equal("tyre", MaterialSlotRows.LabelOf(["Material", "Material", "tyre"], 2));
    }

    [Fact]
    public void TheComponentCanBeAddedFromTheInspectorsList()
    {
        using var rig = new Rig();
        Entity car = rig.Car(withSlots: false);
        var editor = new InspectorEditor(rig.Project);

        Assert.Contains("MaterialSlots", editor.AddCandidates(rig.Project.Selected.Items, "slots").Select(c => c.Name));
        Assert.True(editor.AddComponent(rig.Project.Selected.Items, rig.Info));
        Assert.True(rig.World.Has<MaterialSlots>(car));
        rig.Project.History.Undo();
        Assert.False(rig.World.Has<MaterialSlots>(car));
    }
}
