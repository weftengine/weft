using System.IO;
using System.Linq;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Behaviours in the editor: adding a script to an entity (the Add component menu and the drop of a script do the same), the inspector's lists, and what a scene that is opened gets.</summary>
[Collection("editor")]
public sealed class BehaviourEditorTests
{
    private const string Spinner = """
        local M = {}
        M.properties = { speed = { type = "number", default = 90, min = 0, max = 720 }, loop = true }
        function M.on_update(self, dt) end
        return M
        """;

    [Fact]
    public void AddingAScriptReadsItsModuleAndStartsFromItsDefaultsAsOneStepThatCanBeUndone()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/spinner.luau", Spinner);
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        rig.ForgetHistory();

        bool added = rig.Editor.AddBehaviour([e], "res://packages/scene/spinner.luau", out string? error);
        Assert.True(added, error);

        Entity id = rig.World.FindComponent("SceneSpinner");
        ComponentInfo info = rig.World.GetComponentInfo(id)!;
        Assert.True(info.IsBehaviour);
        Assert.True(rig.World.Has(e, id));
        Assert.Equal(90f, System.BitConverter.ToSingle(rig.Peek(e, id, info.Size), info.FindField("speed")!.Offset));
        Assert.Equal(["Add SceneSpinner"], rig.Project.History.Steps);
        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/spinner.luau", out _));   // it has it: nothing to do

        // Drawn like any component: the range the script gave is the field's.
        Assert.Equal(720f, info.FindField("speed")!.Meta!.Max);
        rig.Draw(e, info: info, id: id);

