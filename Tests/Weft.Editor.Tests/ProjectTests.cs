using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content.Assets;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Panels;
using Weft.Host.Editing;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering;
using Weft.UI;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Editor.Tests;

/// <summary>A temporary game folder with one package, and the editor project open on it.</summary>
internal sealed class ProjectRig : IDisposable
{
    public ProjectRig(string? script = null, string? schema = null, string? content = null)
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Root = Path.Combine(Path.GetTempPath(), "weft-editor-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');
        if (schema is not null)
        {
            Write("game/packages/scene/schemas/types.xsd", schema);   // the types of data records the package declares
        }

        if (content is not null)
        {
            Write("game/packages/scene/data/units.xml", content);   // a definition file of the package, which names assets
        }

        Write("game/packages/scene/mod.wmod", "<Mod id=\"scene\" version=\"1.0.0\"><Script path=\"main.luau\"/>" + (schema is null ? "" : "<Schema path=\"schemas\"/>") + (content is null ? "" : "<Content path=\"data\"/>") + "</Mod>");
        Write("game/packages/scene/main.luau", script ?? "print('scene ran')");
        Project = new EditorProject(Path.Combine(Root, "game"), Path.Combine(Root, "user"));
    }

    public string Root { get; }

    public EditorProject Project { get; }

    public World World => Project.World;

    public string Write(string name, string text)
    {
        string path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose()
    {
        Project.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary folder is not a failure.
        }
    }
}

/// <summary>The editor's project: edits through the history, scene files, and Play and Stop. One session at a time, so these run one at a time.</summary>
[Collection("editor")]
public sealed class ProjectTests
{
    [Fact]
    public void CreatingEntitiesNamesThemUniquelySelectsThemAndCanBeUndone()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;

        Entity a = project.CreateEmpty();
        Entity b = project.CreateEmpty();
        Entity light = project.CreatePointLight(a, new Double3(0, 3, 0));
        Entity spot = project.CreateSpotLight();
        Entity sun = project.CreateSun();
        Entity sky = project.CreateSky();
        Entity fog = project.CreateFog();
        Entity camera = project.CreateCamera();

        Assert.Equal("Empty", rig.World.GetName(a));
        Assert.Equal("Empty 2", rig.World.GetName(b));
        Assert.Equal("Point Light", rig.World.GetName(light));
        Assert.Equal(a, rig.World.GetParent(light));
        Assert.Equal(camera, project.Selection);                       // the last one made is selected
        Assert.Equal(80f, rig.World.Get<Light>(light).Intensity);
        Transform down = rig.World.Get<Transform>(spot);
        Assert.Equal(new Double3(0, 3, 0), down.Position);
        Assert.True(Vector3.Distance(-Vector3.UnitY, Vector3.Transform(-Vector3.UnitZ, down.Rotation)) < 1e-5f);
        Assert.InRange(rig.World.Get<Light>(sun).Intensity, 50_000f, 200_000f);   // lux: the exposure is a day's, and one of a few lux is black in it
        Assert.Equal((byte)SkySource.Atmosphere, rig.World.Get<SkyEnvironment>(sky).Source);
        Assert.Equal(Fog.Default, rig.World.Get<Fog>(fog));
        Assert.True(rig.World.Has<MainCamera>(camera));
        Assert.True(project.Dirty);

