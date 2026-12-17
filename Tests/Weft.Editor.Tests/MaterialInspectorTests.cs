using System;
using System.Collections.Generic;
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

    [Fact]
    public void AssetSlotsHaveDistinctBalancedIdScopes()
    {
        using ProjectRig rig = MaterialRig();
        var model = new MaterialInspectorModel(rig.Project, "res://materials/base.wmat");
        var ui = new TrackingInspectorUi();

        MaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0, ui.Depth);
        Assert.Equal(ui.AssetSlotIds.Count, ui.AssetSlotIds.Distinct().Count());
        Assert.Contains(ui.AssetSlotIds, id => id.Contains("shader", StringComparison.Ordinal));
        Assert.Contains(ui.AssetSlotIds, id => id.Contains("parent", StringComparison.Ordinal));
    }

    private sealed class TrackingInspectorUi : IInspectorUi
    {
        private readonly FakeInspectorUi _inner = new();
        private readonly Stack<string> _ids = new();

        public int Depth => _ids.Count;
        public List<string> AssetSlotIds { get; } = [];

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
            return _inner.AssetReference(label, in view, picker);
        }

        public bool TextInput(string label, ref string value, bool multiline) => _inner.TextInput(label, ref value, multiline);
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
