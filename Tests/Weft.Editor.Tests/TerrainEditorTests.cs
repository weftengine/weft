using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Terrain in the editor: Create, Terrain writes the document and its flat heightmap next to the scene, Add Component lists the component, the viewport outlines the selected terrain, and the maps are not textures.</summary>
[Collection("editor")]
public sealed class TerrainEditorTests
{
    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig() => System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Terrain).Module.ModuleHandle);

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public InspectorRig Inspector => _inspector;

        public string Full(string relative) => Path.Combine(_inspector.Root, "game", relative);

        public void Dispose() => _inspector.Dispose();
    }

    [Fact]
    public void CreateTerrainWritesTheDocumentAndAFlatHeightmapNextToTheSceneAndMakesAnEntityThatUsesIt()
    {
        using var rig = new Rig();
        Directory.CreateDirectory(rig.Full("levels"));
        Assert.True(rig.Project.TrySaveSceneAs("res://levels/one.wscn", out string? error), error);

        Entity made = rig.Project.CreateTerrain();

        Assert.False(made.IsNull);
        Assert.True(File.Exists(rig.Full("levels/Terrain.wter")));
        Assert.True(File.Exists(rig.Full("levels/Terrain.heights.png")));
        Assert.Equal("Ground", rig.World.GetName(made));
        Terrain terrain = rig.World.Get<Terrain>(made);
        Assert.NotEqual(0u, terrain.Asset);
        Assert.EndsWith("levels/Terrain.wter", rig.Project.Session.Terrain.PathOf(terrain.Asset), StringComparison.Ordinal);

        // What was written is the starter: 256 m, 257 samples, a heightmap that is flat at height 0.
        TerrainData data = TerrainData.Load(rig.Project.Session.Files!, "res://levels/Terrain.wter");
        Assert.Equal((256f, 257), (data.Size, data.Samples));
        Assert.Equal(0f, data.HeightAt(100f, 100f), 0.002f);
        Assert.Equal(257 * 257, data.Heights.Length);
        Assert.True(Png16.IsSixteenBitGrey(File.ReadAllBytes(rig.Full("levels/Terrain.heights.png")), out int width, out _));
        Assert.Equal(257, width);
        Assert.False(TerrainAsset.Load(rig.Project.Session.Files!, "res://levels/Terrain.wter").Uid.IsNone);
        Assert.Contains(made, rig.Project.Selected.Items);
    }

    [Fact]
    public void AScenelessProjectPutsTheTerrainInTheRootAndAnotherNameIsChosenWhenOneIsTaken()
    {
        using var rig = new Rig();

        Entity first = rig.Project.CreateTerrain();
        Entity second = rig.Project.CreateTerrain();

        Assert.True(File.Exists(rig.Full("Terrain.wter")));
        Assert.True(File.Exists(rig.Full("Terrain 2.wter")));
        Assert.True(File.Exists(rig.Full("Terrain 2.heights.png")));
        Assert.NotEqual(rig.World.Get<Terrain>(first).Asset, rig.World.Get<Terrain>(second).Asset);
        Assert.Equal("Ground 2", rig.World.GetName(second));
    }

    [Fact]
    public void AHeightmapThatIsAlreadyThereIsNotOverwrittenAndTheNextNameIsUsed()
    {
        using var rig = new Rig();
        File.WriteAllText(rig.Full("Terrain.heights.png"), "somebody's file");

        rig.Project.CreateTerrain();

        Assert.Equal("somebody's file", File.ReadAllText(rig.Full("Terrain.heights.png")));
        Assert.False(File.Exists(rig.Full("Terrain.wter")));
        Assert.True(File.Exists(rig.Full("Terrain 2.wter")));
    }

    [Fact]
    public void UndoRemovesTheEntityAndTheFilesStay()
    {
        using var rig = new Rig();
        Entity made = rig.Project.CreateTerrain();

        rig.Project.History.Undo();

        Assert.False(rig.World.IsAlive(made));
        Assert.True(File.Exists(rig.Full("Terrain.wter")));
        rig.Project.History.Redo();
        Assert.Equal(1, rig.World.Count<Terrain>());
    }

    [Fact]
    public void TheNewMenuOfTheAssetBrowserMakesTheSameTwoFiles()
    {
        using var rig = new Rig();
        AssetTemplate template = AssetTemplates.Find("terrain")!;

        template.Write(new TemplateContext(rig.Project), "res://Hills.wter", null);

        Assert.True(File.Exists(rig.Full("Hills.wter")));
        Assert.True(File.Exists(rig.Full("Hills.heights.png")));
        Assert.Equal("Hills.heights.png", TerrainAsset.Load(rig.Project.Session.Files!, "res://Hills.wter").HeightsFile);
        Assert.Throws<Weft.Content.ContentException>(() => template.Write(new TemplateContext(rig.Project), "res://Hills.wter", null));   // the map is there now
        Assert.Contains(AssetTemplates.All, t => t.Id == "terrain" && t.Format == Weft.Content.Assets.AssetFormats.Terrain);
    }

    [Fact]
    public void AddComponentListsTerrainAndAddsIt()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("e");
        rig.Inspector.Select([e]);

        Assert.Contains(rig.Inspector.Editor.AddCandidates([e], "terr"), c => c.Name == nameof(Terrain));
        Assert.True(rig.Inspector.Editor.AddComponent([e], TypeRegistry.GetComponent<Terrain>()));

        Assert.True(rig.World.Has<Terrain>(e));
        Assert.Equal(0u, rig.World.Get<Terrain>(e).Asset);
        Assert.DoesNotContain(rig.Inspector.Editor.AddCandidates([e], "terr"), c => c.Name == nameof(Terrain));   // already there
    }

    [Fact]
    public void TheViewportOutlinesTheBoxOfTheSelectedTerrain()
    {
        using var rig = new Rig();
        Entity made = rig.Project.CreateTerrain();
        rig.World.Set(made, Transform.At(new Double3(10, 5, -20)));
        var debug = new DebugDraw();

        bool drawn = TerrainGizmos.DrawBounds(debug, rig.World, rig.Project.Session.Terrain, made, new Trs(new Double3(10, 5, -20), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f), new Vector3(4)), 0xffffffffu);

        Assert.True(drawn);
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (DebugLine line in debug.Lines)
        {
            foreach (Double3 point in new[] { line.From, line.To })
            {
                min = Vector3.Min(min, (Vector3)point);
                max = Vector3.Max(max, (Vector3)point);
            }
        }

        // A flat terrain of 256 m with its corner at the entity's position: rotation and scale do not count; the box is as thin as the ground is flat.
        Assert.Equal(10f, min.X, 1e-3f);
        Assert.Equal(266f, max.X, 1e-3f);
        Assert.Equal(-20f, min.Z, 1e-3f);
        Assert.Equal(236f, max.Z, 1e-3f);
        Assert.Equal(5f, min.Y, 0.01f);
        Assert.Equal(5f, max.Y, 0.01f);
        Assert.False(TerrainGizmos.DrawBounds(new DebugDraw(), rig.World, rig.Project.Session.Terrain, rig.World.CreateEntity("none"), default, 0u));
    }

    [Fact]
    public void TheMapsOfATerrainAreNotListedAsTexturesToPick()
    {
        using var rig = new Rig();
        rig.Project.CreateTerrain();
        File.WriteAllBytes(rig.Full("loose.png"), Weft.Content.Png.Encode(2, 2, new byte[16]));

        Assert.True(Weft.Content.Terrain.TerrainMaps.IsMapOf("res://Terrain.heights.png", rig.Project.Session.Files!));
        Assert.False(Weft.Content.Terrain.TerrainMaps.IsMapOf("res://loose.png", rig.Project.Session.Files!));
    }
}
