using System;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The clips of a model in its import settings: what each moves of a character with root motion.</summary>
[Collection("editor")]
public sealed class ImportClipsFormTests : IDisposable
{
    private readonly ProjectRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private ImportSettingsModel Model(string? sidecar = null)
    {
        var hips = new RigGltf.Joint("Hips", -1, Vector3.UnitY);
        _rig.Write("game/hero.gltf", Encoding.UTF8.GetString(new RigGltf(hips)
            .Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitZ))
            .Clip("Jump", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f)).ToBytes()));
        if (sidecar is not null)
        {
            _rig.Write("game/hero.gltf.wimp", sidecar);
        }

        var model = new ImportSettingsModel(_rig.Project, "res://hero.gltf");
        Assert.True(SpinWait.SpinUntil(() => model.ClipNames is not null, TimeSpan.FromSeconds(60)));
        return model;
    }

    [Fact]
    public void EachClipOfTheModelSaysWhatItMoves()
    {
        ImportSettingsModel model = Model();
        Assert.Equal(["Walk", "Jump"], model.ClipNames);
        var ui = new FakeInspectorUi();
        ui.ClosedNodes.Add("Walk");
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains("Clips", ui.Headings);
        Assert.Equal(1, ui.Single("toggle", "Moves up and down").Numbers[0]);
        Assert.False(model.Dirty);

        ui.NextFrame();
        ui.ToggleTo["Moves up and down"] = false;
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal((RootMotionParts.Travel | RootMotionParts.Turn, RootMotionParts.All), (model.Clips!["Jump"], model.Clips["Walk"]));
        Assert.True(model.Dirty);
        Assert.Equal("<Import>\n  <Clip name=\"Jump\" height=\"false\"/>\n</Import>\n", model.Candidate());

        Assert.True(model.SetClipMoves("Jump", RootMotionParts.Height, true));
        Assert.False(model.Dirty);
        Assert.Equal("", model.Candidate());
    }

    [Fact]
    public void AClipThatTheModelLostIsListedSoThatItCanBeTakenOut()
    {
        ImportSettingsModel model = Model("<Import>\n  <Clip name=\"Old\" turn=\"false\"/>\n  <Clip name=\"Walk\" loop=\"true\"/>\n</Import>\n");
        Assert.Equal(["Walk", "Jump", "Old"], model.ClipNames);
        Assert.Equal(["1 part of an animation clip"], model.Elements);
        Assert.True(model.SetClipMoves("Old", RootMotionParts.Turn, true));
        Assert.Equal("<Import>\n  <Clip name=\"Walk\" loop=\"true\"/>\n</Import>\n", model.Candidate());
    }

    [Fact]
    public void ApplyingWritesAndImportsIt()
    {
        ImportSettingsModel model = Model();
        ImportedProject.Mark(_rig.Project);
        Assert.True(model.SetClipMoves("Walk", RootMotionParts.Travel, false));
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success, outcome.Problem);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _rig.Project.Update(0f);
            model.Update();
            return !model.IsImporting;
        }, TimeSpan.FromSeconds(60)));
        Assert.Equal(ImportPhase.Done, model.Phase);
        Assert.Equal(RootMotionParts.Height | RootMotionParts.Turn, new ContentLoader(_rig.Project.Session.Files!).LoadAnimations("res://hero.gltf").Clips[0].RootMotion);
        Assert.Contains("travel=\"false\"", File.ReadAllText(Path.Combine(_rig.Root, "game", "hero.gltf.wimp")), StringComparison.Ordinal);
        Assert.False(model.Dirty);
    }
}
