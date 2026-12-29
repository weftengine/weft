using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using Weft.Content.Assets;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Navigation;
using Weft.Physics;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Baking navigation meshes from the editor, the Fit button, the view toggle, the shapes the viewport outlines and the inspector's rows for the navigation components.</summary>
[Collection("editor")]
public sealed class NavigationEditorTests
{
    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(NavMeshVolume).Module.ModuleHandle);
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Collider).Module.ModuleHandle);
            VolumeInfo = TypeRegistry.GetComponent<NavMeshVolume>();
            VolumeId = World.Component<NavMeshVolume>();
        }

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public FakeInspectorUi Ui => _inspector.Ui;

        public InspectorEditor Editor => _inspector.Editor;

        public NavigationBaker Baker => Project.NavigationBaker;

        public ComponentInfo VolumeInfo { get; }

        public Entity VolumeId { get; }

        public string Folder => Path.Combine(_inspector.Root, "game");

        /// <summary>A static floor of 30 by 30 metres whose top is at y = 0.</summary>
        public Entity Floor()
        {
            Entity floor = World.CreateEntity("Floor");
            World.Set(floor, Transform.At(new Double3(0, -0.5, 0)));
            World.Set(floor, new Collider { Shape = ColliderShape.Box, Size = new Vector3(30, 1, 30) });
            return floor;
        }

        /// <summary>A volume of 24 by 8 by 24 metres in coarse cells, so that a bake is quick.</summary>
        public Entity Volume(string name = "nav", double x = 0)
        {
            Entity volume = World.CreateEntity(name);
            World.Set(volume, Transform.At(new Double3(x, 3, 0)));
            World.Set(volume, new NavMeshVolume { Size = new Vector3(24, 8, 24), CellSize = 0.5f, CellHeight = 0.25f });
            return volume;
        }

        public void Save() => Assert.True(Project.TrySaveSceneAs("res://level.wscn", out string? error), error);

        /// <summary>Lets the baker run until it is done, with a wall-clock limit (a bake is on worker threads, so no frame count says when).</summary>
        public void Finish()
        {
            var clock = Stopwatch.StartNew();
            while (Baker.IsBusy)
            {
                Baker.Update();
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(120), "the bake did not end in 120 seconds");
                Thread.Sleep(5);
            }
        }

        public NavMeshVolume Of(Entity volume) => World.Get<NavMeshVolume>(volume);

        public void Select(Entity e)
        {
            Project.Selected.Set([e], e);
            _inspector.ForgetHistory();
        }

        public void DrawVolume(Entity e, bool keep = false)
        {
            if (keep)
            {
                _inspector.DrawKeeping(e, info: VolumeInfo, id: VolumeId);
            }
            else
            {
                _inspector.Draw(e, info: VolumeInfo, id: VolumeId);
            }
        }

        public void Draw<T>(Entity e, bool keep = true)
            where T : unmanaged
        {
            ComponentInfo info = TypeRegistry.GetComponent<T>();
            Entity id = World.Component<T>();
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

    // ---- Baking ----

    [Fact]
    public void ABakeSavesTheMeshNextToTheSceneAndSetsTheVolumesFieldAsOneUndoableStep()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        rig.Save();
        rig.Select(volume);

        Assert.True(rig.Baker.Start(volume));
        Assert.True(rig.Baker.IsQueued(volume));
        rig.Finish();

        string file = Path.Combine(rig.Folder, "level.nav.wnav");
        Assert.True(File.Exists(file), rig.Baker.MessageOf(volume));
        NavMeshData data = NavMeshData.Parse(File.ReadAllBytes(file), file);
        Assert.True(data.Mesh.Length > 0);
        Assert.True(data.Settings.Matches(rig.Of(volume).Resolve()));

        // A sidecar with a UID, as the asset database makes for a new file.
        string sidecar = file + ImportSidecar.Suffix;
        Assert.True(File.Exists(sidecar));
        Assert.False(ImportSidecar.ReadUid(File.ReadAllText(sidecar)).IsNone);
        Assert.Equal(ImportSidecar.ReadUid(File.ReadAllText(sidecar)), rig.Project.Session.World.Assets!.UidOf("res://level.nav.wnav"));

        // The field names it, in one step that undoes and redoes.
        uint id = rig.Of(volume).NavMesh;
        Assert.NotEqual(0u, id);
        Assert.Equal("res://level.nav.wnav", rig.Project.Session.Navigation.PathOf(id));
        Assert.Single(rig.Project.History.Steps);
        Assert.True(rig.Project.SceneDirty);
        Assert.StartsWith("Saved level.nav.wnav", rig.Baker.MessageOf(volume), StringComparison.Ordinal);

        rig.Project.History.Undo();
        Assert.Equal(0u, rig.Of(volume).NavMesh);
        Assert.True(File.Exists(file));                       // the file stays
        rig.Project.History.Redo();
        Assert.Equal(id, rig.Of(volume).NavMesh);

        // The scene saves the path and the UID of the file.
        rig.Save();
        string scene = File.ReadAllText(Path.Combine(rig.Folder, "level.wscn"));
        Assert.Contains("level.nav.wnav", scene, StringComparison.Ordinal);
    }

    [Fact]
    public void ABakeReadsTheSceneAsItIsEditedAndGivesTheEditedWorldNoPhysicsBodies()
    {
        using var rig = new Rig();
        Entity volume = rig.Volume();
        rig.Save();                                           // the saved scene has no ground…
        Entity floor = rig.Floor();                           // …the edit that is not saved does
        rig.Select(volume);

        Assert.True(rig.Baker.Start(volume));
        rig.Finish();

        Assert.True(File.Exists(Path.Combine(rig.Folder, "level.nav.wnav")), rig.Baker.MessageOf(volume));
        Assert.False(rig.World.Has<Body>(floor));             // no body in the world that is saved and undone
        Assert.Equal(0, rig.Project.Session.Physics.BodyCount);
    }

    [Fact]
    public void ABakeOfAVolumeWithNoGroundSavesNothingAndSaysWhy()
    {
        using var rig = new Rig();
        Entity volume = rig.Volume();
        rig.Save();
        rig.Select(volume);

        Assert.True(rig.Baker.Start(volume));
        rig.Finish();

        Assert.False(File.Exists(Path.Combine(rig.Folder, "level.nav.wnav")));
        Assert.Equal(0u, rig.Of(volume).NavMesh);
        Assert.Empty(rig.Project.History.Steps);
        Assert.Contains("no static collision", rig.Baker.MessageOf(volume), StringComparison.Ordinal);
    }

    [Fact]
    public void ACancelledBakeLeavesNoFileAndNoChange()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        rig.Save();
        rig.Select(volume);

        Assert.True(rig.Baker.Start(volume));
        rig.Baker.Cancel(volume);                             // whether or not the worker had finished: the result is thrown away
        rig.Finish();

        Assert.False(File.Exists(Path.Combine(rig.Folder, "level.nav.wnav")));
        Assert.Equal(0u, rig.Of(volume).NavMesh);
        Assert.Empty(rig.Project.History.Steps);
        Assert.StartsWith("Cancelled", rig.Baker.MessageOf(volume), StringComparison.Ordinal);
        Assert.False(rig.Baker.IsBusy);
    }

    [Fact]
    public void BakeAllBakesEachVolumeOneAfterTheOtherEachAsAStepOfItsOwn()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity a = rig.Volume("a", -5);
        Entity b = rig.Volume("b", 5);
        rig.Save();
        rig.Select(a);

        Assert.Null(rig.Baker.WhyNotAll());
        Assert.Equal(2, rig.Baker.StartAll());
        Assert.Equal(2, rig.Baker.Pending);
        rig.Finish();

        Assert.True(File.Exists(Path.Combine(rig.Folder, "level.a.wnav")));
        Assert.True(File.Exists(Path.Combine(rig.Folder, "level.b.wnav")));
        Assert.NotEqual(0u, rig.Of(a).NavMesh);
        Assert.NotEqual(0u, rig.Of(b).NavMesh);
        Assert.NotEqual(rig.Of(a).NavMesh, rig.Of(b).NavMesh);
        Assert.Equal(2, rig.Project.History.Steps.Count);
    }

    [Fact]
    public void AVolumeThatChangedSinceItsFileWasBakedIsToldToBakeAgainUntilItIs()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        rig.Save();
        rig.Select(volume);
        Assert.Null(rig.Baker.StaleWarning(volume));                          // no file: nothing to be stale

        _ = rig.Baker.Start(volume);
        rig.Finish();
        Assert.Null(rig.Baker.StaleWarning(volume));

        NavMeshVolume changed = rig.Of(volume);
        changed.AgentRadius = 0.6f;
        rig.World.Set(volume, changed);
        Assert.Equal("Baked with other settings: bake again.", rig.Baker.StaleWarning(volume));

        // The inspector draws it under the mesh, and the Bake button is there.
        rig.DrawVolume(volume, keep: true);
        Assert.Contains("Baked with other settings: bake again.", rig.Ui.Errors);
        Assert.Contains("NavMesh/Bake", rig.Ui.Drawn.Select(w => w.Label));

        rig.Ui.NextFrame();
        rig.Ui.Pressed.Add("NavMesh/Bake");
        rig.DrawVolume(volume);
        rig.Finish();
        Assert.Null(rig.Baker.StaleWarning(volume));
        Assert.True(rig.Project.Session.Navigation.Find(rig.Of(volume).NavMesh)!.Settings.Matches(rig.Of(volume).Resolve()));
    }

    [Fact]
    public void ABakeNeedsASavedSceneTheEditingStateAndAVolume()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        Assert.Contains("Save the scene first", rig.Baker.WhyNot(volume), StringComparison.Ordinal);
        Assert.False(rig.Baker.Start(volume));
        Assert.False(rig.Baker.IsBusy);
        Assert.Contains("Save the scene first", rig.Baker.MessageOf(volume), StringComparison.Ordinal);
        Assert.Contains("Save the scene first", rig.Baker.WhyNotAll(), StringComparison.Ordinal);

        rig.Save();
        Assert.Null(rig.Baker.WhyNot(volume));
        Assert.Contains("no navigation volume", rig.Baker.WhyNot(rig.Floor()), StringComparison.Ordinal);

        // Too big for its cells: the bake would be refused.
        rig.World.Set(volume, new NavMeshVolume { Size = new Vector3(4000, 8, 4000), CellSize = 0.05f });
        Assert.Contains("too big", rig.Baker.WhyNot(volume), StringComparison.Ordinal);

        Assert.True(rig.Project.Play());
        Assert.Contains("Stop the game", rig.Baker.WhyNotNow(), StringComparison.Ordinal);
        rig.Project.Stop();
        Assert.Null(rig.Baker.WhyNotNow());
    }

    [Fact]
    public void TheFileNameIsTheSceneAndTheVolumeNameMadeSafeAndTellsThemApartWhenVolumesShareOne()
    {
        Assert.Equal("nav", NavigationBaker.Sanitize("nav"));
        Assert.Equal("Level-2_-upper", NavigationBaker.Sanitize("Level 2/ upper"));
        Assert.Equal("Navigation-volume", NavigationBaker.Sanitize(" Navigation volume "));
        Assert.Equal("volume", NavigationBaker.Sanitize(null));
        Assert.Equal("volume", NavigationBaker.Sanitize("..."));
        Assert.Equal("volume", NavigationBaker.Sanitize("???"));

        using var rig = new Rig();
        Entity a = rig.Volume("hall");
        Entity b = rig.World.CreateEntity("hall", rig.World.CreateEntity("Level 2"));    // names are only the siblings' to keep apart: under another parent it is the same
        rig.World.Set(b, new NavMeshVolume());
        Entity c = rig.Volume("yard");
        Assert.Null(rig.Baker.FileNameOf(a));                                 // no scene file yet
        rig.Save();
        Assert.Equal("level.hall-1.wnav", rig.Baker.FileNameOf(a));
        Assert.Equal("level.hall-2.wnav", rig.Baker.FileNameOf(b));
        Assert.Equal("level.yard.wnav", rig.Baker.FileNameOf(c));
        Assert.Equal("res://level.yard.wnav", rig.Baker.PathOf(c));
    }

    // ---- Fit ----

    [Fact]
    public void FitSizesTheVolumeToTheStaticCollidersAndCentresItAsOneUndoableStep()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity wall = rig.World.CreateEntity("Wall");
        rig.World.Set(wall, Transform.At(new Double3(15, 2, 0)));
        rig.World.Set(wall, new Collider { Shape = ColliderShape.Box, Size = new Vector3(1, 4, 30) });
        Entity crate = rig.World.CreateEntity("Crate");                       // a body that moves is not ground
        rig.World.Set(crate, Transform.At(new Double3(100, 1, 0)));
        rig.World.Set(crate, new Collider { Shape = ColliderShape.Box, Size = Vector3.One });
        rig.World.Set(crate, Rigidbody.Default);
        Entity zone = rig.World.CreateEntity("Zone");                         // nor is a trigger
        rig.World.Set(zone, Transform.At(new Double3(-100, 1, 0)));
        rig.World.Set(zone, new Collider { Shape = ColliderShape.Box, Size = Vector3.One, IsTrigger = true });
        Entity volume = rig.Volume();
        rig.World.Set(volume, new NavMeshVolume { AgentHeight = 2 });
        rig.World.PropagateTransforms();
        rig.Select(volume);

        Assert.Equal(1, NavigationFit.Fit(rig.Project, [volume]));
        Assert.Equal(volume, rig.Project.Selection);                           // the volume stays selected

        // x from -15 to 15.5, y from -1 to 4 and 2 more for the agent, z from -15 to 15.
        Assert.Equal(new Vector3(30.5f, 7, 30), rig.Of(volume).Size);
        Assert.Equal(new Double3(0.25, 2.5, 0), rig.World.Get<Transform>(volume).Position);
        Assert.Single(rig.Project.History.Steps);

        rig.Project.History.Undo();
        Assert.Equal(Vector3.Zero, rig.Of(volume).Size);
        Assert.Equal(new Double3(0, 3, 0), rig.World.Get<Transform>(volume).Position);
        rig.Project.History.Redo();
        Assert.Equal(new Vector3(30.5f, 7, 30), rig.Of(volume).Size);
    }

    [Fact]
    public void FitUnderAParentPutsTheVolumeAtTheCentreInTheWorld()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity parent = rig.World.CreateEntity("Level");
        rig.World.Set(parent, Transform.At(new Double3(10, 0, 0)));
        Entity volume = rig.Volume();
        rig.World.SetParent(volume, parent);
        rig.World.PropagateTransforms();

        Assert.Equal(1, NavigationFit.Fit(rig.Project, [volume]));
        rig.World.PropagateTransforms();
        Assert.Equal(0, rig.World.ComputeWorldTransform(volume).Position.X, 6);
        Assert.Equal(-10, rig.World.Get<Transform>(volume).Position.X, 6);
    }

    [Fact]
    public void FitHasNothingToDoWithoutGroundAndTheButtonSaysSo()
    {
        using var rig = new Rig();
        Entity volume = rig.Volume();
        rig.Select(volume);
        Assert.NotNull(NavigationFit.WhyNot(rig.Project));
        Assert.Equal(0, NavigationFit.Fit(rig.Project, [volume]));
        Assert.Empty(rig.Project.History.Steps);

        rig.DrawVolume(volume, keep: true);
        Assert.True(rig.Ui.Drawn.Single(w => w.Kind == "button" && w.Label == "Size/Fit to model bounds").Disabled);

        rig.Ui.NextFrame();
        _ = rig.Floor();
        rig.World.PropagateTransforms();
        rig.Ui.Pressed.Add("Size/Fit to model bounds");
        rig.DrawVolume(volume);
        Assert.Equal(new Vector3(30, 2.8f, 30), rig.Of(volume).Size);          // 1 of floor below its top, 1.8 of agent above it
        Assert.Single(rig.Project.History.Steps);
    }

    [Fact]
    public void TheVolumeOfAnOpenPrefabIsNotFittedToTheGroundOfTheScene()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity inScene = rig.Volume();
        rig.World.PropagateTransforms();
        Directory.CreateDirectory(Path.Combine(rig.Folder, "prefabs"));
        File.WriteAllText(Path.Combine(rig.Folder, "prefabs", "room.wprf"), """
            <Prefab version="1">
              <Entity id="1" name="Room"><Transform/><NavMeshVolume/></Entity>
            </Prefab>
            """);
        Assert.True(rig.Project.TryOpenPrefab("res://prefabs/room.wprf", out string? error), error);
        World scene = rig.Project.SceneWorld;
        Vector3 size = scene.Get<NavMeshVolume>(inScene).Size;

        Assert.Contains("prefab", NavigationFit.WhyNot(rig.Project)!, StringComparison.Ordinal);
        Assert.Equal(0, NavigationFit.Fit(rig.Project, [inScene]));                                       // the prefab's world may have an entity with that id too

        Assert.Equal(size, scene.Get<NavMeshVolume>(inScene).Size);
        Assert.Empty(rig.Project.History.Steps);
        rig.Project.ExitPrefabMode();
        Assert.Null(NavigationFit.WhyNot(rig.Project));
    }

    [Fact]
    public void WhetherTheVolumeCanBeFittedDoesNotOutlineTheWholeScene()
    {
        using var rig = new Rig();
        long Allocated()
        {
            rig.World.PropagateTransforms();
            Assert.Null(NavigationFit.WhyNot(rig.Project));
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Null(NavigationFit.WhyNot(rig.Project));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        _ = rig.Floor();
        long one = Allocated();
        for (int i = 0; i < 500; i++)
        {
            Entity box = rig.World.CreateEntity($"Box {i}");
            rig.World.Set(box, Transform.At(new Double3(i, 0, 0)));
            rig.World.Set(box, new Collider { Shape = ColliderShape.Box, Size = Vector3.One });
        }

        long many = Allocated();
        Assert.True(many < one + 10_000, $"{one} bytes with one collider, {many} with 501");
    }

    // ---- What the viewport draws ----

    [Fact]
    public void ASelectedVolumeAreaAndObstacleAreOutlinedAndAllModeAddsTheOthersDimly()
    {
        using var rig = new Rig();
        Entity volume = rig.Volume();
        rig.World.Set(volume, new NavMeshVolume { Size = new Vector3(10, 4, 6) });
        Entity area = rig.World.CreateEntity("Area");
        rig.World.Set(area, new Transform(new Double3(30, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), Vector3.One));
        rig.World.Set(area, new NavArea { Size = new Vector3(2, 1, 6) });
        Entity cylinder = rig.World.CreateEntity("Post");
        rig.World.Set(cylinder, Transform.At(new Double3(0, 1, 30)));
        rig.World.Set(cylinder, new NavObstacle { Radius = 0.5f, Height = 2 });
        Entity box = rig.World.CreateEntity("Crate box");
        rig.World.Set(box, Transform.At(new Double3(0, 1, -30)));
        rig.World.Set(box, new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(2, 2, 4) });
        rig.World.PropagateTransforms();
        rig.Project.Selected.Set([volume], volume);

        var debug = new DebugDraw();
        EditorHelpers.Draw(rig.World, rig.Project.Session.Models, debug, rig.Project.Selected, default);
        // The box of the volume, whatever its size: from -5 to 5 along x, 1 to 5 along y (centre y 3), -3 to 3 along z.
        Assert.Contains(debug.Lines.ToArray(), l => l.From.X is -5 or 5 && l.To.X is -5 or 5 && l.From.Y is 1 or 5 && l.From.Z is -3 or 3);
        Assert.DoesNotContain(debug.Lines.ToArray(), l => l.From.X > 20);          // the area is not selected
        Assert.Equal(0, NavigationGizmos.DrawAllShapes(debug, rig.World, NavigationGizmoMode.Selected, rig.Project.Selected.Items));

        var all = new DebugDraw();
        Assert.Equal(3, NavigationGizmos.DrawAllShapes(all, rig.World, NavigationGizmoMode.All, rig.Project.Selected.Items));
        // The area's box is turned a quarter: 2 by 6 becomes 6 by 2 along x and z.
        double areaMinX = all.Lines.ToArray().Where(l => l.From.X > 20).Min(l => l.From.X);
        double areaMaxX = all.Lines.ToArray().Where(l => l.From.X > 20).Max(l => l.From.X);
        Assert.InRange(areaMinX, 26.99, 27.01);
        Assert.InRange(areaMaxX, 32.99, 33.01);
        // The cylinder's circles are as wide as its radius, and its box obstacle as wide as its size.
        Assert.All(all.Lines.ToArray().Where(l => l.From.Z > 20), l => Assert.InRange(Math.Abs(l.From.X), 0, 0.51));
        Assert.Contains(all.Lines.ToArray(), l => l.From.Z is -32 or -28 && l.From.X is -1 or 1);
        Assert.NotEqual(NavigationGizmos.DimVolumeColor, NavigationGizmos.DimObstacleColor);
    }

    [Fact]
    public void TheMeshOfABakedVolumeIsDrawnForTheSelectedVolumeOrForAllAndNotWhenOff()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity a = rig.Volume("a", -5);
        Entity b = rig.Volume("b", 5);
        rig.Save();
        Assert.Equal(2, rig.Baker.StartAll());
        rig.Finish();
        rig.Select(a);

        NavigationSystem navigation = rig.Project.Session.Navigation;
        var debug = new DebugDraw();
        Assert.False(NavigationGizmos.DrawMeshes(navigation, debug, rig.World, NavigationGizmoMode.Off, rig.Project.Selected.Items));
        Assert.True(debug.IsEmpty);

        navigation.Refresh();                                   // the editing session runs nothing: the meshes load when they are drawn
        Assert.True(NavigationGizmos.DrawMeshes(navigation, debug, rig.World, NavigationGizmoMode.Selected, rig.Project.Selected.Items));
        int one = debug.TriangleCount;
        Assert.True(one > 0);
        Assert.All(debug.Triangles.ToArray(), t => Assert.True(t.A.X < 13));          // the first volume's, centred on x = -5

        debug.Clear();
        _ = NavigationGizmos.DrawMeshes(navigation, debug, rig.World, NavigationGizmoMode.All, rig.Project.Selected.Items);
        Assert.True(debug.TriangleCount > one);

        // Nothing selected that is a volume: nothing to draw in Selected mode.
        rig.Project.Selected.Set([rig.World.CreateEntity("Other")], null);
        debug.Clear();
        Assert.False(NavigationGizmos.DrawMeshes(navigation, debug, rig.World, NavigationGizmoMode.Selected, rig.Project.Selected.Items));
        Assert.True(b.Id != 0);
    }

    // ---- The inspector ----

    [Fact]
    public void AnObstacleShowsTheRowsOfItsShapeAndTheAvoidanceShowsItsNames()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Post");
        rig.World.Set(e, NavObstacle.Default);
        rig.Select(e);
        rig.Draw<NavObstacle>(e);
        string[] cylinder = Labels(rig);
        Assert.Contains("Radius", cylinder);
        Assert.Contains("Height", cylinder);
        Assert.DoesNotContain("Size", cylinder);
        Assert.Contains("Shape", cylinder);
        Assert.Equal(["Cylinder", "Box"], rig.Ui.Drawn.Single(w => w.Kind == "combo" && w.Label == "Shape").Items!);

        rig.Ui.NextFrame();
        rig.World.Set(e, new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(1, 2, 1) });
        rig.Draw<NavObstacle>(e);
        string[] box = Labels(rig);
        Assert.Contains("Size", box);
        Assert.DoesNotContain("Radius", box);
        Assert.DoesNotContain("Height", box);

        rig.Ui.NextFrame();
        Entity agent = rig.World.CreateEntity("Walker");
        rig.World.Set(agent, NavAgent.Default);
        rig.Draw<NavAgent>(agent);
        DrawnWidget avoidance = rig.Ui.Single("combo", "Avoidance");
        Assert.Equal(["Medium", "Low", "High", "Highest", "None"], avoidance.Items!);
        Assert.Equal("Medium", avoidance.Text);
    }

    [Fact]
    public void AnAreaSaysWhatItsNumberDoesAndHidesTheCostOfACut()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Pool");
        rig.World.Set(e, NavArea.Default);
        rig.Select(e);
        rig.Draw<NavArea>(e);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("Area 0 cuts a hole", StringComparison.Ordinal));
        Assert.DoesNotContain("Cost", Labels(rig));

        rig.Ui.NextFrame();
        rig.World.Set(e, new NavArea { Area = 3, Cost = 2, Size = new Vector3(4, 0, 4) });
        rig.Draw<NavArea>(e);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("Area 3 marks the ground", StringComparison.Ordinal));
        Assert.Contains("Cost", Labels(rig));
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("A side of 0 is 4", StringComparison.Ordinal));
    }

    [Fact]
    public void AVolumeShowsItsBakeRowsAProgressBarWhileBakingAndCancelStopsIt()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        rig.Select(volume);

        // Unsaved scene: the button is there and off, with the reason.
        rig.DrawVolume(volume, keep: true);
        Assert.True(rig.Ui.Drawn.Single(w => w.Kind == "button" && w.Label == "NavMesh/Bake").Disabled);
        Assert.Contains(rig.Ui.Tooltips, t => t.StartsWith("Save the scene first", StringComparison.Ordinal));

        rig.Save();
        rig.Ui.NextFrame();
        rig.DrawVolume(volume, keep: true);
        Assert.False(rig.Ui.Drawn.Single(w => w.Kind == "button" && w.Label == "NavMesh/Bake").Disabled);
        Assert.Contains(rig.Ui.Texts, t => t == "No mesh yet: Bake saves it as level.nav.wnav.");

        rig.Ui.NextFrame();
        rig.Ui.Pressed.Add("NavMesh/Bake");
        rig.DrawVolume(volume);
        Assert.True(rig.Baker.IsQueued(volume));

        // While it is queued or baking the bar and Cancel replace the button (a bake of a few tiles may be over already: then the row is the button again, which is not an error).
        if (rig.Baker.IsBaking(volume))
        {
            rig.DrawVolume(volume, keep: true);
            Assert.Contains(rig.Ui.Drawn, w => w.Kind == "progress");
            Assert.Contains("NavMesh/Cancel", rig.Ui.Drawn.Select(w => w.Label));
            rig.Ui.NextFrame();
            rig.Ui.Pressed.Add("NavMesh/Cancel");
            rig.DrawVolume(volume);
            Assert.StartsWith("Cancelled", rig.Baker.MessageOf(volume), StringComparison.Ordinal);
        }

        rig.Finish();
        Assert.Equal(0u, rig.Of(volume).NavMesh);
    }

    [Fact]
    public void TheVolumesSizeSaysWhatASideOfZeroMeans()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("nav");
        rig.World.Set(e, new NavMeshVolume());
        rig.Select(e);
        rig.DrawVolume(e, keep: true);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("A side of 0 is the usual 20 by 10 by 20", StringComparison.Ordinal));
    }

    [Fact]
    public void ANavigationLinkIsMadeWithAnEndToMoveAsOneStep()
    {
        using var rig = new Rig();
        Entity link = rig.Project.CreateNavigationLink(at: new Double3(1, 2, 3));
        Assert.Equal("Navigation link", rig.World.GetName(link));
        Assert.Equal(link, rig.Project.Selection);
        Entity end = rig.World.Get<NavLink>(link).Target;
        Assert.Equal("Link end", rig.World.GetName(end));
        Assert.Equal(link, rig.World.GetParent(end));
        Assert.Equal(new Double3(1, 2, 6), rig.World.ComputeWorldTransform(end).Position);
        Assert.Equal(IconId.NavLink, IconCatalog.ForEntity(rig.World, link));

        rig.Project.History.Undo();
        Assert.False(rig.World.IsAlive(link));
        Assert.False(rig.World.IsAlive(end));
        rig.Project.History.Redo();
        Assert.Equal(end, rig.World.Get<NavLink>(link).Target);
        Assert.Equal(link, rig.World.GetParent(end));

        // A copy leads to its own end.
        Entity copy = rig.Project.Duplicate(link);
        Assert.NotEqual(link, copy);
        Entity copyEnd = rig.World.Get<NavLink>(copy).Target;
        Assert.NotEqual(end, copyEnd);
        Assert.Equal(copy, rig.World.GetParent(copyEnd));
    }

    [Fact]
    public void ALinkIsDrawnWhenItOrItsEndIsSelected()
    {
        using var rig = new Rig();
        Entity link = rig.Project.CreateNavigationLink(at: new Double3(5, 0, 0));
        Entity end = rig.World.Get<NavLink>(link).Target;
        rig.World.Set(end, Transform.At(new Double3(0, 0, 8)));
        rig.World.PropagateTransforms();
        foreach (Entity selected in new[] { link, end })
        {
            var debug = new DebugDraw();
            Assert.Equal(1, NavigationGizmos.DrawShapes(debug, rig.World, selected, rig.World.ComputeWorldTransform(selected), DebugColor.Yellow));
            Assert.Contains(debug.Lines.ToArray(), l => (l.To - new Double3(5, 0, 8)).Length() < 1e-4);
            Assert.Contains(debug.Lines.ToArray(), l => (l.To - new Double3(5, 0, 0)).Length() < 1e-4);
        }

        var all = new DebugDraw();
        Assert.Equal(1, NavigationGizmos.DrawAllShapes(all, rig.World, NavigationGizmoMode.All, []));

        // With no target, the end is in the entity's own space.
        rig.World.Set(link, new Transform(new Double3(5, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), Vector3.One));
        rig.World.Set(link, new NavLink { End = new Vector3(0, 0, 4), OneWay = true });
        var turned = new DebugDraw();
        _ = NavigationGizmos.DrawShapes(turned, rig.World, link, rig.World.ComputeWorldTransform(link), DebugColor.Yellow);
        Assert.Contains(turned.Lines.ToArray(), l => (l.To - new Double3(9, 0, 0)).Length() < 1e-4);
    }

    [Fact]
    public void ALinkShowsTheRowsThatCountAndSaysWhetherPathsGoThroughIt()
    {
        using var rig = new Rig();
        _ = rig.Floor();
        Entity volume = rig.Volume();
        Entity e = rig.World.CreateEntity("Jump");
        rig.World.Set(e, Transform.At(new Double3(0, 0, 0)));
        rig.World.Set(e, NavLink.Default);
        rig.Select(e);
        rig.Draw<NavLink>(e);
        string[] walk = Labels(rig);
        Assert.Contains("End", walk);
        Assert.DoesNotContain("Jump height", walk);
        Assert.DoesNotContain("Cost", walk);
        Assert.Contains("No path goes through this link. The link does not start in a navigation volume that has a mesh.", rig.Ui.Texts);

        rig.Save();
        Assert.True(rig.Baker.StartAll() > 0);
        rig.Finish();
        Assert.NotEqual(0u, rig.Of(volume).NavMesh);
        Entity end = rig.World.CreateEntity("End");
        rig.World.Set(end, Transform.At(new Double3(3, 0, 0)));
        rig.World.Set(e, new NavLink { Target = end, Motion = NavLinkMotion.Jump, Area = 4 });
        rig.Ui.NextFrame();
        rig.Draw<NavLink>(e);
        string[] jump = Labels(rig);
        Assert.DoesNotContain("End", jump);
        Assert.Contains("Jump height", jump);
        Assert.Contains("Cost", jump);
        Assert.Contains("Connected: paths go through this link.", rig.Ui.Texts);

        // Its end is moved off the ground: it says so at once.
        rig.World.Set(end, Transform.At(new Double3(3, 30, 0)));
        rig.Ui.NextFrame();
        rig.Draw<NavLink>(e);
        Assert.Contains("No path goes through this link. There is no walkable ground near the end of the link.", rig.Ui.Texts);
    }

    [Fact]
    public void AddComponentAndCreateHaveNavigationEntries()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Thing");
        rig.Select(e);
        InspectorEditor.NavigationEntry[] entries = [.. rig.Editor.NavigationMenu([e])];
        Assert.Equal(["Navigation volume", "Navigation area", "Navigation obstacle", "Navigation link", "Navigation agent"], entries.Select(x => x.Label));
        Assert.All(entries, x => Assert.True(x.Enabled));
        Assert.True(entries[0].Add());
        Assert.True(rig.World.Has<NavMeshVolume>(e));
        Assert.False(rig.Editor.NavigationMenu([e])[0].Enabled);
        Assert.Single(rig.Project.History.Steps);
        Assert.True(InspectorEditor.IsNavigationComponent("NavMeshVolume"));
        Assert.False(InspectorEditor.IsNavigationComponent("Collider"));

        Entity volume = rig.Project.CreateNavigationVolume();
        Assert.Equal("Navigation volume", rig.World.GetName(volume));
        Assert.Equal(new Vector3(20, 10, 20), rig.World.Get<NavMeshVolume>(volume).Size);
        Entity area = rig.Project.CreateNavigationArea();
        Assert.Equal(0, rig.World.Get<NavArea>(area).Area);
        Entity obstacle = rig.Project.CreateNavigationObstacle();
        Assert.Equal(NavObstacle.DefaultRadius, rig.World.Get<NavObstacle>(obstacle).Radius);
        Assert.Equal(obstacle, rig.Project.Selection);
        rig.Project.History.Undo();
        Assert.False(rig.World.IsAlive(obstacle));
    }
}
