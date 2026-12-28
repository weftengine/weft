using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Xunit;

namespace Weft.Editor.Tests;

[Collection("editor")]
public sealed class MaterialInspectorTests
{
    private static ProjectRig MaterialRig()
    {
        var rig = new ProjectRig();
        string shadersDir = Path.Combine(rig.Root, "game", "shaders");
        string materialsDir = Path.Combine(rig.Root, "game", "materials");
        Directory.CreateDirectory(shadersDir);
        Directory.CreateDirectory(materialsDir);
        File.WriteAllText(Path.Combine(shadersDir, "lit.slang"), "// dummy shader");
        File.WriteAllText(Path.Combine(materialsDir, "base.wmat"), """
            <?xml version="1.0" encoding="utf-8"?>
            <Material version="1" uid="uid://4k2m9x7q1w3za" shader="res://shaders/lit.slang">
              <Color name="baseColor" value="0.2 0.4 0.6 1"/>
              <Float name="roughness" value="0.35"/>
              <Float name="customTag" value="42"/>
            </Material>
            """);
        File.WriteAllText(Path.Combine(materialsDir, "child.wmat"), """
            <?xml version="1.0" encoding="utf-8"?>
            <Material version="1" uid="uid://4k2m9x7q1w3zb" parent="res://materials/base.wmat">
              <Float name="metallic" value="0.8"/>
            </Material>
            """);
        return rig;
    }

    [Fact]
    public void ModelLoadsEditsSavesAndPreservesCustomParameters()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");

