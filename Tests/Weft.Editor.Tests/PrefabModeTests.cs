using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Graphics;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Graphics.Tests;
using Weft.Rendering;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Prefab mode, nested stage stacks, single-root invariants, override inspection/revert/apply, create/unpack commands, and browser/move/play guards.</summary>
[Collection("editor")]
public sealed unsafe class PrefabModeTests
{
    private const string LampPath = "res://prefabs/lamp.wprf";
    private const string CornerPath = "res://prefabs/corner.wprf";
    private const string LampUid = "uid://3c5v7b9n1m2kx";
    private const string CornerUid = "uid://2b4n6m8k0j1hq";

    private const string LampText = $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Prefab version="1" uid="{LampUid}" nextId="4">
          <Entity id="1" name="Lamp">
            <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Entity id="2" name="Bulb">
              <Transform Position="0 1.8 0" Rotation="0 0 0 1" Scale="1 1 1"/>
              <Light Color="1 0.9 0.7" Intensity="80" Range="12" InnerCone="0" OuterCone="0" Kind="0"/>
            </Entity>
            <Entity id="3" name="Base"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          </Entity>
        </Prefab>
        """;

    private const string CornerText = $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Prefab version="1" uid="{CornerUid}" nextId="4">
          <Entity id="1" name="Corner">
            <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Entity id="2" name="Lamp" prefab="{LampPath}|{LampUid}">
              <Transform Position="2 0 0"/>
              <Override entity="2"><Light Intensity="120"/></Override>
            </Entity>
            <Entity id="3" name="Bench"><Transform Position="0 0 3" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          </Entity>
        </Prefab>
        """;

    private static void SeedPrefabs(ProjectRig rig)
    {
        rig.Write("game/prefabs/lamp.wprf", LampText);
        rig.Write("game/prefabs/corner.wprf", CornerText);
        rig.Project.NotifyAssetsChanged();
    }

    private static Entity Child(World world, Entity parent, string name) =>
        world.Children(parent).Single(c => world.GetName(c) == name);