        rig.Project.History.Undo();
        Assert.False(rig.World.Has(e, rig.World.FindComponent("SceneSpinner")));
    }

    [Fact]
    public void ResettingABehaviourGoesBackToWhatItsScriptDeclares()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/spinner.luau", Spinner);
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        Assert.True(rig.Editor.AddBehaviour([e], "res://packages/scene/spinner.luau", out string? error), error);
        Entity id = rig.World.FindComponent("SceneSpinner");
        ComponentInfo info = rig.World.GetComponentInfo(id)!;
        FieldDef speed = info.FindField("speed")!;
        float Speed() => System.BitConverter.ToSingle(rig.Peek(e, id, info.Size), speed.Offset);

        rig.DrawKeeping(e, info: info, id: id);
        Assert.Empty(rig.Ui.Arrows);                                                            // a new one is at its defaults: 90 and true, not zeros
        Assert.False(rig.Editor.ResetComponent([e], id, info));

        rig.Project.History.Execute(Weft.Host.Editing.FieldEditCommands.SetBytes(rig.Project.WorldRef, [e], id, speed.Offset, System.BitConverter.GetBytes(5f), "Set speed")!);
        rig.Ui.NextFrame();
        rig.DrawKeeping(e, info: info, id: id);
        Assert.Equal(["speed"], rig.Ui.Arrows);
        Assert.True(rig.Editor.ResetField([e], id, info, speed));
        Assert.Equal(90f, Speed());
        Assert.Null(rig.World.BehaviourDefaults(rig.World.GetComponentInfo(rig.World.FindComponent("Transform"))!));
    }

    [Fact]
    public void AScriptThatIsNotABehaviourIsRefusedWithAReasonAndNothingIsAdded()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/plain.luau", "print('hi')");
        rig.Write("game/packages/scene/broken.luau", "local x = ");
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        rig.ForgetHistory();

        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/plain.luau", out string? error));
        Assert.Contains("must return a single value", error ?? "", System.StringComparison.Ordinal);
        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/broken.luau", out error));
        Assert.NotNull(error);
        Assert.Empty(rig.Project.History.Steps);
        Assert.DoesNotContain(rig.World.ComponentsOf(e), c => c.Info.IsBehaviour);
    }

    [Fact]
    public void ThePackagesEntryScriptIsNotABehaviour()
    {
        using var rig = new InspectorRig();
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);

        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/main.luau", out string? error));
        Assert.Contains("runs once", error, System.StringComparison.Ordinal);
    }

    [Fact]
    public void BehavioursAreAddedFromTheScriptListAndNotFromTheComponentList()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/spinner.luau", Spinner);
        rig.Write("game/packages/scene/sub/door.luau", "return {}");
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        Assert.True(rig.Editor.AddBehaviour([e], "res://packages/scene/spinner.luau", out _));

        Assert.DoesNotContain(rig.Editor.AddCandidates([e], ""), c => c.IsBehaviour);
        Assert.Contains("mod://scene/spinner.luau", rig.Editor.BehaviourFiles(""));
        Assert.DoesNotContain("mod://scene/main.luau", rig.Editor.BehaviourFiles(""));   // the package's entry script runs once: it is not a behaviour
        Assert.Equal(["mod://scene/sub/door.luau"], rig.Editor.BehaviourFiles("door").ToArray());
    }

    [Fact]
    public void ABehaviourOnSeveralSelectedEntitiesIsOneStep()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/spinner.luau", Spinner);
        Entity a = rig.World.CreateEntity("a");
        Entity b = rig.World.CreateEntity("b");
        rig.Select([a, b]);
        rig.ForgetHistory();

        Assert.True(rig.Editor.AddBehaviour([a, b], "res://packages/scene/spinner.luau", out _));
        Entity id = rig.World.FindComponent("SceneSpinner");

        Assert.True(rig.World.Has(a, id) && rig.World.Has(b, id));
        Assert.Single(rig.Project.History.Steps);
    }

    [Fact]
    public void ASceneThatIsOpenedGetsTheScriptsHintsBackAndEditingNeverRunsTheCallbacks()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/spinner.luau", Spinner.Replace("function M.on_update(self, dt) end", "function M.on_update(self, dt) error('must not run while editing') end", System.StringComparison.Ordinal));
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        Assert.True(rig.Editor.AddBehaviour([e], "res://packages/scene/spinner.luau", out _));
        Assert.True(rig.Project.TrySaveSceneAs("res://level.wscn", out _));
        string text = File.ReadAllText(Path.Combine(rig.Root, "game", "level.wscn"));
        Assert.Contains("module=\"mod://scene/spinner.luau\"", text, System.StringComparison.Ordinal);

        Assert.True(rig.Project.TryOpenScene("res://level.wscn", out _));
        rig.Project.Update(1f / 60f);   // reads the modules again: the components' fields get the script's hints
        rig.Project.Update(1f / 60f);

        ComponentInfo info = rig.World.GetComponentInfo(rig.World.FindComponent("SceneSpinner"))!;
        Assert.Equal(720f, info.FindField("speed")!.Meta!.Max);
        Assert.Null(rig.Project.Session.Behaviours);   // an editing session runs no behaviour
    }

    [Fact]
    public void AModulesTopLevelCodeCannotReachTheWorldOrTheSavesOfTheEditedGame()
    {
        using var rig = new InspectorRig();
        rig.Write("game/packages/scene/sneaky.luau", """
            local entity = world:create_entity("sneaky")
            saves:save("sneaky")
            return { properties = { speed = 1 } }
            """);
        rig.Write("game/packages/scene/saves_only.luau", """
            saves:save("sneaky")
            return {}
            """);
        rig.Write("game/packages/scene/clean.luau", "return { properties = { speed = { type = 'number', default = 3, max = 9 } } }");
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        int entities = rig.World.Roots().Count;
        rig.ForgetHistory();

        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/sneaky.luau", out string? error));
        Assert.Contains("without a world", error, System.StringComparison.Ordinal);
        Assert.False(rig.Editor.AddBehaviour([e], "res://packages/scene/saves_only.luau", out error));
        Assert.Contains("without a world", error, System.StringComparison.Ordinal);

        Assert.True(rig.World.Lookup("sneaky").IsNull);                   // the module did not add an entity to the edited scene
        Assert.Equal(entities, rig.World.Roots().Count);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "user", "saves")) && Directory.EnumerateFiles(Path.Combine(rig.Root, "user"), "*", SearchOption.AllDirectories).Any(f => f.Contains("sneaky", System.StringComparison.Ordinal)));

        // A clean top level still shows its properties.
        Assert.True(rig.Editor.AddBehaviour([e], "res://packages/scene/clean.luau", out error), error);
        Assert.Equal(9f, rig.World.GetComponentInfo(rig.World.FindComponent("SceneClean"))!.FindField("speed")!.Meta!.Max);
    }
}