        Assert.Null(model.LoadProblem);
        Assert.False(model.ReadOnly);
        Assert.False(model.HasParent);
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), model.GetColor4("baseColor", Vector4.One));
        Assert.Equal(0.35f, model.GetFloat("roughness", 0.5f));

        model.SetFloat("roughness", 0.75f);
        model.SetAlphaMode(AlphaMode.Mask);
        model.SetDoubleSided(true);

        Assert.Null(model.SaveProblem);
        Assert.Equal(0.75f, model.GetFloat("roughness", 0f));
        Assert.Equal(AlphaMode.Mask, model.AlphaMode);
        Assert.True(model.DoubleSided);

        MaterialAsset reloaded = MaterialAsset.Load(rig.Project.Session.World.Files!, "res://materials/base.wmat");
        Assert.Equal(AlphaMode.Mask, reloaded.AlphaMode);
        Assert.Equal(true, reloaded.DoubleSided);
        Assert.Contains(reloaded.Parameters, p => p.Name == "roughness" && MathF.Abs(p.AsFloat - 0.75f) < 1e-4f);
        Assert.Contains(reloaded.Parameters, p => p.Name == "customTag" && MathF.Abs(p.AsFloat - 42f) < 1e-4f);
    }

    [Fact]
    public void ModelHandlesParentInheritanceAndRejectsCycles()
    {
        using ProjectRig rig = MaterialRig();
        var child = new MaterialInspectorModel(rig.Project, "res://materials/child.wmat");

        Assert.Null(child.LoadProblem);
        Assert.True(child.HasParent);
        Assert.False(child.HasOwnParameter("baseColor"));
        Assert.True(child.HasOwnParameter("metallic"));
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), child.GetColor4("baseColor", Vector4.One));
        Assert.Equal(0.8f, child.GetFloat("metallic", 0f));

        // Override baseColor on child, then reset to inherited
        child.SetColor("baseColor", new Vector4(1f, 0f, 0f, 1f));
        Assert.True(child.HasOwnParameter("baseColor"));
        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), child.GetColor4("baseColor", Vector4.One));

        child.ResetParameter("baseColor");
        Assert.False(child.HasOwnParameter("baseColor"));
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), child.GetColor4("baseColor", Vector4.One));

        // Setting parent to self must be rejected without corrupting disk file
        child.SetParent(AssetRef.FromPath("res://materials/child.wmat"));
        Assert.NotNull(child.SaveProblem);
        Assert.Equal("res://materials/base.wmat", child.Parent.Path);
    }

    [Fact]
    public void ViewDrawsSectionsAndAppliesEditsThroughFakeUi()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new FakeInspectorUi();

        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(["Material", "Surface", "Textures", "Clearcoat", "Sheen", "Specular & IOR", "Anisotropy"], ui.Drawn.Where(w => w.Kind == "node").Select(w => w.Text));

        ui.DragTo["Roughness"] = [0.9];
        ui.ToggleTo["Double sided"] = true;
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.9f, model.GetFloat("roughness", 0f));
        Assert.True(model.DoubleSided);
    }

    [Fact]
    public void AnAssetFieldHasOneIdScopeItsOwnNotOneMoreFromTheView()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new TrackingInspectorUi();

        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0, ui.Depth);
        Assert.All(ui.AssetSlotIds, id => Assert.Equal("", id));                                          // the ImGui widget scopes its ids by its label (ImGuiInspectorUi.AssetReference)...
        Assert.Equal(ui.AssetLabels.Count, ui.AssetLabels.Distinct().Count());                            // ...so the labels of the fields are what keep them apart
        Assert.Contains("Shader", ui.AssetLabels);
        Assert.Contains("Parent", ui.AssetLabels);
        Assert.Contains("Base color map", ui.AssetLabels);
    }

    [Fact]
    public void EachFieldThatOverridesItsParentHasAContextMenuOfItsOwn()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/child.wmat");
        model.SetAlphaMode(AlphaMode.Blend);
        model.SetDoubleSided(true);
        model.SetTexture("normal", AssetRef.FromPath("res://a.png"));
        model.SetTexture("occlusion", AssetRef.FromPath("res://a.png"));
        model.SetBool("unlit", true);
        var ui = new FakeInspectorUi();

        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(6, ui.ContextMenus.Count);                                                           // those five and metallic, which the file has
        Assert.Equal(6, ui.ContextMenus.Distinct().Count());

        ui.ResetOn.Add("doubleSided");
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        Assert.False(model.IsDoubleSidedOverridden);
        Assert.True(model.IsAlphaModeOverridden);
    }

    [Fact]
    public void AValueThatIsNotTheUsualOneHasAnArrowThatPutsItBackWithoutAParentToo()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new FakeInspectorUi();
        void Draw(string? press = null)
        {
            ui.NextFrame();
            if (press is not null)
            {
                ui.ArrowOn.Add(press);
            }

            MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        }

        Draw();
        Assert.Equal(["baseColor", "roughness"], ui.Arrows);                                              // the alpha of the colour is 1, as usual
        Assert.Empty(ui.ContextMenus);                                                                    // "Reset to inherited" is for a material with a parent

        Draw(press: "roughness");
        Assert.False(model.HasOwnParameter("roughness"));
        Assert.Equal(0.5f, model.GetFloat("roughness", 0.5f));

        model.SetColor("baseColor", new Vector4(0.2f, 0.4f, 0.6f, 0.5f));
        Draw(press: "baseColor");
        Assert.Equal(new Vector4(1f, 1f, 1f, 0.5f), model.GetColor4("baseColor", Vector4.Zero));
        Draw(press: "baseColor_alpha");
        Assert.False(model.HasOwnParameter("baseColor"));

        model.SetFloat("metallic", 0f);                                                                   // written down, and what it is anyway
        Draw();
        Assert.Empty(ui.Arrows);
    }

    [Fact]
    public void TheRotationOfTheAnisotropyIsInDegrees()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new FakeInspectorUi();
        ui.DragTo["Rotation"] = [90];

        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(MathF.PI / 2f, model.GetFloat("anisotropyRotation", 0f), 1e-5f);
        ui.NextFrame();
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        Assert.Equal(90, ui.Drawn.Single(w => w.Label == "Rotation").Numbers![0], 3);
    }

    [Fact]
    public void ResettingTheAlphaKeepsTheColourAndTheOtherWayRound()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/child.wmat");
        string[] Menus(string reset = "")
        {
            var ui = new FakeInspectorUi();
            ui.ResetOn.Add(reset);
            MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
            return [.. ui.ContextMenus.Where(m => m.StartsWith("baseColor", StringComparison.Ordinal))];
        }

        Assert.Empty(Menus());
        model.SetColor("baseColor", new Vector4(1, 0, 0, 0.5f));
        Assert.Equal(["baseColor/reset", "baseColor_alpha/reset"], Menus());
        _ = Menus("baseColor_alpha/reset");
        Assert.Equal(new Vector4(1, 0, 0, 1), model.GetColor4("baseColor", Vector4.One));
        Assert.Equal(["baseColor/reset"], Menus());                                                      // the alpha is the parent's again, and no longer marked

        model.SetColor("baseColor", new Vector4(1, 0, 0, 0.5f));
        _ = Menus("baseColor/reset");
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 0.5f), model.GetColor4("baseColor", Vector4.One));
        Assert.True(model.HasOwnParameter("baseColor"));
        _ = Menus("baseColor_alpha/reset");
        Assert.False(model.HasOwnParameter("baseColor"));                                                // nothing of its own is left
        Assert.Empty(Menus());
    }

    [Fact]
    public void ADragWritesTheMaterialWhenItIsLetGoNotOnEveryFrame()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new FakeInspectorUi();
        VirtualFileSystem files = rig.Project.Session.World.Files!;
        float OnDisk() => MaterialAsset.Load(files, "res://materials/base.wmat").Parameters.Single(p => p.Name == "roughness").AsFloat;

        ui.HeldOn.Add("Roughness");
        ui.DragTo["Roughness"] = [0.5];
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        ui.DragTo["Roughness"] = [0.6];
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.6f, model.GetFloat("roughness", 0f));                                              // the inspector shows the drag...
        Assert.True(model.HasPendingEdit);
        Assert.Equal(0.35f, OnDisk());                                                                    // ...the file is not written yet

        ui.HeldOn.Clear();
        ui.DragTo.Clear();
        ui.ReleasedOn.Add("Roughness");
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.False(model.HasPendingEdit);
        Assert.Equal(0.6f, OnDisk());
    }

    [Fact]
    public void AToggleAndAPickWriteAtOnce()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        VirtualFileSystem files = rig.Project.Session.World.Files!;

        model.SetDoubleSided(true);

        Assert.False(model.HasPendingEdit);
        Assert.Equal(true, MaterialAsset.Load(files, "res://materials/base.wmat").DoubleSided);
    }

    [Fact]
    public void AColorFieldWritesWhenThePickerIsLetGo()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new FakeInspectorUi();
        VirtualFileSystem files = rig.Project.Session.World.Files!;

        ui.HeldOn.Add("Base color");
        ui.ColorTo["Base color"] = [1f, 0f, 0f];
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), model.GetColor4("baseColor", Vector4.Zero));
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), MaterialAsset.Load(files, "res://materials/base.wmat").Parameters.Single(p => p.Name == "baseColor").Value);

        ui.HeldOn.Clear();
        ui.ColorTo.Clear();
        ui.ReleasedOn.Add("Base color");
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), MaterialAsset.Load(files, "res://materials/base.wmat").Parameters.Single(p => p.Name == "baseColor").Value);
    }

    private static void Replace(ProjectRig rig, string file, string old, string with)
    {
        string path = Path.Combine(rig.Root, "game", "materials", file);
        string text = File.ReadAllText(path);
        Assert.Contains(old, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(old, with, StringComparison.Ordinal));
    }

    [Fact]
    public void AnEditGoesOnTopOfWhatAnotherProgramWroteToTheFile()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        Replace(rig, "base.wmat", "value=\"42\"", "value=\"43\"");

        model.SetFloat("roughness", 0.75f);

        Assert.Null(model.SaveProblem);
        MaterialAsset written = MaterialAsset.Load(rig.Project.Session.World.Files!, "res://materials/base.wmat");
        Assert.Equal(43f, written.Parameters.Single(p => p.Name == "customTag").AsFloat);
        Assert.Equal(0.75f, written.Parameters.Single(p => p.Name == "roughness").AsFloat);
    }

    [Fact]
    public void AFileThatChangesDuringADragIsNotOverwrittenByIt()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        model.Preview(() => model.SetFloat("roughness", 0.5f));
        Replace(rig, "base.wmat", "value=\"42\"", "value=\"43\"");
        string outside = File.ReadAllText(Path.Combine(rig.Root, "game", "materials", "base.wmat"));

        rig.Project.NotifyAssetsChanged();
        model.Update();                                                                                    // the drag goes on
        Assert.Equal(0.5f, model.GetFloat("roughness", 0f));
        model.Commit();

        Assert.Contains("changed on disk", model.SaveProblem, StringComparison.Ordinal);
        Assert.Equal(outside, rig.Project.Session.World.Files!.ReadAllText("res://materials/base.wmat"));
        Assert.Equal(43f, model.GetFloat("customTag", 0f));
        Assert.Equal(0.35f, model.GetFloat("roughness", 0f));
        rig.Project.NotifyAssetsChanged();
        model.Update();
        Assert.NotNull(model.SaveProblem);                                                                 // still said after the project noticed the change
    }

    [Fact]
    public void TheInspectorFollowsTheFileAndItsParent()
    {
        using ProjectRig rig = MaterialRig();
        var child = new MaterialInspectorModel(rig.Project, "res://materials/child.wmat");
        Replace(rig, "child.wmat", "0.8", "0.25");
        Replace(rig, "base.wmat", "0.35", "0.45");

        rig.Project.NotifyAssetsChanged();
        child.Update();

        Assert.Equal(0.25f, child.GetFloat("metallic", 0f));
        Assert.Equal(0.45f, child.GetFloat("roughness", 0f));
    }

    [Fact]
    public void AnEditIsUndoneInTheOrderTheEditsWereMade()
    {
        using ProjectRig rig = MaterialRig();
        EditorProject project = rig.Project;
        VirtualFileSystem files = project.Session.World.Files!;
        string first = files.ReadAllText("res://materials/base.wmat");
        var model = new MaterialInspectorModel(project, "res://materials/base.wmat");
        project.CreateEmpty();
        model.Preview(() => model.SetFloat("roughness", 0.5f));
        model.Preview(() => model.SetFloat("roughness", 0.6f));
        model.Commit();
        string edited = files.ReadAllText("res://materials/base.wmat");
        project.CreateEmpty();
        Assert.Equal(2, project.World.Roots().Count);

        Assert.True(project.Undo());                                                                       // the second entity
        Assert.Single(project.World.Roots());
        Assert.Equal("Edit base.wmat", project.UndoName);
        Assert.True(project.Undo());
        Assert.Equal(first, files.ReadAllText("res://materials/base.wmat"));                               // the whole drag, and the layout of the file
        model.Update();
        Assert.Equal(0.35f, model.GetFloat("roughness", 0f));
        Assert.True(project.Undo());
        Assert.Empty(project.World.Roots());
        Assert.False(project.Undo());

        Assert.True(project.Redo());
        Assert.Single(project.World.Roots());
        Assert.Equal(first, files.ReadAllText("res://materials/base.wmat"));
        Assert.True(project.Redo());
        Assert.Equal(edited, files.ReadAllText("res://materials/base.wmat"));
        model.Update();
        model.SetFloat("roughness", 0.9f);                                                                 // a new edit: what was undone in the scene is not done again on top of it
        Assert.Null(project.RedoName);
        Assert.False(project.Redo());
    }

    [Fact]
    public void AMaterialEditDoesNotMakeTheSceneUnsavedAndIsNotUndoneOverANewerFile()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        model.SetFloat("roughness", 0.75f);
        Assert.False(rig.Project.Dirty);
        Replace(rig, "base.wmat", "value=\"42\"", "value=\"43\"");
        string outside = File.ReadAllText(Path.Combine(rig.Root, "game", "materials", "base.wmat"));

        rig.Project.Undo();

        Assert.Equal(outside, File.ReadAllText(Path.Combine(rig.Root, "game", "materials", "base.wmat")));
    }

    [Fact]
    public void AnEditThatCouldNotBeWrittenStaysPendingAndIsWrittenLater()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.UserName == "root", "a read-only folder does not stop this user");
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        string folder = Path.Combine(rig.Root, "game", "materials");
        UnixFileMode mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(folder);
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                File.SetUnixFileMode(Path.Combine(folder, "base.wmat"), UnixFileMode.UserRead);
            }

            model.SetFloat("roughness", 0.75f);
            Assert.NotNull(model.SaveProblem);
            Assert.True(model.HasPendingEdit);
            Assert.Null(rig.Project.UndoName);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, mode);
            }
        }

        model.Commit();
        Assert.False(model.HasPendingEdit);
        Assert.Contains("0.75", File.ReadAllText(Path.Combine(folder, "base.wmat")), StringComparison.Ordinal);
    }

    [Fact]
    public void ARejectedEditIsNotKeptNorWritten()
    {
        using ProjectRig rig = MaterialRig();
        var child = new MaterialInspectorModel(rig.Project, "res://materials/child.wmat");
        VirtualFileSystem files = rig.Project.Session.World.Files!;
        string before = files.ReadAllText("res://materials/child.wmat");

        child.Preview(() => child.SetParent(AssetRef.FromPath("res://materials/child.wmat")));             // a cycle

        Assert.NotNull(child.SaveProblem);
        Assert.False(child.HasPendingEdit);
        Assert.Equal("res://materials/base.wmat", child.Parent.Path);
        child.Commit();
        Assert.Equal(before, files.ReadAllText("res://materials/child.wmat"));
    }

    [Fact]
    public void AMaterialOfAPackageIsReadOnlyByTheRuleThePhysicsMaterialSharesWithIt()
    {
        Assert.False(AssetFileModel.IsReadOnlyPath("res://materials/a.wmat"));
        Assert.False(AssetFileModel.IsReadOnlyPath("RES://materials/a.wmat"));
        Assert.True(AssetFileModel.IsReadOnlyPath("mod://pack/a.wmat"));
        Assert.True(typeof(AssetFileModel).IsAssignableFrom(typeof(MaterialInspectorModel)));
        Assert.True(typeof(AssetFileModel).IsAssignableFrom(typeof(PhysicsMaterialInspectorModel)));
    }

    private sealed class TrackingInspectorUi : IInspectorUi
    {
        private readonly FakeInspectorUi _inner = new();
        private readonly Stack<string> _ids = new();

        public int Depth => _ids.Count;
        public List<string> AssetSlotIds { get; } = [];
        public List<string> AssetLabels { get; } = [];

        public bool ItemActive => _inner.ItemActive;
        public bool ItemDeactivatedAfterEdit => _inner.ItemDeactivatedAfterEdit;

        public void PushId(string id)
        {
            _ids.Push(id);
            _inner.PushId(id);
        }

        public void PopId()
        {
            _ids.Pop();
            _inner.PopId();
        }

        public void BeginDisabled(bool disabled) => _inner.BeginDisabled(disabled);
        public void EndDisabled() => _inner.EndDisabled();
        public void Heading(string text) => _inner.Heading(text);
        public void Text(string text) => _inner.Text(text);
        public void Tooltip(string text) => _inner.Tooltip(text);
        public bool Drag(string label, Span<double> values, double speed, double min, double max, string format, bool mixed) => _inner.Drag(label, values, speed, min, max, format, mixed);
        public bool Toggle(string label, ref bool value, bool mixed) => _inner.Toggle(label, ref value, mixed);
        public int Combo(string label, string preview, IReadOnlyList<string> items, int selected) => _inner.Combo(label, preview, items, selected);
        public bool BeginNode(string id, string text) => _inner.BeginNode(id, text);
        public void EndNode() => _inner.EndNode();
        public bool Color(string label, Span<float> rgb, bool mixed) => _inner.Color(label, rgb, mixed);
        public bool EntityReference(string label, string text, ref ulong id, bool mixed) => _inner.EntityReference(label, text, ref id, mixed);

        public Weft.Editor.Inspector.AssetFieldResult AssetReference(string label, in Weft.Editor.Inspector.AssetFieldView view, Weft.Editor.Assets.AssetPicker picker)
        {
            AssetSlotIds.Add(string.Join('/', _ids.Reverse()));
            AssetLabels.Add(label);
            return _inner.AssetReference(label, in view, picker);
        }

        public bool TextInput(string label, ref string value, bool multiline, string hint = "") => _inner.TextInput(label, ref value, multiline, hint);
        public bool Button(string label, Weft.Editor.Icons.IconId? icon = null) => _inner.Button(label, icon);
        public void SameLine() => _inner.SameLine();
        public void ErrorText(string text) => _inner.ErrorText(text);
        public bool ContextMenuItem(string label) => _inner.ContextMenuItem(label);
        public void BeginOverridden(bool overridden) => ((IInspectorUi)_inner).BeginOverridden(overridden);
        public void EndOverridden(bool overridden) => ((IInspectorUi)_inner).EndOverridden(overridden);
        public bool BeginFieldContextMenu() => ((IInspectorUi)_inner).BeginFieldContextMenu();
        public bool ContextMenuOption(string label, bool enabled = true) => ((IInspectorUi)_inner).ContextMenuOption(label, enabled);
        public void EndFieldContextMenu() => ((IInspectorUi)_inner).EndFieldContextMenu();
    }
}