    [Fact]
    public void OpeningAndSavingAPrefabStageUpdatesTheSceneAndKeepsSeparateHistory()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryInstantiatePrefab(LampPath, default, new Double3(5, 0, 0), out Entity sceneLamp, out string? err), err);
        Entity sceneBulb = Child(project.SceneWorld, sceneLamp, "Bulb");
        Assert.Equal(80f, project.SceneWorld.Get<Light>(sceneBulb).Intensity);
        Assert.True(project.SceneDirty);

        Assert.True(project.TryOpenPrefab(LampPath, out err), err);
        Assert.True(project.InPrefabMode);
        Assert.Single(project.PrefabStages);
        Assert.NotSame(project.SceneWorld, project.World);
        Assert.False(project.StageDirty);
        Assert.True(project.Dirty); // scene is still dirty

        Entity stageRoot = project.ActiveStage!.Stage.Root;
        Assert.Equal(stageRoot, project.Selection);
        Entity stageBulb = Child(project.World, stageRoot, "Bulb");
        project.Selection = stageBulb;

        var inspector = new InspectorEditor(project);
        Entity lightId = project.World.Component<Light>();
        ComponentInfo lightInfo = project.World.GetComponentInfo(lightId)!;
        FieldDef intensityField = lightInfo.FindField(nameof(Light.Intensity))!;
        float updated = 150f;
        Assert.True(inspector.WriteField([stageBulb], lightId, lightInfo, intensityField, new ReadOnlySpan<byte>(&updated, sizeof(float))));
        inspector.Seal();

        Assert.True(project.StageDirty);
        Assert.Equal(150f, project.World.Get<Light>(stageBulb).Intensity);
        Assert.Equal(80f, project.SceneWorld.Get<Light>(sceneBulb).Intensity);

        // Undo/redo operates on the stage's own history, leaving the scene history untouched.
        Assert.True(project.History.CanUndo);
        project.History.Undo();
        Assert.False(project.StageDirty);
        Assert.Equal(80f, project.World.Get<Light>(stageBulb).Intensity);
        project.History.Redo();
        Assert.True(project.StageDirty);

        Assert.True(project.TrySaveActiveStage(out err), err);
        Assert.False(project.StageDirty);
        Assert.Equal(150f, project.SceneWorld.Get<Light>(sceneBulb).Intensity);

        project.ExitPrefabMode();
        Assert.False(project.InPrefabMode);
        Assert.Same(project.SceneWorld, project.World);
        Assert.Equal(sceneLamp, project.Selection);
    }

    [Fact]
    public void NestedPrefabStagesPushAndPopAndPropagateSavesToOuterStages()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryOpenPrefab(CornerPath, out string? err), err);
        Assert.True(project.TryOpenPrefab(LampPath, out err), err);
        Assert.Equal(2, project.PrefabStages.Count);
        Assert.Equal(LampPath, project.ActiveStage!.Path);

        // Saving the inner prefab refreshes the outer open stage immediately.
        Entity lampRoot = project.ActiveStage.Stage.Root;
        Entity child = project.CreateEmpty(lampRoot);
        Assert.True(project.Rename(child, "Shade"));
        Assert.True(project.TrySaveActiveStage(out err), err);

        // Clicking an already-open outer prefab pops back to it when the inner stage is clean.
        Assert.True(project.TryOpenPrefab(CornerPath, out err), err);
        Assert.Single(project.PrefabStages);
        Entity cornerLamp = Child(project.World, project.ActiveStage!.Stage.Root, "Lamp");
        Assert.Contains(project.World.Children(cornerLamp), c => project.World.GetName(c) == "Shade");

        // Re-opening inner stage and dirtying it blocks popping back via TryOpenPrefab until saved/closed.
        Assert.True(project.TryOpenPrefab(LampPath, out err), err);
        project.CreateEmpty();
        Assert.True(project.StageDirty);
        Assert.False(project.TryOpenPrefab(CornerPath, out err));
        Assert.Contains("inner prefab", err!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrefabModeEnforcesSingleRootInvariants()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryOpenPrefab(LampPath, out string? err), err);
        Entity stageRoot = project.ActiveStage!.Stage.Root;

        // Creating an entity with no parent puts it under the prefab root.
        Entity added = project.CreateEmpty();
        Assert.Equal(stageRoot, project.World.GetParent(added));

        // The stage root itself cannot be deleted, duplicated, or reparented to top level.
        project.Delete([stageRoot]);
        Assert.True(project.World.IsAlive(stageRoot));

        Assert.Empty(project.Duplicate([stageRoot]));
        Assert.False(project.Reparent(added, default));
        Assert.False(project.Reparent(stageRoot, added));
        Assert.Single(project.World.Roots());
    }

    [Fact]
    public void PlayClosesCleanStagesAndRefusesDirtyStages()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryOpenPrefab(LampPath, out string? err), err);
        project.CreateEmpty();
        Assert.True(project.HasUnsavedPrefabs);

        Assert.False(project.Play());
        Assert.Contains("prefab", project.PlayError!, StringComparison.OrdinalIgnoreCase);
        Assert.True(project.InPrefabMode);

        // Save the stage, then Play closes prefab mode cleanly and returns to the scene after Stop.
        Assert.True(project.TrySaveActiveStage(out err), err);
        Assert.True(project.Play());
        Assert.False(project.InPrefabMode);
        Assert.True(project.IsPlaying);
        project.Stop();
        Assert.False(project.IsPlaying);
        Assert.False(project.InPrefabMode);
    }

    [Fact]
    public void DoubleClickingAPrefabOpensPrefabModeAndOpenPrefabsCannotBeDeletedOrMoved()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.Browser.Navigate("res://prefabs"));
        Assert.Equal(OpenOutcome.OpenedPrefab, project.Browser.Open(LampPath));
        Assert.True(project.InPrefabMode);

        DeletePlan deletePlan = project.Browser.PlanDelete([LampPath]);
        Assert.False(deletePlan.CanDelete);
        Assert.Contains(deletePlan.Refused, r => r.Reason.Contains("prefab mode", StringComparison.OrdinalIgnoreCase));

        var moveDialog = new MoveDialogModel(project, [(LampPath, "res://prefabs/lamp2.wprf")]);
        Assert.False(moveDialog.CanApply);
        Assert.Contains("prefab mode", moveDialog.Blocker!, StringComparison.OrdinalIgnoreCase);

        project.ExitPrefabMode();
        Assert.True(project.Browser.PlanDelete([LampPath]).CanDelete);
    }

    [Fact]
    public void CopyAndPasteWorksForPrefabInstances()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryInstantiatePrefab(LampPath, default, new Double3(1, 0, 0), out Entity lamp, out string? err), err);
        project.Selected.Set(lamp);
        var clipboard = new MemoryClipboard();
        Assert.Equal(1, project.Copy(clipboard));

        IReadOnlyList<Entity> pasted = project.Paste(clipboard);
        Assert.Single(pasted);
        Assert.True(project.World.IsPrefabInstance(pasted[0]));
        Assert.Equal(2, project.World.Roots().Count);
    }

    [Fact]
    public void InspectorHidesInternalPrefabComponentsAndInspectsOverrides()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryInstantiatePrefab(CornerPath, default, null, out Entity corner, out string? err), err);
        Entity nestedLamp = Child(project.World, corner, "Lamp");
        Entity nestedBulb = Child(project.World, nestedLamp, "Bulb");

        var editor = new InspectorEditor(project);
        Assert.DoesNotContain(editor.SharedComponents(corner, [corner]), c => c.Info.Name is nameof(PrefabInstance) or nameof(PrefabMember));
        Assert.DoesNotContain(editor.AddCandidates([corner], "Prefab"), c => c.Name is nameof(PrefabInstance) or nameof(PrefabMember));

        // Override intensity on the nested bulb in the scene.
        Entity lightId = project.World.Component<Light>();
        ComponentInfo lightInfo = project.World.GetComponentInfo(lightId)!;
        FieldDef intensityField = lightInfo.FindField(nameof(Light.Intensity))!;
        float newIntensity = 240f;
        Assert.True(editor.WriteField([nestedBulb], lightId, lightInfo, intensityField, new ReadOnlySpan<byte>(&newIntensity, sizeof(float))));
        editor.Seal();

        var model = new PrefabInspectorModel(project);
        PrefabEntityInfo? info = model.Inspect(nestedBulb);
        Assert.NotNull(info);
        Assert.True(info.IsNested);
        Assert.False(info.IsInstanceRoot);
        Assert.Equal(nestedLamp, info.InstanceRoot);
        Assert.Equal(corner, info.OutermostRoot);
        Assert.True(info.IsFieldOverridden(nameof(Light), nameof(Light.Intensity)));
        Assert.True(info.IsComponentOverridden(nameof(Light)));

        // Revert the override through the model (undoable!).
        PrefabOverride fieldOverride = info.FieldOverride(nameof(Light), nameof(Light.Intensity))!;
        Assert.True(model.TryRevert(info, [fieldOverride], out err), err);
        Assert.Equal(120f, project.World.Get<Light>(nestedBulb).Intensity);
        project.History.Undo();
        Assert.Equal(240f, project.World.Get<Light>(nestedBulb).Intensity);

        // Apply the override to the source prefab (lamp.wprf) and verify.
        info = model.Inspect(nestedBulb)!;
        fieldOverride = info.FieldOverride(nameof(Light), nameof(Light.Intensity))!;
        Assert.True(model.TryApply(info, [fieldOverride], PrefabApplyTarget.SourcePrefab, out err), err);
        Assert.Contains("Intensity=\"240\"", File.ReadAllText(Path.Combine(rig.Root, "game/prefabs/lamp.wprf")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingAnEntityFieldThatNamedSomethingGoneSurvivesASave(bool wholeComponent)
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;
        World world = project.World;

        // The door names an entity the lamp does not have (any more).
        world.LoadScene($"""
            <Scene version="2">
              <Components><Component name="Door"><Field name="Opener" kind="Entity"/><Field name="Width" kind="Float32"/></Component></Components>
              <Entity id="1" name="Door"><Door Opener="2/9" Width="1"/></Entity>
              <Entity id="2" name="Lamp" prefab="{LampPath}"/>
            </Scene>
            """);
        Entity door = world.Lookup("Door");
        Entity lamp = world.Lookup("Lamp");
        ComponentInfo info = world.Components.Single(c => c.Name == "Door");
        Entity component = world.ComponentId(info);
        FieldDef opener = info.FindField("Opener")!;
        Assert.Contains("Opener=\"2/9\"", world.SaveScene(), StringComparison.Ordinal);
        var editor = new InspectorEditor(project);

        bool Point(Entity at)
        {
            ulong id = at.Id;
            var bytes = new ReadOnlySpan<byte>(&id, sizeof(ulong));
            bool done = wholeComponent ? editor.WriteRegions([door], component, info, [(opener.Offset, bytes.ToArray())]) : editor.WriteField([door], component, info, opener, bytes);
            editor.Seal();
            return done;
        }

        Assert.True(Point(lamp));
        Assert.True(Point(default));
        Assert.DoesNotContain("Opener=\"2", world.SaveScene(), StringComparison.Ordinal);

        project.History.Undo();
        project.History.Undo();
        Assert.Contains("Opener=\"2/9\"", world.SaveScene(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResettingAReferenceToSomethingGoneSurvivesASave(bool wholeComponent)
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;
        World world = project.World;
        world.LoadScene($"""
            <Scene version="2">
              <Components><Component name="Door"><Field name="Opener" kind="Entity"/><Field name="Width" kind="Float32"/></Component></Components>
              <Entity id="1" name="Door"><Door Opener="2/9" Width="1"/><ModelRenderer Model="res://gone.glb"/></Entity>
              <Entity id="2" name="Lamp" prefab="{LampPath}"/>
            </Scene>
            """);
        Entity door = world.Lookup("Door");
        ComponentInfo doorInfo = world.Components.Single(c => c.Name == "Door");
        ComponentInfo modelInfo = TypeRegistry.GetComponent<ModelRenderer>();
        string before = world.SaveScene();
        Assert.Contains("Opener=\"2/9\"", before, StringComparison.Ordinal);
        Assert.Contains("gone.glb", before, StringComparison.Ordinal);
        var editor = new InspectorEditor(project);

        foreach ((ComponentInfo info, string field) in new[] { (doorInfo, "Opener"), (modelInfo, "Model") })
        {
            Entity component = world.ComponentId(info);
            Assert.True(wholeComponent ? editor.ResetComponent([door], component, info) : editor.ResetField([door], component, info, info.FindField(field)!));
        }

        string after = world.SaveScene();
        Assert.DoesNotContain("Opener=\"2", after, StringComparison.Ordinal);
        Assert.DoesNotContain("gone.glb", after, StringComparison.Ordinal);

        project.History.Undo();
        project.History.Undo();
        Assert.Equal(before, world.SaveScene());
    }

    [Fact]
    public void ThePanelDoesNotWorkOutALargeInstanceEveryFrame()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/prefabs/big.wprf", $"<Prefab version=\"1\" nextId=\"2005\"><Entity id=\"1\" name=\"Big\">{string.Concat(Enumerable.Range(2, 2000).Select(i => $"<Entity id=\"{i}\" name=\"p{i}\"><Transform Position=\"{i} 0 0\"/></Entity>"))}</Entity></Prefab>");
        Entity root = project.World.Instantiate("res://prefabs/big.wprf");
        Entity part = project.World.Children(root)[0];
        var model = new PrefabInspectorModel(project);

        Assert.Equal(root, model.Watch(root)!.Entity);
        PrefabEntityInfo first = model.Watch(part)!; // another entity: at once
        Assert.Equal(part, first.Entity);
        Assert.False(first.IsNameOverridden);
        Assert.Same(first, model.Watch(part)); // the next frame

        // A change is seen, though not in the same frame.
        Assert.True(project.Rename(part, "Renamed"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PrefabEntityInfo seen = first;
        while (!seen.IsNameOverridden && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            System.Threading.Thread.Sleep(5);
            seen = model.Watch(part)!;
        }

        Assert.True(seen.IsNameOverridden);

        // What the model itself did is seen at once.
        Assert.True(model.TryRevert(seen, [seen.EntityOverrides.Single(static o => o.Kind == PrefabOverrideKind.Name)], out string? error), error);
        Assert.False(model.Watch(part)!.IsNameOverridden);
    }

    [Fact]
    public void CreatePrefabAndUnpackPrefabAreUndoable()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;

        Entity group = project.CreateEmpty();
        Assert.True(project.Rename(group, "Crate"));
        Entity part = project.CreateEmpty(group);
        Assert.True(project.Rename(part, "Lid"));

        Assert.True(project.TryCreatePrefab(group, "res://prefabs/crate", out string? err), err);
        Assert.True(project.World.IsPrefabInstance(group));
        Assert.True(File.Exists(Path.Combine(rig.Root, "game/prefabs/crate.wprf")));

        Assert.True(project.TryUnpackPrefab(group, completely: false, out PrefabLinkReport? report, out err), err);
        Assert.NotNull(report);
        Assert.False(project.World.IsPrefabInstance(group));

        project.History.Undo();
        Assert.True(project.World.IsPrefabInstance(group));
    }

    [Fact]
    public void InspectorFocusFollowsSelectionAcrossStageSwitches()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;
        var focus = new InspectorFocus(project);
        try
        {
            Assert.True(project.Browser.Navigate("res://prefabs"));
            project.Browser.Click(LampPath, ctrl: false, shift: false);
            Assert.Equal(InspectorTarget.Asset, focus.Target);

            // Opening prefab mode switches focus back to the stage root entity and follows the stage's selection.
            Assert.True(project.TryOpenPrefab(LampPath, out string? err), err);
            Assert.Equal(InspectorTarget.Entity, focus.Target);

            project.Browser.Click(CornerPath, ctrl: false, shift: false);
            Assert.Equal(InspectorTarget.Asset, focus.Target);

            Entity stageBulb = Child(project.World, project.ActiveStage!.Stage.Root, "Bulb");
            project.Selected.Set(stageBulb);
            Assert.Equal(InspectorTarget.Entity, focus.Target);
        }
        finally
        {
            focus.Detach();
        }
    }

    [Fact]
    public void ViewportRendersAPrefabStageAndReturnsToTheSceneWithoutValidationErrors()
    {
        if (!GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft editor tests" }, out GraphicsDevice? device, out string? error))
        {
            if (Environment.GetEnvironmentVariable("WEFT_REQUIRE_VULKAN") == "1")
            {
                Assert.Fail($"A GPU is required here: {error}");
            }

            Assert.Skip(error ?? "no GPU");
        }

        using (device)
        {
            device!.TakeValidationErrors();
            using var rig = new ProjectRig();
            SeedPrefabs(rig);
            EditorProject project = rig.Project;
            project.CreatePointLight(default, new Double3(0, 3, 0));
            project.World.Progress(0f);

            ShaderLibrary shaders = ShaderLibrary.Standard(GpuFixture.ShaderCacheFolder);
            using FrameLoop loop = device.CreateFrameLoop();
            var viewport = new ViewportRenderer(device, shaders, project.Session, loop.FramesInFlight, playing: false, () => false, () => false);
            try
            {
                var camera = new EditorCamera();

                // Frame 1: scene world
                Frame frame = loop.BeginFrame()!;
                _ = viewport.Acquire(frame, 256, 256);
                viewport.Render(frame, project.World, camera, playing: false, preferGameCamera: false, density: 1f);
                loop.EndFrame(frame);

                // Frame 2: prefab stage world
                Assert.True(project.TryOpenPrefab(LampPath, out string? err), err);
                project.World.Progress(0f);
                frame = loop.BeginFrame()!;
                _ = viewport.Acquire(frame, 256, 256);
                viewport.Render(frame, project.World, camera, playing: false, preferGameCamera: false, density: 1f);
                loop.EndFrame(frame);

                // Frame 3: back to scene world
                project.ExitPrefabMode();
                project.World.Progress(0f);
                frame = loop.BeginFrame()!;
                _ = viewport.Acquire(frame, 256, 256);
                viewport.Render(frame, project.World, camera, playing: false, preferGameCamera: false, density: 1f);
                loop.EndFrame(frame);

                loop.WaitIdle();
            }
            finally
            {
                viewport.Dispose();
            }

            Assert.Empty(device.TakeValidationErrors());
        }
    }

    /// <summary>A prefab has no sun of its own. Its stage has one, as bright as a scene's: a few lux are a night to the auto-exposure, and its models were black.</summary>
    [Fact]
    public void AModelInAPrefabWithoutALightIsSeenInDaylight()
    {
        if (!GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft editor tests" }, out GraphicsDevice? device, out string? error))
        {
            if (Environment.GetEnvironmentVariable("WEFT_REQUIRE_VULKAN") == "1")
            {
                Assert.Fail($"A GPU is required here: {error}");
            }

            Assert.Skip(error ?? "no GPU");
        }

        using (device)
        {
            using var rig = new ProjectRig();
            string model = rig.Write("game/models/box.glb", "");
            File.WriteAllBytes(model, TestAssets.Glb());
            rig.Write("game/prefabs/box.wprf", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <Prefab version="1" uid="{LampUid}" nextId="2">
                  <Entity id="1" name="Box"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><ModelRenderer Model="res://models/box.glb"/></Entity>
                </Prefab>
                """);
            EditorProject project = rig.Project;
            project.NotifyAssetsChanged();
            Assert.True(project.TryOpenPrefab("res://prefabs/box.wprf", out string? err), err);
            project.World.Progress(0f);

            ShaderLibrary shaders = ShaderLibrary.Standard(GpuFixture.ShaderCacheFolder);
            using FrameLoop loop = device!.CreateFrameLoop();
            var viewport = new ViewportRenderer(device, shaders, project.Session, loop.FramesInFlight, playing: false, () => false, () => false);
            try
            {
                // The triangle fills the middle of the view; from the scene's exposure to the stage's takes no time to wait for.
                var camera = new EditorCamera { Target = new Double3(0.3, 0.3, 0), Distance = 0.6f, Yaw = 0f, Pitch = 0f };
                Assert.NotNull(project.Session.Models.FindBlocking(project.World.Get<ModelRenderer>(project.ActiveStage!.Stage.Root).Model));
                byte[] pixels = [];
                for (int i = 0; i < 4; i++)
                {
                    Frame frame = loop.BeginFrame()!;
                    _ = viewport.Acquire(frame, 64, 64);
                    viewport.Render(frame, project.World, camera, playing: false, preferGameCamera: false, density: 1f);
                    loop.EndFrame(frame);
                    loop.WaitIdle();
                    pixels = device.ReadImage(viewport.ImageOf(frame), ImageState.ShaderRead);
                }

                int middle = ((32 * 64) + 32) * 4;
                int light = pixels[middle] + pixels[middle + 1] + pixels[middle + 2];
                Assert.InRange(light, 180, 740);   // neither black nor burnt out
            }
            finally
            {
                viewport.Dispose();
            }
        }
    }

    [Fact]
    public void OpeningAPrefabFramesItAndClosingItBringsBackTheViewOfTheScene()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        using var host = new Weft.DevTools.ImGuiHost();
        var context = new EditorContext(rig.Project, new EditorCamera(), new EditorLog(), host);
        context.Camera.View = new CameraView(new Double3(5000, 40, -3000), 90f, 1f, -0.2f, Orthographic: true);
        CameraView scene = context.Camera.View;
        context.FollowStage();
        Assert.Equal(scene, context.Camera.View);

        Assert.True(rig.Project.TryOpenPrefab(CornerPath, out string? error), error);
        context.FollowStage();
        Assert.InRange((context.Camera.Target - new Double3(1, 0.9, 1.5)).Length(), 0, 1);     // the middle of the lamp at 2 0 0 and the bench at 0 0 3
        Assert.Equal(scene.Yaw, context.Camera.Yaw);
        context.Camera.Distance = 3f;                                                               // the view is one's own from then on
        context.FollowStage();
        Assert.Equal(3f, context.Camera.Distance);
        CameraView corner = context.Camera.View;

        Assert.True(rig.Project.TryOpenPrefab(LampPath, out error), error);                         // a prefab in the prefab
        context.FollowStage();
        Assert.InRange((context.Camera.Target - new Double3(0, 0.9, 0)).Length(), 0, 0.01);
        rig.Project.ClosePrefabStage();
        context.FollowStage();
        Assert.Equal(corner, context.Camera.View);
        rig.Project.ExitPrefabMode();
        context.FollowStage();
        Assert.Equal(scene, context.Camera.View);
    }

    [Fact]
    public void CopyAndPastePreservesPrefabInstanceAndOverrides()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;
        World world = rig.World;

        Assert.True(project.TryInstantiatePrefab(LampPath, default, new Double3(1, 2, 3), out Entity lamp, out string? error), error);
        Assert.True(project.Rename(lamp, "CornerLamp"));
        Entity bulb = Assert.Single(world.Children(lamp), e => world.GetName(e) == "Bulb");
        Assert.True(project.Rename(bulb, "BrightBulb"));

        var model = new PrefabInspectorModel(project);
        PrefabEntityInfo? lampInfo = model.Inspect(lamp);
        Assert.NotNull(lampInfo);
        Assert.True(lampInfo.IsFieldOverridden(nameof(Transform), nameof(Transform.Position)));
        PrefabEntityInfo? bulbInfo = model.Inspect(bulb);
        Assert.NotNull(bulbInfo);
        Assert.True(bulbInfo.IsNameOverridden);

        var clipboard = new MemoryClipboard();
        project.Selected.Set([lamp]);
        Assert.Equal(1, project.Copy(clipboard));

        IReadOnlyList<Entity> pasted = project.Paste(clipboard, default(Entity));
        Entity copy = Assert.Single(pasted);
        Assert.NotEqual(lamp, copy);
        Assert.Equal("CornerLamp 2", world.GetName(copy));
        Assert.True(world.Has<PrefabInstance>(copy));
        Assert.Equal(world.Get<PrefabInstance>(lamp).Prefab, world.Get<PrefabInstance>(copy).Prefab);
        Assert.Equal(new Double3(1, 2, 3), world.Get<Transform>(copy).Position);
        PrefabEntityInfo? copyInfo = model.Inspect(copy);
        Assert.NotNull(copyInfo);
        Assert.True(copyInfo.IsFieldOverridden(nameof(Transform), nameof(Transform.Position)));
        Entity pastedBulb = Assert.Single(world.Children(copy), c => world.GetName(c) == "BrightBulb");
        PrefabEntityInfo? pastedBulbInfo = model.Inspect(pastedBulb);
        Assert.NotNull(pastedBulbInfo);
        Assert.True(pastedBulbInfo.IsNameOverridden);
    }

    [Fact]
    public void ApplyInPrefabModePropagatesUpdatesToSceneWorld()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryInstantiatePrefab(CornerPath, default, null, out Entity sceneCorner, out string? err), err);
        Entity sceneBulb = Child(project.SceneWorld, Child(project.SceneWorld, sceneCorner, "Lamp"), "Bulb");
        Assert.Equal(12f, project.SceneWorld.Get<Light>(sceneBulb).Range);

        Assert.True(project.TryOpenPrefab(CornerPath, out err), err);
        Entity stageRoot = project.ActiveStage!.Stage.Root;
        Entity nestedLamp = Child(project.World, stageRoot, "Lamp");
        Entity nestedBulb = Child(project.World, nestedLamp, "Bulb");

        var editor = new InspectorEditor(project);
        Entity lightId = project.World.Component<Light>();
        ComponentInfo lightInfo = project.World.GetComponentInfo(lightId)!;
        FieldDef rangeField = lightInfo.FindField(nameof(Light.Range))!;
        float newRange = 30f;
        Assert.True(editor.WriteField([nestedBulb], lightId, lightInfo, rangeField, new ReadOnlySpan<byte>(&newRange, sizeof(float))));
        editor.Seal();

        var model = new PrefabInspectorModel(project);
        PrefabEntityInfo info = model.Inspect(nestedBulb)!;
        PrefabOverride fieldOverride = info.FieldOverride(nameof(Light), nameof(Light.Range))!;
        Assert.True(model.TryApply(info, [fieldOverride], PrefabApplyTarget.SourcePrefab, out err), err);
        Assert.False(project.SceneWorld.HasPendingPrefabUpdates);

        project.ExitPrefabMode();
        Assert.Equal(30f, project.SceneWorld.Get<Light>(sceneBulb).Range);

        // Subsequent apply from SceneWorld must not fail with stale pending updates.
        Entity sceneLightId = project.World.Component<Light>();
        ComponentInfo sceneLightInfo = project.World.GetComponentInfo(sceneLightId)!;
        FieldDef sceneRangeField = sceneLightInfo.FindField(nameof(Light.Range))!;
        float followUpRange = 35f;
        Assert.True(editor.WriteField([sceneBulb], sceneLightId, sceneLightInfo, sceneRangeField, new ReadOnlySpan<byte>(&followUpRange, sizeof(float))));
        editor.Seal();
        PrefabEntityInfo sceneInfo = model.Inspect(sceneBulb)!;
        PrefabOverride sceneOverride = sceneInfo.FieldOverride(nameof(Light), nameof(Light.Range))!;
        Assert.True(model.TryApply(sceneInfo, [sceneOverride], PrefabApplyTarget.SourcePrefab, out err), err);
        Assert.Equal(35f, project.SceneWorld.Get<Light>(sceneBulb).Range);
    }

    [Fact]
    public void TryCreatePrefabRejectsBlankPathAndStageRoot()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Entity plain = project.CreateEmpty();
        Assert.False(project.TryCreatePrefab(plain, "", out string? err));
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.False(project.TryCreatePrefab(plain, "   ", out err));
        Assert.False(string.IsNullOrWhiteSpace(err));

        Assert.True(project.TryOpenPrefab(LampPath, out err), err);
        Entity stageRoot = project.ActiveStage!.Stage.Root;
        Assert.False(project.TryCreatePrefab(stageRoot, "res://prefabs/bad.wprf", out err));
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.False(File.Exists(Path.Combine(rig.Root, "game/prefabs/bad.wprf")));
    }

    [Fact]
    public void NestedInstanceMetadataReportsHasNestedInstancesAndSplitWritability()
    {
        using var rig = new ProjectRig();
        SeedPrefabs(rig);
        EditorProject project = rig.Project;

        Assert.True(project.TryInstantiatePrefab(CornerPath, default, null, out Entity corner, out string? err), err);
        Entity nestedLamp = Child(project.World, corner, "Lamp");
        Entity nestedBulb = Child(project.World, nestedLamp, "Bulb");

        var model = new PrefabInspectorModel(project);
        PrefabEntityInfo cornerInfo = model.Inspect(corner)!;
        Assert.True(cornerInfo.HasNestedInstances);
        Assert.False(cornerInfo.IsNested);
        Assert.True(cornerInfo.CanApplyToInstance);
        Assert.True(cornerInfo.CanApplyToSource);

        string lampDiskPath = Path.Combine(rig.Root, "game/prefabs/lamp.wprf");
        FileAttributes original = File.GetAttributes(lampDiskPath);
        try
        {
            File.SetAttributes(lampDiskPath, original | FileAttributes.ReadOnly);
            PrefabEntityInfo nestedInfo = model.Inspect(nestedBulb)!;
            Assert.True(nestedInfo.IsNested);
            Assert.False(nestedInfo.HasNestedInstances);
            Assert.False(nestedInfo.CanApplyToSource);
            Assert.True(nestedInfo.CanApplyToInstance);
            Assert.True(nestedInfo.CanApply);
        }
        finally
        {
            File.SetAttributes(lampDiskPath, original);
        }
    }
}