        project.History.Undo();                                        // the camera goes
        Assert.False(rig.World.IsAlive(camera));
        Assert.Null(project.Selection);                                // and so does the selection of something that is not there
        project.History.Redo();
        Assert.True(rig.World.IsAlive(camera));                        // the same id: the selection is valid again
        Assert.Equal(camera, project.Selection);
    }

    [Fact]
    public void RenamingReparentingDuplicatingAndDeletingGoThroughTheHistoryAndKeepNamesUnique()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        Entity b = project.CreateEmpty();
        Entity child = project.CreateEmpty(a);

        Assert.False(project.Rename(b, "Empty"));                      // a root already has that name
        Assert.False(project.Rename(b, ""));
        Assert.True(project.Rename(b, "Boss"));
        Assert.Equal("Boss", rig.World.GetName(b));

        Assert.False(project.Reparent(a, child));                      // under its own child
        Assert.True(project.Reparent(child, b));
        Assert.Equal(b, rig.World.GetParent(child));
        project.History.Undo();
        Assert.Equal(a, rig.World.GetParent(child));

        Entity copy = project.Duplicate(a);
        Assert.Equal("Empty (copy)", rig.World.GetName(copy));
        Assert.Single(rig.World.Children(copy));
        Assert.Equal(copy, project.Selection);

        project.Delete(a);
        Assert.False(rig.World.IsAlive(a));
        Assert.False(rig.World.IsAlive(child));
        project.History.Undo();
        Assert.True(rig.World.IsAlive(child));
        Assert.Equal(a, rig.World.GetParent(child));
    }

    [Fact]
    public void AProjectStartsOnItsLastSceneThenItsEntrySceneThenAnEmptySceneThatSaysSo()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        const string Scene = "<?xml version=\"1.0\"?><Scene version=\"1\"><Entity id=\"1\" name=\"Thing\"/></Scene>";

        // No manifest, no scenes: nothing to open, and the viewport says what to do.
        Assert.Null(project.EntryScenePath());
        Assert.Null(project.StartScenePath(null));
        Assert.Null(project.StartScenePath("res://scenes/gone.wscn"));
        Assert.NotNull(ViewportPanel.EmptyHint(project));

        // A manifest that names a scene that is not there is the same.
        rig.Write("game/game.wgam", "<Game name=\"T\" organization=\"o\" version=\"1.0.0\" executable=\"T\" identifier=\"o.t\"><EntryScene path=\"scenes/main.wscn\"/></Game>");
        Assert.Null(project.EntryScenePath());

        rig.Write("game/scenes/main.wscn", Scene);
        rig.Write("game/scenes/other.wscn", Scene);
        Assert.Equal("res://scenes/main.wscn", project.EntryScenePath());
        Assert.Equal("res://scenes/main.wscn", project.StartScenePath(null));                              // none remembered: the entry scene
        Assert.Equal("res://scenes/main.wscn", project.StartScenePath("res://scenes/gone.wscn"));          // the remembered one is gone: the entry scene
        Assert.Equal("res://scenes/other.wscn", project.StartScenePath("res://scenes/other.wscn"));        // the remembered one wins

        project.OpenScene(project.StartScenePath(null)!);
        Assert.Equal("res://scenes/main.wscn", project.ScenePath);
        Assert.Null(ViewportPanel.EmptyHint(project));

        // A new scene with nothing in it is empty again; with something in it there is nothing to say.
        project.NewScene();
        Assert.NotNull(ViewportPanel.EmptyHint(project));
        project.CreateEmpty();
        Assert.Null(ViewportPanel.EmptyHint(project));
    }

    [Fact]
    public void ASceneIsSavedToItsFileAndOpenedAgainWithTheModelsPath()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/box.glb", "not a real model");              // only the path matters here
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        rig.World.Set(a, new Transform(new Double3(1, 2, 3), Quaternion.Identity, new Vector3(2, 2, 2)));
        Entity box = project.CreateModel("res://models/box.glb", new Double3(4, 0, 0), a);
        Assert.Equal("box", rig.World.GetName(box));

        Assert.False(project.SaveScene());                              // no file yet
        project.SaveSceneAs("res://scenes/level");
        Assert.Equal("res://scenes/level.wscn", project.ScenePath);
        Assert.False(project.Dirty);
        Assert.Equal(["res://scenes/level.wscn"], project.SceneFiles());
        string text = File.ReadAllText(Path.Combine(rig.Root, "game/scenes/level.wscn"));
        Assert.StartsWith("<?xml", text, StringComparison.Ordinal);                // a scene file is XML
        Assert.Contains("<Scene version=\"1\" uid=\"uid://", text, StringComparison.Ordinal);       // and has an identity
        Assert.Contains("Model=\"res://models/box.glb\"", text, StringComparison.Ordinal);   // the model by its path, not by a number

        project.NewScene();
        Assert.Empty(rig.World.Roots());
        Assert.Null(project.ScenePath);

        project.OpenScene("res://scenes/level.wscn");
        Assert.Equal("res://scenes/level.wscn", project.ScenePath);
        Entity root = rig.World.Roots().Single();
        Assert.Equal(new Vector3(2, 2, 2), rig.World.Get<Transform>(root).Scale);
        Entity loaded = rig.World.Children(root).Single();
        Assert.Equal("res://models/box.glb", project.Session.Models.PathOf(rig.World.Get<ModelRenderer>(loaded).Model));
        Assert.False(project.History.CanUndo);                          // a scene opened is a clean start
        Assert.False(project.Dirty);

        project.CreateEmpty();
        Assert.True(project.Dirty);
        Assert.True(project.SaveScene());
        Assert.False(project.Dirty);
    }

    [Fact]
    public void SaveAsThenSaveKeepsTheSceneUid()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.CreateEmpty();

        project.SaveSceneAs("res://scenes/level");
        string file = Path.Combine(rig.Root, "game/scenes/level.wscn");
        AssetUid uid = AuthoredAssets.ReadUid(File.ReadAllBytes(file));
        Assert.False(uid.IsNone);

        project.CreateEmpty();
        Assert.True(project.SaveScene());
        Assert.Equal(uid, AuthoredAssets.ReadUid(File.ReadAllBytes(file)));

        // Open again, change, save: still the same asset, and it opens by its UID.
        project.NewScene();
        project.OpenScene("res://scenes/level.wscn");
        project.CreateEmpty();
        Assert.True(project.SaveScene());
        Assert.Equal(uid, AuthoredAssets.ReadUid(File.ReadAllBytes(file)));

        project.NewScene();
        project.OpenScene(uid.ToString());
        Assert.Equal(3, rig.World.Roots().Count);
        Assert.Throws<FileNotFoundException>(() => project.OpenScene("res://scenes/none.wscn"));
        Assert.Equal(3, rig.World.Roots().Count); // a scene that is not there leaves the open one alone
    }

    [Fact]
    public void PlayRunsTheGamesScriptsOverTheSceneAndStopPutsTheWorldBackUnderTheSameIds()
    {
        string script = """
            local Mark = world:component("Mark", { n = "i32" })
            local spawned = world:create_entity("from_script")
            world:set(spawned, Mark, { n = 7 })
            -- the scene's own entities are there before the scripts run
            local hero = world:lookup("Hero")
            assert(hero ~= 0, "the scene was loaded before the scripts ran")
            world:destroy(hero)
            """;
        using var rig = new ProjectRig(script);
        EditorProject project = rig.Project;
        Entity hero = project.CreateEmpty();
        project.Rename(hero, "Hero");
        rig.World.Set(hero, new Transform(new Double3(5, 6, 7), Quaternion.Identity, Vector3.One));
        Entity keep = project.CreateEmpty();
        project.Selection = hero;
        project.History.Seal();

        Assert.True(project.Play(), project.PlayError);
        Assert.True(project.IsPlaying);
        Entity playHero = rig.World.Lookup("Hero");
        Assert.True(playHero.IsNull);                                    // the game's script destroyed it
        Assert.False(rig.World.Lookup("from_script").IsNull);           // and made one
        project.Update(1f / 60f);
        Assert.True(rig.World.Frame > 0);

        project.Stop();
        Assert.False(project.IsPlaying);
        Assert.True(rig.World.Lookup("from_script").IsNull);            // the play run's entity is gone
        Assert.True(rig.World.IsAlive(hero));                           // the destroyed one is back, under the same id
        Assert.Equal("Hero", rig.World.GetName(hero));
        Assert.Equal(new Double3(5, 6, 7), rig.World.Get<Transform>(hero).Position);
        Assert.True(rig.World.IsAlive(keep));
        Assert.Equal(hero, project.Selection);                           // the selection survived
        Assert.True(project.History.CanUndo);                            // so did the history, and it still works on the same entities
        project.History.Undo();
        Assert.False(rig.World.IsAlive(keep));
    }

    // Its Quit button did nothing in the editor.
    [Fact]
    public void AGameThatQuitsGivesTheEditorTheSceneBack()
    {
        using var rig = new ProjectRig("task.defer(function() game.quit() end)");
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();

        Assert.True(project.Play(), project.PlayError);
        project.Update(1f / 60f);
        project.Session.EndFrame();
        project.Update(1f / 60f);

        Assert.False(project.IsPlaying);
        Assert.True(rig.World.IsAlive(a));
        Assert.True(project.Play(), project.PlayError);                  // and it plays again
    }

    [Fact]
    public void AGameWhoseScriptFailsLeavesTheEditorEditingWhereItWas()
    {
        using var rig = new ProjectRig("error('the game is broken')");
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();

        Assert.False(project.Play());
        Assert.False(project.IsPlaying);
        Assert.Contains("the game is broken", project.PlayError, StringComparison.Ordinal);
        Assert.True(rig.World.IsAlive(a));                               // the scene is as it was
        Assert.Equal(a, project.Selection);
        project.CreateEmpty();                                           // and editing works
    }

    [Fact]
    public void AManifestThatIsWrongOnDiskStopsPlayAndNotTheEditor()
    {
        using var rig = new ProjectRig();
        rig.Write("game/game.wgam", "<Game name=\"G\" organization=\"T\" version=\"1.0.0\" identifier=\"g.g\"/>");
        Assert.True(rig.Project.TryReloadPackages(out string? error), error);
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();

        rig.Write("game/game.wgam", "<Game name=\"G\"");                  // half saved in another program
        Assert.False(project.Play());
        Assert.Contains("game.wgam", project.PlayError, StringComparison.Ordinal);
        Assert.False(project.TryReloadPackages(out error));
        Assert.Contains("game.wgam", error, StringComparison.Ordinal);
        Assert.True(rig.World.IsAlive(a));

        rig.Write("game/game.wgam", "<Game name=\"G\" organization=\"T\" version=\"1.0.0\" identifier=\"g.g\"/>");
        Assert.True(project.Play(), project.PlayError);
        rig.Write("game/game.wgam", "<Game name=\"G\"");
        rig.Write("game/data/new.wpak", "not a pack");
        project.Stop();

        Assert.False(project.IsPlaying);
        Assert.True(rig.World.IsAlive(a));
        Assert.True(project.Dirty);
        project.History.Undo();
        Assert.False(rig.World.IsAlive(a));
    }

    [Fact]
    public void ASceneThatCannotBeWrittenForPlayIsAMessage()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity at = project.CreateEmpty();
        for (int i = 0; i < 130; i++)
        {
            Entity child = rig.World.CreateEntity("Link");
            rig.World.SetParent(child, at);
            at = child;
        }

        Assert.False(project.Play());
        Assert.Contains("nested", project.PlayError, StringComparison.Ordinal);
        Assert.True(rig.World.IsAlive(at));
    }

    [Fact]
    public void WhenNoSessionCanStartAfterPlayTheUnsavedSceneIsWrittenToAFile()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.Rename(project.CreateEmpty(), "Precious");
        Assert.True(project.Play(), project.PlayError);
        Directory.Delete(Path.Combine(rig.Root, "user"), recursive: true);
        rig.Write("user", "a file where the folder of the player's files has to be");

        IOException error = Assert.ThrowsAny<IOException>(project.Stop);

        string saved = Assert.Single(Directory.GetFiles(Path.Combine(rig.Root, "game"), "recovered-*.wscn"));
        Assert.Contains(Path.GetFileName(saved), error.Message, StringComparison.Ordinal);
        Assert.Contains("Precious", File.ReadAllText(saved), StringComparison.Ordinal);
    }

    [Fact]
    public void DeletingSeveralIsOneStep()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        Entity child = project.CreateEmpty(a);
        Entity b = project.CreateEmpty();
        Entity keep = project.CreateEmpty();
        int steps = project.History.Steps.Count;

        project.Selected.Set([a, child, b]);
        project.Delete(project.Selected.TopLevel());                      // the child rides with a: two branches, three entities

        Assert.False(rig.World.IsAlive(a));
        Assert.False(rig.World.IsAlive(child));
        Assert.False(rig.World.IsAlive(b));
        Assert.True(rig.World.IsAlive(keep));
        Assert.Equal(steps + 1, project.History.Steps.Count);
        Assert.Equal("Delete 2 entities", project.History.UndoName);
        Assert.True(project.Selected.IsEmpty);                            // what was deleted leaves the selection

        project.History.Undo();                                           // one undo brings every one back, under the same ids and parents
        Assert.True(rig.World.IsAlive(a));
        Assert.True(rig.World.IsAlive(child));
        Assert.True(rig.World.IsAlive(b));
        Assert.Equal(a, rig.World.GetParent(child));
        Assert.True(project.Selected.IsEmpty);                            // the selection is not part of the undo
        Assert.Equal(steps, project.History.Steps.Count);

        project.Delete(child);                                            // one entity keeps its own name
        Assert.Equal("Delete Empty", project.History.UndoName);
        project.Delete([]);                                               // nothing: no step
        Assert.Equal(steps + 1, project.History.Steps.Count);
    }

    [Fact]
    public void ReparentingSeveralIsOneStepAndKeepsNamesUnique()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity target = project.CreateEmpty();
        Entity other = project.CreateEmpty();
        Entity x = project.CreateEmpty();
        Entity y = project.CreateEmpty(other);
        project.Rename(target, "Target");
        project.Rename(other, "Other");
        project.Rename(x, "Item");
        project.Rename(y, "Item");
        int steps = project.History.Steps.Count;

        Assert.True(project.Reparent([x, y], target));                    // two entities with the same name end up under one parent
        Assert.Equal(steps + 1, project.History.Steps.Count);
        Assert.Equal("Move 2 entities", project.History.UndoName);
        Assert.Equal(target, rig.World.GetParent(x));
        Assert.Equal(target, rig.World.GetParent(y));
        Assert.Equal(["Item", "Item 2"], rig.World.Children(target).Select(rig.World.GetName).Order());
        Assert.False(project.Reparent([x, y], target));                   // already there: nothing to do
        Assert.False(project.Reparent([target], target));                 // not under itself

        project.History.Undo();
        Assert.True(rig.World.GetParent(x).IsNull);
        Assert.Equal(other, rig.World.GetParent(y));
        Assert.Equal("Item", rig.World.GetName(y));                       // and the names as they were
        Assert.Equal("Item", rig.World.GetName(x));
    }

    [Fact]
    public void TheSelectionFollowsItsEntitiesIntoThePlayWorldByTheirNames()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity deleted = project.CreateEmpty();
        Entity a = project.CreateEmpty();
        Entity parent = project.CreateEmpty();
        Entity child = rig.World.CreateEntity("Child", parent);
        rig.World.Destroy(deleted);
        project.Selected.Set([child, a], active: child);
        string? aName = rig.World.GetName(a);
        string? parentName = rig.World.GetName(parent);

        Assert.True(project.Play(), project.PlayError);
        // The play world is made from the scene file, where the deleted entity is not, so the ids differ: the selection names the same entities there.
        Assert.Equal(2, project.Selected.Count);
        Entity playChild = project.Selection!.Value;
        Assert.Equal("Child", rig.World.GetName(playChild));
        Assert.Equal(parentName, rig.World.GetName(rig.World.GetParent(playChild)));
        Assert.Equal(aName, rig.World.GetName(project.Selected.Items[1]));
        Assert.NotEqual(child, playChild);

        project.Stop();
        Assert.Equal([child, a], project.Selected.Items);                // the edited ids are back
        Assert.Equal(child, project.Selection);
    }

    [Fact]
    public void AStepThatCannotBeUndoneIsReportedAndStays()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity gone = project.CreateEmpty();
        project.Delete(gone);
        Entity taker = rig.World.CreateEntity("taker");                   // made behind the history's back: it gets the number of the deleted one
        string? name = project.UndoName;

        Assert.False(project.Undo());
        Assert.Equal(name, project.UndoName);

        rig.World.Destroy(taker);
        Assert.True(project.Undo());
        Assert.True(rig.World.IsAlive(gone));
    }

    [Fact]
    public void SeveralSelectedEntitiesSurvivePlayAndStop()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        Entity b = project.CreateEmpty();
        Entity c = project.CreateEmpty();
        project.Selected.Set([a, c, b], active: c);

        Assert.True(project.Play(), project.PlayError);
        project.Stop();                                                   // the editing world is back under the same ids

        Assert.Equal([a, c, b], project.Selected.Items);
        Assert.Equal(c, project.Selection);
        project.Selected.Remove(c);                                       // and the selection is still editable
        Assert.Equal(b, project.Selection);
    }

    [Fact]
    public void AGameThatNeedsAnotherEngineIsEditedButNotPlayed()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/game.wgam", "<Game name=\"G\" organization=\"T\" version=\"1.0.0\" identifier=\"g.g\" engine=\">=99.0\"/>");

        Assert.False(project.Play());
        Assert.Contains("needs the engine", project.PlayError, StringComparison.Ordinal);
        Assert.False(project.IsPlaying);
        Assert.True(project.TryReloadPackages(out string? error), error);

        rig.Write("game/game.wgam", "<Game name=\"G\" organization=\"T\" version=\"1.0.0\" identifier=\"g.g\" engine=\">=0.1\"/>");
        Assert.True(project.Play(), project.PlayError);
        project.Stop();
    }

    [Fact]
    public void UndoingBackToTheSavedSceneIsNotDirty()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Assert.False(project.Dirty);                                      // nothing yet

        Entity a = project.CreateEmpty();
        Assert.True(project.Dirty);
        project.SaveSceneAs("res://scenes/level");
        Assert.False(project.Dirty);

        project.CreateEmpty();
        Assert.True(project.Dirty);
        project.History.Undo();
        Assert.False(project.Dirty);                                      // back at the saved state
        project.History.Undo();
        Assert.True(project.Dirty);                                       // before it
        project.History.Redo();
        Assert.False(project.Dirty);
        project.History.Redo();
        Assert.True(project.Dirty);
        project.History.Undo();

        // A drag after the save is one step that merges within itself and leaves the saved state when it starts.
        Assert.False(project.Dirty);
        Entity transform = rig.World.Component<Transform>();
        for (int i = 1; i <= 3; i++)
        {
            Transform moved = Transform.At(new Double3(i, 0, 0));
            byte[] bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<Transform>(in moved)).ToArray();
            project.History.Execute(SetComponentCommand.Create(project.WorldRef, a, transform, bytes, "Move")!);
            Assert.True(project.Dirty);
        }

        project.History.Seal();
        project.History.Undo();                                           // the whole drag in one undo
        Assert.False(project.Dirty);

        // Saving again moves the save point; a new or opened scene starts clean whatever the history held.
        project.CreateEmpty();
        Assert.True(project.SaveScene());
        Assert.False(project.Dirty);
        project.History.Undo();
        Assert.True(project.Dirty);
        project.NewScene();
        Assert.False(project.Dirty);
        project.CreateEmpty();
        project.OpenScene("res://scenes/level.wscn");
        Assert.False(project.Dirty);
    }

    [Fact]
    public void AUiPanelIsMadeFromADocumentSavedByItsPathAndPickedWhereItIs()
    {
        using var rig = new ProjectRig();
        rig.Write("game/ui/sign.html", "<!DOCTYPE html><body>Exit</body>");
        EditorProject project = rig.Project;

        Entity sign = project.CreateUiPanel("res://ui/sign.html", default, new Double3(0, 0, -5));
        Assert.Equal("sign", rig.World.GetName(sign));
        Assert.NotEqual(0u, rig.World.Get<UiPanel>(sign).Document);
        rig.World.Progress(0f);

        // A panel of 2 x 1 metres: hit beside its centre, not beyond its edge.
        static (Vector3, Vector3)? Bounds(uint model) => null;
        Assert.Equal(sign, Picking.Pick(rig.World, new PickRay(new Double3(0.9, 0.4, 0), -Vector3.UnitZ), Bounds));
        Assert.Null(Picking.Pick(rig.World, new PickRay(new Double3(0.9, 0.6, 0), -Vector3.UnitZ), Bounds));

        project.SaveSceneAs("res://scenes/level");
        Assert.Contains("Document=\"res://ui/sign.html", File.ReadAllText(Path.Combine(rig.Root, "game/scenes/level.wscn")), StringComparison.Ordinal);
        project.NewScene();
        project.OpenScene("res://scenes/level.wscn");
        Entity loaded = rig.World.Lookup("sign");
        Assert.Equal("res://ui/sign.html", project.Session.Ui.PanelPathOf(rig.World.Get<UiPanel>(loaded).Document));

        Entity empty = project.CreateUiPanel();
        Assert.Equal(0u, rig.World.Get<UiPanel>(empty).Document);
    }

    [Fact]
    public void ModelBoundsCanBeMeasuredWithNoGpuAndPickingFindsEntitiesByThem()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity far = project.CreateEmpty(default, new Double3(0, 0, -20));
        Entity near = project.CreateEmpty(default, new Double3(0, 0, -5));
        Entity aside = project.CreateEmpty(default, new Double3(8, 0, -5));
        project.World.Progress(0f);                                      // WorldTransform is computed by the world's systems

        var ray = new PickRay(new Double3(0, 0, 0), new Vector3(0, 0, -1));
        Assert.Equal(near, Picking.Pick(rig.World, ray, _ => null));     // no models: each is a marker sphere, the nearer wins
        var miss = new PickRay(new Double3(0, 0, 0), Vector3.Normalize(new Vector3(0, 1, -1)));
        Assert.Null(Picking.Pick(rig.World, miss, _ => null));
        Assert.Equal(aside, Picking.Pick(rig.World, new PickRay(new Double3(8, 0, 0), new Vector3(0, 0, -1)), _ => null));
        Assert.Equal(far, Picking.Pick(rig.World, ray, _ => null, [far]));   // a candidate list narrows the search
    }

    [Fact]
    public void PickingAModelSetsTheHandleAndUndoPutsTheOldOneBack()
    {
        using var rig = new InspectorRig();
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ModelRenderer).Module.ModuleHandle);
        rig.Write("game/models/box.glb", "not a real model");
        rig.Write("game/models/ball.glb", "not a real model");
        ComponentInfo info = TypeRegistry.GetComponent<ModelRenderer>();
        Entity id = rig.World.Component<ModelRenderer>();
        uint box = rig.Project.Session.Models.Load("res://models/box.glb");
        Entity e = rig.World.CreateEntity("e");
        rig.World.Set(e, new ModelRenderer { Model = box });
        rig.Select([e]);
        rig.ForgetHistory();

        rig.Ui.AssetPickTo["Model"] = "res://models/ball.glb";
        rig.Draw(e, info: info, id: id);

        uint ball = rig.Project.Session.Models.Load("res://models/ball.glb");
        Assert.Equal(ball, rig.World.Get<ModelRenderer>(e).Model);
        rig.Project.History.Undo();
        Assert.Equal(box, rig.World.Get<ModelRenderer>(e).Model);
        rig.Project.History.Redo();
        Assert.Equal(ball, rig.World.Get<ModelRenderer>(e).Model);
    }

    [Fact]
    public void APickedModelIsSavedWithItsPathAndUid()
    {
        using var rig = new InspectorRig();
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ModelRenderer).Module.ModuleHandle);
        var boxUid = AssetUid.New();
        var ballUid = AssetUid.New();
        rig.Write("game/models/box.glb", "not a real model");
        rig.Write("game/models/box.glb.wimp", $"<Import uid=\"{boxUid}\"/>");
        rig.Write("game/models/ball.glb", "not a real model");
        rig.Write("game/models/ball.glb.wimp", $"<Import uid=\"{ballUid}\"/>");
        ComponentInfo info = TypeRegistry.GetComponent<ModelRenderer>();
        Entity id = rig.World.Component<ModelRenderer>();
        Entity e = rig.World.CreateEntity("e");
        rig.World.Set(e, new ModelRenderer { Model = rig.Project.Session.Models.Load("res://models/box.glb") });
        rig.Select([e]);

        rig.Ui.AssetPickTo["Model"] = "res://models/ball.glb";
        rig.Draw(e, info: info, id: id);
        rig.Project.SaveSceneAs("res://scenes/level");

        string text = File.ReadAllText(Path.Combine(rig.Root, "game/scenes/level.wscn"));
        Assert.Contains($"Model=\"res://models/ball.glb|{ballUid}\"", text, StringComparison.Ordinal);   // the path and the uid, not the number of this run
        Assert.DoesNotContain("box.glb", text, StringComparison.Ordinal);                                   // and nothing of the old model
        Assert.DoesNotContain(boxUid.ToString(), text, StringComparison.Ordinal);

        // Opened again, the field names the picked file.
        rig.Project.NewScene();
        rig.Project.OpenScene("res://scenes/level.wscn");
        Entity loaded = rig.World.Roots().Single();
        Assert.Equal("res://models/ball.glb", rig.Project.Session.Models.PathOf(rig.World.Get<ModelRenderer>(loaded).Model));
    }

    [Fact]
    public void APrefabEditedOnDiskUpdatesItsInstancesAndEndsTheHistoryOfTheEditingSession()
    {
        using var rig = new ProjectRig();
        const string Lamp = "<Prefab version=\"1\" nextId=\"4\"><Entity id=\"1\" name=\"Lamp\"><Entity id=\"2\" name=\"Bulb\"/><Entity id=\"3\" name=\"Base\"/></Entity></Prefab>";
        string file = rig.Write("game/packages/scene/prefabs/lamp.wprf", Lamp);
        rig.World.LoadScene("<Scene version=\"2\"><Entity id=\"1\" name=\"One\" prefab=\"res://packages/scene/prefabs/lamp.wprf\"/></Scene>");
        Entity one = rig.World.Lookup("One");
        Entity bulb = rig.World.Children(one).Single(e => rig.World.GetName(e) == "Bulb");
        Entity foot = rig.World.Children(one).Single(e => rig.World.GetName(e) == "Base");
        Assert.True(rig.Project.Rename(foot, "Foot"));                                          // a step of the history, on an entity the update is going to destroy
        Assert.True(rig.Project.History.CanUndo);

        File.WriteAllText(file, Lamp.Replace("<Entity id=\"3\" name=\"Base\"/>", "", StringComparison.Ordinal));
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (rig.Project.History.CanUndo && timeout.Elapsed < TimeSpan.FromSeconds(20))
        {
            rig.Project.Update(0.016f);                                                         // the reloader waits until the file has been quiet for a moment
            System.Threading.Thread.Sleep(20);
        }

        Assert.False(rig.Project.History.CanUndo);                                              // nothing in it names the entity that is gone
        Assert.False(rig.World.IsAlive(foot));
        Assert.True(rig.World.IsAlive(bulb));
        Assert.False(rig.Project.History.Undo());
    }
}
