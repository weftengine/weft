using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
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
    public void PreviewKindOfWmatIsMaterial()
    {
        Assert.Equal(PreviewKind.Material, PreviewKinds.Of("res://materials/base.wmat"));
        Assert.Equal(PreviewKind.Material, PreviewKinds.Of("res://materials/BASE.WMAT"));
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

        Assert.Contains("Material", ui.Headings);
        Assert.Contains("Surface", ui.Headings);
        Assert.Contains("Textures", ui.Headings);

        ui.DragTo["Roughness"] = [0.9];
        ui.ToggleTo["Double sided"] = true;
        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.9f, model.GetFloat("roughness", 0f));
        Assert.True(model.DoubleSided);
    }
}
