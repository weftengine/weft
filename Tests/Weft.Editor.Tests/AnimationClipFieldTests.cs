using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.Content.Tests;
using Weft.Core.Assets;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The field of an <see cref="Animator"/> that names a clip of another file: its picker lists the clips in the model files, and it says what it holds by file and clip.</summary>
[Collection("editor")]
public sealed class AnimationClipFieldTests : IDisposable
{
    private readonly InspectorRig _rig = new();
    private readonly ComponentInfo _info;
    private readonly Entity _id;
    private readonly AssetUid _walk = AssetUid.New();

    public AnimationClipFieldTests()
    {
        _id = _rig.World.Component<Animator>();
        _info = TypeRegistry.GetComponent<Animator>();
        Model("walk", "Walk", "Armature|mixamo.com/1");
        _rig.Write("game/anims/walk.gltf.wimp", $"<Import uid=\"{_walk}\"/>");
        Model("statue");
        _rig.Write("game/anims/broken.gltf", "not a model");
    }

    public void Dispose() => _rig.Dispose();

    private void Model(string name, params string[] clips)
    {
        var file = new RigGltf(new RigGltf.Joint("Hips", -1, Vector3.UnitY)) { Mesh = true };
        foreach (string clip in clips)
        {
            file.Clip(clip, 1f, new RigGltf.Channel("Hips", Vector3.Zero, Vector3.UnitX));
        }

        _rig.Write($"game/anims/{name}.gltf", Encoding.UTF8.GetString(file.ToBytes()));
    }

    private Entity Animated(string? clip = null)
    {
        Entity e = _rig.World.CreateEntity("e");
        _rig.World.Set(e, Animator.Play() with { Animation = clip is null ? 0 : _rig.Project.Session.Animation.Load(clip) });
        _rig.Select([e]);
        return e;
    }

    private string? ClipOf(Entity e) => _rig.Project.Session.Models.Animations.PathOf(_rig.World.Get<Animator>(e).Animation);

    private DrawnWidget Draw(Entity e)
    {
        _rig.Ui.NextFrame();
        _rig.DrawKeeping(e, info: _info, id: _id);
        return _rig.Ui.Single("asset", "Animation");
    }

    // The clips are read on a worker thread, when they are first asked for.
    private AssetCatalog Listed()
    {
        AssetCatalog catalog = _rig.Project.Catalog;
        catalog.Refresh();
        _ = catalog.Entries("animation");
        catalog.Wait();
        return catalog;
    }

    [Fact]
    public void AClipDroppedOnCharactersIsPlayedByThemInOneStep()
    {
        World world = _rig.World;
        uint statue = _rig.Project.Session.Models.Load("res://anims/statue.gltf");
        Entity fresh = world.CreateEntity("fresh");
        world.Set(fresh, new ModelRenderer { Model = statue });
        Entity busy = world.CreateEntity("busy");
        world.Set(busy, new ModelRenderer { Model = statue });
        world.Set(busy, Animator.Play() with { Speed = 2f, Time = 0.5f });
        Entity light = world.CreateEntity("light");
        _rig.ForgetHistory();

        const string Walk = "res://anims/walk.gltf#Walk";
        Assert.True(_rig.Editor.SetAnimation([fresh, busy, light], Walk, out string? error), error);
        Assert.Equal((Walk, Walk), (ClipOf(fresh), ClipOf(busy)));
        Assert.Equal((2f, 0f), (world.Get<Animator>(busy).Speed, world.Get<Animator>(busy).Time));
        Assert.True(world.Get<Animator>(fresh) is { Playing: true, Loop: true, Speed: 1f });
        Assert.False(world.Has<Animator>(light));
        Assert.Equal(["Animate with walk.gltf#Walk"], _rig.Project.History.Steps);

        _rig.Project.History.Undo();
        Assert.False(world.Has<Animator>(fresh));
        Assert.Equal((0u, 0.5f), (world.Get<Animator>(busy).Animation, world.Get<Animator>(busy).Time));

        Assert.False(_rig.Editor.SetAnimation([light], Walk, out error));
        Assert.Equal("An animation clip goes on an entity with a Model renderer.", error);
        Assert.False(_rig.Editor.SetAnimation([fresh], "res://anims/none.gltf#Walk", out error));
        Assert.Contains("could not be used", error);
    }

