using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Packages;
using Weft.Editor.Assets;
using Weft.Editor.Settings;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The manifest form inside a project: a move of the entry scene or of the icon offers the new path to the form (what the move preview lists as "cannot rewrite"), and the settings view draws the form with the
/// inspector's widgets, answered by the fake the other editor tests use. No window.
/// </summary>
[Collection("editor")]
public sealed class GameSettingsProjectTests
{
    private const string Hand = """
        <?xml version="1.0" encoding="utf-8"?>
        <!-- The manifest of a game written by hand. -->
        <Game name="Space Truckers" organization="Acme" version="1.4.2" steamAppId="480">
          <!-- where it starts -->
          <EntryScene path="scenes/main.wscn"/>
          <Icon path="art/icon.png"/>
          <Window width="1920" height="1080"/>
        </Game>
        """;

    private static ProjectRig Rig(string manifest = Hand)
    {
        var rig = new ProjectRig();
        _ = rig.Write("game/game.wgam", ManifestFolder.Lf(manifest));
        _ = rig.Write("game/scenes/main.wscn", "<Scene version=\"2\"/>");
        _ = rig.Write("game/scenes/other.wscn", "<Scene version=\"2\"/>");
        string icon = rig.Write("game/art/icon.png", "");
        File.WriteAllBytes(icon, ManifestFolder.Icon(256, 256));
        _ = rig.Write("game/art/other.png", "");
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "art", "other.png"), ManifestFolder.Icon(300, 300));
        _ = rig.Write("game/art/photo.jpg", "not really");
        rig.Project.NotifyAssetsChanged();
        return rig;
    }

    private static string Manifest(ProjectRig rig) => File.ReadAllText(Path.Combine(rig.Root, "game", "game.wgam")).ReplaceLineEndings("\n");

    private static MoveResult Move(ProjectRig rig, params (string From, string To)[] moves)
    {
        var dialog = new MoveDialogModel(rig.Project, moves);
        _ = dialog.Preview;   // looking at the preview takes any consent back, so the person agrees to what they have seen
        dialog.Consent = true;
        dialog.SaveSceneConsent = true;
        MoveResult result = dialog.Apply();
        Assert.True(result.Success, result.Message);
        return result;
    }

    // ---- The offer after a move ---------------------------------------------------------------------------------------------------

    [Fact]
    public void TheMovePreviewListsTheManifestPathsAsOnesItCannotRewrite()
    {
        using ProjectRig rig = Rig();

        MovePreview preview = new MoveDialogModel(rig.Project, [("res://scenes/main.wscn", "res://levels/start.wscn")]).Preview;

        MoveMention mention = Assert.Single(preview.Unrewritable);
        Assert.Equal(("res://game.wgam", "EntryScene", "path", "res://scenes/main.wscn"), (mention.Document, mention.Element, mention.Attribute, mention.Text));
        Assert.False(preview.IsTrivial);                                   // the dialog still shows it
        Assert.Equal(mention, Assert.Single(preview.ManifestOffers));
        Assert.Empty(preview.BlockingUnrewritable);
        Assert.False(preview.NeedsConsent);                                // the project settings offer the fix: nothing to agree to
    }

    [Fact]
    public void TheManifestFixDoesNotHideAScriptThatNamesTheSameFile()
    {
        using ProjectRig rig = Rig();
        _ = rig.Write("game/scripts/go.luau", "local first = 'res://scenes/main.wscn'\nprint(first)");
        rig.Project.NotifyAssetsChanged();

        MovePreview preview = new MoveDialogModel(rig.Project, [("res://scenes/main.wscn", "res://levels/start.wscn")]).Preview;

        Assert.Single(preview.ManifestOffers);
        Assert.NotEmpty(preview.ScriptMentions);
        Assert.True(preview.NeedsConsent);
    }

    [Fact]
    public void OnlyThePathOfTheEntrySceneAndTheIconOfTheGameManifestIsOfferedAndNothingElseIsExcusedFromConsent()
    {
        Assert.True(MovePreview.IsManifestOffer(new MoveMention("res://game.wgam", 3, "EntryScene", "path", "res://a.wscn")));
        Assert.True(MovePreview.IsManifestOffer(new MoveMention("res://game.wgam", 4, "Icon", "path", "res://a.png")));
        Assert.False(MovePreview.IsManifestOffer(new MoveMention("res://packages/p/mod.wmod", 3, "Script", "path", "res://a.luau")));
        Assert.False(MovePreview.IsManifestOffer(new MoveMention("res://packages/p/mod.wmod", 3, "EntryScene", "path", "res://a.wscn")));   // the same element of another manifest
        Assert.False(MovePreview.IsManifestOffer(new MoveMention("res://game.wgam", 5, "Notes", "", "res://a.wscn")));                       // text inside an element
        Assert.False(MovePreview.IsManifestOffer(new MoveMention("res://game.wgam", 5, "Icon", "alt", "res://a.png")));
        Assert.False(MovePreview.IsManifestOffer(new MoveMention("res://scenes/level.wscn", 5, "Icon", "path", "res://a.png")));
    }

    [Fact]
    public void ARenamedEntrySceneIsOfferedToTheFormAndTheFileIsUpdatedOnApply()
    {
        using ProjectRig rig = Rig();
        string before = Manifest(rig);

        _ = Move(rig, ("res://scenes/main.wscn", "res://levels/start.wscn"));

        GameSettingsForm form = rig.Project.GameSettings;
        ManifestPathMove offered = Assert.Single(form.OfferedMoves);
        Assert.Equal(new ManifestPathMove("entryScene", "scenes/main.wscn", "levels/start.wscn"), offered);
        Assert.Equal("levels/start.wscn", form.Field("entryScene").Value);
        Assert.True(form.IsDirty);
        Assert.Equal(before, Manifest(rig));               // offered, not written: the person reviews it
        Assert.True(form.TakeOfferNotice());               // the window opens for it, once
        Assert.False(form.TakeOfferNotice());
        Assert.Empty(form.Problems);

        Assert.True(form.Apply().Success);

        Assert.Equal(before.Replace("scenes/main.wscn", "levels/start.wscn", StringComparison.Ordinal), Manifest(rig));   // comments and layout as they were
        Assert.Empty(form.OfferedMoves);
        GameManifest game = GameManifest.Load(Path.Combine(rig.Root, "game"), out _)!;
        Assert.Equal("levels/start.wscn", game.EntryScene);
        Assert.True(File.Exists(Path.Combine(rig.Root, "game", "levels", "start.wscn")));
    }

    [Fact]
    public void AMovedIconIsOfferedToo()
    {
        using ProjectRig rig = Rig();

        _ = Move(rig, ("res://art/icon.png", "res://art/logo.png"));

        GameSettingsForm form = rig.Project.GameSettings;
        Assert.Equal(new ManifestPathMove("icon", "art/icon.png", "art/logo.png"), Assert.Single(form.OfferedMoves));
        Assert.Null(form.Field("icon").Problem);           // the file is there under the new name
        Assert.True(form.Apply().Success, form.LastResult?.Message);
        Assert.Equal("art/logo.png", GameManifest.Load(Path.Combine(rig.Root, "game"), out _)!.Icon);
    }

    [Fact]
    public void MovingAFolderOffersTheNewPathOfEachManifestFileInIt()
    {
        using ProjectRig rig = Rig();

        _ = Move(rig, ("res://art", "res://images"), ("res://scenes", "res://levels"));

        GameSettingsForm form = rig.Project.GameSettings;
        Assert.Equal(["entryScene", "icon"], form.OfferedMoves.Select(m => m.FieldId).Order(StringComparer.Ordinal));
        Assert.Equal("levels/main.wscn", form.Field("entryScene").Value);
        Assert.Equal("images/icon.png", form.Field("icon").Value);
        Assert.True(form.Apply().Success, form.LastResult?.Message);
        GameManifest game = GameManifest.Load(Path.Combine(rig.Root, "game"), out _)!;
        Assert.Equal(("levels/main.wscn", "images/icon.png"), (game.EntryScene, game.Icon));
    }

    [Fact]
    public void ANameTheMoveGaveThatTheManifestCannotUseIsOfferedAndReportedAsAProblem()
    {
        using ProjectRig rig = Rig();

        // The icon is renamed to a format the manifest does not take: the offer shows the new path with the engine's problem, so applying is refused.
        _ = Move(rig, ("res://art/icon.png", "res://art/icon.jpg"));

        GameSettingsForm form = rig.Project.GameSettings;
        Assert.Equal("art/icon.jpg", form.Field("icon").Value);
        Assert.Contains("not a .png", form.Field("icon").Problem, StringComparison.Ordinal);
        Assert.False(form.CanApply);
        form.Revert();
        Assert.Equal("art/icon.png", form.Field("icon").Value);
        Assert.Empty(form.OfferedMoves);
    }

    [Fact]
    public void AMoveOfOtherFilesOffersNothingAndKeepsTheEditsTheFormHas()
    {
        using ProjectRig rig = Rig();
        GameSettingsForm form = rig.Project.GameSettings;
        _ = form.Set("name", "Typed");

        _ = Move(rig, ("res://scenes/other.wscn", "res://scenes/second.wscn"));
        Assert.Empty(form.OfferedMoves);
        Assert.False(form.TakeOfferNotice());
        Assert.Equal("Typed", form.Field("name").Value);

        // An edit in progress stays when a path is offered next to it.
        _ = Move(rig, ("res://scenes/main.wscn", "res://scenes/first.wscn"));
        Assert.Equal("Typed", form.Field("name").Value);
        Assert.Equal("scenes/first.wscn", form.Field("entryScene").Value);
        Assert.True(form.Apply().Success);
        string text = Manifest(rig);
        Assert.Contains("name=\"Typed\"", text, StringComparison.Ordinal);
        Assert.Contains("<EntryScene path=\"scenes/first.wscn\"/>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AGameWithoutAManifestOffersNothingAndMakesNoForm()
    {
        using var rig = new ProjectRig();
        _ = rig.Write("game/scenes/main.wscn", "<Scene version=\"2\"/>");
        rig.Project.NotifyAssetsChanged();

        _ = Move(rig, ("res://scenes/main.wscn", "res://scenes/first.wscn"));

        Assert.False(File.Exists(Path.Combine(rig.Root, "game", "game.wgam")));   // the move did not make one
        Assert.Equal(GameFileState.Missing, rig.Project.GameSettings.State);
        Assert.Empty(rig.Project.GameSettings.OfferedMoves);
    }

    [Fact]
    public void TheOfferReadsTheFileAgainWhenTheFormHasNoEdits()
    {
        using ProjectRig rig = Rig();
        GameSettingsForm form = rig.Project.GameSettings;                       // read now
        File.WriteAllText(Path.Combine(rig.Root, "game", "game.wgam"), ManifestFolder.Lf(Hand).Replace("1.4.2", "2.0.0", StringComparison.Ordinal));   // another program

        _ = Move(rig, ("res://scenes/main.wscn", "res://scenes/first.wscn"));

        Assert.Equal("2.0.0", form.Field("version").Value);                    // what the file has, not what the form read before
        Assert.False(form.DiskChanged);
        Assert.True(form.Apply().Success, form.LastResult?.Message);
        Assert.Contains("version=\"2.0.0\"", Manifest(rig), StringComparison.Ordinal);
    }

    // ---- The view ---------------------------------------------------------------------------------------------------------------------

    private static FakeInspectorUi Draw(ProjectRig rig, GameSettingsView view, FakeInspectorUi? ui = null)
    {
        ui ??= new FakeInspectorUi();
        rig.Project.Catalog.Refresh();
        view.Draw(ui, rig.Project.GameSettings, rig.Project.Catalog, rig.Project.AssetsVersion);
        return ui;
    }

    [Fact]
    public void TheViewDrawsEveryFieldWithItsWidgetAndTheHelpAsATooltip()
    {
        using ProjectRig rig = Rig();

        FakeInspectorUi ui = Draw(rig, new GameSettingsView());

        Assert.Equal("Space Truckers", ui.Single("text", "Name").Text);
        Assert.Equal("multiline", ui.Single("text", "Description").Format);
        Assert.Equal("1920", ui.Single("text", "Width").Text);
        Assert.Equal("1.4.2", ui.Single("text", "Version").Text);
        Assert.Equal("480", ui.Single("text", "Steam app id").Text);
        Assert.Equal(1, ui.Single("toggle", "Resizable").Numbers[0]);
        Assert.Equal("main.wscn", ui.Single("asset", "Entry scene").Text);
        Assert.Equal("icon.png", ui.Single("asset", "Icon").Text);
        Assert.Equal(["Game", "Engine", "Names of an export", "Steam", "Start and icon", "Window", "Import defaults"], ui.Headings);
        Assert.Contains(ui.Tooltips, t => t.Contains("major.minor.patch", StringComparison.Ordinal));
        Assert.Contains("Executable: SpaceTruckers", ui.Hints);                   // the greyed default of an empty executable
        Assert.Contains(ui.Texts, t => t.Contains("any engine", StringComparison.Ordinal));
        Assert.Empty(ui.Errors);
        Assert.True(ui.Single("button", "Apply").Disabled);                           // nothing to apply yet
    }

    [Fact]
    public void EveryFieldIsOnOnePageAndAPageDrawsOnlyItsOwn()
    {
        using ProjectRig rig = Rig();
        GameSettingsForm form = rig.Project.GameSettings;
        Assert.All(form.Fields, field => Assert.Single(GameSettingsView.Pages, page => page.Sections.Contains(field.Section)));

        var ui = new FakeInspectorUi();
        rig.Project.Catalog.Refresh();
        new GameSettingsView().DrawBody(ui, form, rig.Project.Catalog, rig.Project.AssetsVersion, GameSettingsView.PageOf("Window"));
        Assert.Equal(["Start and icon", "Window"], ui.Headings);
        Assert.Equal("1920", ui.Single("text", "Width").Text);
        Assert.DoesNotContain(ui.Drawn, c => c.Label == "Version");

        ui.NextFrame();
        new GameSettingsView().DrawBody(ui, form, rig.Project.Catalog, rig.Project.AssetsVersion, GameSettingsView.PageOf("Import defaults"));
        Assert.Empty(ui.Headings);                                                  // the list of pages has its name
    }

    [Fact]
    public void TypingIntoTheViewChangesTheFormAndAProblemShowsUnderItsFieldAndDisablesApply()
    {
        using ProjectRig rig = Rig();
        var view = new GameSettingsView();
        FakeInspectorUi ui = Draw(rig, view);

        ui.NextFrame();
        ui.TextTo["Version"] = "1.0";
        _ = Draw(rig, view, ui);
        Assert.Equal("1.0", rig.Project.GameSettings.Field("version").Value);

        ui.NextFrame();
        _ = Draw(rig, view, ui);
        Assert.Contains(rig.Project.GameSettings.Field("version").Problem!, ui.Errors);
        Assert.True(ui.Single("button", "Apply").Disabled);
        Assert.Contains(ui.Texts, t => t.StartsWith("Version:", StringComparison.Ordinal));        // why apply is disabled

        ui.NextFrame();
        ui.TextTo["Version"] = "1.5.0";
        ui.ToggleTo["Fullscreen"] = true;
        _ = Draw(rig, view, ui);
        ui.NextFrame();
        ui.Pressed.Add("Apply");
        _ = Draw(rig, view, ui);

        string text = Manifest(rig);
        Assert.Contains("version=\"1.5.0\"", text, StringComparison.Ordinal);
        Assert.Contains("fullscreen=\"true\"", text, StringComparison.Ordinal);
        Assert.Contains("<!-- where it starts -->", text, StringComparison.Ordinal);
        ui.NextFrame();
        _ = Draw(rig, view, ui);
        Assert.Contains("Saved game.wgam.", ui.Texts);
    }

    [Fact]
    public void TheIconPickerListsOnlyPngFilesAndTheScenePickerOnlyScenes()
    {
        using ProjectRig rig = Rig();

        FakeInspectorUi ui = Draw(rig, new GameSettingsView());

        Assert.Equal(["res://art/icon.png", "res://art/other.png"], ui.PopupListed["Icon"].Order(StringComparer.Ordinal));   // not photo.jpg: the manifest takes a .png
        Assert.Equal(["res://scenes/main.wscn", "res://scenes/other.wscn"], ui.PopupListed["Entry scene"].Order(StringComparer.Ordinal));
    }

    [Fact]
    public void PickingDroppingAndClearingTheEntrySceneAndTheIcon()
    {
        using ProjectRig rig = Rig();
        var view = new GameSettingsView();
        FakeInspectorUi ui = Draw(rig, view);
        GameSettingsForm form = rig.Project.GameSettings;

        ui.NextFrame();
        ui.AssetPickTo["Entry scene"] = "res://scenes/other.wscn";
        ui.AssetDropTo["Icon"] = "res://art/other.png";
        _ = Draw(rig, view, ui);
        Assert.Equal(("scenes/other.wscn", "art/other.png"), (form.Field("entryScene").Value, form.Field("icon").Value));

        // A file of the wrong kind is said under the field and the field is left as it was.
        ui.NextFrame();
        ui.AssetDropTo["Icon"] = "res://art/photo.jpg";
        _ = Draw(rig, view, ui);
        Assert.Equal("art/other.png", form.Field("icon").Value);
        ui.NextFrame();
        _ = Draw(rig, view, ui);
        Assert.Contains("not a PNG image", ui.Single("asset", "Icon").Asset!.Value.Problem, StringComparison.Ordinal);

        ui.NextFrame();
        ui.AssetClear.Add("Entry scene");
        _ = Draw(rig, view, ui);
        Assert.Equal("", form.Field("entryScene").Value);
        Assert.True(form.Apply().Success);
        Assert.Null(GameManifest.Load(Path.Combine(rig.Root, "game"), out _)!.EntryScene);
    }

    [Fact]
    public void ABrokenReferenceIsDrawnBrokenWithItsPath()
    {
        using ProjectRig rig = Rig(Hand.Replace("art/icon.png", "art/gone.png", StringComparison.Ordinal));

        FakeInspectorUi ui = Draw(rig, new GameSettingsView());

        Weft.Editor.Inspector.AssetFieldView icon = ui.Single("asset", "Icon").Asset!.Value;
        Assert.True(icon.Broken);
        Assert.Equal("art/gone.png", icon.Text);
        Assert.Contains(ui.Texts, t => t.StartsWith("Warning: there is no file art/gone.png", StringComparison.Ordinal));
    }

    [Fact]
    public void AMissingManifestIsDrawnWithACreateButtonThatMakesIt()
    {
        using var rig = new ProjectRig();
        var view = new GameSettingsView();
        FakeInspectorUi ui = Draw(rig, view);

        Assert.Contains(ui.Texts, t => t.StartsWith("This game has no game.wgam", StringComparison.Ordinal));
        Assert.True(ui.Single("button", "Create").Disabled);                 // the organization is empty

        ui.NextFrame();
        ui.TextTo["Organization"] = "Acme";
        _ = Draw(rig, view, ui);
        ui.NextFrame();
        ui.Pressed.Add("Create");
        _ = Draw(rig, view, ui);

        GameManifest game = GameManifest.Load(Path.Combine(rig.Root, "game"), out IReadOnlyList<string> problems)!;
        Assert.Empty(problems);
        Assert.Equal("Acme", game.Organization);
    }

    [Fact]
    public void AFileThatChangedOnDiskIsSaidAndCanBeReloadedKeepingTheEditsFromTheView()
    {
        using ProjectRig rig = Rig();
        var view = new GameSettingsView();
        FakeInspectorUi ui = Draw(rig, view);
        GameSettingsForm form = rig.Project.GameSettings;
        _ = form.Set("name", "Mine");
        File.WriteAllText(Path.Combine(rig.Root, "game", "game.wgam"), ManifestFolder.Lf(Hand).Replace("1.4.2", "3.0.0", StringComparison.Ordinal));

        ui.NextFrame();
        ui.Pressed.Add("Apply");
        _ = Draw(rig, view, ui);                                            // refused: stale
        ui.NextFrame();
        _ = Draw(rig, view, ui);
        Assert.Contains(ui.Errors, e => e.Contains("changed on disk", StringComparison.Ordinal));
        Assert.Contains("3.0.0", File.ReadAllText(Path.Combine(rig.Root, "game", "game.wgam")), StringComparison.Ordinal);

        ui.NextFrame();
        ui.Pressed.Add("Reload and keep my edits");
        _ = Draw(rig, view, ui);
        Assert.Equal(("Mine", "3.0.0"), (form.Field("name").Value, form.Field("version").Value));
    }

    [Fact]
    public void AnInvalidFileIsListedAndNotEditedByTheView()
    {
        using ProjectRig rig = Rig("<Game name=\"G\"/>");

        FakeInspectorUi ui = Draw(rig, new GameSettingsView());

        Assert.Contains(ui.Errors, e => e.Contains("has problems the engine refuses", StringComparison.Ordinal));
        Assert.Contains(ui.Errors, e => e.Contains("game.wgam:1:", StringComparison.Ordinal));
        Assert.DoesNotContain(ui.Drawn, w => w.Kind == "text");
        _ = ui.Single("button", "Reload");
    }

    [Fact]
    public void TheEngineRangeStatusIsDrawnAsAnErrorWhenTheEngineIsNotHeld()
    {
        using ProjectRig rig = Rig();
        var view = new GameSettingsView();
        FakeInspectorUi ui = Draw(rig, view);

        ui.NextFrame();
        ui.TextTo["Engine range"] = ">=999.0";
        _ = Draw(rig, view, ui);
        ui.NextFrame();
        _ = Draw(rig, view, ui);

        Assert.Contains(ui.Errors, e => e.Contains("does not satisfy >=999.0", StringComparison.Ordinal));
        Assert.Empty(rig.Project.GameSettings.Problems);                    // said, not refused
        Assert.False(ui.Single("button", "Apply").Disabled);
    }
}
