using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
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
        Assert.Equal("Terrain", rig.World.GetName(made)); // named like its component: the engine's components are not at the top level of the world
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
        Assert.Equal("Terrain 2", rig.World.GetName(second));
    }

    [Fact]
    public void ATerrainCalledTerrainIsUndoneAndRedoneAndTheComponentStaysWhole()
    {
        // An entity named like a component used to become that component when the component was registered after it, and undo then destroyed the component.
        using var rig = new Rig();
        Entity made = rig.Project.CreateTerrain();
        Entity component = rig.World.FindComponent("Terrain");
        Assert.NotEqual(component, made);
        Assert.Equal("Terrain", rig.World.GetName(made));

        rig.Project.History.Undo();
        Assert.False(rig.World.IsAlive(made));
        Assert.True(rig.World.IsAlive(component));
        rig.Project.History.Redo();
        Assert.True(rig.World.IsAlive(made));
        Assert.Equal("Terrain", rig.World.GetName(made));
        Assert.Equal(component, rig.World.FindComponent("Terrain"));
        Assert.NotEqual(0u, rig.World.Get<Terrain>(made).Asset);
        rig.Project.History.Undo();
        rig.Project.History.Redo();
        Assert.True(rig.World.Has<Terrain>(made));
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

    // New > Terrain writes two files and opens the name for editing: the document gets the name typed, and goes on naming the map it was made with.
    private static AssetBrowserModel RenamedTerrain(Rig rig)
    {
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Equal("res://New Terrain.wter", browser.Create(AssetTemplates.Find("terrain")!));
        browser.Prompt!.Text = "hills";
        Assert.True(browser.AcceptRename(), browser.Notice);
        Assert.True(File.Exists(rig.Full("hills.wter")), browser.Notice);
        Assert.True(File.Exists(rig.Full("New Terrain.heights.png")));
        return browser;
    }

    [Fact]
    public void ANewTerrainThatIsRenamedKeepsItsMapAndLeavesTheNameToTheNextOne()
    {
        using var rig = new Rig();
        AssetBrowserModel browser = RenamedTerrain(rig);

        Assert.True(TerrainMaps.IsMapOf("res://New Terrain.heights.png", rig.Project.Session.Files!));
        Assert.Equal("Terrain map", browser.Entries.Single(e => e.Name == "New Terrain.heights.png").KindLabel);
        Assert.Equal("res://New Terrain 2.wter", browser.Create(AssetTemplates.Find("terrain")!));
        Assert.True(File.Exists(rig.Full("New Terrain 2.heights.png")));
    }

    [Fact]
    public void ATerrainTakesItsMapsAlongWhenItMovesToAnotherFolder()
    {
        using var rig = new Rig();
        _ = RenamedTerrain(rig);

        MoveResult alone = new MoveDialogModel(rig.Project, [("res://New Terrain.heights.png", "res://levels/New Terrain.heights.png")]) { Consent = true }.Apply();
        Assert.Equal(MoveOutcome.Refused, alone.Outcome);
        Assert.Contains("a map of hills.wter", alone.Message, StringComparison.Ordinal);

        MoveResult moved = new MoveDialogModel(rig.Project, [("res://hills.wter", "res://levels/hills.wter")]) { Consent = true }.Apply();

        Assert.Equal(MoveOutcome.Moved, moved.Outcome);
        Assert.Equal(257, TerrainData.Load(rig.Project.Session.Files!, "res://levels/hills.wter").Samples);
        Assert.False(File.Exists(rig.Full("New Terrain.heights.png")));
    }

    [Fact]
    public void DeletingATerrainDeletesItsMapsUnlessAnotherTerrainNamesThem()
    {
        using var rig = new Rig();
        AssetBrowserModel browser = RenamedTerrain(rig);
        File.Copy(rig.Full("hills.wter"), rig.Full("copy.wter"));

        Assert.Equal(["res://hills.wter"], browser.PlanDelete(["res://hills.wter"]).Files);
        Assert.Contains(browser.PlanDelete(["res://New Terrain.heights.png"]).Warnings, w => w.Contains("is a map of res://", StringComparison.Ordinal));

        File.Delete(rig.Full("copy.wter"));
        DeletePlan plan = browser.PlanDelete(["res://hills.wter"]);
        Assert.Equal(["res://New Terrain.heights.png", "res://hills.wter"], plan.Files);
        Assert.Empty(plan.Warnings);
        Assert.True(browser.Delete(plan).Success);
        Assert.False(File.Exists(rig.Full("New Terrain.heights.png")));
    }

    // ---- The terrain tool ----

    private static Entity Selected(Rig rig, out TerrainData data)
    {
        Entity made = rig.Project.CreateTerrain();
        rig.Project.Selected.Set(made);
        rig.Project.History.Clear();   // the creation is not what these tests look at
        rig.Project.History.MarkSaved();
        data = rig.Project.Session.Terrain.Find(rig.World.Get<Terrain>(made).Asset)!;
        return made;
    }

    private static void Stroke(EditorProject project, Entity entity, TerrainBrushMode mode, float radius, params (float X, float Z)[] points)
    {
        TerrainTool tool = project.TerrainTool;
        tool.Brush.Mode = mode;
        tool.Brush.Radius = radius;
        tool.Brush.Strength = 1f;
        tool.Brush.Falloff = 0.5f;
        Assert.True(tool.BeginStroke(entity));
        foreach ((float x, float z) in points)
        {
            tool.Dab(new Vector3(x, 0f, z));
        }

        tool.EndStroke();
    }

    [Fact]
    public void TheToolIsAvailableForASelectedTerrainOnly()
    {
        using var rig = new Rig();
        Entity plain = rig.World.CreateEntity("plain");
        rig.Project.Selected.Set(plain);
        Assert.False(rig.Project.TerrainTool.Available);

        Entity ground = Selected(rig, out _);

        Assert.True(rig.Project.TerrainTool.Available);
        Assert.Equal(ground, rig.Project.Selected.Active);
        Assert.False(rig.Project.TerrainTool.BeginStroke(plain));
        Assert.False(rig.Project.TerrainTool.Active);   // switched on by the toolbar button, never by itself
    }

    [Fact]
    public void ARayFromTheViewportPicksTheGroundOfTheSelectedTerrain()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        rig.World.Set(ground, Transform.At(new Double3(1000, 10, -500)));

        TerrainPick? hit = rig.Project.TerrainTool.Pick(new PickRay(new Double3(1100, 60, -400), new Vector3(0, -1, 0)));
        TerrainPick? miss = rig.Project.TerrainTool.Pick(new PickRay(new Double3(5000, 60, -400), new Vector3(0, -1, 0)));

        Assert.NotNull(hit);
        Assert.Equal(100f, hit.Value.Local.X, 0.01f);
        Assert.Equal(100f, hit.Value.Local.Z, 0.01f);
        Assert.Equal(0f, hit.Value.Local.Y, 0.01f);   // flat ground at its own height 0
        Assert.Equal(1100.0, hit.Value.World.X, 0.01);
        Assert.Equal(10.0, hit.Value.World.Y, 0.01);
        Assert.Equal(-400.0, hit.Value.World.Z, 0.01);
        Assert.Null(miss);
        Assert.Equal(256f, data.Size);
    }

    [Fact]
    public void AStrokeChangesTheGroundMarksTheSceneDirtyAndUndoesAndRedoesAsOneStep()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        rig.Project.History.MarkSaved();
        Assert.False(rig.Project.SceneDirty);
        ushort[] before = data.Heights.ToArray();

        Stroke(rig.Project, ground, TerrainBrushMode.Raise, 12f, (100f, 100f), (110f, 100f), (120f, 100f));

        Assert.True(rig.Project.SceneDirty);
        Assert.Equal("Raise terrain", rig.Project.History.UndoName);
        Assert.Single(rig.Project.History.Steps);   // many dabs, one step
        Assert.NotEqual(before, data.Heights.ToArray());
        Assert.True(data.HeightAt(110f, 100f) > 0.1f);
        ushort[] after = data.Heights.ToArray();

        Assert.True(rig.Project.History.Undo());
        Assert.Equal(before, data.Heights.ToArray());
        Assert.False(rig.Project.SceneDirty);   // back at the saved state
        Assert.True(rig.Project.History.Redo());
        Assert.Equal(after, data.Heights.ToArray());
        Assert.True(rig.Project.SceneDirty);
    }

    [Fact]
    public void ADragThatChangedNothingIsNoStep()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out _);

        Stroke(rig.Project, ground, TerrainBrushMode.Flatten, 10f, (50f, 50f));   // the ground is flat already

        Assert.Empty(rig.Project.History.Steps);
        Assert.False(rig.Project.TerrainTool.Stroking);
    }

    [Fact]
    public void SavingTheSceneWritesTheMapsThatChangedAndUndoingBackToTheSaveIsCleanAgain()
    {
        using var rig = new Rig();
        Assert.True(rig.Project.TrySaveSceneAs("res://one.wscn", out _));
        Entity ground = Selected(rig, out TerrainData data);
        Stroke(rig.Project, ground, TerrainBrushMode.Raise, 15f, (100f, 100f));
        Stroke(rig.Project, ground, TerrainBrushMode.Paint, 15f, (100f, 100f));   // a terrain with no layers paints layer 0: nothing to see, the stroke is a no-op
        Assert.True(data.IsModified);
        Assert.False(File.Exists(rig.Full("Terrain.splat.png")));
        byte[] heightsBefore = File.ReadAllBytes(rig.Full("Terrain.heights.png"));

        Assert.True(rig.Project.TrySaveScene(out string? error), error);

        Assert.False(data.IsModified);
        Assert.False(rig.Project.SceneDirty);
        Assert.NotEqual(heightsBefore, File.ReadAllBytes(rig.Full("Terrain.heights.png")));
        TerrainData loaded = TerrainData.Load(rig.Project.Session.Files!, "res://Terrain.wter");
        Assert.Equal(data.Heights.ToArray(), loaded.Heights.ToArray());

        // A terrain that did not change is not written again.
        DateTime stamp = File.GetLastWriteTimeUtc(rig.Full("Terrain.heights.png"));
        Assert.True(rig.Project.TrySaveScene(out _));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(rig.Full("Terrain.heights.png")));

        // Undo, then save: the file goes back to the flat ground.
        rig.Project.History.Undo();
        Assert.True(rig.Project.SceneDirty);
        Assert.True(rig.Project.TrySaveScene(out _));
        Assert.Equal(0f, TerrainData.Load(rig.Project.Session.Files!, "res://Terrain.wter").HeightAt(100f, 100f), 0.01f);
    }

    [Fact]
    public void PaintingATerrainThatHasLayersMakesTheSplatMapAndTheDocumentNamesIt()
    {
        using var rig = new Rig();
        Assert.True(rig.Project.TrySaveSceneAs("res://one.wscn", out _));
        Entity ground = Selected(rig, out TerrainData data);
        // Two layers in the document: the terrain is made again from it.
        TerrainAsset asset = TerrainAsset.Load(rig.Project.Session.Files!, "res://Terrain.wter");
        TerrainAsset layered = new()
        {
            Uid = asset.Uid,
            HeightsFile = asset.HeightsFile,
            Layers = [new TerrainLayer(Weft.Core.Assets.AssetRef.FromPath("res://a.wmat"), 4f), new TerrainLayer(Weft.Core.Assets.AssetRef.FromPath("res://b.wmat"), 4f)],
        };
        File.WriteAllText(rig.Full("Terrain.wter"), layered.ToXml());
        _ = rig.Project.Session.Terrain.Reload("res://Terrain.wter");
        data = rig.Project.Session.Terrain.Find(rig.World.Get<Terrain>(ground).Asset)!;
        Assert.Equal(2, data.LayerCount);

        rig.Project.TerrainTool.Brush.Layer = 1;
        Stroke(rig.Project, ground, TerrainBrushMode.Paint, 20f, (100f, 100f));
        rig.Project.TerrainTool.Brush.Layer = 1;
        Assert.Equal(1, data.LayerAt(100f, 100f).Layer);
        Assert.True(rig.Project.TrySaveScene(out string? error), error);

        Assert.True(File.Exists(rig.Full("Terrain.splat.png")));
        Assert.Contains("Terrain.splat.png", File.ReadAllText(rig.Full("Terrain.wter")), StringComparison.Ordinal);
        TerrainData loaded = TerrainData.Load(rig.Project.Session.Files!, "res://Terrain.wter");
        Assert.Equal(1, loaded.LayerAt(100f, 100f).Layer);
        Assert.Equal(0, loaded.LayerAt(10f, 10f).Layer);
        Assert.Equal(2, loaded.LayerCount);   // the layers survived the document being written again
    }

    [Fact]
    public void WhatTheEditorWritesIsNotReadBackByTheHotReloaderButAnotherChangeIs()
    {
        using var rig = new Rig();
        Assert.True(rig.Project.TrySaveSceneAs("res://one.wscn", out _));
        Entity ground = Selected(rig, out TerrainData data);
        Stroke(rig.Project, ground, TerrainBrushMode.Raise, 15f, (100f, 100f));
        Assert.True(rig.Project.TrySaveScene(out _));
        TerrainLibrary library = rig.Project.Session.Terrain;
        uint revision = library.RevisionOf(rig.World.Get<Terrain>(ground).Asset);

        // The watcher reports the file the editor wrote: it is the ground in memory already.
        Assert.True(library.Reload("res://Terrain.heights.png"));
        Assert.Same(data, library.Find(rig.World.Get<Terrain>(ground).Asset));
        Assert.Equal(revision, library.RevisionOf(rig.World.Get<Terrain>(ground).Asset));

        // The same file written by someone else is read again.
        File.WriteAllBytes(rig.Full("Terrain.heights.png"), Png16.Encode(257, 257, new ushort[257 * 257]));
        Assert.True(library.Reload("res://Terrain.heights.png"));
        Assert.NotSame(data, library.Find(rig.World.Get<Terrain>(ground).Asset));
    }

    [Fact]
    public void UnsavedGroundSurvivesPlayingAndStoppingAndIsGivenToTheNewSession()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        Stroke(rig.Project, ground, TerrainBrushMode.Raise, 15f, (100f, 100f));
        float edited = data.HeightAt(100f, 100f);
        Assert.True(edited > 0.1f);

        Assert.True(rig.Project.TryReloadPackages(out string? error), error);   // the session is made again, as Play and Stop do

        TerrainData now = rig.Project.Session.Terrain.Find(rig.Project.Session.Terrain.Load("res://Terrain.wter"))!;
        Assert.Same(data, now);
        Assert.Equal(edited, now.HeightAt(100f, 100f), 0.001f);
        Assert.True(rig.Project.TerrainModified);
        rig.Project.History.Undo();   // the history still reaches it
        Assert.Equal(0f, now.HeightAt(100f, 100f), 0.01f);
    }

    [Fact]
    public void OpeningAnotherSceneThrowsAwayTheUnsavedGround()
    {
        using var rig = new Rig();
        Assert.True(rig.Project.TrySaveSceneAs("res://one.wscn", out _));
        Entity ground = Selected(rig, out _);
        Stroke(rig.Project, ground, TerrainBrushMode.Raise, 15f, (100f, 100f));
        Assert.True(rig.Project.TerrainModified);
        rig.Project.NewScene();

        Assert.False(rig.Project.TerrainModified);
        TerrainData reread = rig.Project.Session.Terrain.Find(rig.Project.Session.Terrain.Load("res://Terrain.wter"))!;
        Assert.Equal(0f, reread.HeightAt(100f, 100f), 0.01f);
        Assert.False(reread.IsModified);
    }

    // ---- Heightmap files ----

    [Fact]
    public void ImportingAHeightmapReplacesTheHeightsAsOneStepAndExportingWritesThemBack()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        var grey = new ushort[64 * 64];
        for (int z = 0; z < 64; z++)
        {
            for (int x = 0; x < 64; x++)
            {
                grey[(z * 64) + x] = (ushort)(x * 1000);
            }
        }

        string file = Path.Combine(rig.Inspector.Root, "ramp.png");
        File.WriteAllBytes(file, Png16.Encode(64, 64, grey));

        Assert.True(rig.Project.TerrainTool.TryImportHeightmap(ground, file, out string? error), error);

        Assert.Equal("Import heightmap", rig.Project.History.UndoName);
        Assert.Equal(0, data.Heights[0]);
        Assert.Equal(63000, data.Heights[256]);   // the right edge is the image's last column
        Assert.True(data.HeightAt(250f, 10f) > data.HeightAt(10f, 10f));
        string written = Path.Combine(rig.Inspector.Root, "out");
        Assert.True(rig.Project.TerrainTool.TryExportHeightmap(ground, written, out error), error);
        Assert.Equal(data.Heights.ToArray(), Png16.Decode("out.png", File.ReadAllBytes(written + ".png"), out int width, out _));
        Assert.Equal(257, width);

        Assert.True(rig.Project.History.Undo());
        Assert.Equal(0f, data.HeightAt(250f, 10f), 0.01f);
    }

    [Fact]
    public void AHeightmapChosenAfterPlayWasPressedIsNotImportedIntoTheRunningGame()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out _);
        string file = Path.Combine(rig.Inspector.Root, "grey.png");
        File.WriteAllBytes(file, Png16.Encode(2, 2, new ushort[4]));
        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        int steps = rig.Project.History.Steps.Count;

        Assert.False(rig.Project.TerrainTool.TryImportHeightmap(ground, file, out string? error)); // the answer of the file dialog, which stays open meanwhile

        Assert.Contains("playing", error, StringComparison.Ordinal);
        Assert.Equal(steps, rig.Project.History.Steps.Count);
        rig.Project.Stop();
        Assert.True(rig.Project.TerrainTool.TryImportHeightmap(ground, file, out error), error);
    }

    [Fact]
    public void ABrokenHeightmapIsRefusedWithAMessageAndChangesNothing()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        string file = Path.Combine(rig.Inspector.Root, "broken.png");
        File.WriteAllText(file, "not an image");

        Assert.False(rig.Project.TerrainTool.TryImportHeightmap(ground, file, out string? error));
        Assert.False(rig.Project.TerrainTool.TryImportHeightmap(ground, Path.Combine(rig.Inspector.Root, "none.png"), out string? missing));

        Assert.Contains("broken.png", error, StringComparison.Ordinal);
        Assert.Contains("none.png", missing, StringComparison.Ordinal);
        Assert.Empty(rig.Project.History.Steps);
        Assert.False(data.IsModified);
    }

    [Fact]
    public void TheHeightmapDialogsImportAndExportThroughTheFlow()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out TerrainData data);
        var dialogs = new ScriptedFileDialogs();
        List<string> messages = [];
        var flow = new DialogFlow(dialogs, () => rig.Project, messages.Add, _ => { }, _ => { }, _ => { });
        string file = Path.Combine(rig.Inspector.Root, "half.png");
        File.WriteAllBytes(file, Png16.Encode(8, 8, Enumerable.Repeat((ushort)40000, 64).ToArray()));

        flow.ImportHeightmap(ground);
        Assert.Equal(DialogRequestKind.OpenFile, dialogs.Pending!.Kind);
        dialogs.Choose(file);
        Assert.Equal(40000, data.Heights[1000]);
        Assert.Empty(messages);

        string target = Path.Combine(rig.Inspector.Root, "saved-heights.png");
        flow.ExportHeightmap(ground);
        Assert.Equal(DialogRequestKind.SaveFile, dialogs.Pending!.Kind);
        dialogs.Choose(target);
        Assert.True(File.Exists(target));

        flow.ImportHeightmap(ground);
        dialogs.Choose(Path.Combine(rig.Inspector.Root, "missing.png"));
        Assert.Single(messages);
    }

    [Fact]
    public void TheInspectorOffersTheBrushAndAskForTheHeightmapDialogs()
    {
        using var rig = new Rig();
        Entity ground = Selected(rig, out _);
        rig.Inspector.Select([ground]);
        FakeInspectorUi ui = rig.Inspector.Ui;
        ComponentInfo info = TypeRegistry.GetComponent<Terrain>();
        Entity id = rig.World.Component<Terrain>();

        rig.Inspector.DrawKeeping(ground, info: info, id: id);

        Assert.Contains("Terrain tool", ui.Headings);
        Assert.Contains(ui.Drawn, w => w.Kind == "toggle" && w.Label.EndsWith("Sculpt", StringComparison.Ordinal));
        Assert.Contains(ui.Drawn, w => w.Kind == "combo" && w.Label.EndsWith("Brush", StringComparison.Ordinal));
        Assert.Contains(ui.Drawn, w => w.Kind == "drag" && w.Label.EndsWith("Radius", StringComparison.Ordinal));

        string import = ui.Drawn.Single(w => w.Kind == "button" && w.Label.EndsWith("Import heightmap...", StringComparison.Ordinal)).Label;
        string export = ui.Drawn.Single(w => w.Kind == "button" && w.Label.EndsWith("Export heightmap...", StringComparison.Ordinal)).Label;
        string toggle = ui.Drawn.Single(w => w.Kind == "toggle" && w.Label.EndsWith("Sculpt", StringComparison.Ordinal)).Label;
        string brushCombo = ui.Drawn.Single(w => w.Kind == "combo" && w.Label.EndsWith("Brush", StringComparison.Ordinal)).Label;

        ui.NextFrame();
        ui.Pressed.Add(import);
        rig.Inspector.DrawKeeping(ground, info: info, id: id);
        Assert.Equal((TerrainFileRequest.Import, ground), rig.Project.TakeTerrainFileRequest());
        Assert.Null(rig.Project.TakeTerrainFileRequest());

        ui.NextFrame();
        ui.Pressed.Add(export);
        rig.Inspector.DrawKeeping(ground, info: info, id: id);
        Assert.Equal((TerrainFileRequest.Export, ground), rig.Project.TakeTerrainFileRequest());

        ui.NextFrame();
        ui.ToggleTo[toggle] = true;
        ui.PickIndex[brushCombo] = 4;   // Paint layer
        rig.Inspector.DrawKeeping(ground, info: info, id: id);
        Assert.True(rig.Project.TerrainTool.Active);
        Assert.Equal(TerrainBrushMode.Paint, rig.Project.TerrainTool.Brush.Mode);
        Assert.Empty(rig.Project.History.Steps);   // the brush is the editor's, not the scene's
    }
}