    [Fact]
    public void AnAnimationGraphDroppedOnACharacterGoesOnItsAnimatorAndAClipTakesItsPlace()
    {
        World world = _rig.World;
        _rig.Write("game/hero.wagh", AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        Entity hero = world.CreateEntity("hero");
        world.Set(hero, new ModelRenderer { Model = _rig.Project.Session.Models.Load("res://anims/statue.gltf") });
        _rig.ForgetHistory();
        Assert.True(_rig.Editor.SetAnimation([hero], "res://hero.wagh", out string? error), error);
        Assert.Equal("res://hero.wagh", _rig.Project.Session.Models.AnimationGraphs.PathOf(world.Get<Animator>(hero).Graph));
        Assert.Contains("Graph=\"res://hero.wagh", world.SaveScene(), StringComparison.Ordinal);

        Assert.True(_rig.Editor.SetAnimation([hero], "res://anims/walk.gltf#Walk", out error), error);
        Assert.Equal((0u, "res://anims/walk.gltf#Walk"), (world.Get<Animator>(hero).Graph, ClipOf(hero)));
        Assert.Equal(["Animate with hero.wagh", "Animate with walk.gltf#Walk"], _rig.Project.History.Steps);
        Assert.False(_rig.Editor.SetAnimation([world.CreateEntity("light")], "res://hero.wagh", out error));
        Assert.Equal("An animation graph goes on an entity with a Model renderer.", error);
    }

    [Fact]
    public void ThePickerListsTheClipsOfTheModelFiles()
    {
        AssetCatalog catalog = _rig.Project.Catalog;
        AssetPicker picker = catalog.PickerFor("animation");
        catalog.Refresh();
        _ = picker.Results;
        Assert.Equal(("Animation clip", "clip"), (picker.Label, picker.Noun));
        catalog.Wait();
        Assert.False(picker.Loading);
        Assert.Equal(["res://anims/walk.gltf#Walk", "res://anims/walk.gltf#Armature|mixamo.com/1"], picker.Results.Select(e => e.Path));
        Assert.Equal(["walk.gltf#Walk", "walk.gltf#Armature|mixamo.com/1"], picker.Results.Select(e => e.Name));
        Assert.Equal(new AssetRef("res://anims/walk.gltf#Walk", _walk), picker.Results[0].Ref);
        picker.Filter = "mixamo";
        Assert.Single(picker.Results);

        // A file that changed is read again, the others are not.
        Model("statue", "Blink");
        catalog.Invalidate();
        Assert.Equal(["statue.gltf#Blink", "walk.gltf#Walk", "walk.gltf#Armature|mixamo.com/1"], Listed().Entries("animation").Select(e => e.Name));
    }

    [Fact]
    public void AClipIsPickedAndAModelFileGivesItsFirst()
    {
        Entity e = Animated();
        _ = Listed();
        _rig.Ui.AssetPickTo["Animation"] = "res://anims/walk.gltf#Armature|mixamo.com/1";
        _rig.Draw(e, info: _info, id: _id);
        Assert.Equal("res://anims/walk.gltf#Armature|mixamo.com/1", ClipOf(e));
        DrawnWidget field = Draw(e);
        Assert.Equal("walk.gltf#Armature|mixamo.com/1", field.Text);
        Assert.False(field.Asset!.Value.Broken);
        Assert.Contains(_walk.ToString(), field.Asset.Value.Detail, StringComparison.Ordinal);

        _rig.Ui.AssetDropTo["Animation"] = "res://anims/walk.gltf";                 // from the asset browser, which knows files
        _rig.Draw(e, info: _info, id: _id);
        Assert.Equal("res://anims/walk.gltf#Walk", ClipOf(e));

        _rig.Ui.AssetDropTo["Animation"] = "res://anims/statue.gltf";
        _rig.Draw(e, info: _info, id: _id);
        Assert.Equal("res://anims/walk.gltf#Walk", ClipOf(e));
        Assert.Equal("statue.gltf has no animation clips.", Draw(e).Asset!.Value.Problem);

        _rig.Ui.NextFrame();
        _rig.Ui.AssetDropTo["Animation"] = "res://anims/readme.txt";
        _rig.Draw(e, info: _info, id: _id);
        Assert.Equal("readme.txt is not an animation clip.", Draw(e).Asset!.Value.Problem);
    }

    [Fact]
    public void AClipThatTheFileDoesNotHaveIsRed()
    {
        Entity e = Animated("res://anims/walk.gltf#Wlak");
        _ = Listed();
        DrawnWidget field = Draw(e);
        Assert.Equal(("walk.gltf#Wlak", true), (field.Text, field.Asset!.Value.Broken));
        Assert.Contains("'Walk'", field.Asset.Value.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ANodeOfAGraphShowsTheClipByFileAndName()
    {
        Assert.Equal("Walk", Panels.AnimationGraphPanel.ClipText(GraphProperty.Text("clip", "Walk")));
        Assert.Equal("walk.gltf#Walk", Panels.AnimationGraphPanel.ClipText(GraphProperty.Asset("clip", new AssetRef("res://anims/walk.gltf#Walk", _walk))));
        Assert.Equal("walk.gltf#A|B", Panels.AnimationGraphPanel.ClipText(GraphProperty.Text("clip", "res://anims/walk.gltf#A|B")));
        Assert.Equal($"{_walk}#Walk", Panels.AnimationGraphPanel.ClipText(GraphProperty.Text("clip", $"{_walk}#Walk")));
    }

    [Fact]
    public void AnAnimatorThatIsAddedPlays()
    {
        Entity e = _rig.World.CreateEntity("e");
        Assert.True(_rig.Editor.AddComponent([e], _info));
        Animator added = _rig.World.Get<Animator>(e);
        Assert.Equal((0u, 0, 1f, true, true), (added.Animation, added.Clip, added.Speed, added.Loop, added.Playing));
    }
}
